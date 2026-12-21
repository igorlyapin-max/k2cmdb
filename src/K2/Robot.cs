using System.Text.Json;
using System.Text.Json.Nodes;

record Observation(Job[] Jobs,int Occupants,string? AbsorbedBy=null)
{
    public static Observation Read(JsonObject row)=>Cmdb.Payload(row).Deserialize<Observation>(JsonSerializerOptions.Web)!;
    public static Observation? Combine(Dictionary<string,JsonObject> rows,string[] keys){
        var sources=keys.Where(rows.ContainsKey).Select(k=>Read(rows[k])).Where(o=>o.AbsorbedBy==null).ToArray();
        if(sources.Length==0)return null;
        var jobs=sources.SelectMany(o=>o.Jobs).DistinctBy(j=>(j.Employee,j.Legal,j.Position,j.Hire)).ToArray();
        return new(jobs,sources.Max(o=>o.Occupants));
    }
    public static async Task Consolidate(Cmdb db,Dictionary<string,JsonObject> rows,string[] keys,string primary,Observation? value){
        if(value==null)return;
        var target=rows.GetValueOrDefault(primary);
        if(target==null||!JsonNode.DeepEquals(Cmdb.Payload(target),JsonSerializer.SerializeToNode(value,JsonSerializerOptions.Web)))
            await db.Store("K2Observation",primary,value,target.S("_id"));
        // Store the union first. A retry after interruption can safely deduplicate it.
        foreach(var key in keys.Where(k=>k!=primary&&rows.ContainsKey(k))){
            var row=rows[key];
            if(Read(row).AbsorbedBy==null)
                await db.Store("K2Observation",key,new Observation([],0,primary),row.S("_id"));
        }
    }
}
record Decision(string State,string? Successor=null);
static class Offboarding
{
    public static Decision Decide(Snapshot s,string fid,Observation? before,DateOnly today,DateOnly until,Identities? identities=null)
    {
        var group=identities?.Group(fid);
        if(group?.Conflict==true)return new("IdentityConflict");
        bool Same(string key)=>group?.Keys.Contains(key)??key==fid;
        if(s.Active.Any(j=>Same(j.Person)))return new("Active");
        if(before==null||before.Jobs.Length==0||before.Jobs.Any(j=>!Same(j.Person)||
            !s.Dismissed.Any(d=>d.Employee==j.Employee&&d.Person==j.Person&&d.Position==j.Position&&d.Legal==j.Legal&&d.Hire==j.Hire&&d.Last<=today)))
            return new("Unconfirmed");
        if(before.Jobs.Length!=1||before.Occupants!=1)return new("Manual");
        var old=before.Jobs.Single();
        var last=s.Dismissed.Where(d=>d.Employee==old.Employee&&d.Position==old.Position&&d.Hire==old.Hire).Max(d=>d.Last);
        var candidates=s.Active.Where(j=>j.Position==old.Position).ToArray();
        if(s.History.Any(j=>j.Position==old.Position&&j.Employee!=old.Employee&&j.Last>=last))return new("Manual");
        if(candidates.Length==0)return new(today>=until?"Expired":"Waiting");
        var n=candidates[0];
        if(identities?.Group(n.Person).Conflict==true)return new("Manual");
        if(candidates.Length!=1||n.Employee==old.Employee||n.Legal!=old.Legal||n.Hire<=last||n.Hire>until||n.Hire>today)
            return new("Manual");
        return new("Transfer",n.Person);
    }
    public static JsonObject? Restoration(JsonObject person,JsonObject log,string flag,string reason,string separator){
        var previous=log.S("PreviousReason");
        if(log.S("Notes")==""||log.S("Notes")!=person.S("_beginDate")||log.S("InactiveFieldName")!=flag||
            log.S("InactiveReasonFieldName")!=reason||!person.Yes(flag)||
            person.S(reason)!=(previous==""?"":previous+separator)+log.S("AppendedReason"))return null;
        return new(){[flag]=log.Yes("PreviousInactiveValue"),[reason]=previous==""?null:previous};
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
            settings=await db.Settings();
            dry=!settings.Yes("Enabled")||!bool.TryParse(settings.S("DryRun"),out var drySetting)||drySetting;
            if(!dry&&(string.IsNullOrWhiteSpace(config["HR:ExpectedCompanies"])||string.IsNullOrWhiteSpace(config["HR:Url"])))
                throw new Fault(503,"Не задан кадровый источник или полный список юрлиц");
            fallback=new(Cmdb.Safe(settings.S("InactiveFlagFieldName")),Cmdb.Safe(settings.S("InactiveReasonFieldName")));
            if(fallback.Flag==fallback.Reason||new[]{fallback.Flag,fallback.Reason}.Any(k=>k=="HrRobotExcluded"||Profile.Binding.Contains(k)))
                throw new Fault(422,"Недопустимые поля неактуальности");
            today=DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow,config["Worker:Zone"]??"Europe/Moscow"));
            if(env.IsDevelopment()&&DateOnly.TryParse(config["Worker:TestDate"],out var date))today=date;
            schema=await profiles.Config();
            observations=(await db.Cards("K2Observation")).ToDictionary(r=>r.S("RecordKey"));
            hr=await source.Read(true,observations.Values.SelectMany(row=>Observation.Read(row).Jobs));
            foreach(var profile in (await profiles.All()).Values)await profiles.RequireMapped(profile);
            if(schema.Entities.TryGetValue("Person",out var entity)){
                people=await profiles.For("Person");
                flag=entity.Flag;reason=entity.Reason;
                persons=await db.Cards(people.ClassName);
                identities=await Identities.Load(db,hr,people.ClassName,persons);
                if(!dry)identityWrites=await identities.Migrate(db,env.IsDevelopment()?config["Worker:TestPerson"]:null);
                substitutions=(await db.Cards("HrSubstitutionCase")).Where(x=>x.S("CaseId").StartsWith("K2-")
                    &&x.S("Source")=="Manual"&&x.S("CaseStatus") is "Pending" or "Active" or "Manual").ToArray();
            }
            foreach(var profile in (await profiles.All()).Values){
                var cards=profile==people?persons:await db.Cards(profile.ClassName);
                foreach(var card in cards.Where(c=>c.S("HrExternalId")!=""&&!c.Yes("HrRobotExcluded"))){
                    if(env.IsDevelopment()&&config["Worker:TestPerson"] is string testPerson&&
                        (profile!=people||card.S("HrExternalId")!=testPerson))continue;
                    scanned++;
                    if(card.S("HrEntityType")!=profile.Type||card.S("HrMappingProfile")!=profile.Type){
                        await Conflict(card,"InvalidBinding");continue;
                    }
                    var id=card.S("HrExternalId");
                    Item? item;
                    if(profile==people){
                        var group=identities.Group(id);
                        if(group.Conflict){await Conflict(card,"IdentityConflict");continue;}
                        if(group.Incomplete)warnings++;
                        var priorConflicts=conflicts;
                        await CheckPerson(card);
                        if(priorConflicts!=conflicts)continue;
                        item=identities.ActivePerson(id,_=>true) is Item active?active with{Id=id}:null;
                        if(item!=null&&settings.Yes("EmailEnrichmentEnabled"))
                            item=await DirectoryMail.Enrich(item,hr,settings,config,group.Keys);
                    }else item=hr.Items.GetValueOrDefault((profile.Type,id));
                    if(item!=null){
                        var patch=profile.Map(item,card,false,false);
                        if(patch.Count>0){
                            patch["HrLastSyncAt"]=DateTime.UtcNow;patch["HrSyncStatus"]="Обновлена";
                            await Write(card,patch);
                        }
                    }else if(profile!=people)await Conflict(card,"NotInSnapshot");
                }
            }
            if(warnings>0||hr.InfoUnavailable)
                logger.LogWarning("Incomplete identity for {Count} cards. Employee.Info unavailable: {Unavailable}. PersonGID fallback: risk of false dismissal",warnings,hr.InfoUnavailable);
            var result=new {runId,time=DateTime.UtcNow,scanned,changed,conflicts,warnings,identityWrites,hr.InfoUnavailable,dry};
            await db.Store("K2SyncRun",runId,result);
            Runtime.Operations.Add(changed);
            logger.LogInformation("Sync {RunId} scanned {Count} changed {Changed} conflicts {Conflicts} dry {Dry}",runId,scanned,changed,conflicts,dry);
            return result;
        }finally{Gate.Release();}
    }
    async Task Conflict(JsonObject card,string code){
        conflicts++;
        var id=card.S("_id");
        var key=code+"-"+id;
        if(!dry&&await db.Record("K2Conflict",key)==null)await db.Store("K2Conflict",key,new{runId,code,id});
    }
    async Task Guard(JsonObject card){
        var current=await db.Card(card.S("_type"),card.S("_id"));
        if(current.Yes("HrRobotExcluded")||current.S("_beginDate")!=card.S("_beginDate"))
            throw new Fault(409,"Карточка изменена или исключена из управления");
    }
    async Task Write(JsonObject card,JsonObject patch){
        if(patch.Count==0)return;
        changed++;
        if(dry)return;
        await Guard(card);
        var saved=await db.Save(card.S("_type"),patch,card.S("_id"));
        foreach(var (k,v) in saved)card[k]=v?.DeepClone();
    }
    async Task CheckPerson(JsonObject person){
        var fid=person.S("HrExternalId");
        var keys=identities.Group(fid).Keys;
        var before=Observation.Combine(observations,keys);
        var jobs=hr.Active.Where(j=>keys.Contains(j.Person)).Distinct().ToArray();
        var cases=(await db.Cards("HrOffboardingCase")).Where(c=>c.S("CaseId").StartsWith("K2-")&&keys.Contains(c.S("PersonGID"))).ToList();
        if(cases.Count(c=>c.S("CaseStatus")=="Waiting")>1){await Conflict(person,"MultipleOffboardingCases");return;}
        var open=cases.OrderBy(c=>c.S("CreatedAt")).LastOrDefault(c=>c.S("CaseStatus")!="Cancelled");
        if(open!=null&&open.S("PersonGID")!=fid){await Conflict(person,"ForeignOffboardingCase");return;}
        var manual=substitutions.Where(x=>keys.Contains(x.S("OriginalPersonGID"))).ToArray();
        if(manual.Length>1){await Conflict(person,"MultipleSubstitutions");return;}
        if(manual.Length==1&&(manual[0].S("CaseStatus")=="Manual"||
            manual[0].S("CaseStatus")=="Pending"&&(await db.Cards("HrRelationTransferLog")).Any(l=>l.S("CaseId")==manual[0].S("CaseId")))){
            await Conflict(person,"SubstitutionRequiresReview");return;
        }
        JsonObject? mark=null;
        if(open?.S("CaseStatus")=="Waiting"){
            // Waiting must have just the original mark. Resource writes followed by
            // an interrupted status update require reconciliation, not a replay.
            var caseId=open.S("CaseId");
            var logs=(await db.Cards("HrObjectInvalidationLog")).Where(l=>l.S("CaseId")==caseId).ToArray();
            if(logs.Length!=1||logs[0].S("Result")!="Done"||logs[0].S("ClassName")!=people.ClassName||
                logs[0].S("CardId")!=person.S("_id")||
                (await db.Cards("HrRelationTransferLog")).Any(l=>l.S("CaseId")==caseId)){
                await Conflict(person,"InterruptedOffboarding");return;
            }
            mark=logs[0];
        }
        if(manual.Length==1&&manual[0].S("CaseStatus")=="Active"){
            var sub=manual[0];
            if(jobs.Length==0&&DateOnly.Parse(sub.S("SubstitutionEndDate"))>=today)return;
            if(!dry&&!await Reverse(sub,person))return;
        }
        if(jobs.Length!=0){
            if(open!=null){
                if(mark==null||!await RestoreMark(person,mark)){
                    await Conflict(person,"ReturnAfterDismissal");return;
                }
                if(!dry)await db.Save("HrOffboardingCase",new(){["CaseStatus"]="Cancelled",["UpdatedAt"]=DateTime.UtcNow},open.S("_id"));
            }
            // Don't forget a parallel job that disappeared without a dismissal or a transfer.
            var missing=(before?.Jobs??[]).Where(old=>keys.Contains(old.Person)&&!jobs.Contains(old)&&
                !hr.Dismissed.Concat(hr.History.Where(d=>jobs.Any(j=>j.Employee==d.Employee)))
                    .Any(d=>d.Last<=today&&(d with{Last=null})==old));
            var obs=new Observation([..jobs,..missing],hr.Active.Count(j=>j.Position==jobs[0].Position));
            if(!dry)await Observation.Consolidate(db,observations,keys,fid,obs);
            return;
        }
        if(open?.S("CaseStatus") is "Transferred" or "Invalidated" or "Manual")return;
        if(!int.TryParse(settings.S("ReplacementWaitDays"),out var days)||days is <1 or >3650)throw new Fault(422,"Неверный срок ожидания");
        var until=open==null?today.AddDays(days):DateOnly.Parse(open.S("WaitUntil"));
        var result=Offboarding.Decide(hr,fid,before,today,until,identities);
        if(result.State=="Unconfirmed"){await Conflict(person,result.State);return;}
        if(dry){changed++;return;}
        if(open==null){
            var job=before!.Jobs.First();
            open=await db.Save("HrOffboardingCase",new(){
                ["CaseId"]="K2-"+Guid.NewGuid().ToString("N"),["CaseStatus"]="Waiting",["PersonGID"]=fid,["EmployeeGID"]=job.Employee,
                ["PositionGID"]=job.Position,["LegalEntity"]=job.Legal,["WaitUntil"]=until.ToString("yyyy-MM-dd"),["CreatedAt"]=DateTime.UtcNow});
        }
        var cid=open.S("CaseId");
        await Invalidate(person,cid,"Окончательное увольнение");
        if(manual.Length==1&&manual[0].S("CaseStatus")=="Pending"){
            var sub=manual[0];
            if(DateOnly.Parse(sub.S("SubstitutionStartDate"))<=today&&DateOnly.Parse(sub.S("SubstitutionEndDate"))>=today){
                var substitute=identities.Group(sub.S("SubstitutePersonGID"));
                var target=substitute.Card;
                if(target==null||target.Yes(flag)||target.Yes("HrRobotExcluded")||target.S("HrEntityType")!="Person"||
                    !hr.Active.Any(j=>substitute.Keys.Contains(j.Person))||sub.S("PositionGID")!=open.S("PositionGID")){
                    await Conflict(person,"InvalidSubstitute");return;
                }
                var complete=await ProcessLinks(person,target,sub.S("CaseId"));
                await db.Save("HrSubstitutionCase",new(){["CaseStatus"]=complete?"Active":"Manual"},sub.S("_id"));
                return;
            }
        }
        if(result.State=="Waiting")return;
        var status="Manual";
        if(result.State=="Manual")await Conflict(person,"AmbiguousPosition");
        else{
            JsonObject? successor=null;
            if(result.Successor!=null){
                var group=identities.Group(result.Successor);
                successor=group.Card??persons.SingleOrDefault(p=>group.Keys.Contains(p.S("HrExternalId")));
                if(successor==null){
                    successor=await db.Save(people.ClassName,people.Map(hr.Get("Person",result.Successor),new(),true,false));
                    persons=[..persons,successor];
                    identityWrites+=await identities.Persist(db,group,successor);
                }
                if(successor.Yes("HrRobotExcluded")||successor.Yes(flag)||successor.S("HrEntityType")!="Person"){
                    await Conflict(person,"UnavailableSuccessor");return;
                }
            }
            if(await ProcessLinks(person,successor,cid))status=successor==null?"Invalidated":"Transferred";
        }
        await db.Save("HrOffboardingCase",new(){["CaseStatus"]=status,["UpdatedAt"]=DateTime.UtcNow},open.S("_id"));
    }
    static bool Match(string filter,string name)=>Resources.Eligible(filter,name);
    async Task<bool> RestoreMark(JsonObject person,JsonObject l){
        var patch=Offboarding.Restoration(person,l,flag,reason,settings.S("InactiveReasonSeparator"));
        if(patch==null)return false;
        await Write(person,patch);
        if(!dry)await db.Save("HrObjectInvalidationLog",new(){["Result"]="Reversed"},l.S("_id"));
        return true;
    }
    async Task<bool> Reverse(JsonObject sub,JsonObject person){
        var transfers=(await db.Cards("HrRelationTransferLog")).Where(l=>l.S("CaseId")==sub.S("CaseId"));
        foreach(var l in transfers.Where(x=>x.S("Result")!="Reversed")){
            var cls=l.S("SourceClass");var id=l.S("SourceCardId");var domain=l.S("DomainName");
            var obj=await db.Card(cls,id);
            var substitute=persons.SingleOrDefault(p=>p.S("_id")==l.S("NewTargetCardId"));
            var links=await db.Relations(cls,id);
            var link=links.SingleOrDefault(r=>r.S("_id")==l.S("Notes")&&r.S("_type")==domain&&r.S("_destinationId")==l.S("NewTargetCardId"));
            if(l.S("Result")!="Done"||substitute==null||link==null||obj.Yes("HrRobotExcluded")||substitute.Yes("HrRobotExcluded")||
               l.S("OldTargetCardId")!=person.S("_id")||links.Any(r=>r.S("_type")==domain&&r.S("_destinationId")==person.S("_id"))||
               DateTimeOffset.Parse(obj.S("_beginDate"))>DateTimeOffset.Parse(l.S("TransferredAt"))){
                await Conflict(person,"SubstitutionRequiresReview");return false;
            }
            await Guard(person);await Guard(obj);await Guard(substitute);
            await db.Link(domain,cls,id,people.ClassName,person.S("_id"),link.S("_id"));
            await db.Save("HrRelationTransferLog",new(){["Result"]="Reversed"},l.S("_id"));
        }
        await db.Save("HrSubstitutionCase",new(){["CaseStatus"]="Closed"},sub.S("_id"));
        return true;
    }
    async Task Invalidate(JsonObject card,string cid,string text){
        var (flag,reason)=card.S("_type")==people.ClassName?new MarkFields(this.flag,this.reason):
            schema.Business.GetValueOrDefault(card.S("_type"),fallback);
        if(!card.ContainsKey(flag)||!card.ContainsKey(reason)||!card.ContainsKey("HrRobotExcluded"))
            throw new Fault(422,"Проверьте поля ручного управления и неактуальности");
        var msg=text+" ["+cid+"]";
        var patch=Offboarding.Invalidate(card,flag,reason,msg,settings.S("InactiveReasonSeparator"));
        if(patch.Count==0)return;
        var entry=new JsonObject{["CaseId"]=cid,["ClassName"]=card.S("_type"),["CardId"]=card.S("_id"),["InactiveFieldName"]=flag,
            ["InactiveReasonFieldName"]=reason,["PreviousInactiveValue"]=card.Yes(flag),["PreviousReason"]=card.S(reason),
            ["AppendedReason"]=msg,["InvalidatedAt"]=DateTime.UtcNow,["Result"]="Pending"};
        var log=await db.Save("HrObjectInvalidationLog",entry);
        await Write(card,patch);
        await db.Save("HrObjectInvalidationLog",new(){["Result"]="Done",["Notes"]=card.S("_beginDate")},log.S("_id"));
    }
    async Task<bool> ProcessLinks(JsonObject person,JsonObject? successor,string cid){
        bool InactiveOwner(JsonObject link){
            var owner=persons.SingleOrDefault(p=>p.S("_id")==link.S("_destinationId"));
            if(owner==null||owner.Yes("HrRobotExcluded")||!owner.Yes(flag))return false;
            var group=identities.Group(owner.S("HrExternalId"));
            return !group.Conflict&&!hr.Active.Any(j=>group.Keys.Contains(j.Person));
        }
        var business=(config["Worker:BusinessClasses"]??"K2TestBusinessObject").Split(',',StringSplitOptions.TrimEntries);
        var domains=(config["Worker:ResponsibilityDomains"]??"K2Responsible").Split(',',StringSplitOptions.TrimEntries);
        var hrClasses=(await profiles.All()).Values.Select(p=>p.ClassName).ToHashSet();
        var ok=true;
        foreach(var link in await db.Relations(people.ClassName,person.S("_id"))){
            // CMDBuild card relations are oriented relative to the card being queried.
            var cls=link.S("_destinationType");var domain=link.S("_type");
            if(!business.Contains(cls)||!domains.Contains(domain)||hrClasses.Contains(cls)||cls.StartsWith("Hr")||Manifest.Current.Technical.Any(t=>t.Name==cls)||
                link.S("_sourceId")!=person.S("_id")||link.S("_direction")!="inverse"||
                !Match(settings.S(successor==null?"InvalidationDomainFilter":"TransferDomainFilter"),domain)||
                successor==null&&!Match(settings.S("InvalidationClassFilter"),cls))continue;
            var obj=await db.Card(cls,link.S("_destinationId"));
            if(obj.Yes("HrRobotExcluded"))continue;
            var current=(await db.Relations(cls,obj.S("_id"))).Where(l=>domains.Contains(l.S("_type"))).ToArray();
            if(!current.Any(l=>l.S("_id")==link.S("_id")&&l.S("_destinationId")==person.S("_id"))){
                ok=false;await Conflict(obj,"RelationChanged");continue;
            }
            var others=current.Where(l=>l.S("_id")!=link.S("_id")).ToArray();
            await Guard(person);
            if(successor==null){
                if(others.Any(l=>!InactiveOwner(l)))continue;
                await Invalidate(obj,cid,"Нет преемника");
            }else{
                if(!obj.ContainsKey("HrRobotExcluded")||others.Any(l=>l.S("_type")==domain&&l.S("_destinationId")==successor.S("_id"))){
                    ok=false;await Conflict(obj,"RelationConflict");continue;
                }
                await Guard(obj);await Guard(successor);
                var log=await db.Save("HrRelationTransferLog",new(){["CaseId"]=cid,["SourceClass"]=cls,["SourceCardId"]=obj.S("_id"),
                    ["DomainName"]=domain,["OldTargetClass"]=people.ClassName,["OldTargetCardId"]=person.S("_id"),
                    ["NewTargetClass"]=people.ClassName,["NewTargetCardId"]=successor.S("_id"),["Result"]="Pending",["TransferredAt"]=DateTime.UtcNow});
                await db.Link(domain,cls,obj.S("_id"),people.ClassName,successor.S("_id"),link.S("_id"));
                var moved=(await db.Relations(cls,obj.S("_id"))).SingleOrDefault(l=>l.S("_type")==domain&&l.S("_destinationId")==successor.S("_id"));
                if(moved==null)throw new Fault(502,"CMDBuild не подтвердил перенос");
                await db.Save("HrRelationTransferLog",new(){["Result"]="Done",["Notes"]=moved.S("_id")},log.S("_id"));
                changed++;
            }
        }
        return ok;
    }
}
