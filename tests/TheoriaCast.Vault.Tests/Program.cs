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
    bool Listed(string slug)
    {
        using var q=db.CreateCommand();
        q.CommandText="SELECT count(*) FROM vault_listed WHERE slug=$slug";
        q.Parameters.AddWithValue("$slug",slug);
        return (long)q.ExecuteScalar()! > 0;
    }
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
    if(OperatingSystem.IsWindows())
    {
        await catalog.Register(asset with {Location=local with{Key="TRACK.WAV"}},storage,default);
        Check((await Detail(false)).GetProperty("locations").GetArrayLength()==3,"Windows same file");
        Check(storage.Canonical(local with{Key="TRACK.WAV"}).Key==local.Key,"actual spelling");
        var junction=Path.Combine(root,"junction");
        var target=Directory.CreateDirectory(Path.Combine(root,"junction-target")).FullName;
        File.WriteAllText(Path.Combine(target,"inside.wav"),"sample");
        var command=new System.Diagnostics.ProcessStartInfo("powershell.exe")
            {UseShellExecute=false,CreateNoWindow=true};
        command.Environment["J_PATH"]=junction;
        command.Environment["J_TARGET"]=target;
        command.ArgumentList.Add("-NoProfile");
        command.ArgumentList.Add("-Command");
        command.ArgumentList.Add("New-Item -ItemType Junction -Path $env:J_PATH -Target $env:J_TARGET -ErrorAction Stop | Out-Null");
        using(var process=System.Diagnostics.Process.Start(command)!)
        {
            await process.WaitForExitAsync();
            if(process.ExitCode!=0)throw new Exception("junction setup failed");
        }
        try
        {
            try {storage.Local(local with{Key="junction/inside.wav"});throw new Exception("junction");}
            catch(UnauthorizedAccessException){passed++;}
            using var mounted=new Storage(new Dictionary<string,string>{{"catalog",junction}},_=>null);
            try {mounted.Local(local with{Key="inside.wav"});throw new Exception("junction mount");}
            catch(UnauthorizedAccessException){passed++;}
        }
        finally {Directory.Delete(junction,recursive:false);}
        var offlineLoc=local with{Key="offline.wav"};
        var offlineFile=Path.Combine(root,offlineLoc.Key);
        File.Copy(path,offlineFile);
        File.SetAttributes(offlineFile,FileAttributes.Offline);
        Check(storage.Local(offlineLoc,true).Placeholder,"offline metadata");
        using(var locked=File.Open(offlineFile,FileMode.Open,FileAccess.Read,FileShare.None))
        {
            Check(await storage.Resolve([offlineLoc],catalog.Find(id)!,true,default)
                is {Via:"placeholder",Base64:null},"offline response");
            Check(await storage.Resolve([offlineLoc,local],catalog.Find(id)!,true,default)
                is {Via:"read-file",Base64:"c2FtcGxl"},"verified copy preferred");
        }
        Check(await storage.Measure(offlineLoc,default)==new Fingerprint(catalog.Find(id)!.Sha256,6),"readable placeholder");
    }
    foreach(var ch in "*?<>")
    {
        try {storage.Canonical(local with {Key=$"t{ch}ack.wav"});throw new Exception("wildcard");}
        catch(ArgumentException){passed++;}
    }
    foreach(var name in new[]{"CON","aux.WAV","test/Lpt2.txt","NUL","Com1.wav","PRN.foo","dir/COM¹"})
    {
        try{ Storage.Validate(local with{Key=name});throw new Exception("reserved name");}
        catch(ArgumentException){passed++;}
    }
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
    async Task<SiteImport> Site(string data,Storage? source=null)
    {
        using var body=new MemoryStream(Encoding.UTF8.GetBytes(data));
        return await catalog.ImportSite(body,source??storage,"catalog",default);
    }
    var folder=Directory.CreateDirectory(Path.Combine(root,"release-track")).FullName;
    var trackFile=Path.Combine(folder,"test.wav");
    await File.WriteAllTextAsync(trackFile,"sample");
    const string siteJson="""[{"slug":"release-track","title":"別のタイトル","file":"test.wav"}]""";
    await Site(siteJson);
    var approval=new Approval("リリース曲","release-track","remaster");
    void Denied(string assetId,Approval release)
    {
        try {catalog.Update(assetId,"published",release);throw new Exception("approved");}
        catch(ArgumentException){Check(catalog.Find(assetId)!.Visibility=="private","approval denied");}
    }
    foreach(var state in new[]{"unreviewed","hold","reviewed","rejected"})
    {
        catalog.Update(id,state);
        Check(!Listed("release-track"),"ineligible asset hidden: "+state);
        Denied(id,approval);
    }
    catalog.Update(id,"adopted",license:"unverified");
    Denied(id,approval);
    Check(catalog.Find(id)!.License=="unverified","approval preserves license");
    catalog.Update(id,"adopted",license:"egumarumusic");
    Check(Listed("release-track") && catalog.Public(new()).Count==0,"eligible for approval but still private");
    using (var tx=db.BeginTransaction())
    {
        using var q=db.CreateCommand();
        q.Transaction=tx;
        q.CommandText="""
            UPDATE vault_assets SET status='unreviewed' WHERE id=$other;
            INSERT INTO vault_site(slug,title) VALUES('empty-record','no sources');
            INSERT INTO vault_site(slug,title,full_asset,preview) VALUES('mixed-record','mixed',$other,$ok);
            SELECT count(*) FROM vault_listed WHERE slug='empty-record'
              OR (slug='mixed-record' AND (full_asset IS NOT NULL OR preview IS NULL));
            """;
        q.Parameters.AddWithValue("$other",hidden);
        q.Parameters.AddWithValue("$ok",id);
        Check((long)q.ExecuteScalar()! == 0,"empty and unreviewed references fail closed");
        q.CommandText="SELECT count(*) FROM vault_listed WHERE slug='mixed-record' AND preview=$ok";
        Check((long)q.ExecuteScalar()! == 1,"eligible preview preserved");
        tx.Rollback();
    }
    Denied(id,approval with {Slug="missing"});
    Denied(hidden,approval);
    catalog.Update(id,"published",approval);
    using var ro=Catalog.Open(file,true);
    var reader=new Catalog(ro);
    Check(reader.Public(new()).Single().Provenance=="配信用リマスタ","explicit metadata");
    using(var down=new Storage(new Dictionary<string,string>{{"catalog",Path.Combine(root,"offline")}},_=>null))
    {
        try {await Site(siteJson,down);throw new Exception("unreachable snapshot");}
        catch(IOException){Check(reader.Public(new()).Count==1,"offline snapshot has no effect");}
    }
    Check(await Site("[]") is {Reason:"empty_site_list",Rows.Count:0}
        && reader.Public(new()).Count==1,"empty snapshot preserves public state");
    const string omittedListing="""[{"slug":"retained-listing","title":"別の作品"}]""";
    Check(await Site(omittedListing) is {Reason:"mass_withdrawal_requires_confirmation",PublicBefore:1,WouldWithdraw:1,Rows.Count:0}
        && reader.Public(new()).Count==1,"library entry point guards full withdrawal");
    using(var confirmed=new MemoryStream(Encoding.UTF8.GetBytes(omittedListing)))
        Check((await catalog.ImportSite(confirmed,storage,"catalog",default,allowMassWithdrawal:true)).Reason==null,
            "library entry point accepts explicit confirmation");
    Check(reader.Public(new()).Count==0 && catalog.Find(id)!.Visibility=="private","omitted listing withdrawn");
    Denied(id,approval);
    await Site(siteJson);
    Check(reader.Public(new()).Count==0,"no automatic republication");
    catalog.Update(id,"published",approval);
    Check(reader.Public(new()).Count==1,"explicit reapproval");
    Check(reader.Public(new("private")).Count==0 && reader.Public(new(),hidden).Count==0,"private title/id unsearchable");
    try {reader.Update(id,"hold");throw new Exception("read only");}
    catch(Microsoft.Data.Sqlite.SqliteException){passed++;}
    var json=new JsonSerializerOptions(JsonSerializerDefaults.Web){UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    long time=0;
    var server=new Server(reader,null,json,()=>time);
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
    Check(replies.Skip(6).All(x=>x.Contains("error")||x.Contains("isError")),"blocked writes and private filters");
    foreach(var word in new[]{"private","secret-test","unreleased","gdrive","placeholder",id,hidden,"sha256","track.wav"})
        Check(!string.Join("",replies).Contains(word) && !log.ToString().Contains(word),"safe output and audit");
    Check((await Speak(server,Enumerable.Repeat(Request("ping"),55))).Last().Contains("-32029"),"rate limit");
    time+=60000;
    Check((await Speak(server,[Request("ping")])).Single().Contains("result"),"limit recovery");
    Check((await Speak(server,["{\"jsonrpc\":\"2.0\",\"method\":7,\"id\":1}"])).Single().Contains("-32600"),"invalid method");
    Check((await Speak(server,["{\"jsonrpc\":\"2.0\",\"method\":\"ping\",\"id\":null}"])).Single().Contains("-32600"),"null id");
    Check((await Speak(server,[new string('x',32769)])).Single().Contains("error"),"frame limit");
    var tail=new StringWriter();
    await server.Serve(new StringReader(Request("ping")),tail,log);
    Check(tail.ToString().Contains("result"),"last frame");
    Check((await Speak(new Server(reader,null,json),[Request("tools/list")])).Single().Contains("-32002"),"init first");
    var staff=await Speak(new Server(catalog,storage,json),new[]{init,Request("tools/list"),
        Call("vault_register",new {title="verified",kind="audio",location=new{store="gdrive",key="copy"}}),
        Call("vault_update",new{id,status="hold"}),Call("vault_search",new{status="hold"}),Call("vault_get",new{id})});
    Check(staff.Length==6 && staff.All(s=>!s.Contains("error")) && staff[4].Contains("private-model") && staff[5].Contains("retrieval"),"internal tools");
    Check(staff[2].Contains("metadataDiffers") && staff[2].Contains("true"),"non-overwriting registration");
    Check(reader.Public(new()).Count==0,"revocation");
    using var offline=new Storage(new Dictionary<string,string>{{"catalog",Path.Combine(root,"offline")}},_=>null);
    try {await Site(siteJson,offline);throw new Exception("offline import");} catch(IOException){passed++;}
    Check(catalog.Search(new("別のタイトル")).Single().Id==id,"offline mapping retained");
    await Site("""[{"slug":"release-track","title":"別のタイトル","file":null}]""");
    Check(catalog.Search(new("別のタイトル")).Single().Id==id,"omission cannot clear existing file");
    await File.WriteAllTextAsync(trackFile,"updated");
    var partial=await Site("""
        [{"slug":"release-track","title":"different","file":"test.wav"},
         {"slug":"bad","title":"bad","file":"../track.wav"},
         {"slug":"test__--track","title":"Second","file":null}]
        """);
    Check(partial.Rows.Select(x=>x.Outcome).SequenceEqual(["failed","failed","ok"]),"per-row rollback");
    Check(catalog.Search(new("別のタイトル")).Single().Id==id,"collision rollback");
    var oldHash=catalog.Find(id)!.Sha256;
    var swapped=await Site(JsonSerializer.Serialize(new[]{new {slug="release-track",title="別のタイトル",file="test.wav",
        replaceFile=new {previousSha256=oldHash,reason="new arrangement"}}}));
    var next=catalog.Search(new("別のタイトル")).Single();
    Check(next.Id!=id && swapped.Rows.Single().Outcome=="ok","site replacement");
    Check((await Detail(false)).GetProperty("changes")[0].GetProperty("current").GetString()==next.Sha256,"audit both hashes");
    File.Delete(trackFile);
    await Site(siteJson);
    var cleared=JsonSerializer.SerializeToElement(await catalog.Detail(next.Id,storage,false,default));
    Check(cleared.GetProperty("site").GetArrayLength()==0 && catalog.Find(next.Id)!=null,"confirmed absence clears mapping only");
    var swappedId=await catalog.Register(asset with {Replace=new(oldHash,"corrected take")},storage,default);
    Check(swappedId!=id && (await Detail(false)).GetProperty("changes").GetArrayLength()==2,"explicit local replacement");
    Check(await catalog.Register(asset with {Replace=new(oldHash,"corrected take")},storage,default)==swappedId
        && (await Detail(false)).GetProperty("changes").GetArrayLength()==2,"same bytes no-op");
    await File.WriteAllTextAsync(path,"third version");
    try{await catalog.Register(asset with {Replace=new(oldHash,"stale")},storage,default);throw new Exception("stale");}
    catch(ArgumentException){passed++;}
    var special=Directory.CreateDirectory(Path.Combine(root,"test__--track")).FullName;
    await File.WriteAllTextAsync(Path.Combine(special,"preview.wav"),"sample");
    await Site("""[{"slug":"test__--track","title":"Second","previewFile":"preview.wav"}]""");
    catalog.Update(id,"adopted");
    catalog.Update(id,"published",approval with {Slug="test__--track"});
    Check(reader.Public(new()).Single().Id=="test__--track","shared slug rules");
    using(var confirmed=new MemoryStream(Encoding.UTF8.GetBytes(siteJson)))
        Check((await catalog.ImportSite(confirmed,storage,"catalog",default,allowMassWithdrawal:true)).Reason==null,
            "confirmed preview withdrawal committed");
    Check(reader.Public(new()).Count==0,"omitted preview in nonempty snapshot");
    catalog.Update(id,"hold");
    Directory.CreateDirectory(Path.Combine(root,"site-track"));
    await File.WriteAllTextAsync(Path.Combine(root,"site-track","preview.wav"),"sample");
    using var index=new MemoryStream(Encoding.UTF8.GetBytes("""
        [{"slug":"site-track","title":"カタログの別名","file":null,"previewFile":"preview.wav"}]
        """));
    await catalog.ImportSite(index,storage,"catalog",default);
    Check(catalog.Search(new("別名")).Single().Id==id && reader.Public(new()).Count==0,"site aliases private");
    var siteRow=(await Detail(false)).GetProperty("site")[0];
    Check(siteRow.GetProperty("preview").GetBoolean(),"preview kept separate");
    Check(siteRow.GetProperty("genre").ValueKind==JsonValueKind.Null,"DB null");

    var archive=Path.Combine(root,"master.zip");
    var hash=catalog.Find(id)!.Sha256;
    var outputHash=catalog.Find(hidden)!.Sha256;
    using(var zip=ZipFile.Open(archive,ZipArchiveMode.Create))
    {
        zip.CreateEntryFromFile(Path.Combine(root,large.Key),"remastered.wav");
        using var entry=zip.CreateEntry("provenance.json").Open();
        JsonSerializer.Serialize(entry,new {kind="remaster",source_sha256=hash,output_sha256=outputHash,
            verification=new{status="verified",files=new Dictionary<string,string>{{"remastered.wav",outputHash}}},measurements=new{after=new{lufs=-14,dbtp=-1.2}},
            conditions=new{parameters=new{target_lufs=-14,ceiling_dbtp=-1}}});
    }
    var pair=await Catalog.InspectMaster(archive,new("local","master.zip","catalog"),"remaster",(_,_)=>Task.FromResult((-14d,-1.2d)),default);
    using(var tx=db.BeginTransaction())
    {
        Check(catalog.Link(pair,tx)==hidden,"lineage across duplicated output");
        tx.Commit();
    }
    File.Delete(Path.Combine(root,large.Key));
    var restored=JsonSerializer.SerializeToElement(await catalog.Detail(hidden,storage,false,default));
    Check(restored.GetProperty("lineage").GetArrayLength()==1 && restored.GetProperty("retrieval").GetProperty("Via").GetString()=="zip-entry","zip fallback");
    async Task RejectMaster(string status="verified", double lufs=-14,double peak=-1.2,
        string? sourceHash=null,string? output=null, double measured=-14,double measuredPeak=-1.2)
    {
        var bad=Directory.CreateTempSubdirectory("negative-").FullName;
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(bad,"remastered.wav"),new byte[65537]);
            await File.WriteAllTextAsync(Path.Combine(bad,"provenance.json"),JsonSerializer.Serialize(new{
                kind="remaster",source_sha256=sourceHash??hash,output_sha256=output??outputHash,
                verification=new{status,files=new Dictionary<string,string>{{"remastered.wav",outputHash}}},
                measurements=new{after=new{lufs,dbtp=peak}},conditions=new{parameters=new{target_lufs=-14,ceiling_dbtp=-1}}}));
            await Catalog.InspectMaster(bad,local,"test",(_,_)=>Task.FromResult((measured,measuredPeak)),default);
            throw new Exception("unverified master accepted");
        }
        catch(InvalidDataException){passed++;}
        finally { Directory.Delete(bad,true); }
    }
    await RejectMaster(status:"pending");
    await RejectMaster(peak:-.5);
    await RejectMaster(lufs:-13.49,measured:-13.49);
    Check(Catalog.OnTarget(-16.1,-15.6) && Catalog.OnTarget(-14.5,-14),"inclusive lower target");
    Check(Catalog.OnTarget(-15.6,-16.1) && Catalog.OnTarget(-13.5,-14),"inclusive upper target");
    Check(!Catalog.OnTarget(-16.1001,-15.6) && !Catalog.OnTarget(-15.5999,-16.1),"decimal target excess");
    await RejectMaster(lufs:-14.51,measured:-14.51);
    await RejectMaster(lufs:-14.5,measured:-14.501);
    await RejectMaster(measuredPeak:-1.2101);
    await RejectMaster(measured:-14.0101);
    Check((await Catalog.InspectMaster(archive,new("local","master.zip","catalog"),"boundary",
        (_,_)=>Task.FromResult((-14.01,-1.21)),default)).SourceHash==hash,"inclusive decimal tolerance");
    await RejectMaster(sourceHash:"bad");
    await RejectMaster(output:hash);
    await RejectMaster(measured:-13.75);
    await RejectMaster(measuredPeak:-.99);
    await RejectMaster(measured:double.NaN);
    using(var empty=ZipFile.Open(Path.Combine(root,"empty.zip"),ZipArchiveMode.Create)){}
    try{await Catalog.InspectMaster(Path.Combine(root,"empty.zip"),local,"test",(_,_)=>throw new Exception(),default);
        throw new Exception("missing entry");}
    catch(InvalidDataException){passed++;}
    foreach(var mode in new[]{"foreign","temporary","missing","delay","denied"})
    {
        using var remote=new Storage(new Dictionary<string,string>(),_=>mode=="missing"?null:"stub",
            new NegativeStub(mode),TimeSpan.FromMilliseconds(40));
        try
        {
            await remote.Measure(new("onedrive","test"),default);
            throw new Exception("invalid download");
        }
        catch(Exception e) when(e is IOException or OperationCanceledException or UnauthorizedAccessException)
        { Check((mode=="delay")== (e is OperationCanceledException),mode); }
    }
    if(!OperatingSystem.IsWindows())
    {
        File.CreateSymbolicLink(Path.Combine(root,"redirect.wav"),path);
        try {storage.Canonical(local with {Key="redirect.wav"});throw new Exception("symlink");}
        catch(UnauthorizedAccessException){passed++;}
    }
    await CliChecks.Run(root,Check);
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

sealed class NegativeStub(string mode):HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        if(mode=="missing" || request.RequestUri?.Host!="graph.microsoft.com")throw new Exception("unexpected access");
        if(mode=="delay")await Task.Delay(Timeout.Infinite,ct);
        return new HttpResponseMessage(mode switch {
            "denied"=>HttpStatusCode.Forbidden,"temporary"=>HttpStatusCode.TemporaryRedirect,_=>HttpStatusCode.Found
        }) {Headers={Location=new UriBuilder("https",mode=="foreign"?"example.invalid":"download.1drv.com").Uri}};
    }
}
