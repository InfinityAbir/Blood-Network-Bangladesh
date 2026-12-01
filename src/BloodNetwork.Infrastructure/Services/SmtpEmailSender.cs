using BloodNetwork.Application.Interfaces;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace BloodNetwork.Infrastructure.Services;

/// <summary>
/// Email settings. On Render set Email__SmtpUser (the Gmail address) and Email__SmtpPassword (a Gmail
/// app password, never the account password). Host/port default to Gmail.
/// </summary>
public class EmailOptions
{
    public const string SectionName = "Email";
    public string SmtpHost { get; set; } = "smtp.gmail.com";
    public int SmtpPort { get; set; } = 587;
    public string? SmtpUser { get; set; }
    public string? SmtpPassword { get; set; }
    public string? FromAddress { get; set; }
    public string FromName { get; set; } = "Blood Network BD";
    /// <summary>Only for local test mail catchers (e.g. Mailpit) that don't speak TLS or need a login.</summary>
    public bool UseTls { get; set; } = true;
}

public class SmtpEmailSender : IEmailSender
{
    private readonly EmailOptions _options;
    private readonly ILogger<SmtpEmailSender> _logger;

    public SmtpEmailSender(IOptions<EmailOptions> options, ILogger<SmtpEmailSender> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_options.SmtpHost) &&
        (!_options.UseTls || (!string.IsNullOrWhiteSpace(_options.SmtpUser) && !string.IsNullOrWhiteSpace(_options.SmtpPassword)));

    public async Task<bool> SendAsync(string toEmail, string toName, string subject, string textBody, string htmlBody, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            _logger.LogWarning("Email is not configured (Email__SmtpUser / Email__SmtpPassword); not sending '{Subject}'", subject);
            return false;
        }

        var from = (_options.FromAddress ?? _options.SmtpUser ?? "no-reply@localhost").Trim();
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(_options.FromName, from));
        message.To.Add(new MailboxAddress(toName, toEmail));
        message.Subject = subject;
        message.Body = new BodyBuilder { TextBody = textBody, HtmlBody = htmlBody }.ToMessageBody();

        try
        {
            using var client = new SmtpClient { Timeout = 20000 };
            await client.ConnectAsync(_options.SmtpHost, _options.SmtpPort,
                _options.UseTls ? SecureSocketOptions.StartTls : SecureSocketOptions.None, cancellationToken);
            if (!string.IsNullOrWhiteSpace(_options.SmtpUser) && !string.IsNullOrWhiteSpace(_options.SmtpPassword))
            {
                // Gmail shows app passwords in groups of four; spaces aren't part of the password.
                await client.AuthenticateAsync(_options.SmtpUser.Trim(), _options.SmtpPassword.Replace(" ", ""), cancellationToken);
            }
            await client.SendAsync(message, cancellationToken);
            await client.DisconnectAsync(true, cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send email '{Subject}'", subject);
            return false;
        }
    }
}
