using System.Globalization;
using System.Text;
using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Selection;

namespace VideoCreator.Rendering;

public sealed record SceneCardArea(int X, int Y, int Width, int Padding, int Radius, int TitleFont, int LabelFont)
{
    public int Height(int lines, bool hasLabel) => Padding * 2 + TitleFont * 6 / 5 * lines + (hasLabel ? LabelFont * 3 / 2 : 0);
}

public static partial class AssWriter
{
    public static SceneCardArea SceneDescriptionArea(Canvas canvas)
    {
        int w = canvas.Width, h = canvas.Height;
        int title = Math.Max(1, (int)Math.Round(Math.Min(h * 0.063, w * 0.07)));
        return new((int)Math.Round(w * (canvas.IsLandscape ? 0.044 : 0.06)), (int)Math.Round(h * 0.26),
            (int)Math.Round(w * (canvas.IsLandscape ? 0.43 : 0.75)),
            Math.Max(1, title * 2 / 5), Math.Max(1, title * 2 / 5), title, Math.Max(1, title * 3 / 5));
    }

    static string AddSceneDescriptions(string ass, EditPlan plan)
    {
        if (plan.SceneDescriptions is not { Count: > 0 } chapters) return ass;
        var card = SceneDescriptionArea(plan.Canvas);
        int width = card.Width - 2 * card.Padding;
        // The extra width margin accounts for glyphs whose advance exceeds the caption width estimate.
        int fitWidth = width * 9 / 10;
        var events = new StringBuilder();
        void Event(int layer, double s, double e, string tags, string text) =>
            events.AppendLine($@"Dialogue: {layer},{Time(s)},{Time(e)},SceneDescription,,0,0,0,,{{{tags}}}{text}");

        void Text(double start, double end, int? number, string text)
        {
            if (end <= start) return;
            string label = string.Join("  /  ", new[] { number?.ToString("00", CultureInfo.InvariantCulture), plan.ProgramName?.Trim() }
                .Where(s => !string.IsNullOrEmpty(s)));
            text = Escape(JapaneseText.KinsokuSafe(text));
            int Fit(string value, int font) => FitFontSize(value, font, 0, fitWidth, 0, language: plan.Language, marginL: 0, minFontPx: 1);
            List<string> Wrap(string value, int font) =>
                CaptionText.WrapLines(value, fitWidth / (font * GlyphRatio), 2, plan.Language, plan.ProperNouns);
            var lines = Fit(text, card.TitleFont) < card.TitleFont ? Wrap(text, card.TitleFont) : [text];
            int titlePx = lines.Min(line => Fit(line, card.TitleFont));
            int minTitle = Math.Max(1, (int)Math.Round(card.TitleFont * 0.7));
            if (titlePx < minTitle)
            {
                var shortened = TickerFit(text, card.TitleFont, fitWidth * 2, plan.Language, out _, minFontPx: 1);
                lines = Wrap(shortened, minTitle);
                titlePx = lines.Min(line => Fit(line, card.TitleFont));
                if (titlePx < minTitle)
                    lines = [TickerFit(text, card.TitleFont, fitWidth, plan.Language, out titlePx, minFontPx: 1)];
            }

            int x = card.X + card.Padding, y = card.Y + card.Padding;
            string shape = RoundedSceneCard(card.Width, card.Height(lines.Count, label.Length > 0), card.Radius);
            int shadow = Math.Max(1, card.Padding / 3);
            Event(9, start, end, $@"\an7\pos({card.X + shadow},{card.Y + shadow})\p1\c&H000000&\1a&H9A&\blur{shadow}", shape);
            Event(10, start, end, $@"\an7\pos({card.X},{card.Y})\p1\c&H242424&\1a&H48&", shape);
            if (label.Length > 0)
            {
                label = TickerFit(Escape(label), card.LabelFont, fitWidth, plan.Language, out int labelPx, minFontPx: 1);
                Event(11, start, end, $@"\an7\pos({x},{y})\fs{labelPx}", label);
                y += card.LabelFont * 3 / 2;
            }
            Event(12, start, end, $@"\an7\pos({x},{y})\fs{titlePx}\q2", string.Join(@"\N", lines));
        }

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
        string style = $"Style: SceneDescription,{FontFor(plan.Language)},{card.TitleFont},&H00FFFFFF,&H0000FFFF,&H00000000,&H00000000,-1,0,0,0,100,100,0,0,1,0,0,7,0,0,0,1";
        return ass[..at].TrimEnd('\r', '\n') + "\n" + style + "\n" + ass[at..].TrimEnd('\r', '\n') + "\n" + events;
    }

    static string RoundedSceneCard(int w, int h, int r)
    {
        double k = r * 0.55228475;
        return FormattableString.Invariant(
            $"m {r} 0 l {w - r} 0 b {w - r + k:0.##} 0 {w} {r - k:0.##} {w} {r} l {w} {h - r} b {w} {h - r + k:0.##} {w - r + k:0.##} {h} {w - r} {h} l {r} {h} b {r - k:0.##} {h} 0 {h - r + k:0.##} 0 {h - r} l 0 {r} b 0 {r - k:0.##} {r - k:0.##} 0 {r} 0") + @"{\p0}";
    }
}
