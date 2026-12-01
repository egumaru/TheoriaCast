using System.Text;
using System.Text.Json.Nodes;

namespace TheoriaCast.Music;

// All times refer to the selected take. An incomplete or crossing alignment stays global.
internal sealed class VocalWhisper
{
    internal sealed record Row(double start,double end,string text);
    private Row[] originals=[], heard=[];
    private bool complete;
    private VocalLyrics.Line[] lyrics=[];
    internal object? Overall {get;private set;}
    private static string? Text(JsonNode? value)=>value is JsonValue v && v.TryGetValue<string>(out var s)?s:null;
    private static double Time(JsonNode? value)=>value is JsonValue v && v.TryGetValue<double>(out var n)?n:double.NaN;
    private static string Normalize(string text)=>string.Concat(text.Normalize(NormalizationForm.FormKC)
        .Where(char.IsLetterOrDigit).Select(c=>c is >= 'ァ' and <= 'ヶ'?(char)(c-96):char.ToLowerInvariant(c)));
    private static object Difference(string expected,string actual)
    {
        string a=Normalize(expected),b=Normalize(actual);
        int i=0,j=0;
        while(i<a.Length && i<b.Length && a[i]==b[i])i++;
        while(j<a.Length-i && j<b.Length-i && a[^(j+1)]==b[^(j+1)])j++;
        return new{expected=a[i..(a.Length-j)],heard=b[i..(b.Length-j)]};
    }
    private static bool Valid(Row[] rows,double? length)=>rows.Length>0 &&
        rows.All(r=>double.IsFinite(r.start) && double.IsFinite(r.end) && r.start>=0 && r.end>r.start && (length==null || r.end<=length+.05)) &&
        rows.Zip(rows.Skip(1)).All(p=>p.First.end<=p.Second.start+.001);
    internal static VocalWhisper Read(VocalEvidence evidence,VocalLyrics.Line[] lyrics,Cue[]? cues)
    {
        var result=new VocalWhisper{lyrics=lyrics};
        if(evidence.track_id==null)return result;
        var check=evidence.singing_check as JsonObject;
        string transcript="", source="singing_check";
        if(evidence.timed_audit is JsonObject file && file["lines"] is JsonArray rows && rows.Count>0 && rows.All(r=>r is JsonObject)){
            source="timed_audit";
            result.originals=rows.Select(r=>new Row(Time(r!["start"]),Time(r["end"]),Text(r["expected"])??"")).ToArray();
            result.heard=rows.Select(r=>new Row(Time(r!["start"]),Time(r["end"]),Text(r["heard"])??"")).ToArray();
            transcript=string.Join("\n",result.heard.Select(r=>r.text));
        }else if(check!=null){
            var attempts=check["master_checks"] as JsonArray;
            if(attempts==null || attempts.Count==0)attempts=check["attempts"] as JsonArray;
            // Multiple generation attempts are retries. Only the retained take is relevant.
            var attempt=attempts?.LastOrDefault() as JsonObject;
            if(attempt?["segments"] is JsonArray segments && segments.All(r=>r is JsonObject))
                result.heard=segments.Select(r=>new Row(Time(r!["start"]),Time(r["end"]),Text(r["text"])??"")).ToArray();
            transcript=Text(attempt?["transcript"])??string.Join("\n",result.heard.Select(r=>r.text));
            result.originals=(cues??[]).Where(c=>c!=null).Select(c=>new Row(c.start,c.end,c.text)).ToArray();
        }else {
            result.originals=(cues??[]).Where(c=>c!=null).Select(c=>new Row(c.start,c.end,c.text)).ToArray();
        }
        // Whisper on the pre-master can run past the finished audio. Keep the whole transcript,
        // but do not attribute those out-of-bounds rows to a section of the delivered take.
        if(evidence.audio_seconds is {} duration)
            result.heard=result.heard.Where(r=>r.start>=0 && r.end<=duration+.05).ToArray();
        result.complete=Valid(result.originals,evidence.audio_seconds) &&
            result.originals.Select(r=>Normalize(r.text)).SequenceEqual(lyrics.Select(l=>Normalize(l.original)));
        if(check==null && evidence.timed_audit==null)return result;
        var original=string.Join("\n",lyrics.Select(l=>l.original));
        result.Overall=new{source,original,transcript,passed=check?["passed"],has_difference=string.IsNullOrWhiteSpace(transcript)?(bool?)null:Normalize(original)!=Normalize(transcript),
            difference=string.IsNullOrWhiteSpace(transcript)?null:Difference(original,transcript),issues=check?["issues"],
            alignment=result.complete && Valid(result.heard,evidence.audio_seconds)?"timed":"global_only"};
        return result;
    }
    internal bool NearOnset(double boundary,double margin)=>originals.Any(r=>Math.Abs(r.start-boundary)<=margin);
    internal int[]? AlignedLines(double start,double end)
    {
        if(!complete || originals.Any(r=>r.end>start && r.start<end && (r.start<start || r.end>end)))return null;
        return Enumerable.Range(0,originals.Length).Where(i=>originals[i].start>=start && originals[i].end<=end).ToArray();
    }
    internal object? Section(double start,double end,int[]? assigned)
    {
        if(!complete || !Valid(heard,null))return null;
        var indices=new List<int>();var segments=new List<Row>();
        for(int i=0;i<originals.Length;i++){
            var row=originals[i];
            if(row.start<start || row.end>end || (assigned!=null && !assigned.Contains(i)))continue;
            var group=heard.Where(r=>r.end>row.start+.001 && r.start<row.end-.001).ToArray();
            if(group.Length==0 || Math.Abs(group[0].start-row.start)>.01 || Math.Abs(group[^1].end-row.end)>.01)continue;
            indices.Add(i);segments.AddRange(group);
        }
        if(indices.Count==0)return null;
        string original=string.Join("\n",indices.Select(i=>lyrics[i].original)), transcript=string.Join("\n",segments.Select(r=>r.text));
        bool differs=Normalize(original)!=Normalize(transcript);
        return new{original,transcript,alignment="timed_lines",has_difference=differs,difference=Difference(original,transcript),listening_candidate=differs,line_indices=indices};
    }
}
