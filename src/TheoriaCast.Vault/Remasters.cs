using System.IO.Compression;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace TheoriaCast.Vault;

public sealed record MasterPair(Receipt Output, Receipt Recipe, string SourceHash);
public delegate Task<(double Lufs,double Peak)> Remeasure(string path,CancellationToken ct);
public sealed record MasterJob(string Database,Location Destination,string Directory,string SourceRoot,Receipt Source);

public sealed partial class Catalog
{
    // FFmpeg reports decimal measurements. Compare inclusive decimal edges even across
    // a binary exponent boundary, for example -16.1 versus -15.6.
    public static bool OnTarget(double measured,double target) => Within(measured,target,0.5m);
    static bool Within(double a,double b,decimal limit)
    {
        // Recover the decimal spelling used in JSON. Direct double-to-decimal
        // conversion can retain binary noise at an inclusive boundary.
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        const System.Globalization.NumberStyles style = System.Globalization.NumberStyles.Float;
        return double.IsFinite(a) && double.IsFinite(b) && Math.Abs(a-b)<1 &&
            decimal.TryParse(a.ToString("R",culture),style,culture,out var left) &&
            decimal.TryParse(b.ToString("R",culture),style,culture,out var right) &&
            Math.Abs(left-right)<=limit;
    }

    public static async Task<MasterPair> InspectMaster(string physicalPath,Location destination,
        string title,Remeasure measure,CancellationToken ct)
    {
        const string wav="remastered.wav", recipe="provenance.json";
        bool packed=File.Exists(physicalPath);
        using var zip=packed ? ZipFile.OpenRead(physicalPath) : null;
        if(zip!=null && (zip.Entries.Count(e=>e.FullName==wav)!=1 || zip.Entries.Count(e=>e.FullName==recipe)!=1))
            throw new InvalidDataException("Missing or duplicate master entry.");
        Stream OpenPart(string name) => zip==null ? File.OpenRead(Path.Combine(physicalPath,name))
            : (zip.GetEntry(name)??throw new InvalidDataException()).Open();
        Location Part(string name) => packed ? destination with { Member=name }
            : destination with { Key=destination.Key+"/"+name };
        using var audio=OpenPart(wav);
        using var json=OpenPart(recipe);
        using var bytes=new MemoryStream();
        var recipeHash=await Storage.Hash(json,ct,bytes,4*1024*1024);
        var data=JsonNode.Parse(bytes.ToArray()) ?? throw new InvalidDataException();
        var fp=await Storage.Hash(audio,ct);
        var after=data["measurements"]?["after"];
        var settings=data["conditions"]?["parameters"];
        static bool Number(JsonNode? n,out double d)
        {
            d=0;
            return n is JsonValue value && value.TryGetValue(out d) && double.IsFinite(d);
        }
        static string Sha(JsonNode? n) => n is JsonValue value && value.TryGetValue<string>(out var s)
            && s.Length==64 && s.All(char.IsAsciiHexDigit) ? s.ToLowerInvariant()
            : throw new InvalidDataException("Invalid digest.");
        var sha=Sha(data["source_sha256"]);
        if ((string?)data["verification"]?["status"]!="verified" || (string?)data["kind"]!="remaster"
            || Sha(data["output_sha256"])!=fp.Sha256 || Sha(data["verification"]?["files"]?[wav])!=fp.Sha256
            || !Number(after?["dbtp"],out var peak) || !Number(settings?["ceiling_dbtp"],out var ceiling)
            || !Number(after?["lufs"],out var lufs) || !Number(settings?["target_lufs"],out var target)
            || peak>ceiling || !OnTarget(lufs,target))
            throw new InvalidDataException("Unverified master.");
        // Run a fresh measurement on the exact bytes being registered, including packaged output.
        var temp=packed?Directory.CreateTempSubdirectory("vault-audit-"):null;
        try
        {
            var path=Path.Combine(temp?.FullName??physicalPath,wav);
            if(temp!=null)zip!.GetEntry(wav)!.ExtractToFile(path);
            using var locked=File.OpenRead(path);
            var actual=await measure(path,ct);
            if(!double.IsFinite(actual.Lufs) || !double.IsFinite(actual.Peak) || actual.Peak>ceiling
                || !OnTarget(actual.Lufs,target) || !Within(actual.Lufs,lufs,.01m) || !Within(actual.Peak,peak,.01m)
                || await Storage.Hash(locked,ct)!=fp)
                throw new InvalidDataException("Independent measurement failed.");
        }
        finally {temp?.Delete(true);}
        var info=new Evidence(Method:"remaster",Decision:"verified");
        return new(new(new(title,"audio",Part(wav),info),fp),
            new(new(title+" (recipe)","recipe",Part(recipe),info),recipeHash),sha);
    }

    public static Receipt AutoSource(string title,Location loc,Fingerprint fp) =>
        new(new(title,"audio",loc,new(Method:"リマスタジョブ開始時に自動登録")),fp);

    public string Link(MasterPair pair,SqliteTransaction tx,Receipt? original=null)
    {
        var sha=Digest(pair.SourceHash);
        if(original!=null) Require(Digest(original.Fingerprint.Sha256)==sha);
        var source=Rows("SELECT id FROM vault_assets WHERE sha=$p0",r=>r.GetString(0),sha).SingleOrDefault();
        if(source==null)
        {
            if(original==null)throw new InvalidDataException("Missing verified source receipt.");
            source=Attach(original,tx);
        }
        var output=Attach(pair.Output,tx);
        var recipe=Attach(pair.Recipe,tx);
        Run("INSERT OR IGNORE INTO vault_lineage(output,source,recipe) VALUES($p0,$p1,$p2)",output,source,recipe);
        return output;
    }

    public static async Task<MasterJob> BeginDirectory(string source,string dest,Replacement? replace,CancellationToken ct)
    {
        source=Path.GetFullPath(source);
        if(string.IsNullOrWhiteSpace(dest))throw new ArgumentException("Empty output directory.");
        dest=Path.TrimEndingDirectorySeparator(Path.GetFullPath(dest));
        var root=Path.GetDirectoryName(dest)??throw new ArgumentException("Missing destination parent.");
        Require(!File.Exists(dest) && !Directory.Exists(dest));
        var path=Path.GetFullPath(Environment.GetEnvironmentVariable("THEORIACAST_VAULT_DB")??Path.Combine(root,"vault.sqlite"));
        var mount=Environment.GetEnvironmentVariable("THEORIACAST_VAULT_MOUNT")??"exports";
        var sourceRoot=Path.GetFullPath(Environment.GetEnvironmentVariable("THEORIACAST_VAULT_SOURCE")??Path.GetDirectoryName(source)!);
        var outputRoot=Path.GetFullPath(Environment.GetEnvironmentVariable("THEORIACAST_VAULT_OUTPUT")??root);
        var destination=new Location("local",Path.GetRelativePath(outputRoot,dest).Replace('\\','/'),mount);
        var input=new Location("local",Path.GetRelativePath(sourceRoot,source).Replace('\\','/'),mount+"-source");
        Storage.Validate(destination);
        Storage.Validate(input);
        Storage.Validate(destination with { Key=destination.Key+"/remastered.wav" });
        using var storage=new Storage(new Dictionary<string,string>{{input.Mount,sourceRoot},{mount,outputRoot}},_=>null);
        input=storage.Canonical(input);
        Directory.CreateDirectory(root);
        storage.CheckMount(mount);
        if(Path.GetRelativePath(outputRoot,root)!=".")
        {
            var parent=storage.Local(destination with {Key=Path.GetRelativePath(outputRoot,root).Replace('\\','/')});
            destination=destination with {Key=parent.Location.Key+"/"+Path.GetFileName(dest)};
        }
        using var db=Open(path);
        var catalog=new Catalog(db);
        var fp=await storage.Measure(input,ct);
        var receipt=AutoSource(Path.GetFileNameWithoutExtension(source),input,fp);
        using var tx=db.BeginTransaction();
        receipt=receipt with {Asset=receipt.Asset with {Replace=replace}};
        catalog.Attach(receipt,tx);
        // Check the expected old hash now. Only commit a replacement with its verified output.
        if(replace==null)tx.Commit();
        else tx.Rollback();
        return new(path,destination,dest,sourceRoot,receipt);
    }

    public static async Task CommitDirectory(MasterJob job,string stage,Remeasure measure,CancellationToken ct)
    {
        var input=job.Source.Asset.Location;
        using var storage=new Storage(new Dictionary<string,string>{{input.Mount,job.SourceRoot}},_=>null);
        var pair=await InspectMaster(stage,job.Destination,job.Source.Asset.Title+" (remaster)",measure,ct);
        if(await storage.Measure(input,ct)!=job.Source.Fingerprint)throw new InvalidDataException("Source changed.");
        using var db=Open(job.Database);
        using var tx=db.BeginTransaction();
        var catalog=new Catalog(db);
        catalog.Attach(job.Source,tx);
        catalog.Link(pair,tx,job.Source);
        ct.ThrowIfCancellationRequested();
        Directory.Move(stage,job.Directory);
        try { tx.Commit(); }
        catch { Directory.Move(job.Directory,stage); throw; }
    }
}
