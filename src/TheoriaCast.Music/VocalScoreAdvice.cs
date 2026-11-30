using System.Text.Json;
using System.Text.RegularExpressions;

namespace TheoriaCast.Music;

public sealed record VocalRule(string pattern,string match_mode,string label);
public sealed record VocalThresholds(string name,double sparse_below,double warn_above,double critical_above,int? subphrase_tolerance=null);
public sealed class VocalDiagnosticOptions
{
    public const string RulesFile="vocal-explanatory-rules.json", ProfileFile="vocal-density-thresholds.json";
    public static VocalDiagnosticOptions Default {get;}=Load(null);
    public required VocalRule[] Rules {get;init;}
    public VocalThresholds? Profile {get;init;}
    public static VocalDiagnosticOptions Load(string? root){
        string? path=root==null?null:Path.Combine(root,RulesFile);
        using var input=File.Exists(path)?File.OpenRead(path):typeof(VocalDiagnosticOptions).Assembly.GetManifestResourceStream("TheoriaCast.Music."+RulesFile)!;
        var rules=JsonSerializer.Deserialize<VocalRule[]>(input)??throw new InvalidDataException(RulesFile);
        if(rules.Length>256 || rules.Any(r=>r==null || string.IsNullOrWhiteSpace(r.pattern) || r.pattern.Length>512 ||
            string.IsNullOrWhiteSpace(r.label) || r.match_mode is not ("regex" or "line_start" or "substring")))throw new InvalidDataException(RulesFile);
        var profile=root==null?null:Path.Combine(root,ProfileFile);
        var thresholds=File.Exists(profile)?JsonSerializer.Deserialize<VocalThresholds>(File.ReadAllText(profile)):null;
        if(thresholds is {} t && (string.IsNullOrWhiteSpace(t.name) || !(t.sparse_below>=0 && t.sparse_below<t.warn_above && t.warn_above<t.critical_above) || t.subphrase_tolerance<0))
            throw new InvalidDataException(ProfileFile);
        return new(){Rules=rules,Profile=thresholds};
    }
    internal string Classify(double? ratio)=>Profile==null || ratio==null?"uncalibrated":
        ratio>Profile.critical_above?"overcrowded_critical":ratio>Profile.warn_above?"overcrowded_warn":
        ratio<Profile.sparse_below?"sparse_warn":"ok";
}
internal static class VocalScoreAdvice
{
    internal sealed record Flag(int line_index,string kind,string matched,string line_text,int? mora_count);
    internal static List<Flag> Flags(VocalLyrics.Line[] lines,VocalRule[] rules){
        var flags=new List<Flag>();
        foreach(var rule in rules){
            Regex? regex=rule.match_mode=="regex"?new(rule.pattern,RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100)):null;
            foreach(var line in lines){
                var matched=rule.match_mode switch{
                    "line_start"=>line.original.TrimStart('「','『',' ').StartsWith(rule.pattern,StringComparison.Ordinal)?rule.pattern:null,
                    "substring"=>line.original.Contains(rule.pattern,StringComparison.Ordinal)?rule.pattern:null,
                    _=>regex!.Match(line.original) is {Success:true,Length:>0} m?m.Value:null};
                if(matched!=null)flags.Add(new(line.line_index,rule.label,matched,line.original,line.mora_count));
            }
        }
        flags.AddRange(lines.Where(l=>l.mora_count>16).Select(l=>new Flag(l.line_index,"over_16_mora",l.reading,l.original,l.mora_count)));
        return flags;
    }
    internal static List<object> Bleeds(VocalAbc score,string abc){
        var reports=new List<object>();
        var markers=Regex.Matches(abc,@"(?m)^[ \t]*%[^\n]*");
        int startBar=1;
        for(int i=0;i<score.Sections.Count;i++){
            var section=score.Sections[i];var last=section.Vocal[^1];int first=startBar;
            startBar+=section.Vocal.Count;
            if(section.Name is not ("intro" or "interlude"))continue;
            int attacks=section.Vocal.Sum(b=>b.Attacks)-last.Pickup;
            if(attacks<4 || section.Instrument.Any(b=>Regex.IsMatch(Regex.Replace(b.Text,"\"[^\"]*\"",""),"[a-gA-G]")))continue;
            var vocal=section.Vocal.Select(_=>"Z").ToArray();
            var ins=section.Vocal.Select(b=>b.Text).ToArray();
            if(last.Pickup>0){
                vocal[^1]="z"+last.PickupTick+last.Text[last.PickupOffset..];
                ins[^1]=last.Text[..last.PickupOffset]+"z"+(score.Ticks-last.PickupTick);
            }
            var start=markers[i].Index;int end=i+1<markers.Count?markers[i+1].Index:abc.Length;
            string before=abc[start..end];
            string after=markers[i].Value.TrimEnd()+"\nV: Vocal\n"+string.Join("|",vocal)+"|\nV: Ins\n"+string.Join("|",ins)+"|\n";
            object? swap=null;
            try{
                var changed=VocalAbc.Parse(abc[..start]+after+abc[end..]);
                if(changed.Sections[i].Vocal.Sum(b=>b.Attacks)==last.Pickup && changed.Sections[i].Instrument.Sum(b=>b.Attacks)==attacks)
                    swap=new{before,after};
            }catch(InvalidDataException){ /* Crossing ties may make the transfer unsound. Keep the finding. */ }
            reports.Add(new{section=section.Name,start_bar=first,end_bar=startBar-1,vocal_attacks=attacks,
                pickup=last.Pickup==0?null:new{bar=startBar-1,attacks=last.Pickup},start_offset=start,end_offset=end,swap});
        }
        return reports;
    }
}

