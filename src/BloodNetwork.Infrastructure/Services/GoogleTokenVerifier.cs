using BloodNetwork.Application.Interfaces;
using Google.Apis.Auth;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BloodNetwork.Infrastructure.Services;

/// <summary>
/// Google sign-in settings. Google__ClientIds is a comma-separated list of OAuth client IDs whose ID
/// tokens are accepted (the "Web application" client ID the Android app requests tokens for).
/// </summary>
public class GoogleAuthOptions
{
    public const string SectionName = "Google";
    public string? ClientIds { get; set; }

    public IReadOnlyList<string> ClientIdList =>
        (ClientIds ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public class GoogleTokenVerifier : IGoogleTokenVerifier
{
    private readonly GoogleAuthOptions _options;
    private readonly ILogger<GoogleTokenVerifier> _logger;

    public GoogleTokenVerifier(IOptions<GoogleAuthOptions> options, ILogger<GoogleTokenVerifier> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public bool IsConfigured => _options.ClientIdList.Count > 0;

    public async Task<GoogleIdentity?> VerifyAsync(string idToken, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(idToken)) return null;
        try
        {
            var payload = await GoogleJsonWebSignature.ValidateAsync(idToken, new GoogleJsonWebSignature.ValidationSettings
            {
                Audience = _options.ClientIdList,
            });
            if (string.IsNullOrWhiteSpace(payload.Subject) || string.IsNullOrWhiteSpace(payload.Email)) return null;
            return new GoogleIdentity(payload.Subject, payload.Email, payload.EmailVerified, payload.GivenName, payload.FamilyName, payload.Picture);
        }
        catch (InvalidJwtException ex)
        {
            _logger.LogWarning(ex, "Rejected Google ID token");
            return null;
        }
    }
}
