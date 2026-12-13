using System.Security.Cryptography;
using TheoriaCast.Music;
using TheoriaCast.Music.Api;

internal static class RemasterChecks
{
    internal static async Task Check(string root)
    {
        static void Require(bool value,string message){if(!value)throw new Exception(message);}
        var gentle=new RemasterSettings("gentle").Resolve();
        var standard=new RemasterSettings().Resolve();
        var strong=new RemasterSettings("strong").Resolve();
        Require(gentle.target_lufs==-16 && standard.target_lufs==-14 && strong.target_lufs==-13,"Preset targets");
        Require(gentle.saturation==0 && standard.saturation==0 && strong.saturation>0,"Saturation presets");
        Require(gentle.eq![0].db==standard.eq![0].db*.5 && strong.eq![0].db==standard.eq[0].db*1.5,"EQ scaling");
        Require(new RemasterSettings(target_lufs:-18).Resolve().target_lufs==-18,"Manual override");
        try{new RemasterSettings(ratio:double.NaN).Resolve();throw new Exception("Accepted nonfinite ratio");}catch(ArgumentException){}

        Directory.CreateDirectory(root);
        var raw=Path.Combine(root,"peaks.raw");var limited=Path.Combine(root,"limited.raw");
        using(var stream=new BinaryWriter(File.Create(raw))){
            for(int f=0;f<16500;f++){
                float v=f is 8192 or 16499?1f:.15f;
                stream.Write(v);stream.Write(-v*.5f);
            }
        }
        double gr=RemasterDynamics.Limit(raw,limited,192000,2,6,-1,5,80,default);
        Require(gr>6.9 && new FileInfo(raw).Length==new FileInfo(limited).Length,"Limiter reduction/length");
        using(var stream=new BinaryReader(File.OpenRead(limited))){
            for(int f=0;f<16500;f++){
                float l=stream.ReadSingle(),r=stream.ReadSingle();
                Require(l<=.89126 && r==-.5f*l,"Linked stereo ceiling");
                if(f==8191)Require(l<.18,"Attack must start before the peak in the next block");
            }
        }
        string? ffmpeg=Environment.GetEnvironmentVariable("THEORIA_REMASTER_TEST_FFMPEG");
        if(string.IsNullOrWhiteSpace(ffmpeg))return;
        string wav=Path.Combine(root,"test.wav");
        const int rate=44100,frames=rate*5;
        void WriteWave(bool silence){
            using var writer=new BinaryWriter(File.Create(wav));
            writer.Write("RIFF"u8);writer.Write(36+frames*2);writer.Write("WAVEfmt "u8);writer.Write(16);
            writer.Write((short)1);writer.Write((short)1);writer.Write(rate);writer.Write(rate*2);
            writer.Write((short)2);writer.Write((short)16);writer.Write("data"u8);writer.Write(frames*2);
            for(int i=0;i<frames;i++)writer.Write((short)(silence?0:4800*Math.Sin(i*2*Math.PI*440/rate)));
        }
        WriteWave(false);
        string Hash(string p)=>Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(p)));
        var original=Hash(wav);
        var processor=new CreatorAudio(ffmpeg);
        var one=Directory.CreateDirectory(Path.Combine(root,"one")).FullName;
        var two=Directory.CreateDirectory(Path.Combine(root,"two")).FullName;
        var recipe=await processor.Remaster(wav,one,standard,original,null,null,default);
        await processor.Remaster(wav,two,standard,original,null,null,default);
        string first=Path.Combine(one,"remastered.wav");
        Require(Hash(wav)==original && Hash(first)==Hash(Path.Combine(two,"remastered.wav")),"Source immutability and bit match");
        Require(RemasterPcm.Read(wav)==RemasterPcm.Read(first),"PCM format and frame count");
        Require(recipe["verification"]!["status"]!.GetValue<string>()=="verified" &&
            File.Exists(Path.Combine(one,"provenance.json")),"Verified recipe");
        var store=new MusicStore(Path.Combine(root,"shelf"),creatorAudio:processor);
        {
            var chunks=new List<string>();
            foreach(var bytes in File.ReadAllBytes(wav).Chunk(256*1024))
                chunks.Add((await store.StageAudio(new(bytes),default)).sha256);
            var take=(await store.ImportRecording(new("Remaster fixture",chunks.ToArray()),default)).track;
            var mcp=new TheoriaCast.Music.Mcp.MusicTools(store);
            var job=mcp.RemasterTrack(take);
            Require(job.state=="queued" && await store.RunExport(default),"Queue or worker failed");
            var done=mcp.ExportJob(job.id);
            Require(done.state=="done",done.error??"Unverified queue output");
            using var catalog=TheoriaCast.Vault.Catalog.Open(Path.Combine(store.Root,"music.sqlite"),true);
            using var check=catalog.CreateCommand();
            check.CommandText="""
                SELECT count(*) FROM vault_takes t JOIN vault_lineage l ON t.asset=l.source
                JOIN vault_assets a ON a.id=l.output JOIN vault_assets r ON r.id=l.recipe
                WHERE a.kind='audio' AND r.kind='recipe' AND a.visibility='private' AND r.visibility='private'
                """;
            Require((long)check.ExecuteScalar()! == 1,"Vault take, remaster and recipe link");
            Require(store.Tracks().Any(t=>t.id==take) && store.GetTrack(take).id==take,"Vault shelf compatibility");
            using var audio=await store.RemasterAudio(job.id,default);
            using var zip=new System.IO.Compression.ZipArchive(store.ExportFile(job.id));
            Require(zip.GetEntry("remastered.wav")!=null && zip.GetEntry("provenance.json")!=null &&
                Convert.ToHexStringLower(SHA256.HashData(audio))==(string?)done.recipe!["output_sha256"],
                "Audition and recipe package");
        }
        await VaultShelfChecks.Check(root,wav,first,processor);
        var bad=Directory.CreateDirectory(Path.Combine(root,"failed")).FullName;
        try{await processor.Remaster(wav,bad,standard,"wrong",null,null,default);throw new Exception("Accepted changed source");}
        catch(InvalidDataException){}
        WriteWave(true);
        try{await processor.Remaster(wav,bad,standard,null,null,null,default);throw new Exception("Verified silence");}
        catch(InvalidDataException){}
        Require(!Directory.EnumerateFileSystemEntries(bad).Any(),"Failed exports must leave no output");
    }
}
