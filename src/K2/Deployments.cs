using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;

record Ticket(string Owner,string Session,SchemaRequest Request,SchemaPlan Plan);
record Progress(string Id,string Actor,DateTimeOffset Started,string State,int Total,string Current,string[] Completed,string Error="");

class Deployments(ILogger<Deployments> logger)
{
    readonly MemoryCache cache=new(new MemoryCacheOptions{SizeLimit=256});
    public void Map(WebApplication app){
        app.Services.GetRequiredService<Store>().InterruptDeployments();
        var group=app.MapGroup("/api/v1/schema");
        group.AddEndpointFilter(async (inv,next)=>{
            var ctx=inv.HttpContext;
            ctx.RequestServices.GetRequiredService<AdminAuth>().Require(ctx,admin:true);
            await ctx.RequestServices.GetRequiredService<Cmdb>().LoginSchema(ctx);
            return await next(inv);
        });
        group.MapGet("/status",async(Schema s)=>{await s.Load(overview:true);return new{installed=s.Config!=null,version=Manifest.Current.Version};});
        group.MapGet("/catalog",async(Schema s)=>{await s.Load();return s.Catalog();});
        group.MapGet("/config",async(Schema s)=>{await s.Load(overview:true);return s.Config??SchemaConfig.Empty;});
        group.MapGet("/fields/{cls}",async(string cls,Cmdb db)=>
            (await db.Definitions("classes/"+Cmdb.Safe(cls)+"/attributes")).Where(a=>a.Yes("active")&&a.Yes("writable"))
                .Select(a=>new{name=a.S("name"),label=a.S("description"),type=a.S("type")}));
        group.MapGet("/deployments",(Cmdb db)=>db.StoreDb.DeploymentHistory(limit:50));
        group.MapGet("/deployments/{id}",(string id,Cmdb db)=>db.StoreDb.DeploymentHistory(id).SingleOrDefault()
            ??throw new Fault(404,"Запуск не найден"));
        group.MapPost("/preview",async(HttpContext ctx,AdminAuth auth,Schema s,Cmdb db,SchemaRequest request)=>{
            var owner=auth.Require(ctx,admin:true);
            await s.Load();
            var plan=await s.Build(request);
            string? id=null;
            if(!plan.Blocked&&plan.Changes.Any()){
                id=Guid.NewGuid().ToString("N");
                cache.Set(id,new Ticket(owner.Id,db.SessionKey,request,plan),
                    new MemoryCacheEntryOptions{Size=1,AbsoluteExpirationRelativeToNow=TimeSpan.FromMinutes(10)});
            }
            return new{id,plan.Blocked,steps=plan.Rows};
        });
        group.MapPost("/apply",async(HttpContext ctx,AdminAuth auth,Schema s,Cmdb db,JsonObject body)=>{
            var user=auth.Require(ctx,admin:true);
            var id=body.S("id");
            if(!await Robot.Gate.WaitAsync(0))throw new Fault(409,"Выполняется сверка или развёртывание");
            try{
                var ticket=cache.Get<Ticket>(id);
                if(ticket==null||ticket.Owner!=user.Id||ticket.Session!=db.SessionKey)
                    throw new Fault(409,"Повторите проверку схемы в текущей сессии");
                cache.Remove(id);
                if(ticket.Request.ReplaceComponents&&!body.Yes("confirmReplace"))
                    throw new Fault(409,"Подтвердите обновление компонентов");
                await s.Load();
                var plan=await s.Build(ticket.Request);
                if(plan.Blocked||JsonSerializer.Serialize(plan)!=JsonSerializer.Serialize(ticket.Plan))
                    throw new Fault(409,"Схема или права изменились. Повторите проверку");
                auth.Require(ctx,admin:true);
                return await Apply(s,db,id,user.Account.Login,ticket.Request,plan);
            }finally{Robot.Gate.Release();}
        });
    }
    async Task<Progress> Apply(Schema schema,Cmdb db,string id,string actor,SchemaRequest request,SchemaPlan plan){
        var current=new Progress(id,actor,DateTimeOffset.UtcNow,"running",plan.Changes.Count(),"",[]);
        var store=db.StoreDb;
        store.SaveDeployment(current);
        logger.LogInformation("Deployment {Id} started: {Count} changes",id,current.Total);
        try{
            foreach(var step in plan.Changes.Where(x=>x.Kind is not ("config" or "profile"))){
                current=current with{Current=step.Target};
                store.SaveDeployment(current);
                await schema.Execute(step,request.Config);
                current=current with{Completed=[..current.Completed,step.Kind+": "+step.Target]};
                store.SaveDeployment(current);
            }
            // Re-read CMDB definitions before committing the configuration and audit together.
            current=current with{Current="Контрольная проверка"};
            store.SaveDeployment(current);
            await schema.Load();
            var check=await schema.Build(request with{ReplaceComponents=false});
            var incomplete=check.Steps.FirstOrDefault(x=>x.Kind is not ("config" or "profile")&&x.State is not ("ready" or "warning"));
            if(incomplete!=null||check.Revision!=plan.Revision)
                throw new Fault(409,"Контрольная проверка не прошла: "+(incomplete?.Target??"конфигурация изменилась"));
            var activate=plan.Changes.SingleOrDefault(x=>x.Kind=="config");
            var done=current with{State="done",Current=""};
            if(activate==null)store.SaveDeployment(done);
            else{
                current=current with{Current=activate.Target};
                done=done with{Completed=[..current.Completed,..plan.Changes.Where(x=>x.Kind=="profile").Select(x=>"profile: "+x.Target),"config: active"]};
                store.ActivateMapping(request.Config,plan.Revision,done,request.Fields);
            }
            current=done;
        }catch(Exception ex){
            current=current with{State="failed",Error=ex is Fault?ex.Message:"Ошибка применения схемы"};
            logger.LogWarning("Deployment {Id} failed at {Step}: {ErrorType}",id,current.Current,ex.GetType().Name);
            store.SaveDeployment(current);
        }
        logger.LogInformation("Deployment {Id} {State}: {Completed} operations",id,current.State,current.Completed.Length);
        return current;
    }
}
