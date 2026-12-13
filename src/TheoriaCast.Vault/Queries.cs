using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TheoriaCast.Vault;

public sealed record PublicAsset(string Id, string Title, string Kind, string Status, LicenseInfo License, string Page);

public sealed partial class Catalog
{
    const string Fields = "SELECT id,title,kind,sha,bytes,evidence,license,status,visibility FROM vault_assets ";
    static Record Parse(SqliteDataReader r) => new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetInt64(4),
        JsonSerializer.Deserialize<Evidence>(r.GetString(5))!,r.GetString(6),r.GetString(7),r.GetString(8));
    public Record? Find(string id) => Rows(Fields+"WHERE id=$p0",Parse,id).SingleOrDefault();
    static void Bounds(Filter f) => Require(f.Limit is >=1 and <=100 && f.Offset>=0 && f.Query?.Length is not >128);
    public List<Record> Search(Filter f)
    {
        Bounds(f);
        return Rows(Fields+"""
            WHERE ($p0 IS NULL OR instr(lower(title),lower($p0))>0 OR EXISTS(
              SELECT 1 FROM vault_site s WHERE (s.full_asset=vault_assets.id OR s.preview=vault_assets.id)
                AND instr(lower(s.title),lower($p0))>0))
             AND ($p1 IS NULL OR kind=$p1) AND ($p2 IS NULL OR status=$p2)
             AND ($p3 IS NULL OR EXISTS(SELECT 1 FROM vault_locations WHERE asset=vault_assets.id AND store=$p3))
             AND ($p4 IS NULL OR license=$p4) AND ($p5 IS NULL OR json_extract(evidence,'$.Model')=$p5)
             ORDER BY title,id LIMIT $p6 OFFSET $p7
            """,Parse,f.Query,f.Kind,f.Status,f.Store,f.License,f.Model,f.Limit,f.Offset);
    }
    public async Task<object?> Detail(string id,Storage storage,bool content,CancellationToken ct)
    {
        var a=Find(id);
        if(a is null) return null;
        var locations=Rows("SELECT store,locator,mount,member,preferred FROM vault_locations WHERE asset=$p0 ORDER BY preferred DESC,rowid",
            r=>new { location=new Location(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3)), primary=r.GetBoolean(4) },id);
        var lineage=Rows("SELECT source,recipe FROM vault_lineage WHERE output=$p0",r=>new {source=r.GetString(0),recipe=r.GetString(1)},id);
        var site=Rows("SELECT slug,title,genre,category,preview FROM vault_site WHERE full_asset=$p0 OR preview=$p0",
            r=>new {slug=r.GetString(0),title=r.GetString(1),genre=r.IsDBNull(2)?null:r.GetString(2),category=r.IsDBNull(3)?null:r.GetString(3),preview=id==r[4] as string},id);
        var changes=Rows("""
            SELECT old_sha,new_sha,reason,created,store,locator,mount,member FROM vault_changes
            WHERE old_sha=$p0 OR new_sha=$p0 ORDER BY event
            """,r=>new {previous=r.GetString(0),current=r.GetString(1),reason=r.GetString(2),utc=r.GetString(3),
                location=new Location(r.GetString(4),r.GetString(5),r.GetString(6),r.GetString(7))},a.Sha256);
        var retrieval=await storage.Resolve(locations.Select(x=>x.location),a,content,ct);
        return new {asset=a,locations,lineage,site,changes,license=Terms(a.License),retrieval};
    }

    // Public ID = approved site slug. No generic serialization of records, file names or model output.
    static bool Slug(string s)=>Regex.IsMatch(s,@"\A[a-z0-9_-]{1,96}\z");
    static bool Safe(Approval a,string kind) =>
        kind is "audio" or "video" or "image" && a.Method is "withheld" or "remaster" or "original" or "edit"
        && Slug(a.Slug)
        && Regex.IsMatch(a.PublicTitle,@"\A[\p{L}\p{M}\p{N} 　、。！？「」『』（）・ー〜!?,()'-]{1,100}\z")
        && !string.IsNullOrWhiteSpace(a.PublicTitle);
    public List<PublicAsset> Public(Filter filter,string? id=null)
    {
        Bounds(filter);
        Require(filter is {Store:null,Model:null,Status:null,License:null});
        return Rows("""
            SELECT slug,title,kind,method,license FROM vault_public AS v
            WHERE EXISTS (SELECT 1 FROM vault_assets a WHERE a.slug=v.slug AND a.status='published' AND a.visibility='public' AND a.license='egumarumusic')
              AND ($p0 IS NULL OR instr(lower(title),lower($p0))>0)
              AND ($p1 IS NULL OR kind=$p1) AND ($p2 IS NULL OR slug=$p2)
            ORDER BY title,slug LIMIT $p3 OFFSET $p4
            """,r=>{
                var a=new Approval(r.GetString(1),r.GetString(0),r.GetString(3));
                if(!Safe(a,r.GetString(2))) return null;
                return new PublicAsset(a.Slug,a.PublicTitle,r.GetString(2),"published",Terms(r.GetString(4)),
                    $"https://music.egumaru.info/tracks/{a.Slug}/");
            },filter.Query,filter.Kind,id,filter.Limit,filter.Offset).OfType<PublicAsset>().ToList();
    }
}
