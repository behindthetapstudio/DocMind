using Azure.Monitor.OpenTelemetry.AspNetCore;
using DocMind.Core;
using DocMind.Web;
using DocMind.Web.Components;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
var cfg = builder.Configuration;

// Episode 16: traces, logs and metrics to Application Insights, including every model call.
if (!string.IsNullOrEmpty(cfg["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
    builder.Services.AddOpenTelemetry().UseAzureMonitor()
        .WithTracing(t => t.AddSource(CoreSetup.ActivitySource));

builder.Services.AddDocMindCore(cfg);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
// Interactive server rendering: the answer streams into the page over the Blazor connection (Episode 9).
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

// Episode 7: on the laptop the web app indexes documents itself. On Azure, Functions do it from the queue.
if (string.IsNullOrEmpty(cfg["Storage:QueueEndpoint"])) builder.Services.AddHostedService<LocalIngestWorker>();

var app = builder.Build();
await app.Services.InitializeDocMindAsync();

if (!app.Environment.IsDevelopment()) app.UseExceptionHandler("/error");
app.UseStaticFiles();
app.UseAntiforgery();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

// A small API for scripts, the evals and curl demos.
var api = app.MapGroup("/api");
api.MapGet("/documents", (DocumentService docs, CancellationToken ct) => docs.ListAsync(ct));
api.MapPost("/documents", async (IFormFile file, DocumentService docs, CancellationToken ct) =>
{
    await using var s = file.OpenReadStream();
    return Results.Ok(await docs.UploadAsync(file.FileName, file.ContentType, s, ct));
}).DisableAntiforgery();
api.MapPost("/samples", async (DocumentService docs, CancellationToken ct) =>
    Results.Ok(new { uploaded = await docs.LoadSamplesAsync(Samples.Folder(app.Environment), ct) }));
api.MapPost("/ask", async (AskRequest req, RagService rag, CancellationToken ct) =>
{
    var (done, sources) = await rag.AskOnceAsync(req.ConversationId ?? Guid.NewGuid().ToString("N"), req.Question, ct);
    return Results.Ok(new { done.Answer, done.Cited, sources, done.InputTokens, done.OutputTokens, done.Milliseconds });
});
app.MapGet("/healthz", () => "ok");

app.Run();

record AskRequest(string Question, string? ConversationId);
