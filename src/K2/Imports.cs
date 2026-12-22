using System.Text.Json.Nodes;

record ImportPreview(string Name,Comparison[] Rows,JsonObject Fields,
    string ImportStatus,string? CmdbCardId,string? Blocked,int Version,string SourceId,string[] Alternatives);

class Imports(Cmdb db,Profiles profiles,Source source)
{
    record UnbindTicket(string Type,string Class,string Card,string Key,string Version);
    public async Task<object> Unbind(JsonObject request,WidgetTickets tickets){
        if(!await Robot.Gate.WaitAsync(0))throw new Fault(409,"Выполняется обработка");
        try{
            var type=request.S("type");
            var cls=(await profiles.For(type)).ClassName;
            var id=Cmdb.Id(request.S("cardId"));
            var key=request.S("id");
            var card=await db.Card(cls,id);
            var store=db.StoreDb;
            if(cls!=request.S("className")||card.S("_type")!=cls||key==""||card.S("HrExternalId")!=key||
                request.Yes("readOnly")||card.Yes("HrRobotExcluded")||card.S("_beginDate")==""||
                card.S("_beginDate")!=request["card"].S("_beginDate")||!(await db.Get("classes/"+cls)).Yes("_can_update")||
                !(await profiles.Attrs(cls)).ContainsKey("HrExternalId"))
                throw new Fault(409,"Проверьте версию, права и привязку карточки");
            if(store.Busy(id)||store.ReservedKeys(cls).Contains(key))throw new Fault(409,"Карточка занята заданием");
            if(type=="Person"){
                var group=(await Identities.Load(db,await source.Read(true),cls)).Group(key);
                if(group.Card.S("_id")!=id||store.Cases().Any(c=>group.Keys.Contains(c.S("PersonGID"))&&
                    (c.S("Review")!=""||c.S("CaseStatus") is "Processing" or "Waiting" or "Manual"))||
                    store.Subs().Any(c=>c.S("CaseStatus") is not ("Closed" or "Cancelled")&&
                    (group.Keys.Contains(c.S("OriginalPersonGID"))||group.Keys.Contains(c.S("SubstitutePersonGID")))))
                    throw new Fault(409,"Проверьте идентификацию, увольнение или замещение");
            }
            var state=new UnbindTicket(type,cls,id,key,card.S("_beginDate"));
            if(!request.Yes("confirm"))return new{token=tickets.Issue(db,state)};
            if(tickets.Take<UnbindTicket>(db,request.S("token"))!=state)throw new Fault(409,"Повторите проверку");
            return new{fields=new JsonObject{["HrExternalId"]=null}};
        }finally{Robot.Gate.Release();}
    }
    public async Task<Item> Find(JsonObject request)
    {
        var item=(await source.Read()).Get(request.S("type"),request.S("id"));
        if(!db.Visible(item))throw new Fault(403,"Нет доступа к юрлицу");
        return item;
    }
    public async Task<ImportPreview> Preview(JsonObject request,Profile? draft=null,bool restore=false,bool fresh=false)
    {
        var snapshot=await source.Read(fresh);
        var type=request.S("type");
        var hrKey=request.S("id");
        var profile=draft??await profiles.For(type);
        var cls=Cmdb.Safe(profile.ClassName);
        var card=request["card"]?.Obj()??new();
        var id=request.S("cardId");
        var create=id=="";
        var identities=type=="Person"&&draft==null?await Identities.Load(db,snapshot,cls):null;
        var group=identities?.Group(hrKey);
        var item=snapshot.Items.GetValueOrDefault((type,hrKey));
        if(item==null&&!create&&group?.Card.S("_id")==id)item=identities!.ActivePerson(hrKey,db.Visible);
        if(item==null)throw new Fault(404,"Объект отсутствует в выгрузке");
        if(!db.Visible(item))throw new Fault(403,"Нет доступа к юрлицу");
        var sourceId=item.Id;
        var binding=new Binding("New",null);
        string? blocked=null;
        if(draft==null){
            if(cls!=request.S("className"))throw new Fault(409,"Другой класс профиля");
            if(db.StoreDb.ReservedKeys(cls).Contains(hrKey)||id!=""&&db.StoreDb.Busy(id))
                throw new Fault(409,"Привязка занята незавершённым заданием");
            var schema=await db.Get("classes/"+cls);
            if(!schema.Yes("_can_read"))throw new Fault(403,"Нет прав на чтение класса");
            var saved=create?null:await db.Card(cls,id);
            binding=group?.Binding(id)??Binding.Resolve(item.Type,await db.Bindings(cls,[item.Id]),id);
            if(binding.ImportStatus=="Current"&&group!=null)item=item with{Id=group.Card.S("HrExternalId")};
            blocked=binding.ImportStatus switch{
                "Excluded"=>"Не управляется кадровым роботом",
                "Imported"=>"Уже импортирован в другую карточку CMDBuild",
                "Conflict"=>"Конфликт привязки. Требуется проверка",
                _=>null
            };
            if(restore){
                if(type!="Person"||saved==null||!saved.Yes("HrRobotExcluded")||saved.S("HrExternalId")!=""||binding.ImportStatus!="New")
                    throw new Fault(409,"Нельзя снять исключение с этой карточки");
                card=card.Copy();
                card["HrRobotExcluded"]=false;
            }
            if(!restore&&(saved.Yes("HrRobotExcluded")||card.Yes("HrRobotExcluded")))
                blocked="Не управляется кадровым роботом";
            else if(new[]{saved,card}.Any(c=>c.S("HrExternalId")!=""&&c.S("HrExternalId")!=item.Id))
                blocked="У карточки уже есть другая привязка";
            else if(!schema.Yes(create?"_can_create":"_can_update")||request.Yes("readOnly"))
                blocked="Только просмотр";
        }
        var attrs=(await db.List("classes/"+cls+"/attributes")).Where(a=>a.Yes("active")&&a.Yes("_can_read"))
            .ToDictionary(a=>a.S("name"));
        var diff=blocked==null?profile.Map(item,card,create,true):null;
        if(diff!=null){
            if(create){
                var payload=card.Copy();
                foreach(var (key,value) in diff)payload[key]=value?.DeepClone();
                foreach(var key in payload.Select(x=>x.Key).ToArray())
                    if(!attrs.TryGetValue(key,out var a)||!a.Yes("writable"))payload.Remove(key);
                Profiles.CheckCreate(attrs,payload);
            }
            if(restore)diff["HrRobotExcluded"]=false;
            foreach(var (key,value) in diff)
                if(!attrs.TryGetValue(key,out var attr)||!attr.Yes("writable")||!attr.Yes(create?"_can_create":"_can_update")||
                    int.TryParse(attr.S("maxLength"),out int length)&&value?.ToString().Length>length)
                    throw new Fault(422,"Проверьте доступ и длину поля "+key);
        }
        var alternatives=group!=null&&binding.ImportStatus=="Current"
            ?group.Keys.Where(k=>snapshot.Items.TryGetValue(("Person",k),out var person)&&db.Visible(person)).ToArray():[];
        return new(item.Name,profile.Compare(item,card,create,attrs,diff),
            diff??new(),binding.ImportStatus,binding.CmdbCardId,blocked,profile.Version,sourceId,alternatives);
    }

    public async Task<object> Dependencies(JsonObject request,bool apply)
    {
        await Robot.Gate.WaitAsync();
        try{
            var main=await profiles.For(request.S("type"));
            var card=await db.Card(main.ClassName,request.S("cardId"));
            if(db.StoreDb.Busy(card.S("_id")))throw new Fault(409,"Карточка занята незавершённым заданием");
            if(card.Yes("HrRobotExcluded")||card.S("_type")!=main.ClassName||card.S("HrExternalId")!=request.S("id"))
                throw new Fault(409,"Сначала сохраните привязку");
            var snapshot=await source.Read(apply);
            var item=snapshot.Get(main.Type,request.S("id"));
            if(!db.Visible(item))throw new Fault(403,"Нет доступа к юрлицу");
            var links=await db.Relations(main.ClassName,card.S("_id"));
            var result=new List<object>();
            var selected=request["selected"]?.AsArray().Select(n=>n!.ToString()).ToHashSet()??[];
            var actions=new List<(string Domain,string Class,string Id,JsonObject? Create)>();
            if(apply&&(selected.Count==0||!(await db.Get("classes/"+main.ClassName)).Yes("_can_update")))
                throw new Fault(403,"Нет доступных назначений");
            foreach(var (type,domain) in main.Links){
                var key=item.Fields.S(Spec.Of(main.Type).Links[type]);
                if(key=="")continue;
                if(apply&&!selected.Remove(type+":"+key))continue;
                var dep=snapshot.Get(type,key);
                if(!db.Visible(dep)){
                    if(apply)throw new Fault(403,"Нет доступа к зависимости");
                    continue;
                }
                var p=await profiles.For(type);
                if(db.StoreDb.ReservedKeys(p.ClassName).Contains(key))throw new Fault(409,"Зависимость участвует в объединении");
                var binding=type=="Person"?(await Identities.Load(db,snapshot,p.ClassName)).Group(key).Binding(""):
                    Binding.Resolve(type,await db.Bindings(p.ClassName,[key]),"");
                var linked=links.Where(l=>l.S("_type")==domain&&l.S("_sourceId")==card.S("_id")&&l.Yes("_is_direct")).ToList();
                var state=binding.ImportStatus switch{
                    "Excluded"=>"Исключено",
                    "New" when linked.Count==0=>"Создать",
                    "Imported" when linked.Count==0=>"Связать",
                    "Imported" when linked.Count==1&&linked[0].S("_destinationId")==binding.CmdbCardId=>"Связано",
                    _=>"Конфликт"
                };
                if(apply){
                    if(state is not ("Создать" or "Связать"))throw new Fault(409,"Состояние зависимости изменилось");
                    var d=await db.Get("domains/"+Cmdb.Safe(domain));
                    var cls=await db.Get("classes/"+p.ClassName);
                    if(!cls.Yes("_can_read")||!d.Yes("active")||!d.Yes("sourceEditable")||
                        d.S("source")!=main.ClassName||d.S("destination")!=p.ClassName||
                        d.ContainsKey("_can_create")&&!d.Yes("_can_create"))
                        throw new Fault(403,"Недоступная связь");
                    JsonObject? create=null;
                    if(binding.CmdbCardId==null){
                        if(!cls.Yes("_can_create"))throw new Fault(403,"Нет права создания зависимости");
                        var attrs=(await db.List("classes/"+p.ClassName+"/attributes")).Where(a=>a.Yes("active")).ToDictionary(a=>a.S("name"));
                        await profiles.RequireMapped(p,attrs);
                        create=p.Map(dep,new(),true,false);
                        Profiles.CheckCreate(attrs,create);
                        if(create.Any(x=>!attrs.TryGetValue(x.Key,out var a)||!a.Yes("writable")||!a.Yes("_can_create")))
                            throw new Fault(403,"Недоступны поля зависимости");
                    }
                    actions.Add((domain,p.ClassName,binding.CmdbCardId??"",create));
                    state="Связано";
                }
                result.Add(new{type,id=key,dep.Name,state});
            }
            // No REST mutations until the entire selection has passed preflight.
            if(apply&&selected.Count!=0)throw new Fault(403,"Недоступная зависимость");
            foreach(var a in actions){
                var id=a.Create==null?a.Id:(await db.Save(a.Class,a.Create)).S("_id");
                await db.Link(a.Domain,main.ClassName,card.S("_id"),a.Class,id);
            }
            return result;
        }finally{Robot.Gate.Release();}
    }
}
