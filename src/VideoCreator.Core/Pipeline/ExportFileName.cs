using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using VideoCreator.Models;

namespace VideoCreator.Pipeline;

public static class ExportFileName
{
    public const string Default = "Episode {episode} {main_title} {part}編 - {subtitle}.mp4";
    public const int MaxLength = 200;
    // Leave room for sidecar suffixes and collision numbers on both Windows and macOS.
    const int MaxStemBytes = 220;
    const string InvalidCharacters = "<>:\"/\\|?*";
    static readonly Regex Tokens = new(@"\{(episode|main_title|part|subtitle)\}");
    static readonly Regex EpisodePrefix = new(@"^Episode\s+([0-9]+)(?:\s+|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string? Validate(string? template)
    {
        if (string.IsNullOrWhiteSpace(template) || template.Length > MaxLength || !template.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            return "ファイル名の形式は200文字以内で、末尾に .mp4 を指定してください";
        var stem = Tokens.Replace(template[..^4], "x");
        if (stem.Any(ch => InvalidCharacters.Contains(ch) || ch is '{' or '}' || char.IsControl(ch))
            || stem.Trim().TrimEnd('.', ' ').Length == 0 || PipelineRunner.IsReservedDeviceName(stem.TrimStart()))
            return "ファイル名に使用できない文字、名前、または置換項目があります";
        return null;
    }

    public static string Example(string template) => Format(template, "018", "VideoCreator", 2, "Microsoft Ignite") + ".mp4";

    /// <summary>The {subtitle} part of a file name made with <paramref name="template"/> (exports from before the subtitle was recorded); null when it does not match.</summary>
    public static string? SubtitleFrom(string template, string fileName)
    {
        if (Validate(template) != null || !template.Contains("{subtitle}", StringComparison.Ordinal)) return null;
        var pattern = new StringBuilder("^");
        var seen = false;
        foreach (var part in Regex.Split(template[..^4], @"(\{(?:episode|main_title|part|subtitle)\})"))
        {
            pattern.Append(part switch
            {
                "{episode}" or "{part}" => "[0-9]+",
                "{main_title}" => ".+?",
                "{subtitle}" when seen => @"\k<s>",
                "{subtitle}" => "(?<s>.+?)",
                _ => Regex.Escape(part),
            });
            seen |= part == "{subtitle}";
        }
        var match = Regex.Match(Path.GetFileNameWithoutExtension(fileName), pattern + "(?:_[0-9]+)?$", RegexOptions.CultureInvariant);
        return match.Success && match.Groups["s"].Value.Trim() is { Length: > 0 } subtitle ? subtitle : null;
    }

    public static string Stem(string template, Project project, EditPlan plan, string? contentTitle)
    {
        var name = project.Name.Trim();
        var match = EpisodePrefix.Match(name);
        var episode = match.Success ? match.Groups[1].Value.TrimStart('0').PadLeft(3, '0') : "000";
        var subtitle = string.IsNullOrWhiteSpace(contentTitle)
            ? VideoLanguages.Text(plan.Language, "概要なし", "No summary", "无概要", "요약 없음") : contentTitle;
        // The Episode prefix already fills {episode}; repeating it in the main title would read "Episode 007 Episode 7 …".
        var main = match.Success && name.Length > match.Length && template.Contains("{episode}", StringComparison.Ordinal)
            ? name[match.Length..] : project.Name;
        return Format(template, episode, main, plan.Series?.Part is > 0 ? plan.Series.Part : 1, subtitle);
    }

    static string Format(string template, string episode, string main, int part, string subtitle)
    {
        var pattern = template[..^4];
        main = CleanTitle(main);
        subtitle = CleanTitle(subtitle);
        var partNumber = part.ToString("D2", CultureInfo.InvariantCulture);
        string Render(string title, string summary) => Tokens.Replace(pattern, m => m.Groups[1].Value switch
        {
            "episode" => episode,
            "main_title" => title,
            "part" => partNumber,
            _ => summary,
        });
        var stem = Render(main, subtitle);
        if (Encoding.UTF8.GetByteCount(stem) > MaxStemBytes)
        {
            var tokens = Tokens.Matches(pattern);
            var titleCount = tokens.Count(m => m.Value == "{main_title}");
            var summaryCount = tokens.Count(m => m.Value == "{subtitle}");
            var budget = MaxStemBytes - Encoding.UTF8.GetByteCount(Render("", ""));
            // Shorten the inserted values before truncating the whole name, keeping the format and both titles intact where possible.
            if (budget > 0 && titleCount + summaryCount > 0)
            {
                var share = budget / (titleCount + summaryCount);
                var reservedSummary = summaryCount * Encoding.UTF8.GetByteCount(Fit(subtitle, share));
                if (titleCount > 0) main = Fit(main, (budget - reservedSummary) / titleCount);
                if (summaryCount > 0) subtitle = Fit(subtitle, (budget - titleCount * Encoding.UTF8.GetByteCount(main)) / summaryCount);
                stem = Render(main, subtitle);
            }
        }
        var fitted = Fit(stem.TrimStart(), MaxStemBytes).TrimEnd('.', ' ');
        if (fitted.Length == 0) return "video";
        return PipelineRunner.IsReservedDeviceName(fitted) ? "_" + fitted : fitted;
    }

    static string CleanTitle(string value) =>
        new string(value.Select(ch => InvalidCharacters.Contains(ch) || char.IsControl(ch) ? '_' : ch).ToArray()).Trim();

    static string Fit(string value, int remaining)
    {
        var result = new StringBuilder();
        var elements = StringInfo.GetTextElementEnumerator(value);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            remaining -= Encoding.UTF8.GetByteCount(element);
            if (remaining < 0) break;
            result.Append(element);
        }
        return result.ToString();
    }
}
