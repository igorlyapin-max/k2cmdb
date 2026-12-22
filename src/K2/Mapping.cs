using System.Text.Json.Nodes;
using System.Globalization;
using System.Text.RegularExpressions;

record Rule(string Source,string Target,string Mode="Always",string Transform="copy",string Argument="",bool Clear=false);
sealed class MappingFault(string type,int version,string target):Fault(422,$"Ошибка преобразования: {type} v{version}, поле {target}");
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
    public static readonly string[] Binding=["HrExternalId"];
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
            if(r.Transform is "enum" or "lookup" or "reference"){
                try{
                    var map=JsonNode.Parse(r.Argument).Obj();
                    if(map.Count==0||map.Any(p=>string.IsNullOrWhiteSpace(p.Key)||p.Value is not JsonValue v||
                        (r.Transform=="enum"? !v.TryGetValue<string>(out var label)||string.IsNullOrWhiteSpace(label):
                            !v.TryGetValue<long>(out var id)||id<=0)))
                        throw new MappingFault(Type,Version,r.Target);
                }catch(Exception ex)when(ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException){
                    throw new MappingFault(Type,Version,r.Target);
                }
            }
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
        if(current.S("HrExternalId")=="")diff["HrExternalId"]=item.Id;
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
                try{value=r.Transform switch {
                    "trim"=>raw.Trim(),"upper"=>raw.ToUpperInvariant(),"lower"=>raw.ToLowerInvariant(),
                    "concat"=>string.Join(" ",r.Argument.Split(',').Select(k=>item.Fields.S(k.Trim())).Where(x=>x!="")),
                    "constant"=>r.Argument,
                    "template"=>Regex.Replace(r.Argument,@"\{(\w+)\}",m=>item.Fields.S(m.Groups[1].Value)),
                    "date"=>DateOnly.Parse(raw,CultureInfo.InvariantCulture).ToString("yyyy-MM-dd"),
                    "number"=>decimal.Parse(raw,CultureInfo.InvariantCulture),
                    "enum" or "lookup" or "reference"=>JsonNode.Parse(r.Argument)?[raw]?.DeepClone()??throw new MappingFault(Type,Version,r.Target),
                    _=>item.Fields[r.Source]?.DeepClone()};
                }catch(Exception ex)when(ex is FormatException or OverflowException or System.Text.Json.JsonException or ArgumentException or InvalidOperationException){
                    throw new MappingFault(Type,Version,r.Target);
                }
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
    MappingState? state;
    MappingState State=>state??=db.StoreDb.LoadMappings();
    public Task<SchemaConfig> Config()=>Task.FromResult(State.Config
        ??throw new Fault(409,"Сначала разверните схему K2CMDB"));
    public async Task<Dictionary<string,Spec>> Types()=>(await All()).ToDictionary(x=>x.Key,x=>{
        var spec=Spec.Of(x.Key);
        return spec with{Links=spec.Links.Where(l=>x.Value.Links.ContainsKey(l.Key)).ToDictionary()};
    });
    public async Task<Dictionary<string,Profile>> All(){
        var entities=(await Config()).Entities;
        return entities.Keys.ToDictionary(type=>type,type=>State.Profiles[type]);
    }
    public async Task<Profile> For(string type){
        Spec.Of(type);
        return (await All()).GetValueOrDefault(type)??throw new Fault(409,"Тип не подключён: "+type);
    }
    public async Task<Dictionary<string,JsonObject>> Attrs(string cls)=>
        (await db.List("classes/"+Cmdb.Safe(cls)+"/attributes")).Where(a=>a.Yes("active")&&a.Yes("writable")&&a.Yes("_can_update"))
            .ToDictionary(a=>a.S("name"));
    public static void CheckCreate(Dictionary<string,JsonObject> attrs,JsonObject payload){
        foreach(var (name,a) in attrs)
            if(a.Yes("writable")&&(a.Yes("mandatory")||name=="Description")&&string.IsNullOrWhiteSpace(payload.S(name)))
                throw new Fault(422,"Не заполнено обязательное поле "+name);
        foreach(var (name,value) in payload)
            if(!attrs.TryGetValue(name,out var a)||!a.Yes("writable")||!a.Yes("_can_create")||
               int.TryParse(a.S("maxLength"),out var len)&&len>0&&value?.ToString().Length>len)
                throw new Fault(422,"Проверьте тип, длину и доступ к "+name);
    }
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
            state=null;
            var previous=await For(type);
            if(type!=draft.Type||previous.Version!=draft.Version)throw new Fault(409,"Обновите версию");
            await Validate(draft);
            var next=draft with{Version=checked(previous.Version+1)};
            db.StoreDb.PublishMapping(next,State.Revision);
            state=null;
            return next;
        }finally{Robot.Gate.Release();}
    }
}
