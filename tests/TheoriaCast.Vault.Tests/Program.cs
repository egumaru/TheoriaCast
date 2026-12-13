using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TheoriaCast.Vault;

int passed=0;
void Check(bool ok,string label)
{
    if(!ok) throw new Exception(label);
    passed++;
}
var root=Directory.CreateTempSubdirectory("vault-check-").FullName;
try
{
    var file=Path.Combine(root,"catalog.sqlite");
    using var db=Catalog.Open(file);
    var catalog=new Catalog(db);
    var handler=new DownloadStub();
    using var storage=new Storage(new Dictionary<string,string>{{"catalog",root}},_=>"placeholder",handler);
    var local=new Location("local","track.wav","catalog");
    var asset=new Registration("private-title","audio",local,new("private-model","capture","unreleased"),"egumarumusic");
    var path=Path.Combine(root,local.Key);
    await File.WriteAllTextAsync(path,"sample");
    var id=await catalog.Register(asset,storage,default);
    Check(catalog.Find(id)?.Bytes==6,"bytes");
    Check(catalog.Public(new()).Count==0,"default closed");
    foreach(var loc in new[]{new Location("gdrive","backup"),new Location("onedrive","replica"),local})
        Check(id==await catalog.Register(asset with{Location=loc},storage,default),"idempotent");
    Check(handler.Redirected && handler.Authorized==2,"authenticated GET, stripped redirect");
    Check(catalog.Search(new("title","audio","unreviewed","gdrive","egumarumusic","private-model")).Count==1,"combined search");
    Check(catalog.Search(new(Store:"absent")).Count==0,"filter exclusion");
    async Task<JsonElement> Detail(bool inline)=>JsonSerializer.SerializeToElement(await catalog.Detail(id,storage,inline,default));
    var meta=await Detail(false);
    Check(meta.GetProperty("locations").GetArrayLength()==3,"replicas");
    Check(meta.GetProperty("retrieval").GetProperty("Base64").ValueKind==JsonValueKind.Null,"reference default");
    await File.WriteAllTextAsync(path,"tamper");
    try {await catalog.Register(asset,storage,default);throw new Exception("rebound existing key");}
    catch(ArgumentException) {Check(catalog.Search(new()).Count==1,"collision rollback");}
    var result=(await Detail(true)).GetProperty("retrieval");
    Check(result.GetProperty("Location").GetProperty("Store").GetString()=="gdrive","reject changed primary");
    Check(result.GetProperty("Base64").GetString()=="c2FtcGxl","optional inline bytes");
    handler.Down=true;
    Check((await Detail(true)).GetProperty("retrieval").ValueKind==JsonValueKind.Null,"all unavailable");
    handler.Down=false;
    await catalog.Register(asset with {Location=new("onedrive","replica"),Primary=true},storage,default);
    Check((await Detail(false)).GetProperty("retrieval").GetProperty("Location").GetProperty("Store").GetString()=="onedrive","promote");
    foreach(var bad in new[]{local with{Key="../secret"},local with{Key="/root"},local with{Key="a:stream"},
        new Location("gdrive","?alt=media"),new Location("onedrive","evil/path"),local with{Member="bad"}})
    {
        try {Storage.Validate(bad);throw new Exception("path accepted");}
        catch(ArgumentException) {passed++;}
    }
    var large=local with {Key="big.wav"};
    await File.WriteAllBytesAsync(Path.Combine(root,large.Key),new byte[65537]);
    var hidden=await catalog.Register(asset with {Location=large,Title="secret-test"},storage,default);
    Check(JsonSerializer.SerializeToElement(await catalog.Detail(hidden,storage,true,default))
        .GetProperty("retrieval").GetProperty("Base64").ValueKind==JsonValueKind.Null,"large file protected");
    catalog.Update(hidden,"published");
    foreach(var unsafeRelease in new[]{new Approval("私的","x?key"),new Approval("private/path","ok"),new Approval("曲","ok","unknown")})
    {
        try {catalog.Update(id,"published",unsafeRelease);throw new Exception("unsafe");}
        catch(ArgumentException){passed++;}
    }
    catalog.Update(id,"published",new("リリース曲","release-track","remaster"));
    using var ro=Catalog.Open(file,true);
    var reader=new Catalog(ro);
    Check(reader.Public(new()).Single().Provenance=="配信用リマスタ","explicit metadata");
    Check(reader.Public(new("private")).Count==0 && reader.Public(new(),hidden).Count==0,"private title/id unsearchable");
    try {reader.Update(id,"hold");throw new Exception("read only");}
    catch(Microsoft.Data.Sqlite.SqliteException){passed++;}
    var json=new JsonSerializerOptions(JsonSerializerDefaults.Web){UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    var server=new Server(reader,null,json);
    string Request(string method,object? parameters=null)=>JsonSerializer.Serialize(new {jsonrpc="2.0",id=5,method,@params=parameters});
    string Call(string name,object args)=>Request("tools/call",new{name,arguments=args});
    var init=Request("initialize",new{protocolVersion="2025-06-18"});
    var inbound=new[]{init,Request("tools/list"),Call("vault_search",new{}),Call("vault_get",new{id="release-track"}),
        Call("vault_get",new{id=hidden}),Call("vault_get",new{id="missing"}),Call("vault_register",new{}),
        Call("vault_get",new{id="release-track",content=true}),Call("vault_search",new{store="local"})};
    var log=new StringWriter();
    async Task<string[]> Speak(Server host,IEnumerable<string> requests)
    {
        var output=new StringWriter();
        await host.Serve(new StringReader(string.Join('\n',requests)+"\n"),output,log);
        return output.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries);
    }
    var replies=await Speak(server,inbound);
    Check(replies.Length==9 && !replies[1].Contains("register") && !replies[1].Contains("update"),"public tools");
    Check(replies[2].Contains("release-track") && replies[3].Contains("release-track"),"public get/search");
    Check(replies[4]==replies[5],"no existence oracle");
    Check(replies.Skip(6).All(x=>x.Contains("error")),"blocked writes and private filters");
    foreach(var word in new[]{"private","secret-test","unreleased","gdrive","placeholder",id,hidden,"sha256","track.wav"})
        Check(!string.Join("",replies).Contains(word) && !log.ToString().Contains(word),"safe output and audit");
    Check((await Speak(server,Enumerable.Repeat(Request("ping"),55))).Last().Contains("-32029"),"rate limit");
    var staff=await Speak(new Server(catalog,storage,json),new[]{init,Request("tools/list"),
        Call("vault_register",new {title="verified",kind="audio",location=new{store="gdrive",key="copy"}}),
        Call("vault_update",new{id,status="hold"}),Call("vault_search",new{status="hold"}),Call("vault_get",new{id})});
    Check(staff.Length==6 && staff.All(s=>!s.Contains("error")) && staff[4].Contains("private-model") && staff[5].Contains("retrieval"),"internal tools");
    Check(reader.Public(new()).Count==0,"revocation");
    Directory.CreateDirectory(Path.Combine(root,"site-track"));
    await File.WriteAllTextAsync(Path.Combine(root,"site-track","preview.wav"),"sample");
    using var index=new MemoryStream(Encoding.UTF8.GetBytes("""
        [{"slug":"site-track","title":"カタログの別名","file":null,"previewFile":"preview.wav"}]
        """));
    await catalog.ImportSite(index,storage,"catalog",default);
    Check(catalog.Search(new("別名")).Single().Id==id && reader.Public(new()).Count==0,"site aliases private");
    Check((await Detail(false)).GetProperty("site")[0].GetProperty("preview").GetBoolean(),"preview kept separate");

    var archive=Path.Combine(root,"master.zip");
    var hash=catalog.Find(id)!.Sha256;
    var outputHash=catalog.Find(hidden)!.Sha256;
    using(var zip=ZipFile.Open(archive,ZipArchiveMode.Create))
    {
        zip.CreateEntryFromFile(Path.Combine(root,large.Key),"remastered.wav");
        using var entry=zip.CreateEntry("provenance.json").Open();
        JsonSerializer.Serialize(entry,new {kind="remaster",source_sha256=hash,output_sha256=outputHash,
            verification=new{status="verified"},measurements=new{after=new{lufs=-14,dbtp=-1.2}},
            conditions=new{parameters=new{target_lufs=-14,ceiling_dbtp=-1}}});
    }
    var pair=await Catalog.InspectMaster(archive,new("local","master.zip","catalog"),"remaster",default);
    using(var tx=db.BeginTransaction())
    {
        Check(catalog.Link(pair,tx)==hidden,"lineage across duplicated output");
        tx.Commit();
    }
    File.Delete(Path.Combine(root,large.Key));
    var restored=JsonSerializer.SerializeToElement(await catalog.Detail(hidden,storage,false,default));
    Check(restored.GetProperty("lineage").GetArrayLength()==1 && restored.GetProperty("retrieval").GetProperty("Via").GetString()=="zip-entry","zip fallback");
    Console.WriteLine($"PASS {passed} Vault checks");
}
finally {Directory.Delete(root,true);}

sealed class DownloadStub:HttpMessageHandler
{
    public int Authorized;
    public bool Down,Redirected;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        var uri=request.RequestUri!;
        if(request.Method!=HttpMethod.Get) throw new Exception("write attempted");
        if(Down)return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        if(uri.Host=="storage.1drv.com")
        {
            if(request.Headers.Authorization!=null)throw new Exception("forwarded token");
            Redirected=true;
        }
        else
        {
            if(request.Headers.Authorization?.Scheme!="Bearer")throw new Exception("missing auth");
            Authorized++;
        }
        if(uri.Host=="graph.microsoft.com")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found){ Headers={Location=new UriBuilder("https","storage.1drv.com").Uri} });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(Encoding.UTF8.GetBytes("sample"))});
    }
}
