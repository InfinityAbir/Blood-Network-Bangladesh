using System.Net;
using System.Security.Cryptography;
using System.Text;
using BloodNetwork.Application.Interfaces;
using BloodNetwork.Domain.Entities;
using BloodNetwork.Domain.Interfaces;
using Microsoft.Extensions.Logging;

namespace BloodNetwork.Application.Services;

public enum EmailCodeCheck { Valid, Invalid, Expired, TooManyAttempts }

/// <summary>
/// Creates, emails and checks 6-digit codes for email verification and password reset.
/// Codes are stored hashed, expire after 15 minutes, allow 5 wrong tries, and can be re-sent at most
/// once a minute and 5 times an hour per user and purpose.
/// </summary>
public class EmailCodeService
{
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ResendCooldown = TimeSpan.FromSeconds(60);
    private const int MaxSendsPerHour = 5;
    private const int MaxFailedAttempts = 5;

    private readonly IRepository<EmailCode> _codes;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IEmailSender _emailSender;
    private readonly ILogger<EmailCodeService> _logger;

    public EmailCodeService(IRepository<EmailCode> codes, IUnitOfWork unitOfWork, IEmailSender emailSender, ILogger<EmailCodeService> logger)
    {
        _codes = codes;
        _unitOfWork = unitOfWork;
        _emailSender = emailSender;
        _logger = logger;
    }

    public bool IsEmailEnabled => _emailSender.IsConfigured;

    /// <summary>Returns null on success, or a user-facing reason it wasn't sent.</summary>
    public async Task<string?> CreateAndSendAsync(User user, EmailCodePurpose purpose, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(user.Email)) return "This account has no email address.";

        var now = DateTime.UtcNow;
        var recent = (await _codes.FindAsync(c => c.UserId == user.Id && c.Purpose == purpose && c.CreatedAt > now.AddHours(-1), ct)).ToList();
        if (recent.Any(c => c.CreatedAt > now - ResendCooldown))
            return "Please wait a minute before asking for another code.";
        if (recent.Count >= MaxSendsPerHour)
            return "Too many codes requested. Please try again in an hour.";

        // Only the newest code is valid.
        foreach (var old in recent.Where(c => c.ConsumedAt == null)) old.ConsumedAt = now;

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        await _codes.AddAsync(new EmailCode
        {
            UserId = user.Id,
            Purpose = purpose,
            CodeHash = Hash(user.Id, code),
            ExpiresAt = now + CodeLifetime,
        }, ct);
        await _unitOfWork.SaveChangesAsync(ct);

        var (subject, intro) = purpose == EmailCodePurpose.VerifyEmail
            ? ("Your Blood Network BD verification code", "Use this code to confirm your email address and finish creating your account.")
            : ("Reset your Blood Network BD password", "Use this code to set a new password. If you didn't ask for this, you can ignore this email; your password stays the same.");

        var sent = await _emailSender.SendAsync(user.Email!, $"{user.FirstName} {user.LastName}".Trim(), subject,
            BuildText(user.FirstName, intro, code), BuildHtml(user.FirstName, intro, code), ct);
        return sent ? null : "We couldn't send the email right now. Please try again in a few minutes.";
    }

    public async Task<EmailCodeCheck> CheckAndConsumeAsync(User user, EmailCodePurpose purpose, string code, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var latest = (await _codes.FindAsync(c => c.UserId == user.Id && c.Purpose == purpose && c.ConsumedAt == null, ct))
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefault();
        if (latest == null) return EmailCodeCheck.Invalid;
        if (latest.ExpiresAt < now) return EmailCodeCheck.Expired;
        if (latest.FailedAttempts >= MaxFailedAttempts) return EmailCodeCheck.TooManyAttempts;

        var given = (code ?? string.Empty).Trim();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Hash(user.Id, given)), Encoding.UTF8.GetBytes(latest.CodeHash)))
        {
            latest.FailedAttempts += 1;
            await _unitOfWork.SaveChangesAsync(ct);
            return latest.FailedAttempts >= MaxFailedAttempts ? EmailCodeCheck.TooManyAttempts : EmailCodeCheck.Invalid;
        }

        latest.ConsumedAt = now;
        await _unitOfWork.SaveChangesAsync(ct);
        return EmailCodeCheck.Valid;
    }

    public static string Describe(EmailCodeCheck check) => check switch
    {
        EmailCodeCheck.Expired => "This code has expired. Ask for a new one.",
        EmailCodeCheck.TooManyAttempts => "Too many wrong tries. Ask for a new code.",
        _ => "That code isn't right. Check the email and try again.",
    };

    /// <summary>"telmed@gmail.com" -> "te***@gmail.com", so responses don't echo full addresses.</summary>
    public static string MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@')) return string.Empty;
        var at = email.IndexOf('@');
        var name = email[..at];
        var visible = name.Length <= 2 ? name[..1] : name[..2];
        return visible + "***" + email[at..];
    }

    private static string Hash(Guid userId, string code) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(userId.ToString("N") + ":" + code)));

    private static string BuildText(string firstName, string intro, string code) =>
        $"Hi {firstName},\n\n{intro}\n\nYour code: {code}\n\nIt expires in 15 minutes. Never share this code with anyone; Blood Network BD will never ask you for it.\n\n— Blood Network BD";

    private static string BuildHtml(string firstName, string intro, string code)
    {
        var name = WebUtility.HtmlEncode(firstName);
        var text = WebUtility.HtmlEncode(intro);
        return $@"<!doctype html>
<html><body style=""margin:0;padding:0;background:#fdf6f6;font-family:Segoe UI,Roboto,Arial,sans-serif;color:#37474f"">
<table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" style=""background:#fdf6f6;padding:24px 0"">
<tr><td align=""center"">
<table role=""presentation"" width=""480"" cellpadding=""0"" cellspacing=""0"" style=""max-width:480px;width:100%;background:#ffffff;border-radius:16px;overflow:hidden;box-shadow:0 2px 8px rgba(0,0,0,.06)"">
<tr><td style=""background:#c62828;padding:20px 28px;color:#ffffff;font-size:20px;font-weight:700"">&#129656; Blood Network BD</td></tr>
<tr><td style=""padding:28px"">
<p style=""margin:0 0 12px;font-size:16px"">Hi {name},</p>
<p style=""margin:0 0 24px;font-size:15px;line-height:1.5"">{text}</p>
<div style=""text-align:center;margin:0 0 24px"">
<span style=""display:inline-block;font-size:34px;letter-spacing:10px;font-weight:700;color:#c62828;background:#fbe4e1;border-radius:12px;padding:14px 22px"">{code}</span>
</div>
<p style=""margin:0;font-size:13px;color:#5b4a48;line-height:1.5"">This code expires in 15 minutes. Never share it with anyone &mdash; Blood Network BD will never ask you for it.</p>
</td></tr>
<tr><td style=""padding:16px 28px;background:#f6e8e7;font-size:12px;color:#5b4a48"">Connecting willing donors with people who need blood, fast.</td></tr>
</table></td></tr></table></body></html>";
    }
}
