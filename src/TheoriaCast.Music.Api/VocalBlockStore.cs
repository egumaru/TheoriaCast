using System.Text.Json;
using System.Text.Json.Nodes;

namespace TheoriaCast.Music.Api;

public sealed partial class MusicStore
{
    private (JobSpec Job,JsonArray Measures) PrepareVocalBlocks(VocalBlockRequest input)
    {
        var track=GetTrack(input.track_id);
        var diagnosis=Diagnose(new(track_id:input.track_id,singing_audit:input.singing_audit,extended:true));
        if((string?)diagnosis["meta"]?["input_sha256"]!=input.input_sha256)
            throw new InvalidOperationException("最新の拡張診断（extended=true）を取得し、その input_sha256 とブロックIDで再試行してください。");
        if(diagnosis["lyric_blocks"]==null)throw new ArgumentException("対応づけできた歌詞ブロックがありません。");
        var job=track.provenance["generation"]?.Deserialize<JobSpec>()??throw new ArgumentException("歌の生成条件がありません。");
        string path=Path.Combine(Path.GetDirectoryName(track.file_path)!,"score.abc");
        string abc=File.Exists(path)?File.ReadAllText(path):job.score_abc??"";
        var readings=new Dictionary<string,string>(job.readings??[]);
        if(track.provenance["readings"]?.Deserialize<Dictionary<string,string>>() is {} applied)
            foreach(var (word,kana) in applied)readings[word]=kana;
        var (blocks,measures,revisedScore)=VocalBlocks.Prepare(diagnosis,abc,input.blocks,readings,job.theme);
        var original=diagnosis["lyrics"]!.AsArray().Select(l=>(string)l!["original"]!).ToArray();
        // Preserve unstaged text. When the author moves blocks, order their lyrics by the new bar grid.
        var layout=diagnosis["lyric_blocks"]!.AsArray().Select(b=>{
            string id=(string)b!["id"]!;
            var edit=blocks.FirstOrDefault(x=>x.id==id);
            return (Indices:b["line_indices"]!.Deserialize<int[]>()!,Start:edit?.start_bar??(int)b["start_bar"]!,
                End:edit?.end_bar??(int)b["end_bar"]!,Text:edit?.lyrics??(string)b["lyrics"]!);
        }).ToArray();
        var slots=layout.OrderBy(b=>b.Indices[0]).ToArray();
        var arranged=layout.OrderBy(b=>b.Start).ToArray();
        var replacements=slots.Select((slot,i)=>(Index:slot.Indices[0],Block:arranged[i])).ToDictionary(x=>x.Index,x=>x.Block);
        var replaced=slots.SelectMany(s=>s.Indices).ToHashSet();
        var output=new List<string>();var placements=new List<VocalPlacement>();
        for(int i=0;i<original.Length;i++){
            if(replacements.TryGetValue(i,out var block)){
                var newLines=VocalBlocks.SingingLines(block.Text);
                if(newLines.Length>0)placements.Add(new(block.Start,block.End,Enumerable.Range(output.Count,newLines.Length).ToArray(),string.Join("\n",newLines)));
                output.AddRange(newLines);
            }else if(!replaced.Contains(i))output.Add(original[i]);
        }
        var plan=new VocalRenderPlan((string?)track.provenance["sha256"]??throw new InvalidDataException("Missing parent digest."),
            (double)diagnosis["bar_seconds"]!,blocks,abc,placements.ToArray());
        return (job with{type="retake_section",source=track.id,theme=track.title,lyrics=string.Join("\n",output),
            score_abc=revisedScore,readings=readings,replay=null,seed=input.seed,preferred_node=input.preferred_node??job.preferred_node,
            vocal_retake=plan,creator="human"},measures);
    }
    public object MeasureVocalBlocks(VocalBlockRequest input)=>PrepareVocalBlocks(input).Measures;
    public Job RetakeVocalBlocks(string track,VocalBlockRequest input)
    {
        if(track!=input.track_id)throw new ArgumentException("元テイクが一致しません。");
        return SubmitPrepared(PrepareVocalBlocks(input).Job);
    }
}
