namespace SilverScreen.Core.Account.Profile;

public sealed record AccountProfile(
    string DisplayName,
    string? AvatarUrl = null);

public union AccountProfileResult(
    AccountProfileResult.Success,
    AccountProfileResult.AuthenticationRequired,
    AccountProfileResult.AuthenticationRejected,
    AccountProfileResult.TemporaryFailure)
{
    public sealed record Success(AccountProfile Profile);

    public sealed record AuthenticationRequired;

    public sealed record AuthenticationRejected;

    public sealed record TemporaryFailure;
}

public interface IAccountProfileService
{
    AccountProfile? TryGetCachedProfile()
    {
        return null;
    }

    Task<AccountProfileResult> GetCurrentProfileAsync(CancellationToken cancellationToken = default);
}