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
        config["Worker:BusinessClasses"]="K2TestBusinessObject";
        config["Worker:ResponsibilityDomains"]="K2Responsible,K2TestOwner";
        config["Worker:SettingsCode"]=prefix;
        config["Worker:TestPerson"]=prefix+"F1";
        await using var app=b.Build();
        var factory=app.Services.GetRequiredService<IHttpClientFactory>();
        var db=new Cmdb(factory,config);
        await db.Login();
        var source=new Source(factory,config);
        var mode=Environment.GetEnvironmentVariable("QA_SCENARIO")??"successor";
        async Task Tick(string scenario,int day){
            using var client=factory.CreateClient("backend");
            (await client.PostAsJsonAsync(config["HR:Url"]+"/test",new {scenario,day,size=200})).EnsureSuccessStatusCode();
            config["Worker:TestDate"]=new DateOnly(2026,1,1).AddDays(day).ToString("yyyy-MM-dd");
            var robot=new Robot(db,new Profiles(db),source,config,app.Services.GetRequiredService<ILogger<Robot>>(),app.Environment);
            Console.WriteLine(await robot.Run());
        }
        var settings=await db.Save("HrSyncSettings",new(){["Code"]=prefix,["Description"]="Проверка "+prefix,["ReplacementWaitDays"]=60,
            ["Enabled"]=true,["DryRun"]=false,["InactiveFlagFieldName"]="IsInactive",["InactiveReasonFieldName"]="InactiveReason",
            ["InactiveReasonSeparator"]="; ",["InvalidationClassFilter"]="*",["TransferDomainFilter"]="*",["InvalidationDomainFilter"]="*"});
        try{
            var snap=await source.Read(true);
            var p=await new Profiles(db).For("Person");
            if(p.ClassName!="K2TestPerson")throw new Exception("Live test requires K2TestPerson");
            var person=await db.Save(p.ClassName,p.Map(snap.Get("Person",prefix+"F1"),new(),true,true));
            var obj=await db.Save("K2TestBusinessObject",new(){["Description"]=prefix,["InactiveReason"]="Ручная запись"});
            var sid=obj.S("_id");
            if(mode=="successor")await db.Save("K2TestBusinessObject",new(){["Owner"]=long.Parse(person.S("_id"))},sid);
            Task<JsonObject> Read()=>db.Card("K2TestBusinessObject",sid);
            await db.Link("K2Responsible","K2TestBusinessObject",sid,p.ClassName,person.S("_id"));
            var secondary=await db.Save(p.ClassName,p.Map(snap.Get("Person",prefix+"F2"),new(),true,true));
            if(mode=="substitute"){
                await db.Save("HrSubstitutionCase",new(){["CaseId"]="K2-"+prefix,["Source"]="Manual",["CaseStatus"]="Pending",
                    ["PositionGID"]="P1",["OriginalPersonGID"]=prefix+"F1",["SubstitutePersonGID"]=prefix+"F2",
                    ["SubstitutionStartDate"]="2026-01-01",["SubstitutionEndDate"]="2026-01-31"});
            }
            var shared=await db.Save("K2TestBusinessObject",new(){["Description"]=prefix+" shared"});
            var excluded=await db.Save("K2TestBusinessObject",new(){["Description"]=prefix+" excluded",["HrRobotExcluded"]=true});
            foreach(var card in new[]{shared,excluded})
                await db.Link("K2Responsible","K2TestBusinessObject",card.S("_id"),p.ClassName,person.S("_id"));
            await db.Link("K2Responsible","K2TestBusinessObject",shared.S("_id"),p.ClassName,secondary.S("_id"));
            await Tick("base",0);
            var bindings=(await db.Cards(Identities.Class)).Where(r=>r.S("PersonGID")==prefix+"F1").ToArray();
            if(bindings.Length!=1||bindings[0].S("PersonCard")!=person.S("_id")||bindings[0].S("PhysicalGID")!=prefix+"PH1")
                throw new Exception("Identity reference mismatch");
            try{await Tick("partial",0);throw new Exception("Partial feed accepted");}catch(Fault err)when(err.Status==502){}
            if(mode=="substitute"){
                // The substitute is already co-owner of this object; explicitly exclude it.
                await db.Save("K2TestBusinessObject",new(){["HrRobotExcluded"]=true},shared.S("_id"));
            }
            await Tick("dismiss",0);
            if(!(await db.Card(p.ClassName,person.S("_id"))).Yes("IsInactive"))throw new Exception("No dismissal");
            if(mode=="substitute"){
                if((await db.Relations("K2TestBusinessObject",sid)).Single().S("_destinationId")!=secondary.S("_id"))
                    throw new Exception("No temporary transfer");
                await Tick("cancel",10);
                if((await db.Relations("K2TestBusinessObject",sid)).Single().S("_destinationId")!=person.S("_id")||
                    (await db.Card(p.ClassName,person.S("_id"))).Yes("IsInactive"))throw new Exception("No rollback");
                Console.WriteLine("Live OK substitute "+prefix);
                return;
            }
            await Tick("dismiss",59);
            if((await Read()).Yes("IsInactive"))throw new Exception("Premature expiration");
            if(mode=="rehire"){
                // Supply the synthetic mapping only to this test. Never change global source settings.
                using var client=factory.CreateClient("backend");
                (await client.PostAsJsonAsync(config["HR:Url"]+"/test",new {scenario="rehire",day=60,size=200})).EnsureSuccessStatusCode();
                var current=await source.Read(true);
                var index=new Identities(current,[person],bindings,new(){{"1","SAP"}});
                var group=index.Group(prefix+"F1");
                if(group.Keys.Length!=2||group.Conflict)throw new Exception("Alias not discovered");
                var liveIndex=await Identities.Load(db,current,p.ClassName);
                await liveIndex.Persist(db,group,person,manual:true);
                await Tick("rehire",60);
                if((await db.Card(p.ClassName,person.S("_id"))).Yes("IsInactive")||(await Read()).Yes("IsInactive")||
                   (await db.Cards(p.ClassName)).Any(c=>c.S("HrExternalId")==prefix+"F203"))
                    throw new Exception("Rehire created a duplicate or expired");
                Console.WriteLine("Live OK rehire "+prefix);
                return;
            }
            await Tick(mode,60);
            await Tick(mode,61);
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
            await db.Save("HrSyncSettings",new(){["Enabled"]=false,["DryRun"]=true},settings.S("_id"));
        }
    }
}
