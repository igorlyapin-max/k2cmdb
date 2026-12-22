using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

record MappingState(SchemaConfig? Config,Dictionary<string,Profile> Profiles,string Revision);

sealed partial class Store
{
    public const string MappingSql="""
        CREATE TABLE IF NOT EXISTS MappingSchema(
            Id INTEGER PRIMARY KEY CHECK(Id=1), Version INTEGER NOT NULL, Revision TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS EntityMappings(
            EntityType TEXT PRIMARY KEY NOT NULL, ClassName TEXT NOT NULL COLLATE NOCASE UNIQUE,
            Label TEXT NOT NULL, Flag TEXT NOT NULL, Reason TEXT NOT NULL, FullProfile INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS BusinessMappings(
            ClassName TEXT PRIMARY KEY NOT NULL COLLATE NOCASE, Flag TEXT NOT NULL, Reason TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS MappingVersions(
            EntityType TEXT NOT NULL, Version INTEGER NOT NULL CHECK(Version>=0), ClassName TEXT NOT NULL,
            IsCurrent INTEGER NOT NULL CHECK(IsCurrent IN (0,1)), PRIMARY KEY(EntityType,Version)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS CurrentMapping ON MappingVersions(EntityType) WHERE IsCurrent=1;
        CREATE TABLE IF NOT EXISTS AttributeMappings(
            EntityType TEXT NOT NULL, Version INTEGER NOT NULL, Ordinal INTEGER NOT NULL,
            Source TEXT NOT NULL, Target TEXT NOT NULL, Mode TEXT NOT NULL, Transform TEXT NOT NULL,
            Argument TEXT NOT NULL, ClearValue INTEGER NOT NULL,
            PRIMARY KEY(EntityType,Version,Ordinal), UNIQUE(EntityType,Version,Target),
            FOREIGN KEY(EntityType,Version) REFERENCES MappingVersions(EntityType,Version) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS RelationMappings(
            EntityType TEXT NOT NULL, Version INTEGER NOT NULL, TargetType TEXT NOT NULL, DomainName TEXT NOT NULL,
            PRIMARY KEY(EntityType,Version,TargetType),
            FOREIGN KEY(EntityType,Version) REFERENCES MappingVersions(EntityType,Version) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS SchemaDeployments(
            Id TEXT PRIMARY KEY NOT NULL, Actor TEXT NOT NULL, Started TEXT NOT NULL,
            State TEXT NOT NULL, Total INTEGER NOT NULL, CurrentStep TEXT NOT NULL, Error TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS DeploymentTime ON SchemaDeployments(Started DESC);
        CREATE TABLE IF NOT EXISTS SchemaDeploymentSteps(
            DeploymentId TEXT NOT NULL REFERENCES SchemaDeployments(Id) ON DELETE CASCADE,
            Ordinal INTEGER NOT NULL, Step TEXT NOT NULL, PRIMARY KEY(DeploymentId,Ordinal)
        );

        """;

    static Profile[] ReadProfiles(SqliteConnection c,bool current){
        var active=current?1:0;
        var links=c.Query("""
            SELECT r.* FROM RelationMappings r JOIN MappingVersions v USING(EntityType,Version)
            WHERE v.IsCurrent=$0 ORDER BY r.rowid
            """,active).ToLookup(r=>(r.S("EntityType"),r.S("Version")));
        var rows=c.Query("""
            SELECT v.EntityType,v.Version,v.ClassName,a.Ordinal,a.Source,a.Target,a.Mode,a.Transform,a.Argument,a.ClearValue
            FROM MappingVersions v LEFT JOIN AttributeMappings a USING(EntityType,Version)
            WHERE v.IsCurrent=$0 ORDER BY v.EntityType,v.Version DESC,a.Ordinal
            """,active);
        return rows.GroupBy(r=>(Type:r.S("EntityType"),Version:r.S("Version"))).Select(g=>{
            var head=g.First();
            if(head.S("Ordinal")=="")throw new Fault(409,"Нет правил профиля "+g.Key.Type);
            var rules=g.Select(r=>new Rule(r.S("Source"),r.S("Target"),r.S("Mode"),r.S("Transform"),
                r.S("Argument"),r.S("ClearValue")=="1")).ToArray();
            return new Profile(g.Key.Type,head.S("ClassName"),int.Parse(g.Key.Version,CultureInfo.InvariantCulture),
                rules,links[g.Key].ToDictionary(r=>r.S("TargetType"),r=>r.S("DomainName")));
        }).ToArray();
    }

    static MappingState ReadMappings(SqliteConnection c){
        var schema=c.Query("SELECT Version,Revision FROM MappingSchema WHERE Id=1").SingleOrDefault();
        if(schema==null)return new(null,[],"");
        var profiles=ReadProfiles(c,true).ToDictionary(p=>p.Type);
        var config=new SchemaConfig(int.Parse(schema.S("Version"),CultureInfo.InvariantCulture),[],[]);
        foreach(var row in c.Query("SELECT * FROM EntityMappings ORDER BY rowid")){
            var type=row.S("EntityType");
            var flag=row.S("Flag");
            var reason=row.S("Reason");
            if(!profiles.TryGetValue(type,out var profile)||profile.ClassName!=row.S("ClassName")||
                profile.Rules.Any(r=>r.Target==flag||r.Target==reason))
                throw new Fault(409,"Несовместимый профиль "+type);
            config.Entities.Add(type,new(profile.ClassName,row.S("Label"),flag,reason,profile.Links,row.S("FullProfile")=="1"));
        }
        foreach(var row in c.Query("SELECT * FROM BusinessMappings ORDER BY rowid"))
            config.Business.Add(row.S("ClassName"),new(row.S("Flag"),row.S("Reason")));
        config.Validate();
        return new(config,profiles,schema.S("Revision"));
    }

    public MappingState LoadMappings()=>Read(ReadMappings);
    public Profile[] MappingVersions()=>Read(c=>ReadProfiles(c,false));

    static void AddRelations(SqliteConnection c,Profile profile){
        foreach(var (target,domain) in profile.Links)
            c.Exec("INSERT INTO RelationMappings(EntityType,Version,TargetType,DomainName) VALUES($0,$1,$2,$3)",
                profile.Type,profile.Version,target,domain);
    }
    static void AddProfile(SqliteConnection c,Profile profile){
        c.Exec("INSERT INTO MappingVersions(EntityType,Version,ClassName,IsCurrent) VALUES($0,$1,$2,1)",
            profile.Type,profile.Version,profile.ClassName);
        for(int i=0;i<profile.Rules.Length;i++){
            var rule=profile.Rules[i];
            c.Exec("""
                INSERT INTO AttributeMappings(EntityType,Version,Ordinal,Source,Target,Mode,Transform,Argument,ClearValue)
                VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8)
                """,profile.Type,profile.Version,i,rule.Source,rule.Target,rule.Mode,rule.Transform,rule.Argument,rule.Clear?1:0);
        }
        AddRelations(c,profile);
    }

    static Fault MappingChanged()=>new(409,"Конфигурация или профиль изменились. Обновите данные");
    public void PublishMapping(Profile next,string revision)=>Write(c=>{
        if(c.Exec("UPDATE MappingSchema SET Revision=$0 WHERE Id=1 AND Revision=$1",Guid.NewGuid().ToString("N"),revision)!=1||
           c.Exec("UPDATE MappingVersions SET IsCurrent=0 WHERE EntityType=$0 AND Version=$1 AND IsCurrent=1",
               next.Type,next.Version-1)!=1)throw MappingChanged();
        AddProfile(c,next);
        return next.Version;
    });

    public void SetConfig(SchemaConfig config)=>ActivateMapping(config,null);
    public void ActivateMapping(SchemaConfig config,string? revision,Progress? completed=null,AttributeChoice[]? fields=null){
        config.Validate();
        Write(c=>{
            var old=ReadMappings(c);
            if(revision!=null&&revision!=old.Revision)throw MappingChanged();
            c.Exec("""
                INSERT INTO MappingSchema(Id,Version,Revision) VALUES(1,$0,$1)
                ON CONFLICT(Id) DO UPDATE SET Version=excluded.Version,Revision=excluded.Revision
                """,config.Version,Guid.NewGuid().ToString("N"));
            c.Exec("DELETE FROM EntityMappings");
            c.Exec("DELETE FROM BusinessMappings");
            // Regenerate only unpublished defaults. Archived version zero belongs to history.
            c.Exec("DELETE FROM MappingVersions WHERE IsCurrent=1 AND Version=0");
            foreach(var (type,e) in config.Entities){
                c.Exec("""
                    INSERT INTO EntityMappings(EntityType,ClassName,Label,Flag,Reason,FullProfile)
                    VALUES($0,$1,$2,$3,$4,$5)
                    """,type,e.ClassName,e.Label,e.Flag,e.Reason,e.Full?1:0);
                if(old.Profiles.TryGetValue(type,out var p)&&p.Version>0){
                    if(p.ClassName!=e.ClassName)throw MappingChanged();
                    c.Exec("DELETE FROM RelationMappings WHERE EntityType=$0 AND Version=$1",type,p.Version);
                    AddRelations(c,p with{Links=e.Links});
                }else AddProfile(c,Profile.Initial(type,e));
                if(fields!=null){
                    var current=p is {Version:>0}?p with{Links=e.Links}:Profile.Initial(type,e);
                    var next=Schema.Effective(current,fields);
                    if(next.Rules.Length!=current.Rules.Length){
                        c.Exec("UPDATE MappingVersions SET IsCurrent=0 WHERE EntityType=$0 AND IsCurrent=1",type);
                        AddProfile(c,next with{Version=current.Version+1});
                    }
                }
            }
            foreach(var (name,b) in config.Business)
                c.Exec("INSERT INTO BusinessMappings(ClassName,Flag,Reason) VALUES($0,$1,$2)",name,b.Flag,b.Reason);
            var saved=ReadMappings(c).Config;
            if(!JsonNode.DeepEquals(JsonSerializer.SerializeToNode(config),JsonSerializer.SerializeToNode(saved)))
                throw new Fault(502,"Не подтверждена запись конфигурации");
            if(completed!=null)SaveDeployment(c,completed);
            return 0;
        });
    }

    public void InterruptDeployments()=>Exec("""
        UPDATE SchemaDeployments SET State='failed', Error='Развёртывание прервано. Повторите проверку схемы.'
        WHERE State='running'
        """);
    public void SaveDeployment(Progress item)=>Write(c=>SaveDeployment(c,item));
    static int SaveDeployment(SqliteConnection c,Progress item){
        c.Exec("""
            INSERT INTO SchemaDeployments(Id,Actor,Started,State,Total,CurrentStep,Error)
            VALUES($0,$1,$2,$3,$4,$5,$6)
            ON CONFLICT(Id) DO UPDATE SET State=excluded.State,CurrentStep=excluded.CurrentStep,Error=excluded.Error
            """,item.Id,item.Actor,item.Started.ToString("O",CultureInfo.InvariantCulture),item.State,item.Total,item.Current,item.Error);
        if(item.Completed.Length==0)return 0;
        return c.Exec("""
            INSERT INTO SchemaDeploymentSteps(DeploymentId,Ordinal,Step) VALUES($0,$1,$2)
            ON CONFLICT(DeploymentId,Ordinal) DO NOTHING
            """,item.Id,item.Completed.Length,item.Completed[^1]);
    }
    public Progress[] DeploymentHistory(string? id=null,int limit=-1){
        var rows=Query("""
            SELECT d.*,s.Step FROM (
                SELECT * FROM SchemaDeployments WHERE $0 IS NULL OR Id=$0 ORDER BY Started DESC LIMIT $1
            ) d LEFT JOIN SchemaDeploymentSteps s ON s.DeploymentId=d.Id
            ORDER BY d.Started DESC,s.Ordinal
            """,id,limit);
        return rows.GroupBy(r=>r.S("Id")).Select(group=>{
            var row=group.First();
            return new Progress(group.Key,row.S("Actor"),DateTimeOffset.Parse(row.S("Started"),CultureInfo.InvariantCulture),
                row.S("State"),int.Parse(row.S("Total"),CultureInfo.InvariantCulture),row.S("CurrentStep"),
                group.Where(r=>r["Step"]!=null).Select(r=>r.S("Step")).ToArray(),row.S("Error"));
        }).ToArray();
    }
}
