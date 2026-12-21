using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;

record LocalAccount(string Hash,string Role,bool Reset);
record LoginPolicy(string Provider,string[] Admin,string[] Editor,string[] Viewer)
{
    public static readonly string[] Providers=["Local","LDAP","SAML2","OIDC"];
    public static readonly string[] Roles=["admin","editor","viewer"];
    public static LoginPolicy Local=>new("Local",[],[],[]);
    public void Validate(){
        if(!Providers.Contains(Provider)||Admin==null||Editor==null||Viewer==null||
           Provider!="Local"&&!Admin.Any(g=>!string.IsNullOrWhiteSpace(g)))
            throw new Fault(422,"Выберите режим и укажите группу администраторов");
    }
    public string[] Match(IEnumerable<string> groups){
        var received=groups.Where(g=>!string.IsNullOrWhiteSpace(g)).Select(g=>g.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var roles=Roles.Where((_,i)=>new[]{Admin,Editor,Viewer}[i].Any(g=>!string.IsNullOrWhiteSpace(g)&&received.Contains(g.Trim()))).ToArray();
        if(roles.Length==0)throw new Fault(403,"Нет назначенной роли K2");
        return roles;
    }
}
record AuthState(LoginPolicy Policy,Dictionary<string,LocalAccount> Users);
record Account(string Login,string[] Roles,bool Reset=false)
{
    public bool Admin=>Roles.Contains("admin");
    public bool Editor=>Admin||Roles.Contains("editor");
}
record AdminSession(string Id,Account Account,long Generation);
record VerifiedLogin(string Owner,LoginPolicy Policy,Account Account);
record LoginFlow(string State,string Nonce,string Verifier,LoginPolicy Policy,AdminSession? Owner,long Generation);

class AdminAuth
{
    public const string Prefix="/cmdbuild/k2cmdb/";
    const string Cookie="K2Admin";
    readonly MemoryCache cache=new(new MemoryCacheOptions{SizeLimit=4096});
    readonly object gate=new();
    readonly PasswordHasher<string> hasher=new();
    readonly string file,bootstrap;
    readonly bool secure,forceLocal;
    readonly ILogger<AdminAuth> log;
    readonly Providers providers;
    volatile AuthState state;
    long generation;
    LoginPolicy Current=>forceLocal?LoginPolicy.Local:state.Policy;
    static string Key()=>WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    public static string Origin(IConfiguration config)=>config["PublicOrigin"]??"http://127.0.0.1:5102";
    public AdminAuth(IConfiguration config,IHostEnvironment env,Providers providers,ILogger<AdminAuth> log)
    {
        this.providers=providers;this.log=log;
        var origin=new Uri(Origin(config));
        secure=origin.Scheme=="https";
        if((!secure&&(!env.IsDevelopment()||!origin.IsLoopback))||origin.GetLeftPart(UriPartial.Authority)!=Origin(config))
            throw new InvalidOperationException("PublicOrigin must be an HTTPS origin (HTTP loopback only for Development)");
        forceLocal=config.GetValue<bool>("Auth:ForceLocal");
        var dir=Path.GetFullPath(config["Auth:StateDir"]??Path.Combine(env.ContentRootPath,"state"));
        var web=Path.GetFullPath(Path.Combine(env.ContentRootPath,"wwwroot"));
        if(!Path.GetRelativePath(web,dir).StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))
            throw new InvalidOperationException("Auth:StateDir must be outside wwwroot");
        if(OperatingSystem.IsWindows())Directory.CreateDirectory(dir);
        else Directory.CreateDirectory(dir,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        file=Path.Combine(dir,"auth.json");
        bootstrap=Path.Combine(dir,"bootstrap-admin-password.txt");
        if(File.Exists(file)){
            state=JsonSerializer.Deserialize<AuthState>(File.ReadAllText(file),JsonSerializerOptions.Web)
                ??throw new InvalidOperationException("Invalid auth state");
            Current.Validate();
        }else{
            var password=Key();
            SaveFile(bootstrap,password);
            state=new(LoginPolicy.Local,new(){["admin"]=new(hasher.HashPassword("admin",password),"admin",true)});
            SaveFile(file,JsonSerializer.Serialize(state,JsonSerializerOptions.Web));
        }
    }
    static void SaveFile(string path,string text){
        var tmp=path+"."+Key()+".tmp";
        var options=new FileStreamOptions{Access=FileAccess.Write,Mode=FileMode.CreateNew,Share=FileShare.None};
        if(!OperatingSystem.IsWindows())options.UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
        try{
            using(var writer=new StreamWriter(new FileStream(tmp,options)))writer.Write(text);
            File.Move(tmp,path,true);
        }finally{File.Delete(tmp);}
    }
    void Save(AuthState next){
        SaveFile(file,JsonSerializer.Serialize(next,JsonSerializerOptions.Web));
        state=next;
        Interlocked.Increment(ref generation);
        cache.Clear();
    }
    CookieOptions Options(TimeSpan ttl,bool flow=false)=>new(){
        HttpOnly=true,Secure=secure,Path=Prefix,MaxAge=ttl,
        SameSite=flow?(secure?SameSiteMode.None:SameSiteMode.Lax):SameSiteMode.Strict};
    T? Read<T>(string key)where T:class=>cache.Get<T>(key);
    void Store(string key,object value,TimeSpan ttl)=>cache.Set(key,value,new MemoryCacheEntryOptions{AbsoluteExpirationRelativeToNow=ttl,Size=1});
    AdminSession? Session(HttpContext ctx)=>Read<AdminSession>("session:"+ctx.Request.Cookies[Cookie]);
    public AdminSession Require(HttpContext ctx,bool admin=false,bool edit=false,bool allowReset=false){
        var session=Session(ctx)??throw new Fault(401,"Требуется вход в K2");
        if(session.Generation!=Interlocked.Read(ref generation))throw new Fault(401,"Войдите повторно");
        var a=session.Account;
        if(!allowReset&&a.Reset)throw new Fault(403,"Смените временный пароль");
        if(admin&&!a.Admin||edit&&!a.Editor)throw new Fault(403,"Недостаточно прав");
        return session;
    }
    void Logout(HttpContext ctx){
        cache.Remove("session:"+ctx.Request.Cookies[Cookie]);
        ctx.Response.Cookies.Delete(Cookie,Options(TimeSpan.Zero));
    }
    void SignIn(HttpContext ctx,Account account,long revision){
        lock(gate){
            if(revision!=generation)throw new Fault(409,"Способ входа изменился");
            Logout(ctx);
            var session=new AdminSession(Key(),account,revision);
            var ttl=TimeSpan.FromHours(8);
            Store("session:"+session.Id,session,ttl);
            ctx.Response.Cookies.Append(Cookie,session.Id,Options(ttl));
            log.LogInformation("Console login via {Provider}, role {Role}",Current.Provider,account.Roles[0]);
        }
    }
    async Task<Account> PasswordLogin(LoginPolicy policy,JsonObject q){
        var user=q.S("login").Trim();
        var password=q.S("password");
        if(user.Length is 0 or >256||password.Length is 0 or >1024)throw new Fault(401,"Проверьте логин и пароль");
        if(policy.Provider=="LDAP")return await providers.Ldap(policy,user,password);
        if(policy.Provider!="Local")throw new Fault(403,"Требуется вход через IdP");
        user=user.ToLowerInvariant();
        var users=state.Users;
        var found=users.TryGetValue(user,out var local);
        if(hasher.VerifyHashedPassword(user,(local??users["admin"]).Hash,password)==PasswordVerificationResult.Failed||!found)
            throw new Fault(401,"Проверьте логин и пароль");
        return new(user,[local!.Role],local.Reset);
    }
    void ChangePassword(HttpContext ctx,JsonObject q,bool own){
        lock(gate){
            var session=Require(ctx,admin:!own,allowReset:own);
            if(Current.Provider!="Local")throw new Fault(403,"Локальный вход отключён");
            var user=own?session.Account.Login:q.S("login").Trim().ToLowerInvariant();
            var users=new Dictionary<string,LocalAccount>(state.Users);
            var pass=q.S("newPassword");
            if(!Regex.IsMatch(user,@"^[a-z0-9._-]{1,64}$")||pass.Length is <12 or >256)
                throw new Fault(422,"Логин: латиница, цифры, точка, дефис или _. Пароль: 12–256 символов");
            var role=own?users[user].Role:q.S("role");
            if(!LoginPolicy.Roles.Contains(role)||user=="admin"&&role!="admin"||!own&&user==session.Account.Login)
                throw new Fault(422,"Нельзя изменить собственную роль или роль основного администратора");
            if(own&&(hasher.VerifyHashedPassword(user,users[user].Hash,q.S("password"))==PasswordVerificationResult.Failed||pass==q.S("password")))
                throw new Fault(422,"Проверьте текущий пароль и укажите новый");
            users[user]=new(hasher.HashPassword(user,pass),role,!own);
            Save(state with{Users=users});
            if(user=="admin")File.Delete(bootstrap);
            Logout(ctx);
        }
    }
    string Verify(AdminSession owner,LoginPolicy policy,Account account){
        lock(gate){
            if(!account.Admin||account.Reset)throw new Fault(403,"Подтвердите доступ администратора с постоянным паролем");
            if(owner.Generation!=generation||Read<AdminSession>("session:"+owner.Id)==null)throw new Fault(401,"Сессия завершена");
            var id=Key();
            Store("check:"+id,new VerifiedLogin(owner.Id,policy,account),TimeSpan.FromMinutes(10));
            return id;
        }
    }
    object Start(HttpContext ctx,LoginPolicy policy,AdminSession? owner,long revision){
        var flow=new LoginFlow(Key(),Key(),Key(),policy,owner,revision);
        var url=providers.Start(flow);
        var ttl=TimeSpan.FromMinutes(5);
        Store("flow:"+flow.State,flow,ttl);
        ctx.Response.Cookies.Append("K2Flow",flow.State,Options(ttl,true));
        return new{url};
    }
    async Task<IResult> Finish(HttpContext ctx,bool saml){
        var flowId=ctx.Request.Cookies["K2Flow"];
        LoginFlow? flow;
        lock(gate){
            flow=Read<LoginFlow>("flow:"+flowId);
            cache.Remove("flow:"+flowId);
        }
        ctx.Response.Cookies.Delete("K2Flow",Options(TimeSpan.Zero,true));
        if(flow==null||flow.Generation!=Interlocked.Read(ref generation)||flow.Policy.Provider!=(saml?"SAML2":"OIDC"))
            return Results.Redirect(Prefix+"?admin#auth-error");
        try{
            var a=saml?await providers.Saml(flow,ctx):await providers.Oidc(flow,ctx);
            if(flow.Owner!=null){
                var check=Verify(flow.Owner,flow.Policy,a);
                return Results.Redirect(Prefix+"?admin#checked="+check);
            }
            SignIn(ctx,a,flow.Generation);
            return Results.Redirect(Prefix+"?admin#signed-in");
        }catch(Exception e){
            log.LogWarning("External login rejected: {Type}",e.GetType().Name);
            return Results.Redirect(Prefix+"?admin#auth-error");
        }
    }
    public void Map(WebApplication app){
        var group=app.MapGroup("/api/v1/auth").RequireRateLimiting("auth");
        group.MapGet("/session",(HttpContext ctx)=>new{provider=Current.Provider,account=Session(ctx)?.Account});
        group.MapPost("/login",async(HttpContext ctx,JsonObject q)=>{
            var revision=Interlocked.Read(ref generation);
            var policy=Current;
            if(policy.Provider is "SAML2" or "OIDC")return Start(ctx,policy,null,revision);
            var account=await PasswordLogin(policy,q);
            SignIn(ctx,account,revision);
            return new{account};
        });
        group.MapPost("/logout",(HttpContext ctx)=>{Logout(ctx);return new{ok=true};});
        group.MapPost("/password",(HttpContext ctx,JsonObject q)=>{ChangePassword(ctx,q,true);return new{ok=true};});
        group.MapPost("/users",(HttpContext ctx,JsonObject q)=>{ChangePassword(ctx,q,false);return new{ok=true};});
        group.MapGet("/settings",(HttpContext ctx)=>{
            Require(ctx,admin:true);
            return new {policy=Current,forceLocal,providers=providers.Summary(),users=Current.Provider=="Local"?
                state.Users.Select(u=>new{login=u.Key,role=u.Value.Role,reset=u.Value.Reset}):[]};
        });
        group.MapPost("/check",async(HttpContext ctx,JsonObject q)=>{
            var owner=Require(ctx,admin:true);
            if(forceLocal)throw new Fault(409,"Активен принудительный локальный вход");
            var policy=q["policy"].Obj().Deserialize<LoginPolicy>(JsonSerializerOptions.Web)??throw new Fault(422,"Не задан режим");
            policy.Validate();
            if(policy.Provider is "SAML2" or "OIDC")return Start(ctx,policy,owner,owner.Generation);
            var account=await PasswordLogin(policy,q);
            return new{check=Verify(owner,policy,account),account};
        });
        group.MapPost("/apply",(HttpContext ctx,JsonObject q)=>{
            lock(gate){
                var owner=Require(ctx,admin:true);
                var entry=Read<VerifiedLogin>("check:"+q.S("check"));
                if(forceLocal||entry==null||entry.Owner!=owner.Id||
                    !JsonNode.DeepEquals(q["policy"],JsonSerializer.SerializeToNode(entry.Policy,JsonSerializerOptions.Web)))
                    throw new Fault(409,"Повторите проверку доступа для текущих настроек");
                Save(state with{Policy=entry.Policy});
                Logout(ctx);
                log.LogInformation("Console authentication changed to {Provider}",Current.Provider);
                return new{ok=true};
            }
        });
        group.MapPost("/checked",(HttpContext ctx,JsonObject q)=>{
            var owner=Require(ctx,admin:true);
            var entry=Read<VerifiedLogin>("check:"+q.S("check"));
            if(entry==null||entry.Owner!=owner.Id)throw new Fault(409,"Подтверждение недоступно");
            return new{account=entry.Account};
        });
        app.MapGet("/auth/oidc/callback",(Delegate)((HttpContext ctx)=>Finish(ctx,false))).RequireRateLimiting("auth");
        app.MapPost("/auth/saml2/acs",(Delegate)((HttpContext ctx)=>Finish(ctx,true))).RequireRateLimiting("auth");
        app.MapGet("/auth/saml2/metadata",()=>Results.Text(providers.Metadata(),"application/samlmetadata+xml"));
    }
}
