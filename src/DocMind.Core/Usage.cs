using DocMind.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.Core;

/// Episode 15: tokens are money. Count them, price them, and stop before the budget is gone.
public sealed record Prices(
    decimal ChatInputPerMillion = 0.40m,       // gpt-4.1-mini, US$ per million tokens (check the pricing page for today's numbers)
    decimal ChatOutputPerMillion = 1.60m,
    decimal EmbeddingPerMillion = 0.02m,       // text-embedding-3-small
    decimal RupeesPerDollar = 86m,
    long DailyTokenBudget = 200_000);          // across everyone, per day. A runaway loop can't empty your wallet.

public sealed class UsageMeter(IServiceScopeFactory scopes, Prices prices, TimeProvider clock)
{
    readonly SemaphoreSlim _lock = new(1, 1);
    public Prices Prices => prices;

    string Today => clock.GetUtcNow().ToString("yyyy-MM-dd");

    public async Task AddAsync(Action<UsageDay> change, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DocMindDb>();
            var day = await db.Usage.FindAsync([Today], ct);
            if (day is null) { day = new UsageDay { Id = Today }; db.Usage.Add(day); }
            change(day);
            await db.SaveChangesAsync(ct);
        }
        finally { _lock.Release(); }
    }

    public async Task<UsageDay> TodayAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDb>();
        return await db.Usage.AsNoTracking().FirstOrDefaultAsync(u => u.Id == Today, ct) ?? new UsageDay { Id = Today };
    }

    public async Task<IReadOnlyList<UsageDay>> RecentAsync(int days, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDb>();
        var all = await db.Usage.AsNoTracking().ToListAsync(ct);          // a handful of rows: one per day
        return all.OrderByDescending(u => u.Id).Take(days).ToList();
    }

    public async Task<bool> OverBudgetAsync(CancellationToken ct)
    {
        var d = await TodayAsync(ct);
        return d.ChatInputTokens + d.ChatOutputTokens + d.EmbeddingTokens >= prices.DailyTokenBudget;
    }

    public decimal Dollars(UsageDay d) =>
        (d.ChatInputTokens * prices.ChatInputPerMillion + d.ChatOutputTokens * prices.ChatOutputPerMillion
         + d.EmbeddingTokens * prices.EmbeddingPerMillion) / 1_000_000m;

    public decimal Rupees(UsageDay d) => Dollars(d) * prices.RupeesPerDollar;
}
