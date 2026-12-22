using System.Text.Json.Nodes;

partial class Processing(Cmdb db,Profiles profiles,IConfiguration config,Source source)
{
    Store StoreDb=>db.StoreDb;
    readonly Resources resources=new(db,profiles,config,new WidgetTickets());
    static Fault Changed()=>new(409,"Состояние объекта или назначения изменилось");
    static bool Matches(JsonObject value,JsonObject patch)=>patch.All(x=>value.ContainsKey(x.Key)&&
        (JsonNode.DeepEquals(value[x.Key],x.Value)||value.S(x.Key)==(x.Value?.ToString()??"")));
    public static Work Change(JsonObject card,JsonObject patch){
        JsonObject previous=[];
        foreach(var (k,_) in patch)previous[k]=card[k]?.DeepClone();
        return new(new("",card.S("_type"),card.S("_id"),card.S("Description"),"","","",card.S("_beginDate"),"",true,""),
            patch,previous,card.S("HrExternalId"));
    }
    public static Work Restore(Store store,JsonObject person,JsonObject open){
        var item=store.Items(open.S("MarkId")).SingleOrDefault()??throw Changed();
        var old=Store.Decode<Work>(item.S("snapshot"));
        if(old.Row.CardId!=person.S("_id")||item.S("state")!="Completed"||person.S("_beginDate")==""||
            person.S("_type")!=old.Row.ClassName||person.Yes("HrRobotExcluded")||person.S("HrExternalId")!=old.Key||
            old.Before==null||!Matches(person,old.Patch))throw Changed();
        return Change(person,old.Before);
    }
    public async Task<List<Work>> Transfers(string from,string to){
        List<Work> items=[];
        foreach(var row in await resources.Rows(from,to)){
            if(row.Blocked=="Ручное управление ресурсом")continue;
            if(row.Blocked!="")throw new Fault(409,row.Blocked);
            items.Add(await resources.Prepare(row,from,to));
        }
        return items;
    }
    // A reference PUT advances the whole card version, including for its other assignments.
    static Dictionary<(string,string),string> ReferenceVersions(JsonObject[] items){
        Dictionary<(string,string),string> versions=[];
        foreach(var item in items.Where(i=>i.S("confirmedId")!=""&&i.S("ref")!=""))
            versions[(item.S("class"),item.S("card"))]=item.S("version");
        return versions;
    }
    public async Task<bool> InvalidateAllowed(JsonObject resource,string owner,Identities ids,Snapshot hr){
        var domains=(config["Worker:ResponsibilityDomains"]??"K2Responsible").Split(',',StringSplitOptions.TrimEntries);
        var field=(await profiles.Config()).Entities["Person"].Flag;
        foreach(var link in await db.Relations(resource.S("_type"),resource.S("_id"))){
            if(!domains.Contains(link.S("_type"))||link.S("_destinationId")==owner)continue;
            var person=ids.People.SingleOrDefault(p=>p.S("_id")==link.S("_destinationId"));
            if(person==null||person.Yes("HrRobotExcluded")||!person.Yes(field))return false;
            var group=ids.Group(person.S("HrExternalId"));
            if(group.Conflict||hr.Active.Any(j=>group.Keys.Contains(j.Person)))return false;
        }
        return true;
    }
    static readonly int[] Delays=[10,30,60,300,900,1800];
    public async Task Run(string id,bool login=true,DateOnly? effectiveDate=null){
        var today=effectiveDate??Robot.Today(config);
        var job=StoreDb.Job(id);
        if(job.S("state") is "Paused" or "Completed" or "RequiresReview" or "Cancelled")return;
        var kind=job.S("kind");
        var ctx=Store.Decode<JobContext>(job.S("context"));
        var cls=job.S("people");
        var from=job.S("fromId");
        var to=job.S("toId");
        try{
            StoreDb.Check();
            if(login)await db.Login();
            if(kind=="Consolidate"){
                await CardMerge.Execute(db,profiles,job,ctx);
                return;
            }
            var setup=(await profiles.Config()).Entities["Person"];
            if(cls!=setup.ClassName)throw Changed();
            var settings=StoreDb.Settings();
            if(kind is not ("Manual" or "Merge")&&(!settings.Yes("Enabled")||!bool.TryParse(settings.S("DryRun"),out var dry)||dry))return;
            Snapshot? hr=null;
            Identities? ids=null;
            if(kind is not ("Manual" or "Merge")){
                if(string.IsNullOrWhiteSpace(config["HR:ExpectedCompanies"])||string.IsNullOrWhiteSpace(config["HR:Url"]))throw Changed();
                hr=await source.Read(true,StoreDb.Observations().Values.SelectMany(r=>Observation.Read(r).Jobs));
                if(hr.InfoUnavailable&&kind is "Invalidate" or "Transfer" or "Substitute" or "Return")
                    throw new Fault(503,"Не удалось получить полный ответ Employee.Info");
                ids=await Identities.Load(db,hr,cls);
                var original=ids.Group(ctx.SourceKey);
                if(original.Card.S("_id")!=(kind=="Return"?to:from))throw Changed();
                var active=hr.Active.Any(x=>original.Keys.Contains(x.Person));
                if(original.Conflict)throw Changed();
                if(kind is "Transfer" or "Invalidate"&&StoreDb.Cases().Any(c=>c.S("CaseId")==job.S("caseId")&&c.S("Review")=="InterruptedDecision"))
                    throw new Fault(409,"Подтвердите исправление HR в разделе «Увольнения»");
                if(kind=="Substitute"&&(active||Expired(job,today))){
                    await EndSubstitution(job,ctx,today);
                    return;
                }
                if(kind=="Mark"&&active){
                    // A response lost before rehire must not indefinitely reserve the card.
                    var item=StoreDb.Items(id).Single();
                    var mark=Store.Decode<Work>(item.S("snapshot"));
                    var current=await db.Card(cls,from);
                    if(current.Yes("HrRobotExcluded")||current.S("HrExternalId")!=ctx.SourceKey)throw Changed();
                    if(Matches(current,mark.Patch)){
                        StoreDb.Exec("UPDATE OperationItems SET state='Completed',version=$1,confirmedId=$2 WHERE id=$0",
                            item.S("id"),current.S("_beginDate"),from);
                        StoreDb.Progress(id,"Verifying");
                        StoreDb.Finish(job,ctx);
                    }else if(mark.Before!=null&&Matches(current,mark.Before)){
                        StoreDb.Write(c=>{
                            if(c.Exec("UPDATE OperationBatches SET state='Cancelled',updated=$1 WHERE id=$0 AND state!='Paused'",id,Store.Now)!=1)
                                throw Changed();
                            c.Exec("UPDATE OffboardingCases SET CaseStatus='Cancelled' WHERE MarkId=$0",id);
                            return 0;
                        });
                    }else throw Changed();
                    return;
                }
                if(kind=="Restore"&&!active||kind is not ("Restore" or "Return")&&active)throw Changed();
                if(kind is "Mark" or "Invalidate" or "Substitute"){
                    var open=StoreDb.Cases().SingleOrDefault(c=>kind=="Substitute"?
                        c.S("PersonGID")==ctx.SourceKey&&c.S("CaseStatus")=="Waiting":c.S("CaseId")==job.S("caseId"))??throw Changed();
                    var before=Observation.Combine(StoreDb.Observations(),original.Keys);
                    var decision=Offboarding.Decide(hr,ctx.SourceKey,before,today,DateOnly.Parse(open.S("WaitUntil")),ids,
                        StoreDb.RefreshEvidence(open.S("CaseId"),hr,before,original.Keys,today,true));
                    if(decision.State is "Unconfirmed" or "IdentityConflict"||kind=="Invalidate"&&decision.State!="Expired")throw Changed();
                }
                if(kind is "Transfer" or "Substitute"){
                    var target=ids.Group(ctx.TargetKey);
                    if(target.Card.S("_id")!=to||!hr.Active.Any(x=>target.Keys.Contains(x.Person)))throw Changed();
                    if(kind=="Transfer"){
                        var before=Observation.Combine(StoreDb.Observations(),original.Keys);
                        var open=StoreDb.Cases().Single(c=>c.S("CaseId")==job.S("caseId"));
                        var decision=Offboarding.Decide(hr,ctx.SourceKey,before,today,DateOnly.Parse(open.S("WaitUntil")),ids,
                            StoreDb.RefreshEvidence(open.S("CaseId"),hr,before,original.Keys,today,true));
                        if(decision.Successor!=ctx.TargetKey||!hr.Active.Any(x=>x.Person==ctx.TargetKey&&x.Position==ctx.Position&&
                            x.Legal==ctx.Legal&&x.Hire.ToString("yyyy-MM-dd")==ctx.Hire))throw Changed();
                    }else if(DateOnly.Parse(StoreDb.Subs().Single(c=>c.S("CaseId")==job.S("caseId")).S("SubstitutionEndDate"))<today)throw Changed();
                }
            }
            async Task GuardPeople(){
                if(kind=="Merge")return;
                var a=await db.Card(cls,from);
                if(kind=="Manual"?a.S("_beginDate")!=ctx.FromVersion:
                    a.Yes("HrRobotExcluded")||a.S("HrExternalId")!=(kind=="Return"?ctx.TargetKey:ctx.SourceKey))throw Changed();
                if(to=="")return;
                var b=await db.Card(cls,to);
                if(kind!="Return"&&(!b.ContainsKey(setup.Flag)||b.Yes(setup.Flag)))throw Changed();
                if(kind=="Manual"?b.S("_beginDate")!=ctx.ToVersion:b.Yes("HrRobotExcluded")||
                    b.S("HrExternalId")!=(kind=="Return"?ctx.SourceKey:ids!.Group(ctx.TargetKey).Card.S("HrExternalId")))throw Changed();
            }
            await GuardPeople();
            StoreDb.Progress(id,"Running");
            var items=StoreDb.Items(id);
            if(items.Length!=int.Parse(job.S("total")))throw Changed();
            var versions=ReferenceVersions(items);
            bool conflict=false;
            foreach(var verify in new[]{false,true}){
                if(verify){
                    StoreDb.Progress(id,"Verifying");
                    items=StoreDb.Items(id);
                }
                foreach(var item in items){
                    if(StoreDb.Job(id).S("state")=="Paused")return;
                    if(item.S("state")=="Skipped")continue;
                    var work=Store.Decode<Work>(item.S("snapshot"));
                    var row=work.Row;
                    var n=item.S("id");
                    var wasDone=item.S("confirmedId")!="";
                    if(!verify&&item.S("state")=="Completed")continue;
                    try{
                        if(row.Blocked!="")throw new Fault(409,row.Blocked);
                        var key=(row.ClassName,row.CardId);
                        var resource=await db.Card(row.ClassName,row.CardId);
                        if(resource.S("_type")!=row.ClassName||!resource.ContainsKey("HrRobotExcluded")||
                            resource.Yes("HrRobotExcluded")&&kind!="Merge")throw Changed();
                        var patch=work.Patch;
                        if(kind=="Merge"&&row.CardId==from&&(resource.Yes("HrRobotExcluded")||
                            patch.Count==0&&resource.S("_beginDate")!=row.Updated))throw Changed();
                        var relation=row.Domain!="";
                        async Task<JsonObject?> Applied(){
                            if(!relation)return Matches(resource,patch)?resource:null;
                            var links=(await db.Relations(row.ClassName,row.CardId)).Where(l=>l.S("_type")==row.Domain).ToArray();
                            var moved=links.Where(l=>l.S("_destinationId")==to).ToArray();
                            var old=links.Where(l=>l.S("_destinationId")==from).ToArray();
                            if(moved.Length==1&&old.Length==0){
                                var link=moved[0];
                                if(link.S("_direction")!=(row.Direct?"direct":"inverse"))throw Changed();
                                if(row.Reference!=""){
                                    if(resource.S(row.Reference)!=to)throw Changed();
                                }else{
                                    var actual=await db.Get("domains/"+row.Domain+"/relations/"+Cmdb.Id(link.S("_id")));
                                    if(!Matches(actual,patch))throw Changed();
                                }
                                return link;
                            }
                            if(moved.Length!=0||old.Length!=1||old[0].S("_id")!=row.Id||
                                old[0].S("_beginDate")!=row.LinkUpdated||old[0].S("_direction")!=(row.Direct?"direct":"inverse")||
                                row.Reference!=""&&resource.S(row.Reference)!=from)throw Changed();
                            return null;
                        }
                        if(work.Key!=null&&resource.S("HrExternalId")!=work.Key)throw Changed();
                        var applied=await Applied();
                        if(wasDone){
                            if(applied==null||applied.S("_id")!=item.S("confirmedId")||applied.S("_beginDate")!=item.S("linkVersion")||
                                resource.S("_beginDate")!=versions.GetValueOrDefault(key,item.S("version")))throw Changed();
                            if(item.S("state")!="Completed")StoreDb.Exec("UPDATE OperationItems SET state='Completed',error='' WHERE id=$0",n);
                            continue;
                        }
                        if(applied==null){
                            if(work.Action=="ReviewReturn")throw Changed();
                            if(verify||resource.S("_beginDate")!=versions.GetValueOrDefault(key,row.Updated)||
                               work.Before!=null&&!Matches(resource,work.Before))throw Changed();
                            await GuardPeople();
                            if(kind=="Invalidate"){
                                var links=await db.Relations(row.ClassName,row.CardId);
                                if(!links.Any(l=>l.S("_destinationId")==from&&l.S("_id")==row.Id)||
                                    !await InvalidateAllowed(resource,from,ids!,hr!))throw Changed();
                            }
                            StoreDb.Check();
                            if(StoreDb.Exec("""
                                UPDATE OperationItems SET state='Applying',attempts=attempts+1 WHERE id=$0
                                AND EXISTS(SELECT 1 FROM OperationBatches WHERE id=$1 AND state='Running')
                                """,n,id)!=1)return;
                            if(!relation||row.Reference!="")await db.Conditional(Cmdb.CardPath(row.ClassName,row.CardId),resource.S("_beginDate"),patch);
                            else await db.Conditional(Cmdb.RelationPath(row.Domain,row.Id),row.LinkUpdated,patch);
                            StoreDb.Exec("UPDATE OperationItems SET state='Verifying' WHERE id=$0",n);
                            resource=await db.Card(row.ClassName,row.CardId);
                            applied=await Applied()??throw new Fault(502,"Изменение не подтверждено");
                        }
                        if(row.Reference!="")versions[key]=resource.S("_beginDate");
                        StoreDb.Exec("""
                            UPDATE OperationItems SET state='Completed',error='',version=$1,confirmedId=$2,linkVersion=$3 WHERE id=$0
                            """,n,resource.S("_beginDate"),applied.S("_id"),applied.S("_beginDate"));
                        if(!verify)StoreDb.Exec("UPDATE OperationBatches SET completed=(SELECT count(*) FROM OperationItems WHERE batch=$0 AND state='Completed') WHERE id=$0",id);
                    }catch(Fault e)when(e.Status<500&&e.Status is not (408 or 429)){
                        conflict=true;
                        StoreDb.Exec("UPDATE OperationItems SET state='Conflict',error=$1 WHERE id=$0",n,e.Message);
                        if(kind is "Merge" or "Mark" or "Restore")throw;
                    }
                }
                if(conflict)throw Changed();
            }
            if(kind=="Transfer"&&(await Transfers(from,to)).Count>0)
                throw new Fault(409,"Обнаружены дополнительные назначения. Сверьте состав вручную");
            if(kind=="Restore"&&hr!=null&&ids!=null){
                var keys=ids.Group(ctx.SourceKey).Keys;
                var jobs=hr.Active.Where(j=>keys.Contains(j.Person)).DistinctBy(j=>j.Key).ToArray();
                ctx=ctx with{Employment=new(jobs,hr.Active.Count(j=>j.Position==jobs[0].Position)),Keys=keys};
            }
            StoreDb.Finish(job,ctx);
        }catch(Exception e)when(e is Fault or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException){
            var retry=e is not Fault f||f.Status>=500||f.Status is 408 or 429;
            StoreDb.Progress(id,retry?"RetryPending":"RequiresReview",e is Fault fault?fault.Message:"Проверить доступность внешней системы",
                retry?Delays[Math.Min(int.Parse(job.S("tries")),Delays.Length-1)]:0);
        }catch(Exception e)when(e is InvalidOperationException or FormatException or KeyNotFoundException){
            StoreDb.Progress(id,"RequiresReview","Изменена конфигурация или данные задания");
        }
    }
}

class RecoveryWorker(IServiceScopeFactory scopes,Store store,IConfiguration config,ILogger<RecoveryWorker> log):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token){
        var prune=DateTime.MinValue;
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(2));
        do{
            try{
                if(!await Robot.Gate.WaitAsync(0,token))continue;
                try{
                    if(DateTime.UtcNow>=prune){
                        store.Prune(config.GetValue("Storage:RetentionDays",30));
                        prune=DateTime.UtcNow.AddHours(6);
                    }
                    foreach(var job in store.Query("SELECT id FROM OperationBatches WHERE "+Store.Runnable+" ORDER BY created")){
                        using var scope=scopes.CreateScope();
                        await scope.ServiceProvider.GetRequiredService<Processing>().Run(job.S("id"));
                    }
                }finally{Robot.Gate.Release();}
            }catch(Exception e){log.LogError("Recovery failed {ErrorType}",e.GetType().Name);}
        }while(await timer.WaitForNextTickAsync(token));
    }
}
