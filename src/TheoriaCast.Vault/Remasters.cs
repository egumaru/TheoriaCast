using System.IO.Compression;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace TheoriaCast.Vault;

public sealed record MasterPair(Receipt Output, Receipt Recipe, string SourceHash);

public sealed partial class Catalog
{
    public static async Task<MasterPair> InspectMaster(string physicalPath,Location destination,
        string title,CancellationToken ct,string wav="remastered.wav",string recipe="provenance.json")
    {
        bool packed=File.Exists(physicalPath);
        using var zip=packed ? ZipFile.OpenRead(physicalPath) : null;
        Stream OpenPart(string name) => zip==null ? File.OpenRead(Path.Combine(physicalPath,name))
            : (zip.GetEntry(name)??throw new InvalidDataException()).Open();
        Location Part(string name) => packed ? destination with { Member=name }
            : destination with { Key=destination.Key+"/"+name };
        using var audio=OpenPart(wav);
        using var json=OpenPart(recipe);
        using var bytes=new MemoryStream();
        var recipeHash=await Storage.Hash(json,ct,bytes);
        var data=JsonNode.Parse(bytes.ToArray()) ?? throw new InvalidDataException();
        var fp=await Storage.Hash(audio,ct);
        var after=data["measurements"]?["after"];
        var settings=data["conditions"]?["parameters"];
        static bool Number(JsonNode? n,out double d)
        {
            d=0;
            return n is JsonValue value && value.TryGetValue(out d) && double.IsFinite(d);
        }
        if ((string?)data["verification"]?["status"]!="verified" || (string?)data["kind"]!="remaster"
            || (string?)data["output_sha256"]!=fp.Sha256 || (string?)data["source_sha256"] is not string sha
            || !Number(after?["dbtp"],out var peak) || !Number(settings?["ceiling_dbtp"],out var ceiling)
            || !Number(after?["lufs"],out var lufs) || !Number(settings?["target_lufs"],out var target)
            || peak>ceiling || Math.Abs(lufs-target)>0.5)
            throw new InvalidDataException("Unverified master.");
        var info=new Evidence(Method:"remaster",Decision:"verified");
        return new(new(new(title,"audio",Part(wav),info),fp),
            new(new(title+" (recipe)","recipe",Part(recipe),info),recipeHash),sha);
    }

    public string Link(MasterPair pair,SqliteTransaction tx)
    {
        var source=Rows("SELECT id FROM vault_assets WHERE sha=$p0",r=>r.GetString(0),pair.SourceHash).Single();
        var output=Attach(pair.Output,tx);
        var recipe=Attach(pair.Recipe,tx);
        Run("INSERT OR IGNORE INTO vault_lineage(output,source,recipe) VALUES($p0,$p1,$p2)",output,source,recipe);
        return output;
    }

    // CLI roots are bound by the operator. A missing binding leaves references private and unavailable.
    public static async Task CommitDirectory(string source,string stage,string dest,CancellationToken ct)
    {
        var root=Path.GetDirectoryName(dest)!;
        var path=Environment.GetEnvironmentVariable("THEORIACAST_VAULT_DB") ?? Path.Combine(root,"vault.sqlite");
        using var db=Open(path);
        var catalog=new Catalog(db);
        var mount=Environment.GetEnvironmentVariable("THEORIACAST_VAULT_MOUNT") ?? "exports";
        var sourceRoot=Environment.GetEnvironmentVariable("THEORIACAST_VAULT_SOURCE") ?? Path.GetDirectoryName(Path.GetFullPath(source))!;
        var outputRoot=Environment.GetEnvironmentVariable("THEORIACAST_VAULT_OUTPUT") ?? root;
        var destination=new Location("local",Path.GetRelativePath(outputRoot,dest).Replace('\\','/'),mount);
        var input=new Location("local",Path.GetRelativePath(sourceRoot,source).Replace('\\','/'),mount+"-source");
        var title=Path.GetFileNameWithoutExtension(source);
        var pair=await InspectMaster(stage,destination,title+" (remaster)",ct);
        using var storage=new Storage(new Dictionary<string,string>{{input.Mount,sourceRoot}},_=>null);
        var fp=await storage.Measure(input,ct);
        if (fp.Sha256!=pair.SourceHash) throw new InvalidDataException("Source changed.");
        using var tx=db.BeginTransaction();
        catalog.Attach(new(new(title,"audio",input),fp),tx);
        catalog.Link(pair,tx);
        ct.ThrowIfCancellationRequested();
        Directory.Move(stage,dest);
        try { tx.Commit(); }
        catch { Directory.Move(dest,stage); throw; }
    }
}
