using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using TheoriaCast.Vault;

var json=new JsonSerializerOptions(JsonSerializerDefaults.Web) {
    UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
    PropertyNameCaseInsensitive=false, AllowDuplicateProperties=false, MaxDepth=12 };
if (args.Length!=1 || args[0] is not ("public" or "internal" or "import" or "approve" or "site"))
    return 2;
try
{
    Console.InputEncoding=new UTF8Encoding(false);
    Console.OutputEncoding=new UTF8Encoding(false);
    string Setting(string key)=>Environment.GetEnvironmentVariable("THEORIACAST_VAULT_"+key)
        ?? throw new ArgumentException();
    bool readOnly=args[0]=="public";
    using var db=Catalog.Open(Setting("DB"),readOnly);
    var catalog=new Catalog(db);
    if(args[0]=="import")
    {
        // Offline receipts from a trusted scanner only. This operation has no MCP binding.
        using var tx=db.BeginTransaction();
        while(Console.ReadLine() is {} line)
        {
            var receipt=JsonSerializer.Deserialize<Receipt>(line,json) ?? throw new ArgumentException();
            catalog.Attach(receipt,tx);
        }
        tx.Commit();
        return 0;
    }
    if(args[0]=="approve")
    {
        var p=JsonSerializer.Deserialize<ReleaseRequest>(Console.ReadLine()!,json) ?? throw new ArgumentException();
        catalog.Update(p.Id,"published",p.Publication,"egumarumusic");
        return 0;
    }
    using var storage=readOnly?null:new Storage(
        JsonSerializer.Deserialize<Dictionary<string,string>>(Setting("ROOTS"),json)!,
        name=>Environment.GetEnvironmentVariable("THEORIACAST_VAULT_"+name.ToUpperInvariant()+"_TOKEN"));
    if(args[0]=="site")
    {
        await catalog.ImportSite(Console.OpenStandardInput(),storage!,Setting("SITE_MOUNT"),default);
        return 0;
    }
    var server=new Server(catalog,storage,json);
    await server.Serve(Console.In,Console.Out,Console.Error);
    return 0;
}
catch(Exception e)
{
    if(args[0]=="import") Console.Error.WriteLine(e.GetType().Name);
    Console.Error.WriteLine("Vault startup or offline operation failed. Check mode, input, permissions and configuration.");
    return 1;
}

record ReleaseRequest(string Id,Approval Publication);

public sealed class Server(Catalog catalog,Storage? storage,JsonSerializerOptions json)
{
    const int MaxFrame=32768;
    bool Internal => storage!=null;
    readonly Queue<long> requests=new();
    bool initialized;
    static object Text(string description)=>new { type="string",description };
    static object Schema(Dictionary<string,object> properties,params string[] required)=>
        new { type="object",properties,required,additionalProperties=false };
    Dictionary<string,object> Tools()
    {
        var search=new Dictionary<string,object>{
            ["query"]=Text("Title contains"),["kind"]=Text("Media type"),
            ["limit"]=new {type="integer",minimum=1,maximum=100},["offset"]=new {type="integer",minimum=0}
        };
        var get=new Dictionary<string,object>{["id"]=Text("ID returned by search")};
        var result=new Dictionary<string,object>();
        void Tool(string name,string description,object schema,bool read=true)=>
            result.Add(name,new { name, description,inputSchema=schema,annotations=new {readOnlyHint=read} });
        if(Internal)
        {
            foreach(var f in new[]{"status","store","license","model"}) search[f]=Text("Exact match");
            get["content"]=new {type="boolean",description="Include verified bytes up to 64 KiB"};
            var evidence=Schema(new(){["model"]=Text("Generation model"),["method"]=Text("Process"),["decision"]=Text("Review notes")});
            Tool("vault_register","Hash and register one storage location. Never publishes.",Schema(new(){
                ["title"]=Text("Private name"),["kind"]=Text("audio, video, image, recipe, document or archive"),
                ["location"]=Schema(new(){["store"]=Text("local, gdrive or onedrive"),["key"]=Text("Relative path or item ID"),
                    ["mount"]=Text("Local root name"),["member"]=Text("Local archive entry")},"store","key"),
                ["primary"]=new{type="boolean"},["license"]=Text("unverified or egumarumusic"),["provenance"]=evidence
            },"title","kind","location"),false);
            Tool("vault_update","Set review status and revoke public visibility. Does not publish.",Schema(new(){
                ["id"]=Text("Private ID"),["status"]=Text("unreviewed, reviewed, adopted, hold, rejected or published"),
                ["license"]=Text("unverified or egumarumusic"),["provenance"]=evidence
            },"id","status"),false);
        }
        Tool("vault_search","Combine metadata filters (AND).",Schema(search));
        Tool("vault_get",Internal?"Read provenance and verified retrieval options.":"Read released metadata and official page.",Schema(get,"id"));
        return result;
    }

    static string Required(JsonObject obj,string key)=>obj[key]?.GetValue<string>()??throw new ArgumentException();
    static void Only(JsonObject obj,params string[] fields)
    {
        if(obj.Any(x=>!fields.Contains(x.Key))) throw new ArgumentException();
    }
    async Task<object?> Call(string name,JsonObject a,CancellationToken ct)
    {
        switch(name)
        {
            case "vault_search":
                if(!Internal) Only(a,"query","kind","limit","offset");
                var filter=a.Deserialize<Filter>(json)!;
                return Internal ? catalog.Search(filter) : catalog.Public(filter);
            case "vault_get":
                var id=Required(a,"id");
                if(storage==null)
                {
                    Only(a,"id");
                    return catalog.Public(new(),id).SingleOrDefault();
                }
                Only(a,"id","content");
                return await catalog.Detail(id,storage,(bool?)a["content"]??false,ct);
            case "vault_register" when storage!=null:
                var registration=a.Deserialize<Registration>(json)!;
                var key=await catalog.Register(registration,storage,ct);
                return new {id=key};
            case "vault_update" when storage!=null:
                Only(a,"id","status","license","provenance");
                catalog.Update(Required(a,"id"),Required(a,"status"),license:(string?)a["license"],
                    provenance:a["provenance"]?.Deserialize<Evidence>(json));
                return new {updated=true};
            default:throw new ArgumentException();
        }
    }

    async Task<string?> Handle(string line,TextWriter audit)
    {
        JsonNode? id=null;
        var action="invalid";
        var status="error";
        string Error(int code,string message)=>JsonSerializer.Serialize(new {jsonrpc="2.0",id,error=new{code,message}},json);
        try
        {
            long now=Environment.TickCount64;
            while(requests.TryPeek(out var at) && now-at>=60000) requests.Dequeue();
            bool limited=requests.Count>=60;
            if(!limited)requests.Enqueue(now);
            var msg=JsonSerializer.Deserialize<JsonObject>(line,json)??throw new ArgumentException();
            id=msg["id"];
            if(id is not null && id.GetValueKind() is not (JsonValueKind.String or JsonValueKind.Number))
            { id=null; return Error(-32600,"Invalid request"); }
            if(limited) {status="limited";return id==null?null:Error(-32029,"Too many requests");}
            if((string?)msg["jsonrpc"]!="2.0")return Error(-32600,"Invalid request");
            var method=Required(msg,"method");
            if(id==null) {status="notification";return null;}
            if(!initialized && method is not ("initialize" or "ping"))return Error(-32002,"Initialize first");
            object result;
            switch(method)
            {
                case "initialize":
                    action="initialize";
                    var version=(string?)msg["params"]?["protocolVersion"];
                    result=new {protocolVersion=version is "2024-11-05" or "2025-03-26" or "2025-11-25"?version:"2025-06-18",
                        capabilities=new{tools=new{}},serverInfo=new{name="TheoriaCast.Vault",version="0.1.0"}};
                    initialized=true;
                    break;
                case "ping": action="ping"; result=new{}; break;
                case "tools/list": action="list"; result=new {tools=Tools().Values}; break;
                case "tools/call":
                    var parameters=msg["params"]!.AsObject();
                    var name=Required(parameters,"name");
                    if(!Tools().ContainsKey(name))return Error(-32602,"Invalid tool");
                    action=name;
                    using(var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(5)))
                    {
                        var answer=await Call(name,parameters["arguments"]?.AsObject()??new(),timeout.Token);
                        result=new {content=new[]{new{type="text",text=JsonSerializer.Serialize(answer,json)}}};
                    }
                    break;
                default:return Error(-32601,"Method not found");
            }
            status="ok";
            return JsonSerializer.Serialize(new {jsonrpc="2.0",id,result},json);
        }
        catch(Exception) {return Error(-32602,"Invalid request or unavailable resource");}
        finally {await audit.WriteLineAsync($"{DateTimeOffset.UtcNow:O} {(Internal?"internal":"public")} {action} {status}");}
    }

    public async Task Serve(TextReader input,TextWriter output,TextWriter audit)
    {
        var line=new StringBuilder();
        var buf=new char[4096];
        int n;
        while((n=await input.ReadAsync(buf))>0)
        {
            for(int i=0;i<n;i++)
            {
                if(buf[i]!='\n')
                {
                    if(line.Length<=MaxFrame)line.Append(buf[i]);
                    continue;
                }
                var response=await Handle(line.Length>MaxFrame?"":line.ToString(),audit);
                line.Clear();
                if(response!=null) {await output.WriteLineAsync(response);await output.FlushAsync();}
            }
        }
    }
}
