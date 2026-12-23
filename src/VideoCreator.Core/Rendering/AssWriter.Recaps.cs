using System.Globalization;
using System.Text;
using VideoCreator.Models;
using VideoCreator.Planning;

namespace VideoCreator.Rendering;

/// <summary>
/// Chapter recap board (「ここまでのまとめ」): drawn over the recap insert (a blurred, tinted freeze of the chapter's last frame, see Renderer).
/// A ribbon pops in, the chapter title follows, the points come in one after another as a small diagram (flow / list / cause / compare),
/// the one-sentence summary slides up last, and a little confetti marks the start. Only text from <see cref="ChapterRecap"/> and the insert's summary is shown.
/// </summary>
public static partial class AssWriter
{
    const string RecapInk = "&H3A2A1E&", RecapGold = "&H2ED2FF&", RecapPaper = "&HFFFFFF&", RecapShade = "&H1A0F12&";
    static readonly string[] RecapPalette = ["&HB6C42E&", "&H3C8CFF&", "&H8A5CFF&", "&HE0A040&"];

    static string RecapLabel(string language) => VideoLanguages.Text(language, "ここまでのまとめ", "Quick recap", "本章小结", "여기까지 정리");
    static string RecapSo(string language) => VideoLanguages.Text(language, "だから", "so", "所以", "그래서");

    static string AddRecaps(string ass, EditPlan plan)
    {
        var spans = InsertMap.InsertSpans(InsertMap.Active(plan)).Where(x => x.Insert.Kind == "recap" && x.Insert.Recap is { Points.Count: > 0 }).ToList();
        if (spans.Count == 0) return ass;
        int w = plan.Canvas.Width, h = plan.Canvas.Height, u = Math.Min(w, h);
        bool wide = plan.Canvas.IsLandscape;
        var ev = new StringBuilder();
        string lang = plan.Language;
        string N(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
        void Event(int layer, double s, double e, string tags, string text)
        {
            if (e - s > 0.02) ev.AppendLine($@"Dialogue: {layer},{Time(s)},{Time(e)},Recap,,0,0,0,,{{{tags}}}{text}");
        }
        string Pop(int ms) => $@"\fscx0\fscy0\t(0,{ms},\fscx112\fscy112)\t({ms},{ms + 110},\fscx100\fscy100)";
        string Circle(int r)
        {
            double k = r * 0.55228475;
            return FormattableString.Invariant(
                $"m {r} 0 b {r + k:0.##} 0 {2 * r} {r - k:0.##} {2 * r} {r} b {2 * r} {r + k:0.##} {r + k:0.##} {2 * r} {r} {2 * r} b {r - k:0.##} {2 * r} 0 {r + k:0.##} 0 {r} b 0 {r - k:0.##} {r - k:0.##} 0 {r} 0") + @"{\p0}";
        }
        string Star(int r)
        {
            var pts = Enumerable.Range(0, 10).Select(i =>
            {
                double a = -Math.PI / 2 + i * Math.PI / 5, rr = i % 2 == 0 ? r : r * 0.45;
                return (X: r + rr * Math.Cos(a), Y: r + rr * Math.Sin(a));
            }).ToList();
            return "m " + N(pts[0].X) + " " + N(pts[0].Y) + " l " + string.Join(" ", pts.Skip(1).Select(p => N(p.X) + " " + N(p.Y))) + @"{\p0}";
        }
        // The widest line that fits: wrap into at most maxLines, shrinking the size down to 60 %.
        (string Text, int Size) Fit(string text, int maxW, int maxLines, int px)
        {
            text = JapaneseText.KinsokuSafe(text);
            for (int size = px; ; size--)
            {
                double perLine = maxW / (double)size;
                var lines = JapaneseText.DisplayWidth(text) <= perLine ? [text] : CaptionText.WrapLines(text, perLine, maxLines, lang, plan.ProperNouns);
                if (lines.Max(JapaneseText.DisplayWidth) <= perLine || size <= px * 0.6)
                    return (string.Join(@"\N", lines.Select(Escape)), size);
            }
        }

        foreach (var (insert, s, e) in spans)
        {
            var recap = insert.Recap!;
            double d = e - s;
            const int fadeOut = 350;
            string Out(int fadeIn = 0) => $@"\fad({fadeIn},{fadeOut})";
            int seed = insert.Id.Aggregate(17, (a, c) => a * 31 + c);
            var rng = new Random(seed);

            // ribbon + title
            int ribbonPx = (int)Math.Round(u * 0.052), ribbonH = (int)Math.Round(ribbonPx * 1.7);
            string label = RecapLabel(lang);
            int ribbonW = (int)Math.Ceiling(JapaneseText.DisplayWidth(label) * ribbonPx) + ribbonH * 2;
            int ribbonY = (int)Math.Round(h * (wide ? 0.11 : 0.12));
            Event(30, s, e, $@"\an5\pos({w / 2 + 6},{ribbonY + 8})\p1\bord0\shad0\c{RecapShade}\1a&H70&{Out()}{Pop(240)}", RoundedSceneCard(ribbonW, ribbonH, ribbonH / 2));
            Event(31, s, e, $@"\an5\pos({w / 2},{ribbonY})\p1\bord0\shad0\c{RecapGold}{Out()}{Pop(240)}", RoundedSceneCard(ribbonW, ribbonH, ribbonH / 2));
            Event(32, s, e, $@"\an5\pos({w / 2},{ribbonY})\bord0\shad0\c{RecapInk}\fs{ribbonPx}{Out()}{Pop(240)}", Escape(label));
            for (int k = 0; k < 2; k++)
            {
                int r = (int)Math.Round(u * 0.022), sx = w / 2 + (k == 0 ? -1 : 1) * (ribbonW / 2 + r * 2), sy = ribbonY - ribbonH / 3;
                Event(32, s + 0.25, e, $@"\an5\pos({sx},{sy})\p1\bord0\shad0\c{RecapGold}{Out(120)}\t(0,300,\frz{(k == 0 ? -25 : 25)})\t(300,700,\fscx140\fscy140)\t(700,1100,\fscx100\fscy100)", Star(r));
            }
            int titlePx = (int)Math.Round(u * 0.046);
            var title = Fit(recap.Title, (int)(w * 0.86), 1, titlePx);
            int titleY = ribbonY + ribbonH / 2 + (int)Math.Round(title.Size * 1.05);
            Event(32, s + 0.3, e, $@"\an5\move({w / 2},{titleY + title.Size / 2},{w / 2},{titleY},0,250)\bord{Math.Max(3, title.Size / 10)}\3c{RecapShade}\shad0\c{RecapPaper}\fs{title.Size}{Out(200)}", title.Text);

            // summary bar (bottom), comes last
            int sumPx = (int)Math.Round(u * 0.042), margin = (int)Math.Round(u * 0.05);
            int barW = w - 2 * margin, accent = Math.Max(10, sumPx / 3);
            var summary = Fit(insert.Text, barW - accent - 2 * sumPx, 2, sumPx);
            int sumLines = summary.Text.Split(@"\N").Length;
            int barH = (int)Math.Round(summary.Size * (1.35 * sumLines + 0.9));
            int barY = h - margin - barH / 2 - (wide ? 0 : (int)Math.Round(h * 0.06));
            int n = recap.Points.Count;
            double step = Math.Min(0.8, Math.Max(0.35, (d * 0.55 - 1.0) / Math.Max(1, n)));
            double tSum = Math.Min(d - 2.5, 1.0 + n * step + 0.4);
            string Slide(int y) => $@"\move({w / 2},{y + barH / 2},{w / 2},{y},0,280)";
            Event(30, s + tSum, e, $@"\an5{Slide(barY)}\p1\bord0\shad0\c{RecapPaper}{Out(200)}", RoundedSceneCard(barW, barH, barH / 4));
            Event(31, s + tSum, e, $@"\an4\move({margin},{barY + barH / 2},{margin},{barY},0,280)\p1\bord0\shad0\c{RecapPalette[2]}{Out(200)}", RoundedSceneCard(accent, barH, accent / 2));
            Event(32, s + tSum, e, $@"\an5\move({w / 2 + accent / 2},{barY + barH / 2},{w / 2 + accent / 2},{barY},0,280)\bord0\shad0\c{RecapInk}\fs{summary.Size}{Out(200)}", summary.Text);

            // the board between the title and the summary
            int top = titleY + title.Size + (int)Math.Round(u * 0.03), bottom = barY - barH / 2 - (int)Math.Round(u * 0.035);
            int left = margin, right = w - margin, boardH = bottom - top, boardW = right - left;
            int pointPx = (int)Math.Round(u * 0.04), badge = (int)Math.Round(u * 0.026);
            void Box(int i, double at, int cx, int cy, int bw, int bh, string text)
            {
                string color = RecapPalette[i % RecapPalette.Length];
                int bord = Math.Max(5, u / 160), r = Math.Min(bh, bw) / 6;
                string pop = Pop(220);
                Event(30, s + at, e, $@"\an5\pos({cx + 8},{cy + 10})\p1\bord0\shad0\c{RecapShade}\1a&H78&{Out()}{pop}", RoundedSceneCard(bw, bh, r));
                Event(31, s + at, e, $@"\an5\pos({cx},{cy})\p1\bord0\shad0\c{color}{Out()}{pop}", RoundedSceneCard(bw, bh, r));
                Event(32, s + at, e, $@"\an5\pos({cx},{cy})\p1\bord0\shad0\c{RecapPaper}{Out()}{pop}", RoundedSceneCard(bw - 2 * bord, bh - 2 * bord, Math.Max(2, r - bord)));
                var fit = Fit(text, bw - 2 * bord - pointPx, 3, pointPx);
                Event(33, s + at + 0.12, e, $@"\an5\pos({cx},{cy + badge / 3})\bord0\shad0\c{RecapInk}\fs{fit.Size}{Out(150)}", fit.Text);
                int bx = cx - bw / 2 + badge / 2, by = cy - bh / 2 + badge / 2;
                Event(34, s + at + 0.1, e, $@"\an5\pos({bx},{by})\p1\bord{Math.Max(3, bord / 2)}\3c{RecapPaper}\shad0\c{color}{Out()}{Pop(200)}", Circle(badge));
                Event(35, s + at + 0.1, e, $@"\an5\pos({bx},{by})\bord0\shad0\c{RecapPaper}\fs{(int)Math.Round(badge * 1.25)}{Out()}{Pop(200)}", (i + 1).ToString(CultureInfo.InvariantCulture));
            }
            void Arrow(double at, int cx, int cy, bool down, int size, string color, string? word)
            {
                int a = size, b = size * 3 / 5, t = Math.Max(6, size / 4);
                string shape = down
                    ? $"m {b - t / 2} 0 l {b + t / 2} 0 {b + t / 2} {a / 2} {2 * b} {a / 2} {b} {a} 0 {a / 2} {b - t / 2} {a / 2}"
                    : $"m 0 {b - t / 2} l {a / 2} {b - t / 2} {a / 2} 0 {a} {b} {a / 2} {2 * b} {a / 2} {b + t / 2} 0 {b + t / 2}";
                string move = down ? $@"\move({cx},{cy - size / 3},{cx},{cy},0,220)" : $@"\move({cx - size / 3},{cy},{cx},{cy},0,220)";
                Event(31, s + at, e, $@"\an5{move}\p1\bord{Math.Max(2, size / 14)}\3c{RecapShade}\shad0\c{color}{Out(120)}", shape + @"{\p0}");
                if (word is null) return;
                int wp = Math.Max(14, size * 2 / 5);
                int wx = down ? cx + size : cx, wy = down ? cy : cy - size;
                Event(32, s + at, e, $@"\an5\pos({wx},{wy})\bord{Math.Max(2, wp / 8)}\3c{RecapShade}\shad0\c{RecapPaper}\fs{wp}{Out(150)}", Escape(word));
            }

            double T(int i) => 1.0 + i * step;
            var texts = recap.Points.Select(p => p.Text).ToList();
            switch (recap.Layout)
            {
                case "list":
                {
                    int gap = (int)Math.Round(u * 0.025), bw = (int)(boardW * (wide ? 0.72 : 0.96));
                    int bh = Math.Min((boardH - (n - 1) * gap) / n, (int)Math.Round(pointPx * 3.4));
                    int y0 = top + (boardH - (n * bh + (n - 1) * gap)) / 2 + bh / 2;
                    for (int i = 0; i < n; i++) Box(i, T(i), w / 2, y0 + i * (bh + gap), bw, bh, texts[i]);
                    break;
                }
                case "compare" when n == 2:
                {
                    int vs = (int)Math.Round(u * 0.055);
                    if (wide)
                    {
                        int bw = (boardW - vs * 3) / 2, bh = Math.Min(boardH, (int)Math.Round(pointPx * 5.5)), cy = top + boardH / 2;
                        Box(0, T(0), left + bw / 2, cy, bw, bh, texts[0]);
                        Box(1, T(1), right - bw / 2, cy, bw, bh, texts[1]);
                        VsMark(T(1) - 0.2, w / 2, cy, vs);
                    }
                    else
                    {
                        int bh = Math.Min((boardH - vs * 3) / 2, pointPx * 5), bw = boardW;
                        int cy = top + boardH / 2;
                        Box(0, T(0), w / 2, cy - vs * 3 / 2 - bh / 2, bw, bh, texts[0]);
                        Box(1, T(1), w / 2, cy + vs * 3 / 2 + bh / 2, bw, bh, texts[1]);
                        VsMark(T(1) - 0.2, w / 2, cy, vs);
                    }
                    break;
                }
                default:
                {
                    // flow and cause: a chain of boxes joined by arrows (cause labels each arrow 「だから」)
                    bool cause = recap.Layout == "cause";
                    int arrow = (int)Math.Round(u * 0.06);
                    string arrowColor = cause ? RecapPalette[2] : RecapGold;
                    string? word = cause ? RecapSo(lang) : null;
                    if (wide)
                    {
                        int gap = arrow + (int)Math.Round(u * 0.03), bw = (boardW - (n - 1) * gap) / n;
                        int bh = Math.Min(boardH, (int)Math.Round(pointPx * 5.2)), cy = top + boardH / 2;
                        for (int i = 0; i < n; i++)
                        {
                            int cx = left + bw / 2 + i * (bw + gap);
                            if (i > 0) Arrow(T(i) - 0.22, cx - bw / 2 - gap / 2, cy, false, arrow, arrowColor, word);
                            Box(i, T(i), cx, cy, bw, bh, texts[i]);
                        }
                    }
                    else
                    {
                        int gap = arrow + (int)Math.Round(u * 0.02), bh = Math.Min((boardH - (n - 1) * gap) / n, (int)Math.Round(pointPx * 3.6));
                        int y0 = top + (boardH - (n * bh + (n - 1) * gap)) / 2 + bh / 2;
                        for (int i = 0; i < n; i++)
                        {
                            int cy = y0 + i * (bh + gap);
                            if (i > 0) Arrow(T(i) - 0.22, w / 2, cy - bh / 2 - gap / 2, true, arrow, arrowColor, word);
                            Box(i, T(i), w / 2, cy, boardW, bh, texts[i]);
                        }
                    }
                    break;
                }
            }
            void VsMark(double at, int cx, int cy, int r)
            {
                Event(34, s + at, e, $@"\an5\pos({cx},{cy})\p1\bord{Math.Max(3, r / 8)}\3c{RecapPaper}\shad0\c{RecapPalette[2]}{Out()}{Pop(220)}\t(330,900,\frz-8)", Circle(r));
                Event(35, s + at, e, $@"\an5\pos({cx},{cy})\bord0\shad0\c{RecapPaper}\fs{r}{Out()}{Pop(220)}", "VS");
            }

            // confetti: a short burst from the top while the ribbon pops in
            int pieces = wide ? 18 : 14, size = Math.Max(8, u / 70);
            for (int i = 0; i < pieces; i++)
            {
                int x0 = rng.Next(w / 10, w * 9 / 10), x1 = x0 + rng.Next(-u / 8, u / 8), y1 = (int)(h * (0.35 + rng.NextDouble() * 0.35));
                double t0 = rng.NextDouble() * 0.6, life = 1.6 + rng.NextDouble() * 0.9;
                string color = i % 5 == 4 ? RecapGold : RecapPalette[i % RecapPalette.Length];
                int spin = rng.Next(180, 540) * (i % 2 == 0 ? 1 : -1);
                string piece = i % 3 == 0 ? Circle(size / 2) : $"m 0 0 l {size} 0 {size} {size * 2} 0 {size * 2}" + @"{\p0}";
                double ps = s + t0, pe = Math.Min(e, ps + life);
                Event(36, ps, pe, $@"\an5\move({x0},{-size * 2},{x1},{y1})\p1\bord0\shad0\c{color}\frz{rng.Next(0, 90)}\t(\frz{spin})\fad(0,400)", piece);
            }
        }

        int at0 = ass.IndexOf("\n[Events]", StringComparison.Ordinal);
        if (at0 < 0) throw new InvalidOperationException("ASS events section is missing.");
        string style = $"Style: Recap,{FontName},{(int)Math.Round(u * 0.04)},&H00FFFFFF,&H0000FFFF,&H00000000,&H00000000,-1,0,0,0,100,100,0,0,1,0,0,5,0,0,0,1";
        return ass[..at0].TrimEnd('\r', '\n') + "\n" + style + "\n" + ass[at0..].TrimEnd('\r', '\n') + "\n" + ev;
    }
}
