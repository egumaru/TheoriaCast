using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TheoriaCast.Vault;

public sealed record Location(string Store, string Key, string Mount = "", string Member = "");
public sealed record Evidence(string Model = "", string Method = "", string Decision = "");
public sealed record Registration(string Title, string Kind, Location Location, Evidence? Provenance = null,
    string License = "unverified", bool Primary = false);
public sealed record Filter(string? Query = null, string? Kind = null, string? Status = null, string? Store = null,
    string? License = null, string? Model = null, int Limit = 20, int Offset = 0);
public sealed record Record(string Id, string Title, string Kind, string Sha256, long Bytes, Evidence Provenance,
    string License, string Status, string Visibility);
public sealed record Approval(string PublicTitle, string Slug, string Method = "withheld");
public sealed record Fingerprint(string Sha256, long Bytes);
public sealed record Receipt(Registration Asset, Fingerprint Fingerprint);
public sealed record LicenseInfo(string Reference, string Summary);

public sealed partial class Catalog(SqliteConnection db)
{
    public static SqliteConnection Open(string path, bool readOnly = false)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = Path.GetFullPath(path), ForeignKeys = true, Pooling = false,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate
        }.ToString());
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = readOnly ? "PRAGMA query_only=ON" : Schema;
        cmd.ExecuteNonQuery();
        return connection;
    }

    public const string Schema = """
        CREATE TABLE IF NOT EXISTS vault_assets(
          id TEXT PRIMARY KEY, title TEXT NOT NULL, kind TEXT NOT NULL, sha TEXT UNIQUE NOT NULL, bytes INTEGER NOT NULL,
          evidence TEXT NOT NULL, license TEXT NOT NULL, status TEXT NOT NULL DEFAULT 'unreviewed',
          visibility TEXT NOT NULL DEFAULT 'private', public_title TEXT, slug TEXT UNIQUE, method TEXT,
          CHECK (visibility='private' OR (visibility='public' AND status='published' AND
            public_title IS NOT NULL AND slug IS NOT NULL AND method IS NOT NULL AND license='egumarumusic')));
        CREATE TABLE IF NOT EXISTS vault_locations(
          asset TEXT REFERENCES vault_assets(id) NOT NULL, store TEXT NOT NULL, locator TEXT NOT NULL,
          mount TEXT NOT NULL, member TEXT NOT NULL, preferred INTEGER NOT NULL DEFAULT 0,
          PRIMARY KEY(store,locator,mount,member));
        CREATE INDEX IF NOT EXISTS vault_by_asset ON vault_locations(asset);
        CREATE UNIQUE INDEX IF NOT EXISTS vault_master ON vault_locations(asset) WHERE preferred=1;
        CREATE TABLE IF NOT EXISTS vault_lineage(
          output TEXT NOT NULL REFERENCES vault_assets(id), source TEXT NOT NULL REFERENCES vault_assets(id),
          recipe TEXT NOT NULL REFERENCES vault_assets(id), PRIMARY KEY(output,source,recipe));
        CREATE TABLE IF NOT EXISTS vault_site(
          slug TEXT PRIMARY KEY,title TEXT NOT NULL,full_asset TEXT REFERENCES vault_assets(id),
          preview TEXT REFERENCES vault_assets(id),genre TEXT,category TEXT);
        CREATE INDEX IF NOT EXISTS vault_site_full ON vault_site(full_asset);
        CREATE INDEX IF NOT EXISTS vault_site_preview ON vault_site(preview);
        CREATE VIEW IF NOT EXISTS vault_public AS
          SELECT public_title AS title,kind,slug,license,method FROM vault_assets
          WHERE visibility='public' AND status='published' AND license='egumarumusic'
            AND kind IN ('audio','video','image') AND method IN ('withheld','remaster','original','edit');
        """;

    SqliteCommand Command(string sql, params object?[] args)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (int i=0;i<args.Length;i++) cmd.Parameters.AddWithValue("$p"+i,args[i] ?? DBNull.Value);
        return cmd;
    }
    void Run(string sql, params object?[] args)
    {
        using var cmd = Command(sql,args);
        cmd.ExecuteNonQuery();
    }
    List<T> Rows<T>(string sql, Func<SqliteDataReader,T> convert, params object?[] args)
    {
        using var cmd = Command(sql,args);
        using var reader = cmd.ExecuteReader();
        var results = new List<T>();
        while(reader.Read()) results.Add(convert(reader));
        return results;
    }

    static void Require(bool allowed)
    {
        if(!allowed) throw new ArgumentException("Invalid catalog data.");
    }
    public static LicenseInfo Terms(string code) => code switch {
        "egumarumusic" => new("https://music.egumaru.info/license/", "素材単体での再配布不可。用途別の許諾条件は公式規約を確認してください。"),
        _ => new("unverified","利用条件未確認。利用前に権利者の確認が必要です。")
    };

    // Trusted storage receipts only. The caller owns the transaction.
    public string Attach(Receipt receipt, SqliteTransaction tx)
    {
        Require(tx.Connection==db);
        var (a,fp) = receipt;
        var l = a.Location;
        Storage.Validate(l);
        Require(a.Title.Trim().Length is >0 and <=512 && a.Kind is "audio" or "video" or "image" or "document" or "recipe" or "archive");
        Require(a.Provenance is null or {Model.Length:<=1024, Method.Length:<=2048, Decision.Length:<=4096});
        Require(fp.Bytes>=0 && Regex.IsMatch(fp.Sha256,@"\A[0-9a-f]{64}\z") && a.License is "unverified" or "egumarumusic");
        Run("""
          INSERT INTO vault_assets(id,title,kind,sha,bytes,evidence,license)
          VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6) ON CONFLICT(sha) DO NOTHING
          """,Guid.NewGuid().ToString("N"),a.Title,a.Kind,fp.Sha256,fp.Bytes,JsonSerializer.Serialize(a.Provenance ?? new()),a.License);
        var id = Rows("SELECT id FROM vault_assets WHERE sha=$p0 AND bytes=$p1",r=>r.GetString(0),fp.Sha256,fp.Bytes).Single();
        Run("""
          INSERT INTO vault_locations(asset,store,locator,mount,member)
          VALUES($p0,$p1,$p2,$p3,$p4) ON CONFLICT(store,locator,mount,member) DO NOTHING
          """,id,l.Store,l.Key,l.Mount,l.Member);
        var owner=Rows("SELECT asset FROM vault_locations WHERE store=$p0 AND locator=$p1 AND mount=$p2 AND member=$p3",
            r=>r.GetString(0),l.Store,l.Key,l.Mount,l.Member).Single();
        Require(id==owner);
        if(a.Primary) Run("UPDATE vault_locations SET preferred=0 WHERE asset=$p0",id);
        Run("""
          UPDATE vault_locations SET preferred=1 WHERE asset=$p0 AND store=$p1 AND locator=$p2 AND mount=$p3 AND member=$p4
          AND NOT EXISTS(SELECT 1 FROM vault_locations WHERE asset=$p0 AND preferred=1)
          """,id,l.Store,l.Key,l.Mount,l.Member);
        return id;
    }
    public async Task<string> Register(Registration data, Storage storage, CancellationToken ct)
    {
        var fp = await storage.Measure(data.Location,ct);
        using var tx = db.BeginTransaction();
        var id = Attach(new(data,fp),tx);
        tx.Commit();
        return id;
    }
    public void Update(string id,string status,Approval? publication = null,string? license = null,Evidence? provenance = null)
    {
        Require(status is "unreviewed" or "reviewed" or "adopted" or "published" or "hold" or "rejected");
        Require(license is null or "unverified" or "egumarumusic");
        Require(provenance is null or {Model.Length:<=1024, Method.Length:<=2048, Decision.Length:<=4096});
        using var tx = db.BeginTransaction();
        var asset = Find(id) ?? throw new KeyNotFoundException();
        if(publication is not null)
            Require(status=="published" && (license??asset.License)=="egumarumusic" && Safe(publication,asset.Kind));
        Run("""
          UPDATE vault_assets SET status=$p1, visibility=$p2,public_title=$p3,slug=$p4,method=$p5,
          license=COALESCE($p6,license),evidence=COALESCE($p7,evidence) WHERE id=$p0
          """,id,status,publication==null?"private":"public",publication?.PublicTitle,publication?.Slug,publication?.Method,
            license,provenance==null?null:JsonSerializer.Serialize(provenance));
        tx.Commit();
    }
}
