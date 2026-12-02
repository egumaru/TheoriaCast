namespace TheoriaCast.Music;

public record DraftFields(string? kind = null, string? theme = null, string? lyrics = null,
    string? style = null, string? instruments = null, int? seconds = null, int? bpm = null,
    bool? shorts = null, bool? alternate = null, string? prompt_md = null, string? score_abc = null,
    Dictionary<string,string>? readings = null)
{
    public void Validate()
    {
        if (kind is not (null or "generate_bgm" or "generate_vocal") || seconds is < 5 or > 600 ||
            bpm is < 30 or > 300 || theme?.Length > 500 || lyrics?.Length > 32768 ||
            style?.Length > 1000 || instruments?.Length > 1000 || prompt_md?.Length > 32768 ||
            score_abc?.Length > 262144 || readings?.Count > 4096 ||
            readings?.Any(r=>string.IsNullOrWhiteSpace(r.Key) || string.IsNullOrWhiteSpace(r.Value) ||
                !System.Text.RegularExpressions.Regex.IsMatch(r.Value,@"\A[ぁ-ゖァ-ヺー ・　]+\z"))==true)
            throw new ArgumentException("曲の種類、長さ、速さ、文章の長さを確認してください。");
    }
}

public record StudioQuestion(string question, DraftFields draft, string? replaces = null,
    bool diagnose_vocals=false,string? track_id=null);
public record StudioDecision(string decision, string[]? applied_fields = null);
public record Consultation(string id, string status, string question, DraftFields draft,
    string? reply, DraftFields? changes, string created,System.Text.Json.Nodes.JsonObject? diagnosis=null,
    string[]? applied_fields=null);
