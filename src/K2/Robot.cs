using System.Text.Json;
using System.Text.Json.Nodes;

record Observation(Job[] Jobs,int Occupants,string? AbsorbedBy=null)
{
    public static Observation Read(JsonObject row)=>Cmdb.Payload(row).Deserialize<Observation>(JsonSerializerOptions.Web)!;
    public static Observation? Combine(Dictionary<string,JsonObject> rows,string[] keys){
        var sources=keys.Where(rows.ContainsKey).Select(k=>Read(rows[k])).Where(o=>o.AbsorbedBy==null).ToArray();
        if(sources.Length==0)return null;
        var jobs=sources.SelectMany(o=>o.Jobs).DistinctBy(j=>j.Key).ToArray();
        return new(jobs,sources.Max(o=>o.Occupants));
    }
    public static void Consolidate(Store store,Dictionary<string,JsonObject> rows,string[] keys,string primary,Observation value){
        var target=rows.GetValueOrDefault(primary);
        var aliases=keys.Where(k=>k!=primary&&rows.ContainsKey(k)&&Read(rows[k]).AbsorbedBy==null).ToArray();
        if(aliases.Length==0&&target!=null&&JsonNode.DeepEquals(Cmdb.Payload(target),JsonSerializer.SerializeToNode(value,JsonSerializerOptions.Web)))return;
        store.Write(c=>{
            Store.Observe(c,primary,value);
            foreach(var k in aliases)Store.Observe(c,k,new Observation([],0,primary));
            return 0;
        });
    }
}
record Decision(string State,string? Successor=null);
static class Offboarding
{
    public static Decision Decide(Snapshot s,string fid,Observation? before,DateOnly today,DateOnly until,Identities? identities=null,Job[]? evidence=null)
    {
        var group=identities?.Group(fid);
        if(group?.Conflict==true)return new("IdentityConflict");
        bool Same(string key)=>group?.Keys.Contains(key)??key==fid;
        if(s.Active.Any(j=>Same(j.Person)))return new("Active");
        // A fresh correction always takes precedence over an archived dismissal.
        var dismissed=s.Dismissed.Concat((evidence??[]).Where(d=>d.Last.HasValue&&today.DayNumber-d.Last.Value.DayNumber>s.HistoryDays&&
            !s.Dismissed.Any(x=>x.Key==d.Key))).ToArray();
        if(before==null||before.Jobs.Length==0||before.Jobs.Any(j=>!Same(j.Person)||
            !dismissed.Any(d=>d.Key==j.Key&&Same(d.Person)&&d.Last<=today)))
            return new("Unconfirmed");
        if(before.Jobs.Length!=1||before.Occupants!=1)return new("Manual");
        var old=before.Jobs.Single();
        var last=dismissed.Where(d=>d.Key==old.Key).Max(d=>d.Last);
        var candidates=s.Active.Where(j=>j.Position==old.Position).ToArray();
        if(s.History.Any(j=>j.Position==old.Position&&j.Employee!=old.Employee&&j.Last>=last))return new("Manual");
        if(candidates.Length==0)return new(today>=until?"Expired":"Waiting");
        var n=candidates[0];
        if(identities?.Group(n.Person).Conflict==true)return new("Manual");
        if(candidates.Length!=1||n.Employee==old.Employee||n.Legal!=old.Legal||n.Hire<=last||n.Hire>until||n.Hire>today)
            return new("Manual");
        return new("Transfer",n.Person);
    }
    public static JsonObject Invalidate(JsonObject obj,string flag,string field,string reason,string separator){
        var previous=obj.S(field);
        if(obj.Yes(flag)&&previous.Contains(reason,StringComparison.Ordinal))return new();
        return new(){[flag]=true,[field]=previous==""?reason:previous.Contains(reason,StringComparison.Ordinal)?previous:previous+separator+reason};
    }
}
class Robot(Cmdb db,Profiles profiles,Source source,IConfiguration config,ILogger<Robot> logger,IHostEnvironment env)
{
    internal static readonly SemaphoreSlim Gate=new(1,1);
    Store store=>db.StoreDb;
    readonly Processing worker=new(db,profiles,config,source);
    public static DateOnly Today(IConfiguration config)=>DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow,config["Worker:Zone"]??"Europe/Moscow"));
    readonly string runId=Guid.NewGuid().ToString("N");
    JsonObject settings=null!;
    Snapshot hr=null!;
    Profile people=null!;
    JsonObject[] persons=[];
    JsonObject[] substitutions=[];
    Identities identities=null!;
    Dictionary<string,JsonObject> observations=[];
    DateOnly today;
    string flag="",reason="";
    MarkFields fallback=null!;
    SchemaConfig schema=null!;
    bool dry;
    int changed,conflicts,scanned,warnings,identityWrites;
    public async Task<object> Run()
    {
        if(!await Gate.WaitAsync(0))throw new Fault(409,"Выполняется сверка или развёртывание");
        try{
            await db.Login();
            store.Check();
            settings=store.Settings();
            store.Exec("INSERT INTO SyncRuns(runId,time,state) VALUES($0,$1,'Running')",runId,Store.Now);
            dry=!settings.Yes("Enabled")||!bool.TryParse(settings.S("DryRun"),out var drySetting)||drySetting;
            if(!dry&&(string.IsNullOrWhiteSpace(config["HR:ExpectedCompanies"])||string.IsNullOrWhiteSpace(config["HR:Url"])))
                throw new Fault(503,"Не задан кадровый источник или полный список юрлиц");
            fallback=new(Cmdb.Safe(settings.S("InactiveFlagFieldName")),Cmdb.Safe(settings.S("InactiveReasonFieldName")));
            if(fallback.Flag==fallback.Reason||new[]{fallback.Flag,fallback.Reason}.Any(k=>k=="HrRobotExcluded"||Profile.Binding.Contains(k)))
                throw new Fault(422,"Недопустимые поля неактуальности");
            today=Today(config);
            if(env.IsDevelopment()&&DateOnly.TryParse(config["Worker:TestDate"],out var date))today=date;
            schema=await profiles.Config();
            observations=store.Observations();
            hr=await source.Read(true,observations.Values.SelectMany(row=>Observation.Read(row).Jobs));
            if(schema.Entities.TryGetValue("Person",out var entity)){
                people=await profiles.For("Person");
                flag=entity.Flag;reason=entity.Reason;
                persons=await db.Cards(people.ClassName);
                identities=await Identities.Load(db,hr,people.ClassName,persons);
                if(!dry)identityWrites=identities.Migrate(db,env.IsDevelopment()?config["Worker:TestPerson"]:null);
                substitutions=store.Subs().Where(x=>x.S("CaseStatus") is not ("Closed" or "Cancelled")).ToArray();
            }
            foreach(var profile in (await profiles.All()).Values){
                var cards=profile==people?persons:await db.Cards(profile.ClassName);
                foreach(var card in cards.Where(c=>c.S("HrExternalId")!=""&&!c.Yes("HrRobotExcluded"))){
                    if(env.IsDevelopment()&&config["Worker:TestPerson"] is string testPerson&&
                        (profile!=people||card.S("HrExternalId")!=testPerson))continue;
                    scanned++;
                    if(card.S("_type")!=profile.ClassName){Conflict(card,"InvalidBinding");continue;}
                    try{await SyncCard(profile,card);}
                    catch(MappingFault error){Conflict(card,error.Message);}
                    catch(Fault e)when(e.Status==409){Conflict(card,"RelationConflict");}
                }
            }
            if(warnings>0||hr.InfoUnavailable)
                logger.LogWarning("Incomplete identity for {Count} cards. Employee.Info unavailable: {Unavailable}. PersonGID fallback: risk of false dismissal",warnings,hr.InfoUnavailable);
            var result=new {runId,time=DateTime.UtcNow,scanned,changed,conflicts,warnings,identityWrites,hr.InfoUnavailable,dry};
            store.Write(c=>{
                c.Exec("UPDATE SyncRuns SET state='Completed',scanned=$1,changed=$2,conflicts=$3,warnings=$4,identityWrites=$5,dry=$6,infoUnavailable=$7 WHERE runId=$0",
                    runId,scanned,changed,conflicts,warnings,identityWrites,dry,hr.InfoUnavailable);
                if(!dry)c.Exec("INSERT OR REPLACE INTO Checkpoints VALUES('lastScan',$0)",Store.Now);
                return 0;
            });
            Runtime.Operations.Add(changed);
            logger.LogInformation("Sync {RunId} scanned {Count} changed {Changed} conflicts {Conflicts} dry {Dry}",runId,scanned,changed,conflicts,dry);
            return result;
        }catch{
            store.Exec("UPDATE SyncRuns SET state='Failed' WHERE runId=$0",runId);
            throw;
        }finally{Gate.Release();}
    }
    async Task SyncCard(Profile profile,JsonObject card){
        var id=card.S("HrExternalId");
        var busy=store.Busy(card.S("_id"));
        var item=hr.Items.GetValueOrDefault((profile.Type,id));
        if(profile==people){
            var group=identities.Group(id);
            if(group.Conflict){Conflict(card,"IdentityConflict");return;}
            if(group.Incomplete)warnings++;
            if(busy){
                if(dry)return;
                var pending=store.Cases().SingleOrDefault(c=>c.S("PersonGID")==id&&c.S("CaseStatus")=="Processing");
                if(pending!=null){
                    var context=store.Job(pending.S("JobId"));
                    var proof=store.RefreshEvidence(pending.S("CaseId"),hr,Observation.Combine(observations,group.Keys),group.Keys,today,true);
                    if(!hr.InfoUnavailable&&!OffboardingAdmin.Valid(pending,context,hr,identities,observations,proof,today)){
                        Review(card,pending,"InterruptedDecision");
                        return;
                    }
                    if(pending.S("Review")=="InterruptedDecision"&&!hr.InfoUnavailable)
                        store.Exec("UPDATE OffboardingCases SET Review=NULL WHERE CaseId=$0",pending.S("CaseId"));
                }
                if(!hr.InfoUnavailable)await worker.CheckSubstitution(card,group,hr,today);
                if(store.Busy(card.S("_id")))return;
                substitutions=store.Subs().Where(x=>x.S("CaseStatus") is not ("Closed" or "Cancelled")).ToArray();
            }
            item=identities.ActivePerson(id,_=>true) is Item active?active with{Id=id}:null;
            if(item!=null&&settings.Yes("EmailEnrichmentEnabled"))
                item=await DirectoryMail.Enrich(item,hr,settings,config,group.Keys);
        }else if(busy)return;
        var patch=item==null?null:profile.Map(item,card,false,false);
        if(profile==people){
            var priorConflicts=conflicts;
            await CheckPerson(card);
            if(priorConflicts!=conflicts||store.Busy(card.S("_id")))return;
        }else if(item==null)Conflict(card,"NotInSnapshot");
        if(patch?.Count>0){
            try{await Write(card,patch);}
            catch(Fault e)when(e.Status==409){Conflict(card,"ConditionalWriteRequired");}
        }
    }
    void Conflict(JsonObject card,string code){
        conflicts++;
        if(!dry)store.Conflict(card.S("_id"),code,runId);
    }
    void Review(JsonObject person,JsonObject open,string code){
        Conflict(person,code);
        if(!dry)store.Exec("UPDATE OffboardingCases SET Review=$1,_beginDate=$2 WHERE CaseId=$0 AND coalesce(Review,'')!=$1",
            open.S("CaseId"),code,Store.Now);
    }
    async Task Guard(JsonObject card){
        var current=await db.Card(card.S("_type"),card.S("_id"));
        if(current.Yes("HrRobotExcluded")||current.S("_beginDate")!=card.S("_beginDate"))
            throw new Fault(409,"Карточка изменена или исключена из управления");
    }
    async Task Write(JsonObject card,JsonObject patch){
        if(patch.Count==0)return;
        if(dry){changed++;return;}
        await Guard(card);
        var saved=await db.Conditional(Cmdb.CardPath(card.S("_type"),card.S("_id")),card.S("_beginDate"),patch);
        changed++;
        foreach(var (k,v) in saved)card[k]=v?.DeepClone();
    }
    async Task CheckPerson(JsonObject person){
        var fid=person.S("HrExternalId");
        var keys=identities.Group(fid).Keys;
        var before=Observation.Combine(observations,keys);
        var jobs=hr.Active.Where(j=>keys.Contains(j.Person)).DistinctBy(j=>j.Key).ToArray();
        var id=person.S("_id");
        var cases=store.Cases().Where(c=>keys.Contains(c.S("PersonGID"))&&c.S("CaseStatus") is "Waiting" or "Manual" or "Processing" or "Transferred" or "Invalidated").ToArray();
        if(cases.Length>1){Conflict(person,"MultipleOffboardingCases");return;}
        var open=cases.SingleOrDefault();
        if(open!=null&&open.S("PersonGID")!=fid){Conflict(person,"ForeignOffboardingCase");return;}
        var proof=open==null?[]:store.RefreshEvidence(open.S("CaseId"),hr,before,keys,today,!dry);
        if(open!=null&&open.S("CaseStatus") is "Transferred" or "Invalidated"){
            var decision=Store.Decode<JobContext>(store.Job(open.S("JobId")).S("context"));
            var last=proof.Where(d=>d.Employee==open.S("EmployeeGID")&&d.Position==open.S("PositionGID")).Max(d=>d.Last);
            var wrong=last==null||last>today||jobs.Any(j=>before?.Jobs.Any(b=>b.Key==j.Key)==true)||
                open.S("CaseStatus")=="Transferred"&&(!DateOnly.TryParse(decision.Hire,out var hire)||hire<=last)||
                open.S("CaseStatus")=="Invalidated"&&hr.Active.Any(j=>j.Position==open.S("PositionGID")&&
                    j.Legal==open.S("LegalEntity")&&j.Hire>last&&j.Hire<=DateOnly.Parse(open.S("WaitUntil")));
            if(wrong&&open.S("Resolution")!=OffboardingAdmin.Facts(proof,jobs,hr,open)){
                Review(person,open,"DecisionCorrected");
                return;
            }
        }
        if(open?.S("Review")=="DecisionCorrected"){Conflict(person,"DecisionCorrected");return;}
        var subs=substitutions.Where(x=>keys.Contains(x.S("OriginalPersonGID"))).ToArray();
        if(subs.Length>1){Conflict(person,"MultipleSubstitutions");return;}
        var sub=subs.SingleOrDefault();
        if(sub!=null&&sub.S("CaseStatus")=="Active"){
            if(jobs.Length==0&&DateOnly.Parse(sub.S("SubstitutionEndDate"))>=today)return;
            if(hr.InfoUnavailable){Conflict(person,"Unconfirmed");return;}
            if(dry)return;
            try{
                var job=store.Job(sub.S("JobId"));
                await worker.EndSubstitution(job,Store.Decode<JobContext>(job.S("context")),today);
                if(store.Busy(id))return;
            }catch(Fault e)when(e.Status==409){Conflict(person,"SubstitutionRequiresReview");return;}
            sub=store.Subs().SingleOrDefault(s=>s.S("CaseId")==sub.S("CaseId")&&s.S("CaseStatus")=="Returning");
        }
        if(sub?.S("CaseStatus")=="Returning"&&jobs.Length==0){Conflict(person,"SubstitutionRequiresReview");return;}
        if(jobs.Length!=0){
            if(open!=null){
                if(open.S("CaseStatus")=="Processing"){Conflict(person,"ReturnAfterDismissal");return;}
                if(dry)return;
                try{
                    var restore=Processing.Restore(store,person,open);
                    if(!await Execute(new("Restore","robot",people.ClassName,id,"",open.S("CaseId"),new(fid),[restore])))return;
                    var restored=await db.Card(people.ClassName,id);
                    foreach(var (k,v) in restored)person[k]=v?.DeepClone();
                }catch(Fault e)when(e.Status==409){Review(person,open,"ReturnAfterDismissal");return;}
            }
            var missing=(open==null?before?.Jobs??[]:Array.Empty<Job>()).Where(old=>keys.Contains(old.Person)&&!jobs.Any(j=>j.Key==old.Key)&&
                !hr.Dismissed.Concat(hr.History.Where(d=>jobs.Any(j=>j.Employee==d.Employee)))
                    .Any(d=>d.Last<=today&&keys.Contains(d.Person)&&d.Key==old.Key));
            var obs=new Observation([..jobs,..missing],hr.Active.Count(j=>j.Position==jobs[0].Position));
            if(!dry)Observation.Consolidate(store,observations,keys,fid,obs);
            return;
        }
        if(open!=null&&open.S("CaseStatus")!="Waiting")return;
        if(!int.TryParse(settings.S("ReplacementWaitDays"),out var days)||days is <1 or >3650)throw new Fault(422,"Неверный срок ожидания");
        var until=open==null?today.AddDays(days):DateOnly.Parse(open.S("WaitUntil"));
        var result=Offboarding.Decide(hr,fid,before,today,until,identities,proof);
        if(hr.InfoUnavailable&&result.State is "Expired" or "Transfer"){Conflict(person,"Unconfirmed");return;}
        if(result.State is "Unconfirmed" or "IdentityConflict"){Conflict(person,result.State);return;}
        if(dry){changed++;return;}
        var cid=open?.S("CaseId")??"K2-"+Guid.NewGuid().ToString("N");
        var original=before!.Jobs.First();
        if(open==null){
            var mark=Mark(person,flag,reason,"Окончательное увольнение",cid);
            var batch=store.Write(c=>{
                var markId=Store.Insert(c,new("Mark","robot",people.ClassName,id,"",cid,new(fid),[mark]));
                c.Exec("""
                    INSERT INTO OffboardingCases(CaseId,PersonGID,EmployeeGID,PositionGID,LegalEntity,WaitUntil,CreatedAt,CaseStatus,MarkId,KeysSnapshot,_beginDate)
                    VALUES($0,$1,$2,$3,$4,$5,$6,'Waiting',$7,$8,$6)
                    """,cid,fid,original.Employee,original.Position,original.Legal,until.ToString("yyyy-MM-dd"),Store.Now,markId,Store.Encode(keys));
                var initial=hr.Dismissed.Where(d=>keys.Contains(d.Person)&&before.Jobs.Any(j=>j.Key==d.Key)).ToArray();
                c.Exec("INSERT INTO DismissalEvidence(caseId,jobs,confirmedAt) VALUES($0,$1,$2)",cid,Store.Encode(initial),Store.Now);
                return markId;
            });
            await worker.Run(batch,false,today);
            if(store.Job(batch).S("state")!="Completed")return;
            changed++;
        }
        if(sub!=null&&sub.S("CaseStatus")=="Pending"&&DateOnly.Parse(sub.S("SubstitutionStartDate"))<=today){
            if(hr.InfoUnavailable){Conflict(person,"Unconfirmed");return;}
            if(DateOnly.Parse(sub.S("SubstitutionEndDate"))<today){
                store.Exec("UPDATE SubstitutionCases SET CaseStatus='Cancelled' WHERE CaseId=$0",sub.S("CaseId"));
            }else{
                var replacement=identities.Group(sub.S("SubstitutePersonGID"));
                var target=replacement.Card;
                if(target==null||target.Yes(flag)||target.Yes("HrRobotExcluded")||store.Busy(target.S("_id"))||
                    !hr.Active.Any(j=>replacement.Keys.Contains(j.Person))||sub.S("PositionGID")!=original.Position){
                    Conflict(person,"InvalidSubstitute");return;
                }
                var to=target.S("_id");
                await Execute(new("Substitute","robot",people.ClassName,id,to,sub.S("CaseId"),
                    new(fid,target.S("HrExternalId")),await worker.Transfers(id,to)));
                return;
            }
        }
        if(result.State=="Waiting")return;
        if(result.State=="Manual"){
            store.Exec("UPDATE OffboardingCases SET CaseStatus='Manual',_beginDate=$1 WHERE CaseId=$0",cid,Store.Now);
            Conflict(person,"AmbiguousPosition");return;
        }
        if(result.Successor!=null){
            var successorKey=result.Successor;
            var group=identities.Group(successorKey);
            var successor=group.Card??persons.SingleOrDefault(p=>group.Keys.Contains(p.S("HrExternalId")));
            if(successor==null){
                var payload=people.Map(hr.Get("Person",successorKey),new(),true,false);
                try{Profiles.CheckCreate((await db.List("classes/"+people.ClassName+"/attributes"))
                    .Where(a=>a.Yes("active")).ToDictionary(a=>a.S("name")),payload);}
                catch(Fault){Conflict(person,"IncompleteSuccessor");return;}
                successor=await db.Save(people.ClassName,payload);
                persons=[..persons,successor];
                identityWrites+=identities.Persist(db,group,successor);
            }
            var to=successor.S("_id");
            if(successor.Yes("HrRobotExcluded")||successor.Yes(flag)||store.Busy(to)){Conflict(person,"UnavailableSuccessor");return;}
            var next=hr.Active.Single(x=>x.Position==original.Position);
            var context=new JobContext(fid,successorKey,Position:next.Position,Hire:next.Hire.ToString("yyyy-MM-dd"),Legal:next.Legal);
            await Execute(new("Transfer","robot",people.ClassName,id,to,cid,context,await worker.Transfers(id,to)));
        }else{
            var items=await Invalidations(person,cid);
            await Execute(new("Invalidate","robot",people.ClassName,id,"",cid,new(fid),items));
        }
    }
    async Task<bool> Execute(Batch batch){
        var id=store.Enqueue(batch);
        await worker.Run(id,false,today);
        var result=store.Job(id);
        changed+=int.Parse(result.S("completed"));
        if(result.S("state")=="RequiresReview")conflicts++;
        return result.S("state")=="Completed";
    }
    Work Mark(JsonObject card,string field,string message,string text,string cid){
        if(!card.ContainsKey(field)||!card.ContainsKey(message)||!card.ContainsKey("HrRobotExcluded"))
            throw new Fault(422,"Проверьте поля ручного управления и неактуальности");
        return Processing.Change(card,Offboarding.Invalidate(card,field,message,text+" ["+cid+"]",settings.S("InactiveReasonSeparator")));
    }
    async Task<List<Work>> Invalidations(JsonObject person,string cid){
        var business=(config["Worker:BusinessClasses"]??"K2TestBusinessObject").Split(',',StringSplitOptions.TrimEntries);
        var domains=(config["Worker:ResponsibilityDomains"]??"K2Responsible").Split(',',StringSplitOptions.TrimEntries);
        var hrClasses=schema.Entities.Values.Select(p=>p.ClassName).ToHashSet();
        List<Work> items=[];
        var owner=person.S("_id");
        foreach(var l in await db.Relations(people.ClassName,owner)){
            var cls=l.S("_destinationType");
            var domain=l.S("_type");
            var id=l.S("_destinationId");
            if(!business.Contains(cls)||!domains.Contains(domain)||hrClasses.Contains(cls)||cls.StartsWith("Hr")||
                l.S("_sourceId")!=owner||!Resources.Eligible(settings.S("InvalidationDomainFilter"),domain)||
                !Resources.Eligible(settings.S("InvalidationClassFilter"),cls)||items.Any(i=>i.Row.ClassName==cls&&i.Row.CardId==id))continue;
            var obj=await db.Card(cls,id);
            if(obj.Yes("HrRobotExcluded")||!await worker.InvalidateAllowed(obj,owner,identities,hr))continue;
            var fields=schema.Business.GetValueOrDefault(cls,fallback);
            var change=Mark(obj,fields.Flag,fields.Reason,"Нет преемника",cid);
            items.Add(change with{Row=change.Row with{Id=l.S("_id")}});
        }
        return items;
    }
}
