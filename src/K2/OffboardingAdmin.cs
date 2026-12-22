using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;

static class OffboardingAdmin
{
    record Confirmation(string Login,string State);
    public static string Facts(Job[] proof,Job[] jobs,Snapshot hr,JsonObject open)=>Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Store.Encode(new{proof,jobs,position=hr.Active.Where(j=>j.Position==open.S("PositionGID"))}))));
    public static bool Valid(JsonObject open,JsonObject batch,Snapshot hr,Identities identities,
        Dictionary<string,JsonObject> observations,Job[] proof,DateOnly day){
        var context=Store.Decode<JobContext>(batch.S("context"));
        var group=identities.Group(context.SourceKey);
        var decision=Offboarding.Decide(hr,context.SourceKey,Observation.Combine(observations,group.Keys),
            day,DateOnly.Parse(open.S("WaitUntil")),identities,proof);
        return batch.S("kind")=="Invalidate"?decision.State=="Expired":decision.Successor==context.TargetKey&&
            hr.Active.Any(j=>j.Person==context.TargetKey&&j.Position==context.Position&&j.Legal==context.Legal&&
                j.Hire.ToString("yyyy-MM-dd")==context.Hire);
    }
    public static async Task<IResult> Resolve(string id,JsonObject q,HttpContext ctx,AdminAuth auth,Cmdb db,
        Profiles profiles,Source source,WidgetTickets tickets,IConfiguration config,IHostEnvironment env){
        var actor=auth.Require(ctx,admin:true).Account.Login;
        await db.LoginSchema(ctx);
        if(!await Robot.Gate.WaitAsync(0))throw new Fault(409,"Выполняется обработка");
        try{
            var store=db.StoreDb;
            var open=store.Cases().SingleOrDefault(c=>c.S("CaseId")==id)??throw new Fault(404,"Кейс не найден");
            var code=open.S("Review");
            var interrupted=code=="InterruptedDecision";
            if(!interrupted&&code is not ("DecisionCorrected" or "ReturnAfterDismissal"))throw new Fault(409,"Нет открытого конфликта");
            var key=open.S("PersonGID");
            var entity=(await profiles.Config()).Entities["Person"];
            var observations=store.Observations();
            var hr=await source.Read(true,observations.Values.SelectMany(r=>Observation.Read(r).Jobs));
            var identities=await Identities.Load(db,hr,entity.ClassName);
            var group=identities.Group(key);
            if(group.Conflict||hr.InfoUnavailable)throw new Fault(409,"Не подтверждена идентичность физлица");
            var card=group.Card;
            if(card==null||card.S("HrExternalId")!=key||card.Yes("HrRobotExcluded")||!interrupted&&store.Busy(card.S("_id"))||
                card.S("_beginDate")==""||!card.ContainsKey(entity.Flag)||!card.ContainsKey(entity.Reason))
                throw new Fault(409,"Проверьте привязку и задания физлица");
            var jobs=hr.Active.Where(j=>group.Keys.Contains(j.Person)).DistinctBy(j=>j.Key).ToArray();
            var day=env.IsDevelopment()&&DateOnly.TryParse(config["Worker:TestDate"],out var date)?date:Robot.Today(config);
            var proof=store.RefreshEvidence(id,hr,Observation.Combine(observations,group.Keys),group.Keys,day,false);
            if(code=="ReturnAfterDismissal"&&jobs.Length==0)throw new Fault(409,"Повторный приём не подтверждён");
            var facts=Facts(proof,jobs,hr,open);
            var resources=new List<object>();
            JsonObject? batch=null;
            if(interrupted){
                batch=store.Job(open.S("JobId"));
                if(batch.S("kind") is not ("Transfer" or "Invalidate")||batch.S("caseId")!=id||
                   batch.S("fromId")!=card.S("_id")||batch.S("state") is not ("RequiresReview" or "Paused" or "RetryPending")||
                   Valid(open,batch,hr,identities,observations,proof,day))
                    throw new Fault(409,"Проверьте состояние задания и актуальность решения HR");
                foreach(var item in store.Items(batch.S("id"))){
                    var work=Store.Decode<Work>(item.S("snapshot"));
                    var row=work.Row;
                    var current=await db.Card(row.ClassName,row.CardId);
                    var links=(await db.Relations(row.ClassName,row.CardId)).Where(l=>row.Domain==""||l.S("_type")==row.Domain)
                        .Select(l=>new{owner=l.S("_destinationId"),domain=l.S("_type"),version=l.S("_beginDate")}).ToArray();
                    resources.Add(new{row.ClassName,row.CardId,row.Domain,version=current.S("_beginDate"),links,
                        fields=work.Patch.Select(p=>p.Key).Where(k=>!k.StartsWith('_')).ToDictionary(k=>k,k=>current.S(k))});
                }
                if(resources.Count!=int.Parse(batch.S("total")))throw new Fault(409,"Неполный список ресурсов");
            }
            var state=Store.Encode(new{id,code,facts,group.Keys,open,card,resources,batch});
            if(!q.Yes("confirm"))return Results.Json(new{
                code,resources,cardId=card.S("_id"),active=jobs.Length>0,inactive=card.Yes(entity.Flag),reason=card.S(entity.Reason),
                last=proof.Select(p=>p.Last).Max(),token=tickets.Issue(db,new Confirmation(actor,state))});
            if(tickets.Take<Confirmation>(db,q.S("token"))!=new Confirmation(actor,state))
                throw new Fault(409,"Данные изменились. Повторите проверку");
            store.Write(c=>{
                var status=open.S("CaseStatus");
                if(batch!=null){
                    if(c.Exec("UPDATE OperationBatches SET state='Cancelled',updated=$1,error=$2 WHERE id=$0 AND state=$3",
                        batch.S("id"),Store.Now,"Разобрано администратором: "+actor,batch.S("state"))!=1)
                        throw new Fault(409,"Задание изменилось");
                    status="Manual";
                }
                if(code=="ReturnAfterDismissal"){
                    status=status is "Transferred" or "Invalidated"?"Returned":"Cancelled";
                    Store.Observe(c,key,new(jobs,hr.Active.Count(j=>j.Position==jobs[0].Position)));
                    foreach(var alias in group.Keys.Where(k=>k!=key))Store.Observe(c,alias,new([],0,key));
                }
                if(c.Exec("""
                    UPDATE OffboardingCases SET CaseStatus=$1,Review=NULL,Resolution=$2,Reason=$3,_beginDate=$4
                    WHERE CaseId=$0 AND Review=$5
                    """,id,status,facts,"Сверено вручную: "+actor,Store.Now,code)!=1)throw new Fault(409,"Кейс изменился");
                c.Exec("DELETE FROM Conflicts WHERE id=$0 AND code=$1",card.S("_id"),code);
                return 0;
            });
            return Results.Json(new{id});
        }finally{Robot.Gate.Release();}
    }
}
