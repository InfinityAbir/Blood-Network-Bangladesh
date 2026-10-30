using BloodNetwork.Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace BloodNetwork.Api.Controllers;

/// <summary>
/// Profile pictures. The mobile app converts whatever the user picks (PNG, JPEG, WebP, ...) to a
/// small JPEG before uploading, so the server only ever stores and serves JPEG.
/// </summary>
[ApiController]
[Route("api/photos")]
public class PhotosController : ControllerBase
{
    private const int MaxBodyBytes = IUserPhotoService.MaxBytes;

    private readonly IUserPhotoService _photos;
    private readonly IConfiguration _configuration;

    public PhotosController(IUserPhotoService photos, IConfiguration configuration)
    {
        _photos = photos;
        _configuration = configuration;
    }

    /// <summary>Public: avatars appear in donor search and on request cards, including for guests.</summary>
    [HttpGet("{userId:guid}")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid userId, CancellationToken cancellationToken)
    {
        var photo = await _photos.GetAsync(userId, cancellationToken);
        if (photo is null) return NotFound();

        // The bytes were only checked for JPEG framing, so make sure no browser ever treats them as
        // anything but an inert image.
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
        Response.Headers[HeaderNames.CacheControl] = "public, max-age=86400";

        var modified = new DateTimeOffset(DateTime.SpecifyKind(photo.UpdatedAt, DateTimeKind.Utc));
        var etag = new EntityTagHeaderValue($"\"{photo.UpdatedAt.Ticks:x}\"");
        return File(photo.Data, photo.ContentType, modified, etag);
    }

    /// <summary>Replaces the caller's photo. Body is the raw JPEG bytes (Content-Type: image/jpeg).</summary>
    [HttpPut("me")]
    [Authorize]
    [Consumes("image/jpeg")]
    [RequestSizeLimit(MaxBodyBytes + 4096)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(object), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(object), StatusCodes.Status413PayloadTooLarge)]
    public async Task<IActionResult> Upload(CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized(new { success = false, message = "Invalid token" });

        // Reject oversized bodies before reading them (also bounded by RequestSizeLimit above).
        if (Request.ContentLength is not > 0 || Request.ContentLength > MaxBodyBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge,
                new { success = false, message = "The photo is too large. Please choose a smaller image." });

        using var buffer = new MemoryStream((int)Request.ContentLength.Value);
        await Request.Body.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.ToArray();

        if (!IUserPhotoService.LooksLikeJpeg(bytes))
            return BadRequest(new { success = false, message = "That file isn't a valid image." });

        var photoUrl = BuildPhotoUrl(userId);
        if (!await _photos.SaveAsync(userId, bytes, photoUrl, cancellationToken))
            return Unauthorized(new { success = false, message = "Account not found." });

        return Ok(new { success = true, photoUrl });
    }

    [HttpDelete("me")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> Remove(CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized(new { success = false, message = "Invalid token" });

        if (!await _photos.RemoveAsync(userId, cancellationToken))
            return Unauthorized(new { success = false, message = "Account not found." });

        return Ok(new { success = true });
    }

    /// <summary>
    /// Built from configuration (Photos:PublicBaseUrl, e.g. https://blood-network-api.onrender.com),
    /// never from the request's Host header, which a client controls and could point at its own
    /// server to make other users' devices fetch from it. Without the setting the stored value is
    /// the relative path, which the mobile app resolves against its own API address.
    /// </summary>
    private string BuildPhotoUrl(Guid userId)
    {
        var path = $"/api/photos/{userId}?v={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
        var baseUrl = _configuration["Photos:PublicBaseUrl"]?.Trim().TrimEnd('/');
        return string.IsNullOrEmpty(baseUrl) ? path : baseUrl + path;
    }

    private bool TryGetUserId(out Guid userId)
    {
        var claim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier) ?? User.FindFirst("sub");
        userId = default;
        return claim is not null && Guid.TryParse(claim.Value, out userId);
    }
}
