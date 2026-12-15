using System.Globalization;
using System.Text;
using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Presets;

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

    /// <summary>A chapter card is shown full size for this long, glides to a top corner, stays there a while, then goes (as on other YouTube videos).</summary>
    const double SceneLargeSec = 5, SceneGlideSec = 0.6, SceneSmallSec = 6, SceneSmallScale = 0.55;

    sealed record ScenePose(double X, double Y, double Scale);
    sealed record SceneContent(List<string> Lines, int TitlePx, string Label, int LabelPx, int Height);

    static string SceneNum(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    static string AddSceneDescriptions(string ass, EditPlan plan, Preset preset)
    {
        if (plan.SceneDescriptions is not { Count: > 0 } chapters) return ass;
        var card = SceneDescriptionArea(plan.Canvas);
        int width = card.Width - 2 * card.Padding;
        // The extra width margin accounts for glyphs whose advance exceeds the caption width estimate.
        int fitWidth = width * 9 / 10;
        var events = new StringBuilder();
        var ins = InsertMap.Active(plan);
        var insertSpans = InsertMap.InsertSpans(ins);
        var cardTextSpans = insertSpans.Where(x => HasCardText(x.Insert)).ToList();
        void Event(int layer, double s, double e, string tags, string text) =>
            events.AppendLine($@"Dialogue: {layer},{Time(s)},{Time(e)},SceneDescription,,0,0,0,,{{{tags}}}{text}");

        // Pose-aware tags: an element sits at (dx, dy) inside the card, so scaling the card moves every element too.
        string Tags(double dx, double dy, ScenePose a, ScenePose b, bool fadeIn, bool fadeOut, string extra)
        {
            string At(ScenePose q) => $"{SceneNum(q.X + dx * q.Scale)},{SceneNum(q.Y + dy * q.Scale)}";
            string Pct(ScenePose q) => SceneNum(q.Scale * 100);
            string pos = a == b ? $@"\pos({At(a)})" : $@"\move({At(a)},{At(b)})";
            string scale = a.Scale == b.Scale ? (a.Scale == 1 ? "" : $@"\fscx{Pct(a)}\fscy{Pct(a)}")
                : $@"\fscx{Pct(a)}\fscy{Pct(a)}\t(\fscx{Pct(b)}\fscy{Pct(b)})";
            string fade = fadeIn || fadeOut ? $@"\fad({(fadeIn ? 150 : 0)},{(fadeOut ? 250 : 0)})" : "";
            return $@"\an7{pos}{scale}{fade}{extra}";
        }

        SceneContent Layout(int? number, string text)
        {
            string label = string.Join("  /  ", new[] { number?.ToString("00", CultureInfo.InvariantCulture), plan.ProgramName?.Trim() }
                .Where(s => !string.IsNullOrEmpty(s)));
            text = Escape(JapaneseText.KinsokuSafe(text));
            int Fit(string value, int font) => FitFontSize(value, font, 0, fitWidth, 0, language: plan.Language, marginL: 0, minFontPx: 1);
            List<string> Wrap(string value, int font, int maxLines = 2)
            {
                double perLine = fitWidth / (font * GlyphRatio);
                var two = CaptionText.WrapLines(value, perLine, 2, plan.Language, plan.ProperNouns);
                if (maxLines < 3 || two.Max(JapaneseText.DisplayWidth) <= perLine) return two;
                if (plan.Language is "ja-JP" or "zh-CN") return JapaneseText.WrapThreeLines(value, perLine - 1, plan.ProperNouns);
                var widest = two.IndexOf(two.MaxBy(JapaneseText.DisplayWidth)!);
                return [.. two[..widest], .. CaptionText.WrapLines(two[widest], perLine, 2, plan.Language, plan.ProperNouns), .. two[(widest + 1)..]];
            }
            var lines = Fit(text, card.TitleFont) < card.TitleFont ? Wrap(text, card.TitleFont) : [text];
            int titlePx = lines.Min(line => Fit(line, card.TitleFont));
            int minTitle = Math.Max(1, (int)Math.Round(card.TitleFont * 0.7));
            if (titlePx < minTitle)
            {
                // Preserve the entire summary, including its predicate: a long one takes a third line before the text gets smaller than the readable minimum.
                lines = Wrap(text, minTitle, 3);
                titlePx = lines.Min(line => Fit(line, card.TitleFont));
            }

            int labelPx = 0;
            if (label.Length > 0) label = TickerFit(Escape(label), card.LabelFont, fitWidth, plan.Language, out labelPx, minFontPx: 1);
            return new(lines, titlePx, label, labelPx, card.Height(lines.Count, label.Length > 0));
        }

        void Draw(SceneContent c, double start, double end, ScenePose from, ScenePose to, bool fadeIn = false, bool fadeOut = false)
        {
            // Transition text has exclusive use of its frames, including its animated outline and shadow.
            foreach (var (s, e) in OutsideInserts(start, end, cardTextSpans))
            {
                string shape = RoundedSceneCard(card.Width, c.Height, card.Radius);
                int shadow = Math.Max(1, card.Padding / 3);
                Event(9, s, e, Tags(shadow, shadow, from, to, fadeIn, fadeOut, $@"\p1\c&H000000&\1a&H9A&\blur{shadow}"), shape);
                Event(10, s, e, Tags(0, 0, from, to, fadeIn, fadeOut, @"\p1\c&H242424&\1a&H48&"), shape);
                int y = card.Padding;
                if (c.Label.Length > 0)
                {
                    Event(11, s, e, Tags(card.Padding, y, from, to, fadeIn, fadeOut, $@"\fs{c.LabelPx}"), c.Label);
                    y += card.LabelFont * 3 / 2;
                }
                Event(12, s, e, Tags(card.Padding, y, from, to, fadeIn, fadeOut, $@"\fs{c.TitlePx}\q2"), string.Join(@"\N", c.Lines));
            }
        }

        int w = plan.Canvas.Width, h = plan.Canvas.Height;
        var safe = Geo(preset, plan.Canvas).Safe;
        double topSafe = Math.Max(TickerHeightFor(h), safe.Top) + card.Padding / 2.0;
        var captionBand = Band(TelopType.Caption, preset, plan.Canvas);
        double captionTop = captionBand is { } cb ? cb.Top - 16 : h;
        var captionRect = captionBand is { } cb2 ? new TelopLayout.Rect(0, cb2.Top - 16, w, cb2.Bottom + 16) : null;

        // Rectangles of faces / insets that the card must stay off while it is on screen (body time); unknown (legacy plans) = nothing to avoid.
        List<TelopLayout.Rect> Obstacles(double s, double e)
        {
            if (plan.TelopFaces == null || e <= s) return [];
            var found = TelopLayout.Obstacles(plan, new() { Id = "scene", Text = "", Start = s, End = e }, out bool known);
            return known ? found : [];
        }
        bool Free(ScenePose p, int height, List<TelopLayout.Rect> obstacles)
        {
            var rect = new TelopLayout.Rect(p.X, p.Y, p.X + card.Width * p.Scale, p.Y + height * p.Scale);
            return rect.Right <= w && rect.Bottom <= h && obstacles.All(o => !rect.Intersects(o)) && (captionRect == null || !rect.Intersects(captionRect));
        }
        ScenePose? LargePose(int height, List<TelopLayout.Rect> obstacles)
        {
            double leftX = card.X, rightX = w - card.X - card.Width;
            var ys = new List<double> { card.Y };
            for (double y = topSafe; y + height <= captionTop; y += h * 0.04) ys.Add(y);
            foreach (double y in ys)
                foreach (double x in new[] { leftX, rightX })
                    if (Free(new(x, y, 1), height, obstacles)) return new(x, y, 1);
            return null;
        }
        ScenePose? SmallPose(int height, List<TelopLayout.Rect> obstacles)
        {
            double sw = card.Width * SceneSmallScale;
            foreach (double x in new[] { (double)card.X, w - card.X - sw })
                if (Free(new(x, topSafe, SceneSmallScale), height, obstacles)) return new(x, topSafe, SceneSmallScale);
            return null;
        }

        void Show(double bodyStart, double bodyEnd, Action<double, double> draw)
        {
            foreach (var (s, e) in InsertMap.Span(ins, bodyStart, bodyEnd)) draw(s, e);
        }

        for (int i = 0; i < chapters.Count; i++)
        {
            double cs = chapters[i].Start, ce = i + 1 < chapters.Count ? chapters[i + 1].Start : plan.Duration;
            var c = Layout(i + 1, chapters[i].Title);
            double largeEnd = Math.Min(ce, cs + SceneLargeSec), glideEnd = Math.Min(ce, largeEnd + SceneGlideSec);
            double smallEnd = Math.Min(ce, glideEnd + SceneSmallSec);
            var large = LargePose(c.Height, Obstacles(cs, glideEnd));
            var small = SmallPose(c.Height, Obstacles(largeEnd, smallEnd));
            if (large is null && small is null) continue;
            if (large is null) { Show(cs, Math.Min(ce, cs + SceneLargeSec + SceneGlideSec + SceneSmallSec), (s, e) => Draw(c, s, e, small!, small!, true, true)); continue; }
            if (small is null) { Show(cs, largeEnd, (s, e) => Draw(c, s, e, large, large, true, true)); continue; }
            Show(cs, largeEnd, (s, e) => Draw(c, s, e, large, large, true));
            Show(largeEnd, glideEnd, (s, e) => Draw(c, s, e, large, small));
            Show(glideEnd, smallEnd, (s, e) => Draw(c, s, e, small, small, false, true));
        }
        // Only a transition without text keeps the full-size scene description.
        foreach (var (insert, start, end) in insertSpans)
        {
            if (insert.Kind != "card" || HasCardText(insert)) continue;
            int index = Math.Max(0, chapters.FindLastIndex(c => c.Start <= insert.At));
            var pose = new ScenePose(card.X, card.Y, 1);
            Draw(Layout(index + 1, chapters[index].Title), start, end, pose, pose);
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
