using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.Threading.RateLimiting;
using SafeLearnKids.Web.Data;
using SafeLearnKids.Web.Services;

var builder = WebApplication.CreateBuilder(args);
// Family days and times follow one zone, not the server's (App:TimeZone, default Asia/Ho_Chi_Minh).
SafeLearnKids.Web.FamilyClock.Use(builder.Configuration["App:TimeZone"]);
var development = builder.Environment.IsDevelopment();
var security = builder.Configuration.GetSection("Auth").Get<AccountSecurityOptions>() ?? new();
builder.Services.AddOptions<AccountSecurityOptions>().Bind(builder.Configuration.GetSection("Auth"))
    .Validate(options => options.PasswordResetTokenLifetime >= TimeSpan.FromSeconds(1) && options.PasswordResetTokenLifetime <= TimeSpan.FromDays(1)
        && options.EmailConfirmationTokenLifetime >= TimeSpan.FromSeconds(1) && options.EmailConfirmationTokenLifetime <= TimeSpan.FromDays(7)
        && options.RateLimitPermitLimit is >= 1 and <= 1000 && options.RateLimitWindowSeconds is >= 1 and <= 3600,
        "Invalid authentication token lifetime or rate limit configuration.").ValidateOnStart();
builder.Services.AddOptions<AccountEmailOptions>().Bind(builder.Configuration.GetSection("Email"))
    .Validate(options => Uri.TryCreate(options.PublicBaseUrl, UriKind.Absolute, out var uri)
        && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
        && (uri.Scheme == "https" || development && uri.IsLoopback && uri.Scheme == "http"),
        "Configure Email:PublicBaseUrl with a trusted HTTPS origin (HTTP loopback is allowed in Development).")
    .Validate(options => options.DeliveryMethod == "Pickup" && development
        || options.DeliveryMethod == "Smtp" && !string.IsNullOrWhiteSpace(options.Host) && options.Port is >= 1 and <= 65535,
        "Configure SMTP, or use private email pickup in Development only.")
    .Validate(options => System.Net.Mail.MailAddress.TryCreate(options.FromAddress, out _), "Configure a valid Email:FromAddress.")
    .ValidateOnStart();
builder.Services.AddScoped<AccountEmailService>();
builder.Services.AddScoped<AccountActivityLog>();
builder.Services.AddScoped<AvatarStorage>();
builder.Services.AddScoped<ChildProfileService>();
builder.Services.AddScoped<LessonFileStorage>();
builder.Services.Configure<YouTubeOptions>(builder.Configuration.GetSection("YouTube"));
// Request URLs carry the YouTube API key, so HttpClient must not log them.
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Services.AddHttpClient(SourceSyncService.ClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("SafeLearnKids/1.0");
});
builder.Services.AddScoped<SourceSyncService>();
builder.Services.AddSingleton<SourceSyncQueue>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<SourceSyncQueue>());
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<KidContext>();
// US-40: Ai:ApiKey stays empty in appsettings.json; set it with user-secrets. Without it suggestions come from the offline generator.
builder.Services.Configure<AiOptions>(builder.Configuration.GetSection("Ai"));
// Ai:Provider "Gemini", or any key that is not an Anthropic "sk-ant-" key, goes to Gemini's REST API instead of Anthropic's.
builder.Services.AddHttpClient<GeminiClient>(client => client.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddScoped<QuestionSuggester>();
builder.Services.AddScoped<SourceAssessor>();
builder.Services.AddScoped<KidExplainer>();
// AI for parents: their own key (checked once against the provider when saved) or credits on the system key.
builder.Services.AddHttpClient(ParentAiService.VerifyClient, client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddScoped<ParentAiService>();
builder.Services.AddSingleton<AccountEmailQueue>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<AccountEmailQueue>());

#if DEBUG
// Resolve static assets when Debug launches use a different content root or environment.
builder.WebHost.UseStaticWebAssets();
#endif

var useInMemory = builder.Configuration.GetValue<bool>("Demo:UseInMemoryDatabase");
if (!development && (useInMemory || builder.Configuration.GetValue<bool>("Demo:SeedDemoAccounts")))
    throw new InvalidOperationException("InMemory and known demo accounts are allowed only in Development.");
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (!useInMemory && string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("Configure ConnectionStrings:DefaultConnection for SQL Server.");
}

builder.Services.AddDbContext<ApplicationDbContext>(options =>
{
    if (useInMemory)
        options.UseInMemoryDatabase("SafeLearnKids");
    else
        options.UseSqlServer(connectionString);
});
if (!useInMemory)
{
    builder.Services.AddDbContext<SafeLearnDbContext>(options => options.UseSqlServer(connectionString));
}

builder.Services
    .AddIdentity<ApplicationUser, IdentityRole>(options =>
    {
        options.User.RequireUniqueEmail = true;
        options.SignIn.RequireConfirmedEmail = true;
        options.Tokens.EmailConfirmationTokenProvider = "EmailConfirmation";
        options.Password.RequiredLength = 8;
        options.Password.RequireNonAlphanumeric = false;
        options.Password.RequireUppercase = false;
        options.Lockout.AllowedForNewUsers = true;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
    })
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddDefaultTokenProviders()
    .AddTokenProvider<EmailConfirmationTokenProvider>("EmailConfirmation")
    .AddSignInManager<AppSignInManager>();
builder.Services.Configure<DataProtectionTokenProviderOptions>(options => options.TokenLifespan = security.PasswordResetTokenLifetime);
builder.Services.Configure<EmailConfirmationTokenProviderOptions>(options => options.TokenLifespan = security.EmailConfirmationTokenLifetime);
// Validate the database security stamp on every request so revoked tickets cannot be replayed.
builder.Services.Configure<SecurityStampValidatorOptions>(options => options.ValidationInterval = TimeSpan.Zero);

builder.Services.AddScoped<IUserClaimsPrincipalFactory<ApplicationUser>, AppClaimsFactory>();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/login";
    options.AccessDeniedPath = "/error/403";
    options.LogoutPath = "/logout";
    options.Cookie.Name = useInMemory ? ".SafeLearnKids.DemoIdentity" : ".SafeLearnKids.Identity";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = development ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    options.SlidingExpiration = true;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
});

builder.Services.AddAntiforgery(options =>
{
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = development ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("account", context =>
        HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)
            ? RateLimitPartition.GetNoLimiter(("read", "read"))
            : RateLimitPartition.GetFixedWindowLimiter(
                // Route aliases must share the same action's per-IP budget.
                (context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>()?.Id ?? "account"),
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = security.RateLimitPermitLimit, Window = TimeSpan.FromSeconds(security.RateLimitWindowSeconds),
                    QueueLimit = 0, AutoReplenishment = true
                }));
    // Exports, search and health probe are reads that cost the database: a per-address budget for them too (BUG-052).
    options.AddPolicy("heavy", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            (context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>()?.Id ?? context.Request.Path.Value ?? "heavy"),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = security.RateLimitPermitLimit * 3, Window = TimeSpan.FromSeconds(security.RateLimitWindowSeconds),
                QueueLimit = 0, AutoReplenishment = true
            }));
    // Every other POST (WriteRateLimitConvention): far above what a person does, per account and action (QA-06).
    options.AddPolicy("write", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            (Visitor(context), context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>()?.Id ?? "write"),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = security.RateLimitPermitLimit * 12, Window = TimeSpan.FromSeconds(security.RateLimitWindowSeconds),
                QueueLimit = 0, AutoReplenishment = true
            }));
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.ContentType = "text/plain; charset=utf-8";
        context.HttpContext.Response.Headers.RetryAfter = security.RateLimitWindowSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await context.HttpContext.Response.WriteAsync("Bạn thao tác quá nhanh. Vui lòng thử lại sau.", cancellationToken);
    };
});
builder.Services.AddMemoryCache();
builder.Services.AddScoped<ParentSettings>();
builder.Services.AddScoped<ChildModeFilter>();
// US-47/48: weekly reports and daily admin numbers, filled in the background (section "Jobs").
builder.Services.Configure<JobOptions>(builder.Configuration.GetSection("Jobs"));
builder.Services.AddSingleton<DailyJobs>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<DailyJobs>());
// Sign-in cookies, antiforgery and email links are protected with these keys. Persist them so a restart or a
// second instance does not sign everybody out or break links already sent (DataProtection:KeysPath, default App_Data/keys).
var keysPath = builder.Configuration["DataProtection:KeysPath"];
if (string.IsNullOrWhiteSpace(keysPath) && !development) keysPath = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "keys");
var dataProtection = builder.Services.AddDataProtection().SetApplicationName("SafeLearnKids");
if (!string.IsNullOrWhiteSpace(keysPath)) dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysPath));
// On Linux (Docker) there is no DPAPI, so the key ring would sit on disk as plain XML. With DataProtection:CertificatePath
// (a .pfx, password in DataProtection:CertificatePassword) the keys are encrypted with that certificate (BUG-073).
var keyCertificate = builder.Configuration["DataProtection:CertificatePath"];
if (!string.IsNullOrWhiteSpace(keyCertificate))
    dataProtection.ProtectKeysWithCertificate(System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12FromFile(
        keyCertificate, builder.Configuration["DataProtection:CertificatePassword"]));
else if (!development && !OperatingSystem.IsWindows())
    Console.Error.WriteLine("Warning: DataProtection keys are stored unencrypted. Set DataProtection:CertificatePath to encrypt them.");
// Behind a reverse proxy (IIS out-of-process, Nginx, a cloud load balancer) the client IP and HTTPS scheme come from
// X-Forwarded-* headers. Trust them only when Proxy:Enabled is set, and only from Proxy:KnownProxies when listed.
var proxy = builder.Configuration.GetSection("Proxy");
var behindProxy = proxy.GetValue<bool>("Enabled");
if (behindProxy)
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        // One hop (Caddy) by default; 2 when a CDN such as Cloudflare's proxy sits in front of Caddy, so each visitor
        // keeps their own address for the rate limits (BUG-034).
        options.ForwardLimit = Math.Clamp(proxy.GetValue<int?>("ForwardLimit") ?? 1, 1, 5);
        var known = proxy.GetSection("KnownProxies").Get<string[]>() ?? [];
        // Proxy:KnownNetworks: CIDR ranges of the proxies, e.g. the compose network. Only they may set X-Forwarded-*.
        var networks = proxy.GetSection("KnownNetworks").Get<string[]>() ?? [];
        // The framework trusts this machine by default. A list given here is the whole list (QA-02); without one the app must
        // be reachable only through the proxy (bound to localhost or a private network).
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (var address in known) options.KnownProxies.Add(IPAddress.Parse(address));
        foreach (var network in networks) options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
    });
builder.Services.AddControllersWithViews(options =>
{
    options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());
    // Child mode locks the parent area on the server, not only in the page scripts.
    options.Filters.AddService<ChildModeFilter>();
    options.Filters.Add(new UnreadableFormFilter());
    options.Conventions.Add(new WriteRateLimitConvention());
    options.ModelBinderProviders.Insert(0, new FormBoolBinderProvider());
    // Text is trimmed before validation, and validation messages are in Vietnamese (BUG-057, BUG-059).
    options.ModelBinderProviders.Insert(0, new SafeLearnKids.Web.Services.TrimmedStringBinderProvider());
    SafeLearnKids.Web.Services.VietnameseValidationMetadata.Use(options);
});

var app = builder.Build();

app.Logger.LogInformation(
    "Static assets: Environment={Environment}, ContentRoot={ContentRoot}, WebRoot={WebRoot}, ThemeCss={ThemeCss}, AuthCss={AuthCss}, UiJs={UiJs}",
    app.Environment.EnvironmentName,
    app.Environment.ContentRootPath,
    app.Environment.WebRootPath,
    app.Environment.WebRootFileProvider.GetFileInfo("css/theme.css").Exists,
    app.Environment.WebRootFileProvider.GetFileInfo("css/auth.css").Exists,
    app.Environment.WebRootFileProvider.GetFileInfo("js/ui.js").Exists);

if (behindProxy) app.UseForwardedHeaders();
// Keep exception details out of HTTP responses, including local account workflows.
app.UseExceptionHandler("/error/500");
if (!development) app.UseHsts();

app.UseStatusCodePagesWithReExecute("/error/{0}");
// The container health probe calls /healthz over plain HTTP inside the compose network: no redirect for it (BUG-089).
if (!development) app.UseWhen(context => !context.Request.Path.StartsWithSegments("/healthz"), branch =>
{
    branch.UseHttpsRedirection();
    // Still plain HTTP here means no HTTPS port or proxy is configured. Say so, instead of failing later with a 500 when
    // the secure-only cookies cannot be written (FIX-14).
    branch.Use(async (context, next) =>
    {
        if (context.Request.IsHttps)
        {
            await next();
            return;
        }
        app.Logger.LogWarning("Refused a plain HTTP request: set ASPNETCORE_HTTPS_PORTS, or Proxy:Enabled behind a TLS proxy.");
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync("Trang này chỉ mở qua HTTPS.", context.RequestAborted);
    });
});
app.Use(async (context, next) =>
{
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    // Lesson files may be shown inside our own lesson pages (PDF fallback viewer); every other response refuses framing.
    var lessonFile = context.Request.Path.StartsWithSegments("/uploads/lessons");
    context.Response.Headers.XFrameOptions = lessonFile ? "SAMEORIGIN" : "DENY";
    // A full policy (BUG-035): only this site, YouTube (player, thumbnails) and Google Fonts. Inline scripts and styles stay
    // allowed because the pages use them; every other origin is closed, so injected markup cannot load or send anything.
    // Uploaded files other than PDFs are also sandboxed, so an image opened directly can never run as a page (BUG-031).
    var upload = context.Request.Path.StartsWithSegments("/uploads");
    var pdf = upload && context.Request.Path.Value!.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
    context.Response.Headers.ContentSecurityPolicy = (lessonFile ? "frame-ancestors 'self'" : "frame-ancestors 'none'")
        + "; base-uri 'self'; form-action 'self'; object-src 'none'; default-src 'self'"
        + "; script-src 'self' 'unsafe-inline' https://www.youtube.com https://s.ytimg.com"
        + "; style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; font-src 'self' data: https://fonts.gstatic.com"
        + "; img-src 'self' data: blob: https://i.ytimg.com https://*.ytimg.com https://*.ggpht.com"
        + "; frame-src 'self' https://www.youtube.com https://www.youtube-nocookie.com"
        + "; connect-src 'self'; worker-src 'self' blob:; media-src 'self' blob: data:"
        + (upload && !pdf ? "; sandbox" : "");
    context.Response.OnStarting(() =>
    {
        if (context.User.Identity?.IsAuthenticated == true) context.Response.Headers.CacheControl = "no-store";
        return Task.CompletedTask;
    });
    await next();
});
// Public static files (CSS, JS, images of the site) are served before authentication, so they do not run the
// security-stamp check against SQL on every request (BUG-052). Uploads stay behind authentication below.
app.UseWhen(context => !context.Request.Path.StartsWithSegments("/uploads"), branch => branch.UseStaticFiles());
// Authentication runs before the upload files so lesson uploads (including a family's private PDFs) need a signed-in account.
app.UseAuthentication();
// Files are not endpoints, so the policies above do not reach them; each one costs a permission check in SQL (QA-24).
var uploadLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context => RateLimitPartition.GetFixedWindowLimiter(Visitor(context),
    _ => new FixedWindowRateLimiterOptions
    {
        PermitLimit = security.RateLimitPermitLimit * 60, Window = TimeSpan.FromSeconds(security.RateLimitWindowSeconds), QueueLimit = 0, AutoReplenishment = true
    }));
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/uploads") && !uploadLimiter.AttemptAcquire(context).IsAcquired)
    {
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        return;
    }
    if (context.Request.Path.StartsWithSegments("/uploads") && !await UploadAccess.AllowedAsync(context))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next();
});
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthorization();
app.MapControllers();
// Liveness and database check for the host or load balancer; it reveals nothing beyond ok / unavailable.
app.MapGet("/healthz", async (HttpContext context, CancellationToken cancellationToken) =>
{
    var db = context.RequestServices.GetRequiredService<ApplicationDbContext>();
    var ready = useInMemory || await db.Database.CanConnectAsync(cancellationToken);
    context.Response.Headers.CacheControl = "no-store";
    return ready ? Results.Text("ok") : Results.Text("unavailable", statusCode: StatusCodes.Status503ServiceUnavailable);
}).AllowAnonymous().RequireRateLimiting("heavy");

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    if (useInMemory)
    {
        app.Logger.LogWarning("Database: InMemory demo. Accounts will be lost when the app stops.");
    }
    else
    {
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync();
        app.Logger.LogInformation("Database: SQL Server={Server}, Database={Database}", connection.DataSource, connection.Database);
        await db.Database.CloseConnectionAsync();
        // Columns and tables added after the first release (family lessons, community library, lesson requests).
        await SchemaUpdater.RunAsync(scope.ServiceProvider.GetRequiredService<SafeLearnDbContext>(), app.Logger);
    }

    await DemoSeeder.SeedAsync(scope.ServiceProvider, useInMemory, app.Configuration.GetValue<bool>("Demo:SeedDemoAccounts"));
}

app.Run();

// Who a limit counts for: the account, or the address of someone not signed in.
static string Visitor(HttpContext context) =>
    context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
