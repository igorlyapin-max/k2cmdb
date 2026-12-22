using System.Text.Json.Nodes;

partial class Schema
{
    static void AddFields(string type,EntitySetup e,AttributeChoice[] selected,List<JsonObject> fields){
        var spec=Spec.Of(type);
        if(selected.Select(f=>f.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=selected.Length)
            throw new Fault(422,"Повтор атрибута "+e.ClassName);
        var create=selected.Where(f=>f.Create).ToList();
        if(e.Full)foreach(var (key,field) in spec.Fields)
            if(!create.Any(f=>f.Target==field.Target))create.Add(new(type,key,field.Target,true));
        foreach(var choice in create){
            var key=Cmdb.Safe(choice.Target);
            var field=spec.Fields[choice.Source];
            if(fields.Any(f=>key.Equals(f.S("name"),StringComparison.OrdinalIgnoreCase))||key is "Description" or "Code" or "Notes")
                throw new Fault(422,"Защищённый атрибут "+key);
            var definition=new JsonObject{["name"]=key,["description"]=field.Label,["type"]=field.Type,["mode"]="write",["active"]=true};
            if(field.Type=="string")definition["maxLength"]=512;
            fields.Add(definition);
        }
    }
    public static Profile Effective(Profile p,IEnumerable<AttributeChoice> fields){
        var rules=p.Rules.ToList();
        foreach(var f in fields.Where(x=>x.Type==p.Type)){
            var rule=rules.SingleOrDefault(r=>r.Target==Cmdb.Safe(f.Target));
            if(rule==null)rules.Add(new(f.Source,f.Target));
            else if(rule.Source!=f.Source)throw new Fault(422,"Измените существующее правило в маппинге: "+f.Target);
        }
        return p with{Rules=rules.ToArray()};
    }
    async Task CheckProfile(string type,EntitySetup e,Profile original,List<JsonObject> fields,AttributeChoice[] selected,List<SchemaStep> steps){
        var name=e.ClassName;
        var actual=classes.ContainsKey(name)?await db.Definitions("classes/"+name+"/attributes"):
            [new JsonObject{["name"]="Description",["active"]=true,["writable"]=true,["type"]="string"}];
        var available=actual.Where(a=>a.Yes("active")&&a.Yes("writable")&&!a.Yes("immutable")).ToDictionary(a=>a.S("name"));
        foreach(var f in fields)available.TryAdd(f.S("name"),f);
        var effective=Effective(original,selected);
        try{
            if(effective.Rules.Any(r=>r.Target==e.Flag||r.Target==e.Reason))throw new Fault(422,"Поле неактуальности защищено");
            effective.Validate(available);
            foreach(var rule in effective.Rules)
                steps.Add(new("mapping",name+"."+rule.Target,"ready",type+"."+rule.Source+" / "+rule.Mode));
        }catch(Fault ex){steps.Add(new("attribute",name,"conflict",ex.Message));}
        foreach(var a in actual.Where(a=>a.Yes("mandatory")&&a.Yes("writable")&&a.Yes("active"))){
            var target=a.S("name");
            if(target==e.Flag||target==e.Reason||target=="HrRobotExcluded")continue;
            if(!effective.Rules.Any(r=>r.Target==target&&r.Mode is not ("Ignore" or "ManualOnly")))
                steps.Add(new("attribute",name+"."+target,"warning","Нет правила автосоздания. Настройте маппинг или константу"));
        }
        if(effective.Rules.Length!=original.Rules.Length)
            steps.Add(new("profile",name,"update","Добавить правила: "+string.Join(", ",selected.Select(s=>s.Target))));
    }
    public static async Task<object> Audit(HttpContext ctx,Schema schema,Cmdb db,IServiceScopeFactory scopes){
        var rows=new List<SchemaStep>();
        try{
            await db.LoginSchema(ctx);
            await schema.Load();
            var config=schema.Config??SchemaConfig.Empty;
            foreach(var (type,spec) in Spec.All)
                if(!config.Entities.ContainsKey(type))rows.Add(new("class",spec.Label,"unused",type));
            if(config.Entities.Count>0){
                var plan=await schema.Build(new(config,[],[]));
                rows.AddRange(plan.Steps.Select(s=>s with{Data=null}));
                using var scope=scopes.CreateScope();
                var worker=scope.ServiceProvider.GetRequiredService<Cmdb>();
                try{
                    await worker.Login();
                    foreach(var (type,e) in config.Entities){
                        var name=e.ClassName;
                        if(!schema.classes.ContainsKey(name))continue;
                        var meta=await worker.Get("classes/"+name);
                        var allowed=meta.Yes("_can_read")&&meta.Yes("_can_update")&&(type!="Person"||meta.Yes("_can_create"));
                        rows.Add(new("access",name,allowed?"ready":"denied","Права робота на класс"));
                        var attrs=(await worker.List("classes/"+name+"/attributes")).ToDictionary(a=>a.S("name"));
                        var profile=schema.published.GetValueOrDefault(type)??Profile.Initial(type,e);
                        foreach(var attr in profile.Rules.Where(r=>r.Mode!="Ignore").Select(r=>r.Target)
                            .Concat(["HrExternalId","HrRobotExcluded",e.Flag,e.Reason]).Distinct())
                            if(!attrs.TryGetValue(attr,out var a)||!a.Yes("_can_read")||!a.Yes("_can_update"))
                                rows.Add(new("access",name+"."+attr,"denied","Права робота на поле"));
                    }
                }catch(Fault f){rows.Add(new("access","Робот","denied",f.Message));}
            }
        }catch(Fault f)when(f.Status is 401 or 403){rows.Add(new("access","Администратор","denied",f.Message));}
        return new{steps=rows.OrderBy(r=>r.State is "ready" or "unused")};
    }
}
