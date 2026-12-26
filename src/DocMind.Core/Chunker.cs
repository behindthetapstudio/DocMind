using System.Text.RegularExpressions;
using DocMind.Contracts;
using Microsoft.ML.Tokenizers;

namespace DocMind.Core;

/// Counts tokens the way gpt-4.1 and text-embedding-3 do (the o200k vocabulary).
/// Every limit and every price in AI is in tokens, so we count them ourselves. Episodes 4 and 15.
public sealed class TokenCounter
{
    readonly Tokenizer _tokenizer = TiktokenTokenizer.CreateForModel("gpt-4o");   // same o200k encoding as gpt-4.1
    public int Count(string text) => _tokenizer.CountTokens(text);
}

/// Episode 4: split documents into chunks that each make sense on their own.
///  • never mix two sections: a chunk belongs to one heading
///  • about 400 tokens: small enough to be precise, big enough to hold a whole rule
///  • a little overlap, so a sentence near a boundary is findable from both sides
public sealed class Chunker(TokenCounter tokens, int targetTokens = 400, int overlapTokens = 60)
{
    public IReadOnlyList<Chunk> Split(string documentId, string documentName, IReadOnlyList<Section> sections)
    {
        var chunks = new List<Chunk>();
        foreach (var section in sections)
        {
            var current = new List<(string Text, int Paragraph)>(); var size = 0;
            foreach (var sentence in Sentences(section.Text))
            {
                var n = tokens.Count(sentence.Text);
                if (size + n > targetTokens && current.Count > 0)
                {
                    Add(current);
                    current = Overlap(current);       // carry the last sentence or two into the next chunk
                    size = current.Sum(x => tokens.Count(x.Text));
                }
                current.Add(sentence); size += n;
            }
            if (current.Count > 0) Add(current);

            void Add(List<(string Text, int Paragraph)> sentences)
            {
                // Sentences of one paragraph flow together; a new paragraph (or table row) starts a new line.
                var content = string.Join("", sentences.Select((x, i) =>
                    (i > 0 && x.Paragraph != sentences[i - 1].Paragraph ? "\n" : i > 0 ? " " : "") + x.Text)).Trim();
                if (content.Length == 0) return;
                var ordinal = chunks.Count;
                chunks.Add(new Chunk($"{documentId}-{ordinal:D4}", documentId, documentName, ordinal,
                                     section.Heading, section.Page, content, tokens.Count(content)));
            }
        }
        return chunks;
    }

    List<(string Text, int Paragraph)> Overlap(List<(string Text, int Paragraph)> previous)
    {
        var carried = new List<(string, int)>(); var size = 0;
        for (var i = previous.Count - 1; i >= 0; i--)
        {
            var n = tokens.Count(previous[i].Text);
            if (size + n > overlapTokens) break;
            carried.Insert(0, previous[i]); size += n;
        }
        return carried;
    }

    /// Sentences, numbered by the paragraph they belong to. Table rows and list items stay whole.
    static IEnumerable<(string Text, int Paragraph)> Sentences(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SelectMany((line, p) => (line.StartsWith('|') || line.StartsWith('-') || line.StartsWith('•')
                ? [line]
                : Regex.Split(line, @"(?<=[.!?])\s+(?=[A-Z0-9₹(])")).Select(s => (s, p)))
            .Where(s => s.Item1.Length > 0);

    /// What we actually embed: the chunk plus where it came from. "Up to 30 days" means little alone;
    /// "Employee handbook › 2. Leave policy: up to 30 days…" means a lot more.
    public static string ForEmbedding(Chunk c) =>
        $"{Path.GetFileNameWithoutExtension(c.DocumentName)} › {c.Heading}\n{c.Content}";
}
