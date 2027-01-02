using Microsoft.AspNetCore.Identity;
using SafeLearnKids.Web.Data;

namespace SafeLearnKids.Web.Services;

/// <summary>Checks the password of a signed-in account (PIN page, change password) under the same lockout as the
/// login form: wrong tries count, a locked account is refused, a right one clears the count (BUG-032).</summary>
public static class PasswordGuard
{
    public enum Outcome { Right, Wrong, LockedOut }

    public static async Task<Outcome> CheckAsync(UserManager<ApplicationUser> users, ApplicationUser user, string? password)
    {
        if (await users.IsLockedOutAsync(user)) return Outcome.LockedOut;
        bool right;
        try
        {
            right = !string.IsNullOrEmpty(password) && await users.CheckPasswordAsync(user, password);
        }
        catch (FormatException)
        {
            // A damaged stored hash is a wrong password, not an error page.
            right = false;
        }
        if (right)
        {
            if (await users.GetAccessFailedCountAsync(user) > 0) await users.ResetAccessFailedCountAsync(user);
            return Outcome.Right;
        }
        await users.AccessFailedAsync(user);
        return await users.IsLockedOutAsync(user) ? Outcome.LockedOut : Outcome.Wrong;
    }

    public const string LockedMessage = "Nhập sai mật khẩu quá nhiều lần. Tài khoản tạm khóa ít phút, hãy thử lại sau.";
}
