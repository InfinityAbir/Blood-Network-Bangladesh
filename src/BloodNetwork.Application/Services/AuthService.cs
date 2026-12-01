using System.Security.Cryptography;
using System.Text;
using BloodNetwork.Application.Common;
using BloodNetwork.Application.DTOs;
using BloodNetwork.Application.Interfaces;
using BloodNetwork.Domain.Entities;
using BloodNetwork.Domain.Enums;
using BloodNetwork.Domain.Interfaces;
using Microsoft.Extensions.Logging;

namespace BloodNetwork.Application.Services;

public class AuthService
{
    private readonly IRepository<User> _userRepository;
    private readonly IRepository<RefreshToken> _refreshTokenRepository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IPasswordHasher _passwordHasher;
    private readonly IJwtTokenService _jwtTokenService;
    private readonly INotificationService _notificationService;
    private readonly EmailCodeService _emailCodes;
    private readonly IGoogleTokenVerifier _google;
    private readonly ILogger<AuthService> _logger;

    public AuthService(
        IRepository<User> userRepository,
        IRepository<RefreshToken> refreshTokenRepository,
        IUnitOfWork unitOfWork,
        IPasswordHasher passwordHasher,
        IJwtTokenService jwtTokenService,
        INotificationService notificationService,
        EmailCodeService emailCodes,
        IGoogleTokenVerifier google,
        ILogger<AuthService> logger)
    {
        _emailCodes = emailCodes;
        _google = google;
        _userRepository = userRepository;
        _refreshTokenRepository = refreshTokenRepository;
        _unitOfWork = unitOfWork;
        _passwordHasher = passwordHasher;
        _jwtTokenService = jwtTokenService;
        _notificationService = notificationService;
        _logger = logger;
    }

    public async Task<Result<RegisterOutcome>> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken = default)
    {
        // Email verification is on only when this server can actually send email; otherwise every
        // new sign-up would be stuck waiting for a code that never arrives.
        var verifyEmail = _emailCodes.IsEmailEnabled;
        // Email is optional, and the web form posts it as "" rather than omitting it. An
        // empty string is not NULL, so it falls inside the unique index (filtered on
        // "Email" IS NOT NULL) and the second blank-email signup collides with the first —
        // surfacing as a raw 500 rather than any sensible message. Blank means absent.
        var email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim();

        var existingPhone = await _userRepository.AnyAsync(
            u => u.PhoneNumber == request.PhoneNumber, cancellationToken);

        if (existingPhone)
        {
            // Auto-cleanup: if account is unverified and older than 24h, delete it
            // Only an abandoned sign-up (email never confirmed, never signed in) may be replaced. This used
            // to check IsPhoneVerified, which nothing ever sets, so ANY account older than a day was
            // deleted when someone registered its phone number again.
            var staleUser = await _userRepository.FirstOrDefaultAsync(
                u => u.PhoneNumber == request.PhoneNumber && u.EmailVerificationRequired && !u.IsEmailVerified && u.LastLoginAt == null,
                cancellationToken);
            if (staleUser != null && staleUser.CreatedAt < DateTime.UtcNow.AddHours(-24))
            {
                try
                {
                    await _userRepository.DeleteAsync(staleUser);
                    await _unitOfWork.SaveChangesAsync(cancellationToken);
                    existingPhone = false;
                }
                catch (Exception ex)
                {
                    // Restrict-delete FKs (e.g. Reports referencing this user as reporter/reported)
                    // can block the delete. Cleanup is best-effort - fall through to the normal
                    // "already exists" response instead of a raw 500.
                    _logger.LogWarning(ex, "Stale-account cleanup failed for phone {Phone}", request.PhoneNumber);
                }
            }
        }

        if (existingPhone)
            return Result<RegisterOutcome>.Failure("A user with this phone number already exists");

        if (email is not null)
        {
            var existingEmail = await _userRepository.AnyAsync(
                u => u.Email == email, cancellationToken);

            if (existingEmail)
            {
                var staleEmailUser = await _userRepository.FirstOrDefaultAsync(
                    u => u.Email == email && u.EmailVerificationRequired && !u.IsEmailVerified && u.LastLoginAt == null,
                    cancellationToken);
                if (staleEmailUser != null && staleEmailUser.CreatedAt < DateTime.UtcNow.AddHours(-24))
                {
                    try
                    {
                        await _userRepository.DeleteAsync(staleEmailUser);
                        await _unitOfWork.SaveChangesAsync(cancellationToken);
                        existingEmail = false;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Stale-account cleanup failed for email {Email}", email);
                    }
                }
            }

            if (existingEmail)
                return Result<RegisterOutcome>.Failure("A user with this email already exists");
        }

        if (verifyEmail && email is null)
            return Result<RegisterOutcome>.Failure("Email is required. We'll send a code to confirm it.");

        // Only Admin is forbidden for public registration; Donor/Requester are allowed
        if (request.Role == UserRole.Admin)
        {
            return Result<RegisterOutcome>.Failure("Invalid role assignment.");
        }

        var user = new User
        {
            FirstName = request.FirstName,
            LastName = request.LastName,
            PhoneNumber = request.PhoneNumber,
            Email = email,
            PasswordHash = _passwordHasher.HashPassword(request.Password),
            Role = request.Role,
            IsActive = true,
            IsPhoneVerified = false,
            EmailVerificationRequired = verifyEmail,
            IsEmailVerified = false,
        };

        await _userRepository.AddAsync(user, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        try
        {
            await _notificationService.SendNotificationAsync(
                user.Id,
                "Welcome to Blood Network Bangladesh!",
                $"Hi {user.FirstName}, welcome to Blood Network Bangladesh! Complete your donor profile to start saving lives, or create a blood request to find donors.",
                NotificationType.System,
                null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send welcome notification for user {UserId}", user.Id);
        }

        if (verifyEmail)
        {
            var sendError = await _emailCodes.CreateAndSendAsync(user, EmailCodePurpose.VerifyEmail, cancellationToken);
            if (sendError != null)
                _logger.LogWarning("Verification email for new user {UserId} not sent: {Reason}", user.Id, sendError);
            // Even if sending failed the account exists; the app's "Resend code" retries.
            return Result<RegisterOutcome>.Success(new RegisterOutcome(null, true, EmailCodeService.MaskEmail(user.Email)));
        }

        return Result<RegisterOutcome>.Success(new RegisterOutcome(await IssueTokensAsync(user, cancellationToken), false, null));
    }

    public async Task<Result<AuthResponse>> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default)
    {
        User? user;
        try
        {
            // Use linked token with timeout to avoid hanging on DB pool exhaustion; don't fail on client cancel for lookup
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            user = await _userRepository.FirstOrDefaultAsync(
                u => u.PhoneNumber == request.PhoneNumber, cts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client disconnected before DB responded - log and return timeout message
            _logger.LogWarning("Login canceled by client for phone {Phone}", request.PhoneNumber);
            return Result<AuthResponse>.Failure("Request timed out. Please try again.");
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(ex, "DB timeout during login for phone {Phone}", request.PhoneNumber);
            return Result<AuthResponse>.Failure("Database is busy, please try again in a moment.");
        }

        if (user is null)
            return Result<AuthResponse>.Failure("Invalid phone number or password");

        if (!user.IsActive)
            return Result<AuthResponse>.Failure("Account has been deactivated. Contact support.");

        if (!_passwordHasher.VerifyPassword(request.Password, user.PasswordHash))
            return Result<AuthResponse>.Failure("Invalid phone number or password");

        if (user.EmailVerificationRequired && !user.IsEmailVerified)
        {
            // Send a fresh code (ignoring "wait a minute" if one was just sent) and tell the app to
            // show the code screen.
            await _emailCodes.CreateAndSendAsync(user, EmailCodePurpose.VerifyEmail, CancellationToken.None);
            var masked = EmailCodeService.MaskEmail(user.Email);
            return Result<AuthResponse>.Failure(
                $"Please confirm your email first. We sent a code to {masked}.",
                "email_not_verified",
                new { email = masked, phoneNumber = user.PhoneNumber });
        }

        user.LastLoginAt = DateTime.UtcNow;
        try
        {
            // Use None to avoid canceling critical LastLoginAt update if client disconnects
            await _unitOfWork.SaveChangesAsync(CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // Client canceled - still try to save without token
            await _unitOfWork.SaveChangesAsync(CancellationToken.None);
        }

        var dto = MapToDto(user);
        var accessToken = _jwtTokenService.GenerateAccessToken(user.Id, user.PhoneNumber, user.Role);
        var refreshToken = await CreateRefreshTokenAsync(user.Id, CancellationToken.None);

        return Result<AuthResponse>.Success(new AuthResponse(accessToken, refreshToken, dto));
    }

    public async Task<Result<AuthResponse>> RefreshTokenAsync(string refreshTokenValue, CancellationToken cancellationToken = default)
    {
        var tokenHash = HashToken(refreshTokenValue);
        var refreshToken = await _refreshTokenRepository.FirstOrDefaultAsync(
            t => t.Token == tokenHash, cancellationToken);

        if (refreshToken == null)
            return Result<AuthResponse>.Failure("Invalid refresh token");

        if (refreshToken.ExpiresAt < DateTime.UtcNow)
            return Result<AuthResponse>.Failure("Invalid or expired refresh token");

        // Detect refresh token reuse — if token is already revoked, it was stolen
        if (refreshToken.IsRevoked)
        {
            _logger.LogWarning("Refresh token reuse detected for user {UserId}. Revoking all tokens.", refreshToken.UserId);

            // Revoke ALL refresh tokens for this user
            var allUserTokens = (await _refreshTokenRepository.FindAsync(t => t.UserId == refreshToken.UserId && !t.IsRevoked, cancellationToken))
                .ToList();

            foreach (var token in allUserTokens)
            {
                token.IsRevoked = true;
                token.RevokedAt = DateTime.UtcNow;
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return Result<AuthResponse>.Failure("Token reuse detected. Please log in again.");
        }

        var user = await _userRepository.GetByIdAsync(refreshToken.UserId, cancellationToken);
        if (user == null || !user.IsActive)
            return Result<AuthResponse>.Failure("User not found or inactive");

        // Revoke the old refresh token
        refreshToken.IsRevoked = true;
        refreshToken.RevokedAt = DateTime.UtcNow;

        // Create a new refresh token
        var newRefreshToken = await CreateRefreshTokenAsync(user.Id, cancellationToken);
        refreshToken.ReplacedByToken = HashToken(newRefreshToken);

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        var dto = MapToDto(user);
        var accessToken = _jwtTokenService.GenerateAccessToken(user.Id, user.PhoneNumber, user.Role);

        return Result<AuthResponse>.Success(new AuthResponse(accessToken, newRefreshToken, dto));
    }

    public async Task RevokeRefreshTokenAsync(string refreshTokenValue, CancellationToken cancellationToken = default)
    {
        var tokenHash = HashToken(refreshTokenValue);
        var refreshToken = await _refreshTokenRepository.FirstOrDefaultAsync(
            t => t.Token == tokenHash, cancellationToken);

        if (refreshToken != null)
        {
            refreshToken.IsRevoked = true;
            refreshToken.RevokedAt = DateTime.UtcNow;
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<Result<UserDto>> GetCurrentUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await _userRepository.GetByIdAsync(userId, cancellationToken);

        if (user is null)
            return Result<UserDto>.Failure("User not found");

        return Result<UserDto>.Success(MapToDto(user));
    }

    public async Task<Result<UserDto>> ChangeFirstLoginCredentialsAsync(Guid userId, FirstLoginChangeRequest request, CancellationToken cancellationToken = default)
    {
        var user = await _userRepository.GetByIdAsync(userId, cancellationToken);
        if (user is null)
            return Result<UserDto>.Failure("User not found");

        if (!user.MustChangePassword)
            return Result<UserDto>.Failure("No credential change required");

        if (!_passwordHasher.VerifyPassword(request.CurrentPassword, user.PasswordHash))
            return Result<UserDto>.Failure("Current password is incorrect");

        if (string.IsNullOrWhiteSpace(request.NewEmail) || !request.NewEmail.Contains('@'))
            return Result<UserDto>.Failure("Valid email is required");

        var emailExists = await _userRepository.AnyAsync(u => u.Email == request.NewEmail && u.Id != userId, cancellationToken);
        if (emailExists)
            return Result<UserDto>.Failure("Email already in use");

        if (request.NewPassword.Length < 8 || !System.Text.RegularExpressions.Regex.IsMatch(request.NewPassword, @"^(?=.*[a-z])(?=.*[A-Z])(?=.*\d).+$"))
            return Result<UserDto>.Failure("Password must be at least 8 characters and include uppercase, lowercase and a number");

        user.Email = request.NewEmail;
        user.PasswordHash = _passwordHasher.HashPassword(request.NewPassword);
        user.MustChangePassword = false;

        // Revoke all existing refresh tokens on password change
        var existingTokens = (await _refreshTokenRepository.FindAsync(t => t.UserId == user.Id && !t.IsRevoked, cancellationToken))
            .ToList();

        foreach (var token in existingTokens)
        {
            token.IsRevoked = true;
            token.RevokedAt = DateTime.UtcNow;
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return Result<UserDto>.Success(MapToDto(user));
    }

    public async Task<Result<UserDto>> UpdateProfileAsync(Guid userId, UpdateProfileRequest request, CancellationToken cancellationToken = default)
    {
        var user = await _userRepository.GetByIdAsync(userId, cancellationToken);
        if (user is null)
            return Result<UserDto>.Failure("User not found");

        // A photo isn't a sensitive credential like email/phone/password, so changing only
        // the photo doesn't force a password re-entry — but any of those still does.
        var changingSensitiveField = !string.IsNullOrWhiteSpace(request.NewEmail)
            || !string.IsNullOrWhiteSpace(request.NewPhoneNumber)
            || !string.IsNullOrWhiteSpace(request.NewPassword);

        if (changingSensitiveField && !_passwordHasher.VerifyPassword(request.CurrentPassword, user.PasswordHash))
            return Result<UserDto>.Failure("Current password is incorrect");

        bool hasChange = false;

        if (request.NewPhotoUrl != null)
        {
            // Profile pictures are uploaded (PUT /api/photos/me). Accepting an arbitrary link here
            // let users point their avatar at any server, which then learns the IP address of
            // everyone who views that profile. This field may now only clear the photo.
            if (request.NewPhotoUrl.Trim().Length != 0)
                return Result<UserDto>.Failure("Please upload a photo instead of using a link.");

            user.PhotoUrl = null;
            hasChange = true;
        }

        if (!string.IsNullOrWhiteSpace(request.NewEmail) && request.NewEmail != user.Email)
        {
            if (!request.NewEmail.Contains('@'))
                return Result<UserDto>.Failure("Valid email is required");
            var emailExists = await _userRepository.AnyAsync(u => u.Email == request.NewEmail && u.Id != userId, cancellationToken);
            if (emailExists)
                return Result<UserDto>.Failure("Email already in use");
            user.Email = request.NewEmail;
            hasChange = true;
        }

        if (!string.IsNullOrWhiteSpace(request.NewPhoneNumber) && request.NewPhoneNumber != user.PhoneNumber)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(request.NewPhoneNumber, @"^01[3-9]\d{8}$"))
                return Result<UserDto>.Failure("Invalid Bangladeshi phone number format (e.g., 01712345678)");
            var phoneExists = await _userRepository.AnyAsync(u => u.PhoneNumber == request.NewPhoneNumber && u.Id != userId, cancellationToken);
            if (phoneExists)
                return Result<UserDto>.Failure("Phone number already in use");
            user.PhoneNumber = request.NewPhoneNumber;
            hasChange = true;
        }

        if (!string.IsNullOrWhiteSpace(request.NewPassword))
        {
            if (request.NewPassword.Length < 8 || !System.Text.RegularExpressions.Regex.IsMatch(request.NewPassword, @"^(?=.*[a-z])(?=.*[A-Z])(?=.*\d).+$"))
                return Result<UserDto>.Failure("Password must be at least 8 characters and include uppercase, lowercase and a number");
            user.PasswordHash = _passwordHasher.HashPassword(request.NewPassword);
            user.MustChangePassword = false;
            hasChange = true;

            var existingTokens = (await _refreshTokenRepository.FindAsync(t => t.UserId == user.Id && !t.IsRevoked, cancellationToken)).ToList();
            foreach (var token in existingTokens)
            {
                token.IsRevoked = true;
                token.RevokedAt = DateTime.UtcNow;
            }
        }

        if (!hasChange)
            return Result<UserDto>.Failure("No changes provided");

        user.UpdatedAt = DateTime.UtcNow;
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return Result<UserDto>.Success(MapToDto(user));
    }

    private async Task<string> CreateRefreshTokenAsync(Guid userId, CancellationToken cancellationToken)
    {
        var tokenValue = _jwtTokenService.GenerateRefreshToken();
        var refreshToken = new RefreshToken
        {
            UserId = userId,
            Token = HashToken(tokenValue),
            // Honour the configured lifetime instead of a hardcoded 7 days — the setting
            // existed but nothing read it, so changing it in config had no effect.
            ExpiresAt = DateTime.UtcNow.AddDays(_jwtTokenService.RefreshTokenExpirationDays),
            IsRevoked = false
        };

        await _refreshTokenRepository.AddAsync(refreshToken, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        // Only the raw value is ever returned to the client - the database only ever sees its hash.
        return tokenValue;
    }

    // Refresh tokens are high-entropy opaque values (64 random bytes), so hashing here is
    // purely defense-in-depth against a database dump/backup leak, not brute-force protection.
    // ---------------------------------------------------------------- email codes, reset, Google

    public async Task<Result<AuthResponse>> VerifyEmailAsync(VerifyEmailRequest request, CancellationToken ct = default)
    {
        var user = await _userRepository.FirstOrDefaultAsync(u => u.PhoneNumber == request.PhoneNumber, ct);
        if (user is null) return Result<AuthResponse>.Failure("Account not found");
        if (!user.IsActive) return Result<AuthResponse>.Failure("Account has been deactivated. Contact support.");
        if (user.IsEmailVerified) return Result<AuthResponse>.Success(await IssueTokensAsync(user, ct));

        var check = await _emailCodes.CheckAndConsumeAsync(user, EmailCodePurpose.VerifyEmail, request.Code, ct);
        if (check != EmailCodeCheck.Valid) return Result<AuthResponse>.Failure(EmailCodeService.Describe(check));

        user.IsEmailVerified = true;
        user.UpdatedAt = DateTime.UtcNow;
        await _unitOfWork.SaveChangesAsync(ct);
        return Result<AuthResponse>.Success(await IssueTokensAsync(user, ct));
    }

    public async Task<Result<string>> ResendVerificationAsync(ResendCodeRequest request, CancellationToken ct = default)
    {
        var user = await _userRepository.FirstOrDefaultAsync(u => u.PhoneNumber == request.PhoneNumber, ct);
        if (user is null || user.IsEmailVerified || !user.EmailVerificationRequired)
            return Result<string>.Failure("Nothing to verify for this account");
        var error = await _emailCodes.CreateAndSendAsync(user, EmailCodePurpose.VerifyEmail, ct);
        return error == null
            ? Result<string>.Success(EmailCodeService.MaskEmail(user.Email))
            : Result<string>.Failure(error);
    }

    public async Task<Result<string>> ForgotPasswordAsync(ForgotPasswordRequest request, CancellationToken ct = default)
    {
        if (!_emailCodes.IsEmailEnabled)
            return Result<string>.Failure("Password reset by email isn't available yet. Please contact support.");
        var user = await FindByIdentifierAsync(request.Identifier, ct);
        if (user is null) return Result<string>.Failure("No account found with that phone number or email.");
        if (!user.IsActive) return Result<string>.Failure("Account has been deactivated. Contact support.");
        if (string.IsNullOrWhiteSpace(user.Email))
            return Result<string>.Failure("This account has no email address, so we can't send a reset code. Please contact support.", "no_email");

        var error = await _emailCodes.CreateAndSendAsync(user, EmailCodePurpose.ResetPassword, ct);
        return error == null
            ? Result<string>.Success(EmailCodeService.MaskEmail(user.Email))
            : Result<string>.Failure(error);
    }

    public async Task<Result<string>> ResetPasswordAsync(ResetPasswordRequest request, CancellationToken ct = default)
    {
        var user = await FindByIdentifierAsync(request.Identifier, ct);
        if (user is null) return Result<string>.Failure("No account found with that phone number or email.");

        if (request.NewPassword.Length < 8 || !System.Text.RegularExpressions.Regex.IsMatch(request.NewPassword, @"^(?=.*[a-z])(?=.*[A-Z])(?=.*\d).+$"))
            return Result<string>.Failure("Password must be at least 8 characters and include uppercase, lowercase and a number");

        var check = await _emailCodes.CheckAndConsumeAsync(user, EmailCodePurpose.ResetPassword, request.Code, ct);
        if (check != EmailCodeCheck.Valid) return Result<string>.Failure(EmailCodeService.Describe(check));

        user.PasswordHash = _passwordHasher.HashPassword(request.NewPassword);
        user.MustChangePassword = false;
        user.IsEmailVerified = true; // they just proved they read that inbox
        user.UpdatedAt = DateTime.UtcNow;
        foreach (var token in (await _refreshTokenRepository.FindAsync(t => t.UserId == user.Id && !t.IsRevoked, ct)).ToList())
        {
            token.IsRevoked = true;
            token.RevokedAt = DateTime.UtcNow;
        }
        await _unitOfWork.SaveChangesAsync(ct);
        return Result<string>.Success("Password updated. You can sign in now.");
    }

    public async Task<Result<AuthResponse>> GoogleSignInAsync(GoogleSignInRequest request, CancellationToken ct = default)
    {
        if (!_google.IsConfigured) return Result<AuthResponse>.Failure("Google sign-in isn't available yet.");
        var identity = await _google.VerifyAsync(request.IdToken, ct);
        if (identity is null) return Result<AuthResponse>.Failure("Google sign-in failed. Please try again.");
        if (!identity.EmailVerified) return Result<AuthResponse>.Failure("Your Google account's email isn't verified.");

        var email = identity.Email.Trim().ToLowerInvariant();
        var user = await _userRepository.FirstOrDefaultAsync(u => u.GoogleSubject == identity.Subject, ct)
                   ?? await _userRepository.FirstOrDefaultAsync(u => u.Email != null && u.Email.ToLower() == email, ct);

        if (user != null)
        {
            if (!user.IsActive) return Result<AuthResponse>.Failure("Account has been deactivated. Contact support.");
            // Same verified Google address as an existing account: link it.
            user.GoogleSubject ??= identity.Subject;
            user.IsEmailVerified = true;
            user.LastLoginAt = DateTime.UtcNow;
            await _unitOfWork.SaveChangesAsync(CancellationToken.None);
            return Result<AuthResponse>.Success(await IssueTokensAsync(user, CancellationToken.None));
        }

        // New account: donors are reached by phone, so a phone number is required once.
        var firstName = string.IsNullOrWhiteSpace(identity.GivenName) ? email.Split('@')[0] : identity.GivenName.Trim();
        var lastName = identity.FamilyName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(request.PhoneNumber))
        {
            return Result<AuthResponse>.Failure("Add your phone number to finish creating your account.", "phone_required",
                new { email, firstName, lastName });
        }
        var phone = request.PhoneNumber.Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(phone, @"^01[3-9]\d{8}$"))
            return Result<AuthResponse>.Failure("Invalid Bangladeshi phone number format (e.g., 01712345678)");
        if (await _userRepository.AnyAsync(u => u.PhoneNumber == phone, ct))
            return Result<AuthResponse>.Failure("This phone number already has an account. Sign in with your phone and password instead.");
        var role = request.Role == UserRole.Donor ? UserRole.Donor : UserRole.Requester;

        var newUser = new User
        {
            FirstName = firstName.Length > 100 ? firstName[..100] : firstName,
            LastName = string.IsNullOrWhiteSpace(lastName) ? "-" : (lastName.Length > 100 ? lastName[..100] : lastName),
            PhoneNumber = phone,
            Email = email,
            GoogleSubject = identity.Subject,
            IsEmailVerified = true,
            // No password: this account signs in with Google (or sets one via "Forgot password").
            PasswordHash = _passwordHasher.HashPassword(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))),
            Role = role,
            IsActive = true,
            LastLoginAt = DateTime.UtcNow,
        };
        await _userRepository.AddAsync(newUser, ct);
        await _unitOfWork.SaveChangesAsync(ct);
        try
        {
            await _notificationService.SendNotificationAsync(newUser.Id, "Welcome to Blood Network Bangladesh!",
                $"Hi {newUser.FirstName}, welcome to Blood Network Bangladesh! Complete your donor profile to start saving lives, or create a blood request to find donors.",
                NotificationType.System, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send welcome notification for user {UserId}", newUser.Id);
        }
        return Result<AuthResponse>.Success(await IssueTokensAsync(newUser, ct));
    }

    private async Task<User?> FindByIdentifierAsync(string identifier, CancellationToken ct)
    {
        var value = (identifier ?? string.Empty).Trim();
        if (value.Length == 0) return null;
        if (value.Contains('@'))
        {
            var lower = value.ToLowerInvariant();
            return await _userRepository.FirstOrDefaultAsync(u => u.Email != null && u.Email.ToLower() == lower, ct);
        }
        return await _userRepository.FirstOrDefaultAsync(u => u.PhoneNumber == value, ct);
    }

    private async Task<AuthResponse> IssueTokensAsync(User user, CancellationToken ct)
    {
        var accessToken = _jwtTokenService.GenerateAccessToken(user.Id, user.PhoneNumber, user.Role);
        var refreshToken = await CreateRefreshTokenAsync(user.Id, ct);
        return new AuthResponse(accessToken, refreshToken, MapToDto(user));
    }

    private static string HashToken(string token) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static UserDto MapToDto(User user)
    {
        return new UserDto(
            user.Id,
            user.FirstName,
            user.LastName,
            user.PhoneNumber,
            user.Email,
            user.Role,
            user.IsPhoneVerified,
            user.MustChangePassword,
            user.CreatedAt,
            user.PhotoUrl,
            user.IsEmailVerified
        );
    }
}
