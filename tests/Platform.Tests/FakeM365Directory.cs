using Platform.Core.Modules.M365;

namespace Platform.Tests;

internal sealed class FakeM365Directory : IM365DirectoryReader
{
    internal const string First = "00000000-0000-0000-0000-0000000000a1";
    internal const string Second = "00000000-0000-0000-0000-0000000000a2";
    internal static readonly Guid Product = new("00000000-0000-0000-0000-0000000000a3");

    public List<M365DirectoryUser> Users { get; } =
    [
        new("Example One", "one@first.test", true, M365UserType.Member,
            [new(Product, M365AssignmentSource.Direct, M365AssignmentState.Active),
             new(Product, M365AssignmentSource.Group, M365AssignmentState.Error)]),
        new("Example Two", "two@first.test", false, M365UserType.Guest, []),
        new("Example Three", "three@first.test", null, M365UserType.Unknown, null),
        new("O'Example + & #%", "special+tag@first.test", true, M365UserType.Member, [])
    ];

    private readonly M365DirectoryUser[] other =
        [new("Example One", "one@second.test", true, M365UserType.Member, [])];

    public int PageSize { get; init; } = 1;
    public int Calls { get; private set; }
    public int WrongTenantOn { get; init; }
    public int FailOn { get; init; }
    public M365FaultKind Fault { get; init; } = M365FaultKind.Timeout;
    public Func<int, M365DirectoryPage>? Script { get; init; }

    public Task<M365Read<M365DirectoryPage>> SearchAsync(string tenantId, string prefix, int limit,
        string? continuation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls++;
        if (Calls == FailOn) throw new M365ProviderException(Fault, TimeSpan.FromMinutes(3));

        IReadOnlyList<M365DirectoryUser> source = tenantId switch
        {
            First => Users,
            Second => other,
            _ => throw new InvalidOperationException("The test did not add this tenant.")
        };
        bool Matches(string? value) => value?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true;
        var matches = source.Where(x => Matches(x.Name) || Matches(x.Address)).ToArray();
        var offset = continuation is null ? 0 : int.Parse(continuation);
        var rows = matches.Skip(offset).Take(Math.Min(limit, PageSize)).ToArray();
        var next = offset + rows.Length;
        var page = Script?.Invoke(Calls) ?? new M365DirectoryPage(rows, next < matches.Length ? next.ToString() : null);
        var from = WrongTenantOn == Calls ? (tenantId == First ? Second : First) : tenantId;
        return Task.FromResult(new M365Read<M365DirectoryPage>(from, page));
    }
}
