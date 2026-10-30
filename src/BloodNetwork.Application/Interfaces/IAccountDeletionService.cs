namespace BloodNetwork.Application.Interfaces;

public enum AccountDeletionOutcome
{
    Deleted,
    NotFound,
    InvalidPassword,
    NotAllowed
}

public record AccountDeletionResult(AccountDeletionOutcome Outcome, string? Message = null)
{
    public bool IsSuccess => Outcome == AccountDeletionOutcome.Deleted;
}

/// <summary>
/// Permanent, user-initiated account deletion (Google Play "account deletion" requirement).
/// Removes the person's personal data; see the implementation for exactly what is kept.
/// </summary>
public interface IAccountDeletionService
{
    Task<AccountDeletionResult> DeleteAccountAsync(Guid userId, string currentPassword, CancellationToken cancellationToken = default);
}
