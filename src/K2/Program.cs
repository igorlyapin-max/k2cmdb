using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.RateLimiting;

var init=args.Contains("--init-db");
var b=Runtime.Start(args.Where(a=>a!="--init-db"&&a!="--test-schema").ToArray(),5100);
using var storage=new Store(Store.Location(b.Configuration),init);
if(init){
    if(args.Contains("--test-schema")){
        if(!b.Environment.IsDevelopment())throw new InvalidOperationException("Только тестовый стенд");
        storage.SetConfig(TestConfig.Create());
    }
    Console.WriteLine(JsonSerializer.Serialize(new{status="initialized"}));
    return;
}
b.Services.AddSingleton(storage);
DataAudit.Init(storage);
DataAudit.Register(b.Services);
b.Services.AddScoped<Processing>();
b.Services.AddScoped<CardMerge>();
b.Services.AddHostedService<RecoveryWorker>();
b.Services.AddSingleton<Source>();
b.Services.AddScoped<Cmdb>();
b.Services.AddScoped<Schema>();
b.Services.AddSingleton<Deployments>();
b.Services.AddScoped<Profiles>();
b.Services.AddScoped<Imports>();
b.Services.AddSingleton<WidgetTickets>();
b.Services.AddScoped<Resources>();
b.Services.AddScoped<Enrichment>();
b.Services.AddScoped<Robot>();
b.Services.AddSingleton<Providers>();
b.Services.AddSingleton<AdminAuth>();
b.Services.AddRateLimiter(options=>{
    options.RejectionStatusCode=429;
    options.AddFixedWindowLimiter("auth",o=>{o.PermitLimit=60;o.Window=TimeSpan.FromMinutes(1);});
});
b.Services.AddHostedService<Scheduler>();
var app=b.Build();
Runtime.Setup(app);
app.UseRateLimiter();
app.Use(async (ctx,next)=>{
    ctx.Response.Headers.ContentSecurityPolicy="default-src 'self'; frame-ancestors 'self'; base-uri 'none'; object-src 'none'";
    ctx.Response.Headers.XContentTypeOptions="nosniff";
    ctx.Response.Headers["Referrer-Policy"]="no-referrer";
    if(ctx.Request.Path.StartsWithSegments("/api/v1")&&ctx.Request.Method!="GET"&&
        (ctx.Request.Headers["X-K2"]!="1"||!ctx.Request.HasJsonContentType()||
            ctx.Request.Headers.Origin.ToString()!=AdminAuth.Origin(app.Configuration)))
        throw new Fault(403,"Источник запроса не разрешён");
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.Services.GetRequiredService<AdminAuth>().Map(app);
app.Services.GetRequiredService<Deployments>().Map(app);
Store.MapJobs(app);
app.MapGet("/ready",async(Source s)=>{storage.Check();await s.Read();return new{status="ok"};});
app.MapGet("/metrics",()=>{
    var state=storage.Status();
    return Results.Text(Runtime.Metrics()+$"k2_pending {state.S("pending")}\nk2_conflicts {state.S("conflicts")}\nk2_oldest_seconds {state.S("oldestSeconds")}\nk2_retries {storage.Query("SELECT coalesce(sum(tries),0) AS n FROM OperationBatches")[0].S("n")}\n","text/plain");
});
var api=app.MapGroup("/api/v1");
api.AddEndpointFilter(async (inv,next)=>{
    var ctx=inv.HttpContext;
    await ctx.RequestServices.GetRequiredService<Cmdb>().Login(ctx);
    return await next(inv);
});
api.MapGet("/catalog/types",async(Profiles profiles)=>new {types=await profiles.Types(),classes=(await profiles.All()).ToDictionary(x=>x.Key,x=>x.Value.ClassName)});
api.MapGet("/catalog/tree",async(Cmdb db,Source source)=>(await source.Read()).Items.Values
    .Where(i=>db.Visible(i)&&i.Type is "ManagerialUnit" or "AdministrativeUnit").Select(i=>new {i.Type,i.Name,i.Id,parent=i.Fields.S("ParentGID")}));
api.MapPost("/catalog/search",Catalog.Search);
api.MapPost("/catalog/details",async(JsonObject q,Source src,Cmdb db)=>{
    var s=await src.Read();
    var item=s.Get(q.S("type"),q.S("id"));
    if(!db.Visible(item))throw new Fault(403,"Нет доступа к юрлицу");
    var jobs=s.Catalog.Jobs(item).Where(j=>db.Visible(s.Get("Employee",j.Employee))).ToArray();
    var history=s.History.Where(j=>jobs.Any(a=>a.Employee==j.Employee)).ToArray();
    var ids=jobs.Select(j=>j.Employee).Distinct().ToArray();
    List<object> reports=[];
    if(ids.Length>0&&q.Yes("reports")){
        foreach(var path in new[]{"Administrative","Managerial"})
        foreach(var g in await src.Call("Employee.Subordinates."+path,new {EmployeeGIDs=ids}))
        foreach(var p in g.Rows("Positions").SelectMany(x=>x.Rows("Subordinates")))
        foreach(var e in p.Rows("Employees"))
            if(s.Items.TryGetValue(("Employee",e.S("EmployeeGID")),out var row)&&db.Visible(row))
                reports.Add(new{path,row.Id,row.Name});
        foreach(var g in await src.Call("Employee.Statistics",jobs.Select(j=>j.Legal).Distinct().ToArray()))
        foreach(var e in g.Rows("Employees").Where(e=>ids.Contains(e.S("EmployeeGID"))))
            reports.Add(new{employee=e.S("EmployeeGID"),absence=e.S("ContinuousAbsenceInDays")});
    }
    return new{item,jobs,history,reports};
});
api.MapPost("/import/preview",(Imports imp,JsonObject q)=>imp.Preview(q));
api.MapPost("/import/unbind/preview",(Imports imp,JsonObject q,WidgetTickets tickets)=>imp.Unbind(q,tickets));
api.MapPost("/import/candidates",(Enrichment e,JsonObject q)=>e.Candidates(q));
api.MapPost("/import/enrichment",(Enrichment e,JsonObject q)=>e.Preview(q));
api.MapPost("/import/enrichment/consume",(Enrichment e,JsonObject q)=>e.Consume(q));
api.MapPost("/resources/targets",(Resources r,JsonObject q)=>r.Targets(q));
api.MapPost("/resources/list",(Resources r,JsonObject q)=>r.List(q));
api.MapPost("/resources/preview",(Resources r,JsonObject q)=>r.Preview(q));
api.MapPost("/resources/apply",(Resources r,JsonObject q)=>r.Apply(q));
api.MapPost("/import/dependencies/preview",(Imports imp,JsonObject q)=>imp.Dependencies(q,false));
api.MapPost("/import/dependencies/apply",(Imports imp,JsonObject q)=>imp.Dependencies(q,true));
var console=app.MapGroup("/api/v1");
console.AddEndpointFilter(async (inv,next)=>{
    var ctx=inv.HttpContext;
    var auth=ctx.RequestServices.GetRequiredService<AdminAuth>();
    var mapping=ctx.Request.Path.StartsWithSegments("/api/v1/mapping");
    auth.Require(ctx,admin:!mapping,edit:mapping&&ctx.Request.Method!="GET");
    if(!ctx.Request.Path.StartsWithSegments("/api/v1/audit/schema")&&!ctx.Request.Path.StartsWithSegments("/api/v1/merge")&&
        !ctx.Request.Path.StartsWithSegments("/api/v1/sync")&&!ctx.Request.Path.StartsWithSegments("/api/v1/offboarding")&&
        !ctx.Request.Path.StartsWithSegments("/api/v1/substitutions"))
        await ctx.RequestServices.GetRequiredService<Cmdb>().LoginConsole(ctx);
    return await next(inv);
});
IdentityAdmin.Map(console);
DataAudit.Map(console);
CardMerge.Map(console);
console.MapPost("/audit/schema",Schema.Audit);
console.MapGet("/mapping/profiles",async(Cmdb db,Profiles p)=>{
    db.RequireAdmin();
    return new{types=await p.Types(),profiles=await p.All(),versions=storage.MappingVersions(),
        entities=(await p.Config()).Entities,Manifest.Current.Bindings,Manifest.Current.Keys,
        Profile.Modes,Profile.Transforms};
});
console.MapGet("/mapping/attributes/{cls}",async(string cls,Profiles p,Cmdb db)=>{
    db.RequireAdmin();
    if(!(await p.All()).Values.Any(x=>x.ClassName==cls))
        throw new Fault(403,"Класс не входит в опубликованные профили");
    return (await p.Attrs(cls)).Values.Select(x=>new {name=x.S("name"),label=x.S("description"),type=x.S("type"),mandatory=x.Yes("mandatory")});
});
console.MapPost("/mapping/validate",async(Profile draft,Cmdb db,Profiles p)=>{
    db.RequireAdmin();await p.Validate(draft);return new{valid=true};
});
console.MapPost("/mapping/preview",async(JsonObject q,Cmdb db,Profiles p,Imports imp)=>{
    db.RequireAdmin();
    var draft=q["profile"].Obj().Deserialize<Profile>(JsonSerializerOptions.Web)!;
    await p.Validate(draft);
    return (await imp.Preview(q,draft)).Fields;
});
console.MapPut("/mapping/profiles/{id}",(string id,Profile draft,Profiles p)=>p.Publish(id,draft));
console.MapGet("/sync/status",()=>new{settings=storage.Settings(),storage=storage.Status(),
    runs=storage.Query("SELECT * FROM SyncRuns ORDER BY time DESC LIMIT 25").Reverse(),
    conflicts=storage.Query("SELECT * FROM Conflicts ORDER BY time DESC LIMIT 50"),cases=storage.Cases()});
console.MapGet("/offboarding",()=>storage.Cases());
console.MapPost("/offboarding/{id}/resolve",OffboardingAdmin.Resolve);
console.MapGet("/substitutions",()=>storage.Subs());
console.MapPost("/substitutions",async(JsonObject q,Cmdb db,Profiles profiles,Source source)=>{
    if(!await Robot.Gate.WaitAsync(0))throw new Fault(409,"Идёт обработка");
    try{
        var a=q.S("OriginalPersonGID");var b=q.S("SubstitutePersonGID");
        var pos=q.S("PositionGID");
        if(a==""||b==""||pos==""||!DateOnly.TryParseExact(q.S("SubstitutionStartDate"),"yyyy-MM-dd",out var start)||
            !DateOnly.TryParseExact(q.S("SubstitutionEndDate"),"yyyy-MM-dd",out var end)||end<start||end<Robot.Today(app.Configuration))
            throw new Fault(422,"Проверьте участников и сроки");
        await db.Login();
        var hr=await source.Read(true);
        var ids=await Identities.Load(db,hr,(await profiles.For("Person")).ClassName);
        var original=ids.Group(a);var target=ids.Group(b);
        if(original.Card==null||target.Card==null||original==target||original.Card.Yes("HrRobotExcluded")||target.Card.Yes("HrRobotExcluded")||
            !hr.Active.Concat(hr.Dismissed).Any(j=>original.Keys.Contains(j.Person)&&j.Position==pos)||
            !hr.Active.Any(j=>target.Keys.Contains(j.Person))||
            storage.Subs().Any(x=>original.Keys.Contains(x.S("OriginalPersonGID"))&&x.S("CaseStatus") is not ("Closed" or "Cancelled")))
            throw new Fault(409,"Проверьте привязки, должность и активные замещения");
        var id="K2-"+Guid.NewGuid().ToString("N");
        storage.Exec("INSERT INTO SubstitutionCases VALUES($0,$1,$2,$3,$4,$5,$6,'Pending',NULL,$7,$7)",
            id,a,b,pos,q.S("SubstitutionStartDate"),q.S("SubstitutionEndDate"),q.S("Reason"),Store.Now);
        return new{id};
    }finally{Robot.Gate.Release();}
});
console.MapPost("/substitutions/{id}/cancel",(string id)=>{
    if(!Robot.Gate.Wait(0))throw new Fault(409,"Идёт обработка");
    try{
        if(storage.Exec("""
            UPDATE SubstitutionCases SET CaseStatus=CASE WHEN CaseStatus='Pending' THEN 'Cancelled' ELSE 'Active' END,
            SubstitutionEndDate=$1,_beginDate=$2 WHERE CaseId=$0 AND CaseStatus IN ('Pending','Active')
            """,id,Robot.Today(app.Configuration).AddDays(-1).ToString("yyyy-MM-dd"),Store.Now)!=1)throw new Fault(409,"Замещение изменилось");
        return new{id};
    }finally{Robot.Gate.Release();}
});
console.MapPut("/sync/settings",(JsonObject q)=>{
    var allowed=new[]{"ReplacementWaitDays","Enabled","DryRun","InvalidationClassFilter","TransferDomainFilter","InvalidationDomainFilter",
        "InactiveFlagFieldName","InactiveReasonFieldName","InactiveReasonSeparator","EmailEnrichmentEnabled"};
    if(q.Count==0||q.Any(k=>!allowed.Contains(k.Key)||k.Value==null||k.Key switch{
        "Enabled" or "DryRun" or "EmailEnrichmentEnabled"=>k.Value.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False),
        "ReplacementWaitDays"=>k.Value.GetValueKind()!=JsonValueKind.Number,
        _=>k.Value.GetValueKind()!=JsonValueKind.String})||
       q.ContainsKey("ReplacementWaitDays")&&(!int.TryParse(q.S("ReplacementWaitDays"),out int days)||days is <1 or >3650))
        throw new Fault(422,"Проверьте настройки и срок ожидания");
    if(!Robot.Gate.Wait(0))throw new Fault(409,"Идёт обработка");
    try{storage.Configure(q);return storage.Settings();}
    finally{Robot.Gate.Release();}
});
console.MapPost("/sync/run",(Robot robot)=>robot.Run());
app.Run();

class Scheduler(IServiceScopeFactory scopes,IConfiguration config,ILogger<Scheduler> log):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken){
        if(!config.GetValue<bool>("Worker:Enabled"))return;
        using var timer=new PeriodicTimer(TimeSpan.FromMinutes(Math.Max(1,config.GetValue("Worker:Minutes",60))));
        while(await timer.WaitForNextTickAsync(stoppingToken)){
            try{
                using var scope=scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<Robot>().Run();
            }catch(Exception ex){log.LogError("Sync failed {ErrorType}",ex.GetType().Name);}
        }
    }
}

static class TestConfig
{
    public static SchemaConfig Create(){
        var entities=Spec.All.ToDictionary(p=>p.Key,p=>new EntitySetup("K2Test"+p.Key,"Тест Кадры: "+p.Value.Label,
            "IsInactive","InactiveReason",p.Value.Links.Keys.ToDictionary(k=>k,k=>"K2"+p.Key+"To"+k),true));
        return new(Manifest.Current.Version,entities,[]);
    }
}
