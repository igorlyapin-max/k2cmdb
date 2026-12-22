using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Nodes;

static class Sql
{
    static SqliteCommand Command(SqliteConnection c,string sql,object?[] values){
        var cmd=c.CreateCommand();
        cmd.CommandText=sql;
        for(int i=0;i<values.Length;i++)cmd.Parameters.AddWithValue("$"+i,values[i]??DBNull.Value);
        return cmd;
    }
    public static int Exec(this SqliteConnection c,string sql,params object?[] values){
        using var cmd=Command(c,sql,values);
        return cmd.ExecuteNonQuery();
    }
    public static JsonObject[] Query(this SqliteConnection c,string sql,params object?[] values){
        using var cmd=Command(c,sql,values);
        using var r=cmd.ExecuteReader();
        List<JsonObject> result=[];
        while(r.Read()){
            JsonObject row=[];
            for(int i=0;i<r.FieldCount;i++)row[r.GetName(i)]=r.GetValue(i) switch{
                DBNull=>null,string s=>JsonValue.Create(s),long n=>JsonValue.Create(n),
                double n=>JsonValue.Create(n),_=>throw new InvalidDataException("Неизвестный тип SQLite")
            };
            result.Add(row);
        }
        return result.ToArray();
    }
}

sealed partial class Store : IDisposable
{
    const string SqlSchema="""
        CREATE TABLE Settings(name TEXT PRIMARY KEY,value TEXT NOT NULL);
        CREATE TABLE IdentitySources(legal TEXT PRIMARY KEY,source TEXT NOT NULL);
        CREATE TABLE PersonIdentities(PrimaryGID TEXT PRIMARY KEY, PersonCard TEXT NOT NULL);
        CREATE TABLE IdentityAliases(PersonGID TEXT PRIMARY KEY, PrimaryGID TEXT NOT NULL REFERENCES PersonIdentities,
            PhysicalGID TEXT,HrSource TEXT,LegalEntity TEXT,MatchMethod TEXT,MatchStatus TEXT,ConfirmedAt TEXT,_beginDate TEXT NOT NULL);
        CREATE INDEX physical ON IdentityAliases(HrSource,PhysicalGID);
        CREATE TABLE EmploymentObservations(RecordKey TEXT PRIMARY KEY,Occupants INTEGER NOT NULL,AbsorbedBy TEXT,_beginDate TEXT NOT NULL);
        CREATE TABLE ObservedJobs(owner TEXT REFERENCES EmploymentObservations ON DELETE CASCADE,Legal TEXT,Position TEXT,Employee TEXT,Person TEXT,Hire TEXT,
            PRIMARY KEY(owner,Legal,Position,Employee,Hire));
        CREATE TABLE OffboardingCases(CaseId TEXT PRIMARY KEY,PersonGID TEXT NOT NULL,EmployeeGID TEXT,PositionGID TEXT,LegalEntity TEXT,
            CaseStatus TEXT,WaitUntil TEXT,CreatedAt TEXT,Reason TEXT,Successor TEXT,DecisionAt TEXT,JobId TEXT,MarkId TEXT,KeysSnapshot TEXT,_beginDate TEXT);
        CREATE UNIQUE INDEX waiting ON OffboardingCases(PersonGID) WHERE CaseStatus IN ('Waiting','Processing','Manual');
        CREATE TABLE SubstitutionCases(CaseId TEXT PRIMARY KEY,OriginalPersonGID TEXT,SubstitutePersonGID TEXT,PositionGID TEXT,
            SubstitutionStartDate TEXT,SubstitutionEndDate TEXT,Reason TEXT,CaseStatus TEXT,JobId TEXT,CreatedAt TEXT,_beginDate TEXT);
        CREATE UNIQUE INDEX substituting ON SubstitutionCases(OriginalPersonGID) WHERE CaseStatus NOT IN ('Closed','Cancelled');
        CREATE TABLE SyncRuns(runId TEXT PRIMARY KEY,time TEXT,state TEXT,scanned INTEGER,changed INTEGER,conflicts INTEGER,warnings INTEGER,
            identityWrites INTEGER,dry INTEGER,infoUnavailable INTEGER);
        CREATE TABLE Conflicts(id TEXT,code TEXT,runId TEXT,time TEXT,PRIMARY KEY(id,code));
        CREATE TABLE Checkpoints(name TEXT PRIMARY KEY,value TEXT NOT NULL);
        CREATE TABLE OperationBatches(id TEXT PRIMARY KEY,kind TEXT NOT NULL,actor TEXT NOT NULL,fromId TEXT,toId TEXT,
            state TEXT NOT NULL,created TEXT NOT NULL,updated TEXT NOT NULL,error TEXT NOT NULL DEFAULT '',
            caseId TEXT,people TEXT NOT NULL,context TEXT,total INTEGER NOT NULL,completed INTEGER NOT NULL DEFAULT 0,
            conflicts INTEGER NOT NULL DEFAULT 0,tries INTEGER NOT NULL DEFAULT 0,nextRetry INTEGER NOT NULL DEFAULT 0,
            requestKey TEXT UNIQUE);
        CREATE INDEX runnable ON OperationBatches(state,nextRetry);
        CREATE TABLE OperationItems(id INTEGER PRIMARY KEY,batch TEXT NOT NULL REFERENCES OperationBatches ON DELETE CASCADE,
            class TEXT NOT NULL,card TEXT NOT NULL,domain TEXT NOT NULL,relation TEXT NOT NULL,ref TEXT NOT NULL,
            name TEXT NOT NULL,snapshot TEXT NOT NULL,state TEXT NOT NULL,attempts INTEGER NOT NULL DEFAULT 0,
            error TEXT NOT NULL DEFAULT '',version TEXT,confirmedId TEXT,linkVersion TEXT,
            UNIQUE(batch,class,card,domain,relation));
        CREATE INDEX affected ON OperationItems(class,card,domain);
        CREATE TABLE IdentityMerges(id TEXT PRIMARY KEY REFERENCES OperationBatches,primaryKey TEXT,actor TEXT,started TEXT);
        """;
    static Store()=>SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
    readonly string path,connection;
    readonly FileStream lease;
    public static string Location(IConfiguration config)=>Path.GetFullPath(config["Storage:Path"]??"data/k2cmdb.db");
    public Store(string file,bool init=false){
        path=Path.GetFullPath(file);
        var dir=Path.GetDirectoryName(path)!;
        if(init)Directory.CreateDirectory(dir);
        if(!init&&!File.Exists(path))throw new InvalidOperationException("Нет БД K2. Восстановите том или выполните --init-db для новой установки.");
        lease=new FileStream(path+".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        try{
            if(init){
                using var f=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                if(!OperatingSystem.IsWindows())File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            }
            connection=new SqliteConnectionStringBuilder{DataSource=path,Mode=SqliteOpenMode.ReadWrite,Pooling=false,DefaultTimeout=10}.ToString();
            using var c=Open();
            if(init)c.Exec("PRAGMA journal_mode=WAL;");
            if(c.Query("PRAGMA journal_mode")[0].S("journal_mode")!="wal"||c.Query("PRAGMA quick_check")[0].S("quick_check")!="ok")
                throw new InvalidOperationException("Проверьте целостность базы K2 и режим WAL");
            if(init)Write(x=>{
                x.Exec(SqlSchema);x.Exec(MappingSql);
                SaveSettings(x,Manifest.Current.Settings);
                x.Exec("PRAGMA user_version=1");
                return 0;
            });
            var version=c.Query("PRAGMA user_version")[0].S("user_version");
            if(version is not ("1" or "2")||c.Query("PRAGMA foreign_key_check").Length!=0)
                throw new InvalidOperationException("Несовместимая или повреждённая БД K2");
            Write(x=>{
                if(version=="1")x.Exec("""
                    CREATE TABLE IF NOT EXISTS DismissalEvidence(caseId TEXT PRIMARY KEY REFERENCES OffboardingCases ON DELETE CASCADE, jobs TEXT NOT NULL);
                    ALTER TABLE DismissalEvidence ADD COLUMN confirmedAt TEXT;
                    ALTER TABLE OffboardingCases ADD COLUMN Review TEXT;
                    ALTER TABLE OffboardingCases ADD COLUMN Resolution TEXT;
                    UPDATE OperationBatches SET state='RequiresReview',error='Проверьте состав связей после обновления K2'
                        WHERE kind='Consolidate' AND state NOT IN ('Completed','Cancelled','Paused');
                    PRAGMA user_version=2;
                    """);
                return x.Exec("UPDATE SyncRuns SET state='Interrupted' WHERE state='Running'");
            });
        }catch{lease.Dispose();throw;}
    }
    SqliteConnection Open(){
        var c=new SqliteConnection(connection);
        try{
            c.Open();
            c.Exec("PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL; PRAGMA busy_timeout=10000;");
            return c;
        }catch{c.Dispose();throw;}
    }
    public void Dispose()=>lease.Dispose();
    public T Read<T>(Func<SqliteConnection,T> f){
        using var c=Open();
        c.Exec("BEGIN");
        var result=f(c);
        c.Exec("COMMIT");
        return result;
    }
    public T Write<T>(Func<SqliteConnection,T> f){
        using var c=Open();
        c.Exec("BEGIN IMMEDIATE");
        var result=f(c);
        c.Exec("COMMIT");
        return result;
    }
    public JsonObject[] Query(string sql,params object?[] args)=>Read(c=>c.Query(sql,args));
    public int Exec(string sql,params object?[] args)=>Write(c=>c.Exec(sql,args));
    public static string Now=>DateTime.UtcNow.ToString("O");
    public static string Encode<T>(T value)=>JsonSerializer.Serialize(value,JsonSerializerOptions.Web);
    public static T Decode<T>(string value)=>JsonSerializer.Deserialize<T>(value,JsonSerializerOptions.Web)!;
    public void Check(){
        if(!File.Exists(path)||new DriveInfo(Path.GetDirectoryName(path)!).AvailableFreeSpace<16*1024*1024)
            throw new Fault(503,"Недоступен том K2 или недостаточно свободного места");
        Query("SELECT 1 FROM Settings LIMIT 1");
    }
    static void SaveSettings(SqliteConnection c,JsonObject values){
        foreach(var (key,value) in values)c.Exec("INSERT OR REPLACE INTO Settings VALUES($0,$1)",key,Encode(value));
    }
    public JsonObject Settings(){
        JsonObject data=[];
        foreach(var r in Query("SELECT * FROM Settings"))data[r.S("name")]=JsonNode.Parse(r.S("value"));
        return data;
    }
    public void Configure(JsonObject values)=>Write(c=>{SaveSettings(c,values);return 0;});
    public void ConfigureSources(JsonObject map)=>Write(c=>{
        c.Exec("DELETE FROM IdentitySources");
        foreach(var (k,_) in map)c.Exec("INSERT INTO IdentitySources VALUES($0,$1)",k,map.S(k));
        return 0;
    });
    public Dictionary<string,string> Sources()=>Query("SELECT * FROM IdentitySources").ToDictionary(r=>r.S("legal"),r=>r.S("source"));
    public JsonObject[] Aliases()=>Query("SELECT * FROM IdentityAliases JOIN PersonIdentities USING(PrimaryGID)");
    public static void SaveAlias(SqliteConnection c,JsonObject row){
        c.Exec("INSERT INTO PersonIdentities VALUES($0,$1) ON CONFLICT DO UPDATE SET PersonCard=excluded.PersonCard",row.S("PrimaryGID"),row.S("PersonCard"));
        c.Exec("INSERT OR REPLACE INTO IdentityAliases VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8)",
            row.S("PersonGID"),row.S("PrimaryGID"),row.S("PhysicalGID"),row.S("HrSource"),row.S("LegalEntity"),
            row.S("MatchMethod"),row.S("MatchStatus"),row.S("ConfirmedAt"),Now);
    }
    public Dictionary<string,JsonObject> Observations()=>Read(c=>{
        var jobs=c.Query("SELECT * FROM ObservedJobs").ToLookup(r=>r.S("owner"));
        return c.Query("SELECT * FROM EmploymentObservations").ToDictionary(r=>r.S("RecordKey"),r=>{
            var rows=jobs[r.S("RecordKey")].Select(j=>new Job(j.S("Legal"),j.S("Position"),j.S("Employee"),j.S("Person"),DateOnly.Parse(j.S("Hire")),null));
            r["Payload"]=Encode(new Observation(rows.ToArray(),int.Parse(r.S("Occupants")),r["AbsorbedBy"]?.ToString()));
            return r;
        });
    });
    public static void Observe(SqliteConnection c,string key,Observation value){
        c.Exec("INSERT OR REPLACE INTO EmploymentObservations VALUES($0,$1,$2,$3)",key,value.Occupants,value.AbsorbedBy,Now);
        foreach(var j in value.Jobs.DistinctBy(j=>j.Key))c.Exec("INSERT INTO ObservedJobs VALUES($0,$1,$2,$3,$4,$5)",key,j.Legal,j.Position,j.Employee,j.Person,j.Hire.ToString("yyyy-MM-dd"));
    }
    public JsonObject[] Cases()=>Query("SELECT * FROM OffboardingCases ORDER BY CreatedAt");
    public Job[] Evidence(string id){
        var row=Query("SELECT jobs FROM DismissalEvidence WHERE caseId=$0",id).SingleOrDefault();
        return row==null?[]:Decode<Job[]>(row.S("jobs"));
    }
    public Job[] RefreshEvidence(string id,Snapshot hr,Observation? before,string[] keys,DateOnly today,bool save){
        var previous=Evidence(id);
        var fresh=hr.Dismissed.Where(j=>keys.Contains(j.Person)&&before?.Jobs.Any(b=>b.Key==j.Key&&b.Person==j.Person)==true).ToArray();
        // Once withdrawn within the requested window, a proof cannot age back into validity.
        var proof=fresh.Concat(previous.Where(p=>p.Last.HasValue&&today.DayNumber-p.Last.Value.DayNumber>hr.HistoryDays&&
            !hr.Dismissed.Any(d=>d.Key==p.Key))).ToArray();
        if(save&&(fresh.Length>0||previous.Length!=proof.Length))
            Exec("""
                INSERT INTO DismissalEvidence(caseId,jobs,confirmedAt) VALUES($0,$1,$2)
                ON CONFLICT(caseId) DO UPDATE SET jobs=excluded.jobs,confirmedAt=coalesce(excluded.confirmedAt,confirmedAt)
                """,id,Encode(proof),fresh.Length>0?Now:null);
        return proof;
    }
    public JsonObject[] Subs()=>Query("SELECT * FROM SubstitutionCases ORDER BY CreatedAt");
    public void Conflict(string id,string code,string run)=>Exec("INSERT OR REPLACE INTO Conflicts VALUES($0,$1,$2,$3)",id,code,run,Now);
}
