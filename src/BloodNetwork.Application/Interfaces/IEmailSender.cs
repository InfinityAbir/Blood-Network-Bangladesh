namespace BloodNetwork.Application.Interfaces;

public interface IEmailSender
{
    /// <summary>False when email isn't configured on this server (no SMTP credentials).</summary>
    bool IsConfigured { get; }

    /// <summary>Sends a plain-text + HTML email. Returns false (and logs) on failure instead of throwing.</summary>
    Task<bool> SendAsync(string toEmail, string toName, string subject, string textBody, string htmlBody, CancellationToken cancellationToken = default);
}
