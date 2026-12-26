using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace DocMind.Core;

/// Where the original files live. Episode 2.
public interface IFileStore
{
    Task SaveAsync(string documentId, Stream content, string contentType, CancellationToken ct);
    Task<Stream> OpenReadAsync(string documentId, CancellationToken ct);
    Task DeleteAsync(string documentId, CancellationToken ct);
}

/// Azure Blob Storage, one private container. The web app and the Functions both reach it with the
/// managed identity (role: Storage Blob Data Contributor), so there are no connection strings.
public sealed class BlobFileStore(Uri blobEndpoint, TokenCredential credential) : IFileStore
{
    readonly BlobContainerClient _container = new BlobServiceClient(blobEndpoint, credential).GetBlobContainerClient("documents");

    public async Task SaveAsync(string documentId, Stream content, string contentType, CancellationToken ct) =>
        await _container.GetBlobClient(documentId).UploadAsync(content,
            new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = contentType } }, ct);

    public async Task<Stream> OpenReadAsync(string documentId, CancellationToken ct) =>
        await _container.GetBlobClient(documentId).OpenReadAsync(cancellationToken: ct);

    public Task DeleteAsync(string documentId, CancellationToken ct) =>
        _container.GetBlobClient(documentId).DeleteIfExistsAsync(cancellationToken: ct);
}

/// The laptop stand-in: a folder.
public sealed class LocalFileStore(string root) : IFileStore
{
    string PathOf(string id) => Path.Combine(root, id);

    public async Task SaveAsync(string documentId, Stream content, string contentType, CancellationToken ct)
    {
        Directory.CreateDirectory(root);
        await using var f = File.Create(PathOf(documentId));
        await content.CopyToAsync(f, ct);
    }

    public Task<Stream> OpenReadAsync(string documentId, CancellationToken ct) => Task.FromResult<Stream>(File.OpenRead(PathOf(documentId)));

    public Task DeleteAsync(string documentId, CancellationToken ct) { File.Delete(PathOf(documentId)); return Task.CompletedTask; }
}
