using System.Security.Cryptography;
using System.IO.Compression;
using Microsoft.Extensions.Logging.Abstractions;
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
            Scalar("INSERT INTO tracks(id,title,folder,origin,status,favorite) VALUES($p0,$p0,$p0,$p1,'adopted',1)",id,origin);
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
        Assert(store.Tracks().All(t=>t is {vault_state:"pending",vault_reason:"not_verified"}) &&
            (long?)Scalar("SELECT count(*) FROM vault_assets")==0,"startup only schedules");
        await store.VerifyShelf(default);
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
        {
            var restart=new MusicStore(shelf);
            await restart.VerifyShelf(default);
            Assert(restart.GetTrack("healthy").vault_state=="ready","unchanged file was not opened");
        }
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
        await new MusicStore(shelf).VerifyShelf(default);
        Assert(managed.Find(reviewed.Id)!.Status=="adopted","adopted sibling wins");
        File.WriteAllText(Path.Combine(shelf,"external.wav"),"other");
        using(var files=new Storage(new Dictionary<string,string>{{"music",shelf}},_=>null))
        {
            var key=await managed.Register(new("external title","audio",new("local","external.wav","music"),
                new(Decision:"separate")),files,default);
            Insert("external",managed.Find(key)!.Sha256);
            File.Copy(Path.Combine(shelf,"external.wav"),Master("external"));
            var again=new MusicStore(shelf);
            await again.VerifyShelf(default);
            again.SetReview("external",new Review("rejected"));
            Assert(managed.Find(key) is {Status:"unreviewed",Provenance.Decision:"separate"},"external metadata retained");
        }
        // A second copy owned by an external catalog writer does not transfer review ownership.
        using(var files=new Storage(new Dictionary<string,string>{{"music",shelf}},_=>null))
        {
            File.Copy(first,Path.Combine(shelf,"later.wav"));
            var late=await managed.Register(new("external later","audio",new("local","later.wav","music"),
                new(Decision:"outside")),files,default);
            Assert(late==reviewed.Id && managed.Find(late)!.Provenance.Decision=="adopted","atelier precedes external");
            store.SetReview("duplicate",new Review("rejected"));
            Assert(managed.Find(late) is {Status:"rejected",Provenance.Decision:"rejected"},"original shelf ownership retained");
            Directory.CreateDirectory(Path.Combine(shelf,"approved"));
            File.Copy(first,Path.Combine(shelf,"approved","full.wav"));
            using var listing=new MemoryStream("""[{"slug":"approved","file":"full.wav","title":"曲"}]"""u8.ToArray());
            await managed.ImportSite(listing,files,"music",default);
            managed.Update(late,"adopted",license:"egumarumusic");
            managed.Update(late,"published",new("公開曲","approved"));
            foreach(var status in new[]{"pending","adopted","rejected"})
            {
                store.SetReview("healthy",new Review(status));
                Assert(managed.Find(late) is {Status:"published",Visibility:"public"}
                    && managed.Public(new()).Single().Id=="approved","public review "+status);
            }
            managed.Update(late,"published");
            store.SetReview("healthy",new Review("adopted"));
            Assert(managed.Find(late) is {Status:"published",Visibility:"private"}
                && managed.Public(new()).Count==0,"private published status is not consent");
        }

        Insert("rebuild",Hash(first));
        var rebuilt=Master("rebuild");
        File.Copy(first,rebuilt);
        await store.VerifyTake("rebuild",null,default);
        string? Bound() => Scalar("SELECT asset FROM vault_takes WHERE track='rebuild'") as string;
        Assert(Bound()==reviewed.Id,"initial binding");
        File.Move(rebuilt,rebuilt+".bak");
        await store.VerifyTake("rebuild",null,default);
        Assert(Bound()==reviewed.Id && store.GetTrack("rebuild") is {vault_state:"pending",vault_reason:"master_missing",
            vault_action:"verify"},"offline retains binding and reason");
        File.Move(rebuilt+".bak",rebuilt);
        if(OperatingSystem.IsWindows())
        {
            File.SetAttributes(rebuilt,FileAttributes.Offline);
            using(var locked=File.Open(rebuilt,FileMode.Open,FileAccess.Read,FileShare.None))
            {
                await store.VerifyTake("rebuild",null,default);
                Assert(Bound()==reviewed.Id && store.GetTrack("rebuild") is {vault_state:"placeholder",vault_reason:"cloud_unavailable"},
                    "passive scan does not open offline content");
            }
            await store.VerifyTake("rebuild",new(),default);
            Assert(store.GetTrack("rebuild").vault_state=="ready","explicit verification of available cloud copy");
            File.SetAttributes(rebuilt,FileAttributes.Normal);
        }
        using(var locked=File.Open(rebuilt,FileMode.Open,FileAccess.Read,FileShare.None))
        {
            await store.VerifyTake("rebuild",new(),default);
            Assert(store.GetTrack("rebuild") is {vault_reason:"read_failed"} && Bound()==reviewed.Id,"active retry recorded");
        }
        File.Copy(wav,rebuilt,true);
        await store.VerifyTake("rebuild",null,default);
        Assert(store.GetTrack("rebuild").vault_state=="mismatch" && Bound()==reviewed.Id,"passive origin mismatch");
        Scalar("UPDATE tracks SET origin=json_remove(origin,'$.sha256') WHERE id='rebuild'");
        await store.VerifyTake("rebuild",null,default);
        Assert(store.GetTrack("rebuild") is {vault_reason:"origin_hash_missing",vault_action:"check_origin"}
            && Bound()==reviewed.Id,"missing provenance never offers an impossible approval");
        Scalar("UPDATE tracks SET origin=json_set(origin,'$.sha256',$p0) WHERE id='rebuild'",sha);
        await store.VerifyTake("rebuild",null,default);
        var conflict=store.GetTrack("rebuild");
        Assert(conflict is {vault_state:"pending",vault_reason:"replacement_required",vault_action:"approve_replacement"}
            && conflict.vault_previous_sha256==Hash(first) && Bound()==reviewed.Id,"reviewable replacement");
        var approval=new TakeVerification(new(Hash(first),"rebuild"),sha);
        try {await store.VerifyTake("rebuild",approval with {ExpectedSha256=Hash(first)},default);throw new Exception("wrong expected");}
        catch(InvalidDataException){Assert(Bound()==reviewed.Id,"wrong new digest");}
        try {await store.VerifyTake("rebuild",new(new(sha,"stale"),sha),default);throw new Exception("wrong prior");}
        catch(ArgumentException){Assert(Bound()==reviewed.Id,"wrong old digest");}
        var endpoint=new MusicEndpoints(store,NullLogger<MusicEndpoints>.Instance);
        using var body=new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(approval,JsonSerializerOptions.Web));
        var response=await endpoint.InvokeAsync("verifyTake",new(body,new Dictionary<string,string>{{"id","rebuild"}},
            new Dictionary<string,string>(),null,new("client",new HashSet<string>{"client"})),default);
        Assert(response.StatusCode==200,"explicit client approval via API");
        Assert(Bound()!=reviewed.Id && managed.Find(Bound()!)?.Sha256==sha &&
            store.GetTrack("rebuild") is {vault_state:"ready",vault_previous_sha256:null},"rebound from shelf");
        await store.VerifyTake("rebuild",approval,default);
        Assert((long?)Scalar("SELECT count(*) FROM vault_changes WHERE old_sha=$p0 AND new_sha=$p1 AND reason='rebuild'",
            Hash(first),sha)==1,"retry logged once");
        var bounded=new MusicStore(shelf){VerificationTimeout=TimeSpan.Zero};
        await bounded.VerifyTake("rebuild",null,default);
        Assert(store.GetTrack("rebuild") is {vault_state:"pending",vault_reason:"verification_timeout"}
            && Bound()!=null,"timeout retained binding");
        await bounded.VerifyTake("rebuild",new(),default);
        Assert(store.GetTrack("rebuild").vault_state=="ready","independent manual deadline");
        await store.ShelfReads.WaitAsync();
        try
        {
            await store.VerifyTake("rebuild",null,default);
            Assert(store.GetTrack("rebuild").vault_state=="ready","one blocked read permits progress");
            await store.ShelfReads.WaitAsync();
            try
            {
                await store.VerifyTake("rebuild",null,default);
                Assert(store.GetTrack("rebuild").vault_reason=="verification_busy","bounded stalled reads");
                await store.VerifyTake("rebuild",new(),default);
                Assert(store.GetTrack("rebuild").vault_state=="ready","manual read while scan is blocked");
            }
            finally {store.ShelfReads.Release();}
        }
        finally {store.ShelfReads.Release();}
        await store.VerifyShelf(default);
        Assert(store.GetTrack("rebuild").vault_state=="ready" && store.Tracks().All(t=>t.vault_state=="ready"
            || !string.IsNullOrWhiteSpace(t.vault_reason)),"retry and pending reasons");

        string[] types=["generate_bgm"];
        var producer=new MusicStore(Path.Combine(root,"delivery"),new Dictionary<string,string[]>{{"A",types}});
        var submitted=producer.Submit(new JobSpec("generate_bgm","staged","",seconds:5));
        var claim=producer.Poll(new NodeReport("A",true,10000,"idle",types),true)!;
        string incoming=Directory.CreateDirectory(Path.Combine(root,"delivery-stage")).FullName;
        var origin=new JsonObject{["sha256"]=sha};
        try {producer.Complete(submitted.id,claim.lease,incoming,origin);throw new Exception("missing stage");}
        catch(IOException){Assert(!producer.Tracks().Any() && producer.GetJob(submitted.id).state=="running","stage I/O rollback");}
        File.Copy(first,Path.Combine(incoming,"master.wav"));
        try {producer.Complete(submitted.id,claim.lease,incoming,origin);throw new Exception("unverified stage");}
        catch(InvalidDataException){Assert(!producer.Tracks().Any() && producer.GetJob(submitted.id).state=="running" &&
            Directory.Exists(incoming),"stage mismatch cannot complete");}
        File.Copy(wav,Path.Combine(incoming,"master.wav"),true);
        producer.Complete(submitted.id,claim.lease,incoming,origin);
        Assert(producer.GetJob(submitted.id).state=="done" && producer.GetTrack(submitted.id).vault_state=="ready","valid stage committed");
        var rejected=producer.Submit(new JobSpec("generate_bgm","zip","",seconds:5));
        var second=producer.Poll(new NodeReport("A",true,10000,"idle",types),true)!;
        using var packet=new MemoryStream();
        using(var zip=new ZipArchive(packet,ZipArchiveMode.Create,true))
        {
            zip.CreateEntryFromFile(first,"master.wav");
            using(var preview=zip.CreateEntry("preview.mp3").Open())preview.WriteByte(1);
            using var metadata=zip.CreateEntry("master.wav.json").Open();
            JsonSerializer.Serialize(metadata,new {sha256=sha,model="test",model_version="1",license="test",
                @params=new{},machine="test",gpu="test",created_at="test",processing=Array.Empty<string>(),@operator="test"});
        }
        packet.Position=0;
        var receiver=new MusicEndpoints(producer,NullLogger<MusicEndpoints>.Instance);
        var rejectedResponse=await receiver.InvokeAsync("finish",new(packet,
            new Dictionary<string,string>{{"id",rejected.id}},new Dictionary<string,string>{{"lease",second.lease}},
            null,new("worker",new HashSet<string>{"worker"})),default);
        Assert(rejectedResponse.StatusCode==400 && producer.GetJob(rejected.id).state=="failed" && producer.Tracks().Count==1,
            "delivery must not overwrite a conflicting sender digest");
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
            var replacement=await Catalog.BeginDirectory("input.wav","out2",new(sha,"revision"),default);
            using(var unchanged=Catalog.Open("vault.sqlite",true))
            {
                var before=new Catalog(unchanged);
                Assert(before.LocationHash(replacement.Source.Asset.Location)==sha,"no early CLI swap");
                var retry=Directory.CreateDirectory("retry").FullName;
                await audio.Remaster("input.wav",retry,new RemasterSettings().Resolve(),Hash(first),null,null,default);
                try {await Catalog.CommitDirectory(replacement,retry,(_,_)=>Task.FromResult((-40d,0d)),default);
                    throw new Exception("unverified CLI swap");}
                catch(InvalidDataException){Assert(before.LocationHash(replacement.Source.Asset.Location)==sha,
                    "failed job does not swap");}
                await Catalog.CommitDirectory(replacement,retry,audio.Recheck,default);
                Assert(before.LocationHash(replacement.Source.Asset.Location)==Hash(first),"CLI swap committed with verified job");
                await Catalog.BeginDirectory("input.wav","out-repeat",new(sha,"revision"),default);
            }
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
