using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.RateLimiting;

var b=Runtime.Start(args,5100);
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
app.MapGet("/ready",async(Source s)=>{await s.Read();return new{status="ok"};});
app.MapGet("/metrics",()=>Results.Text(Runtime.Metrics(),"text/plain"));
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
    await ctx.RequestServices.GetRequiredService<Cmdb>().LoginConsole(ctx);
    return await next(inv);
});
IdentityAdmin.Map(console);
console.MapGet("/mapping/profiles",async(Cmdb db,Profiles p)=>{
    db.RequireAdmin();
    return new{types=await p.Types(),profiles=await p.All(),versions=(await db.Cards("K2ProfileVersion")).Select(Cmdb.Payload),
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
console.MapGet("/sync/status",async(Cmdb db)=>{
    db.RequireAdmin();
    return new{settings=await db.Settings(),runs=(await db.Cards("K2SyncRun")).TakeLast(25).Select(Cmdb.Payload),
        conflicts=(await db.Cards("K2Conflict")).TakeLast(50).Select(Cmdb.Payload),
        cases=(await db.Cards("HrOffboardingCase")).Where(x=>x.S("CaseId").StartsWith("K2-"))};
});
console.MapPut("/sync/settings",async(JsonObject q,Cmdb db)=>{
    db.RequireAdmin();
    var settings=await db.Settings();
    var allowed=new[]{"ReplacementWaitDays","Enabled","DryRun","InvalidationClassFilter","TransferDomainFilter","InvalidationDomainFilter",
        "InactiveFlagFieldName","InactiveReasonFieldName","InactiveReasonSeparator","EmailEnrichmentEnabled"};
    if(q.Count==0||q.Any(k=>!allowed.Contains(k.Key))||
       q.ContainsKey("ReplacementWaitDays")&&(!int.TryParse(q.S("ReplacementWaitDays"),out int days)||days is <1 or >3650))
        throw new Fault(422,"Проверьте настройки и срок ожидания");
    return await db.Save("HrSyncSettings",q,settings.S("_id"));
});
console.MapPost("/sync/run",async(Cmdb db,Robot robot)=>{
    db.RequireAdmin();return await robot.Run();
});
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
