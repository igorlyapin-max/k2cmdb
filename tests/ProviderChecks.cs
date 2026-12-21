using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using ITfoxtec.Identity.Saml2;
using ITfoxtec.Identity.Saml2.Schemas;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using Microsoft.IdentityModel.Tokens.Saml2;

static class ProviderChecks
{
    const string Issuer="https://identity.example.test",Origin="https://k2.example.test";
    const string Acs=Origin+AdminAuth.Prefix+"auth/saml2/acs",Sp=Origin+AdminAuth.Prefix+"auth/saml2/metadata";
    sealed class SyntheticIdp(RSA rsa):HttpMessageHandler,IHttpClientFactory
    {
        public HttpClient CreateClient(string name)=>new(this,false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken){
            var key=new RsaSecurityKey(rsa){KeyId="qa"};
            if(request.RequestUri?.AbsolutePath=="/keys"){
                var parameters=rsa.ExportParameters(false);
                return new(){Content=JsonContent.Create(new{keys=new[]{new{kty="RSA",kid="qa",use="sig",
                    n=Base64UrlEncoder.Encode(parameters.Modulus),e=Base64UrlEncoder.Encode(parameters.Exponent)}}})};
            }
            var fields=QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
            if(fields["code_verifier"]!="verifier"||fields["code"]!="example")throw new Exception("Unexpected token request");
            var jwt=new JwtSecurityToken(Issuer,"k2",[
                new("sub","employee"),new("nonce","nonce"),new("groups","operators"),new("groups","admins"),
                new("iat",DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(),ClaimValueTypes.Integer64)
            ],DateTime.UtcNow.AddSeconds(-5),DateTime.UtcNow.AddMinutes(5),new(key,SecurityAlgorithms.RsaSha256));
            return new(){Content=JsonContent.Create(new{id_token=new JwtSecurityTokenHandler().WriteToken(jwt)})};
        }
    }
    public static async Task Run(Action<bool,string> check){
        using var rsa=RSA.Create(2048);
        using var idp=new SyntheticIdp(rsa);
        var config=new ConfigurationManager{
            ["PublicOrigin"]=Origin,["Auth:OIDC:Issuer"]=Issuer,["Auth:OIDC:ClientId"]="k2",
            ["Auth:OIDC:AuthorizationUrl"]=Issuer+"/login",["Auth:OIDC:TokenUrl"]=Issuer+"/token",
            ["Auth:OIDC:JwksUrl"]=Issuer+"/keys",["Auth:SAML2:EntityId"]=Issuer,["Auth:SAML2:SsoUrl"]=Issuer+"/sso"
        };
        var svc=new Providers(config,idp,NullLogger<Providers>.Instance);
        var flow=new LoginFlow("state","nonce","verifier",new("OIDC",["admins"],[],[]),null,0);
        var query=QueryHelpers.ParseQuery(new Uri(svc.Start(flow)).Query);
        check(query["code_challenge_method"]=="S256"&&query["state"]=="state","OIDC authorization request");
        var ctx=new DefaultHttpContext();
        ctx.Request.QueryString=new QueryString("?state=state&code=example");
        check((await svc.Oidc(flow,ctx)) is {Admin:true, Login:"employee"},"OIDC signed ID token and group mapping");
        var req=new CertificateRequest("CN=qa",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var cert=req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(1));
        var pem=Path.GetTempFileName();
        try{
            File.WriteAllText(pem,cert.ExportCertificatePem());
            config["Auth:SAML2:CertificatePath"]=pem;
            flow=flow with{Policy=flow.Policy with{Provider="SAML2"}};
            var redirect=QueryHelpers.ParseQuery(new Uri(svc.Start(flow)).Query);
            check(redirect.ContainsKey("SAMLRequest")&&redirect.ContainsKey("RelayState"),"SAML redirect request");
            var response=new Saml2AuthnResponse(new Saml2Configuration{Issuer=Issuer,SigningCertificate=cert}){
                Destination=new Uri(Acs),InResponseToAsString="_nonce",Status=Saml2StatusCodes.Success,
                NameId=new Saml2NameIdentifier("employee"),ClaimsIdentity=new ClaimsIdentity([new Claim("groups","admins")])};
            response.CreateSecurityToken(Sp);
            var binding=new Saml2PostBinding();
            binding.Bind(response);
            var token=Regex.Match(binding.PostContent,"name=\"SAMLResponse\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
            check(token.Length>0,"SAML response generated");
            ctx=new DefaultHttpContext();
            ctx.Request.Method="POST";
            ctx.Request.Form=new FormCollection(new(){["SAMLResponse"]=System.Net.WebUtility.HtmlDecode(token),["RelayState"]=redirect["RelayState"]});
            check((await svc.Saml(flow,ctx)) is {Admin:true,Login:"employee"},"SAML signed login and group mapping");
        }finally{File.Delete(pem);}
    }
}
