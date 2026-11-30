using System.Text.Json;
using VideoCreator.Models;

namespace VideoCreator.Selection;

/// <summary>
/// Proper nouns the recogniser wrote by sound (「おーぱす」「エムエーアイ」), confirmed on the web: the AI connection searches the names the talk is about
/// and returns the official spelling (「Opus」「MAI」). A fix is kept only when its page is one the search tool itself returned, the misheard text really is in the
/// transcript, and the spelling is a single short name; <see cref="Apply"/> then rewrites the words (ids and times stay) so captions, hooks and checks all see it.
/// </summary>
public static class TermSearch
{
    public const int MaxTerms = 20, MaxPromptChars = 6000, MaxTermLength = 30, MinHeardLength = 3;

    public const string WireSchema = """
{"type":"object","additionalProperties":false,"required":["terms"],"properties":{
 "topic":{"type":"string","description":"what the talk is about, in a few words"},
 "terms":{"type":"array","description":"0-20 proper nouns the recogniser misheard","items":{"type":"object","additionalProperties":false,"required":["heard","text","source_url","source_title"],"properties":{
  "heard":{"type":"array","items":{"type":"string"},"description":"how the name was written in the transcript, copied exactly (each form once)"},
  "text":{"type":"string","description":"the official spelling, max 30 characters"},
  "source_url":{"type":"string","description":"the exact URL of the search result that shows this spelling"},
  "source_title":{"type":"string"}}}}}}
""";

    public static string Instructions(string language) =>
        "You proofread the automatic speech-recognition transcript of a video. The recogniser often writes English product, model, company, service and technical names by their sound " +
        "(in Japanese: kana such as おーぱす for Opus, エムエーアイ for MAI, ジーピーティー for GPT, ギットハブ for GitHub).\n" +
        "1. Work out what the talk is about. Use that topic to decide which name was meant (in a talk about generative AI, おーぱす is the Claude model Opus).\n" +
        "2. Pick the names that were clearly misheard. Skip ordinary words, names already spelled correctly, people's names you cannot confirm, and anything you are unsure about.\n" +
        "3. Use the web search tool to confirm the official spelling of each. Search with the candidate name and the topic only; never put sentences of the transcript into a query.\n" +
        $"4. Return at most {MaxTerms} items. heard = the text exactly as it appears in the transcript ({MinHeardLength}+ characters, copy every form that appears), text = the official spelling (at most {MaxTermLength} characters, one name, no explanation).\n" +
        "5. source_url must be the exact URL of a page your search returned. Never write a URL you did not get from the search tool. If nothing is confirmed, return an empty terms array.\n" +
        $"The transcript language is {language}. Output JSON only, matching this schema:\n" + WireSchema;

    public static string Prompt(Transcript tr, IEnumerable<string> known)
    {
        var text = tr.FullText;
        if (text.Length > MaxPromptChars) text = text[..MaxPromptChars];
        var names = known.Where(k => k.Length > 0).Distinct().Take(50).ToList();
        return (names.Count > 0 ? $"Already registered (do not return these): {string.Join(", ", names)}\n" : "") + "Transcript:\n" + text;
    }

    public static async Task<(List<TermFix>? Fixes, List<string> Notes)> FetchAsync(IWebSearch search, Transcript tr, IEnumerable<string> known, CancellationToken ct)
    {
        WebSearchReply reply;
        try { reply = await search.SearchAsync(Instructions(tr.Language), Prompt(tr, known), ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return (null, [$"固有名詞の確認: Web 検索に失敗したため、書き起こしのままにします（{ex.Message}）"]); }
        return Build(reply, tr, known);
    }

    public static (List<TermFix>? Fixes, List<string> Notes) Build(WebSearchReply reply, Transcript tr, IEnumerable<string>? known = null)
    {
        var notes = new List<string>();
        var json = SelectionPrompt.ExtractJsonObject([reply.Text], "terms");
        if (json == null) return (null, ["固有名詞の確認: Web 検索の結果を読み取れなかったため、書き起こしのままにします"]);
        using var doc = JsonDocument.Parse(json);
        static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
        var returned = reply.Sources.Select(s => (key: NewsTickerService.NormalizeUrl(s.Url), s)).Where(x => x.key != null).GroupBy(x => x.key!).ToDictionary(g => g.Key, g => g.First().s);
        var spoken = Joined(tr);
        var registered = (known ?? []).Select(k => k.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fixes = new List<TermFix>();
        int unverified = 0, absent = 0, invalid = 0;
        foreach (var e in doc.RootElement.TryGetProperty("terms", out var arr) && arr.ValueKind == JsonValueKind.Array ? arr.EnumerateArray() : Enumerable.Empty<JsonElement>())
        {
            var text = Str(e, "text").ReplaceLineEndings(" ");
            var heard = e.TryGetProperty("heard", out var h) && h.ValueKind == JsonValueKind.Array
                ? h.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.Trim()).Where(x => x.Length > 0).Distinct().ToList() : [];
            if (text.Length == 0 || text.Length > MaxTermLength || heard.Count == 0) { invalid++; continue; }
            if (NewsTickerService.NormalizeUrl(Str(e, "source_url")) is not { } key || !returned.TryGetValue(key, out var src)) { unverified++; continue; }
            var title = Str(e, "source_title");
            foreach (var form in heard)
            {
                if (form.Length < MinHeardLength || form.Equals(text, StringComparison.OrdinalIgnoreCase) || registered.Contains(form)) { invalid++; continue; }
                if (!spoken.Contains(form, StringComparison.OrdinalIgnoreCase)) { absent++; continue; }
                if (fixes.Any(f => f.Heard.Equals(form, StringComparison.OrdinalIgnoreCase))) continue;
                fixes.Add(new TermFix(form, text, src.Url, title.Length > 0 ? title : src.Title));
                if (fixes.Count == MaxTerms) break;
            }
            if (fixes.Count == MaxTerms) break;
        }
        if (unverified > 0) notes.Add($"固有名詞の確認: 検索結果に無い出典を挙げた {unverified} 件を除きました");
        if (absent > 0) notes.Add($"固有名詞の確認: 書き起こしにない聞こえ方の {absent} 件を除きました");
        if (invalid > 0) notes.Add($"固有名詞の確認: 条件に合わない {invalid} 件を除きました");
        return (fixes, notes);
    }

    static string Joined(Transcript tr) => string.Concat(tr.Words.Select(w => w.Text));

    /// <summary>
    /// Rewrites every occurrence of each misheard form (longest first) across the recogniser's words: the spelling goes into the word the form starts in, the words it
    /// covered keep their ids and times with the rest of their text (possibly empty), so captions, evidence ids and cuts stay valid.
    /// </summary>
    public static (Transcript Transcript, Dictionary<TermFix, int> Counts) Apply(Transcript tr, IReadOnlyList<TermFix> fixes)
    {
        var words = tr.Words.Select(w => w).ToList();
        var counts = new Dictionary<TermFix, int>();
        foreach (var fix in fixes.OrderByDescending(f => f.Heard.Length))
        {
            if (fix.Heard.Length == 0 || fix.Heard.Equals(fix.Text, StringComparison.OrdinalIgnoreCase)) continue;
            var starts = new int[words.Count]; int pos = 0;
            for (int k = 0; k < words.Count; k++) { starts[k] = pos; pos += words[k].Text.Length; }
            var all = string.Concat(words.Select(w => w.Text));
            var hits = new List<int>();
            for (int at = all.IndexOf(fix.Heard, StringComparison.OrdinalIgnoreCase); at >= 0; at = all.IndexOf(fix.Heard, at + fix.Heard.Length, StringComparison.OrdinalIgnoreCase)) hits.Add(at);
            if (hits.Count == 0) continue;
            // from the end, so earlier offsets stay valid
            foreach (var at in Enumerable.Reverse(hits))
            {
                int end = at + fix.Heard.Length;
                int i = 0;
                while (starts[i] + words[i].Text.Length <= at) i++;
                int j = i;
                while (starts[j] + words[j].Text.Length < end) j++;
                var first = words[i].Text; var last = words[j].Text;
                var head = first[..(at - starts[i])];
                var tail = last[(end - starts[j])..];
                if (i == j) words[i] = words[i] with { Text = head + fix.Text + tail };
                else
                {
                    words[i] = words[i] with { Text = head + fix.Text };
                    for (int k = i + 1; k < j; k++) words[k] = words[k] with { Text = "" };
                    words[j] = words[j] with { Text = tail };
                }
                counts[fix] = counts.GetValueOrDefault(fix) + 1;
            }
        }
        if (counts.Count == 0) return (tr, counts);
        var sentences = tr.Sentences.Select(s => s with { Text = VideoLanguages.JoinWords(words.Skip(s.FirstWord).Take(s.LastWord - s.FirstWord + 1).Select(w => w.Text), tr.Language) }).ToList();
        return (tr with { Words = words, Sentences = sentences }, counts);
    }
}
