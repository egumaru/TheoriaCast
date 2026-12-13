using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheoriaCast.Vault;

public sealed record SiteRow(int Item,string? Slug,string Outcome,string? Reason);
public sealed record SiteImport(string Batch,List<SiteRow> Rows)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public int? PublicBefore {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public int? WouldWithdraw {get;init;}
}

public sealed partial class Catalog
{
    sealed record SiteItem(string Slug,string Title,Receipt? Full,Receipt? Preview,string? Genre,string? Category);
    public Task<SiteImport> ImportSite(Stream input,Storage storage,string mount,CancellationToken ct) =>
        ImportSite(input,storage,mount,ct,allowMassWithdrawal:false);

    public async Task<SiteImport> ImportSite(Stream input,Storage storage,string mount,CancellationToken ct,bool allowMassWithdrawal)
    {
        using var list=await JsonDocument.ParseAsync(input,cancellationToken:ct);
        var result=new SiteImport(Guid.NewGuid().ToString("N"),[]);
        if(list.RootElement.GetArrayLength()==0)
            return result with {Reason="empty_site_list"};
        storage.CheckMount(mount);
        var staged=new List<(SiteItem? Data,string? Slug,string? Error)>();
        foreach(var entry in list.RootElement.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            string? slug=null;
            try
            {
                string? Get(string name)=>entry.TryGetProperty(name,out var value)?value.GetString():null;
                if(Get("slug") is not string key || !Slug(key))throw new ArgumentException();
                slug=key;
                var title=Get("title");
                if(string.IsNullOrWhiteSpace(title))throw new ArgumentException();
                async Task<Receipt?> FileRef(string field,string replacement)
                {
                    var file=Get(field);
                    if(file==null)return null;
                    if(string.IsNullOrWhiteSpace(file))throw new ArgumentException();
                    var requested=new Location("local",key+"/"+file,mount);
                    Location loc;
                    try {loc=storage.Canonical(requested);}
                    catch(Exception e) when(e is FileNotFoundException or DirectoryNotFoundException)
                    {
                        storage.CheckMount(mount);
                        return null;
                    }
                    var digest=await storage.Measure(loc,ct);
                    var swap=entry.TryGetProperty(replacement,out var data)
                        ? data.Deserialize<Replacement>(JsonSerializerOptions.Web) : null;
                    return new(new(title,"audio",loc,new(Method:field),Replace:swap),digest);
                }
                staged.Add((new(key,title,await FileRef("file","replaceFile"),await FileRef("previewFile","replacePreview"),
                    Get("genre"),Get("category")),key,null));
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException
                or JsonException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                staged.Add((null,slug,ex switch {
                    PlaceholderUnavailableException=>"placeholder", OperationCanceledException=>"timeout",
                    IOException or UnauthorizedAccessException=>"unreadable", _=>"invalid_item"}));
            }
        }

        // A missing file is meaningful only when its mount is online. Do not hold the writer lock while hashing.
        storage.CheckMount(mount);
        using var tx=db.BeginTransaction(deferred:false);
        // Compare the same public surface before and after applying the snapshot under the writer lock.
        var publicBefore=allowMassWithdrawal?[]:Rows("SELECT slug FROM vault_public",r=>r.GetString(0));
        foreach(var (item,slug,error) in staged)
        {
            ct.ThrowIfCancellationRequested();
            var reason=error;
            if(item!=null)
            {
                tx.Save("item");
                try
                {
                    string? Ref(Receipt? receipt,bool full)
                    {
                        if(receipt!=null)return Attach(receipt,tx);
                        // An omitted name or a different missing path cannot prove the old file is absent.
                        var column=full?"full_asset":"preview";
                        var prior=Rows($"SELECT {column} FROM vault_site WHERE slug=$p0 AND {column} IS NOT NULL",
                            r=>r.GetString(0),item.Slug).SingleOrDefault();
                        if(prior==null)return null;
                        var paths=Rows("""
                            SELECT locator FROM vault_locations WHERE asset=$p0 AND mount=$p1 AND store='local'
                            AND instr(locator,$p2)=1
                            """,r=>r.GetString(0),prior,mount,item.Slug+"/");
                        if(paths.Count==0)return prior;
                        foreach(var path in paths)
                        {
                            try {storage.Local(new("local",path,mount));return prior;}
                            catch(Exception ex) when(ex is FileNotFoundException or DirectoryNotFoundException)
                            {storage.CheckMount(mount);}
                        }
                        return null;
                    }
                    var full=Ref(item.Full,true);
                    var preview=Ref(item.Preview,false);
                    Run("""
                        INSERT INTO vault_site(slug,title,full_asset,preview,genre,category) VALUES($p0,$p1,$p2,$p3,$p4,$p5)
                        ON CONFLICT(slug) DO UPDATE SET title=excluded.title,full_asset=excluded.full_asset,
                          preview=excluded.preview,genre=excluded.genre,category=excluded.category
                        """,item.Slug,item.Title,full,preview,item.Genre,item.Category);
                    Run("""
                        UPDATE vault_assets SET visibility='private',slug=NULL,public_title=NULL,method=NULL
                        WHERE slug=$p0 AND id IS NOT $p1 AND id IS NOT $p2
                        """,item.Slug,full,preview);
                }
                catch(Exception ex) when(ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    tx.Rollback("item");
                    reason=ex is IOException or UnauthorizedAccessException?"unreadable":"location_conflict_or_invalid_metadata";
                }
                tx.Release("item");
            }
            var row=new SiteRow(result.Rows.Count+1,slug,reason==null?"ok":"failed",reason);
            result.Rows.Add(row);
            Run("INSERT INTO vault_site_log(batch,item,slug,outcome,reason) VALUES($p0,$p1,$p2,$p3,$p4)",
                result.Batch,row.Item,slug,row.Outcome,row.Reason);
        }
        // Each list is a complete snapshot. Keep historical mappings, but withdraw omitted slugs.
        // Restoring a row only permits a new approval; it never restores the old grant.
        Run("DELETE FROM vault_site_absent");
        Run("""
            INSERT INTO vault_site_absent(slug)
            SELECT slug FROM vault_site EXCEPT
            SELECT slug FROM vault_site_log WHERE batch=$p0 AND outcome='ok'
            """,result.Batch);
        Run("""
            UPDATE vault_assets SET visibility='private',slug=NULL,public_title=NULL,method=NULL
            WHERE slug IN (SELECT slug FROM vault_site_absent)
            """);
        ct.ThrowIfCancellationRequested();
        storage.CheckMount(mount);
        if(publicBefore.Count>0)
        {
            var publicAfter=Rows("SELECT slug FROM vault_public",r=>r.GetString(0));
            int removed=publicBefore.Except(publicAfter,StringComparer.Ordinal).Count();
            if(removed>publicBefore.Count/2)
            {
                tx.Rollback();
                var failures=result.Rows.Where(row=>row.Outcome=="failed").ToList();
                return new(result.Batch,failures) {Reason="mass_withdrawal_requires_confirmation",
                    PublicBefore=publicBefore.Count,WouldWithdraw=removed};
            }
        }
        tx.Commit();
        return result;
    }
}
