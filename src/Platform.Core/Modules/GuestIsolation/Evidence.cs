namespace Platform.Core.Modules.GuestIsolation;

public enum Failure { Permission, Licence, Provider, Unknown }
public abstract record Read<T>(DateTimeOffset At)
{
    public sealed record Success(DateTimeOffset Time, T Value) : Read<T>(Time);
    public sealed record Failed(DateTimeOffset Time, Failure Kind) : Read<T>(Time);
    public sealed record Incomplete(DateTimeOffset Time) : Read<T>(Time);
}

public enum Baseline { Unknown, EnableEnforcement, Disable, Customize }
public sealed record Confirmation(Baseline Setting, string By, DateTimeOffset At);

// PortalAppId and Application.AppId are application (client) IDs, not service principal object IDs.
// Applications must hold every service principal of the directory, not a lookup of STYRIMP alone.
public sealed record Evidence(
    Guid GuestId, Guid BlockGroupId, Guid PortalAppId,
    Read<Guest>? Account, Read<Guid[]>? TransitiveGroups,
    Read<DirectoryRole[]>? Active, Read<DirectoryRole[]>? Eligible,
    Read<bool>? RestrictedVisibility, Read<Application[]>? Applications,
    Read<Policy[]>? Policies, Confirmation? Baseline);

public enum GuestType
{
    Unknown, B2BCollaborationGuest, B2BCollaborationMember, B2BDirectConnectUser, InternalGuest, ServiceProvider,
    OtherExternalUser
}
public sealed record Guest(bool IsGuest, bool Enabled, bool Accepted, bool EntraIssuer, GuestType Type);
// Template IDs identify roles in policy selectors. A custom role may lack one.
public sealed record DirectoryRole(Guid Principal, Guid? TemplateId);
public sealed record Application(Guid AppId, bool Enabled, bool AssignmentRequired, Read<Assignment[]>? Assignments);
// Resolve the enabled role value on this application. Default or unresolved grants have no value.
public sealed record Assignment(Guid Principal, string? Role);

public sealed record Targets(bool All, Guid[] Users, Guid[] Groups, Guid[] Roles, GuestType[] Guests,
    bool Unknown = false);

public enum PolicyState { Unknown, Off, ReportOnly, On }
public enum Operator { Unknown, And, Or }
public enum Combination { Unknown, SingleFactor, MultiFactor }
// Narrowed includes platform, location, risk, flow and device restrictions.
public enum Condition { Unknown, Unrestricted, Narrowed, AppFilter }

// Supply the complete normalized policy. Map unrecognized fields, values and
// unsupported selectors (including tenant filters) to Unknown, never omit them.
// Strength is null only without an authentication strength. A strength that could not be read is Failed.
// Unsupported covers terms of use, custom factors, user actions, authentication contexts and workload identities.
// Session controls do not replace a grant control and need no entry.
public sealed record Policy(PolicyState State, Targets Include, Targets Exclude,
    string[] Resources, string[] Exceptions, string[] Clients, Condition Condition,
    Operator Operator, string[] Grants, Read<Combination[]>? Strength, bool Unsupported);
