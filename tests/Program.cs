using System.Text.Json.Nodes;

var total=0;
void Check(bool valid,string name){
    if(!valid)throw new Exception(name);
    Console.WriteLine("OK "+name);
    total++;
}
var day=new DateOnly(2026,1,1);
var old=new Job("1","P1","E1","F1",day.AddYears(-1),null);
var other=new Job("2","P2","E2","F1",day.AddYears(-1),null);
var replacement=new Job("1","P1","E3","F3",day.AddDays(1),null);
var s=new Snapshot();
var before=new Observation([old],1);
string Case(int n,Observation? obs=null)=>Offboarding.Decide(s,"F1",obs??before,day.AddDays(n),day.AddDays(60)).State;
Check(Case(1)=="Unconfirmed","absence is not dismissal");
var proof=new[]{old with{Last=day}};
Check(Offboarding.Decide(s,"F1",before,day.AddDays(6),day.AddDays(60),evidence:proof).State=="Unconfirmed","missing dismissal inside history cannot be recycled");
Check(Offboarding.Decide(s,"F1",before,day.AddDays(500),day.AddDays(400),evidence:proof).State=="Expired","confirmed dismissal survives history truncation");
var later=new Snapshot{HistoryDays=5};
later.Active.Add(replacement);
Check(Offboarding.Decide(later,"F1",before,day.AddDays(6),day.AddDays(60),evidence:proof).Successor=="F3","successor after dismissal has left HR window");
try{
    Profiles.CheckCreate(new(){["Required"]=new(){["writable"]=true,["mandatory"]=true}},new());
    throw new Exception("missing required automatic field");
}catch(Fault ex){Check(ex.Status==422,"missing automatic mandatory value blocks creation");}
s.History.Add(old with{Last=day});
Check(Case(1)=="Unconfirmed","history only");
s.Dismissed.Add(old with{Last=day});
s.Active.Add(other);
Check(Case(1)=="Active","employment in other legal entity");
s.Active.Clear();
Check(Case(59)=="Waiting","day 59");
Check(Case(60)=="Expired","day 60");
Check(Case(61)=="Expired","day 61");
Check(Case(61,new([old],2))=="Manual","multiple prior occupants");
Check(Case(61,new([old,other],1))=="Unconfirmed","missing dismissal");
s.Active.Add(replacement);
Check(Case(60)=="Transfer","single successor");
s.Active.Add(replacement with{Employee="E4",Person="F4"});
Check(Case(60)=="Manual","two successors");
s.Active.Clear();
s.Active.Add(replacement with{Hire=day.AddDays(61)});
Check(Case(61)=="Manual","late replacement");
s.Active.Clear();
s.Active.Add(replacement with{Position="P5"});
Check(Case(20)=="Waiting","different position");
s.Active.Add(old);
Check(Case(33)=="Active","dismissal cancelled");
var person=new JsonObject{["IsInactive"]=true,["InactiveReason"]="До робота"};
JsonObject Mark(JsonObject c)=>Offboarding.Invalidate(c,"IsInactive","InactiveReason","Уволен [1]","; ");
var marked=Mark(person);
Check(marked.S("InactiveReason")=="До робота; Уволен [1]"&&Mark(marked).Count==0,"idempotent append");
var p=Profile.Initial("Person",new("K2TestPerson","Физлицо","IsInactive","InactiveReason",[],true));
var item=new Item("Person","F1","Test",new(){["FullName"]="Test",["LastName"]=" Test "},["1"]);
var patch=p.Map(item,new(),true,true);
Check(patch.S("HrExternalId")=="F1"&&patch.S("Description")=="Test","new binding");
Check(p.Map(item,patch,false,false).Count==0,"repeat");
var local=new JsonObject{["Email"]="keep",["FullName"]="local"};
Check(!p.Map(item,local,false,true).ContainsKey("Email"),"missing email preserved");
var customized=p with{Rules=[new("LastName","LastName","Always","trim"),new("FullName","FullName","IfTargetEmpty")]};
var diff=customized.Map(item,local,false,true);
Check(diff.S("LastName")=="Test"&&!diff.ContainsKey("FullName"),"trim and if empty");
local["HrRobotExcluded"]=true;
try{p.Map(item,local,false,false);throw new Exception("excluded");}catch(Fault ex){Check(ex.Status==409,"manual flag");}
var catalogData=new Snapshot();
catalogData.Add("LegalEntity","1","Компания",new(),"1");
catalogData.Add("ManagerialUnit","M1","Дирекция",new());
catalogData.Add("ManagerialUnit","M2","Отдел",new(){["ParentGID"]="M1"});
catalogData.Add("ManagerialUnit","M3","Секция",new(){["ParentGID"]="M4"});
catalogData.Add("ManagerialUnit","M4","Группа",new(){["ParentGID"]="M3"});
catalogData.Add("ManagerialUnit","M5","Филиал",new(){["ParentGID"]="missing"});
foreach(var n in new[]{2,3,5}){
    catalogData.Add("Position","P"+n,"Инженер",new(){["ManagerialGID"]="M"+n},"1");
    catalogData.Add("Employee","E"+n,"Семёнов Семён Петрович",new(){["EmployeeID"]="000"+n},"1");
    catalogData.Active.Add(new("1","P"+n,"E"+n,"F1",day,null));
}
catalogData.Add("Person","F1","Семёнов Семён Петрович",new(),"1");
for(int i=2;i<=30;i++)catalogData.Add("Person","F"+i,"Иванов Иванович "+i,new(),"1");
var cat=catalogData.Catalog;
var all=cat.Find("Person","",_=>true);
Check(all.Total==0&&all.Matches.Length==0,"no automatic list");
var hit=cat.Find("Person"," пЕтр    Семенов ",_=>true);
Check(hit.Total==1&&hit.Matches[0].Id=="F1","partial reversed names, spaces, case and yo");
Check(cat.Find("Person","0003",_=>true).Matches.Single().Id=="F1","all employee numbers searched for person");
Check(cat.Find("Employee","0003",_=>true).Matches.Single().Id=="E3","employee number");
Check(cat.Find("Person","F2",_=>true).Matches[0].Id=="F2","exact ID first");
var many=cat.Find("Person","Иван",_=>true);
Check(many.Total==29&&many.Matches.Length==20,"limited results without losing total");
Check(cat.Find("Person","Иван",_=>false).Total==0,"visibility before count");
var assignments=cat.Assignments(hit.Matches[0],_=>true);
Check(assignments.Length==3&&assignments[0].ManagerialPath.SequenceEqual(["Дирекция","Отдел"])&&!assignments[0].Incomplete,"all jobs, root first");
Check(assignments[1].Incomplete&&assignments[1].ManagerialPath.Length==2,"cycle stops");
Check(assignments[2].Incomplete&&assignments[2].ManagerialPath.Single()=="Филиал","missing parent");
var partial=cat.Assignments(hit.Matches[0],i=>i.Id!="M1"&&i.Id!="E3");
Check(partial.Length==2&&partial[0].Incomplete&&partial[0].ManagerialPath.Single()=="Отдел","restricted paths");
var existing=new JsonObject{["_id"]=42,["HrExternalId"]="F1"};
Check(Binding.Resolve("Person",[],"").ImportStatus=="New","unbound");
Check(Binding.Resolve("Person",[existing],"").ImportStatus=="Imported","already imported");
Check(Binding.Resolve("Person",[existing],"42").ImportStatus=="Current","current card");
Check(Binding.Resolve("Employee",[existing,existing],"").ImportStatus=="Conflict","duplicate binding");
existing["HrRobotExcluded"]=true;
Check(Binding.Resolve("Person",[existing],"42").ImportStatus=="Excluded","excluded binding");
var attrs=new Dictionary<string,JsonObject>{{"LastName",new(){["description"]="Фамилия"}},{"FullName",new()}};
var comparison=customized.Compare(item,local,false,attrs);
Check(comparison.Length==2&&comparison[0].Changed&&comparison[0].Label=="Фамилия"&&comparison[0].After?.ToString()=="Test","preview transformation");
Check(!comparison[1].Changed&&comparison[1].After?.ToString()=="local","preview includes unchanged field");
var clear=p with{Rules=[new("MiddleName","LastName",Clear:true)]};
var cleared=clear.Compare(item,new(){["LastName"]="Previous"},false,attrs).Single();
Check(cleared.Changed&&cleared.After==null,"explicitly cleared value shown as empty");
var policy=new LoginPolicy("LDAP",["CN=K2 Admins,OU=Groups"],["authors"],["readers"]);
policy.Validate();
Check(policy.Match(["cn=k2 admins,ou=groups"]).Single()=="admin","LDAP group DN treated as one value");
Check(new Account("user",policy.Match(["authors","readers"])) is {Admin:false,Editor:true},"editor is not administrator");
Check(!new Account("user",policy.Match(["readers"])).Editor,"viewer cannot edit");
try{policy.Match(["other"]);throw new Exception("missing role");}catch(Fault e){Check(e.Status==403,"no automatic fallback role");}
try{(policy with{Admin=[]}).Validate();throw new Exception("empty admin");}catch(Fault e){Check(e.Status==422,"administrator group required");}
await ProviderChecks.Run(Check);
var manifest=Manifest.Current;
Check(manifest.Keys.Keys.ToHashSet().SetEquals(Spec.All.Keys),"schema covers all HR types");
var keySpec=manifest.Bindings.Single(a=>a.S("name")=="HrExternalId");
var candidate=keySpec.Copy();
candidate["writable"]=true;
Check(Manifest.Compatible(keySpec,candidate),"nullable unique key");
foreach(var (field,value) in new Dictionary<string,JsonNode>{{"mandatory",true},{"unique",false},{"maxLength",128},{"type","integer"}}){
    var bad=candidate.Copy();
    bad[field]=value;
    Check(!Manifest.Compatible(keySpec,bad),"incompatible key "+field);
}
var empty=SchemaConfig.Empty;
var staff=new EntitySetup("Staff","Сотрудник","Archived","ArchiveReason",[]);
empty.Entities.Add("Employee",staff);
empty.Validate();
Check(Profile.Initial("Employee",staff).Rules.Single().Target=="Description","new schema minimal rules");
empty.Entities.Add("Person",staff);
try{empty.Validate();throw new Exception("duplicate class");}catch(Fault ex){Check(ex.Status==422,"one entity per class");}
empty.Entities.Remove("Person");
staff.Links.Add("Person","StaffPerson");
try{empty.Validate();throw new Exception("missing dependency");}catch(Fault ex){Check(ex.Status==422,"inactive target rejected");}
var hr=new Snapshot();
hr.Dismissed.Add(old with{Last=day});
hr.Active.Add(replacement);
hr.Physical["E1"]=hr.Physical["E3"]="SAP-X";
JsonObject Bound(int id,string key)=>new(){["_id"]=id,["HrExternalId"]=key};
var first=Bound(1,"F1");
var second=Bound(2,"F3");
var sap=new Dictionary<string,string>{{"1","SAP"},{"2","1C"}};
var ids=new Identities(hr,[first],[],sap);
Check(ids.Group("F3").Binding("").ImportStatus=="Imported"&&ids.Group("F3").Card==first,"same-source alias resolves to primary");
Check(Offboarding.Decide(hr,"F1",before,day.AddDays(60),day.AddDays(60),ids).State=="Active","rehire cannot become own successor");
var collision=new Identities(hr,[first,second],[],sap);
Check(collision.Group("F1").Conflict&&collision.Group("F3").Conflict&&collision.Group("F3").Card==null,"all duplicate cards blocked");
Check(Offboarding.Decide(hr,"F1",before,day.AddDays(60),day.AddDays(60),collision).State=="IdentityConflict","conflicts block expired case");
hr.Active[0]=replacement with{Legal="2"};
Check(new Identities(hr,[first],[],sap).Group("F3").Card==null,"same physical across sources is not proof");
Check(new Identities(hr,[first],[],[]).Group("F3").Card==null,"unknown source not joined");
var alias=new JsonObject{["PersonGID"]="F3",["PrimaryGID"]="F1",["PersonCard"]=1,["MatchMethod"]="Manual"};
second["HrRobotExcluded"]=true;
var confirmed=new Identities(hr,[first,second],[alias],sap);
Check(confirmed.Group("F3").Card==first&&confirmed.Group("F1").Keys.Length==2,"manual decision across sources with excluded duplicate");
second["HrRobotExcluded"]=false;
Check(new Identities(hr,[first,second],[alias],sap).Group("F1").Conflict,"re-enabled duplicate blocks automation");
hr.InfoConflicts.Add("E1");
Check(new Identities(hr,[first],[],sap).Group("F1").Conflict,"inconsistent employee info");
hr.InfoConflicts.Clear();
hr.Physical.Clear();
Check(new Identities(hr,[first],[],sap).Group("F1") is {Incomplete:true,Conflict:false},"fallback on missing physical");
var unbound=first.Copy();
unbound["HrExternalId"]=null;
Check(new Identities(hr,[unbound],[alias],sap).Group("F3").Card==null,"manual detach stops aliases");
var historic=alias.Copy();
historic["HrSource"]="SAP";historic["LegalEntity"]="1";historic["PhysicalGID"]="old";
hr.Physical["E3"]="new";
hr.Active[0]=replacement;
Check(new Identities(hr,[first],[historic],sap).Group("F1").Conflict,"changed corporate identity requires review");
hr.Physical.Clear();
Check(new Identities(hr,[first],[historic],sap).Group("F3").Card==first,"missing evidence retains confirmed alias");
foreach(var reverse in new[]{true,false}){
    var conflict=new Snapshot();
    conflict.Dismissed.Add(old with{Last=day});
    conflict.Active.Add(replacement);
    conflict.RegisterPhysical("E1","PH1");
    foreach(var physical in reverse?new[]{"PH2","PH1"}:new[]{"PH1","PH2"})conflict.RegisterPhysical("E3",physical);
    var index=new Identities(conflict,[first],[],sap);
    Check(index.Group("F1").Conflict&&index.Group("F3").Conflict&&index.Group("F1").Keys.Length==1,
        "disputed values block both without merging "+reverse);
    Check(Offboarding.Decide(conflict,"F1",before,day,day.AddDays(60),index).State=="IdentityConflict",
        "order independent conflict "+reverse);
}
JsonObject Row(Observation obs)=>new(){["Payload"]=System.Text.Json.JsonSerializer.Serialize(obs)};
var previous=new Dictionary<string,JsonObject>{{"F1",Row(before)},{"F3",Row(new([old,replacement],1))}};
var combined=Observation.Combine(previous,["F1","F3"]);
Check(combined!.Jobs.Length==2,"consolidation deduplicates assignments");
var incomplete=new Snapshot();
incomplete.Dismissed.Add(old with{Last=day});
var merged=new Identities(incomplete,[first],[alias],sap);
Check(Offboarding.Decide(incomplete,"F1",combined,day,day.AddDays(60),merged).State=="Unconfirmed","cannot forget missing alias");
previous["F3"]=Row(new([],0,"F1"));
Check(Observation.Combine(previous,["F1","F3"])!.Jobs.Length==1,"absorbed observation is not replayed");
var held=new Identities(incomplete,[first],[alias],sap,["F3"]);
Check(held.Group("F1").Conflict,"pending merge blocks connected group");
var candidateCard=new JsonObject{["Description"]="  СЕМЁНОВ   Иван  ",["HrExternalId"]=null,["HrRobotExcluded"]=true};
Check(Enrichment.Matches(p,candidateCard,"Семенов Иван"),"unbound excluded card with normalized name");
Check(!Enrichment.Matches(p,candidateCard,"Семенов"),"partial names are not enough");
candidateCard["LastName"]="Иванов";candidateCard["FirstName"]="Иван";
Check(!Enrichment.Matches(p,candidateCard,"Семенов Иван"),"mapped components take precedence over Description");
candidateCard["FullName"]="Семенов Иван";
Check(Enrichment.Matches(p,candidateCard,"Семенов Иван"),"full name takes precedence over components");
candidateCard["HrExternalId"]="F1";
Check(!Enrichment.Matches(p,candidateCard,"Семенов Иван"),"no enrichment of bound cards");
Check(Resources.Eligible("*","Owner")&&Resources.Eligible("Primary, Owner","Owner")&&!Resources.Eligible("Primary","Owner"),"transfer domain filter");
var dir=Directory.CreateTempSubdirectory("k2-check-");
try{
    var path=Path.Combine(dir.FullName,"test.db");
    bool missing=false,locked=false,rollback=false;
    try{using var invalid=new Store(path);}catch(InvalidOperationException){missing=true;}
    Check(missing&&!File.Exists(path),"missing volume never silently initialized");
    string batchId;
    using(var db=new Store(path,true)){
        db.Check();
        try{using var extra=new Store(path);}catch(IOException){locked=true;}
        Check(locked,"exclusive writer");
        db.SetConfig(TestConfig.Create());
        Check(db.Settings().S("ReplacementWaitDays")=="60"&&db.Settings().Yes("DryRun"),"safe defaults");
        db.Configure(new(){["ReplacementWaitDays"]=45});
        var one=Processing.Change(first,new(){["IsInactive"]=true});
        var batch=new Batch("Manual","tester","Person","1","2","",new(),[one,one]);
        try{db.Enqueue(batch);}catch(Microsoft.Data.Sqlite.SqliteException e)when(e.SqliteErrorCode==19){rollback=true;}
        Check(rollback&&db.Query("SELECT * FROM OperationBatches").Length==0&&db.Query("SELECT * FROM OperationItems").Length==0,
            "whole plan rolled back on duplicate item");
        batchId=db.Enqueue(batch with{Items=[one]});
        db.Progress(batchId,"Paused");
        db.Progress(batchId,"Running");
        Check(db.Job(batchId).S("state")=="Paused","worker cannot override pause");
        db.Write(c=>{Store.Observe(c,"F1",new([old,old with{Person="F2"}],1));return 0;});
        var busyItem=Processing.Change(second,new(){["IsInactive"]=true});
        db.Exec("INSERT INTO SubstitutionCases(CaseId,OriginalPersonGID,CaseStatus) VALUES('sub','F1','Pending')");
        var temp=batch with{Kind="Substitute",CaseId="sub",Items=[busyItem]};
        var jobId=db.Enqueue(temp);
        db.Exec("UPDATE OperationItems SET state='Completed' WHERE batch=$0",jobId);
        db.Progress(jobId,"Verifying");
        db.Finish(db.Job(jobId),temp.Context);
        bool reserved=false;
        try{db.Enqueue(temp with{Kind="Transfer",CaseId="unrelated"});}catch(Fault e)when(e.Status==409){reserved=true;}
        Check(reserved,"temporary ownership cannot be transferred onward");
        Check(db.Enqueue(temp with{Kind="Return"})!="","only matching return can use reserved resource");
        db.Exec("INSERT INTO OffboardingCases(CaseId,PersonGID,CaseStatus) VALUES('case','F1','Waiting')");
        db.Exec("INSERT INTO DismissalEvidence(caseId,jobs) VALUES('case',$0)",Store.Encode(proof));
        db.Exec("""
            ALTER TABLE DismissalEvidence DROP COLUMN confirmedAt;
            ALTER TABLE OffboardingCases DROP COLUMN Review;
            ALTER TABLE OffboardingCases DROP COLUMN Resolution;
            PRAGMA user_version=1;
            """);
    }
    using var reopened=new Store(path);
    Check(reopened.Query("PRAGMA user_version")[0].S("user_version")=="2"&&reopened.Evidence("case").Single()==proof[0],
        "v1 migration retains live cases and evidence");
    var corrected=new Snapshot();
    corrected.Dismissed.Add(old with{Last=day.AddDays(2)});
    reopened.RefreshEvidence("case",corrected,before,["F1"],day.AddDays(4),true);
    Check(reopened.Query("SELECT confirmedAt FROM DismissalEvidence")[0].S("confirmedAt")!="","date of HR confirmation");
    var aged=reopened.RefreshEvidence("case",later,before,["F1"],day.AddDays(8),true);
    Check(Offboarding.Decide(later,"F1",before,day.AddDays(8),day.AddDays(60),evidence:aged).State=="Manual",
        "corrected dismissal survives expiry and blocks premature successor");
    reopened.RefreshEvidence("case",s,before,["F1"],day.AddDays(4),false);
    var withdrawn=reopened.RefreshEvidence("case",new Snapshot(),before,["F1"],day.AddDays(4),true);
    Check(withdrawn.Length==0&&reopened.Evidence("case").Length==0,"withdrawn evidence cannot reappear after expiry");
    Check(reopened.Settings().S("ReplacementWaitDays")=="45"&&reopened.LoadMappings().Profiles.Count==Spec.All.Count,
        "settings and mappings survive restart");
    Check(reopened.Items(batchId).Length==1&&reopened.Busy("1")&&reopened.Busy("2"),"unfinished tasks retain both locks");
    Check(Observation.Read(reopened.Observations()["F1"]).Jobs.Single()==old,"employment snapshot roundtrip");
}finally{dir.Delete(true);}
Console.WriteLine($"{total} checks passed");
if(args.Contains("--live"))await Live.Run();
