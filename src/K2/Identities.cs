using System.Text.Json;
using System.Text.Json.Nodes;

record Evidence(string Source,string Physical,string Legal);
record IdentityGroup(string[] Keys,JsonObject[] Cards,bool Conflict,bool Incomplete)
{
    public JsonObject? Card=>!Conflict&&Cards.Length==1?Cards[0]:null;
    public Binding Binding(string current)=>Conflict?new("Conflict",null):global::Binding.Resolve("Person",Cards,current);
}

// Per request: the HR snapshot is shared, CMDB visibility and manual decisions are not.
class Identities
{
    public readonly Dictionary<string,string> Sources;
    public readonly Dictionary<string,JsonObject> Rows;
    public readonly Dictionary<string,Evidence> Evidence=[];
    public readonly HashSet<string> Invalid=[],Missing=[];
    public readonly HashSet<string> Pending=[];
    public readonly Dictionary<string,IdentityGroup> Groups=[];
    public readonly Dictionary<string,Job[]> Jobs;
    public readonly JsonObject[] People;
    readonly Snapshot hr;
    public IdentityGroup Group(string key)=>Groups.GetValueOrDefault(key)??new([key],[],false,true);
    public static async Task<Identities> Load(Cmdb db,Snapshot hr,string cls,JsonObject[]? people=null){
        var map=db.StoreDb.Sources();
        if(map.Values.Any(v=>v is not ("SAP" or "1C")))throw new Fault(422,"Неизвестный кадровый источник");
        var cards=people??await db.Cards(cls);
        return new(hr,cards,db.StoreDb.Aliases(),map,db.StoreDb.PendingKeys());
    }

    public Identities(Snapshot snapshot,JsonObject[] people,JsonObject[] rows,Dictionary<string,string> sources,HashSet<string>? pending=null){
        hr=snapshot;People=people;Sources=sources;
        if(pending!=null)Pending.UnionWith(pending);
        Invalid.UnionWith(Pending);
        Rows=rows.ToDictionary(r=>r.S("PersonGID"));
        Jobs=hr.Active.Concat(hr.Dismissed).Concat(hr.Previous).Distinct().GroupBy(j=>j.Person).ToDictionary(g=>g.Key,g=>g.ToArray());
        var direct=people.Where(c=>c.S("HrExternalId")!="").ToLookup(c=>c.S("HrExternalId"));
        var byId=people.ToDictionary(c=>c.S("_id"));
        var keys=Jobs.Keys.Concat(direct.Select(g=>g.Key)).Concat(Rows.Keys).Concat(Pending).Distinct().ToArray();
        var edges=keys.ToDictionary(k=>k,_=>new HashSet<string>());
        void Join(string a,string b){edges[a].Add(b);edges[b].Add(a);}
        var physicalKeys=new Dictionary<(string,string),string>();
        // Contradictory values can block another group, never prove membership of it.
        HashSet<(string,string)> disputed=[];
        foreach(var j in Jobs.Values.SelectMany(x=>x))
            if(hr.ConflictingPhysical.TryGetValue(j.Employee,out var values)&&sources.TryGetValue(j.Legal,out var source))
                foreach(var v in values)disputed.Add((source,v));
        void Index(string key,Evidence e){
            if(e.Source==""||e.Physical=="")return;
            if(disputed.Contains((e.Source,e.Physical))){Invalid.Add(key);return;}
            if(!physicalKeys.TryAdd((e.Source,e.Physical),key))Join(key,physicalKeys[(e.Source,e.Physical)]);
        }
        var overridden=new HashSet<string>();
        foreach(var k in keys){
            var row=Rows.GetValueOrDefault(k);
            var primary=row.S("PrimaryGID");
            var valid=false;
            if(row!=null){
                if(!byId.TryGetValue(row.S("PersonCard"),out var target)){
                    Invalid.Add(k);
                    if(edges.ContainsKey(primary))Join(k,primary);
                }
                else if(target.S("HrExternalId")==primary&&primary!=""){
                    valid=true;
                    Join(k,primary);
                    if(k!=primary&&row.S("MatchMethod")=="Manual"&&direct[k].All(c=>c.Yes("HrRobotExcluded")))
                        overridden.Add(k);
                }
            }
            var previous=new Evidence(row.S("HrSource"),row.S("PhysicalGID"),row.S("LegalEntity"));
            var jobs=Jobs.GetValueOrDefault(k)??[];
            var facts=jobs.Select(j=>new Evidence(sources.GetValueOrDefault(j.Legal,""),
                hr.ConflictingPhysical.ContainsKey(j.Employee)?"":hr.Physical.GetValueOrDefault(j.Employee,""),j.Legal))
                .Distinct().OrderBy(e=>e.Legal,StringComparer.Ordinal).ToArray();
            if(jobs.Any(j=>hr.InfoConflicts.Contains(j.Employee)))Invalid.Add(k);
            if(facts.Length==0||facts.Any(e=>e.Physical==""||e.Source==""))Missing.Add(k);
            var known=facts.Where(e=>e.Source!=""&&e.Physical!="").ToArray();
            foreach(var fact in known)Index(k,fact);
            if(valid&&previous.Source!=""&&previous.Physical!=""){
                if(sources.GetValueOrDefault(previous.Legal)!=previous.Source)Invalid.Add(k);
                else{
                    Index(k,previous);
                    known=[..known,previous];
                }
            }
            if(known.Select(e=>(e.Source,e.Physical)).Distinct().Count()>1)Invalid.Add(k);
            Evidence[k]=known.FirstOrDefault()??facts.FirstOrDefault()??(valid?previous:new("","",""));
        }
        // Connected components include persisted manual decisions and all HR aliases,
        // even if none of the latter have ever been imported into CMDBuild.
        foreach(var key in keys){
            if(Groups.ContainsKey(key))continue;
            HashSet<string> members=[key];
            var queue=new Queue<string>();
            queue.Enqueue(key);
            while(queue.TryDequeue(out var next))
                foreach(var other in edges[next])if(members.Add(other))queue.Enqueue(other);
            var cards=members.Where(k=>!overridden.Contains(k)).SelectMany(k=>direct[k]).ToArray();
            var conflict=cards.Length>1||members.Overlaps(Invalid);
            var group=new IdentityGroup(members.Order(StringComparer.Ordinal).ToArray(),cards,conflict,members.Overlaps(Missing));
            foreach(var k in members)Groups[k]=group;
        }
    }

    public Item? ActivePerson(string key,Func<Item,bool> visible){
        var g=Group(key);
        if(g.Conflict)throw new Fault(409,"Конфликт идентификации физлица");
        foreach(var k in g.Keys.Prepend(key))
            if(hr.Items.TryGetValue(("Person",k),out var item)&&visible(item))return item;
        return null;
    }
    public List<JsonObject> Changes(IdentityGroup group,JsonObject card,bool manual=false){
        List<JsonObject> changes=[];
        foreach(var k in group.Keys){
            var row=Rows.GetValueOrDefault(k);
            var fact=Evidence[k];
            var status=group.Conflict?"Conflict":Missing.Contains(k)?"Incomplete":"Confirmed";
            var method=manual||row.S("MatchMethod")=="Manual"?"Manual":"Auto";
            var fields=new JsonObject{["PersonGID"]=k,["PrimaryGID"]=card.S("HrExternalId"),
                ["PersonCard"]=long.Parse(Cmdb.Id(card.S("_id"))),["MatchStatus"]=status,["MatchMethod"]=method};
            if(!Invalid.Contains(k)){
                fields["PhysicalGID"]=fact.Physical;
                fields["HrSource"]=fact.Source;
                fields["LegalEntity"]=fact.Legal;
            }
            var confirmed=manual||status=="Confirmed";
            if(confirmed)fields["ConfirmedAt"]=DateTime.UtcNow;
            if(row!=null&&fields.All(x=>x.Key=="ConfirmedAt"
                ?DateTimeOffset.TryParse(row.S(x.Key),out var old)&&old.UtcDateTime.Date==DateTime.UtcNow.Date
                :row.S(x.Key)==fields.S(x.Key)))continue;
            foreach(var field in new[]{"ConfirmedAt","PhysicalGID","LegalEntity","HrSource"})
                if(!fields.ContainsKey(field))fields[field]=row.S(field);
            changes.Add(fields);
        }
        return changes;
    }
    public int Persist(Cmdb db,IdentityGroup group,JsonObject card,bool manual=false)=>
        Save(db,Changes(group,card,manual));
    int Save(Cmdb db,List<JsonObject> changes){
        if(changes.Count>0)db.StoreDb.Write(c=>{
            foreach(var row in changes)Store.SaveAlias(c,row);
            return 0;
        });
        foreach(var row in changes)Rows[row.S("PersonGID")]=row;
        return changes.Count;
    }
    public int Migrate(Cmdb db,string? only=null,bool directOnly=false){
        List<JsonObject> changes=[];
        foreach(var card in People){
            var k=card.S("HrExternalId");
            if(k==""||only!=null&&only!=k||card.Yes("HrRobotExcluded"))continue;
            var g=Group(k);
            if(g.Keys.Any(Pending.Contains))continue;
            if(g.Conflict||directOnly){
                if(Rows.TryGetValue(k,out var row)&&row.S("PersonCard")!=card.S("_id")&&row.S("PrimaryGID")!=k)continue;
                g=g with{Keys=[k]};
            }
            changes.AddRange(Changes(g,card));
        }
        return Save(db,changes);
    }
}
