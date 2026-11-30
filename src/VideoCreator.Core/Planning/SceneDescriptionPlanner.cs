using VideoCreator.Models;
using VideoCreator.Selection;

namespace VideoCreator.Planning;

public static class SceneDescriptionPlanner
{
    public static List<SeriesChapter> Build(IReadOnlyList<Clip> clips, Transcript tr, SignalSet sig, SeriesInfo? series,
        string headline, IReadOnlyList<string> maskWords, List<string> notes)
    {
        var chapters = new List<SeriesChapter>();
        string fallback = string.IsNullOrWhiteSpace(headline)
            ? VideoLanguages.Text(tr.Language, "本編", "Main content", "正文", "본편") : headline;
        void Add(double start, string title)
        {
            title = Masking.MaskText(JapaneseText.KinsokuSafe(title), maskWords);
            if (string.IsNullOrWhiteSpace(title)) title = Masking.MaskText(fallback, maskWords);
            if (chapters.Count > 0 && chapters[^1].Title == title) return;
            chapters.Add(new(start, title));
        }
        if (series is { Chapters.Count: > 0 })
        {
            var marks = series.Chapters.OrderBy(c => c.Start).ToList();
            if (marks[0].Start > 0) Add(0, fallback);
            foreach (var c in marks.Where(c => c.Start >= 0 && c.Start < clips.Sum(x => x.Length))) Add(c.Start, c.Title);
        }
        else
        {
            var outline = SeriesPlanner.FallbackOutline(tr, sig);
            var marks = outline.Chapters.Select(c => (Start: tr.Sentences[c.Start].T0, c.Title)).ToList();
            double at = 0;
            foreach (var clip in clips)
            {
                var current = marks.LastOrDefault(c => c.Start <= clip.MasterIn);
                Add(at, current.Title ?? marks.FirstOrDefault().Title ?? fallback);
                foreach (var c in marks.Where(c => c.Start > clip.MasterIn && c.Start < clip.MasterOut))
                    Add(at + (c.Start - clip.MasterIn) / clip.Speed, c.Title);
                at += clip.Length;
            }
            if (marks.Count == 0) notes.Add("発話の章情報がないため、シーン説明には候補の見出し、または「本編」を表示します。");
        }
        if (chapters.Count == 0) Add(0, fallback);
        return chapters;
    }
}
