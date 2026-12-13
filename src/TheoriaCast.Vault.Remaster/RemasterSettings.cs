namespace TheoriaCast.Music;

public sealed record RemasterBand(double hz, double q, double db);

public sealed record RemasterSettings(string preset = "standard", double? target_lufs = null,
    double? ceiling_dbtp = null, RemasterBand[]? eq = null, double? ratio = null,
    double? attack_ms = null, double? release_ms = null, double? max_gr_db = null,
    double? threshold_dbfs = null, double? saturation = null, double? lookahead_ms = null,
    double? limiter_release_ms = null)
{
    public RemasterSettings Resolve()
    {
        var (scale, target, reduction, drive) = preset switch {
            "gentle" => (.5, -16, 1.0, 0.0),
            "standard" => (1.0, -14, 2.0, 0.0),
            "strong" => (1.5, -13, 3.0, .18),
            _ => throw new ArgumentException("Unknown remaster preset.")
        };
        RemasterBand[] bands = eq ?? [new(84.85, 1.1, 1.2*scale), new(353.55, 1.0, -2.5*scale),
            new(5656.85, 1.5, 2.5*scale), new(9797.96, 1.8, 2.5*scale)];
        if (bands.Length > 12) throw new ArgumentException("At most 12 EQ bands are supported.");
        foreach (var band in bands) {
            ArgumentNullException.ThrowIfNull(band);
            Check(band.hz, 10, 80000); Check(band.q, .1, 20); Check(band.db, -18, 18);
        }
        if (threshold_dbfs.HasValue) Check(threshold_dbfs.Value,-72,0);
        return this with {eq = bands.ToArray(), target_lufs = Check(target_lufs ?? target,-36,-6),
            ceiling_dbtp = Check(ceiling_dbtp ?? -1,-12,0), ratio = Check(ratio ?? 2,1,12),
            attack_ms = Check(attack_ms ?? 28,1,200), release_ms = Check(release_ms ?? 160,20,1000),
            max_gr_db = Check(max_gr_db ?? reduction,0,12), saturation = Check(saturation ?? drive,0,1),
            lookahead_ms = Check(lookahead_ms ?? 5,1,25), limiter_release_ms = Check(limiter_release_ms ?? 80,10,500)};
    }
    private static double Check(double value,double low,double high) =>
        double.IsFinite(value) && value>=low && value<=high ? value : throw new ArgumentException($"Parameter outside [{low}, {high}].");
}
