using System.Text.Json.Nodes;

namespace TheoriaCast.Music;

public static class RetuneBrief
{
    public static object From(JsonObject report,string? consultationId,DraftFields? draft=null)=>
        new{consultation_id=consultationId,draft,input_sha256=report["meta"]?["input_sha256"],
            track_id=report["meta"]?["track_id"],score_source=report["meta"]?["score_source"],
            parse_status=report["parse_status"],parse_errors=report["parse_errors"],reason=report["reason"],summary=report["summary"],
            sections=report["sections"],original_lines=report["lyrics"],unresolved_tokens=report["unresolved_tokens"],
            explanatory_flags=report["explanatory_flags"],audit_findings=report["audit_findings"],
            vocal_bleeds=report["vocal_bleeds"],suggested_changes=report["suggested_changes"],
            constraints=new[]{"Preserve the melody and each assigned subphrase budget. Use the supplied counts.",
                "Only rewrite sung words. Prefer concrete actions to flagged explanatory connectors.",
                "Provide kana or readings for ambiguous words. Leave unaligned lines explicit.",
                "Treat Whisper differences as listening candidates. Density is uncalibrated.",
                "Use suggest_in_studio with only the changed fields. Each field replaces its draft value. Preserve existing reading entries when proposing readings.",
                "Submit a proposed diff for author approval. Never enqueue a job from this brief."},
            subphrase_tolerance=(int?)null,
            expected_output=new{tool="suggest_in_studio",id=consultationId,reply="Explain the proposed changes",
                changes=new{lyrics="revised sung lines",readings=new Dictionary<string,string>(),score_abc="optional revised ABC",prompt_md="optional",style="optional"}}};
}
