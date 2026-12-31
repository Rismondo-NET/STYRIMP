using System.Text.Json;
using Platform.Core.Modules.M365;

namespace Platform.Tests;

public sealed class M365UserChangeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly string Tenant = Guid.NewGuid().ToString("D"), OtherTenant = Guid.NewGuid().ToString("D");
    private static readonly Guid Customer = Guid.NewGuid(), Id = Guid.NewGuid(), Author = Guid.NewGuid();
    private const string Address = "person@example.test", Name = "Test Member";
    private const string Block = "disable_user", Unblock = "enable_user", Create = "create_user";
    private static readonly DateTimeOffset Start = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static M365PreviewRequest Request(string kind) =>
        new(Customer, Tenant, kind, Address, AuthorObjectId: Author, ApprovedAdminObjectIds: [Author], DisplayName: Name);

    private static FakeM365Provider Directory(FakeUser? user = null)
    {
        var provider = new FakeM365Provider().AddTenant(Tenant, "example.test");
        return user is null ? provider : provider.AddUser(Tenant, user);
    }

    private static FakeUser Member(string kind) => new(Id, Address) { AccountEnabled = kind == Block };

    private static IM365Change Change(string kind, FakeM365Provider provider, FakeM365UserWriter writer, DateTimeOffset? at = null)
    {
        var clock = new Clock(at ?? Start);
        return kind switch
        {
            Block => new BlockSignInChange(provider, writer, clock),
            Unblock => new UnblockSignInChange(provider, writer, clock),
            Create => new CreateUserChange(provider, writer, clock),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    private static async Task Refused(M365PreviewRequest request, FakeM365Provider provider, string code)
    {
        var writer = new FakeM365UserWriter();
        var change = Change(request.Kind, provider, writer);
        var check = await change.CheckAsync(request, Token);
        Assert.False(check.Allowed);
        Assert.True(check.IsIntact);
        Assert.Null(check.Impact);
        Assert.Contains(check.Refusals, r => r.Code == code);
        await Rejected(change, request, check);
        Assert.Empty(writer.Calls);
    }

    private static async Task Rejected(IM365Change change, M365PreviewRequest request, M365PreviewSnapshot check)
    {
        var failure = await Assert.ThrowsAsync<M365WriteException>(() => change.SendAsync(request, check, Token));
        Assert.Equal(M365WriteFault.Rejected, failure.Fault);
    }

    [Theory]
    [InlineData(Block)]
    [InlineData(Unblock)]
    public async Task Sign_in_changes_need_an_existing_cloud_account_with_known_state_and_no_privileges(string kind)
    {
        var request = Request(kind);
        var user = Member(kind);
        await Refused(request, Directory(), "user_not_found");
        await Refused(request, Directory(user with { Id = Guid.Empty }), "read_unusable");
        await Refused(request, Directory(user with { AccountEnabled = null }), "account_state_unknown");
        await Refused(request, Directory(user with { AccountEnabled = kind != Block }), kind == Block ? "already_disabled" : "already_enabled");
        await Refused(request, Directory(user with { Synced = null }), "sync_state_unknown");
        await Refused(request, Directory(user with { Synced = true }), "synced_from_onprem");
        await Refused(request, Directory(user with { Roles = null }), "roles_unknown");
        await Refused(request, Directory(user with { Roles = ["Administrator"] }), "has_directory_role");
        await Refused(request, Directory(user with { Groups = null }), "groups_unknown");
        await Refused(request, Directory(user with { Groups = ["Privileged group"] }), "in_role_assignable_group");
    }

    [Fact]
    public async Task Block_protects_the_author_and_last_distinct_administrator_even_when_identity_is_unclear()
    {
        var request = Request(Block);
        var provider = Directory(Member(Block));
        await Refused(request with { AuthorObjectId = Id }, provider, "author_is_target");
        await Refused(request with { AuthorObjectId = null }, provider, "author_unknown");
        await Refused(request with { AuthorObjectId = Guid.Empty }, provider, "author_unknown");
        await Refused(request with { ApprovedAdminObjectIds = [Id, Id] }, provider, "last_administrator");
        await Refused(request with { ApprovedAdminObjectIds = [Id, Guid.Empty] }, provider, "admins_unknown");
        await Refused(request with { ApprovedAdminObjectIds = null }, provider, "admins_unknown");
    }

    [Fact]
    public async Task Unblock_requires_positive_member_evidence()
    {
        var user = Member(Unblock);
        await Refused(Request(Unblock), Directory(user with { Type = M365UserType.Guest }), "user_is_guest");
        await Refused(Request(Unblock), Directory(user with { Type = M365UserType.Unknown }), "user_type_unknown");
    }

    [Fact]
    public async Task Create_requires_a_valid_name_and_a_verified_free_non_reserved_address()
    {
        var request = Request(Create);
        await Refused(request with { DisplayName = null }, Directory(), "display_name_missing");
        await Refused(request with { DisplayName = "Line\nBreak" }, Directory(), "display_name_invalid");
        await Refused(request with { TargetAddress = "admin@example.test" }, Directory(), "address_reserved");
        await Refused(request with { TargetAddress = "person@other.test" }, Directory(), "domain_not_verified");
        await Refused(request, Directory().ScriptUnknown(Tenant, FakeOperation.Domains), "domains_unknown");
        await Refused(request, Directory().ScriptUnknown(Tenant, FakeOperation.Address), "address_use_unknown");
        await Refused(request, Directory(Member(Block)), "address_in_use");
        await Refused(request, Directory().ScriptDuplicateAddress(Tenant, Address), "address_in_use");
    }

    [Theory]
    [InlineData(Block)]
    [InlineData(Unblock)]
    [InlineData(Create)]
    public async Task Invalid_input_failed_reads_and_wrong_tenant_answers_cannot_authorise_writes(string kind)
    {
        var request = Request(kind);
        await Refused(request with { TargetAddress = "invalid" }, Directory(), "address_invalid");
        await Refused(request with { CustomerId = Guid.Empty }, Directory(), "customer_invalid");
        await Refused(request with { TenantId = "" }, Directory(), "tenant_invalid");
        var reads = kind == Create ? new[] { FakeOperation.Domains, FakeOperation.Address }
            : [FakeOperation.FindUser, FakeOperation.UserState, FakeOperation.Roles, FakeOperation.Groups];
        foreach (var read in reads)
        {
            await Refused(request, Directory(Member(kind)).ScriptTimeout(Tenant, read), "provider_timeout");
            await Refused(request, Directory(Member(kind)).ScriptAnswersFrom(Tenant, OtherTenant, read), "tenant_mismatch");
        }
    }

    [Theory]
    [InlineData(Block)]
    [InlineData(Unblock)]
    [InlineData(Create)]
    public async Task Wrong_kind_customer_tenant_target_and_edited_or_stale_previews_never_send(string kind)
    {
        var request = Request(kind);
        var provider = Directory(kind == Create ? null : Member(kind));
        var writer = new FakeM365UserWriter();
        var change = Change(kind, provider, writer);
        var check = await change.CheckAsync(request, Token);
        Assert.True(check.Allowed);
        var wrongKind = request with { Kind = kind == Create ? Block : Create };
        Assert.False((await change.CheckAsync(wrongKind, Token)).Allowed);
        await Rejected(change, wrongKind, check);
        await Rejected(change, request with { CustomerId = Guid.NewGuid() }, check);
        await Rejected(change, request with { TenantId = OtherTenant }, check);
        await Rejected(change, request with { TargetAddress = "other@example.test" }, check);
        await Rejected(change, request, check with { Impact = "Edited" });
        await Rejected(Change(kind, provider, writer, Start.AddMinutes(11)), request, check);
        if (kind == Create) await Rejected(change, request with { DisplayName = "Another Name" }, check);
        Assert.Empty(writer.Calls);
    }

    [Theory]
    [InlineData(Block)]
    [InlineData(Unblock)]
    public async Task A_new_role_group_or_replacement_user_between_check_and_send_stops_the_write(string kind)
    {
        var request = Request(kind);
        var user = Member(kind);
        var writer = new FakeM365UserWriter();
        var check = await Change(kind, Directory(user), writer).CheckAsync(request, Token);
        Assert.True(check.Allowed);
        foreach (var changed in new[] { user with { Roles = ["Administrator"] }, user with { Groups = ["Role group"] },
            user with { Id = Guid.NewGuid() }, user with { Synced = null } })
        {
            var change = Change(kind, Directory(changed), writer);
            await Rejected(change, request, check);
        }
        if (kind == Block)
        {
            var change = Change(kind, Directory(user), writer);
            await Rejected(change, request with { ApprovedAdminObjectIds = [Id] }, check);
            await Rejected(change, request with { AuthorObjectId = Id }, check);
        }
        Assert.Empty(writer.Calls);
    }

    [Fact]
    public async Task A_duplicate_appearing_after_the_check_prevents_creation()
    {
        var writer = new FakeM365UserWriter();
        var change = Change(Create, Directory().ScriptDuplicateAddress(Tenant, Address, appearsAfterReads: 1), writer);
        var request = Request(Create);
        var check = await change.CheckAsync(request, Token);
        Assert.True(check.Allowed);
        await Rejected(change, request, check);
        Assert.Empty(writer.Calls);
    }

    [Theory]
    [InlineData(Block)]
    [InlineData(Unblock)]
    public async Task Only_a_confirmed_block_is_followed_by_revocation(string kind)
    {
        var request = Request(kind);
        var writer = new FakeM365UserWriter();
        var change = Change(kind, Directory(Member(kind)), writer);
        var result = await change.SendAsync(request, await change.CheckAsync(request, Token), Token);
        Assert.Equal(Tenant, result.TenantId);
        Assert.Equal(Id, result.ObjectId);
        Assert.Null(result.Warning);
        Assert.Null(result.InitialPassword);
        Assert.False(result.RevocationUnconfirmed);
        Assert.Equal(kind == Block ? ["disable", "revoke"] : new[] { "enable" }, writer.Calls.Select(c => c.Action));
        Assert.All(writer.Calls, c => { Assert.Equal(Tenant, c.TenantId); Assert.Equal(Id, c.UserId); });
    }

    [Theory]
    [InlineData(Block)]
    [InlineData(Unblock)]
    public async Task No_second_write_after_an_uncertain_or_mismatched_account_write(string kind)
    {
        var request = Request(kind);
        foreach (var answer in new Func<M365Written>[] { () => new(OtherTenant, Id), () => new(Tenant, Guid.NewGuid()),
            () => throw new M365WriteException(M365WriteFault.Unconfirmed) })
        {
            var writer = new FakeM365UserWriter { AccountAnswer = answer };
            var change = Change(kind, Directory(Member(kind)), writer);
            var check = await change.CheckAsync(request, Token);
            var error = await Assert.ThrowsAsync<M365WriteException>(() => change.SendAsync(request, check, Token));
            Assert.Equal(M365WriteFault.Unconfirmed, error.Fault);
            Assert.Single(writer.Calls);
        }
    }

    [Fact]
    public async Task Every_unconfirmed_revoke_preserves_the_confirmed_block_and_warns_about_sessions()
    {
        var request = Request(Block);
        foreach (var answer in new Func<M365Written>[] { () => new(OtherTenant, Id), () => new(Tenant, Guid.NewGuid()),
            () => throw new M365WriteException(M365WriteFault.Unconfirmed), () => throw new M365WriteException(M365WriteFault.Forbidden),
            () => throw new M365WriteException(M365WriteFault.Throttled), () => throw new OperationCanceledException() })
        {
            var writer = new FakeM365UserWriter { RevokeAnswer = answer };
            var change = Change(Block, Directory(Member(Block)), writer);
            var result = await change.SendAsync(request, await change.CheckAsync(request, Token), Token);
            Assert.True(result.RevocationUnconfirmed);
            Assert.Equal("Sign-in was blocked, but Microsoft did not confirm session revocation. Check existing sessions in Microsoft 365.", result.Warning);
            Assert.Equal(result.Warning, JsonSerializer.Deserialize<M365Written>(JsonSerializer.Serialize(result))?.Warning);
            Assert.Equal(Tenant, result.TenantId);
            Assert.Equal(Id, result.ObjectId);
            Assert.Equal(["disable", "revoke"], writer.Calls.Select(c => c.Action));
        }
    }

    [Theory]
    [InlineData(Block)]
    [InlineData(Unblock)]
    public async Task Sign_in_readback_proves_only_the_account_state_for_the_original_object(string kind)
    {
        var request = Request(kind);
        var writer = new FakeM365UserWriter();
        var user = Member(kind);
        var check = await Change(kind, Directory(user), writer).CheckAsync(request, Token);
        Task<M365ReadBack> Read(FakeUser? found) => Change(kind, Directory(found), writer).ReadBackAsync(request, check, Start, Token);
        Assert.Equal(M365ReadBack.Unknown, await Read(null));
        Assert.Equal(M365ReadBack.Unknown, await Read(user with { AccountEnabled = null }));
        Assert.Equal(M365ReadBack.Unknown, await Read(user with { Id = Guid.NewGuid(), AccountEnabled = kind == Unblock }));
        Assert.Equal(M365ReadBack.NotDone, await Read(user));
        Assert.Equal(kind == Block ? M365ReadBack.BlockedRevocationUnconfirmed : M365ReadBack.Done,
            await Read(user with { AccountEnabled = kind == Unblock }));
        Assert.Empty(writer.Calls);
    }

    [Fact]
    public async Task Password_is_complex_unique_for_each_send_and_retrievable_only_once_without_leaking_to_text_or_json()
    {
        var request = Request(Create) with { DisplayName = "  " + Name + "  " };
        var seen = new HashSet<string>();
        var requestId = Guid.NewGuid().ToString("D");
        string? submitted = null;
        M365NewUser? payload = null;
        var writer = new FakeM365UserWriter
        {
            CreateAnswer = user =>
            {
                payload = user;
                submitted = user.InitialPassword.Take();
                return new(Tenant, Id, requestId);
            }
        };
        var change = Change(Create, Directory(), writer);
        var check = await change.CheckAsync(request, Token);
        for (var i = 0; i < 128; i++)
        {
            var result = await change.SendAsync(request, check, Token);
            Assert.NotNull(payload);
            Assert.Equal(Address, payload.Address);
            Assert.Equal(Name, payload.DisplayName);
            Assert.True(payload.ForceChangePasswordNextSignIn);
            Assert.Null(payload.InitialPassword.Take());
            Assert.Equal(Id, result.ObjectId);
            Assert.Equal(requestId, result.RequestId);
            Assert.NotNull(result.InitialPassword);
            var copy = result with { };
            var audit = JsonSerializer.Serialize(new { check, request, result, writer.Calls, payload });
            var replay = JsonSerializer.Deserialize<M365Written>(JsonSerializer.Serialize(result));
            Assert.NotNull(replay);
            Assert.Null(replay.InitialPassword);
            var text = $"{payload} {payload.InitialPassword} {result} {result.InitialPassword} {check} {request}";
            var password = result.InitialPassword.Take();
            Assert.NotNull(password);
            Assert.True(password == submitted);
            Assert.Null(copy.InitialPassword!.Take());
            Assert.Null(result.InitialPassword.Take());
            Assert.True(seen.Add(password));
            Assert.True(password.Length == 24);
            Assert.True(password.Any(char.IsAsciiLetterLower) && password.Any(char.IsAsciiLetterUpper) &&
                password.Any(char.IsAsciiDigit) && password.Any(c => c is '+' or '/'));
            Assert.True(password.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/'));
            Assert.False(audit.Contains(password) || text.Contains(password));
            Assert.DoesNotContain("InitialPassword", audit);
            Assert.True(check.IsIntact);
            Assert.Equal(check.Hash, (await change.CheckAsync(request, Token)).Hash);
        }
        Assert.Equal(128, writer.Calls.Count);
        Assert.All(writer.Calls, c => { Assert.Equal(Tenant, c.TenantId); Assert.Equal("create", c.Action); });
    }

    [Fact]
    public async Task Concurrent_handover_attempts_share_one_value()
    {
        var request = Request(Create);
        var change = Change(Create, Directory(), new FakeM365UserWriter());
        var result = await change.SendAsync(request, await change.CheckAsync(request, Token), Token);
        Assert.NotNull(result.InitialPassword);
        var attempts = Enumerable.Range(0, 16).Select(_ => Task.Run(() => result.InitialPassword.Take() is not null, Token));
        Assert.Single(await Task.WhenAll(attempts), received => received);
    }

    [Fact]
    public async Task A_create_response_cannot_echo_a_password_in_a_request_id()
    {
        var writer = new FakeM365UserWriter { CreateAnswer = user => new(Tenant, Id, user.InitialPassword.Take()) };
        var change = Change(Create, Directory(), writer);
        var request = Request(Create);
        var result = await change.SendAsync(request, await change.CheckAsync(request, Token), Token);
        Assert.Null(result.RequestId);
        Assert.NotNull(result.InitialPassword?.Take());
    }

    [Fact]
    public async Task Lost_or_unusable_create_answers_discard_the_password_and_explain_reset_without_retry()
    {
        var request = Request(Create);
        foreach (var answer in new Func<M365Written>[] { () => new(OtherTenant, Id), () => new(Tenant), () => new(Tenant, Guid.Empty),
            () => throw new M365WriteException(M365WriteFault.Unconfirmed), () => throw new OperationCanceledException(),
            () => throw new InvalidOperationException("private provider text") })
        {
            M365NewUser? payload = null;
            var writer = new FakeM365UserWriter { CreateAnswer = user => { payload = user; return answer(); } };
            var change = Change(Create, Directory(), writer);
            var check = await change.CheckAsync(request, Token);
            var failure = await Assert.ThrowsAsync<M365WriteException>(() => change.SendAsync(request, check, Token));
            Assert.Equal(M365WriteFault.Unconfirmed, failure.Fault);
            Assert.Contains("reset its password", failure.Message);
            Assert.DoesNotContain("private provider text", failure.ToString());
            Assert.Null(failure.InnerException);
            Assert.Empty(failure.Data);
            Assert.NotNull(payload);
            Assert.Null(payload.InitialPassword.Take());
            Assert.Single(writer.Calls);
        }
    }

    [Fact]
    public async Task A_definite_refusal_keeps_the_fault_and_wait_but_no_writer_exception_data()
    {
        var wait = TimeSpan.FromMinutes(2);
        var error = new M365WriteException(M365WriteFault.Throttled, wait);
        error.Data["provider"] = "private provider text";
        var writer = new FakeM365UserWriter { CreateAnswer = _ => throw error };
        var change = Change(Create, Directory(), writer);
        var request = Request(Create);
        var check = await change.CheckAsync(request, Token);
        var failure = await Assert.ThrowsAsync<M365WriteException>(() => change.SendAsync(request, check, Token));
        Assert.Equal(M365WriteFault.Throttled, failure.Fault);
        Assert.Equal(wait, failure.RetryAfter);
        Assert.Empty(failure.Data);
        Assert.Single(writer.Calls);
    }

    private static FakeUser Created => new(Id, Address)
    {
        DisplayName = Name, UserPrincipalName = Address.ToUpperInvariant(), CreatedAt = Start.AddSeconds(1)
    };

    [Fact]
    public async Task A_lost_create_can_only_be_reconciled_with_matching_new_user_evidence_never_a_second_write()
    {
        var request = Request(Create);
        var provider = Directory();
        var writer = new FakeM365UserWriter
        {
            CreateAnswer = _ =>
            {
                provider.AddUser(Tenant, Created, visibleAfterReads: 1);
                throw new M365WriteException(M365WriteFault.Unconfirmed);
            }
        };
        var change = Change(Create, provider, writer);
        var check = await change.CheckAsync(request, Token);
        await Assert.ThrowsAsync<M365WriteException>(() => change.SendAsync(request, check, Token));
        var later = Change(Create, provider, writer, Start.AddHours(1));
        Assert.Equal(M365ReadBack.Unknown, await later.ReadBackAsync(request, check, Start, Token));
        Assert.Equal(M365ReadBack.Done, await later.ReadBackAsync(request, check, Start, Token));
        Assert.Single(writer.Calls);
    }

    [Fact]
    public async Task Creation_readback_needs_proof_the_address_was_free_before_and_the_found_user_matches()
    {
        var request = Request(Create);
        var writer = new FakeM365UserWriter();
        var check = await Change(Create, Directory(), writer).CheckAsync(request, Token);
        var occupied = await Change(Create, Directory(Created), writer).CheckAsync(request, Token);
        var unknown = await Change(Create, Directory().ScriptUnknown(Tenant, FakeOperation.Address), writer).CheckAsync(request, Token);
        var now = Start.AddMinutes(1);
        var later = Change(Create, Directory(Created), writer, now);
        foreach (var bad in new[] { occupied, unknown, check with { Facts = new Dictionary<string, string>() } })
            Assert.Equal(M365ReadBack.Unknown, await later.ReadBackAsync(request, bad, Start, Token));
        Assert.Equal(M365ReadBack.Unknown, await later.ReadBackAsync(request with { DisplayName = "Different" }, check, Start, Token));

        var user = Created;
        foreach (var changed in new[] { user with { Id = Guid.Empty }, user with { UserPrincipalName = null },
            user with { UserPrincipalName = "alias@example.test" }, user with { DisplayName = null },
            user with { DisplayName = "Other" }, user with { Type = M365UserType.Guest }, user with { Synced = null },
            user with { Synced = true }, user with { CreatedAt = null }, user with { CreatedAt = Start.AddTicks(-1) },
            user with { CreatedAt = Start }, user with { CreatedAt = now.AddTicks(1) } })
        {
            var read = Change(Create, Directory(changed), writer, now);
            Assert.Equal(M365ReadBack.Unknown, await read.ReadBackAsync(request, check, Start, Token));
        }
        Assert.Empty(writer.Calls);
    }

    [Theory]
    [InlineData(Block)]
    [InlineData(Unblock)]
    [InlineData(Create)]
    public async Task Readback_refuses_foreign_answers_faults_and_impossible_times(string kind)
    {
        var request = Request(kind);
        var writer = new FakeM365UserWriter();
        var check = await Change(kind, Directory(kind == Create ? null : Member(kind)), writer).CheckAsync(request, Token);
        var now = Start.AddMinutes(20);
        var found = Created with { AccountEnabled = kind != Block };
        foreach (var read in new[] { FakeOperation.FindUser, FakeOperation.UserState })
        {
            var wrong = Change(kind, Directory(found).ScriptAnswersFrom(Tenant, OtherTenant, read), writer, now);
            var failed = Change(kind, Directory(found).ScriptTimeout(Tenant, read), writer, now);
            Assert.Equal(M365ReadBack.Unknown, await wrong.ReadBackAsync(request, check, Start, Token));
            Assert.Equal(M365ReadBack.Unknown, await failed.ReadBackAsync(request, check, Start, Token));
        }
        var provider = Directory(found);
        var later = Change(kind, provider, writer, now);
        Assert.Equal(M365ReadBack.Unknown, await later.ReadBackAsync(request with { TenantId = OtherTenant }, check, Start, Token));
        Assert.Equal(M365ReadBack.Unknown, await later.ReadBackAsync(request with { CustomerId = Guid.NewGuid() }, check, Start, Token));
        Assert.Equal(M365ReadBack.Unknown, await later.ReadBackAsync(request, check, Start.AddTicks(-1), Token));
        Assert.Equal(M365ReadBack.Unknown, await later.ReadBackAsync(request, check, Start.AddMinutes(11), Token));
        Assert.Equal(M365ReadBack.Unknown, await later.ReadBackAsync(request, check, now.AddMinutes(1), Token));
        Assert.Empty(provider.Calls);
        Assert.Empty(writer.Calls);
    }
}
