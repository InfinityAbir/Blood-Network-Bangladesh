using System.Security.Cryptography;
using BloodNetwork.Application.Interfaces;
using BloodNetwork.Domain.Entities;
using BloodNetwork.Domain.Enums;
using BloodNetwork.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BloodNetwork.Infrastructure.Services;

/// <summary>
/// Deletes a user's personal data on request.
///
/// Removed outright: donor profile (blood group, date of birth, address, donation history),
/// the user's blood requests (patient name, contact phone, hospital details) and every match
/// attached to them, matches where the user was the donor, notifications, push tokens, refresh
/// tokens, eligibility answers and verification records.
///
/// Kept, anonymised: the user row itself. Reports reference users with a RESTRICT foreign key and
/// moderation needs them to survive, so the row stays as a tombstone with no personal data
/// (name replaced, phone replaced by a unique placeholder, email/photo cleared, unusable password,
/// soft-deleted so it can never sign in or appear anywhere). IP/metadata on the user's audit
/// log rows is cleared.
///
/// Everything is staged on the context and written by one SaveChanges call, so it is all-or-nothing
/// on a relational database.
/// </summary>
public class AccountDeletionService : IAccountDeletionService
{
    private readonly BloodNetworkDbContext _db;
    private readonly IPasswordHasher _passwordHasher;
    private readonly ILogger<AccountDeletionService> _logger;

    public AccountDeletionService(
        BloodNetworkDbContext db,
        IPasswordHasher passwordHasher,
        ILogger<AccountDeletionService> logger)
    {
        _db = db;
        _passwordHasher = passwordHasher;
        _logger = logger;
    }

    public async Task<AccountDeletionResult> DeleteAccountAsync(
        Guid userId, string currentPassword, CancellationToken cancellationToken = default)
    {
        var user = await _db.Users.IgnoreQueryFilters()
            .FirstOrDefaultAsync(u => u.Id == userId && !u.IsDeleted, cancellationToken);
        if (user is null)
            return new AccountDeletionResult(AccountDeletionOutcome.NotFound);

        // Re-authenticate: a stolen access token alone must not be enough to destroy an account.
        if (string.IsNullOrEmpty(currentPassword) || !_passwordHasher.VerifyPassword(currentPassword, user.PasswordHash))
            return new AccountDeletionResult(AccountDeletionOutcome.InvalidPassword, "Incorrect password.");

        // The platform must always keep an administrator; those are removed by hand, not from the app.
        if (user.Role == UserRole.Admin)
            return new AccountDeletionResult(AccountDeletionOutcome.NotAllowed, "Administrator accounts can't be deleted from the app.");

        var now = DateTime.UtcNow;

        var requests = await _db.BloodRequests.IgnoreQueryFilters()
            .Where(r => r.RequesterId == userId).ToListAsync(cancellationToken);
        var requestIds = requests.Select(r => r.Id).ToList();

        _db.BloodRequestMatches.RemoveRange(await _db.BloodRequestMatches.IgnoreQueryFilters()
            .Where(m => m.DonorId == userId || requestIds.Contains(m.BloodRequestId))
            .ToListAsync(cancellationToken));
        _db.DonationRecords.RemoveRange(await _db.DonationRecords.IgnoreQueryFilters()
            .Where(d => d.DonorId == userId).ToListAsync(cancellationToken));
        _db.BloodRequests.RemoveRange(requests);
        _db.DonorProfiles.RemoveRange(await _db.DonorProfiles.IgnoreQueryFilters()
            .Where(p => p.UserId == userId).ToListAsync(cancellationToken));
        _db.Notifications.RemoveRange(await _db.Notifications.IgnoreQueryFilters()
            .Where(n => n.UserId == userId).ToListAsync(cancellationToken));
        _db.VerificationRecords.RemoveRange(await _db.VerificationRecords.IgnoreQueryFilters()
            .Where(v => v.UserId == userId).ToListAsync(cancellationToken));
        _db.RefreshTokens.RemoveRange(await _db.RefreshTokens.IgnoreQueryFilters()
            .Where(t => t.UserId == userId).ToListAsync(cancellationToken));
        _db.DeviceTokens.RemoveRange(await _db.DeviceTokens.IgnoreQueryFilters()
            .Where(t => t.UserId == userId).ToListAsync(cancellationToken));
        _db.Set<UserPhoto>().RemoveRange(await _db.Set<UserPhoto>()
            .Where(p => p.UserId == userId).ToListAsync(cancellationToken));
        _db.UserEligibilityStates.RemoveRange(await _db.UserEligibilityStates.IgnoreQueryFilters()
            .Where(s => s.UserId == userId).ToListAsync(cancellationToken));

        foreach (var log in await _db.AuditLogs.IgnoreQueryFilters()
                     .Where(a => a.UserId == userId).ToListAsync(cancellationToken))
        {
            log.IpAddress = null;
            log.Metadata = null;
        }

        user.FirstName = "Deleted";
        user.LastName = "User";
        // Phone has a unique index and a 20-char limit: "del-" + 16 hex chars is unique and fits.
        user.PhoneNumber = "del-" + Guid.NewGuid().ToString("N")[..16];
        user.Email = null;
        user.PhotoUrl = null;
        user.PasswordHash = _passwordHasher.HashPassword(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        user.IsActive = false;
        user.IsPhoneVerified = false;
        user.MustChangePassword = false;
        user.IsDeleted = true;
        user.DeletedAt = now;
        user.UpdatedAt = now;

        // Not attributable to the (now anonymous) user: it only records that a deletion happened.
        _db.AuditLogs.Add(new AuditLog
        {
            Action = "AccountDeleted",
            EntityType = "User",
            EntityId = userId,
            CreatedAt = now
        });

        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Account {UserId} deleted at the user's request", userId);
        return new AccountDeletionResult(AccountDeletionOutcome.Deleted);
    }
}
