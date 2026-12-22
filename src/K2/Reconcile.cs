using System.Text.Json.Nodes;

// A resolution never performs CMDB writes. Re-read under the same admin session
// and schedule only the previously approved changes the operator has reviewed.
static class Reconcile
{
    record Ticket(string Actor,string State);
    public static async Task<IResult> Handle(string id,JsonObject q,Store store,Cmdb db,HttpContext ctx,AdminAuth auth,WidgetTickets tickets){
        var actor=auth.Require(ctx,admin:true).Account.Login;
        await db.LoginSchema(ctx);
        bool replan=ctx.Request.Path.Value!.EndsWith("/replan",StringComparison.OrdinalIgnoreCase);
        if(!await Robot.Gate.WaitAsync(0))throw new Fault(409,"Выполняется обработка");
        try{
            var job=store.Job(id);
            if(job.S("state") is not ("RequiresReview" or "Paused" or "RetryPending"))throw new Fault(409,"Сначала приостановите задание");
            var context=Store.Decode<JobContext>(job.S("context"));
            var kind=job.S("kind");
            var from=job.S("fromId");var to=job.S("toId");
            var people=job.S("people");
            var source=await db.Card(people,from);
            var target=to==""?null:await db.Card(people,to);
            var items=store.Items(id);
            if(items.Length!=int.Parse(job.S("total")))throw new Fault(409,"Неполный план");
            var rows=new List<object>();
            var updates=new List<(string Id,Work Work)>();
            var complete=true;
            var cancel=kind is "Manual" or "Consolidate" or "Merge" or "Mark" or "Transfer" or "Invalidate" or "Substitute";
            var canReplan=true;
            var graph=Array.Empty<string>();
            if(kind=="Consolidate"&&context.Scope is {} scope){
                graph=await CardMerge.Graph(db,people,scope);
                cancel&=graph.SequenceEqual(scope.Initial);
                if(replan)context=context with{Scope=await CardMerge.Rebuild(db,people,scope,
                    items.Select(i=>Store.Decode<Work>(i.S("snapshot"))).ToArray(),graph)};
            }
            foreach(var item in items){
                var work=Store.Decode<Work>(item.S("snapshot"));
                var row=work.Row;
                var actual=await db.Card(row.ClassName,row.CardId);
                var version=actual.S("_beginDate");
                var current=new JsonObject();
                var linkVersion="";
                var relationId="";
                var before=work.Before?.Copy()??new();
                bool done,untouched;
                var updated=work with{Row=row with{Updated=version}};
                if(kind=="Consolidate"){
                    done=await CardMerge.IsDone(db,work);
                    if(work.Action is "Move" or "Remove"){
                        var link=await CardMerge.Read(db,work);
                        untouched=link!=null&&link.S("_id")==row.Id&&link.S("_beginDate")==row.LinkUpdated;
                        if(work.Action=="Remove"&&link==null)link=await CardMerge.FindEndpoint(db,work,row.Id);
                        actual=link??new();
                        linkVersion=actual.S("_beginDate");
                        relationId=actual.S("_id");
                    }else{
                        untouched=work.Before!=null&&CardMerge.Matches(actual,work.Before)&&
                            (work.Action=="Archive"||actual.S("HrExternalId")==work.Key);
                    }
                }else if(row.Domain!=""){
                    var links=(await db.Relations(row.ClassName,row.CardId)).Where(l=>l.S("_type")==row.Domain).ToArray();
                    current["owners"]=string.Join(", ",links.Select(x=>x.S("_destinationId")));
                    var old=links.Where(l=>l.S("_destinationId")==from).ToArray();
                    var moved=links.Where(l=>l.S("_destinationId")==to).ToArray();
                    var link=old.Length==1?old[0]:moved.Length==1?moved[0]:null;
                    linkVersion=link.S("_beginDate");
                    relationId=link.S("_id");
                    if(row.Reference==""&&link!=null)actual=await db.Get(Cmdb.RelationPath(row.Domain,relationId));
                    before=work.Patch.Copy();
                    before[row.Reference!=""?row.Reference:row.Direct?"_destinationId":"_sourceId"]=long.Parse(from);
                    var direction=link.S("_direction")== (row.Direct?"direct":"inverse");
                    done=old.Length==0&&moved.Length==1&&direction&&CardMerge.Matches(actual,work.Patch);
                    untouched=old.Length==1&&moved.Length==0&&direction&&relationId==row.Id&&
                        linkVersion==row.LinkUpdated&&CardMerge.Matches(actual,before);
                    if(done&&work.Action=="ReviewReturn")updated=updated with{Row=updated.Row with{Blocked=""}};
                }else{
                    done=CardMerge.Matches(actual,work.Patch);
                    untouched=work.Before!=null&&CardMerge.Matches(actual,work.Before)&&actual.S("HrExternalId")==work.Key;
                }
                var noop=work.Patch.Count==0&&work.Action!="Remove";
                cancel&=untouched&&(!done||noop)&&item.S("attempts")=="0";
                if(!done&&(!untouched||item.S("confirmedId")!=""||row.Blocked!=""))canReplan=false;
                if(replan&&(!done||kind=="Consolidate"&&item.S("state")=="Pending")||done&&work.Action=="ReviewReturn")
                    updates.Add((item.S("id"),updated));
                foreach(var field in work.Patch)current[field.Key]=actual[field.Key]?.DeepClone();
                complete&=done;
                rows.Add(new{row.Name,row.ClassName,row.CardId,row.Domain,work.Action,before,current,expected=work.Patch,
                    originalId=row.Id,relationId,linkVersion,version,done,untouched});
            }
            var problem="";
            if(complete&&context.Scope is {} final){
                try{await CardMerge.VerifyGraph(db,people,final);}
                catch(Fault e)when(e.Status==409){complete=false;problem=e.Message;}
            }
            var state=Store.Encode(new{id,replan,rows,graph,context,complete,cancel,canReplan,source=source.S("_beginDate"),
                target=target.S("_beginDate"),updated=job.S("updated"),status=job.S("state")});
            if(q.S("action")=="")return Results.Json(new{rows,complete,cancel,canReplan,problem,token=tickets.Issue(db,new Ticket(actor,state))});
            var ticket=tickets.Take<Ticket>(db,q.S("token"));
            if(ticket.Actor!=actor||ticket.State!=state||!q.Yes("confirm"))throw new Fault(409,"Повторите сверку");
            if(q.S("action")=="close"&&cancel&&!replan){
                store.Write(c=>{
                    if(c.Exec("UPDATE OperationBatches SET state='Cancelled',error=$1,updated=$2 WHERE id=$0 AND state=$3",
                        id,"Сверено вручную: "+actor,Store.Now,job.S("state"))!=1)throw new Fault(409,"Состояние изменилось");
                    if(kind=="Mark")c.Exec("UPDATE OffboardingCases SET CaseStatus='Cancelled' WHERE MarkId=$0",id);
                    if(kind is "Transfer" or "Invalidate")
                        c.Exec("UPDATE OffboardingCases SET CaseStatus='Waiting',Review=NULL,JobId=NULL,Successor=NULL,DecisionAt=NULL,_beginDate=$1 WHERE JobId=$0",id,Store.Now);
                    if(kind=="Substitute")c.Exec("UPDATE SubstitutionCases SET CaseStatus='Cancelled',_beginDate=$1 WHERE JobId=$0",id,Store.Now);
                    return 0;
                });
            }else if(q.S("action")==(replan?"apply":"continue")&&(!replan||canReplan)){
                if(kind=="Manual"){
                    if(target.Yes("HrRobotExcluded"))throw new Fault(409,"Получатель исключён");
                    if(replan||complete)context=context with{FromVersion=source.S("_beginDate"),ToVersion=target.S("_beginDate")};
                }
                if(kind=="Consolidate")context=context with{Reviewed=complete};
                store.Write(c=>{
                    if(c.Exec("UPDATE OperationBatches SET state='Ready',context=$1,nextRetry=0,updated=$2 WHERE id=$0 AND state=$3",
                        id,Store.Encode(context),Store.Now,job.S("state"))!=1)throw new Fault(409,"Состояние изменилось");
                    foreach(var (item,work) in updates)c.Exec("UPDATE OperationItems SET snapshot=$1 WHERE id=$0",item,Store.Encode(work));
                    return 0;
                });
            }else throw new Fault(409,"Требуется подтвердить фактический результат");
            return Results.Json(new{id});
        }finally{Robot.Gate.Release();}
    }
}
