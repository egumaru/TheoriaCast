using System.Text.Json;
using System.Text.RegularExpressions;

namespace TheoriaCast.Vault;

public sealed partial class Catalog
{
    // A preview is never a replacement for the full track, and site membership grants no permissions.
    public async Task ImportSite(Stream input,Storage storage,string mount,CancellationToken ct)
    {
        using var list=await JsonDocument.ParseAsync(input,cancellationToken:ct);
        var staged=new List<(string Slug,string Title,Receipt? Full,Receipt? Preview,string? Genre,string? Category)>();
        foreach(var entry in list.RootElement.EnumerateArray())
        {
            string? Get(string name)=>entry.TryGetProperty(name,out var value)?value.GetString():null;
            var slug=Get("slug")??throw new InvalidDataException();
            var title=Get("title")??throw new InvalidDataException();
            Require(Regex.IsMatch(slug,@"\A[a-z0-9_-]+\z"));
            async Task<Receipt?> FileRef(string field)
            {
                var file=Get(field);
                if(string.IsNullOrWhiteSpace(file))return null;
                var loc=new Location("local",slug+"/"+file,mount);
                try
                {
                    var digest=await storage.Measure(loc,ct);
                    return new(new(title,"audio",loc,new(Method:field)),digest);
                }
                catch(Exception e) when(e is FileNotFoundException or DirectoryNotFoundException) {return null;}
            }
            staged.Add((slug,title,await FileRef("file"),await FileRef("previewFile"),Get("genre"),Get("category")));
        }
        using var tx=db.BeginTransaction();
        foreach(var item in staged)
        {
            var full=item.Full==null?null:Attach(item.Full,tx);
            var preview=item.Preview==null?null:Attach(item.Preview,tx);
            Run("""
                INSERT INTO vault_site(slug,title,full_asset,preview,genre,category) VALUES($p0,$p1,$p2,$p3,$p4,$p5)
                ON CONFLICT(slug) DO UPDATE SET title=excluded.title,full_asset=excluded.full_asset,
                  preview=excluded.preview,genre=excluded.genre,category=excluded.category
                """,item.Slug,item.Title,full,preview,item.Genre,item.Category);
        }
        tx.Commit();
    }
}
