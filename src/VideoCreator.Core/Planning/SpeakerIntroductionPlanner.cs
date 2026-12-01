using VideoCreator.Models;

namespace VideoCreator.Planning;

public static class SpeakerIntroductionPlanner
{
    public const int MaxPeople = 32, MaxName = 40, MaxTitle = 100;

    public static string? Validate(SpeakerIntroduction? intro, IReadOnlyList<SourceAsset> assets)
    {
        if (intro is null) return null;
        if (intro.AssetId is null || intro.People is not { Count: <= MaxPeople } ||
            intro.People.Any(p => p is null || p.Name is null || p.Title is null))
            return "登壇者紹介の入力形式が正しくありません。";
        if (!intro.Enabled) return null;
        var source = assets.FirstOrDefault(a => a.Id == intro.AssetId)?.Registered();
        if (source is null || source.Media.Width < 2 || source.Media.Height < 2)
            return "登壇者紹介に使う動画を選んでください。";
        if (!double.IsFinite(intro.SourceT) || intro.SourceT < 0 ||
            !double.IsFinite(intro.Duration) || intro.Duration is < 2 or > 10 || intro.SourceT + intro.Duration > source.Media.Duration)
            return "登壇者紹介は1人2〜10秒で、開始時刻から動画の末尾までに収まるように指定してください。";
        if (intro.People is not { Count: > 0 and <= MaxPeople })
            return $"登壇者は1〜{MaxPeople}人で指定してください。";
        double previous = -1;
        foreach (var person in intro.People)
        {
            if (person is null || string.IsNullOrWhiteSpace(person.Name) || person.Name.Length > MaxName ||
                string.IsNullOrWhiteSpace(person.Title) || person.Title.Length > MaxTitle ||
                person.Name.Any(char.IsControl) || person.Title.Any(char.IsControl))
                return $"氏名は1〜{MaxName}文字、肩書は1〜{MaxTitle}文字の1行で入力してください。";
            if (!double.IsFinite(person.X) || !double.IsFinite(person.Y) || !double.IsFinite(person.Width) || !double.IsFinite(person.Height) ||
                person.X < 0 || person.Y < 0 || person.Width <= 0 || person.Height <= 0 ||
                person.X + person.Width > 1.000001 || person.Y + person.Height > 1.000001 ||
                person.Width * source.Media.Width < 2 || person.Height * source.Media.Height < 2)
                return "人物の切り抜き範囲を動画の内側に指定してください。";
            double center = person.X + person.Width / 2;
            if (center <= previous) return "人物の範囲は、画面の左から右の順に指定してください。";
            previous = center;
        }
        return null;
    }

    public static void Add(List<Insert> inserts, SpeakerIntroduction? intro, IReadOnlyList<SourceAsset> assets,
        IReadOnlyList<Clip> clips, Canvas canvas, IReadOnlyList<string> maskWords)
    {
        if (intro is null || !intro.Enabled) return;
        if (Validate(intro, assets) is { } error) throw new PlanException("E-SPEAKER-INTRO", error);
        var asset = assets.First(a => a.Id == intro.AssetId).Registered();
        double at = inserts.FirstOrDefault(i => i.Kind == "opening")?.At
            ?? clips.TakeWhile(c => c.Role == "teaser").Sum(c => c.Length);
        int index = 0;
        foreach (var person in intro.People)
        {
            int x = (int)(person.X * asset.Media.Width) & ~1, y = (int)(person.Y * asset.Media.Height) & ~1;
            int w = Math.Min((int)(person.Width * asset.Media.Width) & ~1, asset.Media.Width - x);
            int h = Math.Min((int)(person.Height * asset.Media.Height) & ~1, asset.Media.Height - y);
            inserts.Add(new Insert
            {
                Id = $"speaker{++index}", Kind = "speaker", At = at,
                Duration = Math.Floor(intro.Duration * canvas.Fps) / canvas.Fps,
                Path = asset.Path, ImageAssetId = asset.Id, RightsConfirmed = true,
                Width = w, Height = h, SourceT = intro.SourceT, SpeakerCrop = new(x, y, w, h),
                Text = Masking.MaskText(person.Name.Trim(), maskWords),
                SpeakerTitle = Masking.MaskText(person.Title.Trim(), maskWords), TextSource = "user",
            });
        }
    }
}
