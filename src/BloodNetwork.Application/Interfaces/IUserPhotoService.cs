namespace BloodNetwork.Application.Interfaces;

public record UserPhotoData(byte[] Data, string ContentType, DateTime UpdatedAt);

public interface IUserPhotoService
{
    /// <summary>Largest accepted upload. The app downsizes to about 512x512, which is far smaller.</summary>
    public const int MaxBytes = 400 * 1024;

    /// <summary>
    /// True when <paramref name="data"/> is a plausible JPEG: size within limits, starts with the JPEG
    /// signature (FF D8 FF) and ends with the end-of-image marker (FF D9). This is a cheap sanity
    /// check against uploading arbitrary files, not a full decode.
    /// </summary>
    public static bool LooksLikeJpeg(ReadOnlySpan<byte> data)
        => data.Length is > 4 and <= MaxBytes
           && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF
           && data[^2] == 0xFF && data[^1] == 0xD9;

    /// <summary>Stores/replaces the user's photo and points User.PhotoUrl at <paramref name="photoUrl"/>.</summary>
    Task<bool> SaveAsync(Guid userId, byte[] jpeg, string photoUrl, CancellationToken cancellationToken = default);

    /// <summary>Removes the user's photo and clears User.PhotoUrl.</summary>
    Task<bool> RemoveAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<UserPhotoData?> GetAsync(Guid userId, CancellationToken cancellationToken = default);
}
