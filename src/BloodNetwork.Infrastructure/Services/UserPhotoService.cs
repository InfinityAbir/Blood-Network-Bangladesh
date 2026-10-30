using BloodNetwork.Application.Interfaces;
using BloodNetwork.Domain.Entities;
using BloodNetwork.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace BloodNetwork.Infrastructure.Services;

public class UserPhotoService : IUserPhotoService
{
    private readonly BloodNetworkDbContext _db;

    public UserPhotoService(BloodNetworkDbContext db) => _db = db;

    public async Task<bool> SaveAsync(Guid userId, byte[] jpeg, string photoUrl, CancellationToken cancellationToken = default)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null) return false;

        var now = DateTime.UtcNow;
        var existing = await _db.Set<UserPhoto>().FirstOrDefaultAsync(p => p.UserId == userId, cancellationToken);
        if (existing is null)
        {
            _db.Set<UserPhoto>().Add(new UserPhoto { UserId = userId, ContentType = "image/jpeg", Data = jpeg, CreatedAt = now });
        }
        else
        {
            existing.Data = jpeg;
            existing.ContentType = "image/jpeg";
            existing.UpdatedAt = now;
        }

        user.PhotoUrl = photoUrl;
        user.UpdatedAt = now;
        await _db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> RemoveAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null) return false;

        var existing = await _db.Set<UserPhoto>().FirstOrDefaultAsync(p => p.UserId == userId, cancellationToken);
        if (existing is not null) _db.Set<UserPhoto>().Remove(existing);

        user.PhotoUrl = null;
        user.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<UserPhotoData?> GetAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var photo = await _db.Set<UserPhoto>().AsNoTracking()
            .Where(p => p.UserId == userId)
            .Select(p => new { p.Data, p.ContentType, p.CreatedAt, p.UpdatedAt })
            .FirstOrDefaultAsync(cancellationToken);
        return photo is null ? null : new UserPhotoData(photo.Data, photo.ContentType, photo.UpdatedAt ?? photo.CreatedAt);
    }
}
