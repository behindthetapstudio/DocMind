using System.Text.Json;
using System.Threading.Channels;
using Azure.Core;
using Azure.Storage.Queues;
using DocMind.Contracts;

namespace DocMind.Core;

/// "Please index this document." Episode 7: the web app only enqueues; the work happens elsewhere.
public interface IIngestQueue
{
    Task EnqueueAsync(string documentId, CancellationToken ct);
}

/// Azure Storage Queues: pennies per million messages, and Azure Functions reads them for us,
/// with retries and a poison queue built in.
public sealed class StorageIngestQueue(Uri queueEndpoint, TokenCredential credential) : IIngestQueue
{
    // The Functions queue trigger expects Base64 message bodies by default. Forget this and every
    // message lands in the poison queue without ever running your code.
    readonly QueueClient _queue = new(new Uri(queueEndpoint, "ingest"), credential,
        new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 });

    public async Task EnqueueAsync(string documentId, CancellationToken ct) =>
        await _queue.SendMessageAsync(JsonSerializer.Serialize(new IngestMessage(documentId)), ct);
}

/// The laptop stand-in: an in-memory channel, read by a background worker in the web app.
public sealed class LocalIngestQueue : IIngestQueue
{
    readonly Channel<string> _channel = Channel.CreateUnbounded<string>();
    public ChannelReader<string> Reader => _channel.Reader;

    public async Task EnqueueAsync(string documentId, CancellationToken ct) => await _channel.Writer.WriteAsync(documentId, ct);
}
