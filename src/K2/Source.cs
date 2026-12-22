using System.Text.Json.Nodes;
using System.Text.Json;
using System.Net.Http.Headers;

record Field(string Label,string Type,string Target);
record Spec(string Label,Dictionary<string,Field> Fields,Dictionary<string,string> Links)
{
    public static readonly Dictionary<string,Spec> All=JsonSerializer.Deserialize<Dictionary<string,Spec>>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"catalog.json")),JsonSerializerOptions.Web)!;
    public static Spec Of(string type)=>All.TryGetValue(type,out var spec)?spec:throw new Fault(400,"Неизвестный тип");
}
record Item(string Type,string Id,string Name,JsonObject Fields,HashSet<string> Companies);
record Job(string Legal,string Position,string Employee,string Person,DateOnly Hire,DateOnly? Last)
{
    internal (string,string,string,DateOnly) Key=>(Employee,Legal,Position,Hire);
}
class Snapshot
{
    readonly Lazy<Catalog> catalog;
    public Snapshot()=>catalog=new(()=>new Catalog(this));
    public Catalog Catalog=>catalog.Value;
    public Dictionary<(string,string),Item> Items {get;}=[];
    public List<Job> Active {get;}=[];
    public List<Job> Dismissed {get;}=[];
    public List<Job> History {get;}=[];
    public List<Job> Previous {get;}=[];
    public Dictionary<string,string> Physical {get;}=[];
    public Dictionary<string,HashSet<string>> ConflictingPhysical {get;}=[];
    public void RegisterPhysical(string employee,string physical){
        if(Physical.TryAdd(employee,physical)||Physical[employee]==physical)return;
        InfoConflicts.Add(employee);
        if(!ConflictingPhysical.TryGetValue(employee,out var values))
            ConflictingPhysical[employee]=values=[Physical[employee]];
        values.Add(physical);
    }
    public HashSet<string> InfoConflicts {get;}=[];
    public bool InfoUnavailable {get;set;}
    public int HistoryDays {get;init;}=365;
    public Item Get(string type,string id)=>Items.GetValueOrDefault((type,id))??throw new Fault(404,"Объект отсутствует в выгрузке");
    public void Add(string type,string id,string name,JsonObject fields,string company="")
    {
        if(id.Length==0||id.Length>512 || name.Length==0)throw new Fault(502,"Пустой ключ или имя в выгрузке");
        if(Items.TryGetValue((type,id),out var old)){
            if(!JsonNode.DeepEquals(old.Fields,fields))throw new Fault(409,"Противоречивые записи: "+type);
            if(company!="")old.Companies.Add(company);
        }else Items.Add((type,id),new(type,id,name,fields,company==""?[]:[company]));
    }
}
class Source(IHttpClientFactory factory,IConfiguration config,Store? store=null)
{
    readonly SemaphoreSlim gate=new(1,1);
    Snapshot? cache;
    DateTime expires;
    public async Task<JsonObject[]> Call(string path,object? body=null)
    {
        var root=config["HR:Url"]??"http://127.0.0.1:5101";
        using var req=new HttpRequestMessage(body==null?HttpMethod.Get:HttpMethod.Post,root.TrimEnd('/')+"/"+path);
        if(body!=null)req.Content=JsonContent.Create(body,options:JsonSerializerOptions.Default);
        if(config["HR:Token"] is {Length:>0} token)req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",await Secret.Resolve(config,token));
        using var response=await factory.CreateClient("backend").SendAsync(req);
        if(!response.IsSuccessStatusCode)throw new Fault(502,"Ошибка HR: "+path);
        var rows=await response.Content.ReadFromJsonAsync<JsonArray>()??throw new Fault(502,"Нет ответа HR");
        return rows.Select(x=>x.Obj()).ToArray();
    }
    static JsonObject Select(JsonObject obj,params string[] fields) =>
        new(fields.Select(key=>KeyValuePair.Create(key,obj[key]?.DeepClone())));
    async Task ReadInfo(Snapshot s,IEnumerable<Job> jobs)
    {
        var employees=jobs.GroupBy(j=>j.Employee).ToDictionary(g=>g.Key,g=>g.ToArray());
        foreach(var group in employees.Values)
            if(group.Any(j=>j.Legal!=group[0].Legal||j.Person!=group[0].Person))
                s.InfoConflicts.Add(group[0].Employee);
        var enrichment=new Snapshot();
        foreach(var ids in employees.Keys.Chunk(200)){
            JsonObject[] rows;
            try{rows=await Call("Employee.Info",new{EmployeeGIDs=ids});}
            catch(Exception ex) when(ex is HttpRequestException or TaskCanceledException or JsonException or Fault){
                // Optional enrichment: don't use a partial page after a failed request.
                s.InfoUnavailable=true;
                return;
            }
            var requested=ids.ToHashSet();
            foreach(var row in rows){
                var id=row.S("EmployeeGID");
                if(!requested.Contains(id))continue;
                if(row["EmployeeInfo"] is not JsonObject info)continue;
                if(info.S("LegalEntity")=="")continue;
                if(info.S("LegalEntity")!=employees[id][0].Legal){
                    enrichment.InfoConflicts.Add(id);continue;
                }
                if(info["PersonInfo"] is not JsonObject person||person["PhysicalGID"]==null)continue;
                if(person["PhysicalGID"] is not JsonValue v||!v.TryGetValue<string>(out var physical)||physical.Length>512){
                    enrichment.InfoConflicts.Add(id);continue;
                }
                if(string.IsNullOrWhiteSpace(physical))continue;
                enrichment.RegisterPhysical(id,physical);
            }
        }
        foreach(var (key,value) in enrichment.Physical)s.Physical.Add(key,value);
        foreach(var (key,value) in enrichment.ConflictingPhysical)s.ConflictingPhysical.Add(key,value);
        s.InfoConflicts.UnionWith(enrichment.InfoConflicts);
    }
    public async Task<Snapshot> Read(bool fresh=false,IEnumerable<Job>? previous=null)
    {
        await gate.WaitAsync();
        try {
            if(!fresh && previous==null && cache!=null && expires>DateTime.UtcNow)return cache;
            expires=DateTime.MinValue;
            var s=await Load(previous??store?.Observations().Values.SelectMany(row=>Observation.Read(row).Jobs));
            if(previous!=null)return s;
            expires=DateTime.UtcNow.AddMinutes(Math.Clamp(config.GetValue("HR:CacheMinutes",15),0,15));
            return cache=s;
        } finally {gate.Release();}
    }
    async Task<Snapshot> Load(IEnumerable<Job>? previous)
    {
        var s=new Snapshot{HistoryDays=config.GetValue("HR:HistoryDays",365)};
        if(s.HistoryDays<1)throw new Fault(422,"Проверьте окно истории HR");
        var companies=await Call("LegalEntities");
        var ids=companies.Select(x=>x.S("LegalEntity")).ToArray();
        var required=config["HR:ExpectedCompanies"]?.Split(',',StringSplitOptions.TrimEntries);
        if(ids.Length==0||ids.Distinct().Count()!=ids.Length||required!=null&&!ids.ToHashSet().SetEquals(required))
            throw new Fault(502,"Неполный перечень юрлиц");
        foreach(var c in companies)s.Add("LegalEntity",c.S("LegalEntity"),c.S("LegalName"),Select(c,Spec.Of("LegalEntity").Fields.Keys.ToArray()),c.S("LegalEntity"));
        async Task<JsonObject[]> Groups(string path,object body)
        {
            var groups=await Call(path,body);
            if(!ids.Order().SequenceEqual(groups.Select(g=>g.S("LegalEntity")).Order()) ||
                groups.Any(g=>g[path.StartsWith("Orgstructure")?"OrgUnits":"Positions"] is not JsonArray))
                throw new Fault(502,"Неполная выдача "+path);
            return groups;
        }
        Dictionary<string,string> managers=[],units=[];
        foreach(var group in await Call("Orgstructure.Managerial")){
            foreach(var u in group.Rows("OrgUnits"))
                s.Add("ManagerialUnit",u.S("OrgUnitGID"),u.S("Name"),Select(u,"Name","Kind","ParentGID"));
            foreach(var p in group.Rows("Positions"))managers.Add(p.S("PositionGID"),p.S("ParentGID"));
        }
        foreach(var group in await Groups("Orgstructure.Administrative",ids)){
            var le=group.S("LegalEntity");
            foreach(var u in group.Rows("OrgUnits")){
                var fields=Select(u,"Name","Kind","ParentGID");
                fields["LegalEntity"]=le;
                fields["City"]=u["Attributes"]?["Location"].S("City");
                fields["Region"]=u["Attributes"]?["Location"].S("Region");
                s.Add("AdministrativeUnit",u.S("OrgUnitGID"),u.S("Name"),fields,le);
                foreach(var p in u.Rows("Positions"))units.Add(p.S("PositionGID"),u.S("OrgUnitGID"));
            }
        }
        foreach(var group in await Groups("Positions",ids))
        foreach(var p in group.Rows("Positions")){
            var id=p.S("PositionGID");
            var le=group.S("LegalEntity");
            if(!units.ContainsKey(id)&&!managers.ContainsKey(id))continue;
            s.Add("Position",id,p.S("Name"),new(){["Name"]=p.S("Name"),["LegalEntity"]=le,
                ["OrgUnitGID"]=units.GetValueOrDefault(id),["ManagerialGID"]=managers.GetValueOrDefault(id)},le);
        }
        var dismiss=new {legalEntities=ids,daysCount=s.HistoryDays,ExcludeWithdrawnPositions=false};
        foreach(var path in new[]{"Positions.Hired","Positions.Dismissed","Positions.DismissalsHistory"}){
            var active=path=="Positions.Hired";
            foreach(var group in await Groups(path,active ? new {legalEntities=ids,onlyFullDefined=false,withDuplicateEmployees=true} : (object)dismiss))
            foreach(var p in group.Rows("Positions")){
                var le=group.S("LegalEntity");
                var pos=p.S("PositionGID");
                var reg=p.S("RegularPositionGID");
                if(pos==""||p["Employees"] is not JsonArray)throw new Fault(502,"Нет данных штатной единицы");
                if(active){
                    var name=p.S("PositionName");
                    if(!s.Items.ContainsKey(("Position",pos)))s.Add("Position",pos,name,new(){["Name"]=name,["LegalEntity"]=le,
                        ["OrgUnitGID"]=p.S("OrgUnitGID"),["ManagerialGID"]=managers.GetValueOrDefault(pos)},le);
                    var fields=s.Get("Position",pos).Fields;
                    if(fields.S("LegalEntity")!=le || fields.S("RegularPositionGID")!="" && fields.S("RegularPositionGID")!=reg)
                        throw new Fault(409,"Противоречие по штатной единице");
                    fields["RegularPositionGID"]=reg;
                    if(reg!="")s.Add("RegularPosition",reg,name,new(){["Name"]=name},le);
                }
                foreach(var e in p.Rows("Employees")){
                    var eid=e.S("EmployeeGID");
                    var info=e["EmployeeInfo"].Obj();
                    var person=info["PersonInfo"].Obj();
                    var fid=person.S("PersonGID");
                    if(eid==""||fid==""||!DateOnly.TryParseExact(info.S("HireDate"),"yyyy-MM-dd",out var hire))
                        throw new Fault(502,"Нет ключей или даты приёма");
                    var job=new Job(le,pos,eid,fid,hire,active?null:DateOnly.ParseExact(info.S("LastWorkingDate"),"yyyy-MM-dd"));
                    if(!active){
                        (path=="Positions.Dismissed"?s.Dismissed:s.History).Add(job);
                        continue;
                    }
                    s.Active.Add(job);
                    var full=string.Join(" ",new[]{"Last_name","First_name","Middle_name"}.Select(person.S).Where(x=>x!=""));
                    s.Add("Person",fid,full,new(){["FirstName"]=person.S("First_name"),["LastName"]=person.S("Last_name"),
                        ["MiddleName"]=person.S("Middle_name"),["FullName"]=full},le);
                    s.Add("Employee",eid,full,new(){["FullName"]=full,["PersonGID"]=fid,["LegalEntity"]=le},le);
                    var fields=Select(info,"State","HireDate","MainWorkPlace","EmploymentPercentage","OperationMode");
                    fields["FullName"]=full;fields["PositionName"]=p.S("PositionName");fields["PositionGID"]=pos;fields["EmployeeGID"]=eid;
                    var key=string.Join(":",new[]{eid,pos,info.S("HireDate")}.Select(Uri.EscapeDataString));
                    s.Add("Employment",key,full+" / "+p.S("PositionName"),fields,le);
                }
            }
        }
        var dismissedIds=s.Dismissed.Select(d=>d.Employee).ToHashSet();
        if(s.Active.Count==0 || s.Active.Any(j=>dismissedIds.Contains(j.Employee)))
            throw new Fault(502,"Пустая или противоречивая кадровая выборка");
        if(previous!=null){
            var current=s.Active.Concat(s.Dismissed).Select(j=>j.Employee).ToHashSet();
            s.Previous.AddRange(previous.Where(j=>!current.Contains(j.Employee)));
        }
        await ReadInfo(s,s.Active.Concat(s.Dismissed).Concat(s.Previous));
        // EmployeeID is present only in the subordinate projections of this contract.
        var managerIds=config["AD:ManagerGids"]?.Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        if(managerIds is {Length:>0}){
            var numbers=new Dictionary<string,HashSet<string>>();
            foreach(var group in await Call("Employee.Subordinates.Managerial",new{EmployeeGIDs=managerIds}))
            foreach(var subordinate in group.Rows("Positions").SelectMany(p=>p.Rows("Subordinates")))
            foreach(var e in subordinate.Rows("Employees")){
                var eid=e.S("EmployeeGID");var number=e.S("EmployeeID");
                if(number==""||!s.Items.TryGetValue(("Employee",eid),out var employee)||employee.Fields.S("LegalEntity")!=subordinate.S("LegalEntity"))continue;
                if(!numbers.TryGetValue(eid,out var set))numbers[eid]=set=[];
                set.Add(number);
            }
            var repeated=numbers.SelectMany(p=>p.Value).GroupBy(x=>x).Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet();
            foreach(var (eid,values) in numbers)
                if(values.Count==1&&!repeated.Contains(values.Single()))s.Get("Employee",eid).Fields["EmployeeID"]=values.Single();
        }
        return s;
    }
}
