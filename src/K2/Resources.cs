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

class Resources(Cmdb db,Profiles profiles,IConfiguration config,WidgetTickets tickets,ILogger<Resources> logger)
{
    const string Log="HrRelationTransferLog";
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
        business.ExceptWith(Manifest.Current.Technical.Select(t=>t.Name));
        business.RemoveWhere(x=>x.StartsWith("Hr",StringComparison.OrdinalIgnoreCase));
        var filter=(await db.Settings()).S("TransferDomainFilter");
        allowed=(config["Worker:ResponsibilityDomains"]??"K2Responsible").Split(',',StringSplitOptions.TrimEntries)
            .Where(d=>Eligible(filter,d)).ToHashSet();
        loaded=true;
    }
    async Task CheckCases(){
        await Setup();
        var cases=(await db.Cards("HrSubstitutionCase")).Where(c=>c.S("CaseStatus") is "Active" or "Pending" or "Manual").ToArray();
        var subs=cases.Select(c=>c.S("CaseId")).ToHashSet();
        foreach(var c in cases)substituted.Add(c.S("OriginalPersonGID"));
        foreach(var l in await db.Cards("HrObjectInvalidationLog"))
            if(l.S("Result")=="Pending")invalidating.Add((l.S("ClassName"),l.S("CardId")));
        foreach(var l in await db.Cards(Log))
            if(l.S("Result")=="Pending"||subs.Contains(l.S("CaseId"))&&l.S("Result")!="Reversed")
                locked.Add((l.S("SourceClass"),l.S("SourceCardId"),l.S("DomainName")));
        foreach(var c in await db.Cards("HrOffboardingCase"))
            if(c.S("CaseStatus")=="Waiting")busyPeople.Add(c.S("PersonGID"));
        foreach(var alias in await db.Cards(Identities.Class)){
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
    async Task<ResourceRow[]> Rows(string id,string? to=null,HashSet<string>? selected=null){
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

    async Task<string> Move(ResourceRow row,TransferPlan plan,string batch){
        var id=row.CardId;
        var domain=row.Domain;
        var old=plan.From.Id;
        var next=plan.To.Id;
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
        var log=await db.Save(Log,new(){
            ["Initiator"]=db.Actor,["BatchId"]=batch,["CaseId"]="Manual-"+batch,
            ["OperationType"]=row.Reference==""?"ManualDomain":"ManualReference",["ReferenceField"]=row.Reference,
            ["SourceClass"]=cls,["SourceCardId"]=id,["DomainName"]=domain,["OldTargetClass"]=personClass,
            ["OldTargetCardId"]=old,["NewTargetClass"]=personClass,["NewTargetCardId"]=next,
            ["TransferredAt"]=DateTime.UtcNow,["Result"]="Pending",["Notes"]=row.Id});
        var version=row.Updated;
        if(row.Reference!="")version=(await db.Save(cls,new(){[row.Reference]=long.Parse(next)},id)).S("_beginDate");
        else await db.UpdateRelation(domain,row.Id,patch);
        var current=(await db.Relations(cls,id)).Where(l=>l.S("_type")==domain).ToArray();
        if(current.Any(l=>l.S("_destinationId")==old)||current.Count(l=>l.S("_destinationId")==next)!=1||
           row.Reference!=""&&(await db.Card(cls,id)).S(row.Reference)!=next)
            throw new Fault(502,"Не подтверждён перенос");
        await db.Save(Log,new(){["Result"]="Done"},log.S("_id"));
        return version;
    }
    public async Task<object> Apply(JsonObject q){
        if(!await Robot.Gate.WaitAsync(0))throw new Fault(409,"Идёт сверка или перенос");
        try{
            var plan=tickets.Take<TransferPlan>(db,q.S("token"));
            await CheckCases();
            if(await Person(plan.From.Id)!=plan.From||await Person(plan.To.Id,true)!=plan.To)
                throw new Fault(409,"Физлицо изменилось. Повторите проверку");
            var batch=Guid.NewGuid().ToString("N");
            var results=new List<object>();
            var updated=new Dictionary<(string,string),string>();
            foreach(var row in plan.Rows){
                var status="Пропущен";
                var message=row.Blocked;
                if(message=="")try{
                    var actual=(await Rows(plan.From.Id,plan.To.Id,[row.Id])).SingleOrDefault();
                    var resource=(row.ClassName,row.CardId);
                    var expected=row with{Updated=updated.GetValueOrDefault(resource,row.Updated)};
                    if(actual!=expected)throw new Fault(409,"Состояние ресурса изменилось");
                    updated[resource]=await Move(actual,plan,batch);
                    status="Перенесён";
                }catch(Exception ex) when(ex is Fault or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException){
                    status=ex is Fault {Status:409}?"Конфликт":"Ошибка";
                    message=status=="Конфликт"?"Обновите список":"Проверьте связь и журнал переноса";
                    logger.LogWarning("Manual batch {Batch} row failed {ErrorType}",batch,ex.GetType().Name);
                }
                results.Add(new{row.Id,row.Name,row.Domain,status,message});
            }
            return new{batch,results};
        }finally{Robot.Gate.Release();}
    }
}
