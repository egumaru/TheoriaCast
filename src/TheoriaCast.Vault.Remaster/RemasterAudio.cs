using System.Globalization;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TheoriaCast.Music.Api;

public sealed partial class CreatorAudio
{
    internal sealed record Loudness(double lufs,double dbtp,double lra);
    private async Task<Loudness> Measure(string[] input,CancellationToken ct)
    {
        string log=await Run(["-v","info","-nostats",..input,"-map","0:a:0","-af","loudnorm=print_format=json","-f","null","-"],null,ct);
        int a=log.LastIndexOf('{'),b=log.LastIndexOf('}');
        if(a<0 || b<a)throw new InvalidDataException("ラウドネス測定結果を取得できません。");
        using var json=JsonDocument.Parse(log[a..(b+1)]);
        double Metric(string key){
            if(!double.TryParse(json.RootElement.GetProperty(key).GetString(),NumberStyles.Float,CultureInfo.InvariantCulture,out var value)
                || !double.IsFinite(value))throw new InvalidDataException("無音または測定範囲外の音源です。");
            return value;
        }
        return new(Metric("input_i"),Metric("input_tp"),Metric("input_lra"));
    }

    private static async Task<string> AudioHash(string path,CancellationToken ct)
    {
        await using var file=File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file,ct));
    }

    internal async Task<JsonObject> Remaster(string source,string destination,RemasterSettings settings,string? expected,
        string? track,string? job,CancellationToken ct)
    {
        var p=settings.Resolve();
        string work=Directory.CreateDirectory(Path.Combine(destination,Guid.NewGuid().ToString("N"))).FullName;
        string Temp(string name)=>Path.Combine(work,name);
        try{
            string snapshot=Temp("source.wav");
            await using(var original=File.OpenRead(source))
            await using(var copy=File.Create(snapshot))await original.CopyToAsync(copy,ct);
            string hash=await AudioHash(snapshot,ct);
            if(expected!=null && !string.Equals(hash,expected,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("元音源のハッシュが一致しません。");
            var format=RemasterPcm.Read(snapshot);
            if(p.eq!.Any(band=>band.hz>=format.rate*.5))throw new InvalidDataException("EQ の中心周波数をナイキスト周波数未満に設定してください。");
            string[] Raw(string name,int rate)=>["-f","f32le","-ar",Number(rate),"-ac",Number(format.channels),"-i",Temp(name)];
            string Resample(int rate)=>"aresample="+Number(rate)+":filter_size=64:phase_shift=10:exact_rational=1";
            var before=await Measure(["-i",snapshot],ct);
            string eq=string.Join(",",new[]{"aformat=sample_fmts=dbl"}.Concat(p.eq!.Select(band=>
                $"equalizer=f={Number(band.hz)}:t=q:w={Number(band.q)}:g={Number(band.db)}:r=f64")));
            await Run(["-i",snapshot,"-map","0:a:0","-af",eq,"-f","f32le",Temp("eq.raw")],null,ct);
            double threshold=p.threshold_dbfs??Math.Clamp(before.lufs-4,-60,-8);
            double busReduction=RemasterDynamics.Bus(Temp("eq.raw"),Temp("bus.raw"),format.rate,format.channels,p,threshold,ct);
            File.Delete(Temp("eq.raw"));
            var bus=await Measure(Raw("bus.raw",format.rate),ct);
            int highRate=4*format.rate;
            await Run([..Raw("bus.raw",format.rate),"-af",Resample(highRate),"-f","f32le",Temp("oversampled.raw")],null,ct);
            File.Delete(Temp("bus.raw"));
            double target=p.target_lufs!.Value, ceiling=p.ceiling_dbtp!.Value;
            double gain=target-bus.lufs, limiterCeiling=ceiling-.12;
            string wav=Temp("remastered.wav");
            for(int pass=1;pass<=6;pass++){
                double limitReduction=RemasterDynamics.Limit(Temp("oversampled.raw"),Temp("limited.raw"),highRate,format.channels,
                    gain,limiterCeiling,p.lookahead_ms!.Value,p.limiter_release_ms!.Value,ct);
                await Run(["-y",..Raw("limited.raw",highRate),"-af",Resample(format.rate)+",atrim=end_sample="+format.frames,
                    "-map_metadata","-1","-fflags","+bitexact","-flags:a","+bitexact","-c:a",format.codec,wav],null,ct);
                var after=await Measure(["-i",wav],ct);
                if(RemasterPcm.Read(wav)!=format)throw new InvalidDataException("書き出しで PCM 形式またはフレーム数が変わりました。");
                if(Vault.Catalog.OnTarget(after.lufs,target) && after.dbtp<=ceiling){
                    string outputHash=await AudioHash(wav,ct);
                    string version=(await Run(["-version"],null,ct,true)).Split('\n')[0].Trim();
                    var recipe=JsonSerializer.SerializeToNode(new {id=job,kind="remaster",source=track??Path.GetFileName(source),
                        source_file=Path.GetFileName(source),source_sha256=hash,output_file="remastered.wav",output_sha256=outputHash,
                        conditions=new{parameters=p,runtime=new{ffmpeg=version,algorithm="atelier-remaster-v1"},format,
                            compressor=new{threshold_dbfs=threshold,release_fast_ms=p.release_ms*.65,release_slow_ms=p.release_ms*1.8,
                                peak_reduction_db=busReduction},limiter=new{oversampling=4,filter_size=64,phase_shift=10,
                                effective_ceiling_dbtp=limiterCeiling,peak_reduction_db=limitReduction},gain_db=gain,passes=pass},
                        measurements=new{before,bus,after},verification=new{status="verified",tolerance_lu=.5,
                            files=new Dictionary<string,string>{{"remastered.wav",outputHash}}}})!.AsObject();
                    await File.WriteAllTextAsync(Temp("provenance.json"),recipe.ToJsonString(new JsonSerializerOptions{WriteIndented=true}),ct);
                    File.Move(wav,Path.Combine(destination,"remastered.wav"));
                    File.Move(Temp("provenance.json"),Path.Combine(destination,"provenance.json"));
                    return recipe;
                }
                if(after.dbtp>ceiling)limiterCeiling-=after.dbtp-ceiling+.1;
                gain+=Math.Clamp(target-after.lufs,-3,3);
            }
            throw new InvalidDataException("再測定で目標 LUFS または True Peak を満たせませんでした。");
        }
        finally{Directory.Delete(work,true);}
    }

    internal async Task<(double Lufs,double Peak)> Recheck(string path,CancellationToken ct)
    {
        var measured=await Measure(["-i",path],ct);
        return (measured.lufs,measured.dbtp);
    }

    internal static async Task RemasterCommand(string[] args,CancellationToken ct)
    {
        var option=args.LastOrDefault();
        Vault.Replacement? replace=null;
        if(option?.StartsWith("--replace=",StringComparison.Ordinal)==true)
        {
            replace=new(Vault.Catalog.Digest(option["--replace=".Length..]),"CLIで原盤の版を明示的に差し替え");
            args=args[..^1];
        }
        if(args.Length is <2 or >4)throw new ArgumentException("remaster <source.wav> <new directory> [gentle|standard|strong|settings.json] [ffmpeg] [--replace=previous-sha256]");
        var dest=Path.GetFullPath(args[1]);
        if(Directory.Exists(dest)||File.Exists(dest))throw new IOException("A new output directory is required.");
        string preset=args.ElementAtOrDefault(2)??"standard";
        var settings=preset.EndsWith(".json",StringComparison.OrdinalIgnoreCase)
            ?JsonSerializer.Deserialize<RemasterSettings>(await File.ReadAllTextAsync(preset,ct))??throw new ArgumentException("Empty settings.")
            :new RemasterSettings(preset);
        var job=await Vault.Catalog.BeginDirectory(args[0],dest,replace,ct);
        var processor=new CreatorAudio(args.ElementAtOrDefault(3)??"ffmpeg");
        var stage=Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(dest)!, ".remaster-"+Guid.NewGuid().ToString("N"))).FullName;
        try {
            var recipe=await processor.Remaster(args[0],stage,settings,job.Source.Fingerprint.Sha256,null,null,ct);
            await Vault.Catalog.CommitDirectory(job,stage,processor.Recheck,ct);
            Console.WriteLine(recipe["measurements"]!.ToJsonString());
        }finally{if(Directory.Exists(stage))Directory.Delete(stage,true);}
    }

    private readonly string ffmpeg;
    public CreatorAudio(string ffmpeg) { this.ffmpeg=ffmpeg; }
    private static string Number(double value)=>value.ToString("0.########",CultureInfo.InvariantCulture);
    private async Task<string> Run(string[] args,Stream? output,CancellationToken ct,bool version=false)
    {
        var info=new ProcessStartInfo(ffmpeg){UseShellExecute=false,CreateNoWindow=true};
        foreach(var arg in (string[])["-hide_banner","-nostdin","-v","error","-threads","2",..args])
            info.ArgumentList.Add(arg);
        info.RedirectStandardError=info.RedirectStandardOutput=true;
        using var process=Process.Start(info)??throw new IOException("FFmpeg could not start.");
        try
        {
            var stderr=process.StandardError.ReadToEndAsync(ct);
            var stdout=version?process.StandardOutput.ReadToEndAsync(ct):null;
            var copy=stdout==null?process.StandardOutput.BaseStream.CopyToAsync(output??Stream.Null,ct):Task.CompletedTask;
            await Task.WhenAll(copy,process.WaitForExitAsync(ct));
            var text=await stderr;
            if (process.ExitCode!=0) throw new InvalidDataException("FFmpeg が音声を書き出せませんでした。");
            return stdout==null?text:await stdout;
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree:true);await process.WaitForExitAsync(); }
        }
    }

}
