using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TheoriaCast.Vault;

public sealed record Location(string Store, string Key, string Mount = "", string Member = "");
public sealed record Evidence(string Model = "", string Method = "", string Decision = "");
public sealed record Replacement(string PreviousSha256,string Reason);
public sealed record Registration(string Title, string Kind, Location Location, Evidence? Provenance = null,
    string License = "unverified", bool Primary = false, Replacement? Replace = null);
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
        try
        {
            connection.Open();
            var catalog=new Catalog(connection);
            if(readOnly)
            {
                catalog.Run("PRAGMA query_only=ON");
                Require(catalog.Version("catalog")==CurrentVersion);
            }
            else
            {
                using var tx=connection.BeginTransaction();
                catalog.Migrate(tx);
                tx.Commit();
            }
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    const int CurrentVersion=4;
    int Version(string part) => Rows("SELECT version FROM vault_schema WHERE part=$p0",r=>r.GetInt32(0),part).SingleOrDefault();
    public void Migrate(SqliteTransaction tx)
    {
        Require(tx.Connection==db);
        Run(Schema);
        MigrateView("catalog",CurrentVersion,PublicView,tx);
    }
    public void MigrateView(string part,int version,string definition,SqliteTransaction tx)
    {
        Require(tx.Connection==db);
        int prior=Version(part);
        Require(prior<=version);
        if(prior==version)return;
        Run(definition);
        Run("INSERT OR REPLACE INTO vault_schema VALUES($p0,$p1)",part,version);
    }
    const string Schema = """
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
        CREATE TABLE IF NOT EXISTS vault_site_absent(slug TEXT PRIMARY KEY REFERENCES vault_site(slug) ON DELETE CASCADE);
        CREATE TABLE IF NOT EXISTS vault_schema(part TEXT PRIMARY KEY, version INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS vault_changes(
          event INTEGER PRIMARY KEY, old_sha TEXT NOT NULL, new_sha TEXT NOT NULL, store TEXT NOT NULL,
          locator TEXT NOT NULL, mount TEXT NOT NULL, member TEXT NOT NULL, reason TEXT NOT NULL,
          created TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
        CREATE TABLE IF NOT EXISTS vault_site_log(
          batch TEXT NOT NULL, item INTEGER NOT NULL, slug TEXT, outcome TEXT NOT NULL, reason TEXT,
          created TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, PRIMARY KEY(batch,item));
        """;
    const string PublicView = """
        DROP VIEW IF EXISTS vault_public;
        DROP VIEW IF EXISTS vault_listed;
        CREATE VIEW vault_listed AS
          SELECT s.slug,master.id AS full_asset,sample.id AS preview
          FROM vault_site s
          LEFT JOIN vault_assets AS master ON master.id=s.full_asset AND master.status IN ('adopted','published')
          LEFT JOIN vault_assets AS sample ON sample.id=s.preview AND sample.status IN ('adopted','published')
          WHERE (master.id IS NOT NULL OR sample.id IS NOT NULL)
            AND NOT EXISTS(SELECT 1 FROM vault_site_absent x WHERE x.slug=s.slug);
        CREATE VIEW vault_public AS
          SELECT public_title AS title,kind,slug,license,method FROM vault_assets
          WHERE visibility='public' AND status='published' AND license='egumarumusic'
            AND EXISTS(SELECT 1 FROM vault_listed s WHERE s.slug=vault_assets.slug AND vault_assets.id IN (s.full_asset,s.preview))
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

    public static string Digest(string sha)
    {
        Require(sha is {Length:64} && sha.All(char.IsAsciiHexDigit));
        return sha.ToLowerInvariant();
    }

    public string? LocationHash(Location location) => Lookup(location).Sha;

    (string? Id,string? Sha,string? Key) Lookup(Location l)
    {
        Storage.Validate(l);
        bool windows=OperatingSystem.IsWindows() && l.Store=="local";
        if(windows)db.CreateCollation("vault_path",StringComparer.OrdinalIgnoreCase.Compare);
        var match=windows?" COLLATE vault_path":"";
        return Rows("""
            SELECT v.asset,a.sha,v.locator FROM vault_locations v JOIN vault_assets a ON a.id=v.asset
            WHERE v.store=$p0 AND v.mount=$p1 AND v.member=$p2 AND v.locator=$p3
            """+match,r=>(Id:r.GetString(0),Sha:r.GetString(1),Key:r.GetString(2)),l.Store,l.Mount,l.Member,l.Key)
            .SingleOrDefault();
    }

    // Trusted storage receipts only. The caller owns the transaction.
    public string Attach(Receipt receipt, SqliteTransaction tx)
    {
        Require(tx.Connection==db);
        var (a,fp) = receipt;
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(fp);
        ArgumentNullException.ThrowIfNull(a.Location);
        var l=a.Location;
        var old=Lookup(l);
        fp=fp with { Sha256=Digest(fp.Sha256) };
        bool changed=old.Id!=null && old.Sha!=fp.Sha256;
        if(a.Replace is {} swap)
        {
            var previous=Digest(swap.PreviousSha256);
            // Replaying a successful replacement must not revoke the new asset or duplicate its history.
            Require(old.Id!=null && (!changed || previous==old.Sha) && swap.Reason?.Trim().Length is >0 and <=256);
        }
        else Require(!changed);
        Require(a.Title?.Trim().Length is >0 and <=512 && a.Kind is "audio" or "video" or "image" or "document" or "recipe" or "archive");
        Require(a.Provenance is null or {Model.Length:<=1024, Method.Length:<=2048, Decision.Length:<=4096});
        Require(fp.Bytes>=0 && Regex.IsMatch(fp.Sha256,@"\A[0-9a-f]{64}\z") && a.License is "unverified" or "egumarumusic");
        Run("""
          INSERT INTO vault_assets(id,title,kind,sha,bytes,evidence,license)
          VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6) ON CONFLICT(sha) DO NOTHING
          """,Guid.NewGuid().ToString("N"),a.Title,a.Kind,fp.Sha256,fp.Bytes,JsonSerializer.Serialize(a.Provenance ?? new()),a.License);
        var id = Rows("SELECT id FROM vault_assets WHERE sha=$p0 AND bytes=$p1",r=>r.GetString(0),fp.Sha256,fp.Bytes).Single();
        if(changed)
        {
            Run("""
              INSERT INTO vault_changes(old_sha,new_sha,store,locator,mount,member,reason)
              VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6)
              """,old.Sha,fp.Sha256,l.Store,l.Key,l.Mount,l.Member,a.Replace!.Reason);
            Run("DELETE FROM vault_locations WHERE store=$p0 AND locator=$p1 AND mount=$p2 AND member=$p3",
                l.Store,old.Key,l.Mount,l.Member);
            Run("""
                UPDATE vault_locations SET preferred=1 WHERE rowid=(
                  SELECT rowid FROM vault_locations WHERE asset=$p0 ORDER BY preferred DESC,rowid LIMIT 1)
                """,old.Id);
            Revoke(old.Id!);
        }
        else if(old.Id!=null && old.Key!=l.Key)
            Run("UPDATE vault_locations SET locator=$p0 WHERE store=$p1 AND locator=$p2 AND mount=$p3 AND member=$p4",
                l.Key,l.Store,old.Key,l.Mount,l.Member);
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
    void Revoke(string id) => Run("""
        UPDATE vault_assets SET visibility='private', public_title=NULL, slug=NULL, method=NULL WHERE id=$p0
        """,id);
    public async Task<string> Register(Registration data, Storage storage, CancellationToken ct)
    {
        data=data with {Location=storage.Canonical(data.Location)};
        var fp = await storage.Measure(data.Location,ct);
        using var tx = db.BeginTransaction();
        var id = Attach(new(data,fp),tx);
        tx.Commit();
        return id;
    }
    public bool Differs(string id,Registration requested)
    {
        var saved=Find(id)??throw new KeyNotFoundException();
        return saved.Title!=requested.Title || saved.Kind!=requested.Kind || saved.License!=requested.License
            || saved.Provenance!=(requested.Provenance??new Evidence());
    }
    public void Update(string id,string status,Approval? publication = null,string? license = null,Evidence? provenance = null)
    {
        Require(status is "unreviewed" or "reviewed" or "adopted" or "published" or "hold" or "rejected");
        Require(license is null or "unverified" or "egumarumusic");
        Require(provenance is null or {Model.Length:<=1024, Method.Length:<=2048, Decision.Length:<=4096});
        using var tx = db.BeginTransaction();
        var asset = Find(id) ?? throw new KeyNotFoundException();
        if(publication is not null)
        {
            Require(status=="published" && license==null && asset.License=="egumarumusic"
                && asset.Status is "adopted" or "published" && Safe(publication,asset.Kind));
            Require(Rows("SELECT 1 FROM vault_listed WHERE slug=$p0 AND $p1 IN (full_asset,preview)",
                r=>r.GetInt32(0),publication.Slug,id).Count==1);
        }
        Run("""
          UPDATE vault_assets SET status=$p1, visibility=$p2,public_title=$p3,slug=$p4,method=$p5,
          license=COALESCE($p6,license),evidence=COALESCE($p7,evidence) WHERE id=$p0
          """,id,status,publication==null?"private":"public",publication?.PublicTitle,publication?.Slug,publication?.Method,
            license,provenance==null?null:JsonSerializer.Serialize(provenance));
        tx.Commit();
    }
}
