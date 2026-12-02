namespace TheoriaCast.Visual.Api;

internal static class ScoreTemplates
{
    internal const int BarsPerRow = 4;
    internal const int RowsPerPage = 4;

    internal static KaraokeStyle Apply(KaraokeStyle style, string mode)
    {
        var design = style.ScoreDesign;
        if (design == null && mode != "score-image") return style;
        design ??= new("paper");
        if (mode is not ("score" or "score-image") || design.Version != 1)
            throw new ArgumentException("五線譜テンプレートの形式または版を確認してください。");
        var preset = design.Template switch
        {
            "paper" => new ScoreDesign("paper", 1, "#FFFEF8", "#202423", "#79837E", "#252925", "#95462E", "standard", "none"),
            "night" => new ScoreDesign("night", 1, "#121C2C", "#D3F3EA", "#697B93", "#F5F3ED", "#68DBC3", "round", "none"),
            "craft" => new ScoreDesign("craft", 1, "#F6EDD9", "#593D31", "#A28D73", "#50392E", "#B25A36", "standard", "rails"),
            _ => throw new ArgumentException("未知の五線譜テンプレートです。")
        };
        if (design.Notehead is not (null or "standard" or "round") || design.Border is not (null or "none" or "rails"))
            throw new ArgumentException("符頭と縁飾りの設定を確認してください。");
        var text = design.LyricsColor ?? preset.LyricsColor!;
        return style with { Background = design.Background ?? preset.Background!, Notes = design.Notes ?? preset.Notes!,
            Grid = design.Grid ?? preset.Grid!, LyricsColor = text, ActiveColor = text, PreviewColor = text,
            Playhead = design.Playhead ?? preset.Playhead, ScoreDesign = design with {
                Notehead = design.Notehead ?? preset.Notehead, Border = design.Border ?? preset.Border } };
    }
}
