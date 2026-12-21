using System.DirectoryServices.Protocols;
using System.Net;
using System.Text.RegularExpressions;

static class DirectoryMail
{
    public static async Task<Item> Enrich(Item person,Snapshot hr,System.Text.Json.Nodes.JsonObject settings,IConfiguration config,string[] keys)
    {
        var numbers=hr.Active.Where(j=>keys.Contains(j.Person)).Select(j=>hr.Get("Employee",j.Employee).Fields.S("EmployeeID")).ToHashSet();
        if(numbers.Count!=1||!Regex.IsMatch(numbers.Single(),"^[A-Za-z0-9_-]{1,64}$"))return person;
        string Required(string k)=>config["AD:"+k] is string value&&value!=""?value:throw new Fault(503,"Не настроен MS AD");
        var key=Cmdb.Safe(settings.S("MsAdEmployeeIdAttribute"));
        var mail=Cmdb.Safe(settings.S("MsAdEmailAttribute"));
        var password=await Secret.Resolve(config,Required("Password"));
        using var ldap=new LdapConnection(new LdapDirectoryIdentifier(Required("Host"),636),new NetworkCredential(Required("User"),password),AuthType.Basic);
        ldap.SessionOptions.ProtocolVersion=3;
        ldap.SessionOptions.SecureSocketLayer=true;
        ldap.SessionOptions.ReferralChasing=ReferralChasingOptions.None;
        ldap.Timeout=TimeSpan.FromSeconds(8);
        var query=new SearchRequest(Required("BaseDn"),"("+key+"="+numbers.Single()+")",SearchScope.Subtree,mail);
        var response=(SearchResponse)ldap.SendRequest(query);
        if(response.Entries.Count!=1)return person;
        var values=response.Entries[0].Attributes[mail];
        if(values?.Count!=1||!System.Net.Mail.MailAddress.TryCreate(values[0].ToString(),out var address))return person;
        var fields=person.Fields.Copy();
        fields["Email"]=address.Address;
        return person with{Fields=fields};
    }
}
