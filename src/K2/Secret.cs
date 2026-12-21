using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

static class Secret
{
    // Resolve lazily so a disabled connector never needs an application token.
    public static async Task<string> Resolve(IConfiguration config,string value)
    {
        if(!value.StartsWith("secret://",StringComparison.Ordinal))return value;
        var id=value[9..];
        string Required(string k)=>config["Secrets:"+k] is {Length:>0} v?v:throw new Fault(503,"Не настроен провайдер секрета");
        if(!Regex.IsMatch(id,"^[a-zA-Z0-9_-]+$")||Required("Provider")!="IndeedPamAapm"||
           !Uri.TryCreate(Required("IndeedPamAapm:BaseUrl"),UriKind.Absolute,out var root)||root.Scheme!="https")
            throw new Fault(503,"Неверная конфигурация AAPM");
        var query=QueryString.Create(new Dictionary<string,string?>{
            ["token"]=Required("IndeedPamAapm:Token"),["sapmaccountpath"]=Required($"References:{id}:AccountPath"),
            ["sapmaccountname"]=Required($"References:{id}:AccountName"),["responsetype"]="json"});
        using var http=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false}){Timeout=TimeSpan.FromSeconds(10)};
        using var response=await http.GetAsync(new Uri(root,"/sc_aapm_ui/rest/aapm/password"+query));
        if(response.IsSuccessStatusCode&&(await response.Content.ReadFromJsonAsync<JsonObject>()).S("password") is {Length:>0} result)return result;
        throw new Fault(503,"AAPM не вернул секрет");
    }
}
