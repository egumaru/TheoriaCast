using System.Text.Json;
using System.Text.Json.Nodes;

namespace TheoriaCast.Music;

public sealed record LyricBlockEdit(string id,int start_bar,int end_bar,string lyrics);
public sealed record VocalBlockRequest(string track_id,string input_sha256,LyricBlockEdit[] blocks,int? seed=null,string? preferred_node=null,JsonObject? singing_audit=null);
public sealed record VocalRenderBlock(string id,int original_start_bar,int original_end_bar,int start_bar,int end_bar,string lyrics,
    string score_abc,int[] line_indices);
public sealed record VocalPlacement(int start_bar,int end_bar,int[] line_indices,string lyrics);
public sealed record VocalRenderPlan(string parent_sha256,double bar_seconds,VocalRenderBlock[] blocks,string parent_score,VocalPlacement[]? layout=null);
public static class VocalBlocks
{
    public static string[] SingingLines(string text)=>VocalLyrics.Read(new("generate_vocal",lyrics:text)).Select(l=>l.original).ToArray();
    // Restore the author's bar assignments even if the new master has incomplete ASR.
    // Only the audit of the current master can create new listening markers.
    internal static void Restore(JsonObject report,VocalPlacement[] layout,VocalWhisper audit,Func<double,double,bool> comparable)
    {
        var lyrics=report["lyrics"]!.AsArray();var sections=report["sections"]!.AsArray();
        var counts=sections.SelectMany(s=>s!["phrases"]!.AsArray()).SelectMany(p=>p!["bar_attacks"]!.Deserialize<int[]>()!).ToArray();
        var blocks=new JsonArray();var markers=new JsonArray();var placed=new HashSet<int>();int last=0;
        double seconds=(double)report["bar_seconds"]!;
        foreach(var block in layout.OrderBy(b=>b.start_bar)){
            if(block.start_bar<=last || block.end_bar<block.start_bar || block.end_bar>counts.Length ||
                block.line_indices.Length==0 || block.line_indices.Any(i=>i<0 || i>=lyrics.Count || !placed.Add(i)))return;
            var rows=block.line_indices.Select(i=>lyrics[i]!).ToArray();
            if(string.Join("\n",rows.Select(r=>(string)r["original"]!))!=block.lyrics)return;
            string section=(string)sections.First(s=>(int)s!["end_bar"]!>=block.start_bar)!["section"]!;
            last=block.end_bar;
            int capacity=counts[(block.start_bar-1)..last].Sum();
            int? mora=rows.Any(l=>l["mora_count"]==null)?null:rows.Sum(l=>(int)l["mora_count"]!);
            double? density=capacity>0?mora/(double)capacity:null;
            string id=$"{section}:{block.start_bar}-{last}";
            blocks.Add(VocalDiagnosis.Object(new{id,section,block.start_bar,block.end_bar,block.line_indices,block.lyrics,note_capacity=capacity,mora_count=mora,density_ratio=density}));
            double a=(block.start_bar-1)*seconds,b=last*seconds;
            var finding=comparable(a,b)?JsonSerializer.SerializeToNode(audit.Section(a,b,block.line_indices)):null;
            if((bool?)finding?["listening_candidate"]==true && b<=(double?)report["summary"]!["actual_audio_seconds"]+.001)
                markers.Add(VocalDiagnosis.Object(new{section,block.start_bar,block.end_bar,start_seconds=a,end_seconds=b,block_ids=new[]{id},
                    density_ratio=density,above_track_density=density>(double?)report["summary"]!["overall_density_ratio"],selected=false}));
        }
        report["lyric_blocks"]=blocks;report["markers"]=markers;
        report["unplaced_lines"]=new JsonArray(lyrics.Where(l=>!placed.Contains((int)l!["line_index"]!)).Select(l=>l!.DeepClone()).ToArray());
    }
    internal static void Attach(JsonObject report,double barSeconds,double? actual)
    {
        var blocks=new List<object>();var markers=new List<object>();var placed=new HashSet<int>();
        foreach(var s in report["sections"]!.AsArray()){
            var assigned=s!["lines"]!.AsArray();
            var phrases=s["phrases"]!.AsArray();
            bool resolved=assigned.Count==0 || phrases.SelectMany(p=>p!["lines"]!.AsArray()).Select(l=>(int)l!["line_index"]!)
                .SequenceEqual(assigned.Select(l=>(int)l!["line_index"]!));
            foreach(var unit in resolved?phrases.Where(p=>p!["lines"]!.AsArray().Count>0):new[]{s}){
                var lines=unit!["lines"]!.AsArray();
                int first=(int)unit["start_bar"]!,last=(int)unit["end_bar"]!;
                string id=$"{s["section"]}:{first}-{last}";
                var lineIds=lines.Select(l=>(int)l!["line_index"]!).ToArray();
                foreach(int line in lineIds)placed.Add(line);
                int capacity=(int)unit["total_capacity"]!;
                int? mora=lines.Any(l=>l!["mora_count"]==null)?null:lines.Sum(l=>(int)l!["mora_count"]!);
                blocks.Add(new{id,section=(string)s["section"]!,start_bar=first,end_bar=last,line_indices=lineIds,
                    lyrics=string.Join("\n",lines.Select(l=>(string?)l!["original"])),note_capacity=capacity,mora_count=mora,
                    density_ratio=capacity>0?mora/(double)capacity:null});
                if((bool?)unit["audit_findings"]?["listening_candidate"]==true && actual!=null && last*barSeconds<=actual+.001){
                    double? density=capacity>0?mora/(double)capacity:null;
                    markers.Add(new{section=(string)s["section"]!,start_bar=first,end_bar=last,
                        start_seconds=(first-1)*barSeconds,end_seconds=last*barSeconds,block_ids=new[]{id},
                        density_ratio=density,above_track_density=density>(double?)report["summary"]!["overall_density_ratio"],selected=false});
                }
            }
        }
        report["lyric_blocks"]=JsonSerializer.SerializeToNode(blocks);
        report["markers"]=JsonSerializer.SerializeToNode(markers);
        report["bar_seconds"]=barSeconds;
        report["unplaced_lines"]=new JsonArray(report["lyrics"]!.AsArray().Where(l=>!placed.Contains((int)l!["line_index"]!)).Select(l=>l!.DeepClone()).ToArray());
    }
    public static (VocalRenderBlock[] Blocks,JsonArray Measures,string Score) Prepare(JsonObject report,string abc,LyricBlockEdit[] edits,
        Dictionary<string,string>? readings,string theme)
    {
        if(edits is not {Length:>0 and <=256} || edits.Any(b=>b==null || string.IsNullOrEmpty(b.id) || b.lyrics==null || b.lyrics.Length>32768) ||
            edits.Select(b=>b.id).Distinct().Count()!=edits.Length)throw new ArgumentException("編集する歌詞ブロックを確認してください。");
        var score=VocalAbc.Parse(abc);
        var known=report["lyric_blocks"]!.AsArray().ToDictionary(b=>(string)b!["id"]!);
        var byId=edits.ToDictionary(b=>b.id);
        if(edits.Any(e=>!known.ContainsKey(e.id)))throw new ArgumentException("元のブロックが変わりました。診断し直してください。");
        var bars=score.Sections.SelectMany(s=>s.Vocal.Zip(s.Instrument)).ToArray();
        var voices=bars.Select(x=>x.First.Text).ToArray();
        foreach(var id in byId.Keys){
            var old=known[id]!;
            Array.Fill(voices,"Z",(int)old["start_bar"]!-1,(int)old["end_bar"]!-(int)old["start_bar"]!+1);
        }
        var busy=new HashSet<int>();var plan=new List<VocalRenderBlock>();var measures=new JsonArray();
        double? actual=(double?)report["summary"]!["actual_audio_seconds"];
        foreach(var (id,block) in known){
            int first=(int)block!["start_bar"]!,last=(int)block["end_bar"]!;
            var e=byId.GetValueOrDefault(id);int a=e?.start_bar??first,b=e?.end_bar??last;
            if(a<1 || b<a || b>bars.Length || (e!=null && actual.HasValue && Math.Max(b,last)*score.BarSeconds>actual+.001))
                throw new ArgumentException("元音声に収まる小節範囲を選んでください。");
            for(int n=a;n<=b;n++)if(!busy.Add(n))throw new ArgumentException("歌詞ブロックの小節が重なります。");
            if(e==null)continue;
            if((a!=first || b!=last) && report["unplaced_lines"]!.AsArray().Count>0 && report["sections"]!.AsArray().Any(s=>
                (string?)s!["alignment"]=="unaligned" && (int)s["total_capacity"]!>0 && a<=(int)s["end_bar"]! && b>=(int)s["start_bar"]!))
                throw new ArgumentException("歌詞を対応づけていない歌唱区間には移動できません。");
            var window=bars[(a-1)..b];
            var tune=Enumerable.Range(0,window.Length).Select(n=>e.lyrics.Trim().Length==0?"Z":
                first+n<=last?bars[first-1+n].First.Text:window[n].First.Text).ToArray();
            tune[^1]=tune[^1].TrimEnd('-');
            Array.Copy(tune,0,voices,a-1,tune.Length);
            string scoreText=score.HeaderText+"% verse\nV: Vocal\n"+string.Join('|',tune)+"|\nV: Ins\n"+
                string.Join('|',window.Select(v=>v.Second.Text))+"|\n";
            // A tie leaving the selected interval ends on its final sounding note.
            scoreText=System.Text.RegularExpressions.Regex.Replace(scoreText,@"-(\s*\|\s*(?:\nV:|\z))","$1");
            var fragment=VocalAbc.Parse(scoreText);
            int capacity=fragment.Sections[0].Vocal.Sum(x=>x.Attacks);
            var words=VocalLyrics.Read(new("generate_vocal",theme,e.lyrics,readings:readings));
            string sung=string.Join("\n",words.Select(l=>l.original));
            if(e.lyrics.Trim().Length>0 && sung.Length==0)throw new ArgumentException("歌う言葉を入力してください。無歌唱にする場合は空欄にします。");
            int? mora=words.Any(l=>l.mora_count==null)?null:words.Sum(l=>l.mora_count!.Value);
            if(e.lyrics.Trim().Length>0 && capacity==0)throw new ArgumentException("選んだ区間のVocal声部に発音がありません。");
            measures.Add(VocalDiagnosis.Object(new{id,capacity,mora_count=mora,density_ratio=capacity==0?null:mora/(double)capacity,
                unresolved_tokens=words.SelectMany(l=>l.unresolved_tokens).Distinct()}));
            plan.Add(new(id,first,last,a,b,sung,scoreText,block["line_indices"]!.Deserialize<int[]>()!));
        }
        int pos=0;
        var revised=new System.Text.StringBuilder(score.HeaderText);
        foreach(var section in score.Sections){
            revised.Append("% ").AppendLine(section.Name).AppendLine("V: Vocal")
                .AppendJoin('|',voices.Skip(pos).Take(section.Vocal.Count)).AppendLine("|").AppendLine("V: Ins")
                .AppendJoin('|',section.Instrument.Select(b=>b.Text)).AppendLine("|");
            pos+=section.Vocal.Count;
        }
        string final=revised.ToString();VocalAbc.Parse(final);
        return(plan.ToArray(),measures,final);
    }
}
