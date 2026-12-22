using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;

record Work(ResourceRow Row,JsonObject Patch,JsonObject? Before=null,string? Key=null,string Action="");
record MergeData(string Primary,string[] Keys,JsonObject[] Aliases,string[] Cancel,Observation? Observation);
record JobContext(string SourceKey="",string TargetKey="",string FromVersion="",string ToVersion="",MergeData? Merge=null,
    string Position="",string Hire="",string Legal="",MergeScope? Scope=null,bool Reviewed=false,
    Observation? Employment=null,string[]? Keys=null);
record Batch(string Kind,string Actor,string People,string From,string To,string CaseId,JobContext Context,List<Work> Items,
    string? RequestKey=null);

partial class Store
{
    public const string OpenJobs="state NOT IN ('Completed','Cancelled')";
    public const string Runnable="state IN ('Ready','Running','RetryPending','Verifying') AND nextRetry<=unixepoch()";
    public HashSet<string> PendingKeys(){
        HashSet<string> keys=[];
        foreach(var j in Query("SELECT context FROM OperationBatches WHERE kind IN ('Merge','Consolidate') AND "+OpenJobs))
            if(Decode<JobContext>(j.S("context")).Merge is {} merge)keys.UnionWith(merge.Keys);
        return keys;
    }
    public HashSet<string> ReservedKeys(string cls)=>Query("""
        SELECT DISTINCT json_extract(i.snapshot,'$.key') AS hr FROM OperationItems i
        JOIN OperationBatches b ON b.id=i.batch WHERE b.kind='Consolidate' AND b.people=$0
        AND i.class=$0 AND b.state NOT IN ('Completed','Cancelled')
        """,cls).Select(r=>r.S("hr")).Where(k=>k!="").ToHashSet();
    public bool Busy(string id)=>Query("""
        SELECT 1 FROM OperationBatches b WHERE (fromId=$0 OR toId=$0 OR (kind='Consolidate'
        AND EXISTS(SELECT 1 FROM OperationItems i WHERE i.batch=b.id AND i.card=$0)))
        AND NOT(kind='Return' AND state='RequiresReview') AND
        """+" "+OpenJobs,id).Length!=0;
    public static string Insert(SqliteConnection c,Batch b){
        var id=Guid.NewGuid().ToString("N");
        c.Exec("""
            INSERT INTO OperationBatches(id,kind,actor,people,fromId,toId,caseId,context,total,state,created,updated,requestKey)
            VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8,'Ready',$9,$9,$10)
            """,id,b.Kind,b.Actor,b.People,b.From,b.To,b.CaseId,Encode(b.Context),b.Items.Count,Now,b.RequestKey);
        foreach(var work in b.Items){
            var r=work.Row;
            // A substitute cannot pass on an assignment that still belongs to an active return plan.
            if(c.Query("""
                SELECT 1 FROM OperationItems i JOIN OperationBatches o ON i.batch=o.id
                LEFT JOIN SubstitutionCases s ON s.CaseId=o.caseId
                WHERE i.class=$0 AND i.card=$1 AND o.id<>$2 AND (
                    (o.state NOT IN ('Completed','Cancelled') AND NOT (o.kind='Return' AND o.state='RequiresReview' AND i.state IN ('Completed','Skipped'))) OR
                    (o.kind='Substitute' AND s.CaseStatus='Active' AND NOT ($3='Return' AND s.CaseId=$4)))
                LIMIT 1
                """,r.ClassName,r.CardId,id,b.Kind,b.CaseId).Length!=0)
                throw new Fault(409,"Ресурс занят незавершённой операцией или замещением");
            c.Exec("""
                INSERT INTO OperationItems(batch,class,card,domain,relation,ref,name,snapshot,state)
                VALUES($0,$1,$2,$3,$4,$5,$6,$7,'Pending')
                """,id,r.ClassName,r.CardId,r.Domain,r.Id,r.Reference,r.Name,Encode(work));
        }
        if(c.Query("SELECT count(*) AS n FROM OperationItems WHERE batch=$0",id)[0].S("n")!=b.Items.Count.ToString())
            throw new Fault(409,"Неполное задание");
        if(b.Context.Merge is {} merge)c.Exec("INSERT INTO IdentityMerges VALUES($0,$1,$2,$3)",id,merge.Primary,b.Actor,Now);
        if(b.Kind is "Transfer" or "Invalidate")
            c.Exec("UPDATE OffboardingCases SET CaseStatus='Processing',JobId=$1,Successor=$2,DecisionAt=$3,_beginDate=$3 WHERE CaseId=$0",
                b.CaseId,id,b.Context.TargetKey,Now);
        if(b.Kind is "Substitute" or "Return")c.Exec("UPDATE SubstitutionCases SET JobId=$1,CaseStatus=$2,_beginDate=$3 WHERE CaseId=$0",
            b.CaseId,id,b.Kind=="Return"?"Returning":"Processing",Now);
        return id;
    }
    public string Enqueue(Batch b){Check();return Write(c=>Insert(c,b));}
    public JsonObject Job(string id)=>Query("SELECT * FROM OperationBatches WHERE id=$0",id).SingleOrDefault()??throw new Fault(404,"Задание не найдено");
    public JsonObject[] Items(string id)=>Query("SELECT * FROM OperationItems WHERE batch=$0 ORDER BY id",id);
    public void Progress(string id,string state,string error="",int delay=0)=>Exec("""
        UPDATE OperationBatches SET state=$1,error=$2,updated=$3,nextRetry=unixepoch()+$4,
        tries=tries+CASE WHEN $4>0 THEN 1 ELSE 0 END,
        completed=(SELECT count(*) FROM OperationItems WHERE batch=$0 AND state IN ('Completed','Skipped')),
        conflicts=(SELECT count(*) FROM OperationItems WHERE batch=$0 AND state='Conflict') WHERE id=$0 AND state!='Paused'
        """,id,state,error,Now,delay);
    public void Finish(JsonObject job,JobContext context,Batch? more=null)=>Write(c=>{
        var id=job.S("id");
        var cid=job.S("caseId");
        if(c.Exec("""
            UPDATE OperationBatches SET state='Completed',completed=total,conflicts=0,error='',updated=$1
            WHERE id=$0 AND state='Verifying' AND total=(SELECT count(*) FROM OperationItems WHERE batch=$0 AND state IN ('Completed','Skipped'))
            """,id,Now)!=1)throw new Fault(409,"Остались незавершённые операции");
        if(more!=null){Insert(c,more);return 0;}
        switch(job.S("kind")){
            case "Transfer":case "Invalidate":case "Restore":
                var status=job.S("kind") switch{"Transfer"=>"Transferred","Restore"=>"Cancelled",_=>"Invalidated"};
                if(job.S("kind")=="Restore"){
                    var old=c.Query("SELECT CaseStatus FROM OffboardingCases WHERE CaseId=$0",cid).Single().S("CaseStatus");
                    if(old is "Transferred" or "Invalidated")status="Returned";
                    if(context.Employment!=null){
                        Observe(c,context.SourceKey,context.Employment);
                        foreach(var key in context.Keys??[])
                            if(key!=context.SourceKey)Observe(c,key,new([],0,context.SourceKey));
                    }
                }
                c.Exec("UPDATE OffboardingCases SET CaseStatus=$1,Review=NULL,_beginDate=$2 WHERE CaseId=$0",cid,status,Now);
                break;
            case "Substitute":case "Return":
                c.Exec("UPDATE SubstitutionCases SET CaseStatus=$1,_beginDate=$2 WHERE CaseId=$0",cid,job.S("kind")=="Return"?"Closed":"Active",Now);
                break;
            case "Consolidate" when context.Merge!=null:
            case "Merge":
                var merge=context.Merge!;
                foreach(var alias in merge.Aliases)SaveAlias(c,alias);
                foreach(var old in merge.Cancel)c.Exec("UPDATE OffboardingCases SET CaseStatus='Cancelled',Reason=$1,_beginDate=$2 WHERE CaseId=$0",old,"Объединение "+id,Now);
                if(merge.Observation!=null){
                    Observe(c,merge.Primary,merge.Observation);
                    foreach(var k in merge.Keys.Where(k=>k!=merge.Primary))Observe(c,k,new Observation([],0,merge.Primary));
                }
                break;
        }
        return 0;
    });
    public void Prune(int days)=>Exec("""
        DELETE FROM OperationItems WHERE batch IN (SELECT b.id FROM OperationBatches b
        WHERE b.state IN ('Completed','Cancelled') AND unixepoch(b.updated)<unixepoch()-86400*$0
        AND NOT EXISTS(SELECT 1 FROM OffboardingCases o WHERE o.CaseId=b.caseId AND (o.CaseStatus IN ('Waiting','Processing','Manual')
            OR (o.MarkId=b.id AND o.CaseStatus IN ('Transferred','Invalidated'))))
        AND NOT EXISTS(SELECT 1 FROM SubstitutionCases s WHERE s.CaseId=b.caseId AND s.CaseStatus NOT IN ('Closed','Cancelled')))
        """,Math.Max(1,days));
    public JsonObject Status(){
        Check();
        var data=Query("""
            SELECT count(*) AS pending,coalesce(sum(state='RequiresReview'),0) AS conflicts,
            coalesce(unixepoch()-min(unixepoch(created)),0) AS oldestSeconds FROM OperationBatches WHERE
            """+" "+OpenJobs)[0];
        data["ready"]=true;
        return data;
    }
    public static void MapJobs(WebApplication app){
        var api=app.MapGroup("/api/v1/jobs");
        api.AddEndpointFilter(async(inv,next)=>{
            var ctx=inv.HttpContext;
            if(ctx.Request.Query["admin"]=="1"){
                ctx.RequestServices.GetRequiredService<AdminAuth>().Require(ctx,admin:true);
            }else{
                var db=ctx.RequestServices.GetRequiredService<Cmdb>();
                await db.Login(ctx);
                if(db.Actor==""||ctx.Request.Method!="GET")throw new Fault(403,"Нет доступа");
            }
            return await next(inv);
        });
        static JsonObject[] Visible(Store store,Cmdb db,HttpContext ctx,string? id=null){
            var actor=ctx.Request.Query["admin"]=="1"?"":db.Actor;
            var from=ctx.Request.Query["from"].ToString();
            return store.Query("""
              SELECT id,kind,fromId AS "from",toId AS "to",state,total,completed,conflicts,created,error,actor
              FROM OperationBatches WHERE ($0='' OR (actor=$0 AND kind='Manual')) AND ($1='' OR fromId=$1)
              AND ($2 IS NULL OR id=$2) AND ($3='' OR state=$3)
              AND ($4='' OR instr(lower(id||' '||actor||' '||kind||' '||fromId||' '||toId),lower($4))>0)
              ORDER BY state IN ('Completed','Cancelled'),created DESC,id LIMIT $5 OFFSET $6
              """,actor,from,id,id==null?ctx.Request.Query["state"].ToString():"",
                id==null?ctx.Request.Query["q"].ToString().Trim():"",
                int.TryParse(ctx.Request.Query["limit"],out var limit)?Math.Clamp(limit,1,501):500,
                int.TryParse(ctx.Request.Query["start"],out var offset)?Math.Max(0,offset):0);
        }
        api.MapGet("",(Store store,Cmdb db,HttpContext ctx)=>Visible(store,db,ctx));
        api.MapPost("/{id}/reconcile",Reconcile.Handle);
        api.MapPost("/{id}/replan",Reconcile.Handle);
        api.MapGet("/{id}",(Store store,Cmdb db,HttpContext ctx,string id)=>Visible(store,db,ctx,id).SingleOrDefault()??throw new Fault(404,"Нет задания"));
        api.MapGet("/{id}/items",(Store store,Cmdb db,HttpContext ctx,string id)=>{
            if(Visible(store,db,ctx,id).Length==0)throw new Fault(404,"Нет задания");
            return store.Query("SELECT id,name,domain,state,error,attempts FROM OperationItems WHERE batch=$0 ORDER BY id",id);
        });
        api.MapPost("/{id}/{action}",(Store store,string id,string action)=>{
            var condition=action switch{
                "pause"=>"state IN ('Ready','Running','RetryPending','Verifying')",
                "resume"=>"state='Paused'",
                "retry"=>"state IN ('RequiresReview','RetryPending')",
                _=>throw new Fault(404,"Нет действия")};
            if(store.Exec("UPDATE OperationBatches SET state=$1,nextRetry=0,updated=$2 WHERE id=$0 AND "+condition,
                id,action=="pause"?"Paused":"Ready",Now)!=1)throw new Fault(409,"Состояние задания изменилось");
            return new{id};
        });
    }
}
