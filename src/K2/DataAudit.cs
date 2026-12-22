using System.Text.Json.Nodes;

sealed partial class DataAudit(IServiceScopeFactory scopes,Store store,ILogger<DataAudit> log):BackgroundService
{
    const string Root="/audit/data";
    public static void Register(IServiceCollection services){
        services.AddSingleton<DataAudit>();
        services.AddHostedService<DataAudit>(sp=>sp.GetRequiredService<DataAudit>());
    }
    public static void Init(Store store)=>store.Write(c=>{
        c.Exec("""
            CREATE TABLE IF NOT EXISTS AuditSchedule(id INTEGER PRIMARY KEY,enabled INTEGER NOT NULL,hours INTEGER NOT NULL,nextAt INTEGER);
            INSERT OR IGNORE INTO AuditSchedule VALUES(1,0,24,NULL);
            CREATE TABLE IF NOT EXISTS AuditRuns(id INTEGER PRIMARY KEY,actor TEXT,state TEXT,created TEXT,finished TEXT,
                scanned INTEGER DEFAULT 0,types INTEGER DEFAULT 0,found INTEGER DEFAULT 0,error TEXT);
            CREATE UNIQUE INDEX IF NOT EXISTS auditBusy ON AuditRuns((1)) WHERE state IN ('Ready','Running');
            CREATE TABLE IF NOT EXISTS AuditFindings(id INTEGER PRIMARY KEY AUTOINCREMENT,runId INTEGER NOT NULL,type TEXT,className TEXT,
                kind TEXT,card TEXT,name TEXT,other TEXT,otherName TEXT,hr TEXT,score INTEGER,reason TEXT,
                excluded INTEGER,otherExcluded INTEGER,bound TEXT,otherBound TEXT,fingerprint TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS auditPage ON AuditFindings(runId,score DESC,id);
            CREATE TABLE IF NOT EXISTS AuditRejections(fingerprint TEXT PRIMARY KEY,actor TEXT,time TEXT,reason TEXT);
            UPDATE AuditRuns SET state='Interrupted',finished=$0 WHERE state='Running';
            DELETE FROM AuditFindings WHERE runId NOT IN (SELECT max(id) FROM AuditRuns WHERE state='Completed' HAVING count(*)>0);
            """,Store.Now);
        return 0;
    });
    static string Actor(HttpContext ctx,AdminAuth auth)=>auth.Require(ctx,admin:true).Account.Login;
    public static void Map(RouteGroupBuilder console){
        var group=console.MapGroup(Root);
        group.MapGet("/status",(DataAudit audit)=>audit.Status());
        group.MapPut("/settings",(DataAudit audit,JsonObject q)=>audit.Configure(q));
        static IResult Start(DataAudit audit,HttpContext ctx,AdminAuth auth){
            var id=audit.Enqueue(Actor(ctx,auth),false);
            if(id==0)throw new Fault(409,"Аудит уже запущен");
            return Results.Json(new{id},statusCode:202);
        }
        console.MapPost(Root,Start);
        group.MapPost("/run",Start);
        console.MapGet("/audit/findings",(DataAudit audit,HttpContext ctx)=>audit.Find(ctx.Request.Query));
        console.MapPost("/audit/dismiss",(DataAudit audit,JsonObject q,HttpContext ctx,AdminAuth auth)=>{
            if(!long.TryParse(q.S("id"),out var id)||id<=0)throw new Fault(422,"Укажите номер результата");
            return audit.Reject(id,q,Actor(ctx,auth));
        });
        group.MapGet("/findings",(DataAudit audit,HttpContext ctx)=>audit.Find(ctx.Request.Query));
        group.MapPost("/findings/{id:long}/reject",(DataAudit audit,long id,JsonObject q,HttpContext ctx,AdminAuth auth)=>
            audit.Reject(id,q,Actor(ctx,auth)));
    }
    object Status()=>store.Read(c=>new{
        settings=c.Query("SELECT enabled,hours,nextAt FROM AuditSchedule WHERE id=1").Single(),
        latest=c.Query("SELECT * FROM AuditRuns ORDER BY id DESC LIMIT 1").SingleOrDefault(),
        published=c.Query("SELECT * FROM AuditRuns WHERE state='Completed' ORDER BY id DESC LIMIT 1").SingleOrDefault(),
        types=Spec.All.ToDictionary(t=>t.Key,t=>t.Value.Label)
    });
    object Configure(JsonObject q){
        if(q["enabled"] is not JsonValue v||!v.TryGetValue<bool>(out var enabled)||
            q["hours"] is not JsonValue h||!h.TryGetValue<int>(out var hours)||hours is <1 or >8760)
            throw new Fault(422,"Укажите режим и интервал от 1 до 8760 часов");
        store.Exec("UPDATE AuditSchedule SET enabled=$0,hours=$1,nextAt=CASE WHEN $0 THEN unixepoch()+3600*$1 END WHERE id=1",enabled,hours);
        return Status();
    }
    static int Number(IQueryCollection q,string key,int fallback,int min,int max){
        if(!q.ContainsKey(key))return fallback;
        return int.TryParse(q[key],out int n)&&n>=min&&n<=max?n:throw new Fault(400,"Недопустимый параметр "+key);
    }
    object Find(IQueryCollection q){
        int offset=Number(q,"offset",0,0,int.MaxValue),limit=Number(q,"limit",30,1,100);
        var filter=q["state"].ToString();
        if(filter is not ("" or "open" or "rejected" or "all"))throw new Fault(400,"Неизвестный статус");
        return store.Read(c=>{
            var run=c.Query("SELECT coalesce(max(id),0) AS id FROM AuditRuns WHERE state='Completed'")[0].S("id");
            if(q.ContainsKey("runId")&&q["runId"].ToString()!=run)throw new Fault(409,"Результаты аудита обновились. Обновите список");
            const string where="""
                 FROM AuditFindings f LEFT JOIN AuditRejections r USING(fingerprint)
                 WHERE f.runId=$0 AND ($1='' OR f.type=$1) AND ($2='' OR f.kind=$2)
                 AND ($3='all' OR ($3='rejected')=(r.fingerprint IS NOT NULL))
                 AND ($4='' OR f.card=$4 OR f.other=$4 OR instr(f.hr,$4)>0 OR instr(f.name,$4)>0 OR instr(f.otherName,$4)>0)
                """;
            object[] args=[run,q["type"].ToString(),q["kind"].ToString(),filter,q["q"].ToString().Trim()];
            var total=int.Parse(c.Query("SELECT count(*) AS n "+where,args)[0].S("n"));
            var items=c.Query("SELECT f.*,r.actor,r.time AS rejectedAt,r.reason AS rejection "+where+
                " ORDER BY f.score DESC,f.id LIMIT $5 OFFSET $6",[..args,limit,offset]);
            return new{runId=long.Parse(run),offset,limit,total,items};
        });
    }
    object Reject(long id,JsonObject q,string actor){
        var reason=q.S("reason").Trim();
        if(reason.Length>500)throw new Fault(422,"Причина длиннее 500 символов");
        if(store.Exec("""
            INSERT OR IGNORE INTO AuditRejections SELECT fingerprint,$2,$3,$4 FROM AuditFindings
            WHERE id=$0 AND ($1='' OR fingerprint=$1) AND runId=(SELECT max(id) FROM AuditRuns WHERE state='Completed')
            """,id,q.S("fingerprint"),actor,Store.Now,reason)!=1)
            throw new Fault(409,"Результат изменился или уже отклонён. Обновите список");
        return new{id};
    }
    long Enqueue(string actor,bool scheduled)=>store.Write(c=>{
        if(scheduled&&c.Query("SELECT 1 FROM AuditSchedule WHERE enabled=1 AND nextAt<=unixepoch()").Length==0)return 0L;
        if(c.Exec("INSERT OR IGNORE INTO AuditRuns(actor,state,created) VALUES($0,'Ready',$1)",actor,Store.Now)==0)return 0L;
        var id=long.Parse(c.Query("SELECT last_insert_rowid() AS id")[0].S("id"));
        if(scheduled)c.Exec("UPDATE AuditSchedule SET nextAt=unixepoch()+3600*hours");
        return id;
    });
    protected override async Task ExecuteAsync(CancellationToken token){
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(2));
        long scheduleCheck=0;
        while(await timer.WaitForNextTickAsync(token)){
            try{
                if(Environment.TickCount64>=scheduleCheck){
                    scheduleCheck=Environment.TickCount64+60000;
                    Enqueue("Scheduler",true);
                }
                var pending=store.Query("SELECT id FROM AuditRuns WHERE state='Ready'").SingleOrDefault();
                if(pending!=null)await Run(pending.S("id"),token);
            }catch(OperationCanceledException) when(token.IsCancellationRequested){break;}
            catch(Exception ex){log.LogError("Data audit unavailable: {Failure}",ex.GetType().Name);}
        }
    }
    async Task Run(string id,CancellationToken token){
        store.Exec("UPDATE AuditRuns SET state='Running' WHERE id=$0",id);
        try{
            store.Check();
            using var scope=scopes.CreateScope();
            var sp=scope.ServiceProvider;
            var db=sp.GetRequiredService<Cmdb>();
            var profiles=await sp.GetRequiredService<Profiles>().All();
            await db.Login();
            var hr=await sp.GetRequiredService<Source>().Read(true);
            int scanned=0,types=0,found=0;
            foreach(var (type,profile) in profiles){
                token.ThrowIfCancellationRequested();
                var cards=await db.Cards(profile.ClassName);
                var identities=type=="Person"?await Identities.Load(db,hr,profile.ClassName,cards):null;
                foreach(var chunk in Compare(profile,cards,hr,identities,token).Chunk(250)){
                    token.ThrowIfCancellationRequested();
                    store.Write(c=>{
                        foreach(var f in chunk)c.Exec("""
                            INSERT INTO AuditFindings(runId,type,className,kind,card,name,other,otherName,hr,score,reason,
                                excluded,otherExcluded,bound,otherBound,fingerprint)
                            VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15)
                            """,id,type,profile.ClassName,f.Kind,f.Left.Id,f.Left.Name,f.Right?.Id,f.Right?.Name,
                            f.Hr,f.Score,f.Reason,f.Left.Excluded,f.Right?.Excluded,f.Left.Bound,f.Right?.Bound,f.Fingerprint);
                        return 0;
                    });
                    found+=chunk.Length;
                }
                scanned+=cards.Length;
                store.Exec("UPDATE AuditRuns SET scanned=$1,types=$2,found=$3 WHERE id=$0",id,scanned,++types,found);
            }
            store.Write(c=>{
                c.Exec("UPDATE AuditRuns SET state='Completed',finished=$1 WHERE id=$0",id,Store.Now);
                c.Exec("DELETE FROM AuditFindings WHERE runId<>$0",id);
                return 0;
            });
            log.LogInformation("Data audit {Run} complete: {Scanned} cards, {Found} findings",id,scanned,found);
        }catch(Exception ex){
            store.Exec("UPDATE AuditRuns SET state=$1,error=$2,finished=$3 WHERE id=$0",id,
                token.IsCancellationRequested?"Interrupted":"Failed","Проверьте доступ робота, схему и выгрузку HR",Store.Now);
            store.Exec("DELETE FROM AuditFindings WHERE runId=$0",id);
            log.LogError("Data audit {Run} failed: {Failure}",id,ex.GetType().Name);
        }
    }
}
