using System.Text;
using VideoCreator.Models;
using VideoCreator.Planning;

namespace VideoCreator.Rendering;

public static partial class AssWriter
{
    static string AddSpeakerIntroductions(string ass, EditPlan plan)
    {
        var speakers = InsertMap.InsertSpans(InsertMap.Active(plan)).Where(x => x.Insert.Kind == "speaker").ToList();
        if (speakers.Count == 0) return ass;
        int w = plan.Canvas.Width, h = plan.Canvas.Height;
        int x = (int)(w * 0.055), padding = Math.Max(2, (int)(w * 0.015));
        int width = (int)(w * (plan.Canvas.IsLandscape ? 0.5 : 0.89));
        int font = Math.Max(12, (int)Math.Min(w * 0.045, h * 0.047));
        int titleFont = Math.Max(10, font * 2 / 3), lineHeight = titleFont * 3 / 2;
        var events = new StringBuilder();
        foreach (var (speaker, start, end) in speakers)
        {
            double chars = (width - 2 * padding) / (titleFont * GlyphRatio);
            var title = CaptionText.WrapLines(speaker.SpeakerTitle ?? "", chars, 2, plan.Language)
                .SelectMany(line => CaptionText.WrapLines(line, chars, 2, plan.Language)).ToList();
            int titleFit = title.Min(line => FitFontSize(line, titleFont, 0, width - 2 * padding, 0,
                language: plan.Language, marginL: 0, minFontPx: 1));
            int nameFit = FitFontSize(speaker.Text, font, 0, width - 2 * padding, 0, language: plan.Language, marginL: 0, minFontPx: 1);
            int height = padding * 2 + font * 3 / 2 + lineHeight * title.Count;
            int y = h - (int)(h * 0.10) - height;
            void Event(int layer, int px, int py, string tags, string text) =>
                events.AppendLine($@"Dialogue: {layer},{Time(start)},{Time(end)},SpeakerIntro,,0,0,0,,{{\an7\pos({px},{py}){tags}}}{text}");
            Event(20, x, y, @"\p1\c&H40342C&\1a&H20&", RoundedSceneCard(width, height, padding / 2));
            Event(21, x + padding, y + padding, $@"\fs{nameFit}\b1", Escape(speaker.Text));
            Event(21, x + padding, y + padding + font * 3 / 2, $@"\fs{titleFit}\b0\q2", string.Join(@"\N", title.Select(Escape)));
        }
        int at = ass.IndexOf("[Events]", StringComparison.Ordinal);
        string style = $"Style: SpeakerIntro,{FontName},{font},&H00FFFFFF,&H0000FFFF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,0,0,7,0,0,0,1";
        return ass[..at].TrimEnd('\r', '\n') + "\n" + style + "\n" + ass[at..].TrimEnd('\r', '\n') + "\n" + events;
    }
}
