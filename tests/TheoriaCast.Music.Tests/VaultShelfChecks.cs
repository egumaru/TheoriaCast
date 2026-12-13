using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using TheoriaCast.Music;
using TheoriaCast.Music.Api;
using TheoriaCast.Vault;

internal static class VaultShelfChecks
{
    public static async Task Check(string root,string wav,string first,CreatorAudio audio)
    {
        int passed=0;
        void Assert(bool value,string name)
        {
            if(!value) throw new Exception(name);
            passed++;
        }
        string shelf=Directory.CreateDirectory(Path.Combine(root,"vault-shelf")).FullName;
        var dbFile=Path.Combine(shelf,"music.sqlite");
        _=new MusicStore(shelf);
        using var db=Catalog.Open(dbFile);
        object? Scalar(string sql,params object[] values)
        {
            using var cmd=db.CreateCommand();
            cmd.CommandText=sql;
            for(int n=0;n<values.Length;n++)cmd.Parameters.AddWithValue("$p"+n,values[n]);
            return cmd.ExecuteScalar();
        }
        static string Hash(string file)=>Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
        string Master(string id)=>Path.Combine(Directory.CreateDirectory(Path.Combine(shelf,id)).FullName,"master.wav");
        var sha=Hash(wav);
        void Insert(string id,string digest)
        {
            var origin=JsonSerializer.Serialize(new {sha256=digest,extra=7});
            Scalar("INSERT INTO tracks VALUES($p0,$p0,$p0,$p1,'adopted',1)",id,origin);
        }
        Insert("missing",sha.ToUpperInvariant());
        Insert("wrong",sha);
        File.WriteAllText(Master("wrong"),"wrong");
        Insert("healthy",Hash(first));
        File.Copy(first,Master("healthy"));
        Insert("broken",sha);
        Scalar("UPDATE tracks SET folder='../bad' WHERE id='broken'");
        Scalar("""
            UPDATE vault_schema SET version=1;
            DROP VIEW vault_shelf; CREATE VIEW vault_shelf AS SELECT 1;
            DROP VIEW vault_public; CREATE VIEW vault_public AS SELECT 1;
            """);
        var store=new MusicStore(shelf,creatorAudio:audio);
        Assert(store.Tracks().Count==4,"bad row isolated");
        Assert(store.GetTrack("missing").vault_state=="pending","missing");
        Assert(store.GetTrack("wrong").vault_state=="mismatch","mismatch");
        Assert(store.GetTrack("broken").vault_state=="pending","bad key");
        Assert(new Catalog(db).Public(new()).Count==0,"stale public view replaced");
        var healthy=store.GetTrack("healthy");
        Assert(healthy is {id:"healthy",title:"healthy",status:"adopted",favorite:true,vault_state:"ready"}
            && healthy.file_path==Master("healthy") && healthy.audio=="/tracks/healthy/audio"
            && healthy.provenance.ToJsonString()==(string?)Scalar("SELECT origin FROM tracks WHERE id='healthy'"),"legacy fields");
        using(var handle=File.Open(Master("healthy"),FileMode.Open,FileAccess.Read,FileShare.None))
            Assert(new MusicStore(shelf).GetTrack("healthy").vault_state=="ready","unchanged file was not opened");
        File.Copy(wav,Master("missing"));
        var job=store.Export(new CreatorExport("missing","remaster"));
        Assert(await store.RunExport(default) && store.GetExport(job.id).state=="done","resume unindexed");
        Assert((long?)Scalar("""
            SELECT count(*) FROM vault_lineage l JOIN vault_assets a ON a.id=l.source
            WHERE a.sha=$p0 AND json_extract(a.evidence,'$.Method')='リマスタジョブ開始時に自動登録'
            """,sha)==1,"auto registration and lineage");
        Assert(store.GetTrack("missing").vault_state=="ready","recovered state");
        var mismatched=store.Export(new CreatorExport("wrong","remaster"));
        Assert(await store.RunExport(default) && store.GetExport(mismatched.id).state=="failed"
            && store.GetTrack("wrong").vault_state=="mismatch","changed source never attributed to old hash");
        var managed=new Catalog(db);
        store.SetReview("healthy",new Review("rejected"));
        var reviewed=managed.Search(new("healthy")).Single();
        Assert(reviewed.Status=="rejected" && reviewed.Provenance.Decision=="rejected","sync decision");
        Insert("duplicate",Hash(first));
        File.Copy(first,Master("duplicate"));
        _=new MusicStore(shelf);
        Assert(managed.Find(reviewed.Id)!.Status=="adopted","adopted sibling wins");
        File.WriteAllText(Path.Combine(shelf,"external.wav"),"other");
        using(var files=new Storage(new Dictionary<string,string>{{"music",shelf}},_=>null))
        {
            var key=await managed.Register(new("external title","audio",new("local","external.wav","music"),
                new(Decision:"separate")),files,default);
            Insert("external",managed.Find(key)!.Sha256);
            File.Copy(Path.Combine(shelf,"external.wav"),Master("external"));
            var again=new MusicStore(shelf);
            again.SetReview("external",new Review("rejected"));
            Assert(managed.Find(key) is {Status:"unreviewed",Provenance.Decision:"separate"},"external metadata retained");
        }
        var previous=Path.Combine(shelf,"old.zip");
        var pending=Path.Combine(shelf,"new.zip");
        File.WriteAllText(previous,"before");
        File.WriteAllText(pending,"after");
        try {MusicStore.CommitExport(pending,previous,()=>throw new IOException("rollback"));}
        catch(IOException) {Assert(File.ReadAllText(previous)=="before","restore previous final");}
        File.WriteAllText(pending,"after");
        MusicStore.CommitExport(pending,previous,()=>{});
        Assert(File.ReadAllText(previous)=="after" && Directory.GetFiles(shelf,"*.previous").Length==0,"replace on commit");

        var directory=Directory.CreateDirectory(Path.Combine(root,"cli-checks")).FullName;
        string[] names=["DB","SOURCE","OUTPUT","MOUNT"];
        var settings=names.ToDictionary(k=>"THEORIACAST_VAULT_"+k,k=>Environment.GetEnvironmentVariable("THEORIACAST_VAULT_"+k));
        var pwd=Environment.CurrentDirectory;
        try
        {
            foreach(var key in settings.Keys)Environment.SetEnvironmentVariable(key,null);
            Environment.CurrentDirectory=directory;
            File.Copy(wav,"input.wav");
            var cli=await Catalog.BeginDirectory("input.wav","out",null,default);
            Assert(cli.Directory==Path.Combine(directory,"out") && File.Exists("vault.sqlite"),"relative destination");
            var stage=Directory.CreateDirectory("stage").FullName;
            File.Copy(first,Path.Combine(stage,"remastered.wav"));
            var file=Path.Combine(stage,"provenance.json");
            var recipe=JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(first)!,"provenance.json")))!;
            recipe["source_sha256"]=sha.ToUpperInvariant();
            var after=recipe["measurements"]!["after"]!;
            double original=after["lufs"]!.GetValue<double>();
            after["lufs"]=original+(original>=-14?-.22:.22);
            File.WriteAllText(file,recipe.ToJsonString());
            try {await Catalog.CommitDirectory(cli,stage,audio.Recheck,default);throw new Exception("forged measurement");}
            catch(InvalidDataException) { Assert(!Directory.Exists("out") && Directory.Exists(stage),"independent FFmpeg check"); }
            after["lufs"]=original;
            File.WriteAllText(file,recipe.ToJsonString());
            using(var failure=Catalog.Open("vault.sqlite"))
            {
                using var fault=failure.CreateCommand();
                fault.CommandText="""
                    CREATE TABLE fail_commit(k TEXT REFERENCES vault_assets(id) DEFERRABLE INITIALLY DEFERRED);
                    CREATE TRIGGER late_failure AFTER INSERT ON vault_lineage BEGIN
                      INSERT INTO fail_commit VALUES('absent');
                    END;
                    """;
                fault.ExecuteNonQuery();
                try {await Catalog.CommitDirectory(cli,stage,audio.Recheck,default);throw new Exception("deferred commit passed");}
                catch(Microsoft.Data.Sqlite.SqliteException)
                {
                    Assert(!Directory.Exists("out") && File.Exists(Path.Combine(stage,"remastered.wav")),"directory rollback");
                }
                fault.CommandText="DROP TRIGGER late_failure";
                fault.ExecuteNonQuery();
            }
            await Catalog.CommitDirectory(cli,stage,audio.Recheck,default);
            Assert(File.Exists("out/remastered.wav"),"verified directory");
            File.Copy(first,"input.wav",true);
            try {await Catalog.BeginDirectory("input.wav","out2",null,default);throw new Exception("silent replacement");}
            catch(ArgumentException){passed++;}
            await Catalog.BeginDirectory("input.wav","out2",new(sha,"revision"),default);
            using(var check=Catalog.Open("vault.sqlite",true))
            {
                using var cmd=check.CreateCommand();
                cmd.CommandText="SELECT count(*) FROM vault_changes WHERE old_sha=$s";
                cmd.Parameters.AddWithValue("$s",sha);
                Assert((long?)cmd.ExecuteScalar()==1,"replacement history");
            }
            Environment.SetEnvironmentVariable("THEORIACAST_VAULT_DB",directory);
            try {await CreatorAudio.RemasterCommand(["input.wav","out3","standard","no-such-processor"],default);
                throw new Exception("unwritable DB accepted");}
            catch(Microsoft.Data.Sqlite.SqliteException){Assert(!Directory.Exists("out3"),"DB preflight");}
        }
        finally
        {
            Environment.CurrentDirectory=pwd;
            foreach(var entry in settings)Environment.SetEnvironmentVariable(entry.Key,entry.Value);
        }
        Console.WriteLine($"PASS {passed} Atelier/Vault checks with FFmpeg");
    }
}
