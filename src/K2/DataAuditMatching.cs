using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

sealed partial class DataAudit
{
    record Side(string Id,string Name,string Bound,bool Excluded,string Signature,Dictionary<string,string> Signals);
    record Finding(string Kind,Side Left,Side? Right,string? Hr,int Score,string Reason,string Fingerprint);
    static string Digest(object value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Store.Encode(value))));
    static string Normal(string value)=>Enrichment.Normalize(Regex.Replace(value,@"[^\p{L}\p{N}]+"," "));
    static Side Describe(Profile profile,JsonObject row,Item? source=null){
        string Field(string key){
            if(source!=null)return row.S(key);
            return profile.Rules.Where(r=>r.Source==key&&r.Mode!="Ignore"&&r.Transform is "copy" or "trim" or "lower" or "upper")
                .OrderBy(r=>r.Target=="Description").Select(r=>row.S(r.Target)).FirstOrDefault(x=>!string.IsNullOrWhiteSpace(x))??"";
        }
        var name=profile.Type switch{
            "LegalEntity"=>Field("LegalName"),
            "Employee" or "Employment"=>Field("FullName"),
            "Person" when source==null=>Enrichment.Name(profile,row),
            "Person"=>Field("FullName"),
            _=>Field("Name")
        };
        if(string.IsNullOrWhiteSpace(name))name=source?.Name??row.S("Description");
        var signals=new Dictionary<string,string>();
        void Add(string label,params string[] fields){
            var values=fields.Select(x=>Field(x).Trim().ToUpperInvariant()).ToArray();
            if(values.All(v=>v.Length>0))signals.Add(label,Store.Encode(values));
        }
        switch(profile.Type){
            case "LegalEntity":Add("ИНН и КПП","Inn","Kpp");Add("ИНН","Inn");Add("ОГРН","Ogrn");Add("ОКПО","Okpo");Add("Краткое наименование","ShortName");break;
            case "Person":Add("Почта","Email");break;
            case "Employee":Add("Табельный номер и юрлицо","EmployeeID","LegalEntity");Add("Физлицо и юрлицо","PersonGID","LegalEntity");break;
            case "Employment":Add("Сотрудник, штатная единица и дата приёма","EmployeeGID","PositionGID","HireDate");break;
            case "Position":Add("Должность, подразделение и юрлицо","RegularPositionGID","OrgUnitGID","LegalEntity");break;
        }
        var text=Normal(name);
        if(text!=""){
            signals["Название"]=text;
            var context=profile.Type switch{
                "AdministrativeUnit" or "ManagerialUnit"=>Field("ParentGID"),
                "Position"=>Field("ManagerialGID"),
                "Employee"=>Field("LegalEntity"),
                "Employment"=>Field("PositionGID"),
                _=>""
            };
            if(context!="")signals["Название и контекст"]=Store.Encode(new[]{text,context});
        }
        var id=source?.Id??Cmdb.Id(row.S("_id"));
        var bound=source==null?row.S("HrExternalId"):"";
        if(bound!="")signals["Ключ HR"]=bound;
        var excluded=source==null&&row.Yes("HrRobotExcluded");
        var signature=Digest(new{profile.Type,profile.ClassName,id,bound,code=row.S("Code"),signals});
        return new(id,name,bound,excluded,signature,signals);
    }
    // Deletion keys narrow the search to candidates within one edit, not a Cartesian product.
    static IEnumerable<(string,string)> Keys(Side side){
        foreach(var signal in side.Signals)yield return (signal.Key,signal.Value);
        if(!side.Signals.TryGetValue("Название",out var name)||name.Length is <6 or >120)yield break;
        yield return ("Порядок",string.Join(' ',name.Split(' ').Order(StringComparer.Ordinal)));
        yield return ("Правка",name);
        for(int i=0;i<name.Length;i++)yield return ("Правка",name.Remove(i,1));
    }
    static bool Close(string a,string b){
        if(Math.Abs(a.Length-b.Length)>1)return false;
        if(a.Length>b.Length)(a,b)=(b,a);
        int i=0;
        while(i<a.Length&&a[i]==b[i])i++;
        if(i==a.Length)return true;
        return a.AsSpan(i+(a.Length==b.Length?1:0)).SequenceEqual(b.AsSpan(i+1));
    }
    static (int Score,string Reason) Score(Side a,Side b){
        var common=a.Signals.Where(s=>b.Signals.GetValueOrDefault(s.Key)==s.Value).Select(s=>s.Key).ToArray();
        if(common.Length>0){
            int score=common.Contains("Ключ HR")?100:common.Length>1?98:common[0]=="Название"?85:95;
            return (score,string.Join(", ",common));
        }
        if(!a.Signals.TryGetValue("Название",out var x)||!b.Signals.TryGetValue("Название",out var y))return (0,"");
        if(Close(x,y))return (75,"Разница в один символ");
        if(x.Split(' ').Order(StringComparer.Ordinal).SequenceEqual(y.Split(' ').Order(StringComparer.Ordinal)))
            return (80,"Перестановка слов");
        return (0,"");
    }
    static IEnumerable<Finding> Compare(Profile profile,JsonObject[] cards,Snapshot hr,Identities? identities,CancellationToken token){
        var index=new Dictionary<(string,string),List<(Side Side,bool Hr)>>();
        void Index(Side s,bool source){
            foreach(var key in Keys(s).Distinct()){
                if(!index.TryGetValue(key,out var group))index[key]=group=[];
                group.Add((s,source));
            }
        }
        foreach(var item in hr.Items.Values.Where(i=>i.Type==profile.Type)){
            token.ThrowIfCancellationRequested();
            Index(Describe(profile,item.Fields,item),true);
        }
        foreach(var card in cards.OrderBy(x=>x.S("_id"),StringComparer.Ordinal)){
            token.ThrowIfCancellationRequested();
            var a=Describe(profile,card);
            Finding Result(string kind,Side? b,int score,string reason,bool source=false)=>
                new(kind,a,b,source?b!.Id:null,score,reason,Digest(new{kind,a.Signature,other=b?.Signature,reason}));
            if(a.Excluded)yield return Result("Excluded",null,0,"Не управляется кадровым роботом");
            if(a.Bound!=""){
                var aliases=identities?.Group(a.Bound);
                if(aliases?.Conflict==true)yield return Result("Conflict",null,100,"Конфликт идентификации");
                else if(!hr.Items.ContainsKey((profile.Type,a.Bound))&&
                    aliases?.Keys.Any(k=>hr.Items.ContainsKey((profile.Type,k)))!=true)
                    yield return Result("Missing",null,100,"Ключ отсутствует в HR");
                else if(!a.Excluded){
                    var active=identities?.ActivePerson(a.Bound,_=>true)??hr.Items.GetValueOrDefault((profile.Type,a.Bound));
                    if(active!=null){
                        JsonObject changes;
                        try{changes=profile.Map(active with{Id=a.Bound},card,false,false);}
                        catch(Exception e)when(e is Fault or FormatException or OverflowException){
                            changes=new(){["Ошибка преобразования"]=active.Fields.DeepClone()};
                        }
                        if(changes.Count>0){
                            var fields=changes.OrderBy(p=>p.Key,StringComparer.Ordinal)
                                .Select(p=>new{p.Key,current=card[p.Key],expected=p.Value}).ToArray();
                            yield return Result("Drift",null,90,"Расхождения: "+string.Join(", ",fields.Select(f=>f.Key))) with{
                                Fingerprint=Digest(new{kind="Drift",profile.Type,profile.ClassName,profile.Version,a.Id,a.Bound,fields})};
                        }
                    }
                }
            }
            var seen=new HashSet<(string,bool)>();
            bool matched=false;
            foreach(var key in Keys(a)){
                if(!index.TryGetValue(key,out var group))continue;
                foreach(var (b,source) in group){
                    if(!seen.Add((b.Id,source))||source&&a.Bound!="")continue;
                    var (score,reason)=Score(a,b);
                    if(score==0)continue;
                    matched|=source;
                    yield return Result(source?"HR":"Pair",b,score,reason,source);
                }
            }
            if(!matched&&a.Bound=="")yield return Result("Unbound",null,0,"Нет совпадений с HR");
            Index(a,false);
        }
    }
}
