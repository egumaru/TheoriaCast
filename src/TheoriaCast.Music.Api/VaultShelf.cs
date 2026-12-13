using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using TheoriaCast.Vault;

namespace TheoriaCast.Music.Api;

public sealed partial class MusicStore
{
    private void PrepareShelf(SqliteConnection db,SqliteTransaction tx)
    {
        var catalog=new Catalog(db);
        catalog.Migrate(tx);
        Run(db,"""
            CREATE TABLE IF NOT EXISTS vault_takes(track TEXT PRIMARY KEY,asset TEXT NOT NULL REFERENCES vault_assets(id));
            CREATE TABLE IF NOT EXISTS vault_index(
              track TEXT PRIMARY KEY,state TEXT NOT NULL,path TEXT,bytes INTEGER,mtime INTEGER,sha TEXT,
              reason TEXT,indexed_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
            CREATE TABLE IF NOT EXISTS vault_atelier_assets(asset TEXT PRIMARY KEY);
            """);
        catalog.MigrateView("shelf",2,"""
            DROP VIEW IF EXISTS vault_shelf;
            CREATE VIEW vault_shelf AS
              SELECT t.id,COALESCE(t.title,t.id) AS title,COALESCE(t.folder,'') AS folder,
                     CASE WHEN json_valid(t.origin) THEN t.origin ELSE '{}' END AS origin,
                     t.status,t.favorite,t.rowid AS ordinal,
                     COALESCE(i.state,'pending') AS vault_state
              FROM tracks t LEFT JOIN vault_index i ON t.id=i.track;
            """,tx);
        foreach(var id in Read(db,"SELECT id FROM tracks",r=>r.GetString(0)))IndexTake(db,tx,id);
    }

    static void IndexState(SqliteConnection db,string id,string state,string reason="",string? path=null,
        long? bytes=null,long? modified=null,string? sha=null)
    {
        Run(db,"""
            INSERT OR REPLACE INTO vault_index(track,state,path,bytes,mtime,sha,reason)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6)
            """,id,state,path,bytes,modified,sha,reason);
        if(state!="ready")Run(db,"DELETE FROM vault_takes WHERE track=$p0",id);
    }

    private void IndexTake(SqliteConnection db,SqliteTransaction tx,string id,string? stage=null)
    {
        tx.Save("take_index");
        try
        {
            var row=Read(db,"SELECT title,folder,origin,status FROM tracks WHERE id=$p0",
                r=>(title:r.GetString(0),folder:r.GetString(1),origin:r.GetString(2),status:r.GetString(3)),id).Single();
            var origin=JsonNode.Parse(row.origin);
            var location=new Location("local",row.folder.Replace('\\','/')+"/master.wav","music");
            Storage.Validate(location);
            using var files=new Storage(new Dictionary<string,string>{{"music",Root}},_=>null);
            var resolved=stage==null?files.Local(location):null;
            if(resolved!=null)location=resolved.Location;
            var wav=resolved?.Path??Path.Combine(stage!,"master.wav");
            var info=new FileInfo(wav);
            long bytes=info.Length,mtime=info.LastWriteTimeUtc.Ticks;
            var path=Path.Combine(Root,location.Key);
            var sha=Value(db,"SELECT sha FROM vault_index WHERE track=$p0 AND path=$p1 AND bytes=$p2 AND mtime=$p3",
                id,path,bytes,mtime) as string;
            bool cached=sha!=null;
            if(!cached)
            {
                try
                {
                    using var stream=File.OpenRead(wav);
                    sha=Convert.ToHexStringLower(SHA256.HashData(stream));
                    info.Refresh();
                    if(info.Length!=bytes || info.LastWriteTimeUtc.Ticks!=mtime)throw new IOException();
                }
                catch(IOException) when(resolved?.Placeholder==true){throw new PlaceholderUnavailableException();}
            }
            if(origin?["sha256"] is {} known && !string.Equals(known.ToString(),sha,StringComparison.OrdinalIgnoreCase))
            {
                IndexState(db,id,"mismatch","origin_hash",path,bytes,mtime,sha);
                return;
            }
            if(cached && Value(db,"""
              SELECT 1 FROM vault_takes t JOIN vault_assets a ON a.id=t.asset JOIN vault_locations v ON v.asset=t.asset
              WHERE t.track=$p0 AND a.sha=$p1 AND v.locator=$p2 AND v.mount='music' AND v.member=''
              """,id,sha,location.Key)!=null)return;
            var model=origin?["model"] is JsonValue value && value.TryGetValue<string>(out var name)
                && name.Length<=1024 ? name:"";
            var evidence=new Evidence(model,"atelier",row.status);
            var receipt=new Receipt(new(row.title,"audio",location,evidence),new(sha!,bytes));
            AttachTake(db,tx,id,receipt);
            IndexState(db,id,"ready","",path,bytes,mtime,sha);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidOperationException or
            InvalidCastException or ArgumentException or JsonException or SqliteException or NotSupportedException)
        {
            tx.Rollback("take_index");
            IndexState(db,id,e is PlaceholderUnavailableException?"placeholder":"pending",e.GetType().Name);
        }
        finally {tx.Release("take_index");}
    }

    static void AttachTake(SqliteConnection db,SqliteTransaction tx,string id,Receipt receipt)
    {
        bool existing=Value(db,"SELECT 1 FROM vault_assets WHERE sha=$p0",receipt.Fingerprint.Sha256)!=null;
        var asset=new Catalog(db).Attach(receipt,tx);
        if(!existing)Run(db,"INSERT OR IGNORE INTO vault_atelier_assets VALUES($p0)",asset);
        Run(db,"INSERT OR REPLACE INTO vault_takes(track,asset) VALUES($p0,$p1)",id,asset);
        SyncReview(db,id);
    }

    // A missing shelf index never substitutes for checking the bytes that will actually be rendered.
    private async Task<Receipt> StartRemaster(Track track,ExportJob job,CancellationToken ct)
    {
        using var storage=new Storage(new Dictionary<string,string>{{"music",Root}},_=>null);
        using var db=Open();
        var loc=new Location("local",Path.GetRelativePath(Root,track.file_path).Replace('\\','/'),"music");
        Fingerprint fp;
        long stamp;
        try
        {
            loc=storage.Canonical(loc);
            stamp=File.GetLastWriteTimeUtc(track.file_path).Ticks;
            fp=await storage.Measure(loc,ct);
            if(stamp!=File.GetLastWriteTimeUtc(track.file_path).Ticks)throw new IOException("Source changed.");
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException)
        {
            IndexState(db,track.id,e is PlaceholderUnavailableException?"placeholder":"pending",e.GetType().Name);
            throw;
        }
        if(fp.Sha256!=Catalog.Digest(job.source_sha256))
        {
            IndexState(db,track.id,"mismatch","job_hash");
            throw new InvalidDataException("元音源のハッシュが一致しません。");
        }
        using var tx=db.BeginTransaction();
        var source=Catalog.AutoSource(track.title,loc,fp);
        AttachTake(db,tx,track.id,source);
        IndexState(db,track.id,"ready","verified_at_start",Path.Combine(Root,loc.Key),fp.Bytes,stamp,fp.Sha256);
        tx.Commit();
        return source;
    }

    private static void SyncReview(SqliteConnection db,string id) =>
        Run(db,"""
          WITH decision AS (
            SELECT v.asset, CASE
              WHEN max(t.status='adopted') THEN 'adopted'
              WHEN min(t.status='rejected') THEN 'rejected'
              ELSE 'unreviewed' END AS verdict
            FROM vault_takes v JOIN tracks t ON v.track=t.id
            WHERE v.asset=(SELECT asset FROM vault_takes WHERE track=$p0) GROUP BY v.asset)
          UPDATE vault_assets SET status=d.verdict,evidence=json_set(evidence,'$.Decision',d.verdict)
          FROM decision d WHERE vault_assets.id=d.asset AND d.asset IN (SELECT asset FROM vault_atelier_assets)
            AND status IN ('unreviewed','adopted','rejected') AND visibility='private'
          """,id);
}
