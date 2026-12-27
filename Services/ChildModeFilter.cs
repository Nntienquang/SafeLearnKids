using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace SafeLearnKids.Web.Services;

// US-50: while a child is using the device (the child-mode cookie is set and belongs to this parent), only the child
// area and the public pages (home, terms, errors) open. The parent area, the admin area and the account pages
// (change password, recover, sign out...) send them back to the child home. Only the PIN screen (/kids-exit) ends child mode.
public sealed class ChildModeFilter(KidContext kids) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (http.User.Identity?.IsAuthenticated == true && http.Request.Cookies.ContainsKey(KidContext.CookieName) && !Open(context))
        {
            if (await kids.InChildModeAsync(http.RequestAborted))
            {
                context.Result = HttpMethods.IsGet(http.Request.Method) ? new RedirectResult("/kids-home") : new StatusCodeResult(StatusCodes.Status403Forbidden);
                return;
            }
            // A cookie left from another account or a deleted child means nothing.
            kids.Clear();
        }
        await next();
    }

    private static bool Open(ActionExecutingContext context)
    {
        var area = context.RouteData.Values["area"] as string;
        var controller = context.RouteData.Values["controller"] as string;
        return area == "Kids" || (string.IsNullOrEmpty(area) && controller == "Home");
    }
}
