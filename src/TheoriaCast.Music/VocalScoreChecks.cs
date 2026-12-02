using System.Globalization;
using System.Text.RegularExpressions;

namespace TheoriaCast.Music;

internal sealed record VocalConflict(string kind,string source,object expected,object actual,string? suggested_fix=null,double? declared_seconds=null);
internal static class VocalScoreChecks
{
    private const string Number=@"\d+(?:[.．]\d+)?";
    private const string Seconds=@"\s*(?:seconds?\b|secs?\b|秒)";
    // Bare 分 is also used in note values and meters. Require a following seconds component in Japanese.
    private const string Minutes=@"\s*(?:minutes?\b|mins?\b|分間|分(?=\s*"+Number+@"\s*秒))";
    private const string SecondsPattern=@"(?i)(?<![\d.．])(?:approximately\s+|about\s+|約\s*)?(?:(?<minutes>"+Number+
        ")"+Minutes+@"(?:\s*(?<seconds>"+Number+")"+Seconds+@")?|(?<seconds>"+Number+")"+Seconds+")";
    private const string Part=@"(?:silence|rest|intro|outro|break|pause|fade(?:[\s-]+(?:out|in))?|delay)\b";
    private const string JapanesePart=@"(?:休符|無音|余韻|間奏|前奏|後奏|イントロ|アウトロ|ブレイク|フェード(?:イン|アウト)?|サビ)";
    private static double DurationValue(Group group)
    {
        if(!group.Success)return 0;
        // The expression accepts Unicode decimal digits, while invariant numeric parsing expects ASCII.
        string digits=string.Concat(group.Value.Replace('．','.').Select(c=>char.IsDigit(c)?(char)('0'+CharUnicodeInfo.GetDecimalDigitValue(c)):c));
        return double.Parse(digits,CultureInfo.InvariantCulture);
    }
    private static int Pitch(string note,bool minor){
        int value=char.ToUpperInvariant(note[0]) switch{'C'=>0,'D'=>2,'E'=>4,'F'=>5,'G'=>7,'A'=>9,_=>11};
        if(note.Length>1)value+=note[1] is '#' or '♯'?1:-1;
        return (value+12)%12+(minor?12:0);
    }
    internal static (string? Key,List<VocalConflict> Flags,Dictionary<string,string> Changes) Compare(JobSpec job,VocalAbc score,double seconds)
    {
        var flags=new List<VocalConflict>();
        var changes=new Dictionary<string,string>();
        string? targetKey=null;
        if(Math.Abs(seconds-job.seconds)>.5)flags.Add(new("score_duration_mismatch","seconds",job.seconds,seconds));
        if(job.bpm is {} bpm && bpm!=score.QuarterBpm)flags.Add(new("bpm_mismatch","bpm",bpm,score.QuarterBpm));
        foreach(var (field,source) in new[]{("style",job.style),("prompt_md",job.prompt_md??"")}){
            string revised=Regex.Replace(source,SecondsPattern,m=>{
                string before=source[..m.Index], after=source[(m.Index+m.Length)..];
                if(Regex.IsMatch(after,@"(?i)^\s*(?:(?:(?:of|long)\s+)?"+Part+"|の?"+JapanesePart+")") ||
                    Regex.IsMatch(before,@"(?i)(?:\b"+Part+@"(?:\s+(?:for|of|over|the|last|first))*|"+JapanesePart+
                        @"(?:の長さ|の尺|は|を|に|前に|後に)?)\s*[:=：]?\s*$"))return m.Value;
                double declared=60*DurationValue(m.Groups["minutes"])+DurationValue(m.Groups["seconds"]);
                flags.Add(new("style_duration_conflict",field,job.seconds,m.Value,"remove_duration_text",declared));
                return "";
            });
            if(revised!=source)changes[field]=Regex.Replace(revised,@"(,\s*){2,}",", ").Trim(' ',',');
            foreach(Match m in Regex.Matches(source,@"(?i)\b(?:BPM\s*[:=]?\s*(?<n>\d+(?:\.\d+)?)|(?<n>\d+(?:\.\d+)?)\s*BPM)\b")){
                double value=double.Parse(m.Groups["n"].Value,CultureInfo.InvariantCulture);
                if(value!=score.QuarterBpm)flags.Add(new("bpm_mismatch",field,value,score.QuarterBpm));
            }
            foreach(Match m in Regex.Matches(source,@"(?<!\w)(?:(?i:key\s*(?:(?:of|[:=])\s*)?)(?<k>[A-Ga-g][#b♯♭]?)(?<m>m\b|(?i:\s+minor\b|\s+major\b))?|(?<k>[A-G][#b♯♭]?)(?<m>m\b|(?i:\s+minor\b|\s+major\b)))(?!\w)")){
                string root=m.Groups["k"].Value;bool minor=m.Groups["m"].Success && !m.Groups["m"].Value.Trim().Equals("major",StringComparison.OrdinalIgnoreCase);
                targetKey??=root+(minor?"m":"");
                if(Pitch(root,minor)!=Pitch(score.Key.TrimEnd('m'),score.Key.EndsWith('m')))flags.Add(new("key_mismatch",field,m.Value,score.Key));
            }
        }
        return (targetKey,flags,changes);
    }
}

