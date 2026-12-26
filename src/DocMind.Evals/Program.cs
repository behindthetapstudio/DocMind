// Episode 13: is DocMind any good? Don't guess: measure.
//
//   dotnet run --project src/DocMind.Evals                       in-process, fresh local data, the models in your config
//   dotnet run --project src/DocMind.Evals -- --url https://…    against a running DocMind (e.g. on Azure)
//   … -- --min 0.5                                               pass mark (default 0.8): exit code 1 below it
//
// For every question in evals/golden.json we check:
//   found     the right document is among the sources            (retrieval)
//   cited     the answer cites that document                      (grounding)
//   correct   the answer contains every fact it must, and none it mustn't
//   abstained for questions the documents can't answer, it said so instead of guessing
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using DocMind.Contracts;
using DocMind.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var root = FindRoot();
var golden = JsonSerializer.Deserialize<List<Case>>(File.ReadAllText(Path.Combine(root, "evals", "golden.json")), Json.Options)!;
var url = args.SkipWhile(a => a != "--url").Skip(1).FirstOrDefault();
var min = double.Parse(args.SkipWhile(a => a != "--min").Skip(1).FirstOrDefault() ?? "0.8", System.Globalization.CultureInfo.InvariantCulture);

Func<string, Task<(string Answer, IReadOnlyList<Citation> Sources, IReadOnlyList<Citation> Cited, int Tokens)>> ask;
string models;

if (url is not null)
{
    var http = new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromMinutes(2) };
    models = url;
    ask = async q =>
    {
        var r = (await (await http.PostAsJsonAsync("/api/ask", new { question = q })).Content.ReadFromJsonAsync<ApiAnswer>(Json.Options))!;
        return (r.Answer, r.Sources, r.Cited, r.InputTokens + r.OutputTokens);
    };
}
else
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.Configuration["DataFolder"] ??= Path.Combine(root, ".data-evals");
    if (Directory.Exists(builder.Configuration["DataFolder"]!)) Directory.Delete(builder.Configuration["DataFolder"]!, true);
    builder.Configuration.AddJsonFile(Path.Combine(root, "src", "DocMind.Web", "appsettings.json"), optional: true);
    builder.Services.AddDocMindCore(builder.Configuration);
    var host = builder.Build();                  // lives until the program ends
    await host.Services.InitializeDocMindAsync();
    var ai = host.Services.GetRequiredService<AiModels>();
    models = $"{ai.ChatName} · {ai.EmbedderName}";

    // Index the samples, synchronously: no queue in an eval run.
    using (var scope = host.Services.CreateScope())
    {
        await scope.ServiceProvider.GetRequiredService<DocumentService>().LoadSamplesAsync(Path.Combine(root, "samples"), default);
        var db = scope.ServiceProvider.GetRequiredService<DocMindDb>();
        foreach (var id in await db.Documents.Select(d => d.Id).ToListAsync())
            await scope.ServiceProvider.GetRequiredService<IngestionPipeline>().ProcessAsync(id, default);
    }
    ask = async q =>
    {
        using var scope = host.Services.CreateScope();
        var (done, sources) = await scope.ServiceProvider.GetRequiredService<RagService>().AskOnceAsync(Guid.NewGuid().ToString("N"), q, default);
        return (done.Answer, sources, done.Cited, done.InputTokens + done.OutputTokens);
    };
}

Console.WriteLine($"DocMind evals · {golden.Count} questions · {models}\n");
Console.WriteLine($"{"Question",-52} {"found",-6} {"cited",-6} {"correct",-8} tokens");
var results = new List<object>();
int found = 0, cited = 0, correct = 0, answerable = 0, tokens = 0;
var sw = Stopwatch.StartNew();
foreach (var c in golden)
{
    var (answer, sources, citedList, t) = await ask(c.Question);
    tokens += t;
    var text = answer.ToLowerInvariant();
    var says = c.MustInclude.All(w => text.Contains(w.ToLowerInvariant())) && !c.MustNotInclude.Any(w => text.Contains(w.ToLowerInvariant()));
    bool f, ci, ok;
    if (c.Abstain)
    {
        // Right answer = "I couldn't find that". Anything else is a guess.
        f = ci = true;
        ok = says && (text.Contains("couldn't find") || text.Contains("can't help") || text.Contains("not in your documents"));
    }
    else
    {
        answerable++;
        f = sources.Any(s => s.DocumentName == c.Document);
        ci = citedList.Any(s => s.DocumentName == c.Document);
        ok = says;
        if (f) found++; if (ci) cited++;
    }
    if (ok) correct++;
    Console.WriteLine($"{Trim(c.Question, 52),-52} {Mark(f),-6} {Mark(ci),-6} {Mark(ok),-8} {t}");
    results.Add(new { c.Question, answer, found = f, cited = ci, correct = ok, tokens = t });
}

Console.WriteLine($"""

    Retrieval (right document found)   {found}/{answerable}
    Grounding (right document cited)   {cited}/{answerable}
    Correct answers                    {correct}/{golden.Count}
    Tokens used                        {tokens:N0}   ·   {sw.Elapsed.TotalSeconds:0}s
    """);
File.WriteAllText(Path.Combine(root, "evals", "results.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));

// Use it as a quality gate: fail the build if correctness drops below --min (80% by default).
return correct >= golden.Count * min ? 0 : 1;

static string Mark(bool b) => b ? "✔" : "✘";
static string Trim(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
static string FindRoot()
{
    for (var d = new DirectoryInfo(Directory.GetCurrentDirectory()); d is not null; d = d.Parent)
        if (File.Exists(Path.Combine(d.FullName, "DocMind.slnx"))) return d.FullName;
    throw new DirectoryNotFoundException("Run from inside the DocMind repo.");
}

sealed record Case(string Question, string? Document, string[] MustInclude, string[] MustNotInclude, bool Abstain)
{
    public string[] MustInclude { get; init; } = MustInclude ?? [];
    public string[] MustNotInclude { get; init; } = MustNotInclude ?? [];
}
sealed record ApiAnswer(string Answer, List<Citation> Cited, List<Citation> Sources, int InputTokens, int OutputTokens);
static class Json { public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web); }
