using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using TheoriaCast.Vault;

namespace TheoriaCast.Music.Api;

public sealed partial class MusicStore
{
    // Track IDs and per-take decisions remain stable even if two takes share identical bytes.
    private void PrepareShelf(SqliteConnection db,SqliteTransaction tx)
    {
        Run(db,Catalog.Schema);
        Run(db,"""
            CREATE TABLE IF NOT EXISTS vault_takes(track TEXT PRIMARY KEY,asset TEXT NOT NULL REFERENCES vault_assets(id));
            CREATE VIEW IF NOT EXISTS vault_shelf AS
              SELECT t.id,t.title,t.folder,
                CASE WHEN a.sha IS NULL THEN t.origin ELSE json_set(t.origin,'$.sha256',a.sha) END AS origin,
                t.status,t.favorite,t.rowid AS ordinal
              FROM tracks t LEFT JOIN vault_takes v ON t.id=v.track LEFT JOIN vault_assets a ON v.asset=a.id;
            """);
        foreach (var id in Read(db,"SELECT id FROM tracks WHERE id NOT IN (SELECT track FROM vault_takes)",r=>r.GetString(0)))
            IndexTake(db,tx,id);
    }
    private void IndexTake(SqliteConnection db,SqliteTransaction tx,string id,string? stage=null)
    {
        var row=Read(db,"SELECT title,folder,origin,status FROM tracks WHERE id=$p0",
            r=>(title:r.GetString(0),folder:r.GetString(1),origin:r.GetString(2),status:r.GetString(3)),id).Single();
        var wav=Path.Combine(stage ?? Path.Combine(Root,row.folder),"master.wav");
        if(!File.Exists(wav)) return; // Keep offline historical entries readable.
        var origin=JsonNode.Parse(row.origin);
        using var file=File.OpenRead(wav);
        var sha=Convert.ToHexStringLower(SHA256.HashData(file));
        if(origin?["sha256"] is JsonValue known && !string.Equals(known.ToString(),sha,StringComparison.OrdinalIgnoreCase))
        {
            if(stage!=null) throw new InvalidDataException("Source digest mismatch.");
            return;
        }
        var location=new Location("local",row.folder.Replace('\\','/')+"/master.wav","music");
        var model=origin?["model"] is JsonValue value && value.TryGetValue<string>(out var name)
            && name.Length<=1024 ? name:"";
        var evidence=new Evidence(model,"atelier",row.status);
        var asset=new Catalog(db).Attach(new(new(row.title,"audio",location,evidence),new(sha,file.Length)),tx);
        Run(db,"INSERT INTO vault_takes(track,asset) VALUES($p0,$p1)",id,asset);
        SyncReview(db,id);
    }

    private static void SyncReview(SqliteConnection db,string id) =>
        Run(db,"""
          UPDATE vault_assets SET status=CASE
            WHEN EXISTS(SELECT 1 FROM vault_takes v JOIN tracks t ON v.track=t.id
                        WHERE v.asset=vault_assets.id AND t.status='adopted') THEN 'adopted'
            WHEN NOT EXISTS(SELECT 1 FROM vault_takes v JOIN tracks t ON v.track=t.id
                        WHERE v.asset=vault_assets.id AND t.status<>'rejected') THEN 'rejected'
            ELSE 'unreviewed' END
          WHERE id=(SELECT asset FROM vault_takes WHERE track=$p0)
            AND status IN ('unreviewed','adopted','rejected') AND visibility='private'
          """,id);
}
