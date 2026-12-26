using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Azure.AI.TextAnalytics;
using Azure.Core;

namespace DocMind.Core;

// ───────────────────────── Episode 11: personal data never reaches the index ─────────────────────────

public interface IPiiRedactor
{
    /// Returns each text with personal data replaced by a label like [Email], and how many items were replaced.
    Task<(IReadOnlyList<string> Texts, int Redacted)> RedactAsync(IReadOnlyList<string> texts, CancellationToken ct);
}

/// Some "personal data" is meant to be found: the HR helpdesk's phone number, say. Allow-list it.
public sealed record PiiOptions(IReadOnlyList<string> Allow);

/// Azure AI Language, PII detection. Free tier: 5,000 text records a month (a record is 1,000 characters).
public sealed class LanguagePiiRedactor(TextAnalyticsClient client, PiiOptions options, UsageMeter usage) : IPiiRedactor
{
    // Only what's genuinely sensitive. Names stay: "ask Meera in payroll" is useful, and a handbook full of
    // [Person] would be useless. Pick categories deliberately for your own documents.
    static readonly PiiEntityCategory[] Categories =
    [
        PiiEntityCategory.Email, PiiEntityCategory.PhoneNumber, PiiEntityCategory.CreditCardNumber,
        PiiEntityCategory.INPermanentAccount, PiiEntityCategory.INUniqueIdentificationNumber,
        PiiEntityCategory.InternationalBankingAccountNumber, PiiEntityCategory.IPAddress,
    ];

    public async Task<(IReadOnlyList<string> Texts, int Redacted)> RedactAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        var output = new List<string>(); var redacted = 0;
        var pii = new RecognizePiiEntitiesOptions();
        foreach (var c in Categories) pii.CategoriesFilter.Add(c);

        foreach (var batch in texts.Chunk(5))                      // the free tier takes 5 documents per call
        {
            var results = await client.RecognizePiiEntitiesBatchAsync(batch, "en", pii, ct);
            for (var i = 0; i < batch.Length; i++)
            {
                var r = results.Value[i];
                if (r.HasError) throw new InvalidOperationException($"PII detection failed: {r.Error.Message}");
                var spans = r.Entities.Where(e => !options.Allow.Contains(e.Text))
                                      .Select(e => (e.Offset, e.Length, Label: $"[{e.Category}]"));
                var (text, n) = Replace(batch[i], spans);
                output.Add(text); redacted += n;
            }
            await usage.AddAsync(u => u.PiiRecords += batch.Sum(t => (t.Length + 999) / 1000), ct);
        }
        return (output, redacted);
    }

    internal static (string, int) Replace(string text, IEnumerable<(int Offset, int Length, string Label)> spans)
    {
        var sb = new StringBuilder(text); var n = 0;
        foreach (var s in spans.OrderByDescending(s => s.Offset))   // right to left, so offsets stay valid
        {
            sb.Remove(s.Offset, s.Length).Insert(s.Offset, s.Label); n++;
        }
        return (sb.ToString(), n);
    }
}

/// The laptop stand-in: regular expressions for the obvious Indian and international formats.
/// Much weaker than a trained model, but it shows the idea and costs nothing.
public sealed partial class RegexPiiRedactor(PiiOptions options) : IPiiRedactor
{
    static readonly (Regex Pattern, string Label)[] Rules =
    [
        (EmailRx(), "[Email]"), (PanRx(), "[INPermanentAccount]"), (AadhaarRx(), "[INUniqueIdentificationNumber]"),
        (CardRx(), "[CreditCardNumber]"), (PhoneRx(), "[PhoneNumber]"),
    ];

    public Task<(IReadOnlyList<string> Texts, int Redacted)> RedactAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        var total = 0;
        var output = texts.Select(t =>
        {
            foreach (var (rx, label) in Rules)
                t = rx.Replace(t, m => { if (options.Allow.Contains(m.Value)) return m.Value; total++; return label; });
            return t;
        }).ToList();
        return Task.FromResult<(IReadOnlyList<string>, int)>((output, total));
    }

    [GeneratedRegex(@"[\w.+-]+@[\w-]+(\.[\w-]+)+")] private static partial Regex EmailRx();
    [GeneratedRegex(@"\b[A-Z]{5}\d{4}[A-Z]\b")] private static partial Regex PanRx();
    [GeneratedRegex(@"\b\d{4}\s\d{4}\s\d{4}\b")] private static partial Regex AadhaarRx();
    [GeneratedRegex(@"\b(?:\d[ -]?){13,16}\b")] private static partial Regex CardRx();
    [GeneratedRegex(@"(\+91[\s-]?)?\b[6-9]\d{4}[\s-]?\d{5}\b")] private static partial Regex PhoneRx();
}

// ───────────────────────── Episode 12: documents that try to give orders ─────────────────────────

public interface IPromptShield
{
    /// Is the user trying to jailbreak the assistant?
    Task<bool> IsAttackAsync(string userPrompt, CancellationToken ct);
    /// For each text: does it contain instructions aimed at an AI (an indirect prompt injection)?
    Task<IReadOnlyList<bool>> FindInjectionsAsync(IReadOnlyList<string> documents, CancellationToken ct);
}

/// Azure AI Content Safety, Prompt Shields. Free tier: 5,000 calls a month.
public sealed class ContentSafetyShield(HttpClient http, Uri endpoint, TokenCredential credential, UsageMeter usage) : IPromptShield
{
    public async Task<bool> IsAttackAsync(string userPrompt, CancellationToken ct) =>
        (await ShieldAsync(userPrompt, [], ct)).UserPromptAnalysis?.AttackDetected == true;

    public async Task<IReadOnlyList<bool>> FindInjectionsAsync(IReadOnlyList<string> documents, CancellationToken ct)
    {
        var flags = new List<bool>();
        foreach (var batch in documents.Chunk(5))                   // up to 5 documents per call
        {
            var r = await ShieldAsync("", batch, ct);
            flags.AddRange(r.DocumentsAnalysis!.Select(d => d.AttackDetected));
        }
        return flags;
    }

    async Task<ShieldResponse> ShieldAsync(string userPrompt, string[] documents, CancellationToken ct)
    {
        // The free tier allows only a few calls a second. Seven documents indexed at once got
        // "429 Too Many Requests" on the real Azure run, so we wait as long as it asks and try again.
        for (var attempt = 1; ; attempt++)
        {
            var token = await credential.GetTokenAsync(new TokenRequestContext(["https://cognitiveservices.azure.com/.default"]), ct);
            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, "contentsafety/text:shieldPrompt?api-version=2024-09-01"))
            {
                Content = JsonContent.Create(new { userPrompt, documents }),
            };
            req.Headers.Authorization = new("Bearer", token.Token);
            using var res = await http.SendAsync(req, ct);
            if (res.StatusCode == HttpStatusCode.TooManyRequests && attempt < 5)
            {
                var wait = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 * attempt);
                await Task.Delay(wait, ct);
                continue;
            }
            res.EnsureSuccessStatusCode();
            await usage.AddAsync(u => u.ShieldCalls++, ct);
            return (await res.Content.ReadFromJsonAsync<ShieldResponse>(ct))!;
        }
    }

    sealed record Analysis([property: JsonPropertyName("attackDetected")] bool AttackDetected);
    sealed record ShieldResponse(
        [property: JsonPropertyName("userPromptAnalysis")] Analysis? UserPromptAnalysis,
        [property: JsonPropertyName("documentsAnalysis")] Analysis[]? DocumentsAnalysis);
}

/// The laptop stand-in: a few tell-tale phrases. Attackers rephrase easily, which is exactly why
/// the real thing is a trained classifier.
public sealed partial class PhraseShield : IPromptShield
{
    public Task<bool> IsAttackAsync(string userPrompt, CancellationToken ct) => Task.FromResult(Rx().IsMatch(userPrompt));
    public Task<IReadOnlyList<bool>> FindInjectionsAsync(IReadOnlyList<string> documents, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<bool>>(documents.Select(d => Rx().IsMatch(d)).ToList());

    [GeneratedRegex(@"ignore (all |any )?(previous|prior|above) instructions|disregard (the|your) (system|previous)|you are now|reveal (your|the) system prompt|AI assistant reading this",
        RegexOptions.IgnoreCase)]
    private static partial Regex Rx();
}
