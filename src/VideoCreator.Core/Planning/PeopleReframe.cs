using VideoCreator.Faces;
using VideoCreator.Models;

namespace VideoCreator.Planning;

/// <summary>Frames a landscape conversation around its visible people and, when supported by evidence, a long speaker turn.</summary>
public static class PeopleReframe
{
    public const double TransitionSec = 0.8, MinCloseHoldSec = 2.2, MinWideHoldSec = 2, MaxUpscale = 1.5, MaxZoom = 2.5;

    public static ReframeKey At(IReadOnlyList<ReframeKey> keys, double t)
    {
        if (keys.Count == 0) throw new ArgumentException("At least one framing key is required.", nameof(keys));
        if (t <= keys[0].T) return keys[0] with { T = t };
        if (t >= keys[^1].T) return keys[^1] with { T = t };
        for (int i = 0; i + 1 < keys.Count; i++)
        {
            var a = keys[i]; var b = keys[i + 1];
            if (t >= b.T) continue;
            double u = (t - a.T) / (b.T - a.T), v = u * u * (3 - 2 * u);
            return new(t, a.X + (b.X - a.X) * v, a.Y + (b.Y - a.Y) * v, a.Zoom + (b.Zoom - a.Zoom) * v);
        }
        return keys[^1] with { T = t };
    }

    /// <summary>Keeps the preceding key at a negative time so a split preserves the original easing curve.</summary>
    public static List<ReframeKey>? Shift(List<ReframeKey>? keys, double offset)
    {
        if (keys is not { Count: > 0 } || offset <= 0) return keys;
        int first = 0;
        while (first + 1 < keys.Count && keys[first + 1].T <= offset) first++;
        if (first == keys.Count - 1) return [keys[first] with { T = 0 }];
        return keys.Skip(first).Select(k => k with { T = k.T - offset }).ToList();
    }

    /// <summary>
    /// A hand raised in a gesture is often detected as a weak face. A weaker box that lies on a stronger face's body or reach
    /// (overlapping the face's columns, a face height or more under it, or markedly smaller and next to it) is dropped,
    /// so it neither counts as another person nor blocks the framing.
    /// Two real heads cannot share columns at the same height, so a face of similar size beside another is kept however close it is:
    /// dropping a real person could crop them out, while keeping a hand only leaves the cut unframed.
    /// </summary>
    public static FaceSample WithoutHands(FaceSample sample)
    {
        if (sample.Boxes.Count < 2) return sample;
        var kept = new List<FaceBox>();
        foreach (var b in sample.Boxes.OrderByDescending(b => b.Score))
            if (!kept.Any(face => b.Score < face.Score && Hand(b, face))) kept.Add(b);
        return kept.Count == sample.Boxes.Count ? sample : sample with { Boxes = sample.Boxes.Where(kept.Contains).ToList() };
    }

    static bool Hand(FaceBox b, FaceBox face)
    {
        double dx = Math.Abs(b.Cx - face.Cx), dy = b.Cy - face.Cy;
        return dx < (b.W + face.W) / 2 && dy >= -0.5 * face.H
            || dx <= 3.5 * face.W && dy >= face.H
            || b.H <= 0.75 * face.H && dx <= 2.5 * face.W && dy >= -0.5 * face.H;
    }

    static bool Covered(IReadOnlyList<FaceSample> samples, double start, double end) =>
        samples.Count >= 3 && samples[0].T <= start + 0.75 && samples[^1].T >= end - 0.75 &&
        samples.Zip(samples.Skip(1)).All(p => p.Second.T - p.First.T <= 1.25);

    static ReframeKey Frame(IReadOnlyList<FaceBox> faces, MediaInfo media, Canvas canvas)
    {
        double x0 = Math.Clamp(faces.Min(f => f.X - 1.2 * f.W), 0, 1);
        double x1 = Math.Clamp(faces.Max(f => f.X + 2.2 * f.W), 0, 1);
        double y0 = Math.Clamp(faces.Min(f => f.Y - 0.3 * f.H), 0, 1);
        double y1 = Math.Clamp(faces.Max(f => f.Y + 3.0 * f.H), 0, 1);
        double maxZoom = Math.Max(1, Math.Min(MaxZoom, Math.Min(media.Width * MaxUpscale / canvas.Width, media.Height * MaxUpscale / canvas.Height)));
        double size = Math.Clamp(Math.Max(x1 - x0, y1 - y0) * 1.06, 1 / maxZoom, 1);
        double x = Math.Clamp((x0 + x1 - size) / 2, 0, 1 - size);
        double lower = Math.Max(0, y1 - size), upper = Math.Min(y0, 1 - size);
        double y = Math.Clamp(faces.Min(f => f.Y) - 0.16 * size, lower, Math.Max(lower, upper));
        return new(0, Math.Round(x * media.Width, 2), Math.Round(y * media.Height, 2), Math.Round(1 / size, 4));
    }

    static bool Outside(FaceBox face, ReframeKey frame, MediaInfo media)
    {
        double x = frame.X / media.Width, y = frame.Y / media.Height, size = 1 / frame.Zoom;
        return face.X + face.W <= x || face.X >= x + size || face.Y + face.H <= y || face.Y >= y + size;
    }

    static ReframeSpec? FrameClip(Clip clip, MediaInfo media, Canvas canvas, IReadOnlyList<FaceSample> all,
        Transcript transcript, SpeakerFaceMap? map, out int closeups, out bool pairWithoutMap)
    {
        closeups = 0; pairWithoutMap = false;
        var samples = InClip(all, clip);
        if (clip.Length < 2 || !Covered(samples, clip.SrcIn, clip.SrcOut)) return null;
        var singles = samples.Where(s => s.Boxes.Count == 1 && SpeakerFaceAnalysis.Valid(s.Boxes[0])).Select(s => s.Boxes[0]).ToList();
        bool one = singles.Count >= samples.Count * 0.8 && samples.All(s => s.Boxes.Count <= 1);
        // two or three people who stay in the shot are framed together; any extra face (a passer-by) keeps the original framing
        int people = one ? 1 : 0; var groups = new List<FaceBox[]>();
        foreach (int n in one ? [] : new[] { 2, 3 })
        {
            if (samples.Any(s => s.Boxes.Count > n)) continue;
            var g = samples.Select(s => SpeakerFaceAnalysis.Group(s, n)).Where(x => x != null).Select(x => x!).ToList();
            if (g.Count >= samples.Count * 0.8) { people = n; groups = g; break; }
        }
        if (people == 0) return null;
        bool two = people == 2;
        var group = Frame(people >= 2 ? groups.SelectMany(g => g).ToList() : singles, media, canvas);
        var keys = new List<ReframeKey> { group };
        // a close-up needs each diarized speaker tied to a face, which is only established for two people
        pairWithoutMap = people > 2 || two && map == null;

        if (two && map != null)
        {
            var turns = SpeakerFaceAnalysis.Turns(transcript);
            foreach (var turn in turns.Where(t => t.T1 - t.T0 >= SpeakerFaceAnalysis.MinTurnSec && t.T1 > clip.MasterIn && t.T0 < clip.MasterOut))
            {
                if (turn.Speaker != map.LeftSpeaker && turn.Speaker != map.RightSpeaker) continue;
                double start = Math.Max(0, (turn.T0 - clip.MasterIn) / clip.Speed + 0.25);
                double end = Math.Min(clip.Length, (turn.T1 - clip.MasterIn) / clip.Speed - 0.25);
                if (closeups > 0) start = Math.Max(start, keys[^1].T + MinWideHoldSec);
                if (end - start < 2 * TransitionSec + MinCloseHoldSec || start < keys[^1].T - 1e-6) continue;
                double masterStart = clip.MasterIn + start * clip.Speed, masterEnd = clip.MasterIn + end * clip.Speed;
                if (transcript.Sentences.Any(s => s.Speaker != turn.Speaker && Math.Min(masterEnd, s.T1) - Math.Max(masterStart, s.T0) > 0.3)) continue;
                double srcStart = clip.SrcIn + start * clip.Speed, srcEnd = clip.SrcIn + end * clip.Speed;
                var span = samples.Where(s => s.T >= srcStart - 0.25 && s.T <= srcEnd + 0.25).ToList();
                if (!Covered(span, srcStart, srcEnd)) continue;
                var valid = span.Select(SpeakerFaceAnalysis.Pair).Where(p => p != null).Select(p => p!.Value)
                    .Where(p => Math.Abs(p.Left.Cx - map.LeftCenter) <= SpeakerFaceAnalysis.PositionTolerance &&
                                Math.Abs(p.Right.Cx - map.RightCenter) <= SpeakerFaceAnalysis.PositionTolerance).ToList();
                if (valid.Count < span.Count * 0.8) continue;
                bool left = turn.Speaker == map.LeftSpeaker;
                var target = Frame(valid.Select(p => left ? p.Left : p.Right).ToList(), media, canvas);
                if (target.Zoom <= group.Zoom + 0.1 || valid.Any(p => !Outside(left ? p.Right : p.Left, target, media))) continue;
                if (start > keys[^1].T + 1e-6) keys.Add(group with { T = Math.Round(start, 3) });
                keys.Add(target with { T = Math.Round(start + TransitionSec, 3) });
                keys.Add(target with { T = Math.Round(end - TransitionSec, 3) });
                keys.Add(group with { T = Math.Round(end, 3) });
                closeups++;
            }
        }
        if (keys.Count == 1 && group.Zoom <= Math.Max(1.02, clip.Zoom)) return null;
        return new ReframeSpec { Mode = "face", Motion = keys };
    }

    static List<FaceSample> InClip(IReadOnlyList<FaceSample> all, Clip clip) =>
        all.Where(s => s.T >= clip.SrcIn - 0.25 && s.T <= clip.SrcOut + 0.25).OrderBy(s => s.T).Select(WithoutHands).ToList();

    static bool Inside(FaceBox face, ReframeKey frame, MediaInfo media)
    {
        double x = frame.X / media.Width, y = frame.Y / media.Height, size = 1 / frame.Zoom, m = 0.25 * face.W;
        return face.X >= x + m && face.X + face.W <= x + size - m && face.Y >= y && face.Y + face.H <= y + size;
    }

    /// <summary>
    /// A cut too short (or with too few detections) to be framed on its own keeps the neighbouring cut's framing of the same camera,
    /// so the picture does not jump between consecutive cuts. Only when every face seen in the cut lies inside that framing.
    /// </summary>
    static ReframeSpec? Inherit(Clip clip, Clip? neighbour, bool fromPrevious, MediaInfo media, IReadOnlyList<FaceSample> all)
    {
        if (neighbour is not { Reframe: { Mode: "face", Motion: { Count: > 0 } keys } } || neighbour.AssetId != clip.AssetId) return null;
        var frame = (fromPrevious ? keys[^1] : keys[0]) with { T = 0 };
        var boxes = InClip(all, clip).SelectMany(s => s.Boxes).ToList();
        if (boxes.Count == 0 || boxes.Any(f => !SpeakerFaceAnalysis.Valid(f) || !Inside(f, frame, media))) return null;
        return new ReframeSpec { Mode = "face", Motion = [frame] };
    }

    public static List<Clip> Apply(IReadOnlyList<Clip> clips, IReadOnlyList<SourceAsset> assets, Transcript transcript,
        IReadOnlyDictionary<string, List<FaceSample>> faces, IReadOnlyDictionary<string, SpeakerFaceMap>? speakers, Canvas canvas, List<string> notes)
    {
        var byId = assets.ToDictionary(a => a.Id);
        var result = new List<Clip>(); var pending = new List<int>();
        int framed = 0, closeups = 0, uncertain = 0, eligible = 0, inherited = 0;
        foreach (var c in clips)
        {
            if (c.Role == "wide" || c.Speed <= 0 || c.Pip != null || c.Panels is { Count: > 0 } || c.Reframe.Mode != "fit" ||
                !byId.TryGetValue(c.AssetId, out var a) || a.Role is AssetRole.Screen or AssetRole.Wide ||
                a.MeetingRecording || a.MeetingView != null ||
                a.Media.Width <= 0 || a.Media.Height <= 0 || Math.Abs(Math.Log(a.Media.Aspect / canvas.Aspect)) > 0.02)
            {
                result.Add(c); continue;
            }
            eligible++;
            if (!faces.TryGetValue(a.Id, out var samples)) { result.Add(c); continue; }
            var spec = FrameClip(c, a.Media, canvas, samples, transcript, speakers?.GetValueOrDefault(a.Id), out int n, out bool unknown);
            if (spec == null) { pending.Add(result.Count); result.Add(c); continue; }
            result.Add(c with { Reframe = spec, Zoom = 1 });
            framed++; closeups += n; if (unknown) uncertain++;
        }
        // forwards then backwards, so a run of short cuts takes the framing from whichever side has one
        foreach (bool fromPrevious in new[] { true, false })
            foreach (int i in fromPrevious ? pending : Enumerable.Reverse(pending))
            {
                var c = result[i];
                if (c.Reframe.Mode != "fit") continue;
                var neighbour = fromPrevious ? (i > 0 ? result[i - 1] : null) : (i + 1 < result.Count ? result[i + 1] : null);
                if (Inherit(c, neighbour, fromPrevious, byId[c.AssetId].Media, faces[c.AssetId]) is not { } spec) continue;
                result[i] = c with { Reframe = spec, Zoom = 1 };
                framed++; inherited++;
            }
        if (framed > 0)
        {
            var details = new List<string>();
            if (inherited > 0) details.Add($"短いカットなど {inherited} カットは前後のカットの画角を引き継ぎ");
            if (uncertain > 0) details.Add($"{uncertain} カットは話者を特定せず全員を表示");
            notes.Add($"人物中心の画角: {framed}/{eligible} カット、長い発話の寄り {closeups} か所" +
                (details.Count > 0 ? $"（{string.Join("、", details)}）" : ""));
        }
        else if (eligible > 0)
            notes.Add("人物の検出情報が不足しているか、すでに十分な大きさのため、元の画角を維持しました");
        return result;
    }
}
