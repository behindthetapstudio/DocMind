using System.Security.Cryptography;
using DocMind.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace DocMind.Core;

/// Episode 7: everything that happens between "uploaded" and "ready to answer questions".
///   extract → split into chunks → remove personal data → quarantine injections → embed → index
/// It runs from a queue, so it must be safe to run twice for the same document (at-least-once delivery).
public sealed class IngestionPipeline(DocMindDb db, IFileStore files, TextExtractor extractor, Chunker chunker,
    IPiiRedactor pii, IPromptShield shield, AiModels ai, ISearchIndex index, UsageMeter usage, TokenCounter tokens,
    TimeProvider clock, ILogger<IngestionPipeline> log)
{
    public async Task ProcessAsync(string documentId, CancellationToken ct)
    {
        var doc = await db.Documents.FindAsync([documentId], ct);
        if (doc is null) { log.LogWarning("Document {Id} no longer exists", documentId); return; }
        if (doc.Status == DocStatus.Ready && doc.IndexedSha256 == doc.Sha256)
        {
            log.LogInformation("{Name} is already indexed: nothing to do", doc.FileName);   // a duplicate queue message
            return;
        }

        try
        {
            await SetStatus(doc, DocStatus.Extracting, ct);
            byte[] bytes;
            await using (var s = await files.OpenReadAsync(doc.Id, ct)) { using var ms = new MemoryStream(); await s.CopyToAsync(ms, ct); bytes = ms.ToArray(); }

            // 1. Text out (Episode 3)
            var extracted = await extractor.ExtractAsync(doc.FileName, bytes, ct);
            if (extracted.Extractor == "Document Intelligence")
                await usage.AddAsync(u => u.PagesAnalyzed += extracted.Pages, ct);

            // 2. Chunks (Episode 4)
            var chunks = chunker.Split(doc.Id, doc.FileName, extracted.Sections).ToList();

            // 3. Personal data out (Episode 11), before anything is stored or sent to a model
            var (clean, redacted) = await pii.RedactAsync(chunks.Select(c => c.Content).ToList(), ct);
            chunks = chunks.Select((c, i) => c with { Content = clean[i], Tokens = tokens.Count(clean[i]) }).ToList();

            // 4. Instructions hidden in documents stay out of the index (Episode 12). When a chunk is flagged,
            //    check its paragraphs one by one and drop only the guilty ones: the rest is still useful.
            var injected = await shield.FindInjectionsAsync(chunks.Select(c => c.Content).ToList(), ct);
            var quarantined = 0;
            for (var i = 0; i < chunks.Count; i++)
            {
                if (!injected[i]) continue;
                var paragraphs = chunks[i].Content.Split('\n');
                var bad = await shield.FindInjectionsAsync(paragraphs, ct);
                var kept = string.Join('\n', paragraphs.Where((x, j) => !bad[j]));
                quarantined += bad.Count(b => b);
                log.LogWarning("Quarantined {Count} paragraph(s) of {Chunk}: they look like a prompt injection", bad.Count(b => b), chunks[i].Id);
                chunks[i] = chunks[i] with { Content = kept, Tokens = tokens.Count(kept) };
            }
            chunks = chunks.Where(c => c.Content.Length > 0).ToList();

            // 5. Embeddings (Episode 5), 16 chunks per request
            await SetStatus(doc, DocStatus.Indexing, ct);
            var options = ai.CanShortenVectors ? new EmbeddingGenerationOptions { Dimensions = ai.Dimensions } : null;
            var vectors = new List<float[]>();
            foreach (var batch in chunks.Chunk(16))
            {
                var inputs = batch.Select(Chunker.ForEmbedding).ToList();
                var result = await ai.Embedder.GenerateAsync(inputs, options, ct);
                vectors.AddRange(result.Select(e => e.Vector.ToArray()));
                var used = inputs.Sum(tokens.Count);
                await usage.AddAsync(u => u.EmbeddingTokens += used, ct);
            }

            // 6. Index (Episode 6): replaces any older version of this document
            await index.ReplaceDocumentAsync(doc.Id, chunks.Zip(vectors).ToList(), ct);

            doc.Status = DocStatus.Ready;
            doc.Extractor = extracted.Extractor;
            doc.Pages = extracted.Pages;
            doc.Chunks = chunks.Count;
            doc.RedactedItems = redacted;
            doc.QuarantinedParagraphs = quarantined;
            doc.Warning = extracted.Warning ?? (quarantined > 0 ? $"{quarantined} paragraph(s) looked like instructions to an AI and were left out." : null);
            doc.Error = null;
            doc.IndexedAt = clock.GetUtcNow();
            doc.IndexedSha256 = doc.Sha256;
            await db.SaveChangesAsync(ct);
            log.LogInformation("Indexed {Name}: {Pages} pages, {Chunks} chunks, {Redacted} redacted, {Quarantined} quarantined, via {Extractor}",
                doc.FileName, doc.Pages, doc.Chunks, redacted, quarantined, extracted.Extractor);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            doc.Status = DocStatus.Failed;
            doc.Error = ex.Message.Length > 400 ? ex.Message[..400] : ex.Message;
            await db.SaveChangesAsync(CancellationToken.None);
            if (ex is NotSupportedException or InvalidOperationException) return;   // retrying won't help: don't burn retries
            throw;                                                                  // let the queue retry (and, finally, poison)
        }
    }

    async Task SetStatus(DocumentRecord doc, DocStatus status, CancellationToken ct)
    {
        doc.Status = status;
        await db.SaveChangesAsync(ct);
    }
}

/// Upload, list, delete. Episode 2.
public sealed class DocumentService(DocMindDb db, IFileStore files, IIngestQueue queue, ISearchIndex index, TimeProvider clock)
{
    public const long MaxBytes = 10 * 1024 * 1024;

    public async Task<DocumentRecord> UploadAsync(string fileName, string contentType, Stream content, CancellationToken ct)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (!TextExtractor.Supported.Contains(ext)) throw new NotSupportedException($"{ext} files aren't supported.");

        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        if (ms.Length > MaxBytes) throw new InvalidOperationException("Files can be up to 10 MB.");
        var sha = Convert.ToHexStringLower(SHA256.HashData(ms.ToArray()));

        // The same file twice? Don't store it, extract it or pay to embed it again.
        var existing = await db.Documents.FirstOrDefaultAsync(d => d.Sha256 == sha, ct);
        if (existing is not null) return existing;

        var doc = new DocumentRecord
        {
            Id = Guid.NewGuid().ToString("N")[..12], FileName = Path.GetFileName(fileName), ContentType = contentType,
            SizeBytes = ms.Length, Sha256 = sha, Status = DocStatus.Queued, UploadedAt = clock.GetUtcNow(),
        };
        ms.Position = 0;
        await files.SaveAsync(doc.Id, ms, contentType, ct);
        db.Documents.Add(doc);
        await db.SaveChangesAsync(ct);
        await queue.EnqueueAsync(doc.Id, ct);       // the web request ends here; indexing happens in the background
        return doc;
    }

    public async Task<IReadOnlyList<DocumentRecord>> ListAsync(CancellationToken ct) =>
        (await db.Documents.AsNoTracking().ToListAsync(ct)).OrderByDescending(d => d.UploadedAt).ToList();

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        var doc = await db.Documents.FindAsync([id], ct);
        if (doc is null) return;
        await index.DeleteDocumentAsync(id, ct);    // forget it everywhere: index, file, record
        await files.DeleteAsync(id, ct);
        db.Documents.Remove(doc);
        await db.SaveChangesAsync(ct);
    }

    public async Task ReindexAsync(string id, CancellationToken ct)
    {
        var doc = await db.Documents.FindAsync([id], ct);
        if (doc is null) return;
        doc.IndexedSha256 = null; doc.Status = DocStatus.Queued;
        await db.SaveChangesAsync(ct);
        await queue.EnqueueAsync(id, ct);
    }

    /// Loads the demo documents from samples/ (Hoysala Cycleworks, an invented company).
    public async Task<int> LoadSamplesAsync(string folder, CancellationToken ct)
    {
        var n = 0;
        foreach (var path in Directory.GetFiles(folder).Where(p => TextExtractor.Supported.Contains(Path.GetExtension(p).ToLowerInvariant())).Order())
        {
            await using var f = File.OpenRead(path);
            await UploadAsync(Path.GetFileName(path), ContentTypes.For(path), f, ct);
            n++;
        }
        return n;
    }
}

public static class ContentTypes
{
    public static string For(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".md" => "text/markdown",
        _ => "text/plain",
    };
}
