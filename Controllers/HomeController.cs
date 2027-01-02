using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace SafeLearnKids.Web.Controllers;

// The design-system and state gallery pages are developer tools; outside Development they answer 404.
public class HomeController(IWebHostEnvironment environment) : Controller
{
    [AllowAnonymous]
    [HttpGet("")]
    public IActionResult Index() => View();

    [AllowAnonymous]
    [HttpGet("design-system")]
    public IActionResult DesignSystem() => environment.IsDevelopment() ? View() : NotFound();

    [AllowAnonymous]
    [HttpGet("states")]
    public IActionResult States() => environment.IsDevelopment() ? View() : NotFound();

    [AllowAnonymous]
    [HttpGet("terms")]
    public IActionResult Terms() => View();

    [AllowAnonymous]
    [HttpGet("child-data-policy")]
    public IActionResult ChildDataPolicy() => View();

    [AllowAnonymous]
    // The failed request is replayed here with its own method and form, so the token was already checked (or is what failed),
    // and the code comes from the path only: a form field named "Code" must not replace it (FIX-07).
    [IgnoreAntiforgeryToken]
    [Route("error/{code?}")]
    public IActionResult Error()
    {
        int? code = int.TryParse(RouteData.Values["code"] as string, out var value) ? value : null;
        // Only real error codes are echoed; anything else (a hand-typed /error/200 or /error/9999) is a 500.
        Response.StatusCode = code is >= 400 and <= 599 ? code.Value : 500;
        return View("NotFound");
    }
}
