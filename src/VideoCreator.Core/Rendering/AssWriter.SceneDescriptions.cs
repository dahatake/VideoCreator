using System.Globalization;
using System.Text;
using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Selection;

namespace VideoCreator.Rendering;

/// <summary>The scene-description strip's height and the rectangle the picture is shrunk into (all in pixels of the frame asked for).</summary>
public sealed record SceneStripArea(int StripHeight, int ContentX, int ContentY, int ContentWidth, int ContentHeight);

public static partial class AssWriter
{
    /// <summary>Strip height: the ticker's 6.5 % of the canvas height (≈ 70 px at 1080), so it ends above every top telop (headline ≥ 104 px at 1080).</summary>
    public static int SceneDescriptionHeight(Canvas canvas) => TickerHeightFor(canvas.Height);

    /// <summary>Navy strip / reserved area (RGB) and its cyan rule; ASS colours are the same values in BGR.</summary>
    public const string SceneNavyRgb = "101C3C";
    const string SceneNavy = "&H3C1C10&", SceneCyan = "&HF5DF4A&", ScenePink = "&H7D28E6&";

    /// <summary>
    /// FFmpeg filters that shrink the composed picture into the area under the strip (keeping its aspect, centred, navy pillars), so the strip
    /// never hides content or a PiP placed in a top corner. <paramref name="w"/>×<paramref name="h"/> is the composed size (half for series previews).
    /// </summary>
    public static string SceneDescriptionReserve(Canvas canvas, int w, int h)
    {
        var a = SceneDescriptionArea(canvas, w, h);
        return $"scale={a.ContentWidth}:{a.ContentHeight},setsar=1,pad={w}:{h}:{a.ContentX}:{a.ContentY}:color=0x{SceneNavyRgb},";
    }

    /// <summary>Where the strip ends and the shrunk picture goes on a <paramref name="w"/>×<paramref name="h"/> frame (defaults to the canvas); the layout preview uses the same numbers.</summary>
    public static SceneStripArea SceneDescriptionArea(Canvas canvas, int? w = null, int? h = null)
    {
        int fw = w ?? canvas.Width, fh = h ?? canvas.Height;
        int band = (int)Math.Ceiling(SceneDescriptionHeight(canvas) * (double)fh / canvas.Height / 2) * 2;
        int ch = (fh - band) & ~1, cw = (int)Math.Round(fw * (double)ch / fh) & ~1;
        return new SceneStripArea(SceneDescriptionHeight(canvas), ((fw - cw) / 2) & ~1, band, cw, ch);
    }

    static string AddSceneDescriptions(string ass, EditPlan plan)
    {
        if (plan.SceneDescriptions is not { Count: > 0 } chapters) return ass;
        int w = plan.Canvas.Width, h = SceneDescriptionHeight(plan.Canvas);
        int padding = (int)Math.Round(w * 0.05), font = (int)Math.Round(h * 0.5), rule = Math.Max(2, (int)Math.Round(h * 0.05));
        int pillH = (int)Math.Round(h * 0.62), pillFont = (int)Math.Round(h * 0.4), pillTop = (h - rule - pillH) / 2;
        int mid = (h - rule) / 2;
        // the program name sits at the right end (cyan, slightly smaller), and the title stops short of it
        string? program = null; int programPx = 0, programW = 0;
        if (!string.IsNullOrWhiteSpace(plan.ProgramName))
        {
            program = TickerFit(plan.ProgramName.Trim(), (int)Math.Round(h * 0.42), (int)(w * 0.35), plan.Language, out programPx, minFontPx: 1);
            programW = (int)Math.Ceiling(JapaneseText.DisplayWidth(program) * programPx * GlyphRatio) + font / 2;
        }
        var events = new StringBuilder();
        void Event(int layer, double s, double e, string tags, string text) =>
            events.AppendLine($@"Dialogue: {layer},{Time(s)},{Time(e)},SceneDescription,,0,0,0,,{{{tags}}}{text}");
        void Text(double start, double end, int? number, string text)
        {
            if (end <= start) return;
            int x = padding;
            if (number is { } n)
            {
                string label = n.ToString("00", CultureInfo.InvariantCulture);
                int r = pillH / 2, len = (int)Math.Round(label.Length * pillFont * 0.62) + 2 * r;
                double k = r * 0.55228475;
                string pill = FormattableString.Invariant(
                    $"m {r} 0 l {len - r} 0 b {len - r + k:0.##} 0 {len} {r - k:0.##} {len} {r} b {len} {r + k:0.##} {len - r + k:0.##} {pillH} {len - r} {pillH} l {r} {pillH} b {r - k:0.##} {pillH} 0 {r + k:0.##} 0 {r} b 0 {r - k:0.##} {r - k:0.##} 0 {r} 0");
                Event(10, start, end, $@"\an7\pos({x},{pillTop})\p1\bord0\shad0\c{ScenePink}", pill + @"{\p0}");
                Event(11, start, end, $@"\an5\pos({x + len / 2},{mid})\fs{pillFont}", label);
                x += len + font / 2;
            }
            var fitted = TickerFit(JapaneseText.KinsokuSafe(text), font, w - padding - x - programW, plan.Language, out int px, minFontPx: 1);
            Event(11, start, end, $@"\an4\pos({x},{mid})\fs{px}", Escape(fitted));
        }
        Event(9, 0, plan.TotalDuration, $@"\an7\pos(0,0)\p1\bord0\shad0\c{SceneNavy}", $"m 0 0 l {w} 0 {w} {h} 0 {h}{{\\p0}}");
        Event(10, 0, plan.TotalDuration, $@"\an7\pos(0,0)\p1\bord0\shad0\c{SceneCyan}", $"m 0 {h - rule} l {w} {h - rule} {w} {h} 0 {h}{{\\p0}}");
        if (program != null)
            Event(11, 0, plan.TotalDuration, $@"\an6\pos({w - padding},{mid})\fs{programPx}\c{SceneCyan}", Escape(program));
        var ins = InsertMap.Active(plan);
        for (int i = 0; i < chapters.Count; i++)
        {
            double end = i + 1 < chapters.Count ? chapters[i + 1].Start : plan.Duration;
            foreach (var (s, e) in InsertMap.Span(ins, chapters[i].Start, end))
                Text(s, e, i + 1, chapters[i].Title);
        }
        foreach (var (insert, start, end) in InsertMap.InsertSpans(ins))
        {
            if (insert.Kind is "opening" or "closing")
            {
                Text(start, end, null, insert.Kind == "opening"
                    ? VideoLanguages.Text(plan.Language, "オープニング", "Opening", "片头", "오프닝")
                    : VideoLanguages.Text(plan.Language, "クロージング", "Closing", "片尾", "클로징"));
                continue;
            }
            int index = Math.Max(0, chapters.FindLastIndex(c => c.Start <= insert.At));
            Text(start, end, index + 1, chapters[index].Title);
        }
        int at = ass.IndexOf("\n[Events]", StringComparison.Ordinal);
        if (at < 0) throw new InvalidOperationException("ASS events section is missing.");
        string style = $"Style: SceneDescription,{FontName},{font},&H00FFFFFF,&H0000FFFF,&H00000000,&H00000000,-1,0,0,0,100,100,0,0,1,0,0,4,0,0,0,1";
        return ass[..at].TrimEnd('\r', '\n') + "\n" + style + "\n" + ass[at..].TrimEnd('\r', '\n') + "\n" + events;
    }
}
