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
        foreach(var (bad,reason) in new[]{
            (score.Replace("d8-d8-","d8-e8-"),"Tie changes pitch"),(score.Replace("b16|","b8|"),"Incomplete bar"),
            (score.Replace("b16|","|:b16:|"),"Repeat bars"),(score.Replace("b16|","(3b16|"),"Unsupported ABC token at (3"),
            (score.Replace("b16|","[bd]16|"),"Unsupported ABC token at [bd]"),(score.Replace("Z5","Z4"),"Missing or unequal voice lengths"),
            (score.Replace("Z5","Z999999999"),"Too many bars"),(score.Replace("b16|","b16-|"),"Unfinished tie"),
            (score.Replace("b16|","{a}b16|"),"Unsupported ABC token at {a}"),(score.Replace("b16|","(b8b8)|"),"Unsupported ABC token at (b8"),
            (score+"w:words","Unsupported inline field: w:")})
        {
            var result=Run(bad);
            Require(result.GetProperty("parse_status").GetString()=="unparseable" && result.GetProperty("summary").ValueKind==JsonValueKind.Null &&
                result.GetProperty("reason").GetString()!.Contains(reason),"Expected rejection: "+reason);
        }
        Require(VocalDiagnosis.Mora("キャット、コーヒー",new Dictionary<string,string>())==7,"Yoon, sokuon, long vowels");
        Require(VocalDiagnosis.Mora("きょう未知",new Dictionary<string,string>())==4,"Dictionary readings for ordinary kanji");
        Require(VocalDiagnosis.Mora("きょうXYZ",new Dictionary<string,string>())==null,"Unresolved reading");
        foreach(var (meter,unit,tempo,notes,count,seconds) in new[]{
            ("3/4","1/8","1/4=120","C2D2E2|",3,1.5),("6/8","1/8","3/8=90","C3-C3|",1,4d/3),
            ("2/4","1/16","1/4=60","z6C2|",1,2d),("4/4","1/8","1/8=120","Z|",0,4d),
            ("5/4","1/8","1/4=100","^C5-_D5|",1,3d)}){
            var abc=$"M:{meter}\nL:{unit}\nQ:{tempo}\nK:C\n% verse\nV: Vocal\n{notes}\nV: Ins\nZ|";
            var measure=VocalDiagnosis.Analyze(job,abc,"provided")["summary"]!;
            Require((int)measure["total_capacity"]! ==count && Math.Abs((double)measure["score_seconds"]!-seconds)<1e-9,"Hand counted metre "+meter);
        }
        Require(VocalDiagnosis.Mora("ぁ あぁ ファ んっ きって く〜 ヵヶ",new Dictionary<string,string>())==12,"Small kana, terminal sokuon and wave dash");
        foreach(var (word,n) in new[]{("あっ",1),("きって",3),("あ〜",2),("あ～",2),("ららら♪",3),("ゃ",1),("（コーラス）夢",2)})
            Require(VocalDiagnosis.Mora(word,new Dictionary<string,string>())==n,"Mora rules: "+word);
        Require(VocalLyrics.Read(job with{lyrics="ト書き：ピアノ\n[Verse]\n窓の月"}).Length==1,"Stage directions and section headings excluded");
        Require(VocalDiagnosis.Mora("ﾕﾒ",new Dictionary<string,string>{{"ゆめ","よるのゆめ"}})==5,"Normalize kana before substitutions");
        var worker=VocalDiagnosis.Analyze(job with{style="",prompt_md="Key: Gm"},score,"provided","Japanese vocals, approximately 14 seconds, clean ending");
        Require((int)worker["summary"]!["worker_requested_model_seconds"]! ==14 &&
            worker["summary"]!["conflicts"]!.AsArray().All(c=>(string?)c!["kind"]=="key_mismatch"),"Worker duration excluded from user declarations");
        Require((string?)VocalDiagnosis.Analyze(job,null,"none")["parse_status"]=="no_score","Missing score");
        const string parts="イントロ8秒、サビ前に2秒のブレイク、fade out over the last 5 seconds, 4 seconds long intro, 0.8 seconds of silence";
        var durations=VocalDiagnosis.Analyze(job with{seconds=162,style=parts,prompt_md="2分42秒"},score,"provided");
        var durationFlags=durations["summary"]!["conflicts"]!.AsArray().Where(f=>(string?)f!["kind"]=="style_duration_conflict").ToArray();
        Require(durationFlags.Length==1 && (double)durationFlags[0]!["declared_seconds"]! ==162 &&
            (string?)durations["suggested_changes"]!["prompt_md"]=="" && durations["suggested_changes"]!["style"]==null,
            "Whole-song duplicate removed as one value, arrangement durations preserved");
        const string notation="4分音符で刻む、8分の6拍子、2分音符、16分の刻み、4分の3拍子、8分休符、16分刻み";
        foreach(string field in new[]{"style","prompt_md"}){
            foreach(var (suffix,seconds) in new (string,double?)[]{
                ("",null),("、約2分",null),("、4分の1",null),(", 約2分42秒",162),(", 2分間",120),
                (", 2分間30秒",150),(", ２分４２秒",162),(", １．５分間",90),
                (", 2 minutes",120),(", 2 minutes 42 seconds",162),(", 45秒",45)}){
                string input=notation+suffix;
                var spec=job with{style=field=="style"?input:"",prompt_md=field=="prompt_md"?input:""};
                var report=VocalDiagnosis.Analyze(spec,score,"provided");
                var conflicts=report["summary"]!["conflicts"]!.AsArray().Where(f=>(string?)f!["kind"]=="style_duration_conflict").ToArray();
                if(seconds.HasValue){
                    Require(conflicts.Length==1 && (string?)conflicts[0]!["source"]==field &&
                        (double?)conflicts[0]!["declared_seconds"]==seconds && (string?)report["suggested_changes"]![field]==notation,
                        "Remove only the explicit duration from "+field+": "+input);
                }else Require(conflicts.Length==0 && report["suggested_changes"]![field]==null,"Preserve notation and bare minutes in "+field+": "+input);
            }
        }
        var equal=VocalDiagnosis.Analyze(job with{seconds=162,style="approximately 162 seconds"},Header+
            "% verse\nV: Vocal\nZ81|\nV: Ins\nZ81|","provided");
        Require((double)equal["summary"]!["score_seconds"]! ==162 && (string?)equal["summary"]!["conflicts"]![0]!["kind"]=="style_duration_conflict" &&
            (string?)equal["suggested_changes"]!["style"]=="","Author duration duplicated even when goal and score agree");
        var breathing=Header+"% verse\nV: Vocal\nc4d4e4f4|g4a4b4c'4|c'4b4a4g4|c2z2d2e2f2g2a2b2|\nV: Ins\nZ4|\n% chorus\nV: Vocal\nc16|c16|c16|c16|\nV: Ins\nZ4|";
        var restSections=Run(breathing).GetProperty("sections");
        Require(restSections[0].GetProperty("total_capacity").GetInt32()==19 && restSections[1].GetProperty("total_capacity").GetInt32()==4,
            "An early breath leaves six attacks in the original verse");
        // Ah! vous dirai-je, maman (Twinkle, Twinkle). Six four-bar phrases, seven attacks per phrase.
        const string twinkle="C2C2|G2G2|A2A2|G4|F2F2|E2E2|D2D2|C4|G2G2|F2F2|E2E2|D4|G2G2|F2F2|E2E2|D4|C2C2|G2G2|A2A2|G4|F2F2|E2E2|D2D2|C4|";
        var tune=VocalDiagnosis.Analyze(job,"M:4/4\nL:1/4\nQ:1/4=120\nK:C\n% verse\nV: Vocal\n"+twinkle+"\nV: Ins\nZ24|","provided");
        Require(tune["sections"]![0]!["note_attacks"]!.AsArray().All(p=>(int)p! ==7) &&
            (int)tune["summary"]!["total_capacity"]! ==42 && (double)tune["summary"]!["score_seconds"]! ==48,"Hand-counted traditional melody");
        // Four more identifiable public-domain openings. L:1/8, independent hand totals per bar.
        foreach(var (name,notes,expected) in new[]{
            ("Ode to Joy","E2E2F2G2|G2F2E2D2|C2C2D2E2|E3D1D4|",new[]{4,4,4,3}),
            ("Frere Jacques","C2D2E2C2|C2D2E2C2|E2F2G4|E2F2G4|",new[]{4,4,3,3}),
            ("Mary Had a Little Lamb","E2D2C2D2|E2E2E4|D2D2D4|E2G2G4|",new[]{4,3,3,3}),
            ("London Bridge","G3A1G2F2|E2F2G4|D2E2F4|E2F2G4|",new[]{4,3,3,3})}){
            var reference=VocalDiagnosis.Analyze(job,"M:4/4\nL:1/8\nQ:1/4=120\nK:C\n% verse\nV: Vocal\n"+notes+"\nV: Ins\nZ4|","provided");
            Require(reference["sections"]![0]!["phrases"]![0]!["bar_attacks"]!.Deserialize<int[]>()!.SequenceEqual(expected),name);
        }
        foreach(var (fragment,reason) in new[]{("K:G\nb16|","inline field: K:"),("M:3/4\nb16|","inline field: M:"),
            ("Q:1/4=60\nb16|","inline field: Q:"),("b0|","Invalid duration"),("|:b16:|","Repeat bars"),("b16-|","Unfinished tie")})
            Require(Run(score.Replace("b16|","\n"+fragment)).GetProperty("reason").GetString()!.Contains(reason),"Rejection reason for "+fragment);
        var longScore=Header+"% intro\nV: Vocal\nZ8|\nV: Ins\nZ8|\n% verse\nV: Vocal\n"+string.Concat(Enumerable.Repeat("C16|",16))+
            "\nV: Ins\nZ16|\n% chorus\nV: Vocal\n"+string.Concat(Enumerable.Repeat("G16|",16))+"\nV: Ins\nZ16|";
        foreach(var (onset,audio) in new[]{(47.5,80d),(46d,89d)}){
            var guarded=VocalDiagnosis.Analyze(job with{lyrics="あさ"},longScore,"provided",cues:[new(onset,onset+.2,"あさ")],evidence:new(audio,track_id:"take"));
            Require(guarded["sections"]!.AsArray().Skip(1).All(s=>s!["density_ratio"]==null) && guarded["summary"]!["overall_density_ratio"]!=null,
                "Ambiguous onset or incompatible audio clock retains whole-song measurement");
        }
        var two=Header+"% verse\nV: Vocal\nc4d4e4f4|\nV: Ins\nZ|\n% chorus\nV: Vocal\nc4d4e4f4|\nV: Ins\nZ|";
        var timed=System.Text.Json.Nodes.JsonNode.Parse("""{"lines":[{"expected":"あさ","heard":"よる","start":0.25,"end":1.7},{"expected":"ゆめ","heard":"ゆめ","start":2.65,"end":3.9}]}""");
        var sample=job with{lyrics="あさ\nゆめ",readings=null};
        var post=VocalDiagnosis.Analyze(sample,two,"provided",evidence:new(4,track_id:"take",timed_audit:timed),extended:true);
        var basic=VocalDiagnosis.Analyze(sample,two,"provided",evidence:new(4,track_id:"take",timed_audit:timed));
        Require(basic["audit_findings"]==null && basic["vocal_bleeds"]!.AsArray().Count==0 &&
            basic["explanatory_flags"]!.AsArray().Count==0 && !basic.ContainsKey("markers") &&
            basic["sections"]!.AsArray().All(s=>s!["audit_findings"]==null && s["explanatory_flags"]!.AsArray().Count==0 &&
                s["phrases"]!.AsArray().All(p=>p!["audit_findings"]==null)),"Default contract at every level");
        Require((bool)post["sections"]![0]!["audit_findings"]!["listening_candidate"]! &&
            !(bool)post["sections"]![1]!["audit_findings"]!["listening_candidate"]! &&
            (double)post["sections"]![0]!["density_ratio"]! == .5,"Timed audit joins observed lines");
        timed!["lines"]![0]!["end"]=2.05;
        var crossing=VocalDiagnosis.Analyze(sample,two,"provided",evidence:new(4,track_id:"take",timed_audit:timed),extended:true);
        Require(crossing["sections"]![0]!["audit_findings"]==null && crossing["audit_findings"]!=null,"Crossing audit stays global");
        Require(VocalDiagnosis.Analyze(sample,two,"provided",evidence:new(timed_audit:timed))["audit_findings"]==null,"No Whisper on draft");
        var bleed=VocalDiagnosis.Analyze(sample,two.Replace("% verse","% intro"),"provided",extended:true)["vocal_bleeds"]!.AsArray().Single();
        Require(bleed!["swap"]!=null,"Validated voice swap");
        var three=two.Replace("% verse","% intro").Replace("c4d4e4f4","c4d4e4z4");
        Require(VocalDiagnosis.Analyze(sample,three,"provided",extended:true)["vocal_bleeds"]!.AsArray().Count==0,"Three intro attacks do not trigger a swap");
        var occupied=two.Replace("% verse","% interlude").Replace("V: Ins\nZ|","V: Ins\nG16|");
        Require(VocalDiagnosis.Analyze(sample,occupied,"provided",extended:true)["vocal_bleeds"]!.AsArray().Count==0,"Instrumental voice already occupied");
        var flags=VocalDiagnosis.Analyze(sample with{lyrics="いつでも\nでもゆめ\n"+new string('あ',17)},two,"provided",extended:true);
        var marked=flags["explanatory_flags"]!.AsArray();
        Require(marked.Count==2 && (int)marked[0]!["line_index"]! ==1 && (int)marked[1]!["line_index"]! ==2 &&
            (string?)flags["status"]=="uncalibrated","Connector boundaries and long lines are observations without density warnings");
        Require(post["markers"]!.AsArray().Count==1 && (bool)post["markers"]![0]!["selected"]! == false && post["lyric_blocks"]!.AsArray().Count==2,"Markers are opt-in");
        var id=(string)post["lyric_blocks"]![0]!["id"]!;
        VocalPlacement[] saved=[new(2,2,[0,1],"あさ\nゆめ")];
        var reopened=VocalDiagnosis.Analyze(sample,two,"materials",evidence:new(4,track_id:"new",layout:saved),extended:true);
        Require((int)reopened["lyric_blocks"]![0]!["start_bar"]! ==2 && reopened["markers"]!.AsArray().Count==0 &&
            reopened["unplaced_lines"]!.AsArray().Count==0,"Saved placement survives missing ASR without inheriting any marker");
        var stale=VocalDiagnosis.Analyze(sample with{lyrics="あした"},two,"materials",evidence:new(4,track_id:"new",layout:saved),extended:true);
        Require(stale["lyric_blocks"]!.AsArray().Count==0 && stale["unplaced_lines"]!.AsArray().Count==1,"Stale layout is ignored");
        var (blocks,measures,revised)=VocalBlocks.Prepare(post,two,[new(id,1,1,"あした")],null,"");
        Require(blocks.Length==1 && (int)measures[0]!["mora_count"]! ==3 && VocalAbc.Parse(revised).Sections.Count==2,"Block edit remeasured");
        try{VocalBlocks.Prepare(post,two,[new(id,2,2,"あした")],null,"");throw new Exception("Overlap accepted");}catch(ArgumentException){}
        Require(VocalDiagnosis.Mora("今日　月",new Dictionary<string,string>{{"今日　月","きょう　つき"}})==4,"Full-width phrase dictionary");
        var unknown=JsonSerializer.SerializeToElement(mcp.DiagnoseVocalTake(new(job:job)));
        Require(unknown.GetProperty("sections")[1].GetProperty("density_ratio").ValueKind==JsonValueKind.Null,"No invented lyric allocation");
        Require(!store.Jobs().Any(),"Diagnostic created a job");
        var stored=store.Ask(new("歌詞を調整",new(kind:"generate_vocal",lyrics:"きょう",seconds:16,score_abc:score),diagnose_vocals:true));
        var brief=JsonSerializer.SerializeToElement(mcp.RetuneVocalRecipe(consultation_id:stored.id));
        Require(brief.GetProperty("draft").GetProperty("score_abc").GetString()==score &&
            brief.GetProperty("input_sha256").GetString()==(string?)stored.diagnosis!["meta"]!["input_sha256"] &&
            brief.GetProperty("subphrase_tolerance").ValueKind==JsonValueKind.Null,"Retune brief pins the author's input and leaves tolerance uncalibrated");
        Require(brief.GetProperty("sections").GetArrayLength()==2 && store.ConsultationById(stored.id).status=="waiting","Read-only consultation brief");
        var proposed=mcp.SuggestInStudio(stored.id,"読みを提案",new(lyrics:"今日",readings:new(){{"今日","きょう"}},score_abc:score));
        Require(proposed.status=="suggested" && proposed.draft.lyrics=="きょう","Original draft kept for comparison");
        try { store.Decide(stored.id,"applied",["theme"]);throw new Exception("Accepted an unproposed field"); }
        catch (ArgumentException) { }
        var accepted=store.Decide(stored.id,"applied",["readings","lyrics"]);
        Require(accepted.applied_fields is ["lyrics","readings"] && accepted.changes!.score_abc==score,"Persist only the selected decision while retaining the proposal");
        Require(store.Decide(stored.id,"applied",["lyrics","readings"]).status=="applied","Identical decision may be retried");
        try { store.Decide(stored.id,"applied",["score_abc"]);throw new Exception("Changed a completed decision"); }
        catch (InvalidOperationException) { }
        var identity=new RequestIdentity("client",new HashSet<string>{"client"});
        var command=new VocalDiagnosisRequest(job:job,section_lines:[[],[0,1]]);
        var rpc=await mcp.CallAsync("diagnose_vocal_take",JsonSerializer.SerializeToElement(new{input=command}),identity,default);
        var rpcExtended=await mcp.CallAsync("diagnose_vocal_take",JsonSerializer.SerializeToElement(new{input=command with{extended=true}}),identity,default);
        using var body=new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(command));
        var api=new MusicEndpoints(store,NullLogger<MusicEndpoints>.Instance);
        var reply=await api.InvokeAsync("diagnoseVocalTake",new ApiInvocation(body,new Dictionary<string,string>(),
            new Dictionary<string,string>(),null,identity),default);
        Require(reply.StatusCode==200 && !rpc.TryGetProperty("lyric_blocks",out _) && rpcExtended.TryGetProperty("lyric_blocks",out _) &&
            rpc.GetProperty("sections")[1].GetProperty("total_capacity").GetInt32()==7,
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
