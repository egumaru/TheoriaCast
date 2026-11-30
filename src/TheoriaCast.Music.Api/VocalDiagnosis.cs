using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TheoriaCast.Music.Api;

public sealed partial class MusicStore
{
    public object DiagnoseVocalTake(VocalDiagnosisRequest input)
    {
        if ((input.id==null)==(input.job==null)) throw new ArgumentException("Specify one job/track ID or draft job.");
        JobSpec? spec=input.job;
        string? material=null,finalStyle=null;
        Cue[]? cues=null;
        if(input.id is {} id)
        {
            // GetJob performs lease maintenance. This operation only reads a snapshot.
            using var db=Open();
            var job=Read(db,JobQuery+" WHERE j.id=$p0",ToJob,id).SingleOrDefault();
            Track? track=null;
            try {track=GetTrack(job?.track??id);} catch(KeyNotFoundException) when(job!=null){}
            spec=job?.spec??track?.provenance["generation"]?.Deserialize<JobSpec>();
            if(spec==null) throw new KeyNotFoundException();
            if(track!=null)
            {
                string dir=Path.GetDirectoryName(track.file_path)!;
                if(input.score_abc==null && string.IsNullOrWhiteSpace(spec.score_abc) && File.Exists(Path.Combine(dir,"score.abc")))
                    material=File.ReadAllText(Path.Combine(dir,"score.abc"));
                finalStyle=(string?)track.provenance["prompt"];
                cues=track.provenance["cues"]?.Deserialize<Cue[]>();
                var path=Path.Combine(dir,"generation.json");
                if(File.Exists(path)) finalStyle=(string?)JsonNode.Parse(File.ReadAllText(path))?["take"]?["arguments"]?["style"]??finalStyle;
                var applied=track.provenance["readings"]?.Deserialize<Dictionary<string,string>>();
                if(applied!=null) spec=spec with {readings=VocalDiagnosis.MergeReadings(spec.readings,applied)};
            }
        }
        var submitted=string.IsNullOrWhiteSpace(spec!.score_abc)?null:spec.score_abc;
        string origin=input.score_abc!=null?"provided":submitted!=null?"job_input":"recorded_score";
        return VocalDiagnosis.Analyze(spec,input.score_abc??submitted??material,origin,finalStyle,
            input.section_lines,input.whisper??cues??spec!.cues,input.whisper!=null?"whisper_onsets":"cue_onsets");
    }
}

internal static class VocalDiagnosis
{
    internal static Dictionary<string,string> MergeReadings(Dictionary<string,string>? first,Dictionary<string,string> second)
    {
        var merged=new Dictionary<string,string>(first??[]);
        foreach(var (key,value) in second) merged[key]=value;
        return merged;
    }

    internal static int? Mora(string line, IReadOnlyDictionary<string,string> readings)
    {
        // Match the worker on the original text (including full-width spaces).
        // Normalize kana only after applying the literal reading substitutions.
        var text=line;
        var buffer=new StringBuilder();
        var rules=readings.Where(r=>r.Key.Length>0 && text.Contains(r.Key,StringComparison.Ordinal))
            .OrderByDescending(r=>r.Key.Length).ToArray();
        for(int i=0;i<text.Length;)
        {
            var match=rules.FirstOrDefault(r=>text.AsSpan(i).StartsWith(r.Key,StringComparison.Ordinal));
            if(match.Key==null) buffer.Append(text[i++]);
            else {buffer.Append(match.Value);i+=match.Key.Length;}
        }
        int count=0;
        bool canCombine=false;
        foreach(char raw in buffer.ToString().Normalize(NormalizationForm.FormKC))
        {
            char c=raw is >= 'ァ' and <= 'ヶ'?(char)(raw-0x60):raw;
            if("ゃゅょぁぃぅぇぉゎ".Contains(c))
            {
                if(!canCombine)return null;
                canCombine=false;continue;
            }
            if(c is >= 'ぁ' and <= 'ゖ' || c=='ー')
            {
                count++;canCombine=c is not ('ん' or 'っ' or 'ー');continue;
            }
            if(char.IsWhiteSpace(c)||char.IsPunctuation(c)){canCombine=false;continue;}
            return null;
        }
        return count;
    }

    private static int KeyClass(string root,bool minor)
    {
        int pitch=char.ToUpperInvariant(root[0]) switch {'C'=>0,'D'=>2,'E'=>4,'F'=>5,'G'=>7,'A'=>9,_=>11};
        if(root.Length>1) pitch+=root[1] is '#' or '♯'?1:-1;
        return (pitch+12)%12+(minor?12:0);
    }

    private static object Declarations(JobSpec job,VocalAbc score,string? effective,double seconds)
    {
        List<object> flags=[];
        var seen=new HashSet<(string,string,object)>();
        void Flag(string field,string source,object value,object actual)
        {
            if(seen.Add((field,source,value)))flags.Add(new{field,source,value,score=actual});
        }
        // Whole-second declarations may round the calculated duration.
        if(Math.Abs(job.seconds-seconds)>.5)Flag("seconds","job.seconds",job.seconds,seconds);
        if(job.bpm is {} bpm && bpm!=score.Bpm)Flag("bpm","job.bpm",bpm,score.Bpm);
        var key=KeyClass(score.Key.TrimEnd('m'),score.Key.EndsWith('m'));
        foreach(var (source,text) in new[]{("style",job.style),("model_style",effective)})
        {
            if(string.IsNullOrEmpty(text)) continue;
            foreach(Match m in Regex.Matches(text,@"(?i)(?<![\d.])(\d+(?:\.\d+)?)\s*(?:seconds?\b|secs?\b|秒)"))
            {
                string after=text.Substring(m.Index+m.Length,Math.Min(32,text.Length-m.Index-m.Length));
                string before=text.Substring(Math.Max(0,m.Index-32),Math.Min(32,m.Index));
                if(Regex.IsMatch(after,@"(?i)^\s*(?:(?:of\s+)?(?:silence|rest|intro|outro|break|pause|fade|delay)\b|の?(?:休符|無音|余韻|間奏|イントロ))") ||
                   Regex.IsMatch(before,@"(?i)(?:silence|pause|fade|rest|intro|outro|break|delay)\s*(?:for\s+|of\s+|[:=]\s*)?$"))continue;
                if(double.TryParse(m.Groups[1].Value,CultureInfo.InvariantCulture,out var n) && Math.Abs(n-seconds)>.5)
                    Flag("seconds",source,n,seconds);
            }
            foreach(Match m in Regex.Matches(text,@"(?i)\b(?:BPM\s*[:=]?\s*(?<n>\d+(?:\.\d+)?)|(?<n>\d+(?:\.\d+)?)\s*BPM)\b"))
                if(double.TryParse(m.Groups["n"].Value,CultureInfo.InvariantCulture,out var n) && n!=score.Bpm)
                    Flag("bpm",source,n,score.Bpm);
            foreach(Match m in Regex.Matches(text,@"\b(?:(?i:key\s+(?:of\s+)?|key\s*[:=]\s*)(?<k>[A-Ga-g](?:[#b♯♭]|(?i:[ -]sharp|[ -]flat))?)(?<m>m\b|(?i:\s+minor\b|\s+major\b))?|(?<k>[A-Ga-g](?:[#b♯♭]|(?i:[ -]sharp|[ -]flat))?)(?<m>(?i:\s+minor\b|\s+major\b))|(?<k>[A-G][#b♯♭]?)(?<m>m\b))(?!\w)"))
            {
                var name=m.Groups["k"].Value;
                if(name.EndsWith("sharp",StringComparison.OrdinalIgnoreCase))name=name[..1]+"#";
                if(name.EndsWith("flat",StringComparison.OrdinalIgnoreCase))name=name[..1]+"b";
                if(KeyClass(name,m.Groups["m"].Success && !m.Groups["m"].Value.Trim().Equals("major",StringComparison.OrdinalIgnoreCase))!=key)
                    Flag("key",source,m.Value,score.Key);
            }
        }
        return flags;
    }

    internal static object Analyze(JobSpec job,string? abc,string origin,string? effectiveStyle=null,
        int[][]? sectionLines=null,Cue[]? cues=null,string onsetSource="cue_onsets")
    {
        object Unavailable(string reason)=>new {status="unanalysable",reason,score_source=origin,summary=(object?)null,sections=Array.Empty<object>()};
        if(job.type is not ("generate_vocal" or "regen_reading_fix")) return Unavailable("Not a vocal job.");
        if(string.IsNullOrWhiteSpace(abc))return Unavailable("Missing ABC score.");
        job.CheckMaterials();
        if(job.seconds<=0) throw new ArgumentException("Target seconds must be positive.");
        VocalAbc score;
        try {score=VocalAbc.Parse(abc);} catch(InvalidDataException e){return Unavailable(e.Message);}
        var sections=score.Sections;
        var capacities=sections.Select(s=>s.Vocal.Chunk(4).Select(b=>b.Sum(x=>x.Attacks)).ToArray()).ToArray();
        int totalBars=0;
        var entries=new double[sections.Count];
        for(int i=0;i<sections.Count;i++)
        {
            var bars=sections[i].Vocal;
            for(int j=0;j<bars.Count;j+=4)
            {
                if(j==0)entries[i]=totalBars*score.BarSeconds;
                bool internalBoundary=j>0;
                if(!internalBoundary && (i==0 || sections[i].Name is "intro" or "interlude" or "outro"))continue;
                int prev=internalBoundary?i:i-1;
                var last=internalBoundary?bars[j-1]:sections[prev].Vocal[^1];
                int count=last.Pickup;
                if(count==0)continue;
                capacities[prev][internalBoundary?j/4-1:capacities[prev].Length-1]-=count;
                capacities[i][j/4]+=count;
                if(!internalBoundary) entries[i]-=(1-(double)last.PickupTick/score.Ticks)*score.BarSeconds;
            }
            totalBars+=bars.Count;
        }
        var seconds=totalBars*score.BarSeconds;
        var lines=(job.lyrics??"").Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        string allocation="unverified";
        if(sectionLines!=null)
        {
            if(sectionLines.Length!=sections.Count || sectionLines.Any(s=>s==null)
                || !sectionLines.SelectMany(s=>s).SequenceEqual(Enumerable.Range(0,lines.Length)))
                throw new ArgumentException("section_lines must assign every lyric line once in score order.");
            allocation="explicit";
        }
        else if(cues is {Length:>0} && cues.Length==lines.Length &&
                cues.Select(c=>c?.text?.Trim()).SequenceEqual(lines) &&
                cues.All(c=>c!=null && double.IsFinite(c.start) && double.IsFinite(c.end) && c.start>=0 && c.end>c.start && c.start<seconds) &&
                cues.Zip(cues.Skip(1)).All(p=>p.First.start<p.Second.start))
        {
            var assigned=Enumerable.Range(0,lines.Length).ToLookup(n=>Array.FindLastIndex(entries,t=>t<=cues[n].start));
            sectionLines=Enumerable.Range(0,sections.Count).Select(i=>assigned[i].ToArray()).ToArray();
            allocation=onsetSource;
        }
        var readings=job.readings??[];
        var counts=lines.Select(l=>Mora(l,readings)).ToArray();
        var reports=sections.Select((s,i)=>{
            var ids=sectionLines?[i];
            int? mora=ids!=null && ids.All(n=>counts[n].HasValue)?ids.Sum(n=>counts[n]!.Value):null;
            var capacity=capacities[i].Sum();
            string status=ids==null?"unassigned":mora==null?"unknown_reading":capacity==0?"no_capacity":"measured";
            return new{index=i,section=s.Name,bars=s.Vocal.Count,note_attacks=capacities[i],
                total_capacity=capacity,note_capacity=capacity,mora_count=mora,
                density_ratio=capacity==0?null:mora/(double)capacity,status,line_indices=ids};
        }).ToArray();
        int? allMora=counts.Length>0 && counts.All(c=>c.HasValue)?counts.Sum(c=>c!.Value):null;
        int allAttacks=capacities.Sum(c=>c.Sum());
        return new{status="analysed",score_source=origin,allocation,summary=new{target_seconds=job.seconds,score_seconds=seconds,bpm=score.Bpm,key=score.Key,total_bars=totalBars,
            total_capacity=allAttacks,mora_count=allMora,density_ratio=allAttacks==0?null:allMora/(double)allAttacks,
            excess_bars=Math.Max(0,(seconds-job.seconds)/score.BarSeconds),contradictions=Declarations(job,score,effectiveStyle,seconds)},
            sections=reports,unknown_reading_lines=Enumerable.Range(0,lines.Length).Where(n=>counts[n]==null).ToArray()};
    }
}
