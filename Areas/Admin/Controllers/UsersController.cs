using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SafeLearnKids.Web.Data;
using SafeLearnKids.Web.Models;
using SafeLearnKids.Web.Services;

namespace SafeLearnKids.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin")]
public class UsersController(
    UserManager<ApplicationUser> users,
    ApplicationDbContext db,
    AccountEmailService email,
    AccountActivityLog activity,
    AvatarStorage avatars,
    IServiceProvider services) : Controller
{
    private const int PageSize = Paging.PageSize;
    private const string SaveFailed = "Chưa thể lưu thay đổi. Vui lòng thử lại.";
    private const string ActorChanged = "Tài khoản quản trị của bạn vừa thay đổi nên chưa thực hiện thao tác này.";
    private const string EmailTaken = "Email này đã có tài khoản.";
    private const string EmailUnusable = "Không thể dùng email này cho tài khoản.";
    private const string InUse = "Tài khoản đã có hồ sơ bé hoặc dữ liệu liên quan nên không xóa được. Hãy khóa tài khoản.";
    private const string AdminGate = "admin-accounts";
    private static readonly string[] ManagedRoles = [DemoSeeder.ParentRole, DemoSeeder.AdminRole];

    [HttpGet("admin-users")]
    public async Task<IActionResult> Index(string? q, string? status, string? role, int page = 1, CancellationToken cancellationToken = default)
    {
        var matching = await Filter(q, status, role).CountAsync(cancellationToken);
        var totalPages = Math.Max(1, (int)Math.Ceiling(matching / (double)PageSize));
        page = Math.Clamp(page, 1, totalPages);
        var pageUsers = await Filter(q, status, role)
            .OrderByDescending(user => user.CreatedAt).ThenBy(user => user.Id)
            .Skip((page - 1) * PageSize).Take(PageSize)
            .ToListAsync(cancellationToken);
        return View(new AdminUsersViewModel
        {
            Q = q,
            Status = status,
            Role = role,
            Page = page,
            TotalPages = totalPages,
            Matching = matching,
            Total = await Filter(null, null, null).CountAsync(cancellationToken),
            Active = await Filter(null, AdminUserStatus.Active, null).CountAsync(cancellationToken),
            Locked = await Filter(null, AdminUserStatus.Locked, null).CountAsync(cancellationToken),
            Pending = await Filter(null, AdminUserStatus.Pending, null).CountAsync(cancellationToken),
            RoleOptions = await db.Roles.Select(item => item.Name!).OrderBy(name => name).ToListAsync(cancellationToken),
            Rows = await ToRowsAsync(pageUsers, cancellationToken)
        });
    }

    [HttpGet("admin-users/export")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("heavy")]
    public async Task<IActionResult> Export(string? q, string? status, string? role, CancellationToken cancellationToken)
    {
        // A bounded export, like the other CSV exports (BUG-052).
        var matches = await Filter(q, status, role).OrderByDescending(user => user.CreatedAt).Take(5000).ToListAsync(cancellationToken);
        var csv = new StringBuilder("Họ tên,Email,Vai trò,Số bé,Tham gia,Đăng nhập gần nhất,Trạng thái\r\n");
        foreach (var row in await ToRowsAsync(matches, cancellationToken))
        {
            csv.AppendJoin(',', new[]
            {
                row.Name, row.Email, string.Join(" ", row.Roles), row.Children.ToString(), row.CreatedAt.ToFamilyTime().ToString("yyyy-MM-dd"),
                row.LastLoginAt?.ToFamilyTime().ToString("yyyy-MM-dd HH:mm") ?? string.Empty, row.Status
            }.Select(CsvCell)).Append("\r\n");
        }
        await activity.AdminActionAsync(ActorId, "ExportUsers", null, $"{matches.Count} tài khoản");
        var content = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
        return File(content, "text/csv; charset=utf-8", "nguoi-dung.csv");
    }

    [HttpGet("admin-users/new")]
    public IActionResult Create() => View("Form", new AdminUserFormViewModel());

    [HttpPost("admin-users/new")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("account")]
    public async Task<IActionResult> Create(AdminUserFormViewModel model, CancellationToken cancellationToken)
    {
        model.Id = null;
        if (!ManagedRoles.Contains(model.Role)) ModelState.AddModelError(nameof(model.Role), "Vai trò không hợp lệ.");
        var (address, fullName) = Clean(model);
        if (fullName.Length == 1) ModelState.AddModelError(nameof(model.FullName), "Họ và tên cần từ 2 đến 100 ký tự.");
        if (ModelState.IsValid && await users.FindByEmailAsync(address) is not null) ModelState.AddModelError(nameof(model.Email), EmailTaken);
        if (!ModelState.IsValid) return View("Form", model);

        var user = new ApplicationUser { UserName = address, Email = address, FullName = fullName };
        try
        {
            // Dispose rolls back a user left without a role.
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
            var result = await users.CreateAsync(user);
            if (result.Succeeded) result = await users.AddToRoleAsync(user, model.Role);
            if (!result.Succeeded)
            {
                ModelState.AddModelError(nameof(model.Email), EmailUnusable);
                return View("Form", model);
            }
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Another request took the address after the check above.
            db.ChangeTracker.Clear();
            ModelState.AddModelError(nameof(model.Email), EmailTaken);
            return View("Form", model);
        }
        await email.SendInvitationAsync(user, cancellationToken);
        return await FinishAsync(user.Id, IdentityResult.Success, "CreateUser", "Đã tạo tài khoản và gửi email mời.", model.Role);
    }

    [HttpGet("admin-users/{id}/edit")]
    public async Task<IActionResult> Edit(string id)
    {
        var user = await users.FindByIdAsync(id);
        if (user is null) return NotFound();
        return View("Form", new AdminUserFormViewModel { Id = id, IsSelf = id == ActorId, FullName = user.FullName ?? string.Empty, Email = user.Email ?? string.Empty, AvatarUrl = user.AvatarUrl });
    }

    [HttpPost("admin-users/{id}/edit")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("heavy")]
    [RequestSizeLimit(AvatarStorage.MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = AvatarStorage.MaxRequestBytes)]
    public async Task<IActionResult> Edit(string id, AdminUserFormViewModel model, IFormFile? file, bool removeAvatar, CancellationToken cancellationToken)
    {
        var user = await users.FindByIdAsync(id);
        if (user is null) return NotFound();
        model.Id = id;
        model.IsSelf = id == ActorId;
        model.AvatarUrl = user.AvatarUrl;
        var (address, fullName) = Clean(model);
        var emailChanged = address.Length > 0 && !string.Equals(address, user.Email, StringComparison.OrdinalIgnoreCase);
        var profileChanged = emailChanged || fullName != user.FullName;
        if (file is not null && !await avatars.AcceptsAsync(file, cancellationToken)) ModelState.AddModelError(nameof(model.AvatarUrl), AvatarStorage.Rejected);
        if (fullName.Length == 1) ModelState.AddModelError(nameof(model.FullName), "Họ và tên cần từ 2 đến 100 ký tự.");
        // Changing it would unconfirm the address and lock the acting admin out.
        if (emailChanged && model.IsSelf) ModelState.AddModelError(nameof(model.Email), "Bạn không thể tự đổi email của mình tại đây.");
        if (ModelState.IsValid && emailChanged && await users.FindByEmailAsync(address) is not null) ModelState.AddModelError(nameof(model.Email), EmailTaken);
        if (!ModelState.IsValid) return View("Form", model);

        IdentityResult result;
        try
        {
            // A new address must be confirmed again, which signs the account out: for an admin that counts as losing one.
            using var gate = await KeyedGate.EnterAsync(AdminGate, cancellationToken);
            await using var transaction = await BeginAdminChangeAsync();
            if (emailChanged && !await ActorStillAdminAsync()) return Refuse(id, ActorChanged);
            user.FullName = fullName;
            result = emailChanged ? await users.SetUserNameAsync(user, address) : await users.UpdateAsync(user);
            // SetEmailAsync clears the confirmation and ends the account's sessions.
            if (result.Succeeded && emailChanged) result = await users.SetEmailAsync(user, address);
            if (result.Succeeded && transaction is not null) await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            ModelState.AddModelError(nameof(model.Email), EmailTaken);
            return View("Form", model);
        }
        if (!result.Succeeded)
        {
            db.ChangeTracker.Clear();
            ModelState.AddModelError(emailChanged ? nameof(model.Email) : string.Empty, emailChanged ? EmailUnusable : SaveFailed);
            return View("Form", model);
        }
        if (emailChanged && user.IsActive) await SendAccessEmailAsync(user, cancellationToken);
        var avatarAction = file is not null ? "ChangeAvatar" : removeAvatar && user.AvatarUrl is not null ? "RemoveAvatar" : null;
        if (avatarAction is not null && !await (file is not null ? avatars.ReplaceAsync(user, file, cancellationToken) : avatars.RemoveAsync(user)))
            return Refuse(id, profileChanged ? "Đã lưu thông tin nhưng chưa lưu được ảnh. Vui lòng thử lại." : SaveFailed);
        var message = emailChanged ? "Đã lưu thay đổi. Địa chỉ mới cần được xác minh." : "Đã lưu thay đổi.";
        if (!profileChanged && avatarAction is not null) return await FinishAsync(id, result, avatarAction, message);
        if (avatarAction is not null) await activity.AdminActionAsync(ActorId, avatarAction, id, null);
        return await FinishAsync(id, result, "UpdateUser", message, emailChanged ? "Đổi email" : null);
    }

    [HttpPost("admin-users/{id}/delete")]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        var user = await users.FindByIdAsync(id);
        if (user is null) return NotFound();
        // The acting admin cannot be deleted, so one admin always remains.
        if (id == ActorId) return Refuse(id, "Bạn không thể tự xóa tài khoản của mình.");
        var business = services.GetService<SafeLearnDbContext>();
        // Children's learning data follows the parent privacy flow, not an admin click.
        if (business is not null && await business.ChildProfiles.AnyAsync(child => child.ParentId == id || child.UserId == id, cancellationToken))
            return Refuse(id, InUse);
        // Paid AI orders are payment records: an account that has them is disabled, not deleted (BUG-047).
        if (business is not null && await business.AiCreditOrders.AnyAsync(order => order.ParentId == id && order.Status == AiOrderStatus.Paid, cancellationToken))
            return Refuse(id, "Tài khoản có đơn mua lượt AI đã thanh toán nên cần giữ lại. Hãy khóa tài khoản thay vì xóa.");
        var roles = string.Join(", ", await users.GetRolesAsync(user));
        var avatar = user.AvatarUrl;
        // The foreign key is cleared on delete, so the account's rows are found now; whatever address was typed
        // (also one the account had before an email change) is then removed in one set-based update.
        var history = business is null ? [] : await business.LoginHistories.Where(item => item.UserId == id).Select(item => item.Id).ToListAsync(cancellationToken);
        try
        {
            using var gate = await KeyedGate.EnterAsync(AdminGate, cancellationToken);
            await using var transaction = await BeginAdminChangeAsync();
            if (!await ActorStillAdminAsync()) return Refuse(id, ActorChanged);
            if (!(await users.DeleteAsync(user)).Succeeded) return Refuse(id, SaveFailed);
            if (transaction is not null) await transaction.CommitAsync(CancellationToken.None);
        }
        catch (DbUpdateException)
        {
            // Lessons, reviews and other shared records still reference this account.
            db.ChangeTracker.Clear();
            return Refuse(id, InUse);
        }
        avatars.Delete(avatar);
        // The sign-in history stays for security review (time, address, result); only the typed email, which is the
        // person's data, is removed (BUG-047).
        // One set-based update, no rows loaded (BUG-052).
        if (business is not null && history.Count > 0)
            await business.LoginHistories.Where(item => history.Contains(item.Id))
                .ExecuteUpdateAsync(set => set.SetProperty(item => item.UserNameTried, "(tài khoản đã xóa)"), cancellationToken);
        await activity.AdminActionAsync(ActorId, "DeleteUser", id, roles);
        TempData["Info"] = "Đã xóa tài khoản.";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet("admin-users/{id}")]
    public async Task<IActionResult> Details(string id, CancellationToken cancellationToken)
    {
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(item => item.Id == id, cancellationToken);
        if (user is null) return NotFound();
        var row = (await ToRowsAsync([user], cancellationToken))[0];
        var logins = new List<AdminLoginRow>();
        var audit = new List<AdminAuditRow>();
        var children = new List<AdminChildRow>();
        if (services.GetService<SafeLearnDbContext>() is { } business)
        {
            children = await business.ChildProfiles.AsNoTracking().Where(child => child.ParentId == id && child.IsActive)
                .OrderBy(child => child.CreatedAt).ThenBy(child => child.Id)
                .Select(child => new AdminChildRow(child.DisplayName, child.GradeLevel.Name, child.BirthYear,
                    child.ChildSubjects.OrderBy(item => item.Subject.SortOrder).Select(item => item.Subject.Name).ToList(), child.CreatedAt))
                .ToListAsync(cancellationToken);
            logins = await business.LoginHistories.AsNoTracking().Where(item => item.UserId == id)
                .OrderByDescending(item => item.CreatedAt).Take(10)
                .Select(item => new AdminLoginRow(item.CreatedAt, item.Succeeded, item.FailReason, item.IpAddress))
                .ToListAsync(cancellationToken);
            audit = await business.AuditLogs.AsNoTracking()
                .Where(item => item.EntityType == AccountActivityLog.UserEntity && item.EntityId == id)
                .OrderByDescending(item => item.CreatedAt).Take(10)
                .Select(item => new AdminAuditRow(item.CreatedAt, item.Action, item.Detail, item.Actor == null ? null : item.Actor.Email))
                .ToListAsync(cancellationToken);
        }
        return View(new AdminUserDetailViewModel
        {
            User = row,
            EmailConfirmed = user.EmailConfirmed,
            Disabled = !user.IsActive,
            LockedOutUntil = user.LockoutEnd > DateTimeOffset.UtcNow ? user.LockoutEnd : null,
            IsSelf = id == ActorId,
            RoleEditable = RoleEditable(row.Roles),
            Children = children,
            Logins = logins,
            Audit = audit
        });
    }

    [HttpPost("admin-users/{id}/lock")]
    public async Task<IActionResult> Lock(string id)
    {
        var user = await users.FindByIdAsync(id);
        if (user is null) return NotFound();
        // An admin can only be locked by another active admin, so one always remains.
        if (id == ActorId) return Refuse(id, "Bạn không thể tự khóa tài khoản của mình.");
        IdentityResult result;
        using (await KeyedGate.EnterAsync(AdminGate, HttpContext.RequestAborted))
        await using (var transaction = await BeginAdminChangeAsync())
        {
            if (!await ActorStillAdminAsync()) return Refuse(id, ActorChanged);
            user.IsActive = false;
            result = await users.UpdateSecurityStampAsync(user);
            if (result.Succeeded && transaction is not null) await transaction.CommitAsync();
        }
        return await FinishAsync(id, result, "LockUser", "Đã khóa tài khoản và kết thúc mọi phiên đăng nhập.");
    }

    [HttpPost("admin-users/{id}/unlock")]
    public async Task<IActionResult> Unlock(string id)
    {
        var user = await users.FindByIdAsync(id);
        if (user is null) return NotFound();
        user.IsActive = true;
        user.LockoutEnd = null;
        user.AccessFailedCount = 0;
        return await FinishAsync(id, await users.UpdateAsync(user), "UnlockUser", "Đã mở khóa tài khoản.");
    }

    [HttpPost("admin-users/{id}/role")]
    public async Task<IActionResult> SetRole(string id, [FromForm] string? role)
    {
        var user = await users.FindByIdAsync(id);
        if (user is null) return NotFound();
        if (role is null || !ManagedRoles.Contains(role)) return Refuse(id, "Vai trò không hợp lệ.");
        if (id == ActorId) return Refuse(id, "Bạn không thể tự đổi vai trò của mình.");
        var current = await users.GetRolesAsync(user);
        if (!RoleEditable(current)) return Refuse(id, "Vai trò của tài khoản này không chỉnh được tại đây.");
        if (role == DemoSeeder.AdminRole && user is not { IsActive: true, EmailConfirmed: true })
            return Refuse(id, "Chỉ cấp quyền Admin cho tài khoản đang hoạt động và đã xác minh email.");
        if (current.Contains(role)) return Refuse(id, "Tài khoản đã có vai trò này.");

        // Dispose rolls back a partial role swap.
        var result = IdentityResult.Success;
        using (await KeyedGate.EnterAsync(AdminGate, HttpContext.RequestAborted))
        await using (var transaction = await BeginAdminChangeAsync())
        {
            if (!await ActorStillAdminAsync()) return Refuse(id, ActorChanged);
            foreach (var previous in current)
                if (result.Succeeded) result = await users.RemoveFromRoleAsync(user, previous);
            if (result.Succeeded) result = await users.AddToRoleAsync(user, role);
            // Roles live in the cookie, so sessions holding the old role must end.
            if (result.Succeeded) result = await users.UpdateSecurityStampAsync(user);
            if (result.Succeeded && transaction is not null) await transaction.CommitAsync();
        }
        return await FinishAsync(id, result, "ChangeRole", "Đã đổi vai trò và kết thúc các phiên đăng nhập cũ.", role);
    }

    [HttpPost("admin-users/{id}/resend-confirmation")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("account")]
    public async Task<IActionResult> ResendConfirmation(string id, CancellationToken cancellationToken)
    {
        var user = await users.FindByIdAsync(id);
        if (user is null) return NotFound();
        if (user is not { IsActive: true, EmailConfirmed: false }) return Refuse(id, "Chỉ gửi xác minh cho tài khoản đang chờ xác minh.");
        await SendAccessEmailAsync(user, cancellationToken);
        return await FinishAsync(id, IdentityResult.Success, "ResendConfirmation", "Đang gửi email xác minh. Nếu sau vài phút chưa thấy, hãy kiểm tra mục Spam.");
    }

    [HttpPost("admin-users/{id}/send-reset")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("account")]
    public async Task<IActionResult> SendReset(string id, CancellationToken cancellationToken)
    {
        var user = await users.FindByIdAsync(id);
        if (user is null) return NotFound();
        if (user is not { IsActive: true, EmailConfirmed: true }) return Refuse(id, "Chỉ gửi đặt lại mật khẩu cho tài khoản đang hoạt động.");
        await email.SendPasswordResetAsync(user, cancellationToken);
        return await FinishAsync(id, IdentityResult.Success, "SendPasswordReset", "Đang gửi email đặt lại mật khẩu. Nếu sau vài phút chưa thấy, hãy kiểm tra mục Spam.");
    }

    private string ActorId => users.GetUserId(User)!;

    // An empty box is bound as null: the Required messages handle it, so it must not crash before they are shown (FIX-01).
    private static (string Address, string FullName) Clean(AdminUserFormViewModel model)
    {
        model.Email = model.Email?.Trim() ?? string.Empty;
        model.FullName = model.FullName?.Trim() ?? string.Empty;
        return (model.Email, model.FullName);
    }

    // FIX-05: changes that can take an admin away run one at a time (the gate inside this app, the SQL lock across
    // several instances; the lock ends with the transaction). Inside it the acting admin is read again: they must still
    // be an active admin, and nobody can change their own account here, so at least one admin always remains.
    private async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> BeginAdminChangeAsync()
    {
        if (!db.Database.IsRelational()) return null;
        var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            await db.Database.ExecuteSqlRawAsync(
                "DECLARE @result int; EXEC @result = sp_getapplock @Resource = N'SafeLearnKids.AdminAccounts', @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 15000; "
                + "IF @result < 0 THROW 50002, N'Admin account lock not granted.', 1;");
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    private Task<bool> ActorStillAdminAsync()
    {
        var (actor, now) = (ActorId, DateTimeOffset.UtcNow);
        return db.Users.AsNoTracking().AnyAsync(user => user.Id == actor && user.IsActive && user.EmailConfirmed && !(user.LockoutEnd > now)
            && db.UserRoles.Any(link => link.UserId == actor && db.Roles.Any(role => role.Id == link.RoleId && role.Name == DemoSeeder.AdminRole)));
    }

    private async Task SendAccessEmailAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        if (await users.HasPasswordAsync(user)) await email.SendConfirmationAsync(user, cancellationToken);
        else await email.SendInvitationAsync(user, cancellationToken);
    }

    private static bool RoleEditable(IEnumerable<string> roles) => roles.All(ManagedRoles.Contains);

    private IQueryable<ApplicationUser> Filter(string? q, string? status, string? role)
    {
        var now = DateTimeOffset.UtcNow;
        var query = db.Users.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(user => user.Email!.Contains(term) || user.FullName!.Contains(term));
        }
        if (!string.IsNullOrWhiteSpace(role))
            query = query.Where(user => db.UserRoles.Any(link => link.UserId == user.Id
                && db.Roles.Any(item => item.Id == link.RoleId && item.Name == role)));
        return status switch
        {
            AdminUserStatus.Locked => query.Where(user => !user.IsActive || user.LockoutEnd > now),
            AdminUserStatus.Pending => query.Where(user => user.IsActive && !(user.LockoutEnd > now) && !user.EmailConfirmed),
            AdminUserStatus.Active => query.Where(user => user.IsActive && !(user.LockoutEnd > now) && user.EmailConfirmed),
            _ => query
        };
    }

    private async Task<IReadOnlyList<AdminUserRow>> ToRowsAsync(IReadOnlyCollection<ApplicationUser> page, CancellationToken cancellationToken)
    {
        var ids = page.Select(user => user.Id).ToList();
        var roles = (await (from link in db.UserRoles
                            join role in db.Roles on link.RoleId equals role.Id
                            where ids.Contains(link.UserId)
                            select new { link.UserId, role.Name }).ToListAsync(cancellationToken))
            .ToLookup(item => item.UserId, item => item.Name!);
        var children = services.GetService<SafeLearnDbContext>() is { } business
            ? await business.ChildProfiles.AsNoTracking().Where(child => child.IsActive && ids.Contains(child.ParentId))
                .GroupBy(child => child.ParentId).Select(group => new { group.Key, Count = group.Count() })
                .ToDictionaryAsync(item => item.Key, item => item.Count, cancellationToken)
            : [];
        var now = DateTimeOffset.UtcNow;
        return page.Select(user => new AdminUserRow(
            user.Id,
            user.FullName ?? user.UserName ?? string.Empty,
            user.Email ?? string.Empty,
            roles[user.Id].OrderBy(name => name).ToList(),
            children.GetValueOrDefault(user.Id),
            user.CreatedAt,
            user.LastLoginAt,
            !user.IsActive || user.LockoutEnd > now ? AdminUserStatus.Locked
                : user.EmailConfirmed ? AdminUserStatus.Active : AdminUserStatus.Pending,
            user.AvatarUrl)).ToList();
    }

    // Names come from the sign-up form; spreadsheets must not run them as formulas.
    private static string CsvCell(string value) => Services.Csv.Cell(value);

    private async Task<IActionResult> FinishAsync(string id, IdentityResult result, string action, string message, string? detail = null)
    {
        if (!result.Succeeded) return Refuse(id, SaveFailed);
        await activity.AdminActionAsync(ActorId, action, id, detail);
        TempData["Info"] = message;
        return RedirectToAction(nameof(Details), new { id });
    }

    private RedirectToActionResult Refuse(string id, string message)
    {
        TempData["Error"] = message;
        return RedirectToAction(nameof(Details), new { id });
    }
}
