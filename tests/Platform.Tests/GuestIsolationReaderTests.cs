using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Platform.API.Services.GuestIsolation;
using Platform.Core.Modules.Customers;
using Platform.Core.Modules.GuestIsolation;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class GuestIsolationReaderTests
{
    private static Guid Id(int n) => Guid.Parse($"00000000-0000-0000-0000-{n:D12}");
    private const string Root = "https://graph.microsoft.com/v1.0/";
    private static readonly string User = $"users/{Id(1)}";
    private static readonly string Groups = User + "/transitiveMemberOf";
    private static readonly string Portal = $"servicePrincipals(appId='{Id(3)}')";
    private static string Grants(int n) => $"servicePrincipals/{Id(n)}/appRoleAssignedTo";
    private const string Context = "@odata.context";
    private const string Apps = "servicePrincipals";
    private const string Policies = "identity/conditionalAccess/policies";
    private const string Visibility = "policies/authorizationPolicy";
    private const string Active = "roleManagement/directory/roleAssignments";
    private const string Eligible = "roleManagement/directory/roleEligibilityScheduleInstances";
    private static readonly string Strength = $"policies/authenticationStrengthPolicies/{Id(8)}";
    private static readonly string SignIn = $"https://login.microsoftonline.com/{Id(9)}/oauth2/v2.0/token";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static JsonNode Node(object item) => JsonSerializer.SerializeToNode(item)!;
    private static JsonNode Page(params object[] value) => Node(new { value });
    private static object App(int n) => new
    {
        id = Id(n), appId = n == 4 ? Id(3) : Id(n + 100), accountEnabled = true, appRoleAssignmentRequired = true,
        appOwnerOrganizationId = Id(99), appRoles = new[] { new { id = Id(6), isEnabled = true, value = "Customer.Viewer" } }
    };
    private static object Grant(int n, int role = 6) =>
        new { principalId = Id(n), principalType = n == 1 ? "User" : "Group", appRoleId = Id(role) };

    private static object Policy(bool mfa = false, bool legacy = false) => new
    {
        state = "enabled", displayName = "private-marker", sessionControls = (object?)null,
        conditions = new
        {
            users = new { includeUsers = Array.Empty<string>(), includeGroups = new[] { Id(2) }, excludeUsers = Array.Empty<string>(),
                excludeGroups = Array.Empty<string>(), includeRoles = Array.Empty<string>(), excludeRoles = Array.Empty<string>(),
                includeGuestsOrExternalUsers = (object?)null, excludeGuestsOrExternalUsers = (object?)null },
            applications = new { includeApplications = new[] { mfa ? Id(3).ToString() : "All" },
                excludeApplications = mfa || legacy ? Array.Empty<Guid>() : [Id(3)],
                includeUserActions = Array.Empty<string>(), includeAuthenticationContextClassReferences = Array.Empty<string>(),
                applicationFilter = (object?)null },
            clientAppTypes = legacy ? new[] { "exchangeActiveSync", "other" } : ["all"],
            signInRiskLevels = Array.Empty<string>(), userRiskLevels = Array.Empty<string>(), locations = (object?)null,
            servicePrincipalRiskLevels = Array.Empty<string>(), insiderRiskLevels = (object?)null,
            platforms = (object?)null, devices = (object?)null, clientApplications = (object?)null
        },
        grantControls = new Dictionary<string, object?>
        {
            ["operator"] = "OR", ["builtInControls"] = mfa ? Array.Empty<string>() : ["block"],
            ["customAuthenticationFactors"] = Array.Empty<string>(), ["termsOfUse"] = Array.Empty<string>(),
            ["authenticationStrength" + Context] = "https://graph.microsoft.com/v1.0/$metadata#strength/$entity",
            ["authenticationStrength"] = mfa ? new Dictionary<string, object>
            {
                ["id"] = Id(8), ["displayName"] = "private-marker", ["policyType"] = "builtIn",
                ["requirementsSatisfied"] = "mfa", ["allowedCombinations"] = new[] { "fido2" },
                ["combinationConfigurations" + Context] = "https://graph.microsoft.com/v1.0/$metadata#combinations",
                ["combinationConfigurations"] = Array.Empty<object>()
            } : null
        }
    };

    private sealed class DirectoryFake : HttpMessageHandler, IRuntimeClientSecrets
    {
        internal readonly Dictionary<string, JsonNode> Data = new()
        {
            [SignIn] = Node(new { access_token = "token-marker", expires_in = 3600 }),
            [User] = Node(new { id = Id(1), userType = "Guest", accountEnabled = true, externalUserState = "Accepted",
                creationType = "Invitation", identities = new[] { new { signInType = "federated", issuer = "ExternalAzureAD" } } }),
            [Groups] = Page(new Dictionary<string, object> { ["@odata.type"] = "#microsoft.graph.group", ["id"] = Id(2) }),
            [Active] = Page(), [Eligible] = Page(),
            [Visibility] = Node(new { guestUserRoleId = "2af84b1e-32c8-42b7-82bc-daa82404023b", allowInvitesFrom = "none" }),
            [Apps] = Page(App(4), App(5)), [Portal] = Node(App(4)), [Grants(4)] = Page(Grant(1)), [Grants(5)] = Page(),
            [Policies] = Page(Policy(), Policy(mfa: true), Policy(legacy: true)),
            [Strength] = Node(new { id = Id(8), allowedCombinations = new[] { "fido2", "password,sms" } })
        };
        internal JsonNode PolicyAt(int i) => Data[Policies]["value"]![i]!;
        internal readonly ConcurrentQueue<string> Calls = new();
        internal Func<string, Uri, HttpResponseMessage?>? Override;
        internal int InFlight;
        internal readonly ConcurrentBag<int> Counts = [];
        internal bool Pause;
        internal string[] Stalled = [];
        public CurrentClientSecret GetCurrent(string key) => key == ClientSecretKeys.PartnerCenter
            ? new("secret-marker", Guid.Empty, Id(10).ToString()) : throw new InvalidOperationException();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            var signin = uri.AbsoluteUri == SignIn;
            var path = signin ? SignIn : uri.AbsolutePath["/v1.0/".Length..];
            if (signin ? request.Method != HttpMethod.Post ||
                !(await request.Content!.ReadAsStringAsync(token)).Contains($"client_id={Id(10)}") :
                request.Method != HttpMethod.Get || !uri.AbsoluteUri.StartsWith(Root, StringComparison.Ordinal) ||
                request.Headers.Authorization?.ToString() != "Bearer token-marker" || !Data.ContainsKey(path))
                path = "unexpected";
            Calls.Enqueue(path);
            Counts.Add(Interlocked.Increment(ref InFlight));
            try
            {
                if (Stalled.Contains(path)) await Task.Delay(Timeout.Infinite, token);
                if (Pause && path.EndsWith("/appRoleAssignedTo")) await Task.Delay(20, token);
                return Override?.Invoke(path, uri) ?? new(HttpStatusCode.OK) { Content = new StringContent(Data[path].ToJsonString()) };
            }
            finally { Interlocked.Decrement(ref InFlight); }
        }

        internal GuestIsolationReader Reader(PartnerCenterTokenCache cache, TimeSpan? limit = null) => new(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PartnerCenter:TenantId"] = Id(9).ToString(), ["PartnerCenter:ClientId"] = Id(10).ToString()
            }).Build(), this, cache, this) { Limit = limit ?? TimeSpan.FromMinutes(1) };

        internal async Task<Evidence> Run()
        {
            using var cache = new PartnerCenterTokenCache();
            using var reader = Reader(cache);
            var result = await reader.ReadAsync(Id(1), Id(2), Id(3), Token);
            Assert.DoesNotContain("unexpected", Calls);
            return result;
        }
    }

    private static Assessment Assess(Evidence e) => Isolation.Evaluate(e with
        { Baseline = new(Baseline.EnableEnforcement, "Reviewer", DateTimeOffset.UtcNow) }, DateTimeOffset.UtcNow);

    [Fact]
    public async Task Complete_directory_needs_manual_confirmation_and_is_unregistered()
    {
        var fake = new DirectoryFake();
        var before = DateTimeOffset.UtcNow;
        var evidence = await fake.Run();
        Assert.Null(evidence.Baseline);
        Assert.False(Isolation.Evaluate(evidence, DateTimeOffset.UtcNow).ActivationAllowed);
        Assert.True(Assess(evidence).ActivationAllowed);
        Assert.Equal(fake.Data.Keys.Order(), fake.Calls.Order());
        Assert.InRange(evidence.Account!.At, before, DateTimeOffset.UtcNow);
        Assert.DoesNotContain("marker", JsonSerializer.Serialize(Assess(evidence)));
        var path = Path.Combine(AppContext.BaseDirectory, "../../../../../src/Platform.API/Program.cs");
        Assert.DoesNotContain("GuestIsolation", await File.ReadAllTextAsync(path, Token));
    }

    public static IEnumerable<object[]> Faults() =>
        from path in new DirectoryFake().Data.Keys
        from code in new[] { 401, 403, 429, 500, 302, 0, 1, 2, 3 }
        where path != SignIn || code != 3 // A token answer has no pages.
        select new object[] { path, code };

    [Theory, MemberData(nameof(Faults))]
    public async Task Each_failure_is_local_and_never_proves_isolation(string path, int code)
    {
        var fake = new DirectoryFake();
        fake.Data[path]["@odata.nextLink"] = "https://example.invalid/path";
        fake.Override = (p, _) => p != path ? null : code switch
        {
            0 => throw new TaskCanceledException(),
            1 => new(HttpStatusCode.OK) { Content = new StringContent("{") },
            2 => new(HttpStatusCode.OK) { Content = new StringContent(new string(' ', 1048577) + "{}") },
            3 => null,
            _ => new((HttpStatusCode)code) { Content = new StringContent("Missing license"),
                Headers = { Location = new Uri("https://example.invalid/path") } }
        };
        var e = await fake.Run();
        var result = Assess(e);
        Assert.False(result.ActivationAllowed);
        var control = path == User ? Control.Account : path == Groups ? Control.Membership :
            path == Active ? Control.ActiveRoles : path == Eligible ? Control.EligibleRoles :
            path == Visibility ? Control.Visibility : path == Policies || path == Strength ? Control.Mfa :
            path == Grants(5) ? Control.OtherApps : Control.Portal;
        Assert.Equal(Status.NotVerifiable, result.Controls[control].Status);
        Assert.Equal(code switch
        {
            401 or 403 => "failed.Permission", 429 or 500 => "failed.Provider",
            3 => "incomplete", _ => "failed.Unknown"
        }, result.Controls[control].Reason);
        if (path == SignIn)
        {
            Assert.Single(fake.Calls);
            Assert.All(result.Controls.Values, c => Assert.Equal(Status.NotVerifiable, c.Status));
        }
        else
        {
            Assert.Equal(Status.Enforced, result.Controls[path == Visibility ? Control.Account : Control.Visibility].Status);
            if (path == Eligible) Assert.Equal(Status.Enforced, result.Controls[Control.ActiveRoles].Status);
            if (path == Strength) Assert.Equal(Status.Enforced, result.Controls[Control.Block].Status);
            if (path == Grants(5)) Assert.Equal(Status.Enforced, result.Controls[Control.Portal].Status);
        }
    }

    [Theory]
    [InlineData("conditions")]
    [InlineData("conditions.applications")]
    [InlineData("conditions.users")]
    [InlineData("conditions.users.includeGuestsOrExternalUsers")]
    [InlineData("conditions.users.includeGuestsOrExternalUsers.externalTenants")]
    [InlineData("grantControls")]
    [InlineData("grantControls.authenticationStrength")]
    public async Task Unknown_content_cannot_be_ignored(string path)
    {
        var fake = new DirectoryFake();
        var policy = fake.PolicyAt(1);
        policy["conditions"]!["users"] = Node(new { includeGuestsOrExternalUsers = new
        {
            guestOrExternalUserTypes = "b2bCollaborationGuest", externalTenants = new { membershipKind = "all" }
        } });
        var field = path.Split('.').Aggregate(policy, (j, key) => j[key]!);
        field["future"] = false;
        Assert.Equal(Status.NotVerifiable, Assess(await fake.Run()).Controls[Control.Mfa].Status);
    }

    [Theory]
    [InlineData("report")]
    [InlineData("off")]
    [InlineData("or")]
    [InlineData("legacy")]
    [InlineData("tenant")]
    [InlineData("excluded")]
    [InlineData("filter")]
    [InlineData("risk")]
    [InlineData("weak")]
    [InlineData("future")]
    [InlineData("default")]
    [InlineData("principalType")]
    [InlineData("disabled")]
    [InlineData("groupOnly")]
    [InlineData("partner")]
    [InlineData("other")]
    [InlineData("active")]
    [InlineData("eligible")]
    [InlineData("issuer")]
    [InlineData("identityType")]
    [InlineData("pending")]
    [InlineData("open")]
    [InlineData("optional")]
    public async Task Traps_block_activation(string trap)
    {
        var f = new DirectoryFake();
        var conditions = f.PolicyAt(0)["conditions"]!;
        var role = new { principalId = Id(2), roleDefinitionId = Id(11), directoryScopeId = "/administrativeUnits/" + Id(12),
            roleDefinition = new { id = Id(11), templateId = Id(13) } };
        switch (trap)
        {
            case "report": f.PolicyAt(0)["state"] = "enabledForReportingButNotEnforced"; break;
            case "off": f.PolicyAt(0)["state"] = "disabled"; break;
            case "or": f.PolicyAt(1)["grantControls"]!["builtInControls"] = Node(new[] { "compliantDevice" }); break;
            case "legacy": f.PolicyAt(2)["conditions"]!["applications"]!["excludeApplications"] = Node(new[] { Id(3) }); break;
            case "tenant": conditions["users"] = Node(new { includeGuestsOrExternalUsers = new
                { guestOrExternalUserTypes = "b2bCollaborationGuest", externalTenants = new { membershipKind = "enumerated", members = new[] { Id(12) } } } }); break;
            case "excluded": conditions["users"]!["excludeGroups"] = Node(new[] { Id(2) }); break;
            case "filter": conditions["applications"]!["applicationFilter"] = Node(new { mode = "exclude" }); break;
            case "risk": conditions["signInRiskLevels"] = Node(new[] { "high" }); break;
            case "weak": f.Data[Strength]["allowedCombinations"] = Node(new[] { "fido2", "password" }); break;
            case "future": f.Data[Strength]["allowedCombinations"] = Node(new[] { "fido2", "future,mfa" }); break;
            case "principalType": f.Data[Grants(4)]["value"]![0]!["principalType"] = "Group"; break;
            case "default": f.Data[Grants(4)] = Page(Grant(1, 0)); break;
            case "disabled": f.Data[Portal]["appRoles"]![0]!["isEnabled"] = false; break;
            case "groupOnly": f.Data[Grants(4)] = Page(Grant(2)); break;
            case "partner": f.Data[Portal]["appRoles"]![0]!["value"] = "Partner.Admin"; break;
            case "other": f.Data[Grants(5)] = Page(Grant(2, 0)); break;
            case "active": f.Data[Active] = Page(role); conditions["users"]!["excludeRoles"] = Node(new[] { Id(13) }); break;
            case "eligible": f.Data[Eligible] = Page(role); break;
            case "issuer": f.Data[User]["identities"]![0]!["issuer"] = "MicrosoftAccount"; break;
            case "identityType": f.Data[User]["identities"]![0]!["signInType"] = "emailAddress"; break;
            case "pending": f.Data[User]["externalUserState"] = "PendingAcceptance"; break;
            case "open": f.Data[Visibility]["guestUserRoleId"] = "10dae51f-b6af-4016-8d66-8c2a99b929b3"; break;
            case "optional":
                f.Data[Portal]["appRoleAssignmentRequired"] = false;
                f.Data[Apps]["value"]![0]!["appRoleAssignmentRequired"] = false;
                break;
        }
        var result = Assess(await f.Run());
        Assert.False(result.ActivationAllowed);
        if (trap == "active") Assert.Equal(Status.NotEnforced, result.Controls[Control.Block].Status);
        if (trap == "report") Assert.Equal(Status.ReportOnly, result.Controls[Control.Block].Status);
    }

    [Theory]
    [InlineData("All", true)]
    [InlineData("GuestsOrExternalUsers", true)]
    [InlineData("None", false)]
    public async Task Special_users_are_explicit(string value, bool allowed)
    {
        var f = new DirectoryFake();
        f.PolicyAt(0)["conditions"]!["users"] = Node(new { includeUsers = new[] { value } });
        Assert.Equal(allowed, Assess(await f.Run()).ActivationAllowed);
    }

    [Theory]
    [InlineData("http://graph.microsoft.com/v1.0/servicePrincipals?$skiptoken=x")]
    [InlineData("https://graph.microsoft.com:8443/v1.0/servicePrincipals?$skiptoken=x")]
    [InlineData("https://graph.microsoft.com/v1.0/reports/partners/billing/operations/x?$skiptoken=x")]
    [InlineData("https://graph.microsoft.com/v1.0/servicePrincipals?$skiptoken=x&$filter=bad")]
    [InlineData("https://graph.microsoft.com/v1.0/servicePrincipals/../users?$skiptoken=x")]
    [InlineData("https://graph.microsoft.com/v1.0/servicePrincipals?$skiptoken=x#fragment")]
    public async Task Reject_changed_paths_and_queries(string next)
    {
        var f = new DirectoryFake();
        f.Data[Apps]["@odata.nextLink"] = next;
        Assert.IsType<Read<Application[]>.Incomplete>((await f.Run()).Applications);
        Assert.Single(f.Calls, p => p == Apps);
    }

    [Fact]
    public async Task Pages_and_throttling_are_bounded()
    {
        var f = new DirectoryFake { Pause = true };
        for (var n = 20; n < 32; n++) f.Data[Grants(n)] = Page();
        f.Data[Apps]["@odata.nextLink"] = Root + Apps + "?$skiptoken=second";
        var retries = 0;
        f.Override = (path, uri) =>
        {
            if (path == Apps && uri.Query.Contains("second"))
                return new(HttpStatusCode.OK) { Content = new StringContent(Page(Enumerable.Range(20, 12).Select(App).ToArray()).ToJsonString()) };
            if (path == Grants(5) && retries++ == 0)
                return new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.Zero) } };
            return null;
        };
        Assert.True(Assess(await f.Run()).ActivationAllowed);
        Assert.InRange(f.Counts.Max(), 2, 4);
        Assert.Equal(2, retries);
        for (var n = 20; n < 32; n++) Assert.Single(f.Calls, p => p == Grants(n));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Denied_token_is_evicted(int status)
    {
        var f = new DirectoryFake { Override = (p, _) => p == Eligible ? new((HttpStatusCode)status) : null };
        using var cache = new PartnerCenterTokenCache();
        using var reader = f.Reader(cache);
        await reader.ReadAsync(Id(1), Id(2), Id(3), Token);
        f.Override = null;
        Assert.True(Assess(await reader.ReadAsync(Id(1), Id(2), Id(3), Token)).ActivationAllowed);
        Assert.Equal(2, f.Calls.Count(p => p == SignIn));
    }

    [Fact]
    public async Task Endless_or_broken_pages_are_incomplete()
    {
        foreach (var broken in new[] { true, false })
        {
            var f = new DirectoryFake();
            var page = 0;
            f.Override = (path, _) =>
            {
                if (path != Eligible) return null;
                if (broken && page == 1) return new(HttpStatusCode.Forbidden);
                f.Data[path]["@odata.nextLink"] = Root + Eligible + "?$skiptoken=" + ++page;
                return null;
            };
            Assert.IsType<Read<DirectoryRole[]>.Incomplete>((await f.Run()).Eligible);
            Assert.Equal(broken ? 2 : 128, f.Calls.Count(p => p == Eligible));
        }
    }

    private sealed class StalledBody : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.Delay(Timeout.Infinite);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token) =>
            Task.Delay(Timeout.Infinite, token);
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stalled_answers_end_at_the_limit(bool body)
    {
        var f = new DirectoryFake();
        if (body) f.Override = (p, _) => p == Eligible || p == Grants(5) ? new(HttpStatusCode.OK) { Content = new StalledBody() } : null;
        else f.Stalled = [Eligible, Grants(5)];
        using var cache = new PartnerCenterTokenCache();
        using var reader = f.Reader(cache, TimeSpan.FromSeconds(1));
        var e = await reader.ReadAsync(Id(1), Id(2), Id(3), Token).WaitAsync(TimeSpan.FromSeconds(20), Token);
        Assert.Equal("incomplete", Assess(e).Controls[Control.EligibleRoles].Reason);
        Assert.Equal("incomplete", Assess(e).Controls[Control.OtherApps].Reason);
        Assert.Equal(Status.Enforced, Assess(e).Controls[Control.Portal].Status);
    }

    [Fact]
    public async Task Excessive_retry_after_is_not_replayed()
    {
        var f = new DirectoryFake { Override = (p, _) => p == Grants(4)
            ? new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromHours(1)) } } : null };
        var result = Assess(await f.Run());
        Assert.Equal("failed.Provider", result.Controls[Control.Portal].Reason);
        Assert.Equal(Status.Enforced, result.Controls[Control.OtherApps].Status);
        Assert.Single(f.Calls, p => p == Grants(4));
    }

    [Fact]
    public async Task Unreadable_policy_does_not_destroy_other_proofs()
    {
        var f = new DirectoryFake();
        f.PolicyAt(1)["grantControls"] = null;
        var result = Assess(await f.Run());
        Assert.Equal(Status.NotVerifiable, result.Controls[Control.Mfa].Status);
        Assert.Equal(Status.Enforced, result.Controls[Control.Block].Status);
        Assert.Equal(Status.Enforced, result.Controls[Control.Legacy].Status);
    }
}
