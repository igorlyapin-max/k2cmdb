using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;

record Ticket(string Owner,string Session,SchemaRequest Request,SchemaPlan Plan);
record Progress(string Id,string Actor,DateTimeOffset Started,string State,int Total,string Current,string[] Completed,string Error="");

class Deployments(ILogger<Deployments> logger)
{
    readonly MemoryCache cache=new(new MemoryCacheOptions{SizeLimit=256});
    readonly object gate=new();
    readonly Dictionary<string,Progress> recent=[];
    void Update(Progress item){
        lock(gate){
            recent[item.Id]=item;
            if(recent.Count>50)recent.Remove(recent.Keys.First());
        }
    }
    Progress? Find(string id){lock(gate)return recent.GetValueOrDefault(id);}
    async Task<Progress[]> History(Schema schema){
        await schema.Load(overview:true);
        var all=(await schema.History()).Select(x=>x.Deserialize<Progress>(JsonSerializerOptions.Web)!).ToDictionary(x=>x.Id);
        lock(gate)foreach(var pair in recent)all[pair.Key]=pair.Value;
        return all.Values.OrderByDescending(x=>x.Started).ToArray();
    }
    public void Map(WebApplication app){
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
            (await db.Definitions("classes/"+Cmdb.Safe(cls)+"/attributes")).Where(a=>a.Yes("active")&&a.Yes("writable")&&a.S("type") is "boolean" or "text")
                .Select(a=>new{name=a.S("name"),label=a.S("description"),type=a.S("type")}));
        group.MapGet("/deployments",async(Schema s)=>(await History(s)).Take(50));
        group.MapGet("/deployments/{id}",async(string id,Schema s)=>Find(id)??(await History(s)).FirstOrDefault(x=>x.Id==id)??throw new Fault(404,"Запуск не найден"));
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
        Update(current);
        logger.LogInformation("Deployment {Id} started: {Count} changes",id,current.Total);
        try{
            foreach(var step in plan.Changes.Where(x=>x.Kind!="config")){
                current=current with{Current=step.Target};
                Update(current);
                await schema.Execute(step,request.Config);
                current=current with{Completed=[..current.Completed,step.Kind+": "+step.Target]};
                Update(current);
            }
            // Re-read all definitions before publishing the single active configuration record.
            current=current with{Current="Контрольная проверка"};
            Update(current);
            await schema.Load();
            var check=await schema.Build(request with{ReplaceComponents=false});
            var incomplete=check.Steps.FirstOrDefault(x=>x.Kind!="config"&&x.State!="ready");
            if(incomplete!=null||check.Revision!=plan.Revision)
                throw new Fault(409,"Контрольная проверка не прошла: "+(incomplete?.Target??"конфигурация изменилась"));
            var activate=plan.Changes.SingleOrDefault(x=>x.Kind=="config");
            if(activate!=null){
                current=current with{Current=activate.Target};
                Update(current);
                await schema.Execute(activate,request.Config);
                var row=await db.Record("K2SchemaConfig","active");
                if(row==null||!JsonNode.DeepEquals(Cmdb.Payload(row),JsonSerializer.SerializeToNode(request.Config,JsonSerializerOptions.Web)))
                    throw new Fault(502,"Не подтверждена запись конфигурации");
                current=current with{Completed=[..current.Completed,"config: active"]};
            }
            current=current with{State="done",Current=""};
        }catch(Exception ex){
            current=current with{State="failed",Error=ex is Fault?ex.Message:"Ошибка применения схемы"};
            logger.LogWarning("Deployment {Id} failed at {Step}: {ErrorType}",id,current.Current,ex.GetType().Name);
        }
        try{await db.Store("K2SchemaDeployment",id,current);}
        catch(Exception ex){
            current=current with{Error=(current.Error+" Журнал CMDBuild недоступен, результат хранится в памяти.").Trim()};
            logger.LogWarning("Deployment {Id} audit unavailable: {ErrorType}",id,ex.GetType().Name);
        }
        Update(current);
        logger.LogInformation("Deployment {Id} {State}: {Completed} operations",id,current.State,current.Completed.Length);
        return current;
    }
}
