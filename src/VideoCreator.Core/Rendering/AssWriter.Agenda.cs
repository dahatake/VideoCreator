using System.Globalization;
using System.Text;
using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Presets;

namespace VideoCreator.Rendering;

public static partial class AssWriter
{
    sealed record AgendaEntry(int Number, List<string> Lines);
    sealed record AgendaLayout(double Start, double End, int X, int Bottom, int Width, int Font,
        int Columns, int Rows, List<AgendaEntry> Entries);

    static AgendaLayout? BuildAgenda(EditPlan plan, Preset preset, IReadOnlyDictionary<string, TelopLayout.Placement> layout)
    {
        if (plan.TodayAgenda is not { Count: > 0 } chapters) return null;
        var opening = InsertMap.Active(plan).FirstOrDefault(i => i.Kind is "opening" or "speaker");
        double start = opening?.At ?? 0;
        if (start >= plan.Duration) throw new InvalidOperationException("今日のテーマを表示する本編がありません。");
        int w = plan.Canvas.Width, h = plan.Canvas.Height;
        int columns = plan.Canvas.IsLandscape ? 2 : 1, rows = 2;
        int x = (int)Math.Round(w * 0.08), width = w - 2 * x;
        int font = Math.Max(10, (int)Math.Round(Math.Min(w * 0.045, h * 0.035)));
        double captionTop = plan.Telops.Where(t => t.Enabled && t.Type == TelopType.Caption && t.End > start)
            .Select(t => layout[t.Id].Bounds?.Top ?? h).DefaultIfEmpty(h).Min();
        int bottom = (int)Math.Min(h * 0.78, captionTop - h * 0.02);
        int topSafe = Math.Max(TickerHeightFor(h), Geo(preset, plan.Canvas).Safe.Top);
        if (plan.SceneDescriptions is { Count: > 0 })
        {
            var card = SceneDescriptionArea(plan.Canvas);
            topSafe = Math.Max(topSafe, card.Y + card.Height(2, hasLabel: true) + card.Padding / 2);
        }
        int available = bottom - topSafe;
        font = Math.Min(font, available / 9);
        if (font < 8) throw new InvalidOperationException("今日のテーマを字幕と重ならずに表示する領域がありません。字幕サイズまたは出力サイズを調整してください。");
        int textWidth = width / columns - 3 * font;
        var entries = new List<AgendaEntry>();
        // Long titles continue on subsequent pages with the same number, rather than losing text to an ellipsis.
        void Add(int number, string text)
        {
            var lines = CaptionText.WrapLines(text, textWidth / (font * GlyphRatio), 2, plan.Language, plan.ProperNouns);
            if (lines.All(l => FitFontSize(l, font, 0, textWidth, 0, language: plan.Language, marginL: 0, minFontPx: 1) >= font))
            {
                entries.Add(new(number, lines));
                return;
            }
            foreach (var line in lines)
            {
                if (lines.Count > 1) Add(number, line);
                else
                {
                    var boundaries = StringInfo.ParseCombiningCharacters(line);
                    if (boundaries.Length < 2) throw new InvalidOperationException("今日のテーマの文字を表示領域に収められません。");
                    int split = boundaries[boundaries.Length / 2];
                    Add(number, line[..split]);
                    Add(number, line[split..]);
                }
            }
        }
        int number = 0;
        foreach (var chapter in chapters.OrderBy(c => c.Start)) Add(++number, JapaneseText.KinsokuSafe(chapter.Title));
        int pages = (entries.Count + columns * rows - 1) / (columns * rows);
        if ((plan.Duration - start) / pages < 0.04)
            throw new InvalidOperationException("全アジェンダを表示するには本編が短すぎます。シーンの見出しを短くするか、本編を長くしてください。");
        return new(start, Math.Min(plan.Duration, start + pages * 8), x, bottom, width, font, columns, rows, entries);
    }

    /// <summary>Each agenda page: its entries, row height, panel top / height (the panel ends at <see cref="AgendaLayout.Bottom"/>) and body-time span.</summary>
    static List<(int Page, List<AgendaEntry> Entries, int RowHeight, int Top, int PanelHeight, double Start, double End)> AgendaPages(AgendaLayout a)
    {
        int perPage = a.Columns * a.Rows, pages = (a.Entries.Count + perPage - 1) / perPage;
        return Enumerable.Range(0, pages).Select(page =>
        {
            var entries = a.Entries.Skip(page * perPage).Take(perPage).ToList();
            int rowHeight = a.Font * (entries.Max(entry => entry.Lines.Count) + 1);
            int panelHeight = a.Font * 2 + a.Rows * rowHeight;
            return (page, entries, rowHeight, a.Bottom - panelHeight, panelHeight,
                a.Start + (a.End - a.Start) * page / pages, a.Start + (a.End - a.Start) * (page + 1) / pages);
        }).ToList();
    }

    static IEnumerable<Telop> AgendaTelops(Telop t, double start, double end)
    {
        if (t.Type == TelopType.Caption || t.End <= start || t.Start >= end) { yield return t; yield break; }
        // Keep captions and audio intact; other decorations resume once the agenda has disappeared.
        if (t.Start < start) yield return t with { End = start };
        if (t.End > end) yield return t with { Start = end };
    }

    static string AddAgenda(string ass, EditPlan plan, AgendaLayout? agenda)
    {
        if (agenda is null) return ass;
        var a = agenda;
        int perPage = a.Columns * a.Rows, pages = (a.Entries.Count + perPage - 1) / perPage;
        int font = a.Font, padding = font;
        var events = new StringBuilder();
        var inserts = InsertMap.Active(plan);
        var reserved = InsertMap.InsertSpans(inserts);
        void Event(int layer, double s, double e, string tags, string text) =>
            events.AppendLine($@"Dialogue: {layer},{Time(s)},{Time(e)},TodayAgenda,,0,0,0,,{{{tags}}}{text}");
        string heading = VideoLanguages.Text(plan.Language, "今日のテーマ", "Today's topics", "今日主题", "오늘의 주제");
        foreach (var (page, entries, rowHeight, top, panelHeight, s0, e0) in AgendaPages(a))
        {
            foreach (var (start, end) in InsertMap.Span(inserts, s0, e0))
            foreach (var (s, e) in OutsideInserts(start, end, reserved))
            {
                Event(6, s, e, $@"\an7\pos({a.X},{top})\p1\bord0\shad0\c&H201008&\1a&H30&",
                    $@"m 0 0 l {a.Width} 0 {a.Width} {panelHeight} 0 {panelHeight}{{\p0}}");
                Event(7, s, e, $@"\an7\pos({a.X + padding},{top + padding / 2})\c&H00C0FF&",
                    Escape(heading + (pages > 1 ? $"  ({page + 1}/{pages})" : "")));
                for (int i = 0; i < perPage && page * perPage + i < a.Entries.Count; i++)
                {
                    var entry = a.Entries[page * perPage + i];
                    int x = a.X + padding + i % a.Columns * (a.Width / a.Columns);
                    int y = top + font * 2 + i / a.Columns * rowHeight;
                    int r = font / 2, diameter = r * 2;
                    double k = r * 0.55228475;
                    string circle = FormattableString.Invariant(
                        $"m {r} 0 b {r + k:0.###} 0 {diameter} {r - k:0.###} {diameter} {r} b {diameter} {r + k:0.###} {r + k:0.###} {diameter} {r} {diameter} b {r - k:0.###} {diameter} 0 {r + k:0.###} 0 {r} b 0 {r - k:0.###} {r - k:0.###} 0 {r} 0");
                    Event(7, s, e, $@"\an7\pos({x},{y})\p1\c&HF5DF4A&", circle + @"{\p0}");
                    string number = entry.Number.ToString(CultureInfo.InvariantCulture);
                    int numberFont = FitFontSize(number, font * 2 / 3, 0, diameter, 0, marginL: 0, minFontPx: 1);
                    Event(8, s, e, $@"\an5\pos({x + r},{y + r})\fs{numberFont}\c&H201008&", number);
                    Event(8, s, e, $@"\an7\pos({x + diameter + font / 2},{y - font / 8})",
                        string.Join(@"\N", entry.Lines.Select(Escape)));
                }
            }
        }
        int at = ass.IndexOf("\n[Events]", StringComparison.Ordinal);
        if (at < 0) throw new InvalidOperationException("ASS events section is missing.");
        string style = $"Style: TodayAgenda,{FontName},{font},&H00FFFFFF,&H0000FFFF,&H00000000,&H00000000,-1,0,0,0,100,100,0,0,1,0,0,7,0,0,0,1";
        return ass[..at].TrimEnd('\r', '\n') + "\n" + style + "\n" + ass[at..].TrimEnd('\r', '\n') + "\n" + events;
    }
}
