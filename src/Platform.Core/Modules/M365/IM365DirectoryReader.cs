namespace Platform.Core.Modules.M365;

/// <summary>
/// Read one page for a literal prefix of displayName or userPrincipalName. Request only those two fields,
/// accountEnabled, userType and licenseAssignmentStates (SKU, assignment source and state). No full list.
/// </summary>
/// <remarks>
/// A real reader must double each apostrophe in the OData string literal, use that literal in both startswith
/// predicates and percent-encode the complete filter value once as a query parameter. Never treat input as syntax.
/// Keep the continuation bound to the same tenant, fields and prefix. Null continuation means the last page.
/// Never log, audit or include the prefix, URL, continuation or results in exceptions. Report failures through
/// <see cref="M365ProviderException"/>. Map assignment errors to Error without returning the provider's text.
/// </remarks>
public interface IM365DirectoryReader
{
    Task<M365Read<M365DirectoryPage>> SearchAsync(string tenantId, string prefix, int limit,
        string? continuation, CancellationToken cancellationToken);
}

public enum M365AssignmentSource { Unknown = 0, Direct, Group }
public enum M365AssignmentState { Unknown = 0, Active, Disabled, Error, ActiveWithError }

public sealed record M365DirectoryLicense(Guid SkuId, M365AssignmentSource Source, M365AssignmentState State)
{
    public override string ToString() => nameof(M365DirectoryLicense);
}

/// <summary>Null licenses means unknown. An empty list means no assignments.</summary>
public sealed record M365DirectoryUser(string? Name, string? Address, bool? AccountEnabled, M365UserType UserType,
    IReadOnlyList<M365DirectoryLicense>? Licenses)
{
    public override string ToString() => nameof(M365DirectoryUser);
}

public sealed record M365DirectoryPage(IReadOnlyList<M365DirectoryUser> Users, string? Continuation)
{
    public override string ToString() => nameof(M365DirectoryPage);
}
