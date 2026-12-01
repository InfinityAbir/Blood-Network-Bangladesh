namespace BloodNetwork.Application.Interfaces;

public record GoogleIdentity(string Subject, string Email, bool EmailVerified, string? GivenName, string? FamilyName, string? PictureUrl);

public interface IGoogleTokenVerifier
{
    /// <summary>False when no Google client ID is configured on this server.</summary>
    bool IsConfigured { get; }

    /// <summary>Validates a Google ID token (signature, expiry, audience). Null when invalid.</summary>
    Task<GoogleIdentity?> VerifyAsync(string idToken, CancellationToken cancellationToken = default);
}
