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
        async Task<(int Code,string Output,string Error)> Cli(string mode,string text,params string[] options)
        {
            var command=Path.Combine(AppContext.BaseDirectory,"TheoriaCast.Vault.Mcp"+(OperatingSystem.IsWindows()?".exe":""));
            var info=new ProcessStartInfo(command)
            {
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
                RedirectStandardOutput=true,RedirectStandardError=true,StandardInputEncoding=new UTF8Encoding(false)
            };
            info.ArgumentList.Add(mode);
            foreach(var option in options)info.ArgumentList.Add(option);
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
        long LoggedRows()
        {
            using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT count(*) FROM vault_site_log";
            return (long)cmd.ExecuteScalar()!;
        }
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
        const string confirmation="--allow-mass-withdrawal";
        var priorLog=LoggedRows();
        var rejectedSwap=await Cli("site",swap);
        check(rejectedSwap.Code==1 && rejectedSwap.Error.Contains("Would withdraw 1 of 1")
            && catalog.Public(new()).Single().Id=="theme" && catalog.Search(new("new")).Count==0
            && LoggedRows()==priorLog && catalog.LocationHash(new("local","theme/sample.wav","test"))==catalog.Find(id)!.Sha256,
            "replacement withdrawal counted and all tentative edits rolled back");
        check((await Cli("site",swap,confirmation)).Code==0 && catalog.Public(new()).Count==0,"confirmed replacement revoked");
        var next=catalog.Search(new("new")).Single().Id;
        catalog.Update(next,"adopted",license:"egumarumusic");
        check((await Cli("approve",publish.Replace(id,next))).Code==0 && (await Cli("site",swap)).Code==0
            && catalog.Public(new()).Count==1,"site replacement replay retains explicit approval");
        priorLog=LoggedRows();
        foreach(var options in new[]{Array.Empty<string>(),new[]{confirmation}})
        {
            var empty=await Cli("site","[]",options);
            using var response=JsonDocument.Parse(empty.Output);
            check(empty.Code==1 && response.RootElement.GetProperty("reason").GetString()=="empty_site_list"
                && empty.Error.Contains("empty_site_list") && catalog.Public(new()).Single().Id=="theme"
                && LoggedRows()==priorLog,"empty snapshot cannot be forced");
        }
        var cantWrite=await Cli("public","",confirmation);
        check(cantWrite.Code==2 && catalog.Public(new()).Count==1,"confirmation is limited to site CLI");

        var listing=JsonSerializer.Deserialize<List<JsonElement>>(swap)!;
        var companions=new[]{"one","two","three"};
        foreach(var slug in companions)
        {
            Directory.CreateDirectory(Path.Combine(root,slug));
            File.WriteAllText(Path.Combine(root,slug,"song.wav"),slug);
            listing.Add(JsonSerializer.SerializeToElement(new {slug,title=slug,file="song.wav"}));
        }
        string Set(int count)=>JsonSerializer.Serialize(listing.Take(count));
        async Task ApproveCompanions(IEnumerable<string> slugs)
        {
            foreach(var slug in slugs)
            {
                var asset=catalog.Search(new(slug)).Single();
                catalog.Update(asset.Id,"adopted",license:"egumarumusic");
                check((await Cli("approve",JsonSerializer.Serialize(new {id=asset.Id,publication=new {publicTitle=slug,slug}}))).Code==0,
                    "companion approval "+slug);
            }
        }
        check((await Cli("site",Set(4))).Code==0,"ordinary full import");
        await ApproveCompanions(companions);
        check((await Cli("site",Set(2))).Code==0 && catalog.Public(new()).Count==2,"exactly half does not require confirmation");
        check((await Cli("site",Set(4))).Code==0 && catalog.Public(new()).Count==2,"relisting is private");
        await ApproveCompanions(["two"]);
        const string brokenListing="""[{"slug":"theme","title":"new","file":"sample.wav"},{"slug":"one","title":"one","file":"../invalid.wav"}]""";
        var failedRow=await Cli("site",brokenListing);
        using(var details=JsonDocument.Parse(failedRow.Output))
        {
            var rejection=details.RootElement;
            var failed=rejection.GetProperty("rows").EnumerateArray().Single();
            check(failedRow.Code==1 && rejection.GetProperty("publicBefore").GetInt32()==3
                && rejection.GetProperty("wouldWithdraw").GetInt32()==2 && failed.GetProperty("slug").GetString()=="one"
                && failed.GetProperty("outcome").GetString()=="failed" && catalog.Public(new()).Count==3,
                "two of three rejected with failed row diagnostics");
        }
        check((await Cli("site",Set(2))).Code==0 && catalog.Public(new()).Count==2,"one of three accepted");
        check((await Cli("site",Set(4))).Code==0,"restore listings before reapproval");
        await ApproveCompanions(["two","three"]);
        priorLog=LoggedRows();
        var mass=await Cli("site",Set(1));
        using(var report=JsonDocument.Parse(mass.Output))
            check(mass.Code==1 && mass.Error.Contains(confirmation) &&
                report.RootElement.GetProperty("reason").GetString()=="mass_withdrawal_requires_confirmation"
                && report.RootElement.GetProperty("wouldWithdraw").GetInt32()==3
                && report.RootElement.GetProperty("publicBefore").GetInt32()==4
                && report.RootElement.GetProperty("rows").GetArrayLength()==0
                && catalog.Public(new()).Count==4 && LoggedRows()==priorLog,"guard and diagnostics for three of four");
        check((await Cli("site",Set(1),confirmation)).Code==0 && catalog.Public(new()).Single().Id=="theme",
            "confirmed three of four");
        var second=await Cli("internal","""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"vault_get","arguments":{"id":"x","content":true}}}
            """);
        check(second.Code==0 && second.Output.Contains("null") && !second.Output.Contains("isError"),"internal process");
    }
}
