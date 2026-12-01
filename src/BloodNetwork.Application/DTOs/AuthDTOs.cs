using BloodNetwork.Domain.Enums;

namespace BloodNetwork.Application.DTOs;

public record RegisterRequest(
    string FirstName,
    string LastName,
    string PhoneNumber,
    string Password,
    string? Email = null,
    UserRole Role = UserRole.Requester
);

public record LoginRequest(
    string PhoneNumber,
    string Password
);

public record RefreshTokenRequest(
    string RefreshToken
);

public record AuthResponse(
    string AccessToken,
    string RefreshToken,
    UserDto User
);

public record UserDto(
    Guid Id,
    string FirstName,
    string LastName,
    string PhoneNumber,
    string? Email,
    UserRole Role,
    bool IsPhoneVerified,
    bool MustChangePassword,
    DateTime CreatedAt,
    string? PhotoUrl = null,
    bool IsEmailVerified = false
);

public record FirstLoginChangeRequest(
    string NewEmail,
    string NewPassword,
    string CurrentPassword
);

public record DeleteAccountRequest(
    string CurrentPassword
);

public record UpdateProfileRequest(
    string CurrentPassword,
    string? NewEmail = null,
    string? NewPhoneNumber = null,
    string? NewPassword = null,
    string? NewPhotoUrl = null
);

/// <summary>Register result: either signed in straight away, or waiting for the emailed code.</summary>
public record RegisterOutcome(AuthResponse? Auth, bool EmailVerificationRequired, string? MaskedEmail);

public record VerifyEmailRequest(string PhoneNumber, string Code);

public record ResendCodeRequest(string PhoneNumber);

/// <summary>Identifier is the account's phone number or email address.</summary>
public record ForgotPasswordRequest(string Identifier);

public record ResetPasswordRequest(string Identifier, string Code, string NewPassword);

/// <summary>
/// IdToken comes from Google on the device. PhoneNumber and Role are only needed the first time,
/// when a new account is created (the API answers "phone_required" until they're supplied).
/// </summary>
public record GoogleSignInRequest(string IdToken, string? PhoneNumber = null, UserRole? Role = null);
