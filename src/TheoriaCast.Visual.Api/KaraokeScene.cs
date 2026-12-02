using System.Globalization;
using System.Text;

namespace TheoriaCast.Visual.Api;

internal sealed class KaraokeScene(KaraokeRecipe recipe)
{
    private KaraokeStyle Style => recipe.Style;
    private bool Overlay => recipe.Mode == "lyrics";
    private bool Staff => recipe.Mode == "score";
    private int Head => Pixels(Style.Width * Style.Head);
    private int Margin => Pixels(Style.Width * .05m);
    private decimal Speed => Style.Width * Style.Scroll;
    private int BottomLine => Pixels(Style.Height * .52m);
    private int End => FrameClock(recipe.Frames);
    private int Gap => gap ??= Math.Max(3, Math.Min(Pixels(Style.Height * .035m),
        Pixels(Style.Height * .32m / Math.Max(8, recipe.Notes.Select(note => Math.Abs(Diatonic(note.Midi) - Diatonic(64))).DefaultIfEmpty().Max()))));
    private int NoteRadius => Math.Max(3, Pixels(Style.Height * .009m));
    private int[]? pitchRange;
    private int? gap;

    private static int Pixels(decimal value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);
    private static string Number(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
    private static string AssColor(string hex) => $"&H{hex[5..7]}{hex[3..5]}{hex[1..3]}&";
    private static string Clock(int centiseconds) =>
        FormattableString.Invariant($"{centiseconds / 360000}:{centiseconds / 6000 % 60:00}:{centiseconds / 100 % 60:00}.{centiseconds % 100:00}");

    private bool Legacy => recipe.Engine == KaraokeEncoder.LegacyEngine;
    internal int FrameClock(int frame) => Legacy ? (int)Math.Floor(frame * 100m / Style.Fps)
        : frame == 0 ? 0 : (int)Math.Ceiling(frame * 100m / Style.Fps) - 1;
    private int Boundary(decimal seconds) =>
        Math.Clamp((int)Math.Ceiling(seconds * Style.Fps), 0, recipe.Frames);
    private decimal X(decimal onset, decimal seconds) => Head + (onset - seconds) * Speed;
    private static int Diatonic(int midi) => midi / 12 * 7 + ((midi % 12) switch
    {
        0 or 1 => 0, 2 or 3 => 1, 4 => 2, 5 or 6 => 3, 7 or 8 => 4, 9 or 10 => 5, _ => 6
    });

    private int PitchY(int midi)
    {
        if (Staff) return BottomLine - Pixels((Diatonic(midi) - Diatonic(64)) * Gap / 2m);
        pitchRange ??= [recipe.Notes.Min(note => note.Midi) - 2, recipe.Notes.Max(note => note.Midi) + 2];
        return Pixels(Style.Height * (.59m - .36m * (midi - pitchRange[0]) / (pitchRange[1] - pitchRange[0])));
    }

    public KaraokeFrame Frame(int index)
    {
        if (index < 0 || index >= recipe.Frames) throw new ArgumentException("フレーム番号が動画の範囲外です。");
        var time = index / (decimal)Style.Fps;
        var notes = Overlay ? [] : recipe.Notes.Select((note, i) => new KaraokeFrameNote(i, note.Midi,
            X(note.Start, time), PitchY(note.Midi), note.Start <= time && time < note.Start + note.Duration))
            .Where(note => note.X < Style.Width - Margin && note.X + (Staff
                ? NoteRadius * 2 : recipe.Notes[note.Index].Duration * Speed) >= Margin).ToArray();
        return new(index, time, Overlay ? null : Head, notes, LyricsAt(time));
    }

    private KaraokeFrameLyric[] LyricsAt(decimal time)
    {
        var current = Array.FindLastIndex(recipe.Lyrics, cue => cue.Start <= time);
        var next = current + 1;
        var active = current >= 0 && time < recipe.Lyrics[current].End;
        var upcoming = next < recipe.Lyrics.Length;
        var index = active ? current
            : upcoming && time >= recipe.Lyrics[next].Start - Style.LeadMs / 1000m ? next
            : current >= 0 && time < recipe.Lyrics[current].End + Style.HoldMs / 1000m ? current
            : Style.Lyrics == "preview" && upcoming ? next : -1;
        if (index < 0) return [];
        var main = new KaraokeFrameLyric(index, recipe.Lyrics[index].Text, active, active && Style.Lyrics == "underline",
            active && Style.Lyrics != "follow" ? Style.ActiveColor : Style.LyricsColor, 0);
        return Style.Lines == 2 && index + 1 < recipe.Lyrics.Length
            ? [main, new(index + 1, recipe.Lyrics[index + 1].Text, false, false, Style.PreviewColor, 1)]
            : [main];
    }

    public string RenderAss()
    {
        var ass = new StringBuilder(FormattableString.Invariant($"""
            [Script Info]
            ScriptType: v4.00+
            PlayResX: {Style.Width}
            PlayResY: {Style.Height}
            WrapStyle: 2
            ScaledBorderAndShadow: yes

            [V4+ Styles]
            Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
            Style: Base,{recipe.FontFamily},32,&H00FFFFFF,&H00FFFFFF,&H00101823,&H00000000,0,0,0,0,100,100,0,0,1,0,0,7,0,0,0,1

            [Events]
            Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
            """));
        ass.Append('\n');
        if(Style.ScoreDesign?.Border=="rails")
        {
            var inset=Pixels(Style.Height*.025m);
            foreach(var y in new[]{inset,Style.Height-inset})
                Draw(ass,0,0,End,At(Margin,y),Style.Grid,Rectangle(Style.Width-2*Margin,2));
        }
        if(recipe.Mode=="score-image") RenderPage(ass);
        else
        {
            if (!Overlay) RenderGuide(ass);
            RenderLyrics(ass);
        }
        return ass.ToString();
    }

    private void RenderPage(StringBuilder ass)
    {
        var rowSeconds=60m/recipe.Bpm!.Value*recipe.BeatsPerBar*ScoreTemplates.BarsPerRow;
        var pageStart=(Style.Page-1)*ScoreTemplates.RowsPerPage*rowSeconds;
        var span=Style.Width-2*Margin;
        var height=Style.Height*.21m;
        var extent=recipe.Notes.Max(n=>Math.Abs(Diatonic(n.Midi)-Diatonic(64)));
        var gap=Math.Max(1,Pixels(Math.Min(Style.Height*.017m,height*.62m/Math.Max(7,extent))));
        // Saved /3 sheets retain their original coordinates and file fingerprint.
        bool revised = recipe.Engine == KaraokeEncoder.SheetEngine;
        if (revised) gap = Math.Min(gap, Math.Max(2, span / 54));
        var radius=Math.Max(2,Pixels(gap*.48m));
        int firstBar = revised ? Margin + 4 * gap : Margin;
        int BarLine(int bar) => firstBar + (Style.Width - Margin - firstBar) * bar / ScoreTemplates.BarsPerRow;
        var heading = recipe.Title + "   ·   " + Style.Page;
        if (revised) heading += FormattableString.Invariant($"   ·   BPM {recipe.Bpm:0.##}   ·   {recipe.BeatsPerBar}/4");
        Text(heading,Margin,Pixels(Style.Height*.04m),Pixels(Style.Height*.04m));
        for(var row=0;row<ScoreTemplates.RowsPerPage;row++)
        {
            var start=pageStart+row*rowSeconds;
            if(start>=recipe.AudioSeconds)break;
            var bottom=Pixels(Style.Height*.22m+row*height);
            for(var i=0;i<5;i++)Draw(ass,0,0,End,At(Margin,bottom-i*gap),Style.Grid,Rectangle(span,1));
            if (revised) DrawTrebleClef(ass, Margin + gap / 2, bottom - gap, gap);
            for(var bar=0;bar<=ScoreTemplates.BarsPerRow;bar++)
                Draw(ass,0,0,End,At(BarLine(bar),bottom-4*gap),Style.Grid,Rectangle(1,4*gap));
            foreach(var note in recipe.Notes.Where(n=>n.Start>=start && n.Start<start+rowSeconds))
            {
                decimal position = (note.Start - start) / rowSeconds;
                int x;
                if (revised)
                {
                    decimal bars = position * ScoreTemplates.BarsPerRow;
                    int bar = Math.Min((int)bars, ScoreTemplates.BarsPerRow - 1);
                    int left = BarLine(bar), right = BarLine(bar + 1);
                    int padding = 3 * radius + 2; // Allow room for the accidental to the left of the head.
                    x = left + padding + Pixels((bars - bar) * (right - left - 2 * padding));
                }
                else x = Margin + radius * 3 + Pixels(position * (span - radius * 6));
                var y=bottom-Pixels((Diatonic(note.Midi)-Diatonic(64))*gap/2m);
                DrawStaffNote(ass,note,y,x,bottom,gap,radius);
            }
            var words=string.Join("  ",recipe.Lyrics.Where(c=>c.Start>=start && c.Start<start+rowSeconds).Select(c=>c.Text));
            if(words.Length>0)Text(words,Margin,bottom+Pixels(height*.35m),Pixels(Style.Height*.026m));
        }
        void Text(string text,int x,int y,int size)
        {
            text=string.Concat(text.Select(c=>char.IsControl(c)?' ':c)).Replace('\\','＼').Replace('{','｛').Replace('}','｝');
            var fitted=Math.Max(1,Math.Min(size,span/Math.Max(1,text.EnumerateRunes().Count())));
            Line(ass,3,0,End,$"\\an7{At(x,y)}\\fs{fitted}\\1c{AssColor(Style.LyricsColor)}",text);
        }
    }

    private void DrawTrebleClef(StringBuilder ass, int x, int gLine, int gap)
    {
        // Outline in tenths of a staff space; the spiral is centred on the G4 line.
        const string outline = "m 14 36 b 8 32 13 22 19 25 b 27 29 23 40 15 42 " +
            "b 3 45 -2 34 2 25 b 5 18 14 10 16 1 b 17 -3 14 -4 12 0 " +
            "b 7 8 13 28 16 46 b 18 59 7 62 5 54 b 4 49 11 48 12 53 " +
            "b 13 57 8 58 8 55 b 11 60 16 55 14 46 b 10 24 5 8 11 -1 " +
            "b 17 -12 21 -4 19 3 b 18 14 8 20 5 27 b 1 36 8 42 15 39 " +
            "b 22 36 23 29 18 28 b 14 26 11 31 14 36";
        var scale = gap * 10;
        var tags = FormattableString.Invariant($"\\an7{At(x, gLine - Pixels(3.4m * gap))}\\fscx{scale}\\fscy{scale}\\1c{AssColor(Style.Notes)}\\p1");
        Line(ass, 1, 0, End, tags, outline);
    }

    private void RenderGuide(StringBuilder ass)
    {
        var right = Style.Width - Margin;
        var top = Pixels(Style.Height * .16m);
        var bottom = Pixels(Style.Height * .65m);
        if (Staff)
        {
            for (var i = 0; i < 5; i++)
                Draw(ass, 0, 0, End, At(Margin, BottomLine - i * Gap), Style.Grid, Rectangle(right - Margin, 2));
        }
        else
        {
            for (var i = 0; i <= 6; i++)
                Draw(ass, 0, 0, End, At(Margin, top + (bottom - top) * i / 6), Style.Grid, Rectangle(right - Margin, 1));
        }
        if (recipe.Bpm is { } bpm)
        {
            var beat = 60m / bpm;
            var step = Staff ? beat * recipe.BeatsPerBar : beat;
            for (var grid = 0m; grid < recipe.AudioSeconds; grid += step)
                Move(ass, 0, grid, Staff ? BottomLine - 4 * Gap : top, 2,
                    Style.Grid, Rectangle(2, Staff ? 4 * Gap : bottom - top));
        }
        foreach (var note in recipe.Notes)
        {
            var y = PitchY(note.Midi);
            if (Staff) DrawStaffNote(ass, note, y);
            else
            {
                var length = Math.Max(2, Pixels(note.Duration * Speed));
                Move(ass, 1, note.Start, y - NoteRadius, length, Style.Notes, Rectangle(length, NoteRadius * 2));
            }
        }
        Draw(ass, 2, 0, End, At(Head - 2, top), Style.Playhead!, Rectangle(4, bottom - top));
    }

    private void DrawStaffNote(StringBuilder ass, KaraokeNote note, int y, int? sheetX=null, int? sheetBottom=null, int? sheetGap=null, int? sheetRadius=null)
    {
        var r = sheetRadius ?? NoteRadius;
        var halfHeight=Style.ScoreDesign?.Notehead=="round" ? Math.Max(r+1,Pixels(r*1.35m)) : r;
        var head = FormattableString.Invariant(
            $"m {-r} 0 b {-r} {-halfHeight} {r} {-halfHeight} {r} 0 b {r} {halfHeight} {-r} {halfHeight} {-r} 0");
        var beats=Style.ScoreDesign!=null && recipe.Bpm is decimal bpm ? note.Duration*bpm/60m : 1m;
        if(beats>=2m)
        {
            var h=Math.Max(1,r/2);
            head+=FormattableString.Invariant($" m {-h} 0 b {-h} {h} {h} {h} {h} 0 b {h} {-h} {-h} {-h} {-h} 0");
        }
        Glyph(1,y,r*2,Style.Notes,head);
        if(beats<4m)Glyph(1, y - r * 3, r, Style.Notes,
            FormattableString.Invariant($"m {r - 2} 0 l {r} 0 {r} {r * 3} {r - 2} {r * 3}"));
        if(beats<=.5m)Glyph(1,y-r*3,r*2,Style.Notes,FormattableString.Invariant($"m {r} 0 l {2*r} {r} {2*r} {2*r} {r} {r}"));
        var bottom=sheetBottom??BottomLine;var gap=sheetGap??Gap;
        var topLine = bottom - 4 * gap;
        for (var ledger = bottom + gap; ledger <= y + 1; ledger += gap)
            Ledger(ledger);
        for (var ledger = topLine - gap; ledger >= y - 1; ledger -= gap)
            Ledger(ledger);
        if (note.Midi % 12 is 1 or 3 or 6 or 8 or 10)
            Glyph(1, y, r * 3, Style.Notes, FormattableString.Invariant(
                $"m {-3*r} -2 l {-r-2} -2 {-r-2} 0 {-3*r} 0 m {-3*r} 3 l {-r-2} 3 {-r-2} 5 {-3*r} 5 m {-2*r-2} -7 l {-2*r} -7 {-2*r} 8 {-2*r-2} 8 m {-2*r+3} -7 l {-2*r+5} -7 {-2*r+5} 8 {-2*r+3} 8"));

        void Glyph(int layer,int atY,int width,string color,string drawing)
        {
            if(sheetX is int x)Draw(ass,layer,0,End,At(x,atY),color,drawing);
            else Move(ass,layer,note.Start,atY,width,color,drawing);
        }
        void Ledger(int line) => Glyph(0, line, r * 2, Style.Grid,
            FormattableString.Invariant($"m {-2*r} 0 l {2*r} 0 {2*r} 2 {-2*r} 2"));
    }

    private void RenderLyrics(StringBuilder ass)
    {
        var boundaries = recipe.Lyrics.SelectMany(cue => new[]
        {
            Boundary(cue.Start - Style.LeadMs / 1000m), Boundary(cue.Start),
            Boundary(cue.End), Boundary(cue.End + Style.HoldMs / 1000m)
        }).Append(0).Append(recipe.Frames).Distinct().Order().ToArray();
        for (var i = 0; i < boundaries.Length - 1; i++)
        {
            var start = FrameClock(boundaries[i]);
            var end = FrameClock(boundaries[i + 1]);
            foreach (var line in LyricsAt(boundaries[i] / (decimal)Style.Fps))
            {
                var text = line.Text.Replace('\n', '　').Replace('\\', '＼').Replace('{', '｛').Replace('}', '｝');
                var normal = Style.Height * Style.FontSize * (line.Row == 0 ? 1m : .74m);
                var size = Math.Max(5, Pixels(Math.Min(normal, (Style.Width - 2 * Margin) / (decimal)text.EnumerateRunes().Count())));
                var y = Pixels(Style.Height * (Style.LyricsTop + line.Row * Style.FontSize * 1.55m));
                var outline=Style.ScoreDesign==null ? Math.Max(1, Pixels(normal / 24)) : 0;
                var tags = FormattableString.Invariant(
                    $"\\an8\\pos({Style.Width / 2},{y})\\fs{size}\\1c{AssColor(line.Color)}\\bord{outline}\\u{(line.Underline ? 1 : 0)}");
                Line(ass, 3, start, end, tags, text);
            }
        }
    }

    private void Move(StringBuilder ass, int layer, decimal onset, int y, int span, string color, string shape)
    {
        var enters = onset - (Style.Width + span - Head) / Speed;
        var leaves = onset + (Head + span) / Speed;
        var first = Legacy ? Math.Max(0, (int)Math.Floor(enters * 100)) : FrameClock(Boundary(enters));
        var last = Legacy ? Math.Min(End, (int)Math.Ceiling(leaves * 100)) : FrameClock(Boundary(leaves));
        if (last <= first) return;
        var from = X(onset, first / 100m);
        var to = X(onset, last / 100m);
        var position = $"\\move({Number(from)},{y},{Number(to)},{y})\\clip({Margin},0,{Style.Width - Margin},{Style.Height})";
        Draw(ass, layer, first, last, position, color, shape);
    }

    private static string At(int x, int y) => FormattableString.Invariant($"\\pos({x},{y})");
    private static string Rectangle(int w, int h) => FormattableString.Invariant($"m 0 0 l {w} 0 {w} {h} 0 {h}");
    private static void Draw(StringBuilder ass, int layer, int start, int end, string at, string color, string shape) =>
        Line(ass, layer, start, end, $"\\an7{at}\\1c{AssColor(color)}\\p1", shape);

    private static void Line(StringBuilder ass, int layer, int start, int end, string tags, string text)
    {
        if (start < end)
            ass.Append(CultureInfo.InvariantCulture, $"Dialogue: {layer},{Clock(start)},{Clock(end)},Base,,0,0,0,,{{{tags}}}{text}\n");
    }
}
