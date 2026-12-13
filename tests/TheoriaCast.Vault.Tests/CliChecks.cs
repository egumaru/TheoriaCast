using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TheoriaCast.Vault;

internal static class CliChecks
{
    public static async Task Run(string parent,Action<bool,string> check)
    {
        var root=Directory.CreateDirectory(Path.Combine(parent,"cli")).FullName;
        var dbFile=Path.Combine(root,"db.sqlite");
        var track=Directory.CreateDirectory(Path.Combine(root,"theme")).FullName;
        File.WriteAllText(Path.Combine(track,"sample.wav"),"test");
        var json=JsonSerializerOptions.Web;
        async Task<(int Code,string Output,string Error)> Cli(string mode,string text)
        {
            var command=Path.Combine(AppContext.BaseDirectory,"TheoriaCast.Vault.Mcp"+(OperatingSystem.IsWindows()?".exe":""));
            var info=new ProcessStartInfo(command)
            {
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
                RedirectStandardOutput=true,RedirectStandardError=true,StandardInputEncoding=new UTF8Encoding(false)
            };
            info.ArgumentList.Add(mode);
            info.Environment["THEORIACAST_VAULT_DB"]=dbFile;
            info.Environment["THEORIACAST_VAULT_ROOTS"]=JsonSerializer.Serialize(new {test=root});
            info.Environment["THEORIACAST_VAULT_SITE_MOUNT"]="test";
            info.Environment.Remove("THEORIACAST_VAULT_GDRIVE_TOKEN");
            info.Environment.Remove("THEORIACAST_VAULT_ONEDRIVE_TOKEN");
            using var process=Process.Start(info)!;
            var stdout=process.StandardOutput.ReadToEndAsync();
            var stderr=process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteAsync(text);
            process.StandardInput.Close();
            await process.WaitForExitAsync();
            return (process.ExitCode,await stdout,await stderr);
        }

        string receipt=JsonSerializer.Serialize(new Receipt(new("test","audio",new("local","theme/sample.wav","test")),
            new(Convert.ToHexString(SHA256.HashData("test"u8)),4)),json);
        var imported=await Cli("import",receipt+"\n{\n"+receipt);
        check(imported.Code!=0 && imported.Error.Contains("row 2") &&
            imported.Output.Split('\n',StringSplitOptions.RemoveEmptyEntries).Length==2,"row-level import CLI");
        var site=await Cli("site","""[{"slug":"theme","title":"曲","file":"sample.wav"},{"slug":"..","title":"bad"}]""");
        check(site.Code!=0 && site.Output.Contains("failed") && site.Output.Contains("\"ok\""),"mixed site CLI");
        using var db=Catalog.Open(dbFile);
        var catalog=new Catalog(db);
        var id=catalog.Search(new()).Single().Id;
        var publish=JsonSerializer.Serialize(new {id,publication=new {publicTitle="曲",slug="theme"}});
        catalog.Update(id,"adopted");
        check((await Cli("approve",publish)).Code!=0 && catalog.Find(id)?.License=="unverified","approve preserves unknown license");
        catalog.Update(id,"hold",license:"egumarumusic");
        check((await Cli("approve",publish)).Code!=0 && catalog.Public(new()).Count==0,"hold cannot be approved");
        catalog.Update(id,"adopted");
        check((await Cli("approve",publish.Replace("theme","other"))).Code!=0,"unmatched site slug");
        check((await Cli("approve",publish)).Code==0 && catalog.Public(new()).Single().Id=="theme","approved CLI");
        var blocked=await Cli("public","""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"vault_update","arguments":{"id":"theme","status":"hold"}}}
            """);
        check(blocked.Code==0 && blocked.Output.Contains("-32602") && catalog.Public(new()).Count==1,"public process rejects writes");
        File.WriteAllText(Path.Combine(track,"sample.wav"),"new master");
        var swap=JsonSerializer.Serialize(new[]{new {slug="theme",title="new",file="sample.wav",
            replaceFile=new {previousSha256=catalog.Find(id)!.Sha256,reason="replace audio"}}});
        check((await Cli("site",swap)).Code==0 && catalog.Public(new()).Count==0,"site replacement revoked");
        var next=catalog.Search(new("new")).Single().Id;
        catalog.Update(next,"adopted",license:"egumarumusic");
        check((await Cli("approve",publish.Replace(id,next))).Code==0 && (await Cli("site",swap)).Code==0
            && catalog.Public(new()).Count==1,"site replacement replay retains explicit approval");
        check((await Cli("site","[]")).Code==0 && catalog.Public(new()).Count==0,"empty snapshot CLI");
        check((await Cli("site",swap)).Code==0 && catalog.Public(new()).Count==0,"relisting is private");
        var second=await Cli("internal","""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"vault_get","arguments":{"id":"x","content":true}}}
            """);
        check(second.Code==0 && second.Output.Contains("null") && !second.Output.Contains("isError"),"internal process");
    }
}
