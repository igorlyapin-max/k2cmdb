using System.Text.Json.Nodes;
using System.Text.Json;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

class Cmdb(IHttpClientFactory clients,IConfiguration config,Store store)
{
    public Store StoreDb=>store;
    public bool WorkerConfigured=>!string.IsNullOrWhiteSpace(config["CMDB:WorkerUser"])&&!string.IsNullOrWhiteSpace(config["CMDB:WorkerPassword"]);
    private string? session;
    private AuthenticationHeaderValue? credentials;
    public bool Admin {get;private set;}
    public string Role {get;private set;}="";
    public string Actor {get;private set;}="";
    public JsonObject Grants {get;private set;}=new();
    public string SessionKey=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(session!)));
    public async Task LoginSchema(HttpContext ctx){
        await Login(ctx);
        if(!Grants.Yes("admin_classes_modify"))throw new Fault(403,"Нужно право CMDBuild admin_classes_modify");
    }
    public async Task LoginConsole(HttpContext ctx)
    {
        var name=config["CMDB:AdminUser"];
        var secret=config["CMDB:AdminPassword"];
        if(string.IsNullOrWhiteSpace(name)&&string.IsNullOrWhiteSpace(secret)){
            if(string.IsNullOrEmpty(ctx.Request.Cookies["CMDBuild-Authorization"]))
                throw new Fault(401,"Для работы с данными войдите в CMDBuild или настройте подключение K2");
            await Login(ctx);
            RequireAdmin();
            return;
        }
        if(string.IsNullOrWhiteSpace(name)||string.IsNullOrWhiteSpace(secret))
            throw new Fault(503,"Не задано подключение админки к CMDBuild");
        credentials=new("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes(name+":"+await Secret.Resolve(config,secret))));
        Role=(await Request("sessions/current")).S("role");
        Admin=true;
    }
    public static string Safe(string name)=> !string.IsNullOrEmpty(name)&&Regex.IsMatch(name,@"\A[A-Za-z][A-Za-z0-9_]*\z") ? name : throw new Fault(400,"Недопустимое имя");
    public static string Id(string id)=>long.TryParse(id,out var v)&&v>0?v.ToString():throw new Fault(400,"Некорректный номер карточки");
    public async Task Login(HttpContext? ctx=null)
    {
        session=null;
        credentials=null;
        Admin=false;
        Role="";
        if(ctx!=null){
            session=ctx.Request.Cookies["CMDBuild-Authorization"];
            if(string.IsNullOrEmpty(session))throw new Fault(401,"Войдите в CMDBuild");
        }else{
            var name=config["CMDB:WorkerUser"];var secret=config["CMDB:WorkerPassword"];
            if(string.IsNullOrWhiteSpace(name)||string.IsNullOrWhiteSpace(secret))throw new Fault(503,"Не настроен робот");
            credentials=new("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes(name+":"+await Secret.Resolve(config,secret))));
        }
        var current=(await Request("sessions/current")).Obj();
        Grants=current["rolePrivileges"] as JsonObject??new();
        Role=current.S("role");
        Actor=current.S("username");
        Admin=current["rolePrivileges"].Yes("admin_classes_modify") || Allowed("Admins");
        if(!Admin&&!Allowed("Operators")&&ctx!=null)throw new Fault(403,"Нет доступа к кадровой интеграции");
    }
    bool Allowed(string key)=>Role!=""&&(config["Access:"+key]??"").Split(',',StringSplitOptions.TrimEntries).Contains(Role);
    public bool Visible(Item i){
        var restricted=config["Access:Companies:"+Role]?.Split(',',StringSplitOptions.TrimEntries);
        return Admin||restricted==null||i.Companies.Count>0&&i.Companies.IsSubsetOf(restricted);
    }
    public void RequireAdmin(){if(!Admin)throw new Fault(403,"Нужен администратор интеграции");}
    async Task<JsonNode?> Request(string path,string method="GET",object? body=null,bool schema=false,
        Action<string?>? tag=null,string? match=null)
    {
        var root=(config["CMDB:Url"]??"http://127.0.0.1:8090/cmdbuild").TrimEnd('/');
        using var req=new HttpRequestMessage(new(method),root+"/services/rest/v3/"+path);
        if(match!=null)req.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(match));
        if(session!=null)req.Headers.Add("CMDBuild-Authorization",session);
        else req.Headers.Authorization=credentials??throw new Fault(401,"Нет учётных данных");
        if(schema){
            if(session==null||!Grants.Yes("admin_classes_modify"))throw new Fault(403,"Нужна сессия администратора CMDBuild");
            req.Headers.Add("CMDBuild-View","admin");
        }
        if(body!=null)req.Content=body as HttpContent??JsonContent.Create(body);
        using var res=await clients.CreateClient("backend").SendAsync(req);
        tag?.Invoke(res.Headers.ETag is {IsWeak:false} etag && etag.Tag!="*"?etag.Tag:null);
        if((int)res.StatusCode==412)throw new Fault(409,"Версия изменилась во время записи");
        if(res.StatusCode==System.Net.HttpStatusCode.NoContent)return null;
        if(!res.IsSuccessStatusCode)throw new Fault((int)res.StatusCode,"CMDBuild отклонил запрос "+method+" "+path.Split('?')[0]);
        var json=await res.Content.ReadFromJsonAsync<JsonObject>();
        if(json==null||json.ContainsKey("success")&&!json.Yes("success"))throw new Fault(502,"Ошибка ответа CMDBuild");
        if(int.TryParse(json["meta"].S("total"),out var total)&&json["data"] is JsonArray a&&a.Count<total)
            throw new Fault(502,"Неполная выборка CMDBuild");
        return json["data"];
    }
    public async Task<JsonObject> Get(string path)=>(await Request(path)).Obj();
    public async Task<JsonObject[]> Definitions(string path,bool detailed=true)=>
        (await Request(path+"?limit=100000"+(detailed?"&detailed=true":""),schema:true)??throw new Fault(502,"Нет метаданных")).AsArray().Select(n=>n.Obj()).ToArray();
    public async Task<JsonObject> Definition(string path)=>(await Request(path,schema:true)).Obj();
    public Task<JsonNode?> Define(string path,object definition,bool update=false)=>
        Request(path,update?"PUT":"POST",definition,true);
    public async Task<JsonObject[]> List(string path)=>(await Request(path+"?limit=100000")??throw new Fault(502,"Нет данных")).AsArray().Select(n=>n.Obj()).ToArray();
    static string PathOf(string cls)=>"classes/"+Safe(cls)+"/cards";
    public Task<JsonObject[]> Cards(string cls)=>List(PathOf(cls));
    public async Task<JsonObject[]> Bindings(string cls,string[] ids)
    {
        if(ids.Length==0)return [];
        var filter=JsonSerializer.Serialize(new {attribute=new {simple=new {attribute="HrExternalId",@operator="in",value=ids}}});
        var query=Uri.EscapeDataString(filter);
        // Stay below the request-line limit even for long, escaped composite IDs.
        if(query.Length>6500&&ids.Length>1){
            int mid=ids.Length/2;
            return [..await Bindings(cls,ids[..mid]),..await Bindings(cls,ids[mid..])];
        }
        var data=await Request(PathOf(cls)+"?limit="+(ids.Length+1)+"&filter="+query);
        if(data is not JsonArray rows||rows.Any(r=>!ids.Contains(r.S("HrExternalId"))||r.S("_id")==""))
            throw new Fault(502,"Не удалось проверить привязки в CMDBuild");
        return rows.Select(r=>r.Obj()).ToArray();
    }
    public Task<JsonObject> Card(string cls,string id)=>Get(PathOf(cls)+"/"+Id(id));
    public static string CardPath(string cls,string id)=>PathOf(cls)+"/"+Id(id);
    public async Task<bool> SupportsCondition(string path){
        if(!config.GetValue<bool>("CMDB:VerifiedIfMatch"))return false;
        var supported=false;
        await Request(path,tag:t=>supported=t!=null);
        return supported;
    }
    public static string RelationPath(string domain,string id)=>"domains/"+Safe(domain)+"/relations/"+Id(id);
    public async Task<JsonObject> Conditional(string path,string version,JsonObject? patch){
        string? tag=null;
        var current=(await Request(path,tag:t=>tag=t)).Obj();
        if(version==""||version!=current.S("_beginDate"))throw new Fault(409,"Объект изменён");
        if(tag==null||!config.GetValue<bool>("CMDB:VerifiedIfMatch"))throw new Fault(409,"Не подтверждена защита If-Match. Требуется ручная сверка: "+path);
        var result=await Request(path,patch==null?"DELETE":"PUT",patch,match:tag);
        return result as JsonObject??new();
    }
    public async Task<JsonObject> Save(string cls,JsonObject fields,string id="") =>
        (await Request(PathOf(cls)+(id!=""?"/"+Id(id):""),id!=""?"PUT":"POST",fields)).Obj();
    public Task<JsonObject[]> Relations(string cls,string id)=>List(PathOf(cls)+"/"+Id(id)+"/relations");
    public Task<JsonNode?> UpdateRelation(string domain,string id,JsonObject fields)=>
        Request("domains/"+Safe(domain)+"/relations/"+Id(id),"PUT",fields);
    public Task<JsonNode?> Link(string domain,string src,string sid,string dst,string did,string id="")=>
        Request("domains/"+Safe(domain)+"/relations"+(id==""?"":"/"+Id(id)),id==""?"POST":"PUT",
          new {_type=domain,_sourceType=Safe(src),_sourceId=long.Parse(Id(sid)),_destinationType=Safe(dst),_destinationId=long.Parse(Id(did))});
    public static JsonObject Payload(JsonObject row)=>JsonNode.Parse(row.S("Payload")).Obj();
}
