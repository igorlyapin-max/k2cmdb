using Microsoft.Extensions.Caching.Memory;
using System.Text.Json.Nodes;

// Context stays on the server. Only a short-lived, single-use ID crosses the iframe boundary.
sealed class WidgetTickets
{
    readonly MemoryCache cache=new(new MemoryCacheOptions{SizeLimit=1024});
    public string Issue(Cmdb db,object value){
        var token=Guid.NewGuid().ToString("N");
        cache.Set((db.SessionKey,db.Role,token),value,new MemoryCacheEntryOptions{Size=1,AbsoluteExpirationRelativeToNow=TimeSpan.FromMinutes(5)});
        return token;
    }
    public T Take<T>(Cmdb db,string token) where T:class{
        var key=(db.SessionKey,db.Role,token);
        lock(cache){
            var value=cache.Get<T>(key)??throw new Fault(409,"Повторите предварительную проверку в этой сессии");
            cache.Remove(key);
            return value;
        }
    }
}

record ResourceRow(string Id,string ClassName,string CardId,string Name,string Domain,string Label,string Reference,
    string Updated,string LinkUpdated,bool Direct,string Blocked);
record PersonTarget(string Id,string Name,string Code,string Version);
record TransferPlan(PersonTarget From,PersonTarget To,ResourceRow[] Rows);

class Resources(Cmdb db,Profiles profiles,IConfiguration config,WidgetTickets tickets)
{
    Store StoreDb=>db.StoreDb;
    readonly Dictionary<string,JsonObject[]> fields=[];
    readonly Dictionary<string,JsonObject> domains=[];
    readonly HashSet<(string Class,string Card,string Domain)> locked=[];
    readonly HashSet<string> busyPeople=[];
    readonly HashSet<string> substituted=[];
    readonly HashSet<(string Class,string Card)> invalidating=[];
    HashSet<string> business=[],allowed=[];
    string personClass="",flag="";
    bool loaded;

    public static bool Eligible(string filter,string domain)=>filter.Split(',',StringSplitOptions.TrimEntries).Any(x=>x=="*"||x==domain);
    async Task Setup(){
        if(loaded)return;
        var schema=await profiles.Config();
        personClass=(await profiles.For("Person")).ClassName;
        flag=schema.Entities["Person"].Flag;
        business=(config["Worker:BusinessClasses"]??"K2TestBusinessObject").Split(',',StringSplitOptions.TrimEntries).ToHashSet();
        business.ExceptWith(schema.Entities.Values.Select(e=>e.ClassName));
        business.RemoveWhere(x=>x.StartsWith("Hr",StringComparison.OrdinalIgnoreCase));
        var filter=StoreDb.Settings().S("TransferDomainFilter");
        allowed=(config["Worker:ResponsibilityDomains"]??"K2Responsible").Split(',',StringSplitOptions.TrimEntries)
            .Where(d=>Eligible(filter,d)).ToHashSet();
        loaded=true;
    }
    async Task CheckCases(){
        await Setup();
        foreach(var c in StoreDb.Subs().Where(c=>c.S("CaseStatus") is not ("Closed" or "Cancelled" or "Returning")))
            substituted.Add(c.S("OriginalPersonGID"));
        foreach(var l in StoreDb.Query("""
            SELECT i.class,i.card,i.domain FROM OperationItems i JOIN OperationBatches b ON b.id=i.batch
            LEFT JOIN SubstitutionCases s ON b.caseId=s.CaseId
            WHERE (b.state NOT IN ('Completed','Cancelled') AND NOT (b.kind='Return' AND b.state='RequiresReview' AND i.state IN ('Completed','Skipped')))
               OR (b.kind='Substitute' AND s.CaseStatus='Active')
            """)){
            if(l.S("domain")=="")invalidating.Add((l.S("class"),l.S("card")));
            else locked.Add((l.S("class"),l.S("card"),l.S("domain")));
        }
        foreach(var c in StoreDb.Cases())
            if(c.S("CaseStatus") is "Waiting" or "Processing" or "Manual")busyPeople.Add(c.S("PersonGID"));
        foreach(var alias in StoreDb.Aliases()){
            if(busyPeople.Contains(alias.S("PersonGID")))busyPeople.Add(alias.S("PrimaryGID"));
            if(substituted.Contains(alias.S("PersonGID")))substituted.Add(alias.S("PrimaryGID"));
        }
    }
    bool Allowed(JsonObject l)=>business.Contains(l.S("_destinationType"))&&allowed.Contains(l.S("_type"));
    public async Task<int> Count(string id){
        await Setup();
        return (await db.Relations(personClass,id)).Where(Allowed).Select(l=>(l.S("_destinationType"),l.S("_destinationId"))).Distinct().Count();
    }
    static PersonTarget Target(JsonObject c)=>new(c.S("_id"),c.S("Description"),c.S("Code"),c.S("_beginDate"));
    async Task<PersonTarget> Person(string id,bool recipient=false){
        var c=await db.Card(personClass,id);
        if(c.S("_type")!=personClass||c.S("_id")!=id||c.S("_beginDate")=="")throw new Fault(409,"Проверьте класс и версию физлица");
        var key=c.S("HrExternalId");
        if(invalidating.Contains((personClass,id))||!recipient&&key!=""&&substituted.Contains(key))
            throw new Fault(409,"Для физлица выполняется замещение или деактуализация");
        if(recipient&&(!c.ContainsKey(flag)||c.Yes(flag)||key!=""&&busyPeople.Contains(key)))
            throw new Fault(409,"Получатель неактуален или ожидает завершения увольнения");
        return Target(c);
    }
    public async Task<object> Targets(JsonObject q){
        await CheckCases();
        var from=await Person(Cmdb.Id(q.S("from")));
        var term=Enrichment.Normalize(q.S("term"));
        if(term=="")return Array.Empty<PersonTarget>();
        var p=await profiles.For("Person");
        return (await db.Cards(personClass)).Where(c=>c.S("_id")!=from.Id&&c.ContainsKey(flag)&&!c.Yes(flag)&&!busyPeople.Contains(c.S("HrExternalId"))&&
            (c.S("_id")==term||Enrichment.Normalize(c.S("Code")).Contains(term)||Enrichment.Normalize(c.S("Description")).Contains(term)||
                Enrichment.Normalize(Enrichment.Name(p,c)).Contains(term)))
            .OrderByDescending(c=>c.S("_id")==term||Enrichment.Normalize(c.S("Code"))==term).Take(30).Select(Target).ToArray();
    }
    async Task<ResourceRow> Inspect(JsonObject l,string from,string? to){
        var cls=Cmdb.Safe(l.S("_destinationType"));
        var id=Cmdb.Id(l.S("_destinationId"));
        var domain=Cmdb.Safe(l.S("_type"));
        var direct=l.S("_direction")=="inverse"; // link is oriented relative to the person
        var row=new ResourceRow(l.S("_id"),cls,id,l.S("_destinationDescription"),domain,domain,"","",l.S("_beginDate"),direct,"");
        try{
            var card=await db.Card(cls,id);
            if(!domains.TryGetValue(domain,out var d))domains[domain]=d=await db.Get("domains/"+domain);
            if(!fields.TryGetValue(cls,out var attrs))fields[cls]=attrs=await db.List("classes/"+cls+"/attributes");
            var refs=attrs.Where(a=>a.S("domain")==domain&&a.S("type")=="reference"&&a.S("direction")==(direct?"direct":"inverse")).ToArray();
            var field=refs.FirstOrDefault();
            var label=field?.S("description")??d.S(direct?"descriptionDirect":"descriptionInverse");
            row=row with{Name=card.S("Description"),Updated=card.S("_beginDate"),Label=label,Reference=field.S("name")};
            string reason="";
            if(card.S("_type")!=cls||row.Updated==""||row.LinkUpdated==""||l.S("_sourceId")!=from||l.S("_direction") is not ("direct" or "inverse")||
                !d.Yes("active")||!d.Yes(direct?"sourceEditable":"targetEditable")||!l.Yes("_can_update"))
                reason="Нет доступа к изменению связи";
            else if(!card.ContainsKey("HrRobotExcluded")||card.Yes("HrRobotExcluded"))reason="Ручное управление ресурсом";
            else if(locked.Contains((cls,id,domain))||invalidating.Contains((cls,id)))reason="Замещение или незавершённая операция";
            else if(field!=null){
                if(refs.Length!=1||!field.Yes("active")||!field.Yes("writable")||!field.Yes("_can_update")||
                    field.Yes("immutable")||card.S(field.S("name"))!=from)reason="Недоступная или неоднозначная ссылка";
            }else if(d.S("cardinality")!="N:N")reason="Не найден атрибут ссылки";
            if(reason==""&&to!=null&&(await db.Relations(cls,id)).Any(x=>x.S("_type")==domain&&x.S("_destinationId")==to))
                reason="Получатель уже назначен";
            return row with{Blocked=reason};
        }catch(Fault f)when(f.Status is 403 or 404){return row with{Blocked="Нет доступа или ресурс удалён"};}
    }
    public async Task<ResourceRow[]> Rows(string id,string? to=null,HashSet<string>? selected=null){
        await Setup();
        var links=(await db.Relations(personClass,id)).Where(Allowed).Where(l=>selected==null||selected.Contains(l.S("_id"))).DistinctBy(l=>l.S("_id"));
        List<ResourceRow> result=[];
        foreach(var l in links)result.Add(await Inspect(l,id,to));
        return result.ToArray();
    }
    public async Task<object> List(JsonObject q){
        await CheckCases();
        var from=await Person(Cmdb.Id(q.S("from")));
        return new{from,rows=await Rows(from.Id)};
    }
    public async Task<object> Preview(JsonObject q){
        await CheckCases();
        var from=await Person(Cmdb.Id(q.S("from")));
        var to=await Person(Cmdb.Id(q.S("to")),true);
        if(from.Id==to.Id)throw new Fault(422,"Выберите другое физлицо");
        var selected=q["selected"]?.AsArray().Select(x=>Cmdb.Id(x?.ToString()??"")).ToHashSet()??[];
        if(selected.Count==0)throw new Fault(422,"Не выбраны ресурсы");
        var rows=await Rows(from.Id,to.Id,selected);
        if(selected.Count!=rows.Length)throw new Fault(409,"Состав связей изменился. Обновите список");
        var plan=new TransferPlan(from,to,rows);
        return new{from,to,rows,token=rows.Any(r=>r.Blocked=="")?tickets.Issue(db,plan):null};
    }

    public async Task<Work> Prepare(ResourceRow row,string old,string next){
        await Setup();
        var id=row.CardId;
        var domain=row.Domain;
        var cls=row.ClassName;
        var patch=new JsonObject();
        if(row.Reference==""){
            var path="domains/"+domain;
            var relation=await db.Get(path+"/relations/"+Cmdb.Id(row.Id));
            if(relation.S("_beginDate")!=row.LinkUpdated||relation.S("_sourceId")!=(row.Direct?id:old)||
                relation.S("_destinationId")!=(row.Direct?old:id))throw new Fault(409,"Связь изменилась");
            foreach(var field in await db.List(path+"/attributes")){
                var key=Cmdb.Safe(field.S("name"));
                if(!field.Yes("active"))continue;
                if(!field.Yes("_can_read")||!relation.ContainsKey(key))throw new Fault(409,"Недоступны атрибуты связи");
                if(field.Yes("writable"))patch[key]=relation[key]?.DeepClone();
            }
            patch["_type"]=domain;
            patch["_sourceType"]=row.Direct?cls:personClass;
            patch["_destinationType"]=row.Direct?personClass:cls;
            patch["_sourceId"]=long.Parse(row.Direct?id:next);
            patch["_destinationId"]=long.Parse(row.Direct?next:id);
        }
        else patch[row.Reference]=long.Parse(next);
        return new(row,patch);
    }
    public async Task<IResult> Apply(JsonObject q){
        if(!await Robot.Gate.WaitAsync(0))throw new Fault(409,"Идёт сверка или перенос");
        try{
            if(!db.WorkerConfigured||db.Actor=="")throw new Fault(503,"Нужны инициатор и подключение робота");
            var token=q.S("token");
            var key=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(db.Actor+":"+token)));
            var existing=StoreDb.Query("SELECT id FROM OperationBatches WHERE requestKey=$0",key).SingleOrDefault();
            if(existing!=null)return Results.Json(new{id=existing.S("id")},statusCode:202);
            var plan=tickets.Take<TransferPlan>(db,token);
            await CheckCases();
            var from=plan.From.Id;
            var to=plan.To.Id;
            if(await Person(from)!=plan.From||await Person(to,true)!=plan.To||StoreDb.Busy(from)||StoreDb.Busy(to))
                throw new Fault(409,"Физлицо изменилось или занято. Повторите проверку");
            var selected=plan.Rows.Where(r=>r.Blocked=="").ToArray();
            var rows=await Rows(from,to,selected.Select(r=>r.Id).ToHashSet());
            List<Work> items=[];
            foreach(var r in selected){
                if(!rows.Contains(r))throw new Fault(409,"Состояние ресурса изменилось");
                items.Add(await Prepare(r,from,to));
            }
            var id=StoreDb.Enqueue(new("Manual",db.Actor,personClass,from,to,"",
                new(FromVersion:plan.From.Version,ToVersion:plan.To.Version),items,key));
            return Results.Json(new{id},statusCode:202);
        }finally{Robot.Gate.Release();}
    }
}
