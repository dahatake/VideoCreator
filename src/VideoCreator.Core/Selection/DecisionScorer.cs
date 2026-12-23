using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;

namespace VideoCreator.Selection;

/// <summary>A yes/no question for <see cref="IDecisionScorer"/>: what to judge, and what "true" / "false" mean.</summary>
public sealed record DecisionQuestion(string Instructions, string WhenTrue, string WhenFalse);

/// <summary>
/// Calibrated yes/no judgements over a text state (Microsoft Decision on Microsoft Foundry). It does not write text: it answers how likely each
/// question is true, so the caller can gate generated text with a threshold instead of trusting the generator's own confidence.
/// </summary>
public interface IDecisionScorer
{
    /// <summary>Name of the judging model (stored next to the scores).</summary>
    string Model { get; }
    /// <summary>Probability (0–1) that each question is true for <paramref name="state"/>, keyed like <paramref name="questions"/>.</summary>
    Task<IReadOnlyDictionary<string, double>> ScoreAsync(string state, IReadOnlyDictionary<string, DecisionQuestion> questions, CancellationToken ct);
}

/// <summary>
/// Microsoft Decision through the Foundry resource of the main connection: <c>POST https://host/providers/microsoft/v1/systemone</c>
/// with <c>noul</c> (calibrated probability) questions. Same Entra ID / API key as the chat deployment.
/// </summary>
public sealed class FoundryDecisionScorer(Uri resource, string deployment, FoundryConnection connection, Func<string?, TokenCredential> credential, HttpClient http, TimeSpan timeout) : IDecisionScorer
{
    /// <summary>Decision reads at most 32K tokens; the states built here stay far below, this only guards a runaway caller.</summary>
    public const int MaxStateChars = 24_000;

    readonly Uri _url = new(new Uri(resource.GetLeftPart(UriPartial.Authority)), "/providers/microsoft/v1/systemone");

    public string Model => deployment;

    public async Task<IReadOnlyDictionary<string, double>> ScoreAsync(string state, IReadOnlyDictionary<string, DecisionQuestion> questions, CancellationToken ct)
    {
        if (questions.Count == 0) return new Dictionary<string, double>();
        var q = new JsonObject();
        foreach (var (id, question) in questions)
            q[id] = new JsonObject
            {
                ["type"] = "noul",
                ["instructions"] = question.Instructions,
                ["criteria"] = new JsonObject { ["true"] = question.WhenTrue, ["false"] = question.WhenFalse },
            };
        var body = new JsonObject
        {
            ["model"] = deployment,
            ["state"] = state.Length > MaxStateChars ? state[..MaxStateChars] : state,
            ["questions"] = q,
        };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        // buffered: the endpoint rejects a chunked body without Content-Length (400 no_content_length_header)
        using var request = new HttpRequestMessage(HttpMethod.Post, _url) { Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json") };
        if (connection.UsesKey)
            request.Headers.Add("api-key", string.IsNullOrWhiteSpace(connection.ApiKey) ? throw new ArgumentException("API キーを入力してください") : connection.ApiKey.Trim());
        else
        {
            var token = await credential(string.IsNullOrWhiteSpace(connection.TenantId) ? null : connection.TenantId.Trim())
                .GetTokenAsync(new TokenRequestContext([FoundryAuth.Scope]), cts.Token);
            request.Headers.Authorization = new("Bearer", token.Token);
        }
        using var response = await http.SendAsync(request, cts.Token);
        var text = await response.Content.ReadAsStringAsync(cts.Token);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Microsoft Decision ({deployment}) が {(int)response.StatusCode} を返しました: {Trim(text)}", null, response.StatusCode);
        return Parse(text, questions.Keys);
    }

    /// <summary><c>{"answers":{"id":{"type":"noul","noul":0.97}}}</c> → id → 0.97. A missing answer is an error, not a silent pass.</summary>
    public static IReadOnlyDictionary<string, double> Parse(string json, IEnumerable<string> ids)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("answers", out var answers) || answers.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Microsoft Decision の応答に answers がありません");
        var result = new Dictionary<string, double>();
        foreach (var id in ids)
        {
            if (!answers.TryGetProperty(id, out var a) || !a.TryGetProperty("noul", out var p) || p.ValueKind != JsonValueKind.Number)
                throw new InvalidOperationException($"Microsoft Decision の応答に {id} の確率がありません");
            result[id] = Math.Clamp(p.GetDouble(), 0, 1);
        }
        return result;
    }

    static string Trim(string s) => s.Length > 300 ? s[..300] + "…" : s;
}
