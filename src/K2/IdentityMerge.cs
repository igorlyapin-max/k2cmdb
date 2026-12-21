using System.Text.Json;
using System.Text.Json.Nodes;

// CMDBuild has no transaction across these REST calls. Pending is a durable
// barrier for the worker until all writes succeed or an operator reconciles them.
sealed class IdentityMerge
{
    const string Journal="K2IdentityMerge";
    readonly Dictionary<string,JsonObject> observations;
    readonly ILookup<string,JsonObject> cases;
    readonly Identities index;
    readonly Dictionary<IdentityGroup,object> views=[];

    public static async Task<HashSet<string>> Pending(Cmdb db,JsonObject[] people){
        HashSet<string> keys=[],ids=[];
        foreach(var row in await db.Cards(Journal)){
            var entry=Cmdb.Payload(row);
            if(entry.S("state") is "Done" or "Resolved")continue;
            keys.UnionWith(entry.Rows("participants").Select(p=>p.S("key")));
            ids.UnionWith(entry.Rows("cards").Select(c=>c.S("id")));
        }
        foreach(var card in people.Where(c=>ids.Contains(c.S("_id"))))keys.Add(card.S("HrExternalId"));
        return keys;
    }
    public IdentityMerge(Identities index,Dictionary<string,JsonObject> observations,JsonObject[] allCases){
        this.index=index;
        this.observations=observations;
        cases=allCases.Where(c=>c.S("CaseStatus")!="Cancelled").ToLookup(c=>c.S("PersonGID"));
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
        if(keys.Any(index.Invalid.Contains)||cards.Any(c=>c.S("HrEntityType")!="Person"||c.S("HrMappingProfile")!="Person"))
            throw new Fault(409,"Сначала устраните противоречия источника или привязки");
        if(from==to&&duplicates.Length==0&&keys.All(k=>index.Rows.GetValueOrDefault(k).S("PrimaryGID")==primary))
            return new{writes=0};
        var waiting=keys.SelectMany(k=>cases[k]).ToArray();
        if(waiting.Any(c=>c.S("CaseStatus")!="Waiting"||!c.S("CaseId").StartsWith("K2-"))||
            waiting.Length>0&&!q.Yes("cancelWaiting"))throw Review();
        var caseIds=waiting.Select(c=>c.S("CaseId")).ToHashSet();
        var cardIds=cards.Select(c=>c.S("_id")).ToHashSet();
        if((await db.Cards("HrSubstitutionCase")).Any(c=>
            (keys.Contains(c.S("OriginalPersonGID"))||keys.Contains(c.S("SubstitutePersonGID")))&&
            c.S("CaseStatus") is "Pending" or "Active" or "Manual"))throw Review();
        if((await db.Cards("HrRelationTransferLog")).Any(l=>caseIds.Contains(l.S("CaseId"))||
            l.S("Result")=="Pending"&&(cardIds.Contains(l.S("OldTargetCardId"))||cardIds.Contains(l.S("NewTargetCardId")))))throw Review();
        var logs=await db.Cards("HrObjectInvalidationLog");
        if(logs.Any(l=>l.S("Result")=="Pending"&&cardIds.Contains(l.S("CardId"))))throw Review();
        var separator=waiting.Length==0?"":(await db.Settings()).S("InactiveReasonSeparator");
        var restore=new Dictionary<string,(JsonObject Log,JsonObject Patch)>();
        foreach(var c in waiting){
            var entries=logs.Where(l=>l.S("CaseId")==c.S("CaseId")).ToArray();
            if(entries.Length!=1||entries[0].S("ClassName")!=entity.ClassName||entries[0].S("Result")!="Done")throw Review();
            var log=entries[0];
            var owner=cards.SingleOrDefault(p=>p.S("_id")==log.S("CardId")&&p.S("HrExternalId")==c.S("PersonGID"));
            if(owner==null||owner.Yes("HrRobotExcluded"))throw Review();
            var patch=Offboarding.Restoration(owner,log,entity.Flag,entity.Reason,separator);
            if(patch==null||!restore.TryAdd(owner.S("_id"),(log,patch)))throw Review();
        }
        async Task Check(string cls,JsonObject original){
            var current=await db.Card(cls,original.S("_id"));
            if(original.S("_beginDate")==""||current.S("_beginDate")!=original.S("_beginDate")||
                current.S("HrExternalId")!=original.S("HrExternalId"))throw Stale();
        }
        foreach(var c in cards)await Check(entity.ClassName,c);
        foreach(var c in waiting)await Check("HrOffboardingCase",c);
        var before=Observation.Combine(observations,keys);
        var op=Guid.NewGuid().ToString("N");
        var started=DateTime.UtcNow;
        var cancelled=new List<string>();
        object Entry(string state)=>new{state,actor,started,updated=DateTime.UtcNow,primary,cardId=id,
            participants=keys.Select(k=>new{key=k}),cards=cards.Select(c=>new{id=c.S("_id"),key=c.S("HrExternalId")}),
            waiting=caseIds,cancelled};
        var journal=await db.Store(Journal,op,Entry("Pending"));
        foreach(var c in cards){
            var patch=new JsonObject();
            if(restore.TryGetValue(c.S("_id"),out var mark))patch=mark.Patch;
            if(c!=card&&!c.Yes("HrRobotExcluded"))patch["HrRobotExcluded"]=true;
            if(patch.Count==0)continue;
            await Check(entity.ClassName,c);
            await db.Save(entity.ClassName,patch,c.S("_id"));
            if(mark.Log!=null)await db.Save("HrObjectInvalidationLog",new(){["Result"]="Reversed"},mark.Log.S("_id"));
        }
        foreach(var c in waiting){
            await Check("HrOffboardingCase",c);
            await db.Save("HrOffboardingCase",new(){["CaseStatus"]="Cancelled",["UpdatedAt"]=DateTime.UtcNow,
                ["Reason"]="Объединение физлиц "+op},c.S("_id"));
            cancelled.Add(c.S("CaseId"));
            await db.Store(Journal,op,Entry("Pending"),journal.S("_id"));
        }
        await Observation.Consolidate(db,observations,keys,primary,before);
        var writes=await index.Persist(db,new(keys,[card],false,false),card,manual:true);
        await db.Store(Journal,op,Entry("Done"),journal.S("_id"));
        return new{writes,operation=op,cancelled};
    }
}
