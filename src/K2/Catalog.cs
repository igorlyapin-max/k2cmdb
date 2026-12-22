using System.Text.Json.Nodes;

record Assignment(string Position,string LegalEntity,string EmployeeId,string[] ManagerialPath,bool Incomplete);
record Hit(string Id,string Type,string Name,string ImportStatus,string? CmdbCardId,Assignment[] Assignments);
record SearchResult(int Total,int Limit,Hit[] Items);
record Binding(string ImportStatus,string? CmdbCardId)
{
    public static Binding Resolve(string type,JsonObject[] matches,string currentId)
    {
        if(matches.Length==0)return new("New",null);
        if(matches.Length!=1)return new("Conflict",null);
        var saved=matches[0];
        string id=Cmdb.Id(saved.S("_id"));
        if(saved.Yes("HrRobotExcluded"))return new("Excluded",id);
        if(saved.S("HrExternalId")=="")return new("Conflict",id);
        return new(id==currentId?"Current":"Imported",id);
    }
}

// The index lives as long as a single HR snapshot. Never cache CMDB grants or bindings here.
class Catalog
{
    const int Limit=20;
    readonly Snapshot snapshot;
    readonly ILookup<string,Job> byEmployee,byPerson;
    readonly Dictionary<string,(Item[] Units,bool Incomplete)> paths=[];
    readonly ILookup<string,Entry> entries;
    record Entry(Item Item,string Name,string Id,string[] Numbers);

    public Catalog(Snapshot snapshot)
    {
        this.snapshot=snapshot;
        var active=snapshot.Active.Distinct().ToArray();
        byEmployee=active.ToLookup(j=>j.Employee);
        byPerson=active.ToLookup(j=>j.Person);
        foreach(var position in snapshot.Items.Values.Where(i=>i.Type=="Position")){
            string unit=position.Fields.S("ManagerialGID");
            if(!paths.ContainsKey(unit))paths.Add(unit,Path(unit));
        }
        entries=snapshot.Items.Values.Select(i=>new Entry(i,Normalize(i.Name),Normalize(i.Id),
            Jobs(i).Select(j=>Normalize(snapshot.Get("Employee",j.Employee).Fields.S("EmployeeID")))
                .Where(v=>v!="").Distinct().ToArray())).ToLookup(e=>e.Item.Type);
    }

    (Item[],bool) Path(string id)
    {
        List<Item> chain=[];
        HashSet<string> visited=[];
        while(id!=""&&visited.Add(id)&&snapshot.Items.TryGetValue(("ManagerialUnit",id),out var unit)){
            chain.Add(unit);
            id=unit.Fields.S("ParentGID");
        }
        chain.Reverse();
        return (chain.ToArray(),id!=""||chain.Count==0);
    }

    public IEnumerable<Job> Jobs(Item item)=>item.Type switch{
        "Person"=>byPerson[item.Id],
        "Employee"=>byEmployee[item.Id],
        "Employment"=>byEmployee[item.Fields.S("EmployeeGID")].Where(j=>
            j.Position==item.Fields.S("PositionGID")&&j.Hire.ToString("yyyy-MM-dd")==item.Fields.S("HireDate")),
        _=>[]
    };

    public Assignment[] Assignments(Item item,Func<Item,bool> visible)
    {
        var result=new List<Assignment>();
        foreach(var job in Jobs(item)){
            var employee=snapshot.Get("Employee",job.Employee);
            var position=snapshot.Get("Position",job.Position);
            var legal=snapshot.Get("LegalEntity",job.Legal);
            if(!visible(employee)||!visible(position)||!visible(legal))continue;
            var (units,incomplete)=paths[position.Fields.S("ManagerialGID")];
            var names=units.Where(visible).Select(u=>u.Name).ToArray();
            result.Add(new(position.Name,legal.Name,employee.Fields.S("EmployeeID"),names,incomplete||names.Length!=units.Length));
        }
        return result.ToArray();
    }

    static string Normalize(string value)=>string.Join(' ',value.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries))
        .ToUpperInvariant().Replace('Ё','Е');

    static int Rank(Entry row,string term,string[] words)
    {
        if(row.Id==term||row.Numbers.Contains(term)||row.Name==term)return 0;
        if(row.Name.StartsWith(term,StringComparison.Ordinal))return 1;
        if(words.All(word=>row.Name.Contains(word,StringComparison.Ordinal)))return 2;
        if(row.Id.Contains(term,StringComparison.Ordinal)||row.Numbers.Any(n=>n.Contains(term,StringComparison.Ordinal)))return 3;
        return -1;
    }

    public (int Total,Item[] Matches) Find(string type,string query,Func<Item,bool> visible)
    {
        var term=Normalize(query);
        if(term=="")return (0,[]);
        var words=term.Split(' ');
        var matches=entries[type].Select(e=>(Row:e,Score:Rank(e,term,words)))
            .Where(x=>x.Score>=0&&visible(x.Row.Item)).ToList();
        var first=matches.OrderBy(x=>x.Score).ThenBy(x=>x.Row.Name,StringComparer.Ordinal)
            .ThenBy(x=>x.Row.Id,StringComparer.Ordinal).Take(Limit).Select(x=>x.Row.Item).ToArray();
        return (matches.Count,first);
    }

    public static async Task<SearchResult> Search(JsonObject q,Cmdb db,Source source,Profiles profiles)
    {
        var type=q.S("type");
        Spec.Of(type);
        var term=q.S("term").Trim();
        if(term=="")return new(0,Limit,[]);
        if(term.Length>512)throw new Fault(400,"Строка поиска слишком длинная");
        var snapshot=await source.Read();
        var catalog=snapshot.Catalog;
        var (total,matches)=catalog.Find(type,term,db.Visible);
        if(total==0)return new(0,Limit,[]);
        var profile=await profiles.For(type);
        var identities=type=="Person"?await Identities.Load(db,snapshot,profile.ClassName):null;
        var cards=identities==null?await db.Bindings(profile.ClassName,matches.Select(i=>i.Id).ToArray()):[];
        var bindings=cards.ToLookup(c=>c.S("HrExternalId"));
        var reserved=db.StoreDb.ReservedKeys(profile.ClassName);
        var hits=matches.Select(i=>{
            var binding=identities?.Group(i.Id).Binding(q.S("cardId"))??Binding.Resolve(type,bindings[i.Id].ToArray(),q.S("cardId"));
            if(reserved.Contains(i.Id))binding=new("Conflict",null);
            return new Hit(i.Id,type,i.Name,binding.ImportStatus,binding.CmdbCardId,catalog.Assignments(i,db.Visible));
        });
        return new(total,Limit,hits.ToArray());
    }
}
