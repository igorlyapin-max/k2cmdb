using System.Text.Json;
using System.Text.Json.Nodes;

record EnrichmentTicket(string Person,string ClassName,string CardId,string Version,bool Excluded,string Preview);
class Enrichment(Cmdb db,Profiles profiles,Source source,Imports imports,Resources resources,WidgetTickets tickets)
{
    public static string Normalize(string value)=>string.Join(' ',value.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries))
        .ToUpperInvariant().Replace('Ё','Е');
    public static string Name(Profile p,JsonObject c){
        string Value(string source)=>p.Rules.Where(r=>r.Source==source&&r.Target!="Description"&&r.Mode!="Ignore"&&
            r.Transform is "copy" or "trim" or "lower" or "upper").Select(r=>c.S(r.Target).Trim()).FirstOrDefault(v=>v!="")??"";
        var full=Value("FullName");
        if(full!="")return full;
        var last=Value("LastName");var first=Value("FirstName");
        return last!=""&&first!=""?string.Join(' ',new[]{last,first,Value("MiddleName")}.Where(v=>v!="")):c.S("Description");
    }
    public static bool Matches(Profile p,JsonObject card,string name)=>
        card.ContainsKey("HrExternalId")&&card.ContainsKey("HrRobotExcluded")&&card.S("HrExternalId")==""&&
        card.S("HrMappingProfile")==""&&card.S("HrEntityType")==""&&Normalize(name)!=""&&Normalize(Name(p,card))==Normalize(name);

    public async Task<object> Candidates(JsonObject q){
        var profile=await profiles.For("Person");
        var hr=await source.Read();
        var item=hr.Get("Person",q.S("id"));
        if(!db.Visible(item))throw new Fault(403,"Нет доступа к юрлицу");
        var index=await Identities.Load(db,hr,profile.ClassName);
        if(index.Group(item.Id).Binding("").ImportStatus!="New")return Array.Empty<object>();
        List<object> candidates=[];
        foreach(var c in index.People.Where(c=>Matches(profile,c,item.Name))){
            var id=c.S("_id");
            candidates.Add(new{id,name=Name(profile,c),code=c.S("Code"),excluded=c.Yes("HrRobotExcluded"),resources=await resources.Count(id)});
        }
        return candidates;
    }

    async Task<(ImportPreview View,EnrichmentTicket Ticket)> Check(string key,string id,bool fresh=false){
        var profile=await profiles.For("Person");
        var card=await db.Card(profile.ClassName,id);
        var excluded=card.Yes("HrRobotExcluded");
        var request=new JsonObject{["type"]="Person",["id"]=key,["className"]=profile.ClassName,["cardId"]=id,["card"]=card.Copy()};
        var view=await imports.Preview(request,restore:excluded,fresh:fresh);
        if(view.Blocked!=null||view.ImportStatus!="New"||!Matches(profile,card,view.Name)||card.S("_beginDate")==""||
            view.Fields.S("HrExternalId")!=key)throw new Fault(409,view.Blocked??"Карточка больше не соответствует выбранной записи");
        return (view,new(key,profile.ClassName,id,card.S("_beginDate"),excluded,JsonSerializer.Serialize(view)));
    }
    public async Task<object> Preview(JsonObject q){
        var (view,ticket)=await Check(q.S("id"),Cmdb.Id(q.S("cardId")));
        return new{view.Name,view.Rows,ticket.ClassName,ticket.CardId,ticket.Excluded,token=tickets.Issue(db,ticket)};
    }
    public async Task<object> Consume(JsonObject q){
        if(!await Robot.Gate.WaitAsync(0))throw new Fault(409,"Идёт сверка");
        try{
            var ticket=tickets.Take<EnrichmentTicket>(db,q.S("token"));
            if(ticket.ClassName!=q.S("className")||ticket.CardId!=q.S("cardId")||ticket.Excluded&&!q.Yes("confirmRestore"))
                throw new Fault(409,"Проверьте карточку и подтверждение снятия исключения");
            var (view,current)=await Check(ticket.Person,ticket.CardId,true);
            if(current!=ticket)throw new Fault(409,"Карточка или данные HR изменились. Повторите сравнение");
            return new{view.Fields,ticket.Version};
        }finally{Robot.Gate.Release();}
    }
}
