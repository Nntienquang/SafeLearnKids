using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SafeLearnKids.Web.Data;
using SafeLearnKids.Web.Models;
using SafeLearnKids.Web.Models.Entities;

namespace SafeLearnKids.Web.Services;

public enum KeyCheck { Valid, Invalid, Unknown }

// AI for parents. Order of choice for each AI request:
//   1. the parent's own key (Gemini or Anthropic), encrypted at rest, never shown again in full, never logged;
//   2. otherwise one credit on the system key (free credits first, then bought packs), reserved before the call
//      and given back when the AI fails;
//   3. otherwise nothing: the feature falls back to its offline helper.
// Packs are bought through a simulated checkout (no real payment) so the flow can be shown and tested.
public sealed class ParentAiService(IOptions<AiOptions> options, IDataProtectionProvider protection, IHttpClientFactory http, ILogger<ParentAiService> logger,
    IHostEnvironment environment)
{
    public const string VerifyClient = "ai-key-check";
    private readonly IDataProtector protector = protection.CreateProtector("SafeLearnKids.ParentAiKey.v1");

    public bool SellingOpen => options.Value.Configured;

    // Packs can be bought only through the simulated checkout, which must be switched on (Ai:SimulatedCheckout).
    public bool CheckoutOpen => SellingOpen && (options.Value.SimulatedCheckout ?? environment.IsDevelopment());

    // The parent's row, created with the free credits on first use.
    public static async Task<ParentAiAccount> AccountAsync(SafeLearnDbContext db, string parentId, CancellationToken cancellationToken)
    {
        var account = await db.ParentAiAccounts.FirstOrDefaultAsync(item => item.ParentId == parentId, cancellationToken);
        if (account is not null) return account;
        var now = DateTime.UtcNow;
        account = new ParentAiAccount { ParentId = parentId, Credits = AiPlans.FreeCredits, CreatedAt = now, UpdatedAt = now };
        db.ParentAiAccounts.Add(account);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Two first requests at once: the other one created the row.
            db.Entry(account).State = EntityState.Detached;
            account = await db.ParentAiAccounts.FirstAsync(item => item.ParentId == parentId, cancellationToken);
        }
        return account;
    }

    // Orders and AI uses, each 10 a page (opage, upage).
    public async Task<ParentAiViewModel> PageAsync(SafeLearnDbContext db, string parentId, CancellationToken cancellationToken, int orderPage = 1, int usagePage = 1)
    {
        var account = await AccountAsync(db, parentId, cancellationToken);
        var orderPages = Paging.Of(await db.AiCreditOrders.CountAsync(item => item.ParentId == parentId, cancellationToken), orderPage);
        var usagePages = Paging.Of(await db.AiUsageLogs.CountAsync(item => item.ParentId == parentId, cancellationToken), usagePage);
        return new ParentAiViewModel
        {
            KeyHint = account.KeyHint, KeyProvider = account.KeyProvider, KeySavedAt = account.KeySavedAt,
            KeyUnreadable = account.EncryptedKey is not null && Decrypt(account.EncryptedKey) is null,
            Credits = account.Credits, SellingOpen = CheckoutOpen,
            OrderPages = orderPages,
            UsagePages = usagePages,
            Orders = await db.AiCreditOrders.AsNoTracking().Where(item => item.ParentId == parentId).OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id).Page(orderPages)
                .Select(item => new AiOrderRow(item.Id, item.PlanCode, item.Credits, item.AmountVnd, item.Status, item.CreatedAt, item.PaidAt)).ToListAsync(cancellationToken),
            Usage = await db.AiUsageLogs.AsNoTracking().Where(item => item.ParentId == parentId).OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id).Page(usagePages)
                .Select(item => new AiUsageRow(item.Feature, item.Source, item.Model, item.Succeeded, item.CreatedAt)).ToListAsync(cancellationToken)
        };
    }

    // ---------- own key ----------

    public static string ProviderOf(string key) => key.StartsWith("sk-ant-", StringComparison.Ordinal) ? nameof(AiProvider.Anthropic) : nameof(AiProvider.Gemini);

    // Returns an error to show, or null when the key was saved.
    public async Task<string?> SaveKeyAsync(SafeLearnDbContext db, string parentId, string? key, CancellationToken cancellationToken)
    {
        key = key?.Trim() ?? "";
        if (key.Length is < 20 or > 300 || key.Any(ch => ch is < '!' or > '~'))
            return "Key không đúng dạng. Hãy dán nguyên key Gemini (Google AI Studio) hoặc Anthropic (bắt đầu bằng sk-ant-), không có dấu cách.";
        switch (await CheckAsync(key, cancellationToken))
        {
            case KeyCheck.Invalid:
                return "Nhà cung cấp AI từ chối key này (sai key, đã bị thu hồi hoặc chưa bật API). Key chưa được lưu.";
            case KeyCheck.Unknown:
                // Saving a key nobody could check would turn a typo into failed requests later (BUG-018).
                logger.LogWarning("A parent's AI key could not be checked now; it was not saved.");
                return "Chưa kiểm tra được key vì nhà cung cấp AI đang bận hoặc mất kết nối. Key chưa được lưu, bạn thử lại sau ít phút nhé.";
        }
        var account = await AccountAsync(db, parentId, cancellationToken);
        var now = DateTime.UtcNow;
        account.EncryptedKey = protector.Protect(key);
        account.KeyHint = key[^4..];
        account.KeyProvider = ProviderOf(key);
        account.KeySavedAt = now;
        account.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    public static async Task RemoveKeyAsync(SafeLearnDbContext db, string parentId, CancellationToken cancellationToken)
    {
        var account = await AccountAsync(db, parentId, cancellationToken);
        account.EncryptedKey = null;
        account.KeyHint = null;
        account.KeyProvider = null;
        account.KeySavedAt = null;
        account.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    // Asks the provider for its model list, which needs a valid key and costs nothing.
    public async Task<KeyCheck> CheckAsync(string key, CancellationToken cancellationToken)
    {
        var anthropic = ProviderOf(key) == nameof(AiProvider.Anthropic);
        var configured = options.Value.BaseUrlFor(anthropic ? AiProvider.Anthropic : AiProvider.Gemini);
        var baseUrl = string.IsNullOrWhiteSpace(configured)
            ? anthropic ? "https://api.anthropic.com" : "https://generativelanguage.googleapis.com"
            : configured.TrimEnd('/');
        using var request = new HttpRequestMessage(HttpMethod.Get, anthropic ? $"{baseUrl}/v1/models?limit=1" : $"{baseUrl}/v1beta/models?pageSize=1");
        // In headers, never in the URL, so the key stays out of logs.
        if (anthropic)
        {
            request.Headers.Add("x-api-key", key);
            request.Headers.Add("anthropic-version", "2023-06-01");
        }
        else request.Headers.Add("x-goog-api-key", key);
        try
        {
            using var response = await http.CreateClient(VerifyClient).SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode) return KeyCheck.Valid;
            return response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? KeyCheck.Invalid : KeyCheck.Unknown;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            return KeyCheck.Unknown;
        }
    }

    private string? Decrypt(string encrypted)
    {
        try
        {
            return protector.Unprotect(encrypted);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    // ---------- choosing the AI for one request ----------

    // A credit taken here is spent; call RefundAsync when the AI did not answer.
    public async Task<AiUse> ResolveAsync(SafeLearnDbContext db, string parentId, CancellationToken cancellationToken)
    {
        var account = await AccountAsync(db, parentId, cancellationToken);
        if (account.EncryptedKey is not null)
            // A key the parent chose but that cannot be read must not quietly turn into paid credits (BUG-020).
            return Decrypt(account.EncryptedKey) is { } key ? new AiUse(options.Value.WithKey(key), AiSource.OwnKey) : new AiUse(null, AiSource.KeyUnreadable);
        if (!options.Value.Configured) return new AiUse(null, AiSource.Offline);
        // One atomic statement, so two requests at once cannot spend the same last credit.
        var taken = await db.ParentAiAccounts.Where(item => item.ParentId == parentId && item.Credits > 0)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.Credits, item => item.Credits - 1).SetProperty(item => item.UpdatedAt, DateTime.UtcNow), cancellationToken);
        return taken == 1 ? new AiUse(options.Value, AiSource.Credit) : new AiUse(null, AiSource.Offline);
    }

    // Not cancellable on purpose: a refund must still happen when the request that took the credit was aborted (BUG-021).
    public static Task RefundAsync(SafeLearnDbContext db, string parentId, CancellationToken cancellationToken = default) =>
        db.ParentAiAccounts.Where(item => item.ParentId == parentId)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.Credits, item => item.Credits + 1), CancellationToken.None);

    public static async Task LogAsync(SafeLearnDbContext db, string parentId, string feature, string source, string? model, bool succeeded, CancellationToken cancellationToken)
    {
        db.AiUsageLogs.Add(new AiUsageLog
        {
            ParentId = parentId, Feature = feature, Source = source, Model = model is { Length: > 100 } ? model[..100] : model,
            Succeeded = succeeded, CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    // ---------- credit packs (simulated checkout) ----------

    public const int MaxPendingOrders = 3;

    public static async Task<AiCreditOrder?> OrderAsync(SafeLearnDbContext db, string parentId, string? planCode, CancellationToken cancellationToken)
    {
        if (AiPlans.Find(planCode) is not { } plan) return null;
        // An unpaid order of the same pack is reused, so repeated clicks do not pile up orders; older unpaid ones beyond a
        // few are cancelled (BUG-038).
        using var gate = await KeyedGate.EnterAsync($"ai-order:{parentId}", cancellationToken);
        var open = await db.AiCreditOrders.Where(item => item.ParentId == parentId && item.Status == AiOrderStatus.Pending)
            .OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id).ToListAsync(cancellationToken);
        if (open.FirstOrDefault(item => item.PlanCode == plan.Code) is { } same) return same;
        foreach (var stale in open.Skip(MaxPendingOrders - 1)) stale.Status = AiOrderStatus.Cancelled;
        var order = new AiCreditOrder
        {
            ParentId = parentId, PlanCode = plan.Code, Credits = plan.Credits, AmountVnd = plan.AmountVnd,
            Status = AiOrderStatus.Pending, CreatedAt = DateTime.UtcNow
        };
        db.AiCreditOrders.Add(order);
        await db.SaveChangesAsync(cancellationToken);
        return order;
    }

    // Marks a pending order paid and adds its credits, once: a second "pay" of the same order changes nothing.
    public static async Task<bool> PayAsync(SafeLearnDbContext db, string parentId, int orderId, CancellationToken cancellationToken)
    {
        await AccountAsync(db, parentId, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = DateTime.UtcNow;
        var paid = await db.AiCreditOrders.Where(item => item.Id == orderId && item.ParentId == parentId && item.Status == AiOrderStatus.Pending)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.Status, AiOrderStatus.Paid).SetProperty(item => item.PaidAt, now), cancellationToken);
        if (paid != 1) return false;
        var credits = await db.AiCreditOrders.Where(item => item.Id == orderId).Select(item => item.Credits).FirstAsync(cancellationToken);
        await db.ParentAiAccounts.Where(item => item.ParentId == parentId)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.Credits, item => item.Credits + credits).SetProperty(item => item.UpdatedAt, now), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public static async Task<bool> CancelAsync(SafeLearnDbContext db, string parentId, int orderId, CancellationToken cancellationToken) =>
        await db.AiCreditOrders.Where(item => item.Id == orderId && item.ParentId == parentId && item.Status == AiOrderStatus.Pending)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.Status, AiOrderStatus.Cancelled), cancellationToken) == 1;
}
