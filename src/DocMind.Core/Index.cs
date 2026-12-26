using System.Runtime.InteropServices;
using Azure.Core;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.Models;
using DocMind.Contracts;
using Microsoft.Data.Sqlite;

namespace DocMind.Core;

public sealed record IndexStats(long Chunks, long StorageBytes, long VectorBytes, long LimitBytes);

/// Episode 6: find the right chunks. Keywords find exact words ("E02", "PAN"); vectors find meaning
/// ("time off" ↔ "leave"). Hybrid search does both and merges the two rankings.
public interface ISearchIndex
{
    Task EnsureAsync(int dimensions, CancellationToken ct);
    Task ReplaceDocumentAsync(string documentId, IReadOnlyList<(Chunk Chunk, float[] Vector)> chunks, CancellationToken ct);
    Task DeleteDocumentAsync(string documentId, CancellationToken ct);
    Task<IReadOnlyList<SearchHit>> SearchAsync(string text, float[] vector, int top, CancellationToken ct);
    Task<IndexStats> StatsAsync(CancellationToken ct);
}

/// Azure AI Search, free tier: 50 MB, 3 indexes, no semantic ranker, but full vector + hybrid search.
public sealed class AzureSearchIndex(Uri endpoint, TokenCredential credential, string indexName = "chunks") : ISearchIndex
{
    readonly SearchIndexClient _indexes = new(endpoint, credential);
    SearchClient Client => _indexes.GetSearchClient(indexName);

    public async Task EnsureAsync(int dimensions, CancellationToken ct)
    {
        var index = new SearchIndex(indexName)
        {
            Fields =
            {
                new SimpleField("id", SearchFieldDataType.String) { IsKey = true },
                new SimpleField("documentId", SearchFieldDataType.String) { IsFilterable = true },
                new SimpleField("documentName", SearchFieldDataType.String),
                new SearchableField("heading") { AnalyzerName = LexicalAnalyzerName.EnMicrosoft },
                new SearchableField("content") { AnalyzerName = LexicalAnalyzerName.EnMicrosoft },
                new SimpleField("page", SearchFieldDataType.Int32),
                new SimpleField("ordinal", SearchFieldDataType.Int32),
                new SimpleField("tokens", SearchFieldDataType.Int32),
                // 512 numbers per chunk, not 1536: text-embedding-3 can shorten its vectors, and on a
                // 50 MB free tier that's three times as many chunks.
                new SearchField("embedding", SearchFieldDataType.Collection(SearchFieldDataType.Single))
                {
                    IsSearchable = true, IsHidden = true, VectorSearchDimensions = dimensions, VectorSearchProfileName = "default",
                },
            },
            VectorSearch = new VectorSearch
            {
                Profiles = { new VectorSearchProfile("default", "hnsw") },
                Algorithms = { new HnswAlgorithmConfiguration("hnsw") },   // approximate nearest neighbours: fast at any size
            },
        };
        await _indexes.CreateOrUpdateIndexAsync(index, cancellationToken: ct);
    }

    public async Task ReplaceDocumentAsync(string documentId, IReadOnlyList<(Chunk Chunk, float[] Vector)> chunks, CancellationToken ct)
    {
        await DeleteDocumentAsync(documentId, ct);                 // a shorter new version must not leave old chunks behind
        foreach (var batch in chunks.Chunk(100))
        {
            var docs = batch.Select(x => new SearchDocument
            {
                ["id"] = x.Chunk.Id, ["documentId"] = x.Chunk.DocumentId, ["documentName"] = x.Chunk.DocumentName,
                ["heading"] = x.Chunk.Heading, ["content"] = x.Chunk.Content, ["page"] = x.Chunk.Page,
                ["ordinal"] = x.Chunk.Ordinal, ["tokens"] = x.Chunk.Tokens, ["embedding"] = x.Vector,
            });
            await Client.MergeOrUploadDocumentsAsync(docs, cancellationToken: ct);
        }
    }

    public async Task DeleteDocumentAsync(string documentId, CancellationToken ct)
    {
        var found = await Client.SearchAsync<SearchDocument>("*", new SearchOptions
        {
            Filter = SearchFilter.Create($"documentId eq {documentId}"), Select = { "id" }, Size = 1000,
        }, ct);
        var ids = new List<string>();
        await foreach (var r in found.Value.GetResultsAsync()) ids.Add((string)r.Document["id"]);
        if (ids.Count > 0) await Client.DeleteDocumentsAsync("id", ids, cancellationToken: ct);
    }

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string text, float[] vector, int top, CancellationToken ct)
    {
        var options = new SearchOptions
        {
            Size = top,
            Select = { "id", "documentId", "documentName", "heading", "content", "page", "ordinal", "tokens" },
            // One request, two searches: BM25 on the words, and nearest neighbours on the vector.
            // Azure AI Search merges them with Reciprocal Rank Fusion.
            VectorSearch = new() { Queries = { new VectorizedQuery(vector) { KNearestNeighborsCount = 50, Fields = { "embedding" } } } },
        };
        var results = await Client.SearchAsync<SearchDocument>(text, options, ct);
        var hits = new List<SearchHit>();
        await foreach (var r in results.Value.GetResultsAsync())
        {
            var d = r.Document;
            hits.Add(new SearchHit(new Chunk((string)d["id"], (string)d["documentId"], (string)d["documentName"],
                Convert.ToInt32(d["ordinal"]), (string)d["heading"], Convert.ToInt32(d["page"]), (string)d["content"],
                Convert.ToInt32(d["tokens"])), r.Score ?? 0));
        }
        return hits;
    }

    public async Task<IndexStats> StatsAsync(CancellationToken ct)
    {
        var s = (await _indexes.GetIndexStatisticsAsync(indexName, ct)).Value;
        return new IndexStats(s.DocumentCount, s.StorageSize, s.VectorIndexSize, 50L * 1024 * 1024);
    }
}

/// The laptop stand-in: SQLite. FTS5 (built into SQLite) gives us BM25 keyword search; the vectors
/// are compared one by one in memory. Fine for a few thousand chunks; Azure AI Search for more.
public sealed class LocalSearchIndex(string path) : ISearchIndex
{
    List<(Chunk Chunk, float[] Vector)>? _cache;

    SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var c = new SqliteConnection($"Data Source={path}");
        c.Open();
        return c;
    }

    public Task EnsureAsync(int dimensions, CancellationToken ct)
    {
        using var c = Open();
        Exec(c, """
            CREATE TABLE IF NOT EXISTS chunks(id TEXT PRIMARY KEY, documentId TEXT, documentName TEXT, heading TEXT,
              page INT, ordinal INT, content TEXT, tokens INT, vector BLOB);
            CREATE VIRTUAL TABLE IF NOT EXISTS chunks_fts USING fts5(id UNINDEXED, heading, content, tokenize='porter');
            """);
        return Task.CompletedTask;
    }

    public async Task ReplaceDocumentAsync(string documentId, IReadOnlyList<(Chunk Chunk, float[] Vector)> chunks, CancellationToken ct)
    {
        await DeleteDocumentAsync(documentId, ct);
        using var c = Open();
        using var tx = c.BeginTransaction();
        foreach (var (k, v) in chunks)
        {
            var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO chunks VALUES($id,$doc,$name,$heading,$page,$ordinal,$content,$tokens,$vector);
                INSERT INTO chunks_fts VALUES($id,$heading,$content);
                """;
            cmd.Parameters.AddWithValue("$id", k.Id); cmd.Parameters.AddWithValue("$doc", k.DocumentId);
            cmd.Parameters.AddWithValue("$name", k.DocumentName); cmd.Parameters.AddWithValue("$heading", k.Heading);
            cmd.Parameters.AddWithValue("$page", k.Page); cmd.Parameters.AddWithValue("$ordinal", k.Ordinal);
            cmd.Parameters.AddWithValue("$content", k.Content); cmd.Parameters.AddWithValue("$tokens", k.Tokens);
            cmd.Parameters.AddWithValue("$vector", MemoryMarshal.AsBytes(v.AsSpan()).ToArray());
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        _cache = null;
    }

    public Task DeleteDocumentAsync(string documentId, CancellationToken ct)
    {
        using var c = Open();
        var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM chunks_fts WHERE id IN (SELECT id FROM chunks WHERE documentId=$d); DELETE FROM chunks WHERE documentId=$d;";
        cmd.Parameters.AddWithValue("$d", documentId);
        cmd.ExecuteNonQuery();
        _cache = null;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SearchHit>> SearchAsync(string text, float[] vector, int top, CancellationToken ct)
    {
        var all = _cache ??= LoadAll();
        var byId = all.ToDictionary(x => x.Chunk.Id, x => x.Chunk);

        // 1. Keywords: BM25 through FTS5. Each word is quoted so punctuation can't break the query.
        var words = System.Text.RegularExpressions.Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}]+").Select(m => m.Value).Distinct().ToList();
        var keyword = new List<string>();
        if (words.Count > 0)
        {
            using var c = Open();
            var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id FROM chunks_fts WHERE chunks_fts MATCH $q ORDER BY bm25(chunks_fts) LIMIT 50";
            cmd.Parameters.AddWithValue("$q", string.Join(" OR ", words.Select(w => $"\"{w}\"")));
            using var r = cmd.ExecuteReader();
            while (r.Read()) keyword.Add(r.GetString(0));
        }

        // 2. Meaning: cosine similarity against every stored vector.
        var semantic = all.Select(x => (x.Chunk.Id, Score: Cosine(vector, x.Vector)))
                          .OrderByDescending(x => x.Score).Take(50).Select(x => x.Id).ToList();

        // 3. Reciprocal Rank Fusion: score = Σ 1 / (60 + rank). Being near the top of either list counts;
        //    being near the top of both counts most. The same formula Azure AI Search uses.
        var fused = new Dictionary<string, double>();
        foreach (var list in new[] { keyword, semantic })
            for (var i = 0; i < list.Count; i++)
                fused[list[i]] = fused.GetValueOrDefault(list[i]) + 1.0 / (60 + i + 1);

        IReadOnlyList<SearchHit> hits = fused.OrderByDescending(x => x.Value).Take(top)
                                             .Select(x => new SearchHit(byId[x.Key], x.Value)).ToList();
        return Task.FromResult(hits);
    }

    public Task<IndexStats> StatsAsync(CancellationToken ct)
    {
        var all = _cache ??= LoadAll();
        var text = all.Sum(x => (long)x.Chunk.Content.Length * 2);
        var vectors = all.Sum(x => (long)x.Vector.Length * 4);
        return Task.FromResult(new IndexStats(all.Count, text + vectors, vectors, 50L * 1024 * 1024));
    }

    List<(Chunk, float[])> LoadAll()
    {
        using var c = Open();
        var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, documentId, documentName, heading, page, ordinal, content, tokens, vector FROM chunks";
        var list = new List<(Chunk, float[])>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add((new Chunk(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(5), r.GetString(3), r.GetInt32(4), r.GetString(6), r.GetInt32(7)),
                      MemoryMarshal.Cast<byte, float>((byte[])r[8]).ToArray()));
        return list;
    }

    static double Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length) return 0;                         // vectors from a different model: not comparable
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++) { dot += a[i] * b[i]; na += a[i] * a[i]; nb += b[i] * b[i]; }
        return na == 0 || nb == 0 ? 0 : dot / Math.Sqrt(na * nb);
    }

    static void Exec(SqliteConnection c, string sql) { var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
}
