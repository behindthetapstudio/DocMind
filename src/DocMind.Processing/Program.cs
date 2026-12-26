using DocMind.Core;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = FunctionsApplication.CreateBuilder(args);
builder.Services.AddApplicationInsightsTelemetryWorkerService().ConfigureFunctionsApplicationInsights();
// The Application Insights SDK adds a rule that keeps only Warning and above, so our "Indexed …" lines
// never arrived (found on the real Azure run). Remove it; host.json decides the levels instead.
builder.Logging.Services.Configure<LoggerFilterOptions>(o =>
{
    var rule = o.Rules.FirstOrDefault(r => r.ProviderName ==
        "Microsoft.Extensions.Logging.ApplicationInsights.ApplicationInsightsLoggerProvider");
    if (rule is not null) o.Rules.Remove(rule);
});
builder.Services.AddDocMindCore(builder.Configuration);

var host = builder.Build();
await host.Services.InitializeDocMindAsync();
host.Run();
