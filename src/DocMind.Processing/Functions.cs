using DocMind.Contracts;
using DocMind.Core;
using Microsoft.Azure.Functions.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DocMind.Processing;

/// Episode 7: the ingestion pipeline, run by Azure Functions from a Storage queue.
///   • the web app puts {"DocumentId": "..."} on the "ingest" queue and returns at once
///   • this function picks it up; if it throws, the message comes back (up to maxDequeueCount in host.json)
///   • after the last try it moves to "ingest-poison", where the second function records the failure
public sealed class Functions(IngestionPipeline pipeline, DocMindDb db, ILogger<Functions> log)
{
    [Function(nameof(IngestDocument))]
    public async Task IngestDocument([QueueTrigger("ingest", Connection = "IngestQueue")] IngestMessage message, CancellationToken ct)
    {
        log.LogInformation("Indexing document {Id}", message.DocumentId);
        await pipeline.ProcessAsync(message.DocumentId, ct);
    }

    [Function(nameof(IngestPoison))]
    public async Task IngestPoison([QueueTrigger("ingest-poison", Connection = "IngestQueue")] IngestMessage message, CancellationToken ct)
    {
        var doc = await db.Documents.FindAsync([message.DocumentId], ct);
        if (doc is null) return;
        doc.Status = DocStatus.Failed;
        doc.Error ??= "Indexing failed after several tries. Use ↻ in the library to try again.";
        await db.SaveChangesAsync(ct);
        log.LogError("Gave up on {Name} ({Id})", doc.FileName, doc.Id);
    }
}
