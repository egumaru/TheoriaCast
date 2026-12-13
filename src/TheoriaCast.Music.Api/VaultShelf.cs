using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using TheoriaCast.Vault;

namespace TheoriaCast.Music.Api;

internal sealed class ShelfVerifier(MusicStore store,ILogger<ShelfVerifier> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try {store.FlushReviews();}
        catch(Exception e) {log.LogWarning("Review sidecars remain pending ({Type})",e.GetType().Name);}
        try {await store.VerifyShelf(stoppingToken);}
        catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested) {}
        catch(Exception e) {log.LogWarning("Shelf verification interrupted ({Type})",e.GetType().Name);}
    }
}

internal sealed record TakeVerification(Replacement? Replace=null,string? ExpectedSha256=null);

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
        if(Value(db,"SELECT 1 FROM pragma_table_info('vault_index') WHERE name='previous'")==null)
            Run(db,"ALTER TABLE vault_index ADD COLUMN previous TEXT");
        // DB metadata only. No directory probes, reads or cloud recalls inside the migration.
        Run(db,"""
            INSERT OR IGNORE INTO vault_index(track,state,reason) SELECT id,'pending','not_verified' FROM tracks;
            UPDATE vault_index SET state='pending',reason='not_verified'
              WHERE state='ready' OR (state='pending' AND coalesce(reason,'')='');
            """);
        catalog.MigrateView("shelf",3,"""
            DROP VIEW IF EXISTS vault_shelf;
            CREATE VIEW vault_shelf AS
              SELECT t.id,COALESCE(t.title,t.id) AS title,COALESCE(t.folder,'') AS folder,
                     CASE WHEN json_valid(t.origin) THEN t.origin ELSE '{}' END AS origin,
                     t.status,t.favorite,t.rowid AS ordinal,
                     COALESCE(i.state,'pending') AS vault_state,
                     COALESCE(NULLIF(i.reason,''),CASE WHEN i.state IS NOT 'ready' THEN 'not_verified' END) AS vault_reason,
                     i.previous AS vault_previous_sha256
              FROM tracks t LEFT JOIN vault_index i ON t.id=i.track;
            """,tx);
    }

    static void IndexState(SqliteConnection db,string id,string state,string reason="",string? path=null,
        long? bytes=null,long? modified=null,string? sha=null,string? previous=null)
    {
        if(state!="ready" && string.IsNullOrWhiteSpace(reason))throw new ArgumentException("Missing verification reason.");
        Run(db,"""
            INSERT OR REPLACE INTO vault_index(track,state,path,bytes,mtime,sha,reason,previous)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)
            """,id,state,path,bytes,modified,sha,reason,previous);
        // vault_takes retains the last confirmed identity, including while the source is offline.
    }

    static Location TakeLocation(string folder)
    {
        var loc=new Location("local",folder.Replace('\\','/')+"/master.wav","music");
        Storage.Validate(loc);
        return loc;
    }

    static Receipt TakeReceipt(Track take,Location location,Fingerprint fp,Replacement? replace=null)
    {
        var model=take.provenance?["model"] is JsonValue value && value.TryGetValue<string>(out var name)
            && name.Length<=1024 ? name:"";
        return new(new(take.title,"audio",location,new(model,"atelier",take.status),Replace:replace),fp);
    }

    // Active deliveries must never proceed to move/commit on missing bytes or a mismatched digest.
    // Always read the staged bytes, even if the final path has an indexed size and mtime.
    private void RequireStagedTake(SqliteConnection db,SqliteTransaction tx,string id,string stage)
    {
        var take=Read(db,"SELECT * FROM tracks WHERE id=$p0",ToTrack,id).Single();
        var location=TakeLocation(Path.GetRelativePath(Root,Path.GetDirectoryName(take.file_path)!));
        using var files=new Storage(new Dictionary<string,string>{{"stage",stage}},_=>null);
        var wav=files.Local(new("local","master.wav","stage")).Path;
        using var stream=File.OpenRead(wav);
        var sha=Convert.ToHexStringLower(SHA256.HashData(stream));
        if(take.provenance?["sha256"] is {} expected && Catalog.Digest(expected.ToString())!=sha)
            throw new InvalidDataException("取り込み原盤のハッシュが一致しません。");
        AttachTake(db,tx,id,TakeReceipt(take,location,new(sha,stream.Length)));
        IndexState(db,id,"ready","",take.file_path,stream.Length,File.GetLastWriteTimeUtc(wav).Ticks,sha);
    }

    internal TimeSpan VerificationTimeout {get;init;}=TimeSpan.FromSeconds(10);
    internal TimeSpan ManualVerificationTimeout {get;init;}=TimeSpan.FromSeconds(45);
    // The scan itself is serial. Reserve a spare lane for a timed-out OS read, and
    // keep explicit client requests independent of the passive scan.
    internal readonly SemaphoreSlim ShelfReads=new(2,2);
    readonly SemaphoreSlim manualReads=new(2,2);
    sealed record Snapshot(string Folder,string Origin,string? Path,long? Bytes,long? Stamp,string? Hash,long? Revision);
    sealed record Sample(Location Location,string Path,long Stamp,Fingerprint Content);

    // The timed operation has no DB connection or mutation capability. A stuck OS read cannot
    // later publish a result. Bound outstanding reads even if the OS ignores cancellation.
    async Task<Sample> Probe(Snapshot row,bool passive,CancellationToken ct)
    {
        var gate=passive?ShelfReads:manualReads;
        if(passive)
        {
            if(!gate.Wait(0,ct))throw new TimeoutException();
        }
        else await gate.WaitAsync(ct);
        try
        {
            using var files=new Storage(new Dictionary<string,string>{{"music",Root}},_=>null);
            var local=files.Local(TakeLocation(row.Folder),metadataOnly:passive);
            if(passive && local.Placeholder)throw new PlaceholderUnavailableException();
            var info=new FileInfo(local.Path);
            var size=info.Length;
            var stamp=info.LastWriteTimeUtc.Ticks;
            Fingerprint fp;
            if(passive && row.Path==local.Path && size==row.Bytes && stamp==row.Stamp && row.Hash!=null)
                fp=new(Catalog.Digest(row.Hash),size);
            else
            {
                ct.ThrowIfCancellationRequested();
                fp=await files.Measure(local.Location,ct);
                info.Refresh();
                if(size!=info.Length || fp.Bytes!=size || stamp!=info.LastWriteTimeUtc.Ticks)
                    throw new IOException("Source changed.");
            }
            return new(local.Location,local.Path,stamp,fp);
        }
        finally {gate.Release();}
    }

    internal async Task VerifyShelf(CancellationToken ct)
    {
        List<string> ids;
        using(var db=Open())ids=Read(db,"SELECT id FROM tracks ORDER BY rowid",r=>r.GetString(0));
        foreach(var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            try {await VerifyTake(id,null,ct);}
            catch(Exception e) when(e is SqliteException or KeyNotFoundException)
            {
                // A concurrent delete or DB failure must not prevent later takes being checked.
                try
                {
                    using var db=Open();
                    db.DefaultTimeout=1;
                    Run(db,"UPDATE vault_index SET state='pending',reason='index_write_failed' WHERE track=$p0",id);
                }
                catch(SqliteException) { /* DB unavailable. Keep the previous pending state and continue. */ }
            }
        }
    }

    internal async Task VerifyTake(string id,TakeVerification? request,CancellationToken ct)
    {
        bool passive=request==null;
        var swap=request?.Replace;
        if(swap!=null && (request?.ExpectedSha256==null || string.IsNullOrWhiteSpace(swap.Reason)
            || swap.Reason.Length>256))throw new ArgumentException("新しいハッシュと差し替え理由が必要です。");
        Snapshot row;
        using(var db=Open())
            row=Read(db,"""
                SELECT t.folder,t.origin,i.path,i.bytes,i.mtime,i.sha,i.rowid
                FROM tracks t LEFT JOIN vault_index i ON t.id=i.track WHERE t.id=$p0
                """,r=>new Snapshot(r[0] as string??"",r[1] as string??"",r[2] as string,
                    r[3] as long?,r[4] as long?,r[5] as string,r[6] as long?),id).SingleOrDefault()??throw new KeyNotFoundException();

        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var budget=passive?VerificationTimeout:ManualVerificationTimeout;
        if(budget==TimeSpan.Zero)timeout.Cancel();
        else timeout.CancelAfter(budget);
        Sample? sample=null;
        bool hasOriginHash=false;
        string state="pending",reason="not_verified";
        try
        {
            var token=timeout.Token;
            var origin=JsonNode.Parse(row.Origin) as JsonObject??throw new JsonException();
            var expected=origin["sha256"]?.ToString();
            hasOriginHash=expected!=null;
            // Regenerated content can have an unchanged timestamp and size.
            if(expected!=null && !string.Equals(expected,row.Hash,StringComparison.OrdinalIgnoreCase))
                row=row with {Hash=null};
            sample=await Task.Run(()=>Probe(row,passive,token),token).WaitAsync(token);
            if(expected!=null && !string.Equals(expected,sample.Content.Sha256,StringComparison.OrdinalIgnoreCase))
                (state,reason)=("mismatch","origin_hash");
            else if(swap!=null && (expected==null || Catalog.Digest(request!.ExpectedSha256!)!=sample.Content.Sha256))
                throw new InvalidDataException("差し替え承認と原盤が一致しません。");
            else (state,reason)=("ready","");
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested) {reason="verification_timeout";}
        catch(TimeoutException) {reason="verification_busy";}
        catch(PlaceholderUnavailableException) {(state,reason)=("placeholder","cloud_unavailable");}
        catch(FileNotFoundException) {reason="master_missing";}
        catch(DirectoryNotFoundException) {reason="folder_missing";}
        catch(IOException) {reason="read_failed";}
        catch(UnauthorizedAccessException) {reason="access_denied";}
        catch(JsonException) {reason="invalid_origin";}
        catch(Exception e) when(passive && e is ArgumentException or InvalidOperationException or NotSupportedException)
        {reason="invalid_source";}

        ct.ThrowIfCancellationRequested();
        using var writer=Open();
        using var tx=writer.BeginTransaction();
        if(Value(writer,"""
            SELECT 1 FROM tracks t LEFT JOIN vault_index i ON i.track=t.id
            WHERE t.id=$p0 AND coalesce(t.folder,'')=$p1 AND coalesce(t.origin,'')=$p2 AND i.rowid IS $p3
            """,id,row.Folder,row.Origin,row.Revision)==null)
        {
            if(passive)return;
            throw new InvalidOperationException("照合中にテイクが更新されました。");
        }
        string? previous=null;
        if(state=="ready" && sample!=null)
        {
            var old=new Catalog(writer).LocationHash(sample.Location);
            if(old!=null && old!=sample.Content.Sha256 && swap==null)
            {
                (state,reason,previous)=("pending",hasOriginHash?"replacement_required":"origin_hash_missing",old);
            }
            else
            {
                tx.Save("attach");
                try
                {
                    var take=Read(writer,"SELECT * FROM tracks WHERE id=$p0",ToTrack,id).Single();
                    AttachTake(writer,tx,id,TakeReceipt(take,sample.Location,sample.Content,swap));
                }
                catch(Exception e) when(passive && e is ArgumentException or InvalidOperationException
                    or SqliteException or InvalidCastException or JsonException)
                {
                    tx.Rollback("attach");
                    (state,reason)=("pending","registration_failed");
                }
                finally {tx.Release("attach");}
            }
        }
        IndexState(writer,id,state,reason,sample?.Path,sample?.Content.Bytes,sample?.Stamp,sample?.Content.Sha256,previous);
        Run(writer,"UPDATE revisions SET version=version+1 WHERE name='tracks'");
        ct.ThrowIfCancellationRequested();
        tx.Commit();
        if(!passive && state!="ready" && (swap!=null || state=="mismatch"))
            throw new InvalidDataException("原盤を確認できません。棚の照合理由をご確認ください。");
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
        var previous=new Catalog(db).LocationHash(loc);
        if(previous!=null && previous!=fp.Sha256)
        {
            bool known=track.provenance["sha256"]!=null;
            IndexState(db,track.id,"pending",known?"replacement_required":"origin_hash_missing",
                track.file_path,fp.Bytes,stamp,fp.Sha256,previous);
            Run(db,"UPDATE revisions SET version=version+1 WHERE name='tracks'");
            tx.Commit();
            throw new InvalidDataException(known?"棚で原盤の差し替えを承認してください。":"先に出自のハッシュを確認してください。");
        }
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
