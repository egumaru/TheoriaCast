using System.Text.RegularExpressions;

namespace TheoriaCast.Music;

// The two-voice ABC dialect written by YuE2. Unsupported tokens invalidate the whole score.
internal sealed class VocalAbc
{
    internal sealed record Bar(int Attacks, int Pickup, int PickupTick, string Text, int PickupOffset);
    internal sealed record Section(string Name, List<Bar> Vocal, List<Bar> Instrument)
    { internal int? LyricsStart {get;set;} }
    private static readonly Regex Token = new("""\G(?:\s+|"[A-G][#b]?[A-Za-z0-9+#b/()\-]*"|(?<rest>z)(?<length>\d*)|(?<pitch>[=^_]?[A-Ga-g][,']*)(?<length>\d*)(?<tie>-?))""");
    private static readonly Regex Voice = new("""^V:\s*(Vocal|Ins)(?:\s+clef=treble\s+name="[^"]*"\s+snm="[^"]*")?$""");
    private static readonly HashSet<string> SectionNames = ["intro","verse","pre-chorus","chorus","bridge","interlude","outro"];
    internal List<Section> Sections { get; } = [];
    internal int Bpm { get; private set; }
    internal int Ticks { get; private set; }
    internal string Key { get; private set; } = "";
    internal string Meter { get; private set; } = "";
    internal string HeaderText {get;private set;}="";
    internal int Unit { get; private set; }
    internal double QuarterBpm { get; private set; }
    internal double BarSeconds => Ticks * 240d / Unit / QuarterBpm;

    internal static VocalAbc Parse(string abc)
    {
        if (abc.Length>262144) throw new InvalidDataException("ABC exceeds 262144 characters.");
        var score=new VocalAbc();
        var headers=new Dictionary<string,string>();
        var ties=new Dictionary<string,(int Written,int Sounding)?> {["Vocal"]=null,["Ins"]=null};
        string? lane=null;
        int lineNumber=0, barCount=0;
        foreach(var raw in abc.TrimStart('\uFEFF').Split('\n'))
        {
            lineNumber++;
            string line=raw.Trim();
            if (line.Length==0) continue;
            InvalidDataException Error(string reason)=>new($"ABC line {lineNumber}: {reason}");
            if (line.StartsWith('%'))
            {
                var name=line[1..].Trim();
                var lyricStart=Regex.Match(name,@"^lyrics-start:\s*([1-9]\d*)$");
                if(lyricStart.Success && score.Sections.LastOrDefault() is {} current &&
                    current.Vocal.Count==0 && current.LyricsStart==null && int.TryParse(lyricStart.Groups[1].Value,out var index)){
                    current.LyricsStart=index;continue;
                }
                if (!SectionNames.Contains(name)) throw Error("Unsupported section or directive: "+name);
                if (score.Sections.Count==0)
                {
                    score.Meter=headers.GetValueOrDefault("M")??"";
                    var meter=Regex.Match(score.Meter,@"^([1-9]|1[0-6])/(1|2|4|8|16|32)$");
                    var unit=Regex.Match(headers.GetValueOrDefault("L")??"",@"^1/(1|2|4|8|16|32|64)$");
                    if(!meter.Success || !unit.Success) throw Error("Unsupported meter or unit length.");
                    score.Unit=int.Parse(unit.Groups[1].Value);
                    int numerator=int.Parse(meter.Groups[1].Value)*score.Unit, denominator=int.Parse(meter.Groups[2].Value);
                    if(numerator%denominator!=0) throw Error("Meter cannot be represented in this unit.");
                    score.Ticks=numerator/denominator;
                    var tempo=Regex.Match(headers.GetValueOrDefault("Q")??"",@"^(\d{1,2})/(1|2|4|8|16|32)\s*=\s*(\d{1,3})$");
                    if (!tempo.Success || !int.TryParse(tempo.Groups[3].Value,out var bpm) || bpm==0 || tempo.Groups[1].Value=="0")
                        throw Error("Unsupported or missing tempo.");
                    score.Bpm=bpm;
                    score.QuarterBpm=bpm*4d*int.Parse(tempo.Groups[1].Value)/int.Parse(tempo.Groups[2].Value);
                    if(score.QuarterBpm<=0) throw Error("Invalid tempo unit.");
                    score.Key=headers.GetValueOrDefault("K")??"";
                    score.HeaderText=string.Join("\n",headers.Select(kv=>kv.Key+":"+kv.Value))+"\n";
                    if (!Regex.IsMatch(score.Key,@"^[A-G][#b]?m?$")) throw Error("Unsupported or missing key.");
                }
                score.Sections.Add(new(name,[],[]));lane=null;continue;
            }
            if(line.StartsWith("V:",StringComparison.Ordinal))
            {
                var match=Voice.Match(line);
                if(!match.Success) throw Error("Unsupported voice declaration.");
                lane=match.Groups[1].Value;continue;
            }
            if(score.Sections.Count==0 && line.Length>=2 && line[1]==':' && "XTMLQK".Contains(line[0]))
            {
                if(!headers.TryAdd(line[..1],line[2..].Trim())) throw Error("Repeated header.");
                continue;
            }
            if(line.Contains("|:") || line.Contains(":|"))throw Error("Repeat bars are unsupported.");
            if(line.Length>1 && line[1]==':')throw Error("Unsupported inline field: "+line[..2]);
            if(lane==null || score.Sections.Count==0 || !line.EndsWith('|')) throw Error("Expected section, voice and complete bars.");
            var bars=lane=="Vocal"?score.Sections[^1].Vocal:score.Sections[^1].Instrument;
            foreach(var part in line[..^1].Split('|'))
            {
                var bar=part.Trim();
                if(Regex.IsMatch(bar,@"^Z\d*$"))
                {
                    if(ties[lane]!=null) throw Error("Tie runs into a rest.");
                    int repeats=1;
                    if(bar.Length>1 && (!int.TryParse(bar[1..],out repeats) || repeats<=0)) throw Error("Invalid multibar rest.");
                    if(repeats>12000-barCount) throw Error("Too many bars.");
                    for(int i=0;i<repeats;i++) bars.Add(new(0,0,0,"Z",0));
                    barCount+=repeats;continue;
                }
                if(++barCount>12000) throw Error("Too many bars.");
                int ticks=0,attacks=0,suffix=0,lastRest=-1,pickupOffset=0;
                var accidentals=new Dictionary<int,string>();
                for(int pos=0;pos<bar.Length;)
                {
                    var token=Token.Match(bar,pos);
                    if(!token.Success) throw Error("Unsupported ABC token at "+bar[pos..Math.Min(pos+14,bar.Length)]);
                    pos+=token.Length;
                    if(!token.Groups["length"].Success) continue;
                    var length=token.Groups["length"].Value;
                    int duration=1;
                    if(length.Length>0 && (!int.TryParse(length,out duration) || duration<=0)) throw Error("Invalid duration.");
                    if(duration>score.Ticks-ticks) throw Error("Bar exceeds its meter.");
                    ticks+=duration;
                    if(token.Groups["rest"].Success)
                    {
                        if(ties[lane]!=null) throw Error("Tie runs into a rest.");
                        lastRest=ticks;suffix=0;pickupOffset=pos;continue;
                    }
                    var written=token.Groups["pitch"].Value;
                    string note=written.TrimStart('^','_','=');
                    var active=ties[lane];
                    string accidental=written[..(written.Length-note.Length)];
                    int octave=(char.IsLower(note[0])?1:0)+note.Count(c=>c=='\'')-note.Count(c=>c==',');
                    int natural="C D EF G A B".IndexOf(char.ToUpperInvariant(note[0]))+12*octave;
                    if(accidental.Length>0) accidentals[natural]=accidental;
                    string sign=accidentals.GetValueOrDefault(natural,KeyAccidental(score.Key,note[0]));
                    int sounding=natural+(sign=="^"?1:sign=="_"?-1:0);
                    if(active!=null)
                    {
                        // An unmarked tie crossing a barline carries its accidental to the continuation.
                        if(accidental.Length==0 && natural==active.Value.Written)sounding=active.Value.Sounding;
                        if(active.Value.Sounding!=sounding)
                            throw Error("Tie changes pitch.");
                    }
                    else {attacks++;suffix++;}
                    ties[lane]=token.Groups["tie"].Value=="-"?(natural,sounding):null;
                }
                if(ticks!=score.Ticks) throw Error("Incomplete bar or unsupported separator.");
                // Only a suffix beginning in the second half can lead into the next phrase.
                bars.Add(new(attacks,lastRest>0 && lastRest*2>=score.Ticks?suffix:0,lastRest,bar,pickupOffset));
            }
        }
        if(score.Sections.Count==0 || score.Sections.Any(s=>s.Vocal.Count==0 || s.Vocal.Count!=s.Instrument.Count))
            throw new InvalidDataException("Missing or unequal voice lengths.");
        if(ties.Values.Any(t=>t!=null)) throw new InvalidDataException("Unfinished tie.");
        return score;
    }

    private static string KeyAccidental(string key,char letter)
    {
        int fifths="FCGDAEB".IndexOf(key[0])-1+(key.EndsWith('m')?-3:0)
            +(key.Contains('#')?7:key.Contains('b')?-7:0);
        var order=fifths>=0?"FCGDAEB":"BEADGCF";
        return order.IndexOf(char.ToUpperInvariant(letter))<Math.Abs(fifths) ? (fifths>=0?"^":"_") : "=";
    }
}
