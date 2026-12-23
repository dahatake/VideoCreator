using System.Globalization;
using VideoCreator.Audio;
using VideoCreator.Media;
using VideoCreator.Models;

namespace VideoCreator.Asr;

/// <summary>Conservative fallback for interviews recorded with one microphone on each channel.</summary>
internal static class StereoSpeakers
{
    const int Rate = 8000, FrameSamples = 800;
    const double FrameSec = (double)FrameSamples / Rate;
    const double MinLevelDb = -48, MinSeparationDb = 12;

    public static List<int> KnownIds(Transcript tr) =>
        tr.Words.Select(w => w.Speaker).Where(id => id > 0 || id == 0 && tr.Provider == AzureFastTranscriber.MaiName)
            .Distinct().Order().ToList();

    public static async Task<Transcript> AnalyzeAsync(FFmpeg ff, string file, Transcript tr, CancellationToken ct)
    {
        var result = await ff.RunFfmpegCheckedAsync(["-hide_banner", "-loglevel", "error", "-nostdin", "-i", file, "-map", "0:a:0", "-vn",
            "-af", $"{AudioSync.TimelineFilter}:osr={Rate},asetnsamples=n={FrameSamples},astats=metadata=1:reset=1:measure_perchannel=RMS_level:measure_overall=none,ametadata=mode=print:file=-",
            "-f", "null", "-"], ct);
        const string leftKey = "lavfi.astats.1.RMS_level=", rightKey = "lavfi.astats.2.RMS_level=";
        var frames = new List<int>();
        double left = double.NegativeInfinity;
        using var lines = new StringReader(result.StdOut);
        while (lines.ReadLine() is { } line)
        {
            if (line.StartsWith(leftKey, StringComparison.Ordinal)) left = Level(line.AsSpan(leftKey.Length));
            else if (line.StartsWith(rightKey, StringComparison.Ordinal))
            {
                double right = Level(line.AsSpan(rightKey.Length));
                frames.Add(Math.Max(left, right) < MinLevelDb ? -1 :
                    left - right >= MinSeparationDb ? 1 : right - left >= MinSeparationDb ? 2 : 0);
            }
        }
        if (frames.Count == 0) throw new FFmpegException("Stereo analysis produced no channel levels.");
        return Assign(tr, frames);
    }

    static double Level(ReadOnlySpan<char> text) => text.SequenceEqual("-inf") ? double.NegativeInfinity :
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var level) && double.IsFinite(level) ? level :
        throw new FFmpegException("Stereo analysis produced an invalid channel level.");

    static Transcript Assign(Transcript tr, List<int> frames)
    {
        tr = tr with { StereoSpeakersChecked = true };
        var votes = new int[3];
        int unknown = tr.Provider == AzureFastTranscriber.MaiName ? -1 : 0;
        var words = tr.Words.Select(w => w with { Speaker = unknown }).ToList();
        var sentences = new List<Sentence>(tr.Sentences.Count);
        foreach (var s in tr.Sentences)
        {
            int start = Math.Clamp((int)Math.Ceiling(s.T0 / FrameSec - 0.5), 0, frames.Count);
            int end = Math.Clamp((int)Math.Ceiling(s.T1 / FrameSec - 0.5), start, frames.Count);
            int left = 0, right = 0, active = 0;
            for (int i = start; i < end; i++)
            {
                if (frames[i] >= 0) active++;
                if (frames[i] == 1) left++;
                if (frames[i] == 2) right++;
            }
            int count = Math.Max(left, right);
            int speaker = count >= 3 && count >= active * 0.8 ? (left > right ? 1 : 2) : unknown;
            if (speaker > 0 && s.FirstWord >= 0 && s.FirstWord < words.Count && s.LastWord >= s.FirstWord)
            {
                votes[speaker] += count;
                for (int i = s.FirstWord; i <= s.LastWord && i < words.Count; i++)
                    words[i] = words[i] with { Speaker = speaker };
            }
            sentences.Add(s with { Speaker = speaker });
        }
        return votes[1] >= 6 && votes[2] >= 6 ? tr with { Words = words, Sentences = sentences } : tr;
    }
}
