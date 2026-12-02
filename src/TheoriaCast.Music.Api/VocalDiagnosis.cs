using System.Text.Json;
using System.Text.Json.Nodes;

namespace TheoriaCast.Music.Api;

public sealed partial class MusicStore
{
    public object DiagnoseVocalTake(VocalDiagnosisRequest input)=>Diagnose(input);
    private JsonObject Diagnose(VocalDiagnosisRequest input)
    {
        var id=input.track_id??input.id;
        if(input.track_id!=null && input.id!=null && input.track_id!=input.id)throw new ArgumentException("Conflicting track IDs.");
        if(id==null && input.job==null && input.draft==null)throw new ArgumentException("Specify track_id or draft.");
        if(input.job!=null && input.draft!=null)throw new ArgumentException("Specify one draft representation.");
        JobSpec? stored=null;
        string? material=null,workerStyle=null;
        Cue[]? cues=null;
        var evidence=new VocalEvidence(track_id:id);
        if(id!=null){
            using var db=Open();
            var job=Read(db,JobQuery+" WHERE j.id=$p0",ToJob,id).SingleOrDefault();
            Track? track=null;
            try{track=GetTrack(job?.track??id);}catch(KeyNotFoundException) when(job!=null){}
            stored=job?.spec??track?.provenance["generation"]?.Deserialize<JobSpec>();
            if(track!=null){
                string dir=Path.GetDirectoryName(track.file_path)!;
                string score=Path.Combine(dir,"score.abc"),generation=Path.Combine(dir,"generation.json");
                if(File.Exists(score))material=File.ReadAllText(score);
                var provenance=track.provenance;
                if(job?.spec.type=="retake_section")stored=provenance["generation"]?.Deserialize<JobSpec>()??stored;
                var args=File.Exists(generation)?JsonNode.Parse(File.ReadAllText(generation))?["take"]?["arguments"]:null;
                workerStyle=(string?)args?["style"]??(string?)provenance["prompt"];
                var applied=provenance["readings"]?.Deserialize<Dictionary<string,string>>();
                if(stored!=null && applied!=null){
                    var readings=new Dictionary<string,string>(stored.readings??[]);
                    foreach(var (word,value) in applied)readings[word]=value;
                    stored=stored with{readings=readings};
                }
                cues=provenance["cues"]?.Deserialize<Cue[]>();
                JsonNode? timed=input.singing_audit;
                foreach(string name in new[]{"歌唱監査.json","singing_audit.json"}){
                    var info=new FileInfo(Path.Combine(dir,name));
                    if(timed==null && info.Exists && info.Length<=4*1024*1024){
                        try{timed=JsonNode.Parse(File.ReadAllBytes(info.FullName));}catch(JsonException){ /* fall back to provenance */ }
                    }
                }
                evidence=new((double?)provenance["actual_seconds"],(int?)provenance["params"]?["requested_model_seconds"],
                    (int?)(args?["semantic_sampling"]?["max_tokens"]??provenance["params"]?["semantic_sampling"]?["max_tokens"]),provenance["singing_check"],id,timed,
                    provenance["vocal_layout"]?.Deserialize<VocalPlacement[]>());
            }
        }
        var spec=input.job??stored??new JobSpec("generate_vocal");
        // The track supplies recorded evidence and defaults. Explicit draft lyrics, readings
        // and ABC override the stored take when previewing the author's current selection.
        if(input.draft is {} d){
            d.Validate();
            spec=spec with{type=d.kind??spec.type,theme=d.theme??spec.theme,lyrics=d.lyrics??spec.lyrics,seconds=d.seconds??spec.seconds,
                bpm=d.bpm??spec.bpm,readings=d.readings??spec.readings,style=d.style??spec.style,prompt_md=d.prompt_md??spec.prompt_md};
        }
        var supplied=input.score_abc??input.draft?.score_abc??input.job?.score_abc;
        string? abc=supplied??material??stored?.score_abc;
        if(spec.lyrics!=stored?.lyrics || abc!=(material??stored?.score_abc) || input.section_lines!=null)evidence=evidence with{layout=null};
        string source=supplied!=null?"provided":material!=null?"materials/score.abc":stored?.score_abc!=null?"job.spec.score_abc":"none";
        return VocalDiagnosis.Analyze(spec,abc,source,workerStyle,input.section_lines,input.whisper??cues??spec.cues,
            evidence:evidence,options:input.extended?VocalDiagnosticOptions.Load(Root):null,extended:input.extended);
    }
}

