using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SafeLearnKids.Web.Data;
using SafeLearnKids.Web.Models;
using SafeLearnKids.Web.Services;

namespace SafeLearnKids.Web.Areas.Parent.Controllers;

// "Trợ lý AI": the parent's own API key, the credits left on the system key, and buying credit packs.
// The checkout is simulated (no money moves); it shows the flow and keeps a record of every order.
[Area("Parent")]
[Authorize(Roles = "Parent")]
public class AiController(ParentAiService ai, AccountActivityLog activity, IServiceProvider services) : Controller
{
    private SafeLearnDbContext? Db => services.GetService<SafeLearnDbContext>();
    private string ParentId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    [HttpGet("ai-settings")]
    public async Task<IActionResult> Index(int opage = 1, int upage = 1, CancellationToken cancellationToken = default)
    {
        if (Db is not { } db) return View("SqlOnly");
        return View(await ai.PageAsync(db, ParentId, cancellationToken, opage, upage));
    }

    [HttpPost("ai-settings/key")]
    [EnableRateLimiting("account")]
    public async Task<IActionResult> SaveKey([FromForm] string? key, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        if (await ai.SaveKeyAsync(db, ParentId, key, cancellationToken) is { } problem) TempData["Error"] = problem;
        else
        {
            // The audit entry names the provider only, never the key.
            await activity.ContentActionAsync(ParentId, "ParentAi", 0, "SaveAiKey", ParentAiService.ProviderOf(key!.Trim()));
            TempData["Info"] = "Đã lưu key. Từ giờ các tính năng AI dùng key riêng của bạn và không trừ lượt.";
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("ai-settings/key/delete")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("account")]
    public async Task<IActionResult> DeleteKey(CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        await ParentAiService.RemoveKeyAsync(db, ParentId, cancellationToken);
        await activity.ContentActionAsync(ParentId, "ParentAi", 0, "DeleteAiKey");
        TempData["Info"] = "Đã xóa key riêng. Các tính năng AI sẽ dùng lượt của gói.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("ai-settings/buy")]
    [EnableRateLimiting("account")]
    public async Task<IActionResult> Buy([FromForm] string? plan, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        if (!ai.CheckoutOpen)
        {
            TempData["Error"] = "Hệ thống tạm chưa bán gói lượt AI. Bạn có thể dùng key riêng.";
            return RedirectToAction(nameof(Index));
        }
        if (await ParentAiService.OrderAsync(db, ParentId, plan, cancellationToken) is not { } order)
        {
            TempData["Error"] = "Chọn một gói để mua.";
            return RedirectToAction(nameof(Index));
        }
        return RedirectToAction(nameof(Checkout), new { id = order.Id });
    }

    [HttpGet("ai-settings/checkout/{id:int}")]
    public async Task<IActionResult> Checkout(int id, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        var order = await db.AiCreditOrders.AsNoTracking().Where(item => item.Id == id && item.ParentId == ParentId)
            .Select(item => new AiOrderRow(item.Id, item.PlanCode, item.Credits, item.AmountVnd, item.Status, item.CreatedAt, item.PaidAt))
            .FirstOrDefaultAsync(cancellationToken);
        return order is null ? NotFound() : View(order);
    }

    [HttpPost("ai-settings/checkout/{id:int}/pay")]
    [EnableRateLimiting("account")]
    public async Task<IActionResult> Pay(int id, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        // The checkout is simulated: with it switched off nothing can be paid, so no credits are given away.
        if (!ai.CheckoutOpen) return NotFound();
        var order = await db.AiCreditOrders.AsNoTracking().Where(item => item.Id == id && item.ParentId == ParentId)
            .Select(item => new { item.Credits, item.AmountVnd, item.PlanCode }).FirstOrDefaultAsync(cancellationToken);
        if (order is null) return NotFound();
        if (!await ParentAiService.PayAsync(db, ParentId, id, cancellationToken))
        {
            TempData["Error"] = "Đơn này đã được thanh toán hoặc đã hủy.";
            return RedirectToAction(nameof(Index));
        }
        NotificationWriter.Add(db, ParentId, "System", "Đã cộng lượt AI", $"Đơn #{id}: +{order.Credits} lượt ({AiPlans.Find(order.PlanCode)?.Price}).", "/ai-settings");
        await db.SaveChangesAsync(cancellationToken);
        await activity.ContentActionAsync(ParentId, "AiCreditOrder", id, "PayAiCredits", $"{order.PlanCode} · {order.Credits} lượt · {order.AmountVnd} đ");
        TempData["Info"] = $"Thanh toán thành công. Đã cộng {order.Credits} lượt AI.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("ai-settings/checkout/{id:int}/cancel")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("account")]
    public async Task<IActionResult> Cancel(int id, CancellationToken cancellationToken)
    {
        if (Db is not { } db) return View("SqlOnly");
        if (!await db.AiCreditOrders.AnyAsync(item => item.Id == id && item.ParentId == ParentId, cancellationToken)) return NotFound();
        if (await ParentAiService.CancelAsync(db, ParentId, id, cancellationToken)) TempData["Info"] = "Đã hủy đơn.";
        else TempData["Error"] = "Đơn này đã được thanh toán hoặc đã hủy trước đó.";
        return RedirectToAction(nameof(Index));
    }
}
