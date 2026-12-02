using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TheoriaCast.Music;

public sealed record VocalEvidence(double? audio_seconds=null,int? requested_seconds=null,int? max_tokens=null,
    JsonNode? singing_check=null,string? track_id=null,JsonNode? timed_audit=null,VocalPlacement[]? layout=null);
public static class VocalDiagnosis
{
    internal static int? Mora(string line, IReadOnlyDictionary<string,string> readings) =>
        VocalLyrics.Read(new("generate_vocal",lyrics:line,readings:new(readings))).FirstOrDefault()?.mora_count;
    internal static JsonObject Object(object value)=>JsonSerializer.SerializeToNode(value)!.AsObject();
    public static JsonObject Analyze(JobSpec job,string? abc,string origin,string? effectiveStyle=null,
        int[][]? sectionLines=null,Cue[]? cues=null,string onsetSource="cue_onsets",VocalEvidence? evidence=null,
        VocalDiagnosticOptions? options=null,bool extended=false)
    {
        evidence??=new(); options??=VocalDiagnosticOptions.Default;
        job.CheckMaterials();
        var hash=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {
            job,abc,sectionLines,cues,evidence,extended,rules=extended?options.Rules:null}))).ToLowerInvariant();
        var meta=new {mode=evidence.track_id!=null?"post_generation_take":"pre_generation_draft",
            track_id=evidence.track_id,score_source=origin,input_sha256=hash,thresholds_profile="uncalibrated"};
        var lines=VocalLyrics.Read(job);
        var audit=VocalWhisper.Read(evidence,lines,cues);
        JsonObject Unavailable(string status,string reason)=>Object(new {schema_version=1,meta,parse_status=status,
            status="unparseable",reason,parse_errors=new[]{reason},unresolved_tokens=Array.Empty<string>(),summary=(object?)null,
            sections=Array.Empty<object>(),vocal_bleeds=Array.Empty<object>(),explanatory_flags=Array.Empty<object>(),audit_findings=extended?audit.Overall:null});
        if(job.type is not ("generate_vocal" or "regen_reading_fix" or "retake_section"))return Unavailable("not_vocal","Not a vocal job.");
        if(string.IsNullOrWhiteSpace(abc))return Unavailable("no_score","ABC譜が保存されていません。");
        if(job.seconds<=0)throw new ArgumentException("Target seconds must be positive.");
        VocalAbc score;
        try{score=VocalAbc.Parse(abc);}catch(InvalidDataException e){return Unavailable("unparseable",e.Message);}
        var sections=score.Sections;
        var sectionNames=new List<string>();
        var occurrences=new Dictionary<string,int>();
        foreach(var section in sections){
            int next=occurrences.GetValueOrDefault(section.Name)+1;occurrences[section.Name]=next;
            sectionNames.Add(section.Name+"_"+next);
        }
        string allocation="unverified";
        if(sectionLines!=null){
            if(sectionLines.Length!=sections.Count || sectionLines.Any(x=>x==null) ||
                !sectionLines.SelectMany(x=>x).SequenceEqual(Enumerable.Range(0,lines.Length)))
                throw new ArgumentException("section_lines must assign each singing line once in score order.");
            allocation="explicit";
        }else if(lines.Length>0 && lines.All(l=>l.section!=null) &&
            lines.Select(l=>l.section).Distinct().SequenceEqual(sectionNames.Where(n=>!Regex.IsMatch(n,"^(intro|outro|interlude)_") || lines.Any(l=>l.section==n)))){
            sectionLines=sectionNames.Select(n=>lines.Where(l=>l.section==n).Select(l=>l.line_index).ToArray()).ToArray();
            allocation="section_headers";
        }
        else if(sections.Any(s=>s.LyricsStart!=null)){
            var sung=Enumerable.Range(0,sections.Count).Where(i=>sections[i].Name is not ("intro" or "interlude" or "outro") || sections[i].LyricsStart!=null).ToArray();
            var starts=sung.Select((i,n)=>sections[i].LyricsStart??(n==0?1:0)).Append(lines.Length+1).ToArray();
            if(sung.Length>0 && starts[0]==1 && starts.Zip(starts.Skip(1)).All(p=>p.Second>p.First)){
                sectionLines=sections.Select(_=>Array.Empty<int>()).ToArray();
                for(int n=0;n<sung.Length;n++)sectionLines[sung[n]]=Enumerable.Range(starts[n]-1,starts[n+1]-starts[n]).ToArray();
                allocation="score_lyric_starts";
            }
        }
        var capacities=sections.Select(s=>s.Vocal.Select(b=>b.Attacks).ToArray()).ToArray();
        var pickups=new Dictionary<(int,int),VocalAbc.Bar>();
        for(int i=0;i<sections.Count;i++){
            for(int j=0;j<capacities[i].Length;j+=4){
                if(j==0 && (i==0 || sections[i].Name is "intro" or "interlude" or "outro"))continue;
                int prev=j>0?i:i-1, pos=j>0?j-1:capacities[prev].Length-1;
                var last=sections[prev].Vocal[pos];
                if(last.Pickup==0)continue;
                capacities[prev][pos]-=last.Pickup;capacities[i][j]+=last.Pickup;pickups[(i,j)]=last;
            }
        }
        int totalBars=0,allAttacks=capacities.Sum(b=>b.Sum());
        double seconds=capacities.Sum(b=>b.Length)*score.BarSeconds;
        int? Sum(VocalLyrics.Line[] selected)=>selected.All(l=>l.mora_count!=null)?selected.Sum(l=>l.mora_count!.Value):null;
        double? Density(int? mora,int attacks)=>attacks>0?mora/(double)attacks:null;
        var reports=new List<object>();
        var bleeds=extended?VocalScoreAdvice.Bleeds(score,abc):[];
        var flags=extended?VocalScoreAdvice.Flags(lines,options.Rules):[];
        double beatSeconds=60/score.QuarterBpm;
        bool Comparable(double a,double b)=>evidence.audio_seconds is >0 and {} actual &&
            Math.Abs(actual/seconds-1)*b<=beatSeconds &&
            (a<=0 || !audit.NearOnset(a,beatSeconds)) && (b>=seconds-1e-8 || !audit.NearOnset(b,beatSeconds));
        for(int i=0;i<sections.Count;i++){
            var bars=capacities[i];int start=totalBars+1;
            double Boundary(int j)=>((totalBars+j)-(pickups.TryGetValue((i,j),out var p)?1-p.PickupTick/(double)score.Ticks:0))*score.BarSeconds;
            double from=Boundary(0),until=Boundary(bars.Length)-(pickups.TryGetValue((i+1,0),out var tail)?(1-tail.PickupTick/(double)score.Ticks)*score.BarSeconds:0);
            bool comparable=Comparable(from,until);
            var ids=sectionLines?[i]??(comparable?audit.AlignedLines(from,until):null);
            if(sectionLines==null && ids is {Length:0} && bars.Sum()>0)ids=null;
            var selected=ids?.Select(n=>lines[n]).ToArray()??[];
            int? mora=ids==null?null:Sum(selected);
            double? density=Density(mora,bars.Sum());
            string status=ids==null?"unaligned":selected.Any(l=>l.mora_count==null)?"unparseable":"uncalibrated";
            var phrases=new List<object>();
            for(int j=0;j<bars.Length;j+=4){
                var b=bars.Skip(j).Take(4).ToArray();
                pickups.TryGetValue((i,j),out var pickup);
                var end=j+b.Length;
                double finish=Boundary(end);
                if(end==bars.Length && pickups.TryGetValue((i+1,0),out var next))finish-=(1-next.PickupTick/(double)score.Ticks)*score.BarSeconds;
                bool phraseTimed=comparable && Comparable(Boundary(j),finish);
                var verified=phraseTimed?audit.AlignedLines(Boundary(j),finish):null;
                var matched=verified!=null && (ids==null || verified.All(ids.Contains))?verified.Select(n=>lines[n]).ToArray():
                    bars.Length<=4?selected:[];
                phrases.Add(new{index=j/4+1,start_bar=start+j,end_bar=start+end-1,
                    pickup=pickup==null?null:new{bar=start+j-1,attacks=pickup.Pickup},bar_attacks=b,
                    subphrase_attacks=b.Chunk(2).Select(pair=>pair.Sum()),total_capacity=b.Sum(),lines=matched,
                    audit_findings=extended && phraseTimed?audit.Section(Boundary(j),finish,matched.Select(l=>l.line_index).ToArray()):null});
            }
            reports.Add(new{section=sectionNames[i],alignment=ids==null?"unaligned":sectionLines==null?"timed_audit":"matched",start_bar=start,end_bar=totalBars+bars.Length,
                start_seconds=totalBars*score.BarSeconds,end_seconds=(totalBars+bars.Length)*score.BarSeconds,
                bars=bars.Length,phrases,note_attacks=bars.Chunk(4).Select(b=>b.Sum()),lines=selected,line_indices=ids,
                assigned_mora_count=mora,mora_count=mora,total_note_capacity=bars.Sum(),total_capacity=bars.Sum(),
                density_ratio=density,status,explanatory_flags=flags.Where(f=>ids?.Contains(f.line_index)==true),
                audit_findings=extended && comparable?audit.Section(from,until,ids):null});
            totalBars+=bars.Length;
        }
        int? overall=lines.Length==0?null:Sum(lines);
        double? ratio=Density(overall,allAttacks);
        var (targetKey,conflicts,changes)=VocalScoreChecks.Compare(job,score,seconds);
        int targetBars=(int)Math.Round(job.seconds/score.BarSeconds,MidpointRounding.AwayFromZero);
        int? requested=evidence.requested_seconds;
        if(requested==null && effectiveStyle!=null && Regex.Match(effectiveStyle,@"(?i)Japanese vocals,\s*approximately (\d+) seconds,\s*clean ending") is {Success:true} m &&
            int.TryParse(m.Groups[1].Value,out int modelSeconds))requested=modelSeconds;
        var report=Object(new{schema_version=1,meta,parse_status="ok",parse_errors=Array.Empty<string>(),status="uncalibrated",
            unresolved_tokens=lines.SelectMany(l=>l.unresolved_tokens).Distinct(),unknown_reading_lines=lines.Where(l=>l.mora_count==null).Select(l=>l.line_index),
            allocation,lyrics=lines,sections=reports,vocal_bleeds=bleeds,explanatory_flags=flags,audit_findings=extended?audit.Overall:null,suggested_changes=changes,
            summary=new{target_seconds=job.seconds,score_seconds=seconds,actual_audio_seconds=evidence.audio_seconds,
                worker_requested_model_seconds=requested,semantic_max_tokens=evidence.max_tokens,score_meter=score.Meter,
                score_bpm=score.QuarterBpm,target_bpm=job.bpm,score_key=score.Key,target_key=targetKey,total_bars=totalBars,
                target_bars=targetBars,target_bars_basis="score_bpm",excess_bars=totalBars-targetBars,
                overall_mora_count=overall,overall_note_capacity=allAttacks,overall_density_ratio=ratio,vocal_bleed_count=extended?(int?)bleeds.Count:null,
                total_capacity=allAttacks,mora_count=overall,density_ratio=ratio,conflicts,contradictions=conflicts}});
        if(extended){
            VocalBlocks.Attach(report,score.BarSeconds,evidence.audio_seconds);
            if(evidence.layout is {} layout && evidence.track_id!=null)VocalBlocks.Restore(report,layout,audit,Comparable);
        }
        return report;
    }
}

