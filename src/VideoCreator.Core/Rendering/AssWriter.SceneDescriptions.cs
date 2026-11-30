using System.Globalization;
using System.Text;
using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Selection;

namespace VideoCreator.Rendering;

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
        int band = (int)Math.Ceiling(SceneDescriptionHeight(canvas) * (double)h / canvas.Height / 2) * 2;
        int ch = (h - band) & ~1, cw = (int)Math.Round(w * (double)ch / h) & ~1;
        return $"scale={cw}:{ch},setsar=1,pad={w}:{h}:{((w - cw) / 2) & ~1}:{band}:color=0x{SceneNavyRgb},";
    }

    static string AddSceneDescriptions(string ass, EditPlan plan)
    {
        if (plan.SceneDescriptions is not { Count: > 0 } chapters) return ass;
        int w = plan.Canvas.Width, h = SceneDescriptionHeight(plan.Canvas);
        int padding = (int)Math.Round(w * 0.05), font = (int)Math.Round(h * 0.5), rule = Math.Max(2, (int)Math.Round(h * 0.05));
        int pillH = (int)Math.Round(h * 0.62), pillFont = (int)Math.Round(h * 0.4), pillTop = (h - rule - pillH) / 2;
        int mid = (h - rule) / 2;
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
            var fitted = TickerFit(JapaneseText.KinsokuSafe(text), font, w - padding - x, plan.Language, out int px, minFontPx: 1);
            Event(11, start, end, $@"\an4\pos({x},{mid})\fs{px}", Escape(fitted));
        }
        Event(9, 0, plan.TotalDuration, $@"\an7\pos(0,0)\p1\bord0\shad0\c{SceneNavy}", $"m 0 0 l {w} 0 {w} {h} 0 {h}{{\\p0}}");
        Event(10, 0, plan.TotalDuration, $@"\an7\pos(0,0)\p1\bord0\shad0\c{SceneCyan}", $"m 0 {h - rule} l {w} {h - rule} {w} {h} 0 {h}{{\\p0}}");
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
