using System.Text.Json.Nodes;

record MergeScope(string Type,string[] Ids,string Primary,string Mapping,string[] Expected,string[] Initial,
    Dictionary<string,JsonObject>? Attributes=null);
record MergeTicket(string Actor,JsonObject Input,string Revision);
record FieldChoice(string Name,string Label,string[] Values,string Selected,bool Conflict);
record MergePreview(Batch Batch,FieldChoice[] Fields,string[] Issues,string[] Warnings);
sealed partial class CardMerge(Cmdb db,Profiles profiles,Source source)
{
    Store Store=>db.StoreDb;
    static Fault Changed()=>new(409,"Изменился состав карточек, привязок или связей. Повторите проверку");
    static string Revision(MergePreview preview){
        var data=System.Text.Json.JsonSerializer.SerializeToNode(preview,System.Text.Json.JsonSerializerOptions.Web).Obj();
        // Confirmation timestamps are generated again on apply.
        if(data["batch"]?["context"]?["merge"]?["aliases"] is JsonArray aliases)
            foreach(var a in aliases)a!.AsObject().Remove("ConfirmedAt");
        return data.ToJsonString();
    }
    public static void Map(RouteGroupBuilder console){
        var api=console.MapGroup("/merge");
        api.AddEndpointFilter(async(inv,next)=>{
            var ctx=inv.HttpContext;
            await ctx.RequestServices.GetRequiredService<Cmdb>().LoginSchema(ctx);
            if(!await Robot.Gate.WaitAsync(0))throw new Fault(409,"Выполняется другая операция");
            try{return await next(inv);}finally{Robot.Gate.Release();}
        });
        api.MapGet("/classes",async(Profiles p)=>(await p.Config()).Entities.Values.ToDictionary(e=>e.ClassName,e=>e.Label));
        api.MapPost("/search",async(Cmdb db,Profiles p,JsonObject q)=>{
            var cls=Cmdb.Safe(q.S("className"));
            if(!(await p.Config()).Entities.Values.Any(e=>e.ClassName==cls))throw Changed();
            var term=q.S("term").Trim();
            return (await db.Cards(cls)).Where(c=>c.S("_type")==cls&&(c.S("_id")==term||
                c.S("Description").Contains(term,StringComparison.OrdinalIgnoreCase)||c.S("Code")==term))
                .OrderByDescending(c=>c.S("_id")==term).Take(50)
                .Select(c=>new{id=c.S("_id"),name=c.S("Description"),code=c.S("Code"),hr=c.S("HrExternalId"),excluded=c.Yes("HrRobotExcluded")});
        });
        api.MapPost("/preview",async(CardMerge m,Cmdb db,JsonObject q,WidgetTickets tickets,HttpContext ctx,AdminAuth auth)=>{
            var actor=auth.Require(ctx,admin:true).Account.Login;
            var preview=await m.Plan(q,actor);
            var token=preview.Issues.Length==0?tickets.Issue(db,new MergeTicket(actor,q,Revision(preview))):null;
            var batch=preview.Batch;
            return new{token,preview.Fields,preview.Issues,preview.Warnings,primary=batch.To,links=m.linkChoices,
                cancel=batch.Context.Merge?.Cancel,steps=batch.Items.Select(w=>new{w.Action,w.Row.ClassName,w.Row.CardId,w.Row.Name,
                    w.Row.Domain,w.Row.Reference,relation=w.Row.Id,patch=w.Patch})};
        });
        api.MapPost("/apply",async(CardMerge m,Cmdb db,JsonObject q,WidgetTickets tickets,HttpContext ctx,AdminAuth auth)=>{
            var actor=auth.Require(ctx,admin:true).Account.Login;
            var ticket=tickets.Take<MergeTicket>(db,q.S("token"));
            if(actor!=ticket.Actor||!q.Yes("confirm"))throw Changed();
            var plan=await m.Plan(ticket.Input,actor);
            if(plan.Issues.Length>0||ticket.Revision!=Revision(plan))throw Changed();
            var id=db.StoreDb.Enqueue(plan.Batch);
            return Results.Json(new{id},statusCode:202);
        });
    }

    readonly List<string> issues=[],warnings=[];
    readonly List<Work> moves=[];
    readonly Dictionary<string,JsonObject[]> attributes=[];
    readonly Dictionary<string,JsonObject> cards=[];
    readonly Dictionary<string,JsonObject> patches=[];
    readonly HashSet<string> expected=[];
    readonly Dictionary<string,JsonObject> expectedAttributes=[];
    string cls="",primary="";
    string[] ids=[];
    JsonObject Patch(string id){
        if(!patches.TryGetValue(id,out var value))patches[id]=value=new();
        return value;
    }
    async Task<JsonObject[]> Fields(string name){
        if(!attributes.ContainsKey(name))attributes[name]=await db.List("classes/"+Cmdb.Safe(name)+"/attributes");
        return attributes[name];
    }
    async Task<MergePreview> Plan(JsonObject q,string actor){
        cls=Cmdb.Safe(q.S("className"));
        var config=await profiles.Config();
        var (type,e)=config.Entities.SingleOrDefault(x=>x.Value.ClassName==cls);
        if(e==null||q["ids"] is not JsonArray input)throw new Fault(422,"Выберите класс и карточки");
        ids=input.Select(id=>Cmdb.Id(id?.ToString()??"")).Distinct().Order().ToArray();
        primary=Cmdb.Id(q.S("primary"));
        if(ids.Length<2||!ids.Contains(primary))throw new Fault(422,"Укажите основную и дублирующие карточки");
        if(!db.WorkerConfigured)issues.Add("Не настроено подключение робота");
        foreach(var id in ids){
            var card=cards[id]=await db.Card(cls,id);
            if(card.S("_type")!=cls||card.S("_id")!=id||card.S("_beginDate")==""||!card.Yes("_can_update")||
               !card.ContainsKey("HrExternalId")||!card.ContainsKey("HrRobotExcluded")||
               !card.ContainsKey(e.Flag)||!card.ContainsKey(e.Reason))throw new Fault(409,"Недоступны данные или изменение карточки № "+id);
            if(Store.Busy(id))issues.Add("Карточка занята: "+id);
            if(card.Yes("HrRobotExcluded")&&!q.Yes("confirmExcluded"))issues.Add("Подтвердите обработку исключённой карточки № "+id);
        }
        var main=cards[primary];
        var keys=cards.Values.Select(c=>c.S("HrExternalId")).Where(x=>x!="").Distinct().ToArray();
        var key=main.S("HrExternalId")!=""?main.S("HrExternalId"):keys.FirstOrDefault()??"";
        MergeData? merge=null;
        if(type=="Person"&&key!=""){
            var index=await Identities.Load(db,await source.Read(true),cls);
            var group=index.Group(key);
            if(keys.Except(group.Keys).Any()||group.Keys.Any(index.Invalid.Contains)||
                group.Cards.Any(c=>!ids.Contains(c.S("_id")))||keys.Any(k=>!index.Evidence.ContainsKey(k)))
                throw new Fault(409,"Сначала разрешите конфликт HR в разделе идентификации и выберите всю группу");
            var all=group.Keys;
            if(Store.Subs().Any(s=>s.S("CaseStatus") is not ("Cancelled" or "Closed")&&
                (all.Contains(s.S("OriginalPersonGID"))||all.Contains(s.S("SubstitutePersonGID")))))
                issues.Add("Сначала завершите замещение");
            var cases=Store.Cases().Where(c=>all.Contains(c.S("PersonGID"))&&c.S("CaseStatus") is not ("Cancelled" or "Returned")).ToArray();
            if(cases.Any(c=>c.S("CaseStatus")!="Waiting"))issues.Add("Требуется разбор кадрового кейса");
            if(cases.Length>0&&!q.Yes("cancelWaiting"))issues.Add("Подтвердите прекращение ожидания по увольнению");
            foreach(var c in cases.Where(c=>c.S("CaseStatus")=="Waiting")){
                var person=cards.Values.SingleOrDefault(x=>x.S("HrExternalId")==c.S("PersonGID"))??throw Changed();
                var restore=Processing.Restore(Store,person,c);
                if(person==main)foreach(var (field,value) in restore.Patch)Patch(primary)[field]=value?.DeepClone();
            }
            var final=main.Copy();final["HrExternalId"]=key;
            var aliases=index.Changes(new(all,[final],false,group.Incomplete),final,true);
            merge=new(key,all,aliases.ToArray(),cases.Select(c=>c.S("CaseId")).ToArray(),Observation.Combine(Store.Observations(),all));
        }else if(keys.Length>1)issues.Add("Разные подтверждённые кадровые ключи");
        if(key!=""&&main.S("HrExternalId")=="")Patch(primary)["HrExternalId"]=key;
        if(main.Yes("HrRobotExcluded"))Patch(primary)["HrRobotExcluded"]=false;

        List<FieldChoice> choices=[];
        foreach(var f in await Fields(cls)){
            var name=f.S("name");
            if(!f.Yes("active")||!f.Yes("writable")||f.Yes("immutable")||f.S("type")=="reference"||
               name is "HrExternalId" or "HrRobotExcluded"||name==e.Flag||name==e.Reason||name.StartsWith('_'))continue;
            if(!f.Yes("_can_read")||cards.Values.Any(c=>!c.ContainsKey(name))){issues.Add("Недоступно поле "+name);continue;}
            var values=ids.Select(i=>cards[i].S(name)).ToArray();
            var unique=values.Where(v=>v!="").Distinct().ToArray();
            if(unique.Length==0)continue;
            var selected=q["fields"].S(name);
            if(!ids.Contains(selected))selected=main.S(name)!=""?primary:ids.First(i=>cards[i].S(name)!="");
            var conflict=unique.Length>1&&!ids.Contains(q["fields"].S(name));
            if(conflict)issues.Add("Выберите значение "+name);
            choices.Add(new(name,f.S("description")==""?name:f.S("description"),values,selected,conflict));
            if(main.S(name)==cards[selected].S(name))continue;
            if(!f.Yes("_can_update")||f.Yes("unique")||f.Yes("mandatory")&&cards[selected].S(name)=="")
                issues.Add("Нельзя перенести поле "+name);
            Patch(primary)[name]=cards[selected][name]?.DeepClone();
        }
        await Links(q);
        var duplicates=ids.Where(i=>i!=primary).ToArray();
        var steps=new List<Work>(moves);
        foreach(var id in duplicates){
            if(cards[id].S("HrExternalId")!="")Patch(id)["HrExternalId"]=null;
            if(Patch(id).Count!=0)steps.Add(CardStep(id,"Release",Patch(id)));
        }
        steps.Add(CardStep(primary,"Primary",Patch(primary)));
        foreach(var id in duplicates){
            var patch=Offboarding.Invalidate(cards[id],e.Flag,e.Reason,"Дубликат. Объединена с карточкой №"+primary+" ("+cls+")",Store.Settings().S("InactiveReasonSeparator"));
            patch["HrRobotExcluded"]=true;
            steps.Add(CardStep(id,"Archive",patch));
        }
        foreach(var path in steps.Where(w=>w.Patch.Count>0||w.Action=="Remove").Select(PathFor).Distinct())
            if(!await db.SupportsCondition(path))warnings.Add("Только ручная сверка: не подтверждён If-Match для "+path);
        var scope=new MergeScope(type,ids,primary,Store.Encode(e),expected.Order().ToArray(),initial.Order().ToArray(),expectedAttributes);
        var batch=new Batch("Consolidate",actor,cls,duplicates[0],primary,"",new(Merge:merge,Scope:scope),steps);
        return new(batch,choices.ToArray(),issues.ToArray(),warnings.ToArray());
    }
    Work CardStep(string id,string action,JsonObject patch){
        var change=Processing.Change(cards[id],patch);
        return change with{Row=change.Row with{Id=action},Action=action,
            Key=action=="Archive"?"":change.Key};
    }
    public static string PathFor(Work w)=>w.Action is "Move" or "Remove"?
        Cmdb.RelationPath(w.Row.Domain,w.Row.Id):Cmdb.CardPath(w.Row.ClassName,w.Row.CardId);
}
