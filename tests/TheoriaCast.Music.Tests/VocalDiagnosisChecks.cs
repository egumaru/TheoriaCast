using System.Text.Json;
using TheoriaCast.Music;
using TheoriaCast.Music.Api;
using TheoriaCast.Music.Mcp;
using AIKernel.Dtos.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

internal static class VocalDiagnosisChecks
{
    private const string Header="X:1\nT:test\nM:4/4\nL:1/16\nQ:1/4=120\nK:Dm\n";
    private const string Intro="% intro\nV: Vocal\nZ2|z14c2|\nV: Ins\nZ3|\n";
    private const string Verse="% verse\nV: Vocal\n\"Dm\"d8-d8-|d4e4f8|z16|z8g4a4|b16|\nV: Ins\nZ5|\n";

    public static async Task Check(MusicStore store)
    {
        static void Require(bool ok,string reason) {if(!ok)throw new Exception(reason);}
        var score=Header+Intro+Verse;
        var job=new JobSpec("generate_vocal","test","今日\nきって",style:"D minor, 100 BPM, approximately 44 seconds, 0.8 seconds of silence",
            seconds:16,bpm:120,readings:new(){{"今日","きょう"}},score_abc:score);
        var mcp=new MusicTools(store);
        JsonElement Run(string abc)=>JsonSerializer.SerializeToElement(mcp.DiagnoseVocalTake(
            new(job:job,score_abc:abc,section_lines:[[],[0,1]])));
        var good=Run(score);
        var summary=good.GetProperty("summary");
        Require(summary.GetProperty("total_bars").GetInt32()==8 && summary.GetProperty("score_seconds").GetDouble()==16,"Score duration");
        Require(summary.GetProperty("contradictions").GetArrayLength()==2,"Tempo and duration flags");
        var verse=good.GetProperty("sections")[1];
        Require(verse.GetProperty("note_attacks").EnumerateArray().Select(n=>n.GetInt32()).SequenceEqual([4,3]),"Entry pickup, tied notes, cross-phrase pickup");
        Require(verse.GetProperty("mora_count").GetInt32()==5 && verse.GetProperty("density_ratio").GetDouble()==5d/7,"Kana density");
        string accidental=Header+Intro+"% verse\nV: Vocal\n^F16-|F8=F8|\nV: Ins\nZ2|\n";
        Require(Run(accidental).GetProperty("summary").GetProperty("total_capacity").GetInt32()==3,"Cross-bar accidental tie");
        foreach(var bad in new[]{score.Replace("d8-d8-","d8-e8-"),score.Replace("b16|","b8|"),
            score.Replace("b16|","|:b16:|"),score.Replace("b16|","(3b16|"),score.Replace("b16|","[bd]16|"),
            score.Replace("Z5","Z4"),score.Replace("Z5","Z999999999"),score.Replace("b16|","b16-|")})
        {
            var result=Run(bad);
            Require(result.GetProperty("parse_status").GetString()=="unparseable" && result.GetProperty("summary").ValueKind==JsonValueKind.Null,"Fail closed: "+bad);
        }
        Require(VocalDiagnosis.Mora("キャット、コーヒー",new Dictionary<string,string>())==7,"Yoon, sokuon, long vowels");
        Require(VocalDiagnosis.Mora("きょう未知",new Dictionary<string,string>())==null,"Unresolved reading");
        foreach(var (meter,unit,tempo,notes,count,seconds) in new[]{
            ("3/4","1/8","1/4=120","C2D2E2|",3,1.5),("6/8","1/8","3/8=90","C3-C3|",1,4d/3),
            ("2/4","1/16","1/4=60","z6C2|",1,2d),("4/4","1/8","1/8=120","Z|",0,4d),
            ("5/4","1/8","1/4=100","^C5-_D5|",1,3d)}){
            var abc=$"M:{meter}\nL:{unit}\nQ:{tempo}\nK:C\n% verse\nV: Vocal\n{notes}\nV: Ins\nZ|";
            var measure=VocalDiagnosis.Analyze(job,abc,"provided")["summary"]!;
            Require((int)measure["total_capacity"]! ==count && Math.Abs((double)measure["score_seconds"]!-seconds)<1e-9,"Hand counted metre "+meter);
        }
        Require(VocalDiagnosis.Mora("ぁ あぁ ファ んっ きって く〜 ヵヶ",new Dictionary<string,string>())==12,"Small kana, terminal sokuon and wave dash");
        var worker=VocalDiagnosis.Analyze(job with{style="",prompt_md="Key: Gm"},score,"provided","Japanese vocals, approximately 14 seconds, clean ending");
        Require((int)worker["summary"]!["worker_requested_model_seconds"]! ==14 &&
            worker["summary"]!["conflicts"]!.AsArray().All(c=>(string?)c!["kind"]=="key_mismatch"),"Worker duration excluded from user declarations");
        Require((string?)VocalDiagnosis.Analyze(job,null,"none")["parse_status"]=="no_score","Missing score");
        Require(VocalDiagnosis.Mora("今日　月",new Dictionary<string,string>{{"今日　月","きょう　つき"}})==4,"Full-width phrase dictionary");
        var unknown=JsonSerializer.SerializeToElement(mcp.DiagnoseVocalTake(new(job:job)));
        Require(unknown.GetProperty("sections")[1].GetProperty("density_ratio").ValueKind==JsonValueKind.Null,"No invented lyric allocation");
        Require(!store.Jobs().Any(),"Diagnostic created a job");
        var identity=new RequestIdentity("client",new HashSet<string>{"client"});
        var command=new VocalDiagnosisRequest(job:job,section_lines:[[],[0,1]]);
        var rpc=await mcp.CallAsync("diagnose_vocal_take",JsonSerializer.SerializeToElement(new{input=command}),identity,default);
        using var body=new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(command));
        var api=new MusicEndpoints(store,NullLogger<MusicEndpoints>.Instance);
        var reply=await api.InvokeAsync("diagnoseVocalTake",new ApiInvocation(body,new Dictionary<string,string>(),
            new Dictionary<string,string>(),null,identity),default);
        Require(reply.StatusCode==200 && rpc.GetProperty("sections")[1].GetProperty("total_capacity").GetInt32()==7,
            "API and MCP operation dispatch");
        Console.WriteLine("PASS: vocal ABC fixtures, pickup ownership, ties, morae, declarations, fail-closed parsing, API and MCP");
    }

    // Read local calibration observations, without touching a library or starting a worker.
    public static void Calibrate(string input,string output)
    {
        using var json=JsonDocument.Parse(File.ReadAllBytes(input));
        var results=json.RootElement.EnumerateArray().Select(row=>{
            var request=row.GetProperty("request").Deserialize<VocalDiagnosisRequest>()!;
            string? style=row.TryGetProperty("model_style",out var value)?value.GetString():null;
            return new {id=row.GetProperty("id").GetString(),group=row.GetProperty("group").GetString(),
                result=VocalDiagnosis.Analyze(request.job!,request.score_abc,"recorded_score",style,request.section_lines,request.whisper,
                    evidence:row.TryGetProperty("evidence",out var facts)?facts.Deserialize<VocalEvidence>():null)};
        }).ToArray();
        File.WriteAllText(output,JsonSerializer.Serialize(results,new JsonSerializerOptions{WriteIndented=true}));
    }
}
