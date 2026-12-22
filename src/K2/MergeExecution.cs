using System.Text.Json.Nodes;

sealed partial class CardMerge
{
    internal static bool Matches(JsonObject row,JsonObject patch)=>patch.All(p=>row.ContainsKey(p.Key)&&
        (JsonNode.DeepEquals(row[p.Key],p.Value)||row.S(p.Key)==(p.Value?.ToString()??"")));

    internal static async Task<JsonObject?> FindEndpoint(Cmdb db,Work work,string? exclude=null){
        var row=work.Row;
        var id=work.Patch.S(row.Direct?"_sourceId":"_destinationId");
        var candidates=(await db.Relations(row.ClassName,id)).Where(l=>Edge(l)==row.Name&&l.S("_id")!=exclude).ToArray();
        if(candidates.Length!=1)return null;
        return await db.Get(Cmdb.RelationPath(row.Domain,candidates[0].S("_id")));
    }
    internal static async Task<JsonObject?> Read(Cmdb db,Work work){
        try{return await db.Get(PathFor(work));}
        catch(Fault e)when(e.Status==404&&work.Action=="Remove"){return null;}
        catch(Fault e)when(e.Status==404&&work.Action=="Move"){
            return await FindEndpoint(db,work);
        }
    }
    static bool Done(Work work,JsonObject? actual)=>work.Action=="Remove"?actual==null:
        actual!=null&&Matches(actual,work.Patch)&&(work.Action is not ("Primary" or "Archive")||actual.S("HrExternalId")==
            (work.Patch.ContainsKey("HrExternalId")?work.Patch.S("HrExternalId"):work.Key));

    internal static async Task<bool> IsDone(Cmdb db,Work work){
        if(!Done(work,await Read(db,work)))return false;
        return work.Action!="Remove"||await FindEndpoint(db,work,work.Row.Id) is {} keeper&&Matches(keeper,work.Patch);
    }
    internal static async Task<string[]> Graph(Cmdb db,string cls,MergeScope scope){
        var actual=new List<string>();
        foreach(var id in scope.Ids)actual.AddRange((await db.Relations(cls,id)).Select(row=>Fingerprint(id,row)));
        return actual.Order().ToArray();
    }
    internal static async Task<MergeScope> Rebuild(Cmdb db,string cls,MergeScope scope,Work[] work,string[] graph){
        var fields=scope.Attributes??new();
        foreach(var id in scope.Ids){
            foreach(var link in await db.Relations(cls,id)){
                var edge=Edge(link);
                if(!scope.Expected.Contains(edge)||id!=scope.Primary&&!scope.Initial.Contains(Fingerprint(id,link)))
                    throw new Fault(409,"Вне исходного плана: "+edge);
                if(fields.ContainsKey(edge))continue;
                var patch=work.FirstOrDefault(w=>w.Action is "Move" or "Remove"&&w.Row.Name==edge)?.Patch;
                if(patch!=null){
                    fields[edge]=new(patch.Where(p=>!p.Key.StartsWith('_')).Select(p=>KeyValuePair.Create(p.Key,p.Value?.DeepClone())));
                }else{
                    var attrs=await db.List("domains/"+Cmdb.Safe(link.S("_type"))+"/attributes");
                    if(attrs.Any(a=>a.Yes("active"))&&!scope.Initial.Contains(Fingerprint(id,link)))
                        throw new Fault(409,"Нет подтверждения исходных атрибутов связи "+edge);
                    var actual=await db.Get(Cmdb.RelationPath(link.S("_type"),link.S("_id")));
                    var values=new JsonObject();
                    foreach(var a in attrs.Where(a=>a.Yes("active"))){
                        var name=Cmdb.Safe(a.S("name"));
                        if(!a.Yes("_can_read")||!actual.ContainsKey(name))throw Changed();
                        values[name]=actual[name]?.DeepClone();
                    }
                    fields[edge]=values;
                }
            }
        }
        if(scope.Expected.Any(e=>!fields.ContainsKey(e)))throw Changed();
        return scope with{Attributes=fields,Initial=graph};
    }
    internal static async Task VerifyGraph(Cmdb db,string cls,MergeScope scope){
        if(scope.Attributes==null)throw new Fault(409,"Перестройте план предыдущей версии");
        foreach(var card in scope.Ids){
            var links=await db.Relations(cls,card);
            if(card!=scope.Primary?links.Length!=0:!links.Select(Edge).Order().SequenceEqual(scope.Expected))
                throw new Fault(409,"Состав связей не подтверждён для карточки "+card);
            foreach(var link in links){
                if(!scope.Attributes.TryGetValue(Edge(link),out var fields))throw Changed();
                var actual=await db.Get(Cmdb.RelationPath(link.S("_type"),link.S("_id")));
                var direct=link.S("_direction")=="direct";
                if(actual.S("_beginDate")!=link.S("_beginDate")||!Matches(actual,fields)||
                    actual.S("_sourceId")!=(direct?card:link.S("_destinationId"))||
                    actual.S("_destinationId")!=(direct?link.S("_destinationId"):card)||
                    actual.S("_sourceType")!=(direct?cls:link.S("_destinationType"))||
                    actual.S("_destinationType")!=(direct?link.S("_destinationType"):cls))throw Changed();
            }
        }
    }
    public static async Task Execute(Cmdb db,Profiles profiles,JsonObject job,JobContext context){
        var store=db.StoreDb;
        var scope=context.Scope??throw Changed();
        if(scope.Attributes==null)throw new Fault(409,"Перестройте план предыдущей версии");
        var cls=job.S("people");
        if(Store.Encode((await profiles.Config()).Entities.GetValueOrDefault(scope.Type))!=scope.Mapping)throw Changed();
        var id=job.S("id");
        var items=store.Items(id);
        if(items.Length!=int.Parse(job.S("total")))throw Changed();
        store.Progress(id,"Running");
        var steps=items.Select(i=>(Item:i,Work:Store.Decode<Work>(i.S("snapshot")))).ToArray();
        if(steps.All(s=>s.Item.S("state")=="Pending")&&!context.Reviewed){
            if(!(await Graph(db,cls,scope)).SequenceEqual(scope.Initial))throw Changed();
            foreach(var (_,work) in steps){
                var actual=await Read(db,work);
                var relation=work.Action is "Move" or "Remove";
                if(relation&&Done(work,actual)&&await IsDone(db,work))continue;
                if(actual==null||actual.S("_beginDate")!=(relation?work.Row.LinkUpdated:work.Row.Updated)||
                    !actual.Yes("_can_update")||work.Action=="Remove"&&!actual.Yes("_can_delete"))throw Changed();
            }
        }
        // Refuse the entire plan before the first mutation on servers without conditional updates.
        foreach(var (_,work) in steps){
            if(await IsDone(db,work))continue;
            if(work.Action is "Move" or "Remove"&&await Read(db,work)==null)throw Changed();
            if(!await db.SupportsCondition(PathFor(work)))throw new Fault(409,"Нет защиты записи. Выполните план вручную и сверьте результат");
        }
        var versions=new Dictionary<string,string>();
        foreach(var (item,work) in steps){
            if(store.Job(id).S("state")=="Paused")return;
            var row=work.Row;
            var path=PathFor(work);
            var relation=work.Action is "Remove" or "Move";
            if(work.Action=="Archive")await VerifyGraph(db,cls,scope);
            var actual=await Read(db,work);
            if(context.Reviewed&&!Done(work,actual))throw Changed();
            var version=versions.GetValueOrDefault(path,relation?row.LinkUpdated:row.Updated);
            if(!Done(work,actual)){
                if(actual==null||relation&&actual.S("_id")!=row.Id||item.S("state")=="Completed"||actual.S("_beginDate")!=version||
                    work.Before!=null&&!Matches(actual,work.Before)||
                    !relation&&(actual.S("_type")!=row.ClassName||actual.S("HrExternalId")!=work.Key))throw Changed();
                if(work.Action=="Remove"){
                    var keeper=await FindEndpoint(db,work,row.Id);
                    if(keeper==null||!Matches(keeper,work.Patch))throw Changed();
                }
                store.Check();
                if(store.Exec("""
                    UPDATE OperationItems SET state='Applying',attempts=attempts+1 WHERE id=$0
                    AND EXISTS(SELECT 1 FROM OperationBatches WHERE id=$1 AND state='Running')
                    """,item.S("id"),id)!=1)return;
                await db.Conditional(path,version,work.Action=="Remove"?null:work.Patch);
                actual=await Read(db,work);
                if(!Done(work,actual))throw Changed();
            }
            if(!context.Reviewed&&item.S("state")=="Completed"&&actual.S("_beginDate")!=item.S("version")&&
               !steps.Any(x=>x.Work.Action=="Archive"&&row.CardId==x.Work.Row.CardId&&x.Item.S("state") is "Completed" or "Applying"))throw Changed();
            versions[path]=actual.S("_beginDate");
            store.Exec("UPDATE OperationItems SET state='Completed',error='',version=$1,confirmedId=$2 WHERE id=$0",
                item.S("id"),actual.S("_beginDate"),actual.S("_id"));
            store.Progress(id,"Running");
        }
        store.Progress(id,"Verifying");
        await VerifyGraph(db,cls,scope);
        foreach(var (_,work) in steps)
            if(!await IsDone(db,work))throw Changed();
        store.Finish(job,context);
    }
}
