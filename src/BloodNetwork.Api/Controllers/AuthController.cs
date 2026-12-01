using BloodNetwork.Application.DTOs;
using BloodNetwork.Application.Interfaces;
using BloodNetwork.Application.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace BloodNetwork.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private readonly AuthService _authService;
    private readonly IAccountDeletionService _accountDeletionService;

    public AuthController(AuthService authService, IAccountDeletionService accountDeletionService)
    {
        _authService = authService;
        _accountDeletionService = accountDeletionService;
    }

    [HttpPost("register")]
    [EnableRateLimiting("auth")]
    [ProducesResponseType(typeof(AuthResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(object), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Register([FromBody] RegisterRequest request, CancellationToken cancellationToken)
    {
        var result = await _authService.RegisterAsync(request, cancellationToken);

        if (!result.IsSuccess)
            return BadRequest(new { success = false, message = result.Error });

        var outcome = result.Value!;
        if (outcome.Auth != null)
            return CreatedAtAction(nameof(GetCurrentUser), new { }, outcome.Auth);

        // Account created but not signed in yet: the client shows the "enter the emailed code" screen.
        return StatusCode(StatusCodes.Status201Created, new
        {
            success = true,
            emailVerificationRequired = true,
            email = outcome.MaskedEmail,
            message = $"We sent a 6-digit code to {outcome.MaskedEmail}. Enter it to finish creating your account.",
        });
    }

    [HttpPost("login")]
    [EnableRateLimiting("auth")]
    [ProducesResponseType(typeof(AuthResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(object), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken cancellationToken)
    {
        var result = await _authService.LoginAsync(request, cancellationToken);

        if (result.IsSuccess)
            return Ok(result.Value);

        if (result.ErrorCode == "email_not_verified")
            return StatusCode(StatusCodes.Status403Forbidden, new { success = false, code = result.ErrorCode, message = result.Error, data = result.ErrorData });

        return Unauthorized(new { success = false, message = result.Error });
    }

    [HttpPost("verify-email")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> VerifyEmail([FromBody] VerifyEmailRequest request, CancellationToken cancellationToken)
    {
        var result = await _authService.VerifyEmailAsync(request, cancellationToken);
        return result.IsSuccess ? Ok(result.Value) : BadRequest(new { success = false, message = result.Error });
    }

    [HttpPost("resend-verification")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> ResendVerification([FromBody] ResendCodeRequest request, CancellationToken cancellationToken)
    {
        var result = await _authService.ResendVerificationAsync(request, cancellationToken);
        return result.IsSuccess
            ? Ok(new { success = true, email = result.Value, message = $"We sent a new code to {result.Value}." })
            : BadRequest(new { success = false, message = result.Error });
    }

    [HttpPost("forgot-password")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordRequest request, CancellationToken cancellationToken)
    {
        var result = await _authService.ForgotPasswordAsync(request, cancellationToken);
        return result.IsSuccess
            ? Ok(new { success = true, email = result.Value, message = $"We sent a reset code to {result.Value}." })
            : BadRequest(new { success = false, code = result.ErrorCode, message = result.Error });
    }

    [HttpPost("reset-password")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordRequest request, CancellationToken cancellationToken)
    {
        var result = await _authService.ResetPasswordAsync(request, cancellationToken);
        return result.IsSuccess
            ? Ok(new { success = true, message = result.Value })
            : BadRequest(new { success = false, message = result.Error });
    }

    [HttpPost("google")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> GoogleSignIn([FromBody] GoogleSignInRequest request, CancellationToken cancellationToken)
    {
        var result = await _authService.GoogleSignInAsync(request, cancellationToken);
        if (result.IsSuccess) return Ok(result.Value);
        if (result.ErrorCode == "phone_required")
            return Conflict(new { success = false, code = result.ErrorCode, message = result.Error, data = result.ErrorData });
        return BadRequest(new { success = false, message = result.Error });
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [ProducesResponseType(typeof(AuthResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(object), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> RefreshToken([FromBody] RefreshTokenRequest request, CancellationToken cancellationToken)
    {
        var result = await _authService.RefreshTokenAsync(request.RefreshToken, cancellationToken);

        if (result.IsSuccess)
            return Ok(result.Value);

        return Unauthorized(new { success = false, message = result.Error });
    }

    [HttpPost("logout")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> Logout([FromBody] RefreshTokenRequest request, CancellationToken cancellationToken)
    {
        await _authService.RevokeRefreshTokenAsync(request.RefreshToken, cancellationToken);
        return Ok(new { success = true });
    }

    [HttpPost("first-login-change")]
    [Authorize]
    [ProducesResponseType(typeof(UserDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(object), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> FirstLoginChange([FromBody] FirstLoginChangeRequest request, CancellationToken cancellationToken)
    {
        var userIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)
            ?? User.FindFirst("sub");
        if (userIdClaim is null || !Guid.TryParse(userIdClaim.Value, out var userId))
            return Unauthorized(new { success = false, message = "Invalid token" });

        var result = await _authService.ChangeFirstLoginCredentialsAsync(userId, request, cancellationToken);
        if (result.IsSuccess)
            return Ok(result.Value);
        return BadRequest(new { success = false, message = result.Error });
    }

    [HttpPut("profile")]
    [Authorize]
    [ProducesResponseType(typeof(UserDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(object), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UpdateProfile([FromBody] UpdateProfileRequest request, CancellationToken cancellationToken)
    {
        var userIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)
            ?? User.FindFirst("sub");
        if (userIdClaim is null || !Guid.TryParse(userIdClaim.Value, out var userId))
            return Unauthorized(new { success = false, message = "Invalid token" });

        var result = await _authService.UpdateProfileAsync(userId, request, cancellationToken);
        if (result.IsSuccess)
            return Ok(result.Value);
        return BadRequest(new { success = false, message = result.Error });
    }

    /// <summary>
    /// Permanently deletes the caller's account and personal data (Google Play account-deletion
    /// requirement). Requires the current password. A wrong password is a 400, not a 401: the
    /// mobile client treats 401 as "session expired" and would sign the user out instead of
    /// letting them retry.
    /// </summary>
    [HttpPost("delete-account")]
    [Authorize]
    [EnableRateLimiting("auth")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(object), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(object), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> DeleteAccount([FromBody] DeleteAccountRequest request, CancellationToken cancellationToken)
    {
        var userIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)
            ?? User.FindFirst("sub");
        if (userIdClaim is null || !Guid.TryParse(userIdClaim.Value, out var userId))
            return Unauthorized(new { success = false, message = "Invalid token" });

        var result = await _accountDeletionService.DeleteAccountAsync(userId, request.CurrentPassword, cancellationToken);
        return result.Outcome switch
        {
            AccountDeletionOutcome.Deleted => Ok(new { success = true }),
            AccountDeletionOutcome.InvalidPassword => BadRequest(new { success = false, message = result.Message }),
            AccountDeletionOutcome.NotAllowed => StatusCode(StatusCodes.Status403Forbidden, new { success = false, message = result.Message }),
            // The token is valid but the user is gone: treat as an expired session.
            _ => Unauthorized(new { success = false, message = "Account not found." }),
        };
    }

    [HttpGet("me")]
    [Authorize]
    [ProducesResponseType(typeof(UserDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(object), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetCurrentUser(CancellationToken cancellationToken)
    {
        var userIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)
            ?? User.FindFirst("sub");

        if (userIdClaim is null || !Guid.TryParse(userIdClaim.Value, out var userId))
            return Unauthorized(new { success = false, message = "Invalid token" });

        var result = await _authService.GetCurrentUserAsync(userId, cancellationToken);

        if (result.IsSuccess)
            return Ok(result.Value);

        return NotFound(new { success = false, message = result.Error });
    }
}
