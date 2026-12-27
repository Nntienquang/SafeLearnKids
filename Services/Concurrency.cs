using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace SafeLearnKids.Web.Services;

/// <summary>Optimistic concurrency from a form: the RowVersion the page was rendered with becomes the original value,
/// so SaveChanges fails when someone changed the row in between.</summary>
public static class Concurrency
{
    public static bool Expect(PropertyEntry property, string? rowVersion)
    {
        if (string.IsNullOrEmpty(rowVersion)) return false;
        try
        {
            property.OriginalValue = Convert.FromBase64String(rowVersion);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
