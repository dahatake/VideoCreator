using VideoCreator.Models;

namespace VideoCreator.Planning;

public static class SpeakerIntroductionPlanner
{
    public const int MaxPeople = 32, MaxName = 40, MaxTitle = 100;

    static bool ValidRegion(SpeakerPortrait person, MediaInfo media) =>
        double.IsFinite(person.X) && double.IsFinite(person.Y) && double.IsFinite(person.Width) && double.IsFinite(person.Height) &&
        person.X >= 0 && person.Y >= 0 && person.Width > 0 && person.Height > 0 &&
        person.X + person.Width <= 1.000001 && person.Y + person.Height <= 1.000001 &&
        person.Width * media.Width >= 2 && person.Height * media.Height >= 2;

    public static string? ValidateSceneSearch(SourceAsset source, double duration, IReadOnlyList<SpeakerPortrait>? people)
    {
        var media = source.Registered().Media;
        if (media.Width < 2 || media.Height < 2 || !double.IsFinite(media.Duration) || media.Duration <= 0)
            return "登壇者紹介に使う動画を選んでください。";
        if (!double.IsFinite(duration) || duration is < 2 or > 10 || duration > media.Duration)
            return "登壇者紹介は1人2〜10秒で、開始時刻から動画の末尾までに収まるように指定してください。";
        if (people is not { Count: > 0 and <= MaxPeople })
            return $"登壇者は1〜{MaxPeople}人で指定してください。";
        if (people.Any(p => p is null || !ValidRegion(p, media)))
            return "人物の切り抜き範囲を動画の内側に指定してください。";
        return null;
    }

    /// <summary>Finds a sampled start where each region contains a different detected face at three points in the introduction.</summary>
    public static async Task<double?> FindSceneAsync(SourceAsset source, double duration, IReadOnlyList<SpeakerPortrait> people,
        Func<double, CancellationToken, Task<List<FaceBox>>> detect, CancellationToken ct)
    {
        if (ValidateSceneSearch(source, duration, people) is { } error) throw new ArgumentException(error, nameof(people));
        var media = source.Registered().Media;
        double last = Math.Floor((media.Duration - duration) * 1000) / 1000;
        var times = new SortedSet<double>();
        for (double t = 0; t <= Math.Min(60, last); t += 5) times.Add(t);
        if (last > 60)
        {
            double step = Math.Max(5, (last - 60) / 20);
            for (double t = 60 + step; t < last; t += step) times.Add(Math.Min(last, Math.Round(t, 3)));
        }
        times.Add(last);

        // Input seeking discards earlier frames, so leave at least one frame before the source ends.
        double frameSeconds = double.IsFinite(media.Fps) && media.Fps > 0 ? 1 / media.Fps : 0;
        double endOffset = Math.Max(duration / 2, duration - Math.Max(0.1, frameSeconds + 0.001));
        var offsets = new[] { 0d, duration / 2, endOffset };
        var samples = new Dictionary<double, List<FaceBox>>();
        foreach (var t in times)
        {
            bool matches = true;
            foreach (var offset in offsets)
            {
                ct.ThrowIfCancellationRequested();
                double at = Math.Round(t + offset, 3);
                if (!samples.TryGetValue(at, out var boxes))
                {
                    boxes = await detect(at, ct);
                    samples.Add(at, boxes);
                }
                if (!ContainsFaces(people, boxes)) { matches = false; break; }
            }
            if (matches) return t;
        }
        return null;
    }

    public static bool ContainsFaces(IReadOnlyList<SpeakerPortrait> people, IReadOnlyList<FaceBox> boxes)
    {
        if (boxes.Count < people.Count) return false;
        var owners = Enumerable.Repeat(-1, boxes.Count).ToArray();
        bool Assign(int person, bool[] visited)
        {
            var region = people[person];
            for (int i = 0; i < boxes.Count; i++)
            {
                var face = boxes[i];
                if (visited[i] || face.Cx < region.X || face.Cx > region.X + region.Width ||
                    face.Cy < region.Y || face.Cy > region.Y + region.Height) continue;
                visited[i] = true;
                if (owners[i] < 0 || Assign(owners[i], visited)) { owners[i] = person; return true; }
            }
            return false;
        }
        return Enumerable.Range(0, people.Count).All(i => Assign(i, new bool[boxes.Count]));
    }

    /// <summary>Builds left-to-right crops around visible faces, with room for hair and shoulders.</summary>
    public static List<SpeakerPortrait> SuggestRegions(MediaInfo media, IReadOnlyList<FaceBox> boxes)
    {
        var faces = boxes.Where(f => double.IsFinite(f.X) && double.IsFinite(f.Y) && double.IsFinite(f.W) && double.IsFinite(f.H))
            .Select(f =>
            {
                double x = Math.Clamp(f.X, 0, 1), y = Math.Clamp(f.Y, 0, 1);
                return f with { X = x, Y = y, W = Math.Clamp(f.X + f.W, 0, 1) - x, H = Math.Clamp(f.Y + f.H, 0, 1) - y };
            })
            .Where(f => f.W * media.Width >= 2 && f.H * media.Height >= 2)
            .OrderBy(f => f.Cx).ToArray();

        static double Border(FaceBox left, FaceBox right) => left.X + left.W <= right.X
            ? (left.X + left.W + right.X) / 2 : (left.Cx + right.Cx) / 2;
        var regions = new List<SpeakerPortrait>();
        for (int i = 0; i < faces.Length; i++)
        {
            var f = faces[i];
            double left = Math.Max(f.X - f.W, i == 0 ? 0 : Border(faces[i - 1], f));
            double right = Math.Min(f.X + f.W * 2, i == faces.Length - 1 ? 1 : Border(f, faces[i + 1]));
            double top = Math.Max(0, f.Y - f.H * .5), bottom = Math.Min(1, f.Y + f.H * 3.5);
            var region = new SpeakerPortrait { X = left, Y = top, Width = right - left, Height = bottom - top };
            if (ValidRegion(region, media)) regions.Add(region);
        }
        return regions;
    }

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
            if (!ValidRegion(person, source.Media))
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
