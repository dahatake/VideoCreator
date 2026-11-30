using System.Globalization;
using System.Text;
using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Presets;

namespace VideoCreator.Rendering;

/// <summary>
/// The demo template's overlays (P14): the overview before the first operation, a STEP strip, the operation frame, the fast-forward badge and the summary.
/// All of them are ASS events on the body timeline (mapped around the inserts), so they never change the picture underneath or the audio.
/// </summary>
public static partial class AssWriter
{
    const string DemoPanel = "&H201008&", DemoAccent = "&H00C0FF&", DemoCyan = "&HF5DF4A&", DemoGreen = "&H80DE4A&", DemoInk = "&H201008&";

    static string DemoLabel(string language, string ja, string en, string zh, string ko) => VideoLanguages.Text(language, ja, en, zh, ko);

    static string AddDemo(string ass, EditPlan plan, IReadOnlyDictionary<string, TelopLayout.Placement> layout)
    {
        if (plan.Demo is not { } demo) return ass;
        int w = plan.Canvas.Width, h = plan.Canvas.Height;
        int f = Math.Max(16, (int)Math.Round(Math.Min(w, h) * 0.036)), m = f;
        int top = m / 2;
        double total = plan.Duration;
        var inserts = InsertMap.Active(plan);
        var ev = new StringBuilder();
        string lang = plan.Language;
        void Event(int layer, double s, double e, string tags, string text)
        {
            foreach (var (a, b) in inserts.Count == 0 ? [(s, e)] : InsertMap.Span(inserts, s, e))
                if (b - a > 0.02) ev.AppendLine($@"Dialogue: {layer},{Time(a)},{Time(b)},Demo,,0,0,0,,{{{tags}}}{text}");
        }
        string Rect(int x0, int y0, int x1, int y1) => $"m {x0} {y0} l {x1} {y0} {x1} {y1} {x0} {y1}";
        int TextWidth(string text, int px) => (int)Math.Ceiling(JapaneseText.DisplayWidth(text) * px * GlyphRatio);
        string Number(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
        int stepCount = demo.Steps.Count;

        // operation frame
        int bord = Math.Max(3, (int)Math.Round(Math.Min(w, h) * 0.005));
        foreach (var fr in demo.Frames.Where(x => x.End - x.Start > 0.05))
            Event(3, fr.Start, fr.End, $@"\an7\pos({fr.X},{fr.Y})\p1\1a&HFF&\3c{DemoAccent}\bord{bord}\shad0\fad(150,150)", $@"m 0 0 l {fr.W} 0 {fr.W} {fr.H} 0 {fr.H}{{\p0}}");

        // STEP strip (top left) while the overview and the summary are not covering the picture
        double from = demo.OverviewEnd, to = Math.Min(demo.SummaryStart, total);
        foreach (var st in demo.Steps)
        {
            double s = Math.Max(st.Start, from), e = Math.Min(st.End, to);
            if (e - s < 0.5) continue;
            string label = $"STEP {st.Number}/{stepCount}";
            int lw = TextWidth(label, f) + f, ph = (int)Math.Round(f * 1.5), x = m;
            string title = JapaneseText.KinsokuSafe(st.Title);
            int maxW = (int)(w * 0.58) - lw - f;
            string shown = title.Length == 0 ? "" : TickerFit(title, f, Math.Max(f * 4, maxW), lang, out _, minFontPx: 1);
            int tw = shown.Length == 0 ? 0 : TextWidth(shown, f) + f;
            string move = $@"\move({x - f},{top},{x},{top},0,250)\fad(200,200)";
            Event(7, s, e, $@"\an7{move}\p1\bord0\shad0\c{DemoAccent}", Rect(0, 0, lw, ph) + @"{\p0}");
            Event(8, s, e, $@"\an4\move({x - f + f / 2},{top + ph / 2},{x + f / 2},{top + ph / 2},0,250)\fad(200,200)\c{DemoInk}\fs{f}", Escape(label));
            if (shown.Length == 0) continue;
            Event(7, s, e, $@"\an7\move({x + lw - f},{top},{x + lw},{top},0,250)\fad(200,200)\p1\bord0\shad0\c{DemoPanel}\1a&H30&", Rect(0, 0, tw, ph) + @"{\p0}");
            Event(8, s, e, $@"\an4\move({x + lw - f + f / 2},{top + ph / 2},{x + lw + f / 2},{top + ph / 2},0,250)\fad(200,200)\c&HFFFFFF&\fs{f}", Escape(shown));
        }

        // fast-forward badge (top right): two triangles, the label and the factor
        string fastWord = DemoLabel(lang, "早送り", "Fast-forward", "快进", "빨리 감기");
        foreach (var ff in demo.Fast.Where(x => x.End - x.Start > 0.3))
        {
            string text = $"{fastWord} ×{Number(ff.Factor)}";
            int tri = (int)Math.Round(f * 0.8), tw = TextWidth(text, f), ph = (int)Math.Round(f * 1.5);
            int bw = tri * 2 + f / 2 + tw + f * 2, x = w - m - bw;
            Event(7, ff.Start, ff.End, $@"\an7\pos({x},{top})\fad(120,120)\p1\bord0\shad0\c{DemoPanel}\1a&H30&", Rect(0, 0, bw, ph) + @"{\p0}");
            for (int k = 0; k < 2; k++)
                Event(8, ff.Start, ff.End, $@"\an7\pos({x + f + k * (tri + f / 4)},{top + (ph - tri) / 2})\fad(120,120)\p1\bord0\shad0\c{DemoAccent}", $@"m 0 0 l {tri} {tri / 2} 0 {tri}{{\p0}}");
            Event(8, ff.Start, ff.End, $@"\an4\pos({x + f + 2 * tri + f / 2},{top + ph / 2})\fad(120,120)\c&HFFFFFF&\fs{f}", Escape(text));
        }

        // overview and summary panels: below the strip, above the captions
        double CaptionTop(double s, double e) => plan.Telops.Where(t => t.Enabled && t.Type == TelopType.Caption && t.End > s && t.Start < e)
            .Select(t => layout.TryGetValue(t.Id, out var pl) ? pl.Bounds?.Top ?? h : h).DefaultIfEmpty(h).Min();
        void Panel(double s, double e, string heading, string sub, Func<DemoStep, string> text, string markColor)
        {
            if (e - s < 1.2 || stepCount == 0) return;
            int areaTop = top + (int)Math.Round(f * 1.5) + m, bottom = (int)Math.Min(h * 0.8, CaptionTop(s, e) - h * 0.02);
            int columns = plan.Canvas.IsLandscape && stepCount > 5 ? 2 : 1, rows = (stepCount + columns - 1) / columns;
            int fs = f;
            int RowH(int px) => (int)Math.Round(px * 1.55);
            int Need(int px) => (int)Math.Round(px * 2.9) + rows * RowH(px);
            while (fs > 16 && Need(fs) > bottom - areaTop) fs--;
            if (Need(fs) > bottom - areaTop) return;
            int pw = (int)Math.Round(w * (columns == 2 ? 0.86 : 0.7)), px0 = (w - pw) / 2, ph = Need(fs), py0 = areaTop;
            Event(5, s, e, $@"\an7\pos({px0},{py0})\fad(250,250)\p1\bord0\shad0\c{DemoPanel}\1a&H26&", Rect(0, 0, pw, ph) + @"{\p0}");
            Event(6, s, e, $@"\an7\pos({px0},{py0})\fad(250,250)\p1\bord0\shad0\c{DemoCyan}", Rect(0, 0, pw, Math.Max(3, fs / 8)) + @"{\p0}");
            Event(7, s, e, $@"\an7\pos({px0 + fs},{py0 + fs / 2})\fad(250,250)\c{DemoAccent}\fs{fs}", Escape(heading));
            if (sub.Length > 0) Event(7, s, e, $@"\an9\pos({px0 + pw - fs},{py0 + fs / 2})\fad(250,250)\c&HD0D0D0&\fs{Math.Max(12, fs * 3 / 4)}", Escape(sub));
            int colW = (pw - fs) / columns, r = fs / 2;
            for (int i = 0; i < stepCount; i++)
            {
                var st = demo.Steps[i];
                int col = i / rows, row = i % rows;
                int x = px0 + fs + col * colW, y = py0 + (int)Math.Round(fs * 2.4) + row * RowH(fs);
                // rows come in one after another: the motion of a title graphic
                double at = s + 0.3 + 0.22 * i;
                if (at > e - 0.6) at = e - 0.6;
                double k = r * 0.55228475;
                string circle = FormattableString.Invariant(
                    $"m {r} 0 b {r + k:0.###} 0 {2 * r} {r - k:0.###} {2 * r} {r} b {2 * r} {r + k:0.###} {r + k:0.###} {2 * r} {r} {2 * r} b {r - k:0.###} {2 * r} 0 {r + k:0.###} 0 {r} b 0 {r - k:0.###} {r - k:0.###} 0 {r} 0");
                Event(7, at, e, $@"\an7\pos({x},{y})\fad(200,250)\p1\bord0\shad0\c{markColor}", circle + @"{\p0}");
                int numPx = Math.Max(10, fs * 2 / 3);
                Event(8, at, e, $@"\an5\pos({x + r},{y + r})\fad(200,250)\fs{numPx}\c{DemoInk}", st.Number.ToString(CultureInfo.InvariantCulture));
                string line = text(st);
                string shown = TickerFit(JapaneseText.KinsokuSafe(line), fs, Math.Max(fs * 4, colW - 3 * fs), lang, out int size, minFontPx: 1);
                Event(8, at, e, $@"\an4\pos({x + 2 * r + fs / 2},{y + r})\fad(200,250)\c&HFFFFFF&\fs{size}", Escape(shown));
            }
        }
        string stepWord(DemoStep st) => st.Title.Length > 0 ? st.Title : $"STEP {st.Number}";
        if (demo.OverviewEnd > 0 && plan.TodayAgenda is not { Count: > 0 })
            Panel(0, demo.OverviewEnd, string.IsNullOrWhiteSpace(demo.Title) ? DemoLabel(lang, "デモの流れ", "What we'll do", "演示流程", "데모 순서") : JapaneseText.KinsokuSafe(demo.Title),
                DemoLabel(lang, $"全 {stepCount} STEP", $"{stepCount} steps", $"共 {stepCount} 步", $"총 {stepCount} STEP"), stepWord, DemoCyan);
        if (demo.SummaryStart < total)
            Panel(demo.SummaryStart, total, DemoLabel(lang, "まとめ", "Summary", "总结", "정리"),
                demo.Fast.Count > 0 ? DemoLabel(lang, $"待ち時間 {demo.Fast.Count} か所を早送り", $"{demo.Fast.Count} waits fast-forwarded", $"快进了 {demo.Fast.Count} 处等待", $"대기 {demo.Fast.Count}곳 빨리 감기") : "", stepWord, DemoGreen);

        if (ev.Length == 0) return ass;
        int at0 = ass.IndexOf("\n[Events]", StringComparison.Ordinal);
        if (at0 < 0) throw new InvalidOperationException("ASS events section is missing.");
        string style = $"Style: Demo,{FontName},{f},&H00FFFFFF,&H0000FFFF,&H00000000,&H00000000,-1,0,0,0,100,100,0,0,1,0,0,7,0,0,0,1";
        return ass[..at0].TrimEnd('\r', '\n') + "\n" + style + "\n" + ass[at0..].TrimEnd('\r', '\n') + "\n" + ev;
    }
}
