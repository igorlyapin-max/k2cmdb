using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

static class Live
{
    public static async Task Run(){
        var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Development"});
        var config=b.Configuration;
        b.Logging.ClearProviders().AddJsonConsole().SetMinimumLevel(LogLevel.Warning);
        b.Services.AddHttpClient("backend");
        config["CMDB:Url"]="http://127.0.0.1:8090/cmdbuild";
        config["HR:Url"]="http://127.0.0.1:5121";
        config["HR:ExpectedCompanies"]="1,2,3";
        var prefix=Environment.GetEnvironmentVariable("MOCK_PREFIX");
        if(string.IsNullOrWhiteSpace(prefix)||!prefix.StartsWith("QA"))throw new Exception("Set unique QA prefix");
        var mode=Environment.GetEnvironmentVariable("QA_SCENARIO")??"successor";
        if(mode is not ("rehire" or "substitute" or "successor" or "dismiss"))throw new Exception("Unknown QA scenario");
        config["Worker:BusinessClasses"]="K2TestBusinessObject";
        config["Worker:ResponsibilityDomains"]="K2Responsible,K2TestOwner";
        config["Worker:TestPerson"]=prefix+"F1";
        var temp=Directory.CreateTempSubdirectory("k2-robot-");
        try{
            config["Storage:Path"]=Path.Combine(temp.FullName,"live.db");
            using var store=new Store(Store.Location(config),init:true);
            store.SetConfig(TestConfig.Create());
            store.ConfigureSources(new(){["1"]="SAP",["2"]="SAP",["3"]="SAP"});
            store.Configure(new(){["Enabled"]=true,["DryRun"]=false,["ReplacementWaitDays"]=60,
                ["EmailEnrichmentEnabled"]=false,["InactiveFlagFieldName"]="IsInactive",["InactiveReasonFieldName"]="InactiveReason",
                ["InactiveReasonSeparator"]="; ",["InvalidationClassFilter"]="*",["TransferDomainFilter"]="*",["InvalidationDomainFilter"]="*"});
            await using var app=b.Build();
            var factory=app.Services.GetRequiredService<IHttpClientFactory>();
            var db=new Cmdb(factory,config,store);
            await db.Login();
            var source=new Source(factory,config);
            async Task Tick(string scenario,int day){
                using var client=factory.CreateClient("backend");
                using var response=await client.PostAsJsonAsync(config["HR:Url"]+"/test",new {scenario,day,size=200});
                response.EnsureSuccessStatusCode();
                config["Worker:TestDate"]=new DateOnly(2026,1,1).AddDays(day).ToString("yyyy-MM-dd");
                var robot=new Robot(db,new Profiles(db),source,config,app.Services.GetRequiredService<ILogger<Robot>>(),app.Environment);
                var result=await robot.Run();
                Console.WriteLine(result);
                var run=store.Query("SELECT * FROM SyncRuns WHERE runId=$0",Store.Decode<JsonObject>(Store.Encode(result)).S("runId")).Single();
                if(run.S("state")!="Completed"||run.S("scanned")!="1"||run.S("dry")!="0"||run.S("conflicts")!="0")
                    throw new Exception($"Unexpected sync result: {scenario} day {day}");
                var pending=store.Query("SELECT kind,state FROM OperationBatches WHERE "+Store.OpenJobs).FirstOrDefault();
                if(pending!=null)throw new Exception($"Unfinished {pending.S("kind")}: {pending.S("state")}");
            }
            void ExpectCase(string status){
                var row=store.Cases().Single();
                if(row.S("PersonGID")!=prefix+"F1"||row.S("CaseStatus")!=status)
                    throw new Exception($"Expected offboarding {status}, got {row.S("CaseStatus")}");
            }
            var snap=await source.Read(true);
            var p=await new Profiles(db).For("Person");
            if(p.ClassName!="K2TestPerson")throw new Exception("Live test requires K2TestPerson");
            var person=await db.Save(p.ClassName,p.Map(snap.Get("Person",prefix+"F1"),new(),true,true));
            var obj=await db.Save("K2TestBusinessObject",new(){["Description"]=prefix,["InactiveReason"]="Ручная запись"});
            var sid=obj.S("_id");
            if(mode is "successor" or "substitute")await db.Save("K2TestBusinessObject",new(){["Owner"]=long.Parse(person.S("_id"))},sid);
            Task<JsonObject> Read()=>db.Card("K2TestBusinessObject",sid);
            await db.Link("K2Responsible","K2TestBusinessObject",sid,p.ClassName,person.S("_id"));
            var secondary=await db.Save(p.ClassName,p.Map(snap.Get("Person",prefix+"F2"),new(),true,true));
            if(mode=="substitute"){
                const string end="2026-02-01";
                store.Exec("""
                    INSERT INTO SubstitutionCases(CaseId,OriginalPersonGID,SubstitutePersonGID,PositionGID,
                        SubstitutionStartDate,SubstitutionEndDate,CaseStatus,CreatedAt,_beginDate)
                    VALUES($0,$1,$2,'P1','2026-01-01',$3,'Pending',$4,$4)
                    ""","K2-"+prefix,prefix+"F1",prefix+"F2",end,Store.Now);
            }
            var shared=await db.Save("K2TestBusinessObject",new(){["Description"]=prefix+" shared"});
            var excluded=await db.Save("K2TestBusinessObject",new(){["Description"]=prefix+" excluded",["HrRobotExcluded"]=true});
            foreach(var card in new[]{shared,excluded})
                await db.Link("K2Responsible","K2TestBusinessObject",card.S("_id"),p.ClassName,person.S("_id"));
            await db.Link("K2Responsible","K2TestBusinessObject",shared.S("_id"),p.ClassName,secondary.S("_id"));
            await Tick("base",0);
            var binding=store.Aliases().Single(r=>r.S("PersonGID")==prefix+"F1");
            if(binding.S("PersonCard")!=person.S("_id")||binding.S("PhysicalGID")!=prefix+"PH1"||binding.S("MatchStatus")!="Confirmed")
                throw new Exception("Identity reference mismatch");
            try{await Tick("partial",0);throw new Exception("Partial feed accepted");}catch(Fault err)when(err.Status==502){}
            if(store.Query("SELECT runId FROM SyncRuns WHERE state='Failed'").Length!=1||store.Cases().Length!=0)
                throw new Exception("Partial feed was not rejected cleanly");
            if(mode=="substitute"){
                // The substitute is already co-owner of this object; explicitly exclude it.
                await db.Save("K2TestBusinessObject",new(){["HrRobotExcluded"]=true},shared.S("_id"));
            }
            await Tick("dismiss",0);
            ExpectCase("Waiting");
            if(!(await db.Card(p.ClassName,person.S("_id"))).Yes("IsInactive"))throw new Exception("No dismissal");
            if(mode=="substitute"){
                var temporary=await db.Relations("K2TestBusinessObject",sid);
                if(store.Subs().Single().S("CaseStatus")!="Active"||temporary.Length!=2||
                   temporary.Any(l=>l.S("_destinationId")!=secondary.S("_id"))||(await Read()).S("Owner")!=secondary.S("_id"))
                    throw new Exception("No temporary transfer");
                await Tick("cancel",10);
                ExpectCase("Cancelled");
                var returned=await db.Relations("K2TestBusinessObject",sid);
                if(store.Subs().Single().S("CaseStatus")!="Closed"||returned.Length!=2||
                    returned.Any(l=>l.S("_destinationId")!=person.S("_id"))||(await Read()).S("Owner")!=person.S("_id")||
                    (await db.Card(p.ClassName,person.S("_id"))).Yes("IsInactive"))throw new Exception("No rollback");
                Console.WriteLine("Live OK substitute "+prefix);
                return;
            }
            await Tick("dismiss",59);
            ExpectCase("Waiting");
            if((await Read()).Yes("IsInactive"))throw new Exception("Premature expiration");
            if(mode=="rehire"){
                await Tick("rehire",60);
                ExpectCase("Cancelled");
                var alias=store.Aliases().Single(r=>r.S("PersonGID")==prefix+"F203");
                if(alias.S("PrimaryGID")!=prefix+"F1"||alias.S("PersonCard")!=person.S("_id")||
                   alias.S("MatchMethod")!="Auto"||alias.S("MatchStatus")!="Confirmed")
                    throw new Exception("Rehire alias not confirmed automatically");
                if((await db.Card(p.ClassName,person.S("_id"))).Yes("IsInactive")||(await Read()).Yes("IsInactive")||
                   (await db.Cards(p.ClassName)).Any(c=>c.S("HrExternalId")==prefix+"F203"))
                    throw new Exception("Rehire created a duplicate or expired");
                Console.WriteLine("Live OK rehire "+prefix);
                return;
            }
            await Tick(mode,60);
            ExpectCase(mode=="successor"?"Transferred":"Invalidated");
            await Tick(mode,61);
            ExpectCase(mode=="successor"?"Transferred":"Invalidated");
            if((await db.Card("K2TestBusinessObject",shared.S("_id"))).Yes("IsInactive")||
               (await db.Card("K2TestBusinessObject",excluded.S("_id"))).Yes("IsInactive")||
               (await db.Relations("K2TestBusinessObject",excluded.S("_id"))).Single().S("_destinationId")!=person.S("_id"))
                throw new Exception("Protected object changed");
            if(mode=="successor"){
                var next=(await db.Cards(p.ClassName)).Single(x=>x.S("HrExternalId")==prefix+"F201");
                var links=await db.Relations("K2TestBusinessObject",sid);
                if(links.Length!=2||links.Any(l=>l.S("_destinationId")!=next.S("_id"))||
                    (await Read()).S("Owner")!=next.S("_id"))throw new Exception("Incomplete multi-domain transfer");
            }else if(mode=="dismiss"){
                var final=await Read();
                if(!final.Yes("IsInactive")||!final.S("InactiveReason").StartsWith("Ручная запись"))throw new Exception("Invalid expiry");
            }
            Console.WriteLine("Live OK "+mode+" "+prefix);
        }finally{
            temp.Delete(recursive:true);
        }
    }
}
