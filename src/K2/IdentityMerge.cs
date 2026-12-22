using System.Text.Json;
using System.Text.Json.Nodes;

// CMDBuild has no transaction across these REST calls. Pending is a durable
// barrier for the worker until all writes succeed or an operator reconciles them.
sealed class IdentityMerge
{
    readonly Dictionary<string,JsonObject> observations;
    readonly ILookup<string,JsonObject> cases;
    readonly Identities index;
    readonly Dictionary<IdentityGroup,object> views=[];

    public IdentityMerge(Identities index,Dictionary<string,JsonObject> observations,JsonObject[] allCases){
        this.index=index;
        this.observations=observations;
        cases=allCases.Where(c=>c.S("CaseStatus") is "Waiting" or "Processing" or "Manual").ToLookup(c=>c.S("PersonGID"));
    }
    public object View(IdentityGroup group){
        if(views.TryGetValue(group,out var view))return view;
        return views[group]=new{
            participants=group.Keys.Select(key=>new{key,version=index.Rows.GetValueOrDefault(key).S("_beginDate"),
                observation=observations.GetValueOrDefault(key).S("_beginDate"),fact=index.Evidence[key]}).ToArray(),
            cards=group.Cards.OrderBy(c=>c.S("_id")).Select(c=>new{id=c.S("_id"),key=c.S("HrExternalId"),
                version=c.S("_beginDate"),excluded=c.Yes("HrRobotExcluded")}).ToArray(),
            cases=group.Keys.SelectMany(k=>cases[k]).OrderBy(c=>c.S("_id")).Select(c=>new{
                id=c.S("CaseId"),key=c.S("PersonGID"),version=c.S("_beginDate"),status=c.S("CaseStatus"),until=c.S("WaitUntil")}).ToArray()
        };
    }
    static Fault Stale()=>new(409,"Состав группы, карточки или кейсы изменились. Повторите проверку");
    static Fault Review()=>new(409,"Нужен ручной разбор увольнения, замещения или незавершённой операции");

    public async Task<object> Confirm(JsonObject q,Cmdb db,EntitySetup entity,string actor){
        var key=q.S("personGID");
        var id=Cmdb.Id(q.S("cardId"));
        var card=index.People.SingleOrDefault(c=>c.S("_id")==id);
        var primary=card.S("HrExternalId");
        if(card==null||card.Yes("HrRobotExcluded")||primary==""||
           !index.Groups.TryGetValue(key,out var from)||!index.Groups.TryGetValue(primary,out var to)||
           !to.Cards.Contains(card))throw Stale();
        var expected=new{source=View(from),target=View(to)};
        if(!JsonNode.DeepEquals(q["expected"],JsonSerializer.SerializeToNode(expected,JsonSerializerOptions.Web)))throw Stale();
        var keys=from.Keys.Union(to.Keys).ToArray();
        var cards=from.Cards.Union(to.Cards).ToArray();
        var duplicates=cards.Where(c=>c!=card).ToArray();
        if(q["duplicates"] is not JsonArray duplicateIds||
            !duplicateIds.Select(n=>n?.ToString()).ToHashSet().SetEquals(duplicates.Select(c=>c.S("_id"))))throw Stale();
        if(keys.Any(index.Invalid.Contains))
            throw new Fault(409,"Сначала устраните противоречия источника или привязки");
        if(from==to&&duplicates.Length==0&&keys.All(k=>index.Rows.GetValueOrDefault(k).S("PrimaryGID")==primary))
            return new{writes=0};
        var waiting=keys.SelectMany(k=>cases[k]).ToArray();
        if(waiting.Any(c=>c.S("CaseStatus")!="Waiting"||!c.S("CaseId").StartsWith("K2-"))||
            waiting.Length>0&&!q.Yes("cancelWaiting"))throw Review();
        var store=db.StoreDb;
        if(cards.Any(c=>store.Busy(c.S("_id")))||store.Subs().Any(c=>
            (keys.Contains(c.S("OriginalPersonGID"))||keys.Contains(c.S("SubstitutePersonGID")))&&
            c.S("CaseStatus") is not ("Closed" or "Cancelled")))throw Review();
        if(!db.WorkerConfigured)throw new Fault(503,"Настройте подключение робота для восстановления операций");
        List<Work> steps=[];
        foreach(var c in cards){
            if(c!=card&&(await db.Relations(entity.ClassName,c.S("_id"))).Length>0)
                throw new Fault(409,"На дубликате есть ссылки. Используйте мастер объединения карточек");
            var current=await db.Card(entity.ClassName,c.S("_id"));
            if(c.S("_beginDate")==""||current.S("_beginDate")!=c.S("_beginDate")||
               current.S("HrExternalId")!=c.S("HrExternalId"))throw Stale();
            JsonObject patch=[];
            var open=waiting.SingleOrDefault(w=>w.S("PersonGID")==c.S("HrExternalId"));
            if(open!=null){
                if(c.Yes("HrRobotExcluded")||open.S("JobId")!="")throw Review();
                patch=Processing.Restore(store,c,open).Patch;
            }
            if(c!=card&&!c.Yes("HrRobotExcluded"))patch["HrRobotExcluded"]=true;
            steps.Add(Processing.Change(c,patch));
        }
        if(waiting.Any(w=>!cards.Any(c=>c.S("HrExternalId")==w.S("PersonGID"))))throw Review();
        var aliases=index.Changes(new(keys,[card],false,false),card,manual:true);
        var data=new MergeData(primary,keys,aliases.ToArray(),waiting.Select(w=>w.S("CaseId")).ToArray(),Observation.Combine(observations,keys));
        var op=store.Enqueue(new("Merge",actor,entity.ClassName,id,"","",new(Merge:data),steps));
        return new{operation=op};
    }
}
