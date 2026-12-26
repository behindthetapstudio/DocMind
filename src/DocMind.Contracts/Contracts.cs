namespace DocMind.Contracts;

// ───────────────────────── Documents (Episodes 2, 7) ─────────────────────────

public enum DocStatus { Queued, Extracting, Indexing, Ready, Failed }

/// One uploaded file. Lives in Cosmos DB on Azure, SQLite on the laptop.
public sealed class DocumentRecord
{
    public string Id { get; set; } = "";
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = "";            // same file uploaded twice = nothing to do
    public DocStatus Status { get; set; }
    public string? Extractor { get; set; }              // "PdfPig", "Document Intelligence", "Word", "Text"
    public int Pages { get; set; }
    public int Chunks { get; set; }
    public int RedactedItems { get; set; }              // PII replaced before indexing (Episode 11)
    public int QuarantinedParagraphs { get; set; }          // paragraphs kept out of the index as prompt injections (Episode 12)
    public string? Warning { get; set; }
    public string? Error { get; set; }
    public string? IndexedSha256 { get; set; }
    public DateTimeOffset UploadedAt { get; set; }
    public DateTimeOffset? IndexedAt { get; set; }
}

/// The message on the ingest queue. Just an id: the queue never carries the document itself.
public sealed record IngestMessage(string DocumentId);

// ───────────────────────── Chunks and search (Episodes 4–6) ─────────────────────────

/// A piece of a document small enough to embed and to quote in a prompt.
public sealed record Chunk(
    string Id,              // "<documentId>-0007": also the search key, so re-indexing overwrites
    string DocumentId,
    string DocumentName,
    int Ordinal,
    string Heading,         // the section it came from, e.g. "2. Leave policy"
    int Page,
    string Content,
    int Tokens);

public sealed record SearchHit(Chunk Chunk, double Score);

// ───────────────────────── Answers (Episodes 8–10) ─────────────────────────

public sealed record Citation(int Number, string DocumentId, string DocumentName, int Page, string Heading, string Snippet);

/// What the chat page receives while an answer is being produced.
public abstract record RagEvent;
public sealed record RagStatus(string Text) : RagEvent;
public sealed record RagSources(IReadOnlyList<Citation> Sources, string? StandaloneQuestion) : RagEvent;
public sealed record RagToken(string Text) : RagEvent;
public sealed record RagDone(string Answer, IReadOnlyList<Citation> Cited, int InputTokens, int OutputTokens, long Milliseconds) : RagEvent;

/// One question and its answer, kept so follow-up questions have context (Episode 10).
public sealed class ConversationTurn
{
    public string Id { get; set; } = "";
    public string ConversationId { get; set; } = "";
    public string Question { get; set; } = "";
    public string? StandaloneQuestion { get; set; }
    public string Answer { get; set; } = "";
    public string CitationsJson { get; set; } = "[]";
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public long Milliseconds { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public int Ttl { get; set; } = 30 * 24 * 3600;      // Cosmos DB deletes old conversations after 30 days
}

// ───────────────────────── Usage and cost (Episode 15) ─────────────────────────

/// One row per day: what we used, so we can show cost and stop before a budget is blown.
public sealed class UsageDay
{
    public string Id { get; set; } = "";                // "2027-03-14"
    public int Questions { get; set; }
    public long ChatInputTokens { get; set; }
    public long ChatOutputTokens { get; set; }
    public long EmbeddingTokens { get; set; }
    public int PagesAnalyzed { get; set; }              // Document Intelligence: 500 free pages a month
    public int PiiRecords { get; set; }                 // Language: 5,000 free records a month
    public int ShieldCalls { get; set; }                // Content Safety: 5,000 free a month
}
