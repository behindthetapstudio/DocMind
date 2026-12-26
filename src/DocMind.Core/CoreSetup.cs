using System.ClientModel.Primitives;
using Azure.AI.DocumentIntelligence;
using Azure.AI.TextAnalytics;
using Azure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OllamaSharp;
using OpenAI;

namespace DocMind.Core;

// One place decides laptop vs Azure. A setting present = use the Azure service, otherwise a local stand-in:
//   Storage:BlobEndpoint            → files in Blob Storage              (else .data/files)
//   Storage:QueueEndpoint           → ingest queue for Azure Functions   (else an in-memory queue in the web app)
//   DocumentIntelligence:Endpoint   → scans and photos read by AI        (else they can't be read)
//   OpenAI:Endpoint                 → gpt-4.1-mini + text-embedding-3-small
//   Ollama:Endpoint                 → a local model through Ollama       (else: hashed vectors + quoted sentences)
//   Search:Endpoint                 → Azure AI Search                    (else SQLite FTS5 + in-memory vectors)
//   Language:Endpoint               → PII detection                      (else regular expressions)
//   ContentSafety:Endpoint          → Prompt Shields                     (else a phrase list)
//   Cosmos:Endpoint                 → documents, chats, usage in Cosmos  (else SQLite)
public static class CoreSetup
{
    public const string ActivitySource = "DocMind";

    public static IServiceCollection AddDocMindCore(this IServiceCollection services, IConfiguration config)
    {
        // Create the credential ONCE. (StreamForge taught us: a new one per DbContext makes EF Core build a
        // new internal service provider every time, and it gives up after 20.)
        var credential = new DefaultAzureCredential(new DefaultAzureCredentialOptions { ManagedIdentityClientId = config["AZURE_CLIENT_ID"] });
        services.AddSingleton<Azure.Core.TokenCredential>(credential);
        services.AddSingleton(TimeProvider.System);
        var data = config["DataFolder"] ?? ".data";

        // Database
        if (config["Cosmos:Endpoint"] is { Length: > 0 } cosmos)
            services.AddDbContext<DocMindDb>(o => o.UseCosmos(cosmos, credential, config["Cosmos:Database"] ?? "docmind"));
        else
            services.AddDbContext<DocMindDb>(o => o.UseSqlite($"Data Source={Path.Combine(data, "docmind.db")}"));

        // Files and the ingest queue (Episodes 2, 7)
        if (config["Storage:BlobEndpoint"] is { Length: > 0 } blob)
            services.AddSingleton<IFileStore>(new BlobFileStore(new Uri(blob), credential));
        else
            services.AddSingleton<IFileStore>(new LocalFileStore(Path.Combine(data, "files")));

        if (config["Storage:QueueEndpoint"] is { Length: > 0 } queue)
            services.AddSingleton<IIngestQueue>(new StorageIngestQueue(new Uri(queue), credential));
        else
        {
            services.AddSingleton<LocalIngestQueue>();
            services.AddSingleton<IIngestQueue>(sp => sp.GetRequiredService<LocalIngestQueue>());
        }

        // Reading documents (Episode 3)
        var di = config["DocumentIntelligence:Endpoint"] is { Length: > 0 } diEndpoint
            ? new DocumentIntelligenceClient(new Uri(diEndpoint), credential) : null;
        services.AddSingleton(new TextExtractor(di));
        services.AddSingleton<TokenCounter>();
        services.AddSingleton(sp => new Chunker(sp.GetRequiredService<TokenCounter>()));

        // Safety (Episodes 11, 12)
        services.AddSingleton(new PiiOptions(config.GetSection("Pii:Allow").Get<string[]>() ?? []));
        if (config["Language:Endpoint"] is { Length: > 0 } language)
            services.AddSingleton<IPiiRedactor>(sp => new LanguagePiiRedactor(new TextAnalyticsClient(new Uri(language), credential),
                sp.GetRequiredService<PiiOptions>(), sp.GetRequiredService<UsageMeter>()));
        else
            services.AddSingleton<IPiiRedactor, RegexPiiRedactor>();

        if (config["ContentSafety:Endpoint"] is { Length: > 0 } safety)
            services.AddHttpClient<IPromptShield, ContentSafetyShield>((http, sp) => new ContentSafetyShield(http, new Uri(safety), credential, sp.GetRequiredService<UsageMeter>()));
        else
            services.AddSingleton<IPromptShield, PhraseShield>();

        // The models (Episodes 5, 8)
        services.AddSingleton(_ => CreateModels(config, credential));

        // Search (Episode 6)
        if (config["Search:Endpoint"] is { Length: > 0 } search)
            services.AddSingleton<ISearchIndex>(new AzureSearchIndex(new Uri(search), credential));
        else
            services.AddSingleton<ISearchIndex>(new LocalSearchIndex(Path.Combine(data, "index.db")));

        // Cost (Episode 15)
        services.AddSingleton(config.GetSection("Prices").Get<Prices>() ?? new Prices());
        services.AddSingleton<UsageMeter>();
        services.AddSingleton(config.GetSection("Rag").Get<RagOptions>() ?? new RagOptions());

        services.AddScoped<IngestionPipeline>();
        services.AddScoped<DocumentService>();
        services.AddScoped<RagService>();
        return services;
    }

    static AiModels CreateModels(IConfiguration config, Azure.Core.TokenCredential credential)
    {
        if (config["OpenAI:Endpoint"] is { Length: > 0 } openai)
        {
            // Azure OpenAI's v1 API is OpenAI-compatible, so we use the official OpenAI SDK and sign in with
            // the managed identity (role: Cognitive Services OpenAI User). No API key anywhere.
            var client = new OpenAIClient(
                new BearerTokenPolicy(credential, "https://cognitiveservices.azure.com/.default"),
                new OpenAIClientOptions { Endpoint = new Uri(new Uri(openai), "openai/v1/") });
            var chatName = config["OpenAI:ChatDeployment"] ?? "gpt-4.1-mini";
            var embedName = config["OpenAI:EmbeddingDeployment"] ?? "text-embedding-3-small";
            return new AiModels(
                ObserveChat(client.GetChatClient(chatName).AsIChatClient()), chatName,
                ObserveEmbeddings(client.GetEmbeddingClient(embedName).AsIEmbeddingGenerator()), embedName,
                Dimensions: 512, CanShortenVectors: true);
        }
        if (config["Ollama:Endpoint"] is { Length: > 0 } ollama)
        {
            // Free and local: `ollama pull llama3.2` and `ollama pull nomic-embed-text` first.
            var chatModel = config["Ollama:ChatModel"] ?? "llama3.2";
            var embedModel = config["Ollama:EmbeddingModel"] ?? "nomic-embed-text";
            return new AiModels(ObserveChat(new OllamaApiClient(new Uri(ollama), chatModel)), chatModel,
                                ObserveEmbeddings(new OllamaApiClient(new Uri(ollama), embedModel)), embedModel,
                                Dimensions: 768, CanShortenVectors: false);
        }
        return new AiModels(null, "none (quotes the best sentences)", new HashEmbedder(512), "hashed words (offline)", 512, false);
    }

    // Episode 16: every model call becomes a trace with its token counts (OpenTelemetry gen_ai conventions).
    static IChatClient ObserveChat(IChatClient c) => c.AsBuilder().UseOpenTelemetry(sourceName: ActivitySource).Build();
    static IEmbeddingGenerator<string, Embedding<float>> ObserveEmbeddings(IEmbeddingGenerator<string, Embedding<float>> g) =>
        g.AsBuilder().UseOpenTelemetry(sourceName: ActivitySource).Build();

    /// Creates the local database and makes sure the search index exists.
    public static async Task InitializeDocMindAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocMindDb>();
            if (!db.Database.IsCosmos())                            // Cosmos containers come from Bicep
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(db.Database.GetDbConnection().DataSource))!);
                await db.Database.EnsureCreatedAsync(ct);
            }
        }
        var ai = services.GetRequiredService<AiModels>();
        await services.GetRequiredService<ISearchIndex>().EnsureAsync(ai.Dimensions, ct);
    }
}
