using DocMind.Contracts;
using DocMind.Core;
using Microsoft.EntityFrameworkCore;

namespace DocMind.Web;

/// The laptop stand-in for the Azure Functions pipeline (Episode 7): read the in-memory queue and
/// index each document, retrying a couple of times like the real queue would.
public sealed class LocalIngestWorker(LocalIngestQueue queue, IServiceScopeFactory scopes, ILogger<LocalIngestWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        // An in-memory queue forgets everything on restart: pick up documents that were mid-way.
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocMindDb>();
            var pending = await db.Documents.Where(d => d.Status != DocStatus.Ready && d.Status != DocStatus.Failed).Select(d => d.Id).ToListAsync(stop);
            foreach (var id in pending) await queue.EnqueueAsync(id, stop);
        }

        await foreach (var id in queue.Reader.ReadAllAsync(stop))
        {
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<IngestionPipeline>().ProcessAsync(id, stop);
                    break;
                }
                catch (Exception ex) when (!stop.IsCancellationRequested)
                {
                    log.LogWarning(ex, "Indexing {Id} failed (attempt {Attempt} of 3)", id, attempt);
                    await Task.Delay(TimeSpan.FromSeconds(2 * attempt), stop);
                }
            }
        }
    }
}

public static class Samples
{
    /// samples/ next to the app in the container, or at the repo root when running from source.
    public static string Folder(IWebHostEnvironment env)
    {
        for (var dir = new DirectoryInfo(env.ContentRootPath); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "samples"))) return Path.Combine(dir.FullName, "samples");
        throw new DirectoryNotFoundException("samples folder not found");
    }
}
