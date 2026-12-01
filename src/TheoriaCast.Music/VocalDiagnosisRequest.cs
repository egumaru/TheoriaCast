namespace TheoriaCast.Music;

// section_lines contains zero-based lyric line indices for each score section in order.
public sealed record VocalDiagnosisRequest(string? id=null, string? score_abc=null,
    JobSpec? job=null, int[][]? section_lines=null, Cue[]? whisper=null, string? track_id=null,
    DraftFields? draft=null, System.Text.Json.Nodes.JsonObject? singing_audit=null,bool extended=false);
