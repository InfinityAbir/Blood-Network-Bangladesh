using System.Text.Json.Serialization;
using BloodNetwork.Domain.Common;
using BloodNetwork.Domain.Enums;

namespace BloodNetwork.Domain.Entities;

public class User : BaseEntity
{
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string PhoneNumber { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? PhotoUrl { get; set; }

    [JsonIgnore]
    public string PasswordHash { get; set; } = string.Empty;

    public UserRole Role { get; set; } = UserRole.Requester;
    public bool IsActive { get; set; } = true;
    public bool IsPhoneVerified { get; set; }
    public bool IsEmailVerified { get; set; }
    /// <summary>
    /// True for accounts created after email verification was introduced: they can't sign in until
    /// the emailed code is confirmed. Older accounts stay false so they are never locked out.
    /// </summary>
    public bool EmailVerificationRequired { get; set; }
    /// <summary>Google account id ("sub" claim) for users who signed in with Google.</summary>
    public string? GoogleSubject { get; set; }
    public bool MustChangePassword { get; set; }
    public DateTime? LastLoginAt { get; set; }

    public DonorProfile? DonorProfile { get; set; }
    public ICollection<BloodRequest> BloodRequests { get; set; } = new List<BloodRequest>();
    public ICollection<BloodRequestMatch> DonorMatches { get; set; } = new List<BloodRequestMatch>();
    public ICollection<DonationRecord> DonationRecords { get; set; } = new List<DonationRecord>();
    public ICollection<Notification> Notifications { get; set; } = new List<Notification>();
    public ICollection<RefreshToken> RefreshTokens { get; set; } = new List<RefreshToken>();
}
