using System.DirectoryServices.Protocols;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ITfoxtec.Identity.Saml2;
using ITfoxtec.Identity.Saml2.Schemas;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.Tokens;

class Providers(IConfiguration config,IHttpClientFactory factory,ILogger<Providers> log)
{
    string Base=>AdminAuth.Origin(config)+AdminAuth.Prefix;
    string Acs=>Base+"auth/saml2/acs";
    string Sp=>config["Auth:SAML2:SpEntityId"]??Base+"auth/saml2/metadata";
    string Callback=>Base+"auth/oidc/callback";
    string Required(string key)=>config["Auth:"+key] is {Length:>0} v?v:throw new Fault(503,"Не задано Auth:"+key);
    string Endpoint(string key){
        var url=Required(key);
        if(!Uri.TryCreate(url,UriKind.Absolute,out var uri)||uri.Scheme!="https"||uri.UserInfo!=""||uri.Fragment!="")
            throw new Fault(503,"Проверьте HTTPS-адрес Auth:"+key);
        return url;
    }
    public object Summary()=>new{
        ldap=config["Auth:LDAP:Host"],oidc=config["Auth:OIDC:Issuer"],saml2=config["Auth:SAML2:EntityId"],
        callback=Callback,acs=Acs,sp=Sp
    };

    public async Task<Account> Ldap(LoginPolicy policy,string login,string password){
        if(!Regex.IsMatch(login,@"\A[a-zA-Z0-9._@-]{1,128}\z")||string.IsNullOrWhiteSpace(password))
            throw new Fault(401,"Проверьте логин и пароль");
        string host=Required("LDAP:Host"),baseDn=Required("LDAP:BaseDn");
        var key=Cmdb.Safe(config["Auth:LDAP:LoginAttribute"]??"sAMAccountName");
        var groups=Cmdb.Safe(config["Auth:LDAP:GroupsAttribute"]??"memberOf");
        var port=config.GetValue("Auth:LDAP:Port",636);
        bool startTls=config.GetValue<bool>("Auth:LDAP:StartTls");
        LdapConnection Connect(){
            var client=new LdapConnection(new LdapDirectoryIdentifier(host,port),null,AuthType.Basic);
            client.SessionOptions.ProtocolVersion=3;
            client.SessionOptions.ReferralChasing=ReferralChasingOptions.None;
            client.Timeout=TimeSpan.FromSeconds(10);
            if(startTls)client.SessionOptions.StartTransportLayerSecurity(null);
            else client.SessionOptions.SecureSocketLayer=true;
            return client;
        }
        try{
            using var search=Connect();
            search.Bind(new(Required("LDAP:BindDn"),await Secret.Resolve(config,Required("LDAP:BindPassword"))));
            var query=new SearchRequest(baseDn,"("+key+"="+login+")",SearchScope.Subtree,groups){SizeLimit=2};
            var result=(SearchResponse)search.SendRequest(query);
            if(result.Entries.Count!=1)throw new Fault(401,"Проверьте логин и пароль");
            var row=result.Entries[0];
            using var user=Connect();
            user.Bind(new(row.DistinguishedName,password));
            var values=row.Attributes[groups]?.GetValues(typeof(string)).Cast<string>()??[];
            return new(login,policy.Match(values));
        }catch(LdapException ex)when(ex.ErrorCode==49){throw new Fault(401,"Проверьте логин и пароль");}
        catch(Exception ex)when(ex is LdapException or DirectoryOperationException){
            log.LogWarning("LDAP request failed: {Type}",ex.GetType().Name);
            throw new Fault(503,"Каталог LDAP недоступен");
        }
    }

    public string Start(LoginFlow flow){
        if(flow.Policy.Provider=="SAML2"){
            if(!Acs.StartsWith("https://"))throw new Fault(503,"Для SAML требуется внешний HTTPS-адрес");
            var request=new Saml2AuthnRequest(SamlConfig()){
                AssertionConsumerServiceUrl=new Uri(Acs),IdAsString="_"+flow.Nonce};
            var binding=new Saml2RedirectBinding{RelayState=flow.State};
            binding.Bind(request);
            return binding.RedirectLocation.AbsoluteUri;
        }
        var scopes=config["Auth:OIDC:Scopes"]??"openid profile";
        if(!scopes.Split(' ').Contains("openid"))throw new Fault(422,"Для OIDC требуется openid");
        Endpoint("OIDC:Issuer");Endpoint("OIDC:TokenUrl");Endpoint("OIDC:JwksUrl");
        return QueryHelpers.AddQueryString(Endpoint("OIDC:AuthorizationUrl"),new Dictionary<string,string?>{
            ["response_type"]="code",["client_id"]=Required("OIDC:ClientId"),["redirect_uri"]=Callback,
            ["scope"]=scopes,["state"]=flow.State,["nonce"]=flow.Nonce,["code_challenge_method"]="S256",
            ["code_challenge"]=WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(flow.Verifier)))});
    }
    public async Task<Account> Oidc(LoginFlow flow,HttpContext ctx){
        var q=ctx.Request.Query;
        if(q["state"]!=flow.State||q["code"].Count!=1||q.ContainsKey("error"))throw new Fault(401,"Ошибка ответа OIDC");
        string clientId=Required("OIDC:ClientId");
        var data=new Dictionary<string,string>{{"grant_type","authorization_code"},{"client_id",clientId},{"redirect_uri",Callback},
            {"code_verifier",flow.Verifier},{"code",q["code"].ToString()}};
        if(config["Auth:OIDC:ClientSecret"] is {Length:>0} secret)data.Add("client_secret",await Secret.Resolve(config,secret));
        using var client=factory.CreateClient("backend");
        using var token=await client.PostAsync(Endpoint("OIDC:TokenUrl"),new FormUrlEncodedContent(data));
        token.EnsureSuccessStatusCode();
        var tokens=(await token.Content.ReadFromJsonAsync<JsonObject>()).Obj();
        var keys=new JsonWebKeySet(await client.GetStringAsync(Endpoint("OIDC:JwksUrl")));
        var handler=new JwtSecurityTokenHandler{MapInboundClaims=false};
        var validation=new TokenValidationParameters{
            ValidIssuer=Endpoint("OIDC:Issuer"),ValidAudience=clientId,IgnoreTrailingSlashWhenValidatingAudience=false,
            RequireSignedTokens=true,IssuerSigningKeys=keys.GetSigningKeys(),ValidateIssuerSigningKey=true,
            ValidateAudience=true,ValidateIssuer=true,ValidateLifetime=true,RequireExpirationTime=true,
            ValidAlgorithms=["RS256","RS384","RS512","PS256","PS384","PS512","ES256","ES384","ES512"],
            ClockSkew=TimeSpan.FromSeconds(60)};
        handler.ValidateToken(tokens.S("id_token"),validation,out var verified);
        var jwt=(JwtSecurityToken)verified;
        var claims=JsonNode.Parse(jwt.Payload.SerializeToJson()).Obj();
        if(claims.S("nonce")!=flow.Nonce||string.IsNullOrWhiteSpace(jwt.Subject)||
            !long.TryParse(claims.S("iat"),out var issued)||issued>DateTimeOffset.UtcNow.ToUnixTimeSeconds()+60||
            (jwt.Audiences.Count()>1||claims.ContainsKey("azp"))&&claims.S("azp")!=clientId)
            throw new Fault(401,"Ошибка проверки OIDC");
        var source=config["Auth:OIDC:GroupsSource"]??"idToken";
        if(source=="userInfo"){
            using var req=new HttpRequestMessage(HttpMethod.Get,Endpoint("OIDC:UserInfoUrl"));
            req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",tokens.S("access_token"));
            using var res=await client.SendAsync(req);
            res.EnsureSuccessStatusCode();
            claims=(await res.Content.ReadFromJsonAsync<JsonObject>()).Obj();
            if(claims.S("sub")!=jwt.Subject)throw new Fault(401,"Ошибка проверки UserInfo");
        }else if(source!="idToken")throw new Fault(422,"Неизвестный источник групп");
        var attr=claims[config["Auth:OIDC:GroupsClaim"]??"groups"];
        var groups=attr is JsonArray array?array.Select(x=>x!.GetValue<string>()):new[]{attr?.GetValue<string>()??""};
        return new(jwt.Subject,flow.Policy.Match(groups));
    }
    // The IdP signing certificate is provisioned out of band and may be self-signed.
    sealed class IdpCertificate(X509Certificate2 trusted):System.IdentityModel.Selectors.X509CertificateValidator
    {
        public override void Validate(X509Certificate2 certificate){
            var now=DateTime.UtcNow;
            if(!certificate.RawData.AsSpan().SequenceEqual(trusted.RawData)||
               trusted.NotBefore.ToUniversalTime()>now||trusted.NotAfter.ToUniversalTime()<=now)
                throw new SecurityTokenValidationException("Invalid IdP certificate");
        }
    }
    Saml2Configuration SamlConfig(){
        var cfg=new Saml2Configuration{Issuer=Sp,AllowedIssuer=Required("SAML2:EntityId"),
            SingleSignOnDestination=new Uri(Endpoint("SAML2:SsoUrl"))};
        cfg.AllowedAudienceUris.Add(Sp);
        var cert=X509Certificate2.CreateFromPem(File.ReadAllText(Required("SAML2:CertificatePath")));
        cfg.SignatureValidationCertificates.Add(cert);
        cfg.CertificateValidationMode=System.ServiceModel.Security.X509CertificateValidationMode.Custom;
        cfg.CustomCertificateValidator=new IdpCertificate(cert);
        return cfg;
    }
    public string Metadata(){
        XNamespace md="urn:oasis:names:tc:SAML:2.0:metadata";
        return new XElement(md+"EntityDescriptor",new XAttribute("entityID",Sp),
            new XElement(md+"SPSSODescriptor",new XAttribute("protocolSupportEnumeration","urn:oasis:names:tc:SAML:2.0:protocol"),
                new XAttribute("WantAssertionsSigned",true),new XElement(md+"AssertionConsumerService",
                    new XAttribute("Binding","urn:oasis:names:tc:SAML:2.0:bindings:HTTP-POST"),new XAttribute("index",0),
                    new XAttribute("Location",Acs)))).ToString();
    }
    public async Task<Account> Saml(LoginFlow flow,HttpContext ctx){
        var form=await ctx.Request.ReadFormAsync();
        if(form["SAMLResponse"].Count!=1||form["RelayState"]!=flow.State)throw new Fault(401,"Неверный ответ SAML");
        var binding=new Saml2PostBinding();
        var request=new ITfoxtec.Identity.Saml2.Http.HttpRequest{
            Method="POST",Binding=binding,Form=new System.Collections.Specialized.NameValueCollection{
                {"SAMLResponse",form["SAMLResponse"].ToString()},{"RelayState",flow.State}}};
        var response=new Saml2AuthnResponse(SamlConfig());
        binding.Unbind(request,response);
        var assertion=response.Saml2SecurityToken.Assertion;
        var expected="_"+flow.Nonce;
        if(response.Status!=Saml2StatusCodes.Success||response.Destination?.AbsoluteUri!=Acs||
            response.InResponseToAsString!=expected||assertion.Issuer.Value!=Required("SAML2:EntityId")||
            !assertion.Subject.SubjectConfirmations.Any(c=>c.Method.AbsoluteUri=="urn:oasis:names:tc:SAML:2.0:cm:bearer"&&
                c.SubjectConfirmationData?.InResponseTo?.Value==expected&&c.SubjectConfirmationData.Recipient?.AbsoluteUri==Acs&&
                c.SubjectConfirmationData.NotOnOrAfter>DateTime.UtcNow))
            throw new Fault(401,"Ошибка проверки SAML");
        var login=assertion.Subject.NameId?.Value;
        if(string.IsNullOrWhiteSpace(login))throw new Fault(401,"Нет NameID");
        var groupAttr=config["Auth:SAML2:GroupsAttribute"]??"groups";
        return new(login,flow.Policy.Match(response.ClaimsIdentity.Claims.Where(c=>c.Type==groupAttr).Select(c=>c.Value)));
    }
}
