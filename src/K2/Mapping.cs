using System.Text.Json;
using System.Text.Json.Nodes;
using System.Globalization;
using System.Text.RegularExpressions;

record Rule(string Source,string Target,string Mode="Always",string Transform="copy",string Argument="",bool Clear=false);
record Profile(string Type,string ClassName,int Version,Rule[] Rules,Dictionary<string,string> Links)
{
    public static Profile Initial(string type,EntitySetup entity){
        var spec=Spec.Of(type);
        var label=spec.Fields.ContainsKey("FullName")?"FullName":type=="LegalEntity"?"LegalName":"Name";
        Rule[] rules=[new(label,"Description")];
        if(entity.Full)rules=[..rules,..spec.Fields.Select(x=>new Rule(x.Key,x.Value.Target))];
        return new(type,entity.ClassName,0,rules,entity.Links);
    }
    public static readonly string[] Modes=["Always","OnCreate","IfTargetEmpty","IfSourceNotEmpty","ManualOnly","Ignore"];
    public static readonly string[] Transforms=["copy","trim","upper","lower","concat","template","constant","date","number","enum","lookup","reference"];
    public static readonly string[] Binding=["HrExternalId","HrEntityType","HrMappingProfile","HrLastSyncAt","HrSyncStatus"];
    public void Validate(Dictionary<string,JsonObject> attrs)
    {
        var spec=Spec.Of(Type);
        Cmdb.Safe(ClassName);
        if(Rules==null||Links==null||Rules.Length==0||Rules.Select(r=>r.Target).Distinct().Count()!=Rules.Length)
            throw new Fault(422,"Нет правил или повторены поля назначения");
        if(Binding.Append("HrRobotExcluded").Any(k=>!attrs.ContainsKey(k))||!attrs["HrExternalId"].Yes("unique"))
            throw new Fault(422,"Нужны служебные атрибуты и уникальный HrExternalId");
        foreach(var r in Rules){
            if(!spec.Fields.ContainsKey(r.Source)||!attrs.TryGetValue(r.Target,out var attr)||Binding.Contains(r.Target)
               ||r.Target is "IsInactive" or "InactiveReason" or "HrRobotExcluded"||!Modes.Contains(r.Mode)||!Transforms.Contains(r.Transform))
                throw new Fault(422,"Неизвестное или защищённое поле / режим: "+r.Target);
            var expected=r.Transform switch {
                "copy"=>spec.Fields[r.Source].Type,"date"=>"date","number"=>"double",
                "reference"=>"reference","lookup"=>"lookup",_=>"string"};
            var target=attr.S("type");
            if(expected!=target && !(expected=="string"&&target=="text"||expected=="double"&&target=="integer"))
                throw new Fault(422,"Тип не соответствует полю "+r.Target);
            if(r.Transform is "enum" or "lookup" or "reference")JsonNode.Parse(r.Argument).Obj();
            if(r.Transform=="concat"&&r.Argument.Split(',').Any(k=>!spec.Fields.ContainsKey(k.Trim())))
                throw new Fault(422,"Неверный список полей");
            if(r.Transform=="template"&&Regex.Matches(r.Argument,@"\{(\w+)\}").Any(m=>!spec.Fields.ContainsKey(m.Groups[1].Value)))
                throw new Fault(422,"Неверное поле шаблона");
        }
        if(Links.Keys.Any(k=>!spec.Links.ContainsKey(k)))throw new Fault(422,"Неизвестная зависимость");
    }
    public JsonObject Map(Item item,JsonObject current,bool create,bool manual)
    {
        if(item.Type!=Type)throw new Fault(409,"Типы не совпадают");
        if(current.Yes("HrRobotExcluded"))throw new Fault(409,"Ручное управление");
        if(current.S("HrExternalId")!="" && current.S("HrExternalId")!=item.Id)
            throw new Fault(409,"Сначала снимите старую привязку");
        var diff=Changes(item,current,create,manual);
        if(current.S("HrExternalId")==""){
            diff["HrExternalId"]=item.Id;diff["HrEntityType"]=Type;diff["HrMappingProfile"]=Type;diff["HrSyncStatus"]="Привязана";
        }
        return diff;
    }
    JsonObject Changes(Item item,JsonObject current,bool create,bool manual)
    {
        JsonObject diff=[];
        foreach(var r in Rules){
            var raw=item.Fields.S(r.Source);
            if(r.Mode=="Ignore"||r.Mode=="OnCreate"&&!create||r.Mode=="ManualOnly"&&!manual||
                r.Mode=="IfTargetEmpty"&&current.S(r.Target)!=""||r.Mode=="IfSourceNotEmpty"&&raw=="")continue;
            JsonNode? value=null;
            if(raw!=""||r.Transform is "template" or "concat" or "constant"){
                value=r.Transform switch {
                    "trim"=>raw.Trim(),"upper"=>raw.ToUpperInvariant(),"lower"=>raw.ToLowerInvariant(),
                    "concat"=>string.Join(" ",r.Argument.Split(',').Select(k=>item.Fields.S(k.Trim())).Where(x=>x!="")),
                    "constant"=>r.Argument,
                    "template"=>Regex.Replace(r.Argument,@"\{(\w+)\}",m=>item.Fields.S(m.Groups[1].Value)),
                    "date"=>DateOnly.Parse(raw,CultureInfo.InvariantCulture).ToString("yyyy-MM-dd"),
                    "number"=>decimal.Parse(raw,CultureInfo.InvariantCulture),
                    "enum" or "lookup" or "reference"=>JsonNode.Parse(r.Argument)?[raw]?.DeepClone()??throw new Fault(422,"Нет соответствия: "+r.Target),
                    _=>item.Fields[r.Source]?.DeepClone()};
            }
            if(string.IsNullOrWhiteSpace(value?.ToString())){
                if(!r.Clear || r.Source=="Email")continue;
                value=null;
            }
            if(!JsonNode.DeepEquals(value,current[r.Target]))diff[r.Target]=value;
        }
        return diff;
    }
    public Comparison[] Compare(Item item,JsonObject card,bool create,Dictionary<string,JsonObject> readable,JsonObject? patch=null)
    {
        var diff=patch??Changes(item,card,create,true);
        return Rules.Where(r=>r.Mode!="Ignore"&&readable.ContainsKey(r.Target)&&!Binding.Contains(r.Target))
            .Select(r=>{
                var attr=readable[r.Target];
                var label=r.Target=="Description"?"Описание":attr.S("description");
                bool changed=diff.TryGetPropertyValue(r.Target,out var value);
                return new Comparison(r.Target,label==""?r.Target:label,card[r.Target],changed?value:card[r.Target],changed);
            }).ToArray();
    }
}
record Comparison(string Target,string Label,JsonNode? Current,JsonNode? After,bool Changed);
class Profiles(Cmdb db)
{
    Dictionary<string,Profile>? profiles;
    SchemaConfig? config;
    public async Task<SchemaConfig> Config()=>config??=SchemaConfig.Parse(await db.Record("K2SchemaConfig","active")
        ??throw new Fault(409,"Сначала разверните схему K2CMDB"));
    public async Task<Dictionary<string,Spec>> Types()=>(await All()).ToDictionary(x=>x.Key,x=>{
        var spec=Spec.Of(x.Key);
        return spec with{Links=spec.Links.Where(l=>x.Value.Links.ContainsKey(l.Key)).ToDictionary()};
    });
    public async Task<Dictionary<string,Profile>> All(){
        if(profiles!=null)return profiles;
        var entities=(await Config()).Entities;
        var result=entities.ToDictionary(x=>x.Key,x=>Profile.Initial(x.Key,x.Value));
        foreach(var row in await db.Cards("K2MappingProfile")){
            var p=Cmdb.Payload(row).Deserialize<Profile>(JsonSerializerOptions.Web)!;
            Spec.Of(p.Type);
            if(!entities.TryGetValue(p.Type,out var e))continue;
            if(p.ClassName!=e.ClassName||p.Rules.Any(r=>r.Target==e.Flag||r.Target==e.Reason))
                throw new Fault(409,"Несовместимый профиль "+p.Type);
            result[p.Type]=p with{Links=e.Links};
        }
        return profiles=result;
    }
    public async Task<Profile> For(string type){
        Spec.Of(type);
        return (await All()).GetValueOrDefault(type)??throw new Fault(409,"Тип не подключён: "+type);
    }
    public async Task<Dictionary<string,JsonObject>> Attrs(string cls)=>
        (await db.List("classes/"+Cmdb.Safe(cls)+"/attributes")).Where(a=>a.Yes("active")&&a.Yes("writable")&&a.Yes("_can_update"))
            .ToDictionary(a=>a.S("name"));
    public async Task RequireMapped(Profile profile,Dictionary<string,JsonObject>? fields=null){
        var e=(await Config()).Entities[profile.Type];
        foreach(var (name,field) in fields??await Attrs(profile.ClassName))
            if(field.Yes("writable")&&(field.Yes("mandatory")||name=="Description")&&name!=e.Flag&&name!=e.Reason&&name!="HrRobotExcluded"&&!Profile.Binding.Contains(name)&&
                !profile.Rules.Any(r=>r.Target==name&&r.Mode!="Ignore"))
                throw new Fault(422,"Нет правила для обязательного поля "+profile.ClassName+"."+name);
    }
    public async Task Validate(Profile profile){
        var active=await For(profile.Type);
        if(active.ClassName!=profile.ClassName||profile.Links==null||active.Links.Count!=profile.Links.Count||
            active.Links.Any(x=>profile.Links.GetValueOrDefault(x.Key)!=x.Value))
            throw new Fault(409,"Класс и домены задаются в развёртывании схемы");
        var fields=await Attrs(profile.ClassName);
        profile.Validate(fields);
        var e=(await Config()).Entities[profile.Type];
        if(profile.Rules.Any(r=>r.Target==e.Flag||r.Target==e.Reason))throw new Fault(422,"Защищённое поле неактуальности");
        await RequireMapped(profile,fields);
        if((await All()).Values.Any(p=>p.Type!=profile.Type&&p.ClassName==profile.ClassName))
            throw new Fault(409,"Класс занят другим профилем");
        foreach(var (type,domain) in profile.Links){
            var d=await db.Get("domains/"+Cmdb.Safe(domain));
            if(d.S("source")!=profile.ClassName||d.S("destination")!=(await For(type)).ClassName||!d.Yes("active"))
                throw new Fault(422,"Неверное направление связи "+domain);
        }
    }
    public async Task<Profile> Publish(string type,Profile draft){
        db.RequireAdmin();
        if(!await Robot.Gate.WaitAsync(0))throw new Fault(409,"Идёт сверка или развёртывание");
        try{
            profiles=null;
            var previous=await For(type);
            if(type!=draft.Type||previous.Version!=draft.Version)throw new Fault(409,"Обновите версию");
            await Validate(draft);
            if(previous.ClassName!=draft.ClassName&&(await db.Cards(previous.ClassName)).Any(c=>c.S("HrExternalId")!=""))
                throw new Fault(409,"В классе есть привязки");
            var next=draft with{Version=previous.Version+1};
            var row=await db.Record("K2MappingProfile",type);
            var key=type+"-"+next.Version;
            foreach(var (cls,payload) in new (string,object)[]{("K2ProfileVersion",previous),("K2MappingRule",next.Rules),("K2RelationRule",next.Links)}){
                var old=await db.Record(cls,key);
                await db.Store(cls,key,payload,old.S("_id"));
            }
            await db.Store("K2MappingProfile",type,next,row.S("_id"));
            return next;
        }finally{Robot.Gate.Release();}
    }
}
