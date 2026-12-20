using System.Globalization;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Presets;
using VideoCreator.Qa;
using VideoCreator.Rendering;

namespace VideoCreator.Tests;

/// <summary>Shouted retorts in the variety look: detection, face, size, hit — docs/IMPLEMENTATION.md §27.</summary>
public class ShoutTests : IAsyncLifetime
{
    static readonly CultureInfo IC = CultureInfo.InvariantCulture;
    readonly string _dir = Path.Combine(Path.GetTempPath(), "vc-shout-" + Guid.NewGuid().ToString("N")[..8]);
    CancellationToken Ct => TestContext.Current.CancellationToken;
    FFmpeg Ff => Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1");
    static Preset P3 => Fixtures.Presets["P3"];
    const int W = 1080, H = 1920;

    public ValueTask InitializeAsync() { Directory.CreateDirectory(_dir); return ValueTask.CompletedTask; }
    public ValueTask DisposeAsync() { try { Directory.Delete(_dir, true); } catch { } return ValueTask.CompletedTask; }

    ShoutFont Font => ShoutFont.Load(Ff.FontsDir) ?? throw new InvalidOperationException("run scripts/get-tools.ps1 (Dela Gothic One)");

    static EditPlan Plan(Preset p, List<Telop> telops, double dur = 10) => new()
    {
        EditplanId = "e", ProjectId = "p", Preset = p.Ref, Telops = telops, Audio = new AudioSpec { Master = "a1" },
        Timeline = [new Clip { ClipId = "c1", AssetId = "a1", SrcIn = 0, SrcOut = dur }],
    };

    static Telop Cap(string id, double s, double e, string text, string style = "Caption", params string[] words) =>
        new() { Id = id, Type = TelopType.Caption, Start = s, End = e, Text = text, Style = style, SourceWordIds = [.. words] };

    /// <summary>A 60 s talk of one speaker at −30 dB; word i runs i·1.5 … i·1.5 + 1.0 s, <paramref name="loud"/> sets a word's level and
    /// a caption made by <see cref="At"/> sets the words that were said.</summary>
    static (Transcript Tr, SignalSet Sig) Talk(Dictionary<int, double> loud, params Telop[] said)
    {
        var text = said.ToDictionary(t => int.Parse(t.SourceWordIds[0][1..]), t => t.Text);
        var words = Enumerable.Range(0, 40).Select(i => new Word($"w{i}", i * 1.5, i * 1.5 + 1.0, text.GetValueOrDefault(i, "話です"), 1)).ToList();
        var lo = Enumerable.Repeat(-30.0, 600).ToList();
        foreach (var (i, db) in loud) for (int k = (int)(i * 15); k < (int)(i * 15) + 10; k++) lo[k] = db;
        return (new Transcript { Provider = "test", Words = words, Duration = 60 }, new SignalSet { Loudness100Ms = lo, MedianLoudness = -30 });
    }

    static Telop At(int word, string id, string text) => Cap(id, word * 1.5, word * 1.5 + 1.0, text, "Caption", $"w{word}");

    [Fact]
    public void Retort_words_are_matched_on_the_bare_text()
    {
        foreach (var s in new[] { "なんでやねん", "いやいや多すぎだろ", "嘘でしょ？", "マジか", "えっ", "高すぎ", "どういうこと", "何それ", "知らんがな", "もうええわ" }) Assert.True(ShoutDetector.IsRetort(s), s);
        foreach (var s in new[] { "なんですよね", "なんでしょうか", "えっと", "おいしい", "いやーそうですね", "話です", "いやこれはすごい", "いいんじゃないか" }) Assert.False(ShoutDetector.IsRetort(s), s);
        Assert.True(ShoutDetector.IsRetort("ダメじゃないか"));
        Assert.True(ShoutDetector.IsBackchannel("はいはい")); Assert.True(ShoutDetector.IsBackchannel("えっと、それは"));
        Assert.Equal((1, 4, 8), (ShoutDetector.MaxItems(10), ShoutDetector.MaxItems(60), ShoutDetector.MaxItems(900)));
    }

    [Fact] // a retort word with a raised voice; not loudness alone, not backchannels, not 「なんです」, 4 s apart, never under a punch telop
    public void Detector_picks_raised_retorts_from_words_and_loudness()
    {
        var telops = new List<Telop>
        {
            At(5, "quiet", "いやいやそれは"),            // retort word but only +2 dB
            At(10, "cue", "多すぎだろ"),                 // +5 dB, retort → shout
            At(11, "near", "マジかよ"),                  // +5 dB, retort, but 1.5 s after the first
            At(20, "desu", "なんですよね"),              // +5 dB, not a retort
            At(25, "aizuchi", "はいはい"),               // +15 dB backchannel
            At(30, "loud", "本当にすごい"),               // +10 dB at the start of an utterance, but no retort word: a reaction, not a ツッコミ
            At(35, "under", "嘘でしょ"),                 // +6 dB retort, but an emphasis telop is on screen
            At(15, "polite", "バラバラ"),                // +12 dB onset, but said 「バラバラですね」: polite agreement, not a retort
            At(38, "short", "いや"),                     // +10 dB retort word, but too short to read as a shout
            new() { Id = "emph", Type = TelopType.Emphasis, Start = 52, End = 54, Text = "ウソ", Style = "Emph" },
        };
        var (tr, sig) = Talk(new() { [10] = -25, [11] = -25, [20] = -25, [25] = -15, [30] = -20, [35] = -24, [5] = -28, [15] = -18, [38] = -20 },
            [.. telops.Where(t => t.Type == TelopType.Caption && t.Id != "polite"), At(15, "polite", "バラバラですね")]);
        var notes = new List<string>();
        var result = ShoutDetector.Apply(telops, tr, sig, P3, new Canvas(W, H), 60, notes);
        Assert.Equal(["cue"], result.Where(t => t.Style == "Shout").Select(t => t.Id).ToList());
        Assert.Contains(notes, n => n.Contains("「嘘でしょ」") && n.Contains("「ウソ」"));
        Assert.Contains(notes, n => n.Contains("1 件"));
        Assert.Equal(telops.Count, result.Count);
    }

    [Fact] // the variety exchange: a quiet-miked partner's retort counts against their own level; the boke's loud excitement does not shout
    public void Retort_in_a_two_person_exchange_is_judged_per_speaker()
    {
        var words = Enumerable.Range(0, 40).Select(i => new Word($"w{i}", i * 1.5, i * 1.5 + 1.0, "話です", i % 2)).ToList();
        var lo = Enumerable.Range(0, 600).Select(k => k / 15 % 2 == 0 ? -30.0 : -36.0).ToList();   // speaker 0 at −30 dB, speaker 1 at −36 dB
        void Say(int i, string text, double db) { words[i] = words[i] with { Text = text }; for (int k = i * 15; k < i * 15 + 10; k++) lo[k] = db; }
        Say(5, "なんでやねん", -31);     // speaker 1: +5 dB on their own level, −1 dB on the room
        Say(12, "最高やこれ", -18);      // speaker 0: +12 dB, no retort word
        Say(21, "何それ", -32);          // speaker 1: +4 dB
        var telops = new List<Telop> { At(5, "retort", "なんでやねん"), At(12, "excited", "最高やこれ"), At(21, "what", "何それ") };
        var notes = new List<string>();
        var result = ShoutDetector.Apply(telops, new Transcript { Provider = "test", Words = words, Duration = 60 },
            new SignalSet { Loudness100Ms = lo, MedianLoudness = -33 }, P3, new Canvas(W, H), 60, notes);
        Assert.Equal(["retort", "what"], result.Where(t => t.Style == "Shout").Select(t => t.Id).ToList());
        Assert.Contains(notes, n => n.Contains("2 件") && n.Contains("+5.0 dB"));
        Assert.Equal(telops, ShoutDetector.Apply(telops, new Transcript { Provider = "test", Words = words, Duration = 60, Language = "en-US" },
            new SignalSet { Loudness100Ms = lo, MedianLoudness = -33 }, P3, new Canvas(W, H), 60, []));
    }

    [Fact] // a line too long for one shout line stays a caption (and says so)
    public void Too_long_lines_are_not_shouted()
    {
        var (tr, sig) = Talk(new() { [10] = -20 }, At(10, "said", "いやいやいやいやそれはないだろう"));
        var (tr6, _) = Talk(new() { [10] = -20 }, At(10, "said", "なんでやねん"));
        var notes = new List<string>();
        var result = ShoutDetector.Apply([At(10, "long", "いやいやいやいやそれはないだろう")], tr, sig, P3, new Canvas(W, H), 60, notes);
        Assert.Equal("Caption", result[0].Style);
        Assert.Equal("Shout", ShoutDetector.Apply([At(10, "max", "なんでやねん")], tr6, sig, P3, new Canvas(W, H), 60, []).Single().Style);   // 6 characters is the most at full size
        Assert.Contains(notes, n => n.Contains("1 行に収まらない"));
    }

    [Fact]
    public void A_shout_gets_the_hit()
    {
        var (sfx, _) = SfxPlanner.Plan([], [Cap("s", 3, 4, "なんでやねん", "Shout"), Cap("c", 6, 7, "普通の字幕")], "heavy", 10);
        Assert.Equal([new SfxEvent("hit", 3, SfxPlanner.ShoutHitDb)], sfx);
    }

    [Fact] // the face changes only when the file is there and has every character; any other look draws a plain caption
    public void Shout_face_needs_the_font_and_its_glyphs()
    {
        Assert.True(Font.Covers("なんでやねん 多すぎだろ嘘マジ100"), "Dela Gothic One covers kana and common kanji");
        Assert.False(Font.Covers("〰"));
        string Ass(string text, ShoutFont? f) => AssWriter.Write(Plan(P3, [Cap("s", 0, 2, text, "Shout")]), P3, shoutFont: f);
        Assert.Contains($@"\fn{ShoutFont.Family}\fs{AssWriter.Variety.ShoutFontPx}", Ass("なんでやねん", Font));
        Assert.Contains($@"\fs{AssWriter.Variety.ShoutPx}", Ass("なんでやねん", null));
        Assert.DoesNotContain(@"\fn", Ass("いや〰", Font));
        var p4 = Fixtures.Presets["P4"];
        Assert.Equal(AssWriter.Write(Plan(p4, [Cap("s", 0, 2, "なんでやねん")]), p4), AssWriter.Write(Plan(p4, [Cap("s", 0, 2, "なんでやねん", "Shout")]), p4, shoutFont: Font));
        Assert.Throws<PresetValidationException>(() => PresetStore.Validate(p4 with { Telop = p4.Telop with { Types = [.. p4.Telop.Types, "shout"] } }));
    }

    [Fact] // the review switch: style and hit together, recorded; a sound already at that time is kept; only captions
    public void Review_switch_toggles_shout_and_its_hit()
    {
        var plan = Plan(P3, [Cap("c", 2, 3, "なんでやねん"), new() { Id = "e", Type = TelopType.Emphasis, Start = 5, End = 6, Text = "ウソ", Style = "Emph" }]);
        var on = PlanEditor.Apply(plan, [new PlanOp("set_shout", "c", Enabled: true)]);
        Assert.Equal("Shout", on.Telops[0].Style);
        Assert.Equal([new SfxEvent("hit", 2, SfxPlanner.ShoutHitDb)], on.Audio.Sfx);
        Assert.Equal(("set_shout", "Caption", "Shout"), (on.Provenance.Edits[^1].Op, on.Provenance.Edits[^1].From, on.Provenance.Edits[^1].To));
        var off = PlanEditor.Apply(on, [new PlanOp("set_shout", "c", Enabled: false)]);
        Assert.Equal("Caption", off.Telops[0].Style);
        Assert.Empty(off.Audio.Sfx);
        var withPop = plan with { Audio = plan.Audio with { Sfx = [new SfxEvent("pop", 2.1, -2)] } };
        Assert.Equal([new SfxEvent("pop", 2.1, -2)], PlanEditor.Apply(withPop, [new PlanOp("set_shout", "c", Enabled: true)]).Audio.Sfx);
        Assert.Throws<ArgumentException>(() => PlanEditor.Apply(plan, [new PlanOp("set_shout", "e", Enabled: true)]));
    }

    /// <summary>Glyph bounding box drawn by libass at t = 1 s (luminance &gt; 48 on black).</summary>
    async Task<(int x1, int x2, int y1, int y2)> MeasureAsync(EditPlan plan, string name)
    {
        var ass = Path.Combine(_dir, name + ".ass");
        await File.WriteAllTextAsync(ass, AssWriter.Write(plan, P3, shoutFont: Font), new System.Text.UTF8Encoding(false), Ct);
        using var ms = new MemoryStream();
        await Ff.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"color=black:s={W}x{H}:r=10:d={(plan.Duration + 1).ToString(IC)}",
            "-vf", $"subtitles={FFmpeg.FilterPath(ass)}:fontsdir={FFmpeg.FilterPath(Ff.FontsDir)},select='eq(n,10)'", "-fps_mode", "passthrough", "-frames:v", "1", "-pix_fmt", "gray", "-f", "rawvideo", "-"], Ct, stdout: ms);
        var buf = ms.ToArray(); Assert.Equal(W * H, buf.Length);
        int x1 = W, x2 = -1, y1 = H, y2 = -1;
        for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) if (buf[y * W + x] > 48) { x1 = Math.Min(x1, x); x2 = Math.Max(x2, x); y1 = Math.Min(y1, y); y2 = Math.Max(y2, y); }
        return (x1, x2, y1, y2);
    }

    [Fact] // measured on what libass draws: taller than the caption, same baseline area, inside the safe zone and the layout rect; H-05 agrees
    public async Task Rendered_shout_is_bigger_and_stays_in_the_safe_zone()
    {
        const string text = "なんでやねん";
        var cap = await MeasureAsync(Plan(P3, [Cap("c", 0, 5, text)]), "cap");
        var plan = Plan(P3, [Cap("s", 0, 5, text, "Shout")]);
        var shout = await MeasureAsync(plan, "shout");
        Assert.True(shout.x2 > 0, "nothing drawn");
        double ratio = (shout.y2 - shout.y1) / (double)(cap.y2 - cap.y1);
        Assert.InRange(ratio, 1.2, 1.6);
        Assert.True(Math.Abs(shout.y2 - cap.y2) <= 24, $"bottoms {cap.y2} / {shout.y2}");
        var (top, bottom, left, right) = QaEngine.SafeZone;
        Assert.True(shout.y1 >= top && shout.y2 <= H - bottom && shout.x1 >= left && shout.x2 <= W - right, $"{shout}");
        var rect = TelopLayout.Resolve(plan, P3)["s"].Bounds!;
        Assert.True(shout.y1 >= rect.Top && shout.y2 <= rect.Bottom, $"drawn y{shout.y1}-{shout.y2}, rect {rect.Top:F0}-{rect.Bottom:F0}");
        var qa = await new QaEngine(Ff).SafeZoneAsync(new QaContext(plan, P3, Fixtures.Talk, ["a1"], []), Path.Combine(_dir, "qa"), Ct);
        Assert.True(qa.Status == QaStatus.Pass, qa.Measured);
    }
}
