using VideoCreator.Models;
using VideoCreator.Planning;

namespace VideoCreator.Audio;

/// <summary>
/// Stretches where the recording dropped out (<see cref="AudioRepairView.Gaps"/>: filled with estimated sound by the repair, or still silent) can be cut out
/// of the edit. The user chooses per project:
/// keep them all (default), cut them all, or cut selected ones (<see cref="JobOptions.AudioGapIds"/>). Only the audio master's gaps count,
/// because only its sound is heard.
/// </summary>
public static class AudioGapCuts
{
    public const string Keep = "keep", All = "all", Selected = "selected";
    public static readonly string[] Modes = [Keep, All, Selected];
    /// <summary>Margin cut on each side so the damaged edge of a gap does not remain.</summary>
    public const double Pad = 0.05;
    /// <summary>Pieces shorter than this are not worth keeping between two cuts.</summary>
    public const double MinPiece = 0.2;

    /// <summary>The gaps to cut, in master time, merged and ordered.</summary>
    public static List<Interval> Resolve(SourceAsset master, string mode, IReadOnlyCollection<string> ids)
    {
        var result = new List<Interval>();
        if (mode is not (All or Selected) || master.AudioRepair is not { Gaps.Count: > 0 } view) return result;
        foreach (var g in view.Gaps)
        {
            if (mode == Selected && !ids.Contains(g.Id(master.Id))) continue;
            result.Add(new Interval(Math.Max(0, g.T0 - Pad), Math.Min(master.Media.Duration, g.T1 + Pad)));
        }
        return Merge(result);
    }

    static List<Interval> Merge(List<Interval> spans)
    {
        var merged = new List<Interval>();
        foreach (var s in spans.Where(s => s.Length > 0).OrderBy(s => s.T0))
        {
            if (merged.Count > 0 && s.T0 <= merged[^1].T1) merged[^1] = merged[^1] with { T1 = Math.Max(merged[^1].T1, s.T1) };
            else merged.Add(s);
        }
        return merged;
    }

    /// <summary>The segments without the cuts. Returns the input when nothing would be left.</summary>
    public static List<Interval> Subtract(IReadOnlyList<Interval> segments, IReadOnlyList<Interval> cuts)
    {
        if (cuts.Count == 0) return segments.ToList();
        var left = new List<Interval>();
        foreach (var s in segments)
        {
            double t = s.T0;
            foreach (var c in cuts)
            {
                if (c.T1 <= t || c.T0 >= s.T1) continue;
                if (c.T0 > t) left.Add(new Interval(t, c.T0));
                t = Math.Max(t, c.T1);
            }
            if (t < s.T1) left.Add(new Interval(t, s.T1));
        }
        left = left.Where(x => x.Length >= MinPiece).ToList();
        return left.Count > 0 ? left : segments.ToList();
    }

    /// <summary>The cuts that fall inside the segments (what the edit actually removes).</summary>
    public static List<Interval> Applied(IReadOnlyList<Interval> segments, IReadOnlyList<Interval> cuts) =>
        cuts.Where(c => segments.Any(s => c.T1 > s.T0 && c.T0 < s.T1)).ToList();
}
