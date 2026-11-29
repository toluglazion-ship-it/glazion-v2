using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace Glazion.Api.Email;

/// <summary>
/// Outgoing email. Sent through Resend when an API key is set (Email__ApiKey); without one, emails are only logged,
/// so development and tests never send anything. The From address must be on a domain verified in Resend.
/// </summary>
public sealed class EmailOptions
{
    public string Provider { get; set; } = "Resend";
    public string ApiKey { get; set; } = string.Empty;
    public string From { get; set; } = "Glazion <no-reply@glazion.potterybytolu.com>";
    /// <summary>Where replies go; empty for none.</summary>
    public string ReplyTo { get; set; } = string.Empty;
    /// <summary>The apps the emails link to.</summary>
    public string MainAppUrl { get; set; } = "https://glazion-main.vercel.app";
    public string CaptureAppUrl { get; set; } = "https://glazion-capture.vercel.app";
    public string AdminAppUrl { get; set; } = "https://glazion-admin.vercel.app";
    /// <summary>How long a password reset link works.</summary>
    public int PasswordResetMinutes { get; set; } = 60;
    /// <summary>Reminders about stuck work and the admins' daily summary. Off: only the emails people's actions cause.</summary>
    public bool Reminders { get; set; } = true;
    /// <summary>The hour (UTC) the admins' daily summary goes out. 7 is 8am in Lagos.</summary>
    public int DigestHourUtc { get; set; } = 7;
    /// <summary>How long a participant has to stop marking tiles done before the admins hear about the batch.</summary>
    public int DoneQuietMinutes { get; set; } = 10;
    /// <summary>Days a checked tile can wait for its photo before the participant is reminded.</summary>
    public int PhotoReminderDays { get; set; } = 3;

    public bool Enabled => !string.IsNullOrWhiteSpace(ApiKey);
}

public sealed record EmailMessage(string To, string Subject, string Html, string Text, string Tag);

public interface IEmailSender
{
    Task SendAsync(EmailMessage message, CancellationToken cancellationToken);
}

/// <summary>Resend's HTTP API (https://resend.com/docs/api-reference/emails/send-email).</summary>
public sealed class ResendEmailSender(HttpClient http, IOptions<EmailOptions> options) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        var o = options.Value;
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails")
        {
            Content = JsonContent.Create(new Dictionary<string, object?>
            {
                ["from"] = o.From,
                ["to"] = new[] { message.To },
                ["subject"] = message.Subject,
                ["html"] = message.Html,
                ["text"] = message.Text,
                ["reply_to"] = string.IsNullOrWhiteSpace(o.ReplyTo) ? null : o.ReplyTo,
                ["tags"] = new[] { new { name = "type", value = message.Tag } },
            }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", o.ApiKey);
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException($"Resend answered {(int)response.StatusCode}: {body[..Math.Min(body.Length, 300)]}");
        }
    }
}

/// <summary>No API key: write what would have been sent to the log and send nothing.</summary>
public sealed class LogEmailSender(ILogger<LogEmailSender> logger) : IEmailSender
{
    public Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        logger.LogInformation("Email not sent (no Email:ApiKey): {Tag} \"{Subject}\" to {To}", message.Tag, message.Subject, Mask(message.To));
        return Task.CompletedTask;
    }

    public static string Mask(string email) => email.IndexOf('@') is var at and > 1 ? $"{email[0]}***{email[at..]}" : "***";
}

/// <summary>
/// Emails wait here and are sent in the background, so a slow or failing email service never slows or fails the
/// request that caused them.
/// </summary>
public sealed class EmailOutbox
{
    private readonly Channel<EmailMessage> _channel = Channel.CreateBounded<EmailMessage>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest });
    public void Enqueue(EmailMessage message) => _channel.Writer.TryWrite(message);
    public ChannelReader<EmailMessage> Reader => _channel.Reader;
}

public sealed class EmailWorker(EmailOutbox outbox, IServiceScopeFactory scopes, ILogger<EmailWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var message in outbox.Reader.ReadAllAsync(stoppingToken))
            {
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    try
                    {
                        using var scope = scopes.CreateScope();
                        await scope.ServiceProvider.GetRequiredService<IEmailSender>().SendAsync(message, stoppingToken);
                        logger.LogInformation("Email sent: {Tag} to {To}", message.Tag, LogEmailSender.Mask(message.To));
                        break;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (attempt == 3) logger.LogError(ex, "Email {Tag} to {To} could not be sent", message.Tag, LogEmailSender.Mask(message.To));
                        else await Task.Delay(TimeSpan.FromSeconds(5 * attempt), stoppingToken);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }
}
