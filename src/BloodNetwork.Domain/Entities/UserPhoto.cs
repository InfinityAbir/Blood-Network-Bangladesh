using BloodNetwork.Domain.Common;

namespace BloodNetwork.Domain.Entities;

/// <summary>
/// A user's profile picture, stored in the database (the hosting disk is ephemeral) in its own
/// table so the image bytes are never loaded along with ordinary User queries. One row per user.
/// Rows are removed physically, not soft-deleted.
/// </summary>
public class UserPhoto : BaseEntity
{
    public Guid UserId { get; set; }
    public string ContentType { get; set; } = "image/jpeg";
    public byte[] Data { get; set; } = Array.Empty<byte>();

    public User User { get; set; } = null!;
}
