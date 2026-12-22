using System.Text.Json;
using System.Text.Json.Nodes;

static class IdentityAdmin
{
    public static void Map(RouteGroupBuilder console){
        var api=console.MapGroup("/identity");
        api.AddEndpointFilter(async (inv,next)=>{
            var db=inv.HttpContext.RequestServices.GetRequiredService<Cmdb>();
            db.RequireAdmin();
            if(!await Robot.Gate.WaitAsync(0))throw new Fault(409,"Идёт сверка или развёртывание");
            try{return await next(inv);}finally{Robot.Gate.Release();}
        });
        api.MapGet("",async(Cmdb db,Profiles profiles,Source source)=>{
            var (hr,index,observations)=await Read(db,profiles,source);
            var merge=new IdentityMerge(index,observations,db.StoreDb.Cases());
            var companies=hr.Items.Values.Where(i=>i.Type=="LegalEntity").Select(i=>new{i.Id,i.Name,source=index.Sources.GetValueOrDefault(i.Id,"")});
            var coverage=hr.Active.Concat(hr.Dismissed).DistinctBy(j=>j.Employee)
                .GroupBy(j=>index.Sources.GetValueOrDefault(j.Legal,""))
                .Select(g=>new{source=g.Key,total=g.Count(),filled=g.Count(j=>hr.Physical.ContainsKey(j.Employee)&&!hr.InfoConflicts.Contains(j.Employee))});
            var entries=index.Groups.Select(pair=>{
                var (key,g)=pair;
                var row=index.Rows.GetValueOrDefault(key);
                var fact=index.Evidence[key];
                var employees=(index.Jobs.GetValueOrDefault(key)??[]).Select(j=>j.Employee).Distinct();
                return new{key,fact.Source,fact.Physical,employees,method=row.S("MatchMethod"),confirmedAt=row.S("ConfirmedAt"),
                    status=g.Conflict?"Conflict":index.Missing.Contains(key)?"Incomplete":"Confirmed",
                    invalid=g.Keys.Any(index.Invalid.Contains),pending=g.Keys.Any(index.Pending.Contains),
                    group=merge.View(g),saved=row!=null,cardId=g.Card.S("_id"),
                    cards=g.Cards.Select(c=>new{id=c.S("_id"),key=c.S("HrExternalId"),excluded=c.Yes("HrRobotExcluded")})};
            });
            return new{companies,coverage,entries,hr.InfoUnavailable};
        });
        api.MapPut("/sources",async(JsonObject q,Cmdb db,Source source)=>{
            var hr=await source.Read(true);
            var map=JsonSerializer.SerializeToNode(db.StoreDb.Sources()).Obj();
            foreach(var (id,_) in q){
                if(!hr.Items.ContainsKey(("LegalEntity",id))||q.S(id) is not ("" or "SAP" or "1C"))
                    throw new Fault(422,"Проверьте юрлицо и источник");
                if(q.S(id)=="")map.Remove(id);else map[id]=q.S(id);
            }
            db.StoreDb.ConfigureSources(map);
            return new{saved=true};
        });
        api.MapPost("/migrate",async(Cmdb db,Profiles profiles,Source source)=>{
            var (_,index,_)=await Read(db,profiles,source);
            return new{writes=index.Migrate(db,directOnly:true)};
        });
        api.MapPost("/confirm",async(JsonObject q,Cmdb db,Profiles profiles,Source source,HttpContext ctx,AdminAuth auth,Processing worker)=>{
            var (_,index,observations)=await Read(db,profiles,source);
            var merge=new IdentityMerge(index,observations,db.StoreDb.Cases());
            var actor=auth.Require(ctx,admin:true).Account.Login;
            var result=await merge.Confirm(q,db,(await profiles.Config()).Entities["Person"],actor);
            var id=JsonSerializer.SerializeToNode(result).S("operation");
            if(id!=""){
                await worker.Run(id);
                if(db.StoreDb.Job(id).S("state")!="Completed")throw new Fault(409,"Проверьте задание объединения "+id);
            }
            return result;
        });
        api.MapPost("/events",async(JsonObject q,Cmdb db,Source source)=>{
            var hr=await source.Read();
            var id=q.S("employeeGID");
            var previous=db.StoreDb.Observations().Values.SelectMany(row=>Observation.Read(row).Jobs);
            var job=hr.Active.Concat(hr.Dismissed).Concat(previous).FirstOrDefault(j=>j.Employee==id)
                ??throw new Fault(404,"Нет сотрудника в срезе");
            var rows=await source.Call("Employee.Events.History",new{EmployeeGIDs=new[]{id}});
            return rows.Where(x=>x.S("EmployeeGID")==id&&x.S("LegalEntity")==job.Legal).SelectMany(x=>x.Rows("Events"))
                .Select(e=>new{type=e.S("EventType"),eventId=e.S("EventID"),relationship=e.S("EmploymentRelationshipType"),
                    timestamp=e.S("EventTimeStamp"),validFrom=e.S("ValidFrom")});
        });
    }
    static async Task<(Snapshot,Identities,Dictionary<string,JsonObject>)> Read(Cmdb db,Profiles profiles,Source source){
        var cls=(await profiles.For("Person")).ClassName;
        var observations=db.StoreDb.Observations();
        var previous=observations.Values.SelectMany(row=>Observation.Read(row).Jobs);
        var hr=await source.Read(true,previous);
        return (hr,await Identities.Load(db,hr,cls),observations);
    }
}
