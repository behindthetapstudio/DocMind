using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace DocMind.Core;

/// Which AI models this instance uses. Episode 5 and 8: everything talks to the Microsoft.Extensions.AI
/// interfaces (IChatClient, IEmbeddingGenerator), so Azure OpenAI, Ollama or the offline stand-ins are
/// a configuration change, not a code change.
public sealed record AiModels(
    IChatClient? Chat,                                          // null = no language model: quote the best sentences instead
    string ChatName,
    IEmbeddingGenerator<string, Embedding<float>> Embedder,
    string EmbedderName,
    int Dimensions,
    bool CanShortenVectors);                                    // text-embedding-3 can; most other models can't

/// The offline stand-in for an embedding model: "feature hashing". Each word and word pair is hashed to
/// one of 512 slots. Texts that share words end up close together; texts that share only meaning don't.
/// That gap ("time off" vs "leave") is exactly what a real embedding model closes. Episode 5.
public sealed partial class HashEmbedder(int dimensions = 512) : IEmbeddingGenerator<string, Embedding<float>>
{
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var result = new GeneratedEmbeddings<Embedding<float>>(values.Select(v => new Embedding<float>(Embed(v))));
        return Task.FromResult(result);
    }

    float[] Embed(string text)
    {
        var v = new float[dimensions];
        var words = Word().Matches(text.ToLowerInvariant()).Select(m => Stem(m.Value)).ToList();
        for (var i = 0; i < words.Count; i++)
        {
            Add(v, words[i], 1f);
            if (i > 0) Add(v, words[i - 1] + " " + words[i], 0.5f);
        }
        var norm = MathF.Sqrt(v.Sum(x => x * x));
        if (norm > 0) for (var i = 0; i < v.Length; i++) v[i] /= norm;
        return v;
    }

    void Add(float[] v, string token, float weight)
    {
        var h = Fnv(token);                  // a stable hash: string.GetHashCode changes every run
        v[h % (uint)dimensions] += (h & 0x80000000) == 0 ? weight : -weight;
    }

    static uint Fnv(string s) { var h = 2166136261u; foreach (var ch in s) { h ^= ch; h *= 16777619; } return h; }
    static string Stem(string w) => w.Length > 4 && w.EndsWith('s') ? w[..^1] : w;

    [GeneratedRegex(@"[\p{L}\p{N}]+")] private static partial Regex Word();

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;
    public void Dispose() { }
}
