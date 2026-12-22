using System.Text.Json.Nodes;

partial class Processing
{
    bool Expired(JsonObject job,DateOnly today)=>DateOnly.Parse(StoreDb.Subs()
        .Single(s=>s.S("CaseId")==job.S("caseId")).S("SubstitutionEndDate"))<today;

    public async Task CheckSubstitution(JsonObject person,IdentityGroup group,Snapshot hr,DateOnly today){
        var job=StoreDb.Query("""
            SELECT * FROM OperationBatches WHERE kind='Substitute' AND fromId=$0
              AND state IN ('RequiresReview','RetryPending','Ready','Running','Verifying')
            """,person.S("_id")).SingleOrDefault();
        if(job==null||!Expired(job,today)&&!hr.Active.Any(j=>group.Keys.Contains(j.Person)))return;
        var ctx=Store.Decode<JobContext>(job.S("context"));
        if(ctx.SourceKey!=person.S("HrExternalId"))throw Changed();
        await EndSubstitution(job,ctx,today);
    }

    // Only the original, durable selection participates. Never enumerate the substitute's
    // other assignments as a source of work for the return batch.
    public async Task EndSubstitution(JsonObject job,JobContext ctx,DateOnly today){
        var id=job.S("id");
        var cid=job.S("caseId");
        var from=job.S("toId");
        var to=job.S("fromId");
        var prior=StoreDb.Items(id);
        if(prior.Length!=int.Parse(job.S("total"))||job.S("kind")!="Substitute")throw Changed();
        var versions=ReferenceVersions(prior);
        var undo=new List<Work>();
        var skipped=new List<string>();
        foreach(var item in prior){
            var work=Store.Decode<Work>(item.S("snapshot"));
            var row=work.Row;
            var patch=work.Patch.Copy();
            patch[row.Reference!=""?row.Reference:row.Direct?"_destinationId":"_sourceId"]=long.Parse(to);
            try{
                var card=await db.Card(row.ClassName,row.CardId);
                var links=(await db.Relations(row.ClassName,row.CardId)).Where(l=>l.S("_type")==row.Domain).ToArray();
                var original=links.Where(l=>l.S("_destinationId")==to).ToArray();
                var current=links.Where(l=>l.S("_destinationId")==from).ToArray();
                if(original.Length==1&&current.Length==0&&original[0].S("_id")==row.Id&&
                   original[0].S("_beginDate")==row.LinkUpdated&&item.S("confirmedId")==""&&
                   (row.Reference==""||card.S(row.Reference)==to)){
                    skipped.Add(item.S("id"));
                    continue;
                }
                if(original.Length!=0||current.Length!=1)throw Changed();
                var link=current[0];
                var linkId=link.S("_id");
                if(item.S("confirmedId")!=""){
                    if(linkId!=item.S("confirmedId")||link.S("_beginDate")!=item.S("linkVersion")||
                       card.S("_beginDate")!=versions.GetValueOrDefault((row.ClassName,row.CardId),item.S("version")))throw Changed();
                }else if(item.S("state") is not ("Applying" or "Verifying")||item.S("attempts")=="0"||
                    row.Reference==""&&linkId!=row.Id)throw Changed();
                var found=(await resources.Rows(from,to,[linkId])).SingleOrDefault(r=>r.Id==linkId&&
                    r.ClassName==row.ClassName&&r.CardId==row.CardId&&r.Domain==row.Domain&&r.Reference==row.Reference&&r.Direct==row.Direct);
                if(found==null||found.Blocked!=""||found.LinkUpdated!=link.S("_beginDate")||found.Updated!=card.S("_beginDate"))throw Changed();
                var reverse=await resources.Prepare(found,from,to);
                if(!JsonNode.DeepEquals(reverse.Patch,patch))throw Changed();
                undo.Add(reverse);
            }catch(Fault e)when(e.Status is 403 or 404 or 409 or 422){
                undo.Add(new(row with{Blocked="Проверьте назначение вручную"},patch,Action:"ReviewReturn"));
            }
        }
        var next=StoreDb.Write(c=>{
            if(c.Query("SELECT 1 FROM SubstitutionCases WHERE CaseId=$0 AND JobId=$1 AND CaseStatus IN ('Active','Processing')",cid,id).Length!=1)
                throw Changed();
            if(job.S("state")!="Completed"){
                if(c.Exec("UPDATE OperationBatches SET state='Cancelled',updated=$1 WHERE id=$0 AND state=$2",id,Store.Now,job.S("state"))!=1)
                    throw Changed();
                foreach(var n in skipped)c.Exec("UPDATE OperationItems SET state='Skipped',error='' WHERE id=$0",n);
            }
            if(undo.Count==0){
                c.Exec("UPDATE SubstitutionCases SET CaseStatus='Closed',_beginDate=$1 WHERE CaseId=$0",cid,Store.Now);
                return "";
            }
            return Store.Insert(c,new("Return","robot",job.S("people"),from,to,cid,ctx,undo));
        });
        if(next!="")await Run(next,false,today);
    }
}
