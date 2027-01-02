using System.Net;
using System.Net.Mail;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace SafeLearnKids.Web.Services;

// SMTP latency must not reveal whether an email address has an account.
public sealed class AccountEmailQueue(
    IOptions<AccountEmailOptions> options,
    IWebHostEnvironment environment,
    ILogger<AccountEmailQueue> logger) : BackgroundService
{
    // Account emails (verify, reset) have their own lane and always go first: a batch of weekly reports can neither
    // push them out of a full queue nor make them wait behind it (BUG-024).
    private readonly Channel<(string Recipient, string Subject, string Body)> requests =
        Channel.CreateBounded<(string, string, string)>(new BoundedChannelOptions(200)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.Wait
        });
    private readonly Channel<(string Recipient, string Subject, string Body, Func<Task> Sent)> bulk =
        Channel.CreateBounded<(string, string, string, Func<Task>)>(new BoundedChannelOptions(BulkCapacity)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.Wait
        });

    public const int BulkCapacity = 1000;
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(60);

    public void Enqueue(string recipient, string subject, string body)
    {
        if (!requests.Writer.TryWrite((recipient, subject, body)))
            logger.LogError("Account email queue is full. Retry delivery through the account recovery forms.");
    }

    // Reports and other notices. False when the lane is full: the caller keeps the email as not sent and tries later.
    // "sent" runs only after the mail service accepted the message (QA-29).
    public bool TryEnqueueBulk(string recipient, string subject, string body, Func<Task> sent) => bulk.Writer.TryWrite((recipient, subject, body, sent));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (requests.Reader.TryRead(out var urgent))
                {
                    await SendAsync(urgent.Recipient, urgent.Subject, urgent.Body, stoppingToken);
                    continue;
                }
                if (bulk.Reader.TryRead(out var notice))
                {
                    if (!await SendAsync(notice.Recipient, notice.Subject, notice.Body, stoppingToken)) continue;
                    try
                    {
                        await notice.Sent();
                    }
                    catch (Exception error)
                    {
                        // The message is out; only its record is missing. Later emails must still go.
                        logger.LogWarning("An email was sent but could not be recorded: {Type}", error.GetType().Name);
                    }
                    continue;
                }
                await Task.WhenAny(requests.Reader.WaitToReadAsync(stoppingToken).AsTask(), bulk.Reader.WaitToReadAsync(stoppingToken).AsTask());
                stoppingToken.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task<bool> SendAsync(string recipient, string subject, string body, CancellationToken stoppingToken)
    {
        // A server that never answers must not hold up every later email.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(SendTimeout);
        var cancellationToken = timeout.Token;
        try
        {
            var settings = options.Value;
            using var client = new SmtpClient { UseDefaultCredentials = false };
            if (settings.DeliveryMethod == "Pickup" && environment.IsDevelopment())
            {
                var directory = Path.GetFullPath(settings.PickupDirectory ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SafeLearnKids", "Mail"));
                // Tokens must never be saved in the repository or a web-served directory.
                var relative = Path.GetRelativePath(environment.ContentRootPath, directory);
                if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar))
                    throw new InvalidOperationException("Email pickup directory must be outside the application repository.");
                if (environment.WebRootPath is { } webRoot)
                {
                    var webRelative = Path.GetRelativePath(webRoot, directory);
                    if (!Path.IsPathRooted(webRelative) && webRelative != ".." && !webRelative.StartsWith(".." + Path.DirectorySeparatorChar))
                        throw new InvalidOperationException("Email pickup directory must be outside the web root.");
                }
                Directory.CreateDirectory(directory);
                client.DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory;
                client.PickupDirectoryLocation = directory;
            }
            else
            {
                client.Host = settings.Host;
                client.Port = settings.Port;
                client.EnableSsl = true; // Require STARTTLS for network SMTP, including development.
                if (!string.IsNullOrWhiteSpace(settings.UserName))
                    client.Credentials = new NetworkCredential(settings.UserName, settings.Password);
            }

            using var message = new MailMessage(settings.FromAddress, recipient, subject, body)
            {
                BodyEncoding = Encoding.UTF8, SubjectEncoding = Encoding.UTF8, IsBodyHtml = false
            };
            await client.SendMailAsync(message, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError("Account email delivery timed out. Check the private email provider configuration.");
        }
        catch (Exception exception) when (exception is SmtpException or IOException or UnauthorizedAccessException or InvalidOperationException
                                             or FormatException or ArgumentException or NotSupportedException)
        {
            // SMTP exceptions may contain recipient addresses or URLs. Do not log their details.
            logger.LogError("Account email delivery failed. Check the private email provider configuration.");
        }
        return false;
    }
}
