using BloodNetwork.Domain.Common;

namespace BloodNetwork.Domain.Entities;

/// <summary>
/// A short-lived numeric code emailed to a user, used to confirm their email address or to reset
/// a forgotten password. Only a hash of the code is stored.
/// </summary>
public class EmailCode : BaseEntity
{
    public Guid UserId { get; set; }
    public EmailCodePurpose Purpose { get; set; }
    public string CodeHash { get; set; } = string.Empty;
    public DateTime ExpiresAt { get; set; }
    public int FailedAttempts { get; set; }
    public DateTime? ConsumedAt { get; set; }

    public User User { get; set; } = null!;
}

public enum EmailCodePurpose
{
    VerifyEmail,
    ResetPassword,
}
