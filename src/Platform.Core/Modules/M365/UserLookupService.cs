using Platform.Core.Entities;
using Platform.Core.Models;

namespace Platform.Core.Modules.M365;

public sealed record UserLookupResult(DateTimeOffset? ReadAt, IReadOnlyList<M365DirectoryUser> Users, M365Refusal? Failure)
{
    public bool Complete => Failure is null;
    public bool NoMatch => Complete && Users.Count == 0;
    public override string ToString() => nameof(UserLookupResult);
}

/// <summary>On-demand lookup only. A change must check the user again by exact address.</summary>
public sealed class UserLookupService(IM365DirectoryReader directory, TimeProvider? clock = null)
{
    public const int MaxResults = 25;
    private const int MaxPages = 25;

    public async Task<UserLookupResult> SearchAsync(AuthenticatedUserContext actor, Customer customer,
        string? search, CancellationToken cancellationToken)
    {
        static UserLookupResult Refuse(M365Refusal reason) => new(null, [], reason);
        var refusal = M365ReadAccess.Check(actor, customer, out var tenant);
        if (refusal != null) return Refuse(refusal);

        var prefix = search?.Trim();
        if (string.IsNullOrEmpty(prefix) || prefix.Length > 256 || prefix.EnumerateRunes().Count() < 2 || prefix.Any(char.IsControl))
            return Refuse(new("invalid_prefix", "Enter at least two characters from the start of a name or address, up to 256."));

        var readAt = (clock ?? TimeProvider.System).GetUtcNow();
        var users = new List<M365DirectoryUser>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? continuation = null;
        bool Matches(string? value) => value?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true;
        UserLookupResult Partial(M365Refusal reason) => new(readAt, users, reason);

        for (var page = 0; page < MaxPages; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = MaxResults - users.Count;
            M365Read<M365DirectoryPage> answer;
            try
            {
                answer = await directory.SearchAsync(tenant.ToString("D"), prefix, remaining, continuation, cancellationToken);
            }
            catch (M365ProviderException error) { return Partial(M365ReadAccess.Failure(error)); }
            catch (Exception)
            {
                // Even a broken reader must not pass a URL, query or result through an exception.
                cancellationToken.ThrowIfCancellationRequested();
                return Partial(M365ReadAccess.Incomplete);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (answer is null) return Partial(M365ReadAccess.Incomplete);
            if (!M365ReadAccess.Matches(answer.TenantId, tenant)) return Refuse(M365ReadAccess.Mismatch);
            if (answer.Value?.Users is not { } rows || rows.Count > remaining ||
                rows.Any(user => user is null || !(Matches(user.Name) || Matches(user.Address))))
                return Partial(M365ReadAccess.Incomplete);
            users.AddRange(rows);
            continuation = answer.Value.Continuation;
            if (continuation is null) return new(readAt, users, null);
            if (string.IsNullOrWhiteSpace(continuation) || !seen.Add(continuation))
                return Partial(M365ReadAccess.Incomplete);
            if (users.Count == MaxResults)
                return Partial(new("limit", "More matches may exist. Enter more of the name or address."));
        }
        return Partial(M365ReadAccess.Incomplete);
    }
}
