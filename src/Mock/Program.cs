using System.Text.Json.Nodes;

var builder = Runtime.Start(args, 5101);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = null);
var app = builder.Build();
Runtime.Setup(app);
var scenarios = "base transfer rename move dismiss partial-dismiss retroactive cancel successor ambiguous shared withdraw partial error timeout alias rehire missing-id info-error info-partial info-conflict info-second-error corrected corrected-successor rename-person".Split();
var state = new Snapshot("base",0,200);
app.MapGet("/test", () => new {scenarios, state});
app.MapPost("/test", (Snapshot next) => {
    if(!scenarios.Contains(next.Scenario) || next.Day is <0 or >3650 || next.Size is <200 or >10000)
        throw new Fault(400,"Недопустимый сценарий, день или размер");
    Interlocked.Exchange(ref state,next);
    return next;
});
app.MapGet("/LegalEntities", () => Enumerable.Range(1,3).Select(i => new {
    LegalEntity=i.ToString(), LegalName=$"ООО Тест {i}", ShortName=$"Тест {i}", Status="Active",
    Okpo=$"0000000{i}", Ogrn=$"100000000000{i}", Inn=$"100000000{i}", Kpp=$"10000000{i}"
}));
app.MapGet("/Orgstructure.Managerial", () => {
    var s = state;
    return new[]{new {
        OrgUnits=Enumerable.Range(1,30).Select(i=>new {
            OrgUnitGID=$"M{i}",Name=s.Scenario=="rename" && i==5?"Новый отдел":i switch {
                1=>"Дирекция информационных технологий",3=>"Департамент инфраструктуры",
                12=>"Отдел эксплуатации",13=>"Отдел системного администрирования",_=>$"Управление {i}"},
            ParentGID=i==1?null:s.Scenario=="move" && i==5?"M2":$"M{(i+2)/4}",Kind="Department" }),
        Positions=Enumerable.Range(1,150).Select(i=>new {PositionGID=$"P{i}",ParentGID=$"M{1+(i-1)%30}"})
    }};
});
foreach(var route in new[]{"Orgstructure.Administrative","Positions","Positions.Hired","Positions.Dismissed",
    "Positions.DismissalsHistory","Employee.Statistics","Employee.Subordinates.Administrative","Employee.Subordinates.Managerial","Employee.Info","Employee.Events.History"})
    app.MapPost("/"+route,async (JsonNode body,CancellationToken token) => {
        var s=state;
        if(route=="Positions.Hired" && s.Scenario=="error") throw new Fault(503,"Сбой кадрового источника");
        if(route=="Positions.Hired" && s.Scenario=="timeout") await Task.Delay(30000,token);
        if(route=="Employee.Info"&&s.Scenario=="info-second-error"&&body["EmployeeGIDs"]!.AsArray().Count<200)
            throw new Fault(503,"Сбой второго пакета");
        return Results.Json(s.Data(route,body));
    });
app.Run();

record Snapshot(string Scenario,int Day=0,int Size=200)
{
    public DateOnly Today => new DateOnly(2026,1,1).AddDays(Day);
    static int Company(int pos) => 1+(pos-1)%3;
    static string Unit(int pos) => $"A{1+(pos-1)%39}";
    static string Title(int pos) => (1+(pos-1)%20) switch{
        12=>"Руководитель отдела эксплуатации",13=>"Системный администратор",var n=>$"Специалист {n}"};
    static JsonObject Person(int id) => System.Text.Json.JsonSerializer.SerializeToNode(new {
        PersonGID=Environment.GetEnvironmentVariable("MOCK_PREFIX")+$"F{id}",
        First_name=id is 12 or 13?"Иван":id%2==1?"Иван":"Анна",
        Middle_name=id==12?"Сергеевич":id%2==1?"Петрович":"Петровна",
        Last_name=id switch {12 or 13=>"Иванов",42=>"Семёнова",_=>$"Тестов{id:D4}"}}).Obj();
    JsonObject Physical(int id){
        var p=Person(id);
        p.Remove("PersonGID");
        if(Scenario!="missing-id")p["PhysicalGID"]=Environment.GetEnvironmentVariable("MOCK_PREFIX")+"PH"+(id==Size+3||Scenario=="info-second-error"&&id==34?1:id);
        return p;
    }
    record Job(int E,int F,int P,bool Left=false,bool New=false)
    {
        public string Id => $"E{E}";
        public string Le => Company(P).ToString();
        public string Hire => New?"2026-01-02":"2024-01-01";
        public object Report => new {EmployeeGID=Id,EmployeeID=$"{E:D7}",EmployeeInfo=new {State="Working",PersonInfo=Person(F)}};
    }
    IEnumerable<Job> Jobs()
    {
        bool left=Scenario is "dismiss" or "successor" or "ambiguous" or "withdraw" or "retroactive" or "transfer" or "partial-dismiss" or "alias" or "rehire" or "corrected" or "corrected-successor";
        yield return new(1,1,1,left);
        if(Scenario is "alias" or "rehire")yield return new(Size+34,Size+3,Scenario=="alias"?2:1,false,true);
        if(Scenario=="transfer") yield return new(1,1,4,false,true);
        if(Scenario=="partial-dismiss") yield return new(Size+31,1,2);
        if(Scenario is "successor" or "ambiguous" or "corrected-successor") yield return new(Size+32,Size+1,1,false,true);
        if(Scenario is "ambiguous" or "shared") yield return new(Size+33,Size+2,1,false,true);
        for(int i=2;i<=Size;i++) yield return new(i,i,2+(i-2)%149);
        for(int i=2;i<=31;i++) yield return new(Size+i-1,i,i+1);
        for(int i=2;i<=21;i++) yield return new(i,i,i+90);
    }
    public object Data(string route,JsonNode body)
    {
        var jobs=Jobs().ToList();
        var active=jobs.Where(j=>!j.Left).ToList();
        if(route.StartsWith("Employee.") && route!="Employee.Statistics")
        {
            var ids=body["EmployeeGIDs"]?.AsArray() ?? throw new Fault(400,"Нет EmployeeGIDs");
            if(route=="Employee.Info"&&Scenario=="info-error")throw new Fault(503,"Нет сведений");
            var keys=ids.Select(id=>id?.ToString()).ToHashSet();
            var requested=(route is "Employee.Info" or "Employee.Events.History"?jobs:active)
                .Where(j=>keys.Contains(j.Id)&&!(route=="Employee.Info"&&Scenario=="info-partial"&&j.E==1))
                .OrderBy(j=>j.Left).GroupBy(j=>j.Id);
            if(route=="Employee.Events.History")return requested.Select(g=>new {EmployeeGID=g.Key,LegalEntity=g.First().Le,
                LegalEntityName="Тест "+g.First().Le,Events=g.SelectMany(j=>(j.Left?new[]{"Hired","Dismissed"}:new[]{"Hired"})
                    .Select(kind=>new {EventType=kind,EventID=$"{j.Id}-{j.P}-{kind}",EmploymentRelationshipType="MainPlace",
                        EventTimeStamp=(kind=="Hired"?j.Hire:"2026-01-01")+"T00:00:00Z",ValidFrom=kind=="Hired"?j.Hire:"2026-01-01"}))});
            if(route=="Employee.Info") return requested.Select(g=>new {EmployeeGID=g.Key,EmployeeInfo=new {
                LegalEntity=Scenario=="info-conflict"&&g.Key=="E1"?"2":g.First().Le,LegalEnityName="Тест "+g.First().Le,PersonInfo=Physical(g.First().F),
                Positions=g.Where(j=>!j.Left).Select(j=>new {PositionName=Title(j.P),OrgUnitName=Unit(j.P),OrgUnitManagerialName=$"Управление {1+(j.P-1)%30}"})}});
            return requested.Select(g=>new {EmployeeGID=g.Key,LegalEntity=g.First().Le,LegalEntityName="Тест "+g.First().Le,
                Positions=g.Select(j=>new {PositionGID=$"P{j.P}",PositionName=Title(j.P),OrgUnitName=Unit(j.P),OrgUnitGID=Unit(j.P),
                    Subordinates=active.Where(x=>x.E!=j.E && (route.EndsWith("Managerial")||x.Le==j.Le)).GroupBy(x=>x.P).Select(a=>new {
                        LegalEntity=a.First().Le,Level=1,OrgUnitGID=Unit(a.Key),PositionGID=$"P{a.Key}",PositionName=Title(a.Key),OrgUnitName=Unit(a.Key),Employees=a.Select(x=>x.Report)})})});
        }
        var input=body as JsonArray ?? body["legalEntities"]?.AsArray() ?? throw new Fault(400,"Нет legalEntities");
        var entities=input.Select(x=>x!.ToString()).Where(x=>!(Scenario=="partial" && route=="Positions.Hired" && x=="3"));
        return entities.Select<string,object>(le=>{
            var positions=Enumerable.Range(1,150).Where(i=>Company(i).ToString()==le);
            if(route=="Orgstructure.Administrative") return new {LegalEntity=le,OrgUnits=Enumerable.Range(1,40)
                .Where(i=>Company(i).ToString()==le).Select(i=>new {OrgUnitGID=$"A{i}",ParentGID=i<=3?null:$"A{le}",Name=$"Отдел {i}",
                Kind="Otdel",Positions=positions.Where(x=>Unit(x)==$"A{i}").Select(x=>new {PositionGID=$"P{x}"}),
                Attributes=new {Location=new {City="Москва",Region="Москва"}}})};
            if(route=="Positions") return new {LegalEntity=le,Positions=positions.Select(i=>new {PositionGID=$"P{i}",Name=Title(i)})};
            if(route=="Employee.Statistics") return new {LegalEntity=le,Employees=active.Where(j=>j.Le==le).DistinctBy(j=>j.E)
                .Select(j=>new {EmployeeGID=j.Id,ContinuousAbsenceInDays=j.E%10})};
            var hired=route=="Positions.Hired";
            var date=Scenario=="retroactive"?"2025-10-01":Scenario is "corrected" or "corrected-successor"?"2026-01-03":"2026-01-01";
            var filtered=jobs.Where(j=>j.Le==le && j.Left!=hired && (hired ||
                ((route!="Positions.Dismissed" || !active.Any(x=>x.E==j.E)) &&
                 (!body.Yes("ExcludeWithdrawnPositions") || Scenario!="withdraw") &&
                 (!int.TryParse(body.S("daysCount"),out int days) || Today.DayNumber-DateOnly.Parse(date).DayNumber<=days))));
            return new {LegalEntity=le,Positions=filtered.GroupBy(j=>j.P).Select(g=>{
                var p=g.Key;
                var info=new JsonObject {["PositionGID"]=$"P{p}",["RegularPositionGID"]=$"R{1+(p-1)%20}",["OrgUnitGID"]=Unit(p)};
                if(hired) {
                    info["PositionName"]=Title(p);info["OrgUnitName"]=Unit(p);info["OrgUnitManagerialName"]=$"Управление {1+(p-1)%30}";
                } else info["Withdrawn"]=Scenario=="withdraw";
                info["Employees"]=new JsonArray(g.Select(j=>{
                    var e=new JsonObject {["HireDate"]=j.Hire,["PersonInfo"]=System.Text.Json.JsonSerializer.SerializeToNode(Person(j.F))};
                    if(Scenario=="rename-person"&&j.F==1)e["PersonInfo"]!["Last_name"]="Изменено";
                    if(hired) {
                        e["State"]="Working";e["MainWorkPlace"]=j.E==j.F && j.P<92;
                        e["EmploymentPercentage"]=j.E==j.F?100:50;e["OperationMode"]="Office";
                    } else { e["DismissedDate"]=date;e["LastWorkingDate"]=date; }
                    return new JsonObject {["EmployeeGID"]=j.Id,["EmployeeInfo"]=e};
                }).ToArray());
                return info;
            })};
        });
    }
}
