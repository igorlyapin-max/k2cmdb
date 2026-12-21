using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

record TechnicalClass(string Name,string Description,JsonObject[] Attributes);
record Manifest(int Version,Dictionary<string,string> Keys,JsonObject[] Bindings,JsonObject[] Flags,JsonObject Settings,TechnicalClass[] Technical)
{
    public static readonly Manifest Current=JsonSerializer.Deserialize<Manifest>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"schema.json")),JsonSerializerOptions.Web)!;
    public static bool Compatible(JsonObject expected,JsonObject actual){
        return actual.Yes("active")&&actual.Yes("writable")&&!actual.Yes("immutable")&&
            actual.S("type")==expected.S("type")&&(!expected.Yes("unique")||actual.Yes("unique"))&&
            (expected.S("type")!="reference"||actual.S("domain")==expected.S("domain")&&actual.S("direction")=="direct")&&
            (!Current.Bindings.Any(a=>a.S("name")==expected.S("name"))||!actual.Yes("mandatory"))&&
            (!int.TryParse(expected.S("maxLength"),out var len)||int.TryParse(actual.S("maxLength"),out var size)&&size>=len);
    }
}
record MarkFields(string Flag,string Reason);
record EntitySetup(string ClassName,string Label,string Flag,string Reason,Dictionary<string,string> Links,bool Full=false);
record SchemaConfig(int Version,Dictionary<string,EntitySetup> Entities,Dictionary<string,MarkFields> Business)
{
    public static SchemaConfig Empty=>new(Manifest.Current.Version,[],[]);
    public static SchemaConfig Parse(JsonObject row){
        var config=Cmdb.Payload(row).Deserialize<SchemaConfig>(JsonSerializerOptions.Web)!;
        config.Validate();
        return config;
    }
    public void Validate(){
        if(Version!=Manifest.Current.Version||Entities==null||Business==null)throw new Fault(422,"Неверная версия или формат схемы");
        var names=Manifest.Current.Technical.Select(x=>x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var domains=new HashSet<string>(StringComparer.OrdinalIgnoreCase){"K2IdentityPerson"};
        void Class(string cls,string flag,string reason){
            if(!names.Add(Cmdb.Safe(cls)))throw new Fault(422,"Класс повторён или зарезервирован: "+cls);
            if(Cmdb.Safe(flag).Equals(Cmdb.Safe(reason),StringComparison.OrdinalIgnoreCase)||
                new[]{flag,reason}.Any(k=>Manifest.Current.Bindings.Any(a=>a.S("name").Equals(k,StringComparison.OrdinalIgnoreCase))||
                    k is "Code" or "Description" or "Notes"))
                throw new Fault(422,"Некорректные поля неактуальности: "+cls);
        }
        foreach(var (type,e) in Entities){
            var spec=Spec.Of(type);
            if(e==null||string.IsNullOrWhiteSpace(e.Label)||e.Links==null)throw new Fault(422,"Укажите класс для "+spec.Label);
            Class(e.ClassName,e.Flag,e.Reason);
            foreach(var (target,domain) in e.Links)
                if(!Entities.ContainsKey(target)||!spec.Links.ContainsKey(target)||!domains.Add(Cmdb.Safe(domain)))
                    throw new Fault(422,"Неверная или повторная связь: "+domain);
        }
        foreach(var (name,b) in Business){
            if(b==null)throw new Fault(422,"Не указаны поля для "+name);
            Class(name,b.Flag,b.Reason);
        }
    }
}
record SchemaRequest(SchemaConfig Config,string[] CreateClasses,string[] CreateDomains,bool ReplaceComponents=false);
record SchemaStep(string Kind,string Target,string State,string Note="",JsonObject? Data=null);
record SchemaPlan(List<SchemaStep> Steps,string Revision){
    public bool Blocked=>Steps.Any(s=>s.State=="conflict");
    public IEnumerable<SchemaStep> Changes=>Steps.Where(s=>s.State is "create" or "update");
    public object[] Rows=>Steps.Select(s=>(object)new{s.Kind,s.Target,s.State,s.Note}).ToArray();
}

class Schema(Cmdb db)
{
    static Manifest Model=>Manifest.Current;
    static readonly Dictionary<string,(string Path,string Caption)> Components=new(){
        ["K2Import"]=("components/widget","Кадровая выгрузка"),
        ["K2ResourceTransfer"]=("components/widget","Перепривязать ресурсы"),
        ["K2Mapping"]=("custompages","Настройка кадровой интеграции")};
    Dictionary<string,JsonObject> classes=[],domains=[];
    Dictionary<string,Profile> published=[];
    public JsonObject? Active {get;private set;}
    public SchemaConfig? Config {get;private set;}
    public async Task Load(bool overview=false){
        classes=(await db.Definitions("classes",!overview)).ToDictionary(c=>c.S("name"));
        Active=null;Config=null;published=[];
        if(classes.ContainsKey("K2SchemaConfig")&&await HasStorage("K2SchemaConfig")){
            Active=await db.Record("K2SchemaConfig","active");
            if(Active!=null)Config=SchemaConfig.Parse(Active);
        }
        if(overview)return;
        if(classes.ContainsKey("K2MappingProfile")&&await HasStorage("K2MappingProfile")){
            foreach(var row in await db.Cards("K2MappingProfile")){
                var p=Cmdb.Payload(row).Deserialize<Profile>(JsonSerializerOptions.Web)!;
                published.Add(p.Type,p);
            }
        }
        domains=(await db.Definitions("domains")).ToDictionary(d=>d.S("name"));
    }
    public async Task<bool> HasStorage(string cls){
        var fields=await db.Definitions("classes/"+cls+"/attributes");
        return Model.Technical.Single(t=>t.Name==cls).Attributes.All(a=>
            fields.Any(f=>f.S("name")==a.S("name")&&Manifest.Compatible(a,f)));
    }
    static bool Usable(JsonObject c)=>c.Yes("active")&&!c.Yes("prototype")&&c.S("type")=="standard";
    public object Catalog(){
        var reserved=Model.Technical.Select(t=>t.Name).ToHashSet();
        return new{types=Spec.All,Model.Keys,Model.Version,config=Config??SchemaConfig.Empty,
            classes=classes.Values.Where(c=>Usable(c)&&!reserved.Contains(c.S("name"))).Select(c=>new{name=c.S("name"),label=c.S("description")}),
            domains=domains.Values.Select(d=>new{name=d.S("name"),label=d.S("description")}),
            published=published.ToDictionary(x=>x.Key,x=>x.Value.ClassName)};
    }
    public async Task<JsonObject[]> History(){
        if(!classes.ContainsKey("K2SchemaDeployment")||!await HasStorage("K2SchemaDeployment"))return [];
        return (await db.Cards("K2SchemaDeployment")).Select(Cmdb.Payload).ToArray();
    }
    public async Task<SchemaPlan> Build(SchemaRequest request){
        var config=request.Config??throw new Fault(422,"Не задана схема");
        config.Validate();
        if(request.CreateClasses==null||request.CreateDomains==null||config.Entities.Count==0)
            throw new Fault(422,"Выберите хотя бы одну кадровую сущность");
        var steps=new List<SchemaStep>();
        void Error(string kind,string target,string note)=>steps.Add(new(kind,target,"conflict",note));
        async Task Inspect(string name,string label,IEnumerable<JsonObject> fields,bool create,bool technical=false){
            var exists=classes.TryGetValue(name,out var cls);
            if(!exists&&!create){Error("class",name,"Класс не найден");return;}
            if(!exists&&classes.Keys.Any(k=>k.Equals(name,StringComparison.OrdinalIgnoreCase))){
                Error("class",name,"Имя занято с другим регистром");return;
            }
            if(exists&&(!Usable(cls!)||(technical||create)&&cls.S("description")!=label)){
                Error("class",name,"Несовместимый класс или занятое имя");return;
            }
            steps.Add(new("class",name,exists?"ready":"create",label));
            var attrs=exists?await db.Definitions("classes/"+name+"/attributes"):[];
            foreach(var field in fields){
                var key=field.S("name");
                var path=name+"."+key;
                var old=attrs.FirstOrDefault(a=>a.S("name").Equals(key,StringComparison.OrdinalIgnoreCase));
                var hint=field.S("description")+" · "+field.S("type")+(field.Yes("unique")?" · уникальный":"");
                if(old!=null&&(old.S("name")!=key||!Manifest.Compatible(field,old)))
                    Error("attribute",path,"Нужен активный записываемый атрибут: "+hint+(key=="HrExternalId"?" (512, допускает пустое значение)":""));
                else steps.Add(new("attribute",path,old==null?"create":"ready",hint,field));
            }
        }
        foreach(var t in Model.Technical)await Inspect(t.Name,t.Description,t.Attributes,true,true);
        JsonObject[] Flags(string flag,string reason){
            var pair=Model.Flags.Select(a=>a.Copy()).ToArray();
            pair[0]["name"]=flag;pair[1]["name"]=reason;
            return pair;
        }
        foreach(var (type,old) in Config?.Entities??[]){
            if(!config.Entities.TryGetValue(type,out var next)||next.ClassName!=old.ClassName){
                if(!classes.ContainsKey(old.ClassName)||(await db.Cards(old.ClassName)).Any(c=>c.S("HrExternalId")!=""))
                    Error("class",old.ClassName,"Нельзя отключить класс с привязками или недоступный класс");
            }
        }
        foreach(var (type,e) in config.Entities){
            var name=e.ClassName;
            if(published.TryGetValue(type,out var profile)){
                if(profile.ClassName!=name)Error("class",name,"Опубликован профиль другого класса: "+profile.ClassName);
                if(profile.Rules.Any(r=>r.Target==e.Flag||r.Target==e.Reason))
                    Error("class",name,"Поле неактуальности используется в профиле");
            }
            if(e.Full&&name!="K2Test"+type)throw new Fault(422,"Полный тестовый профиль доступен только тестовым классам");
            await Inspect(name,e.Label,[..Model.Bindings,..Flags(e.Flag,e.Reason)],request.CreateClasses.Contains(name));
        }
        foreach(var (name,b) in config.Business)
            await Inspect(name,"",[Model.Bindings.Single(a=>a.S("name")=="HrRobotExcluded"),..Flags(b.Flag,b.Reason)],false);
        if(config.Entities.TryGetValue("Person",out var person)){
            const string name="K2IdentityPerson";
            var exists=domains.ContainsKey(name);
            var d=exists?await db.Definition("domains/"+name):null;
            if(exists&&(!d.Yes("active")||d.S("source")!=Identities.Class||d.S("destination")!=person.ClassName||d.S("cardinality")!="N:1"))
                Error("domain",name,"Несовместимая связь идентификации");
            else if(!exists&&!db.Grants.Yes("admin_domains_modify"))Error("domain",name,"Нет права admin_domains_modify");
            else steps.Add(new("domain",name,exists?"ready":"create","Идентификаторы → "+person.ClassName,new(){
                ["name"]=name,["description"]="Кадры: Идентификация",["source"]=Identities.Class,["destination"]=person.ClassName,
                ["descriptionDirect"]="Физическое лицо",["descriptionInverse"]="Кадровые идентификаторы",["cardinality"]="N:1",
                ["active"]=true,["sourceEditable"]=true,["targetEditable"]=true}));
            var attrs=classes.ContainsKey(Identities.Class)?await db.Definitions("classes/"+Identities.Class+"/attributes"):[];
            var existing=attrs.FirstOrDefault(a=>a.S("name")=="PersonCard");
            var field=new JsonObject{["name"]="PersonCard",["description"]="Физическое лицо",["type"]="reference",
                ["domain"]=name,["direction"]="direct",["active"]=true,["mode"]="write"};
            if(existing!=null&&!Manifest.Compatible(field,existing))Error("attribute",Identities.Class+".PersonCard","Неверная ссылка на физлицо");
            else steps.Add(new("attribute",Identities.Class+".PersonCard",existing==null?"create":"ready","Физическое лицо",field));
        }
        foreach(var (type,e) in config.Entities)
        foreach(var (target,name) in e.Links){
            var dest=config.Entities[target].ClassName;
            if(domains.ContainsKey(name)){
                var d=await db.Definition("domains/"+name);
                if(!d.Yes("active")||d.S("source")!=e.ClassName||d.S("destination")!=dest||d.S("cardinality")!="N:N"||!d.Yes("sourceEditable")){
                    Error("domain",name,"Нужен активный редактируемый N:N "+e.ClassName+" → "+dest);continue;
                }
            }else if(!request.CreateDomains.Contains(name)||domains.Keys.Any(k=>k.Equals(name,StringComparison.OrdinalIgnoreCase))){
                Error("domain",name,"Домен не найден или другое написание имени");continue;
            }else if(!db.Grants.Yes("admin_domains_modify")){
                Error("domain",name,"Нет права admin_domains_modify");continue;
            }
            var label=Spec.Of(target).Label;
            steps.Add(new("domain",name,domains.ContainsKey(name)?"ready":"create",e.ClassName+" → "+dest,new(){
                ["name"]=name,["description"]="Кадры: "+label,["source"]=e.ClassName,["destination"]=dest,
                ["descriptionDirect"]=label,["descriptionInverse"]="Связанные объекты",["cardinality"]="N:N",
                ["active"]=true,["sourceEditable"]=true,["targetEditable"]=true}));
        }
        foreach(var (name,component) in Components){
            if(name=="K2ResourceTransfer"&&person==null)continue;
            var old=(await db.Definitions(component.Path)).SingleOrDefault(c=>c.S("name")==name);
            var state=old==null?"create":request.ReplaceComponents?"update":"ready";
            if(state!="ready"&&!db.Grants.Yes("admin_uicomponents_modify"))Error("component",name,"Нет права admin_uicomponents_modify");
            else if(state=="ready"&&!old.Yes("active"))Error("component",name,"Компонент отключён");
            else steps.Add(new("component",name,state,component.Caption,new(){["id"]=old.S("_id")}));
        }
        foreach(var (type,e) in config.Entities)
        foreach(var kind in type=="Person"?new[]{"K2Import","K2ResourceTransfer"}:new[]{"K2Import"}){
            var widget=classes.GetValueOrDefault(e.ClassName).Rows("widgets").FirstOrDefault(w=>w.S("_type")==kind);
            if(widget!=null&&!widget.Yes("_active"))Error("widget",e.ClassName,"Виджет отключён: "+kind);
            else steps.Add(new("widget",e.ClassName,widget==null?"create":"ready",Components[kind].Caption,new(){["kind"]=kind}));
        }
        var settings=classes.ContainsKey("HrSyncSettings")&&(await db.Cards("HrSyncSettings")).Any(c=>c.S("Code")=="K2");
        steps.Add(new("settings","K2",settings?"ready":"create"));
        var saved=JsonNode.DeepEquals(Active==null?null:Cmdb.Payload(Active),JsonSerializer.SerializeToNode(config,JsonSerializerOptions.Web));
        steps.Add(new("config","K2SchemaConfig",saved?"ready":Active==null?"create":"update","Активная схема"));
        return new(steps,Active.S("_beginDate")+":"+string.Join(',',published.Values.OrderBy(p=>p.Type).Select(p=>p.Type+p.Version)));
    }
    public async Task Execute(SchemaStep s,SchemaConfig config){
        var name=s.Target;
        switch(s.Kind){
            case "class":
                await db.Define("classes",new{name,description=s.Note,type="standard",active=true,prototype=false});
                var cls=await db.Definition("classes/"+name);
                if(!Usable(cls)||cls.S("description")!=s.Note)throw new Fault(502,"Не подтверждено создание класса "+name);
                break;
            case "attribute":
                var path="classes/"+name.Split('.')[0]+"/attributes";
                await db.Define(path,s.Data!);
                if(!(await db.Definitions(path)).Any(a=>a.S("name")==s.Data.S("name")&&Manifest.Compatible(s.Data!,a)))
                    throw new Fault(502,"Не подтверждено создание поля "+name);
                break;
            case "domain":
                await db.Define("domains",s.Data!);
                break;
            case "component":
                await Upload(name,s.Data.S("id"));
                break;
            case "widget":
                var card=await db.Definition("classes/"+name);
                var kind=s.Data.S("kind");
                if(card.Rows("widgets").Any(w=>w.S("_type")==kind))throw new Fault(409,"Изменился набор виджетов");
                var id=Guid.NewGuid().ToString();
                card["widgets"]??=new JsonArray();
                card["widgets"]!.AsArray().Add(new JsonObject{["_id"]=id,["_type"]=kind,["_label"]=s.Note,
                    ["_config"]="WidgetId=\""+id+"\"",["_active"]=true,["_required"]=false,["_alwaysenabled"]=true,
                    ["_hideincreation"]=kind=="K2ResourceTransfer",["_hideinedit"]=false,["_inline"]=false});
                await db.Define("classes/"+name,card,true);
                break;
            case "settings":await db.Save("HrSyncSettings",Model.Settings.Copy());break;
            case "config":await db.Store("K2SchemaConfig","active",config,Active.S("_id"));break;
            default:throw new InvalidOperationException();
        }
    }
    async Task Upload(string name,string id){
        var (path,description)=Components[name];
        using var stream=new MemoryStream();
        using(var archive=new ZipArchive(stream,ZipArchiveMode.Create,true)){
            using var file=archive.CreateEntry(name+".js").Open();
            using var resource=typeof(Schema).Assembly.GetManifestResourceStream(name+".js")??throw new Fault(500,"Не найден компонент "+name);
            await resource.CopyToAsync(file);
        }
        using var data=new MultipartFormDataContent();
        var content=new ByteArrayContent(stream.ToArray());
        content.Headers.ContentType=new MediaTypeHeaderValue("application/zip");
        data.Add(JsonContent.Create(new{name,description,active=true,devices=new[]{"default"}}),"data","data.json");
        data.Add(content,"file_0",name+".zip");
        await db.Define(path+(id==""?"":"/"+Cmdb.Id(id)),data,id!="");
    }
}
