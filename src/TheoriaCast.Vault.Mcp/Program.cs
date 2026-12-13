using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using TheoriaCast.Vault;

var json=new JsonSerializerOptions(JsonSerializerDefaults.Web) {
    UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
    PropertyNameCaseInsensitive=false, AllowDuplicateProperties=false, MaxDepth=12 };

if (args is not ["public"]) return 2;
try
{
    Console.InputEncoding=new UTF8Encoding(false);
    Console.OutputEncoding=new UTF8Encoding(false);
    var path=Environment.GetEnvironmentVariable("THEORIACAST_VAULT_DB");
    if (string.IsNullOrWhiteSpace(path)) return 2;
    using var db=Catalog.Open(path,readOnly:true);
    var server=new Server(new Catalog(db),json);
    await server.Serve(Console.In,Console.Out,Console.Error);
    return 0;
}
catch(Exception)
{
    Console.Error.WriteLine("Cannot serve the read-only catalog.");
    return 1;
}

public sealed class Server(Catalog catalog,JsonSerializerOptions json,Func<long>? nowMillis=null)
{
    const int MaxFrame=32768;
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
        Tool("vault_search","Search published metadata only.",Schema(search));
        Tool("vault_get","Read published metadata and the official page.",Schema(get,"id"));
        return result;
    }

    static string Required(JsonObject obj,string key)=>obj[key]?.GetValue<string>()??throw new ArgumentException();
    static void Only(JsonObject obj,params string[] fields)
    {
        if(obj.Any(x=>!fields.Contains(x.Key))) throw new ArgumentException();
    }
    object? Call(string name,JsonObject a)
    {
        switch(name)
        {
            case "vault_search":
                Only(a,"query","kind","limit","offset");
                return catalog.Public(a.Deserialize<Filter>(json)!);
            case "vault_get":
                Only(a,"id");
                return catalog.Public(new(),Required(a,"id")).SingleOrDefault();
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
            long now=nowMillis?.Invoke()??Environment.TickCount64;
            while(requests.TryPeek(out var at) && now-at>=60000) requests.Dequeue();
            bool limited=requests.Count>=60;
            if(!limited)requests.Enqueue(now);
            var msg=JsonSerializer.Deserialize<JsonObject>(line,json)??throw new ArgumentException();
            id=msg["id"];
            if(msg.ContainsKey("id") && id==null)return Error(-32600,"Invalid request");
            if(id is not null && id.GetValueKind() is not (JsonValueKind.String or JsonValueKind.Number))
            { id=null; return Error(-32600,"Invalid request"); }
            if(limited) {status="limited";return id==null?null:Error(-32029,"Too many requests");}
            if(msg["jsonrpc"]?.GetValueKind()!=JsonValueKind.String || (string?)msg["jsonrpc"]!="2.0"
               || msg["method"]?.GetValueKind()!=JsonValueKind.String)return Error(-32600,"Invalid request");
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
                    {
                        var arguments=parameters["arguments"]?.AsObject()??new();
                        try
                        {
                            var answer=Call(name,arguments);
                            result=new {content=new[]{new{type="text",text=JsonSerializer.Serialize(answer,json)}}};
                        }
                        catch(Exception ex) when(ex is not JsonException)
                        {
                            var text="Invalid arguments or unavailable resource";
                            result=new {isError=true,content=new[]{new{type="text",text}}};
                            status="tool_failed";
                        }
                    }
                    break;
                default:return Error(-32601,"Method not found");
            }
            if(status!="tool_failed")status="ok";
            return JsonSerializer.Serialize(new {jsonrpc="2.0",id,result},json);
        }
        catch(Exception) {return Error(-32602,"Invalid request or unavailable resource");}
        finally {await audit.WriteLineAsync($"{DateTimeOffset.UtcNow:O} public {action} {status}");}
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
                await Dispatch();
            }
        }
        if(line.Length>0)await Dispatch();

        async Task Dispatch()
        {
            var response=await Handle(line.Length>MaxFrame?"":line.ToString(),audit);
            line.Clear();
            if(response!=null) {await output.WriteLineAsync(response);await output.FlushAsync();}
        }
    }
}
