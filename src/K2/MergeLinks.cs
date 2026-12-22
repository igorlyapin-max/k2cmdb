using System.Text.Json.Nodes;

sealed partial class CardMerge
{
    readonly List<object> linkChoices=[];
    readonly List<string> initial=[];
    static string Fingerprint(string id,JsonObject row)=>string.Join("/",id,Edge(row),row.S("_id"),row.S("_beginDate"));
    sealed record Link(string Owner,string Domain,string Id,bool Direct,string OtherClass,string OtherId,
        string Version,JsonObject Attributes,JsonObject Data);
    static string Edge(string domain,bool direct,string cls,string id)=>string.Join(":",domain,direct?"direct":"inverse",cls,id);
    static string Edge(JsonObject row)=>Edge(row.S("_type"),row.S("_direction")=="direct",row.S("_destinationType"),row.S("_destinationId"));
    async Task Links(JsonObject input){
        var groups=new Dictionary<string,List<Link>>();
        var domains=new Dictionary<string,JsonObject>();
        var attrs=new Dictionary<string,JsonObject[]>();
        foreach(var owner in ids){
            var relations=await db.Relations(cls,owner);
            foreach(var field in (await Fields(cls)).Where(f=>f.Yes("active")&&f.S("type")=="reference")){
                var name=field.S("name");
                var target=cards[owner].S(name);
                if(!field.Yes("_can_read")||!cards[owner].ContainsKey(name)||target!=""&&!relations.Any(l=>
                    l.S("_type")==field.S("domain")&&l.S("_direction")==field.S("direction")&&l.S("_destinationId")==target))
                    issues.Add("Неполные данные ссылки №"+owner+"."+name);
            }
            foreach(var row in relations.OrderBy(r=>r.S("_id"))){
                initial.Add(Fingerprint(owner,row));
                var domain=Cmdb.Safe(row.S("_type"));
                var id=Cmdb.Id(row.S("_id"));
                var other=Cmdb.Id(row.S("_destinationId"));
                var otherClass=Cmdb.Safe(row.S("_destinationType"));
                if(ids.Contains(other)&&otherClass==cls){issues.Add("Возникнет ссылка на себя: "+domain+" №"+id);continue;}
                if(row.S("_sourceId")!=owner||row.S("_direction") is not ("direct" or "inverse"))throw Changed();
                var direct=row.S("_direction")=="direct";
                if(!domains.ContainsKey(domain)){
                    domains[domain]=await db.Get("domains/"+domain);
                    attrs[domain]=await db.List("domains/"+domain+"/attributes");
                }
                var data=await db.Get(Cmdb.RelationPath(domain,id));
                if(data.S("_beginDate")==""||data.S("_beginDate")!=row.S("_beginDate")||
                    data.S("_sourceId")!=(direct?owner:other)||data.S("_destinationId")!=(direct?other:owner))throw Changed();
                JsonObject values=[];
                foreach(var field in attrs[domain].Where(a=>a.Yes("active"))){
                    var key=Cmdb.Safe(field.S("name"));
                    if(!field.Yes("_can_read")||!data.ContainsKey(key)||!field.Yes("writable")&&data.S(key)!="")
                        issues.Add("Недоступный атрибут связи "+domain+"."+key);
                    if(field.Yes("writable"))values[key]=data[key]?.DeepClone();
                }
                var edge=Edge(row);
                expected.Add(edge);
                if(!groups.ContainsKey(edge))groups[edge]=[];
                groups[edge].Add(new(owner,domain,id,direct,otherClass,other,row.S("_beginDate"),values,row));
            }
        }
        var occupied=new HashSet<string>();
        foreach(var (edge,links) in groups.OrderBy(x=>x.Key)){
            var first=links.OrderByDescending(l=>l.Owner==primary).First();
            var d=domains[first.Domain];
            var cardinality=d.S("cardinality");
            if(!d.Yes("active")||cardinality is not ("N:N" or "N:1" or "1:N" or "1:1")){
                issues.Add("Не поддерживается домен "+first.Domain);continue;
            }
            var single=cardinality=="1:1"||cardinality==(first.Direct?"N:1":"1:N");
            if(single&&!occupied.Add(first.Domain+first.Direct))issues.Add("Нарушение кардинальности "+first.Domain);
            expectedAttributes[edge]=first.Attributes.Copy();
            if(links.Count==1&&first.Owner==primary)continue;
            if(links.Any(l=>!l.Data.Yes("_can_update"))){issues.Add("Недоступно изменение "+edge);continue;}
            if(cardinality!="N:N"){
                if(links.Any(l=>l.Attributes.Count>0)){issues.Add("Ссылка с атрибутами требует ручного переноса: "+edge);continue;}
                if(single){
                    var field=await Reference(cls,first.Domain,first.Direct);
                    if(field==null)continue;
                    var name=field.S("name");
                    foreach(var l in links.Where(l=>l.Owner!=primary)){
                        if(cards[l.Owner].S(name)!=l.OtherId||field.Yes("mandatory"))issues.Add("Невозможно освободить "+name);
                        Patch(l.Owner)[name]=null;
                    }
                    if(first.Owner!=primary){
                        if(cards[primary].S(name)!="")issues.Add("В основной карточке уже установлена ссылка "+name);
                        Patch(primary)[name]=long.Parse(first.OtherId);
                    }
                }else{
                    var field=await Reference(first.OtherClass,first.Domain,!first.Direct);
                    if(field==null)continue;
                    if(links.Count!=1){issues.Add("Неоднозначная ссылка "+edge);continue;}
                    var other=await db.Card(first.OtherClass,first.OtherId);
                    var name=field.S("name");
                    if(other.S(name)!=first.Owner||other.S("_type")!=first.OtherClass||!other.Yes("_can_update")||
                        other.Yes("HrRobotExcluded")||other.S("_beginDate")=="")issues.Add("Не разрешено изменение "+edge);
                    var work=Processing.Change(other,new(){[name]=long.Parse(primary)});
                    moves.Add(work with{Action="Reference",Row=work.Row with{Id=first.Id,Domain=first.Domain,Reference=name,LinkUpdated=first.Version}});
                }
                continue;
            }
            if(!d.Yes(first.Direct?"targetEditable":"sourceEditable"))issues.Add("Домен закрыт для изменения: "+edge);
            var chosen=first;
            if(links.Any(l=>!JsonNode.DeepEquals(first.Attributes,l.Attributes))){
                linkChoices.Add(new{edge,options=links.Select(l=>new{l.Id,l.Owner,l.Attributes})});
                var choice=links.SingleOrDefault(l=>l.Id==input["links"].S(edge));
                if(choice==null)issues.Add("Выберите атрибуты связи "+edge);
                else chosen=choice;
            }
            expectedAttributes[edge]=chosen.Attributes.Copy();
            var patch=chosen.Attributes.Copy();
            patch["_type"]=first.Domain;
            patch["_sourceType"]=first.Direct?cls:first.OtherClass;
            patch["_sourceId"]=long.Parse(first.Direct?primary:first.OtherId);
            patch["_destinationType"]=first.Direct?first.OtherClass:cls;
            patch["_destinationId"]=long.Parse(first.Direct?first.OtherId:primary);
            foreach(var l in links.OrderByDescending(l=>l==first)){
                var row=new ResourceRow(l.Id,cls,l.Owner,edge,l.Domain,l.Domain,"",cards[l.Owner].S("_beginDate"),l.Version,l.Direct,"");
                if(l==first){
                    if(l.Owner!=primary||chosen!=l)moves.Add(new(row,patch,l.Attributes,Action:"Move"));
                }else{
                    if(!l.Data.Yes("_can_delete"))issues.Add("Нельзя удалить повтор связи "+l.Domain+" №"+l.Id);
                    moves.Add(new(row,patch,l.Attributes,Action:"Remove"));
                }
            }
        }
    }
    async Task<JsonObject?> Reference(string name,string domain,bool direct){
        var fields=(await Fields(name)).Where(f=>f.S("domain")==domain&&f.S("type")=="reference"&&
            f.S("direction")==(direct?"direct":"inverse")).ToArray();
        if(fields.Length!=1||!fields[0].Yes("writable")||!fields[0].Yes("active")||fields[0].Yes("immutable")||
           !fields[0].Yes("_can_update")||!fields[0].Yes("_can_read")){
            issues.Add("Недоступный или неоднозначный reference "+name+" / "+domain);
            return null;
        }
        return fields[0];
    }
}
