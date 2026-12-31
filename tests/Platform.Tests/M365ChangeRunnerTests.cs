using Platform.Core.Modules.M365;

namespace Platform.Tests;

public sealed class M365ChangeRunnerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly Guid Sku = Guid.NewGuid(), User = Guid.NewGuid(), Customer = Guid.NewGuid();
    private static readonly string Tenant = Guid.NewGuid().ToString("D");
    private static readonly M365PreviewRequest Request = new(Customer, Tenant, "assign_license", "member@example.test", Sku);
    private readonly Guid requestId = Guid.NewGuid(), key = Guid.NewGuid();
    private readonly InMemoryM365ChangeJournal journal = new();
    private readonly Clock clock = new();
    private readonly FakeM365Provider provider = new FakeM365Provider().AddTenant(Tenant)
        .AddUser(Tenant, new(User, Request.TargetAddress))
        .AddSku(Tenant, new(Sku, "TEST", "Test license", M365SkuStatus.Enabled, 5, 0, 0, 4));
    private readonly FakeM365Writer writer;
    private readonly AssignLicenseChange assign;
    private readonly RemoveLicenseChange remove;
    private readonly M365ChangeRunner runner;

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public M365ChangeRunnerTests()
    {
        writer = new(provider);
        assign = new(provider, writer, clock, writer);
        remove = new(provider, writer, clock, writer);
        runner = new(journal, clock);
    }

    private Task<M365PreviewSnapshot> Approve() => assign.CheckAsync(Request, Token);
    private Task<M365ChangeResult> Run(M365PreviewSnapshot preview, Guid? operation = null) =>
        runner.RunAsync(requestId, operation ?? key, assign, Request, preview, Token);
    private Task<M365ChangeResult> Reconcile() =>
        new M365ChangeRunner(journal, clock).ReconcileAsync(requestId, key, Customer, Tenant, assign, Token);

    private void SetAssignments(params M365LicenseAssignment[]? assignments) =>
        provider.ReplaceUser(Tenant, provider.CurrentUser(Tenant, User) with { Assignments = assignments });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Concurrent_runs_and_a_concurrent_reconcile_cannot_overtake_a_send(bool sameKey)
    {
        var approved = await Approve();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        writer.BeforeCommit = () =>
        {
            entered.SetResult();
            return release.Task;
        };
        var first = Run(approved);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(M365ExecutionState.Sending, journal[key].Result.State);
        Assert.Equal(clock.Now, journal[key].SentAt);
        Assert.Equal(approved.Hash, journal[key].Check?.Hash);
        var second = Run(approved, sameKey ? key : Guid.NewGuid());
        var reconcile = Reconcile();
        Assert.False(second.IsCompleted);
        Assert.False(reconcile.IsCompleted);
        release.SetResult();
        var completed = await first;
        Assert.Equal(M365ExecutionState.Succeeded, completed.State);
        Assert.Equal(completed, await second);
        Assert.Equal(completed, await reconcile);
        Assert.Single(writer.Calls);
        Assert.Equal(9, provider.Calls.Count); // Two previews of four reads and one read-back.
        Assert.Equal(completed, await Run(approved));
        Assert.Equal(9, provider.Calls.Count);
    }

    [Fact]
    public async Task Keys_do_not_disclose_a_result_to_another_request_customer_or_tenant()
    {
        var approved = await Approve();
        Assert.Equal(M365ExecutionState.Succeeded, (await Run(approved)).State);
        var reads = provider.Calls.Count;
        Assert.Equal("request_mismatch", (await runner.RunAsync(Guid.NewGuid(), key, assign, Request, approved, Token)).Code);
        Assert.Equal("request_mismatch", (await runner.RunAsync(requestId, key, assign, Request with { CustomerId = Guid.NewGuid() }, approved, Token)).Code);
        Assert.Equal("request_mismatch", (await runner.ReconcileAsync(requestId, key, Customer, Guid.NewGuid().ToString(), assign, Token)).Code);
        Assert.Equal("request_mismatch", (await runner.ReconcileAsync(requestId, key, Customer, Tenant, remove, Token)).Code);
        Assert.Equal(reads, provider.Calls.Count);
        Assert.Single(writer.Calls);
    }

    [Fact]
    public async Task The_check_and_approval_must_still_agree_and_be_fresh_and_intact()
    {
        var approved = await Approve();
        clock.Now += M365PreviewSnapshot.MaxAge + TimeSpan.FromTicks(1);
        Assert.Equal("preview_stale", (await Run(approved)).Code);
        var fresh = await Approve();
        Assert.Equal("preview_changed", (await Run(fresh with { Impact = "edited" }, Guid.NewGuid())).Code);
        var foreign = await assign.CheckAsync(Request with { CustomerId = Guid.NewGuid() }, Token);
        Assert.Equal("preview_changed", (await Run(foreign, Guid.NewGuid())).Code);
        provider.UpdateSku(Tenant, Sku, s => s with { Consumed = 3 });
        Assert.Equal("preview_changed", (await Run(fresh, Guid.NewGuid())).Code);
        var now = await Approve();
        provider.ScriptForbidden(Tenant);
        Assert.Equal(M365ExecutionState.Failed, (await Run(now, Guid.NewGuid())).State);
        Assert.Equal("request_mismatch", (await runner.RunAsync(requestId, Guid.NewGuid(), remove, Request, now, Token)).Code);
        Assert.Empty(writer.Calls);
    }

    [Theory]
    [InlineData(FakeWriteFault.Throttled, "provider_throttled")]
    [InlineData(FakeWriteFault.Forbidden, "provider_forbidden")]
    [InlineData(FakeWriteFault.ConsentMissing, "consent_missing")]
    [InlineData(FakeWriteFault.NoFreeSeat, "no_free_seat")]
    [InlineData(FakeWriteFault.Rejected, "rejected")]
    public async Task A_definite_refusal_is_final_for_its_key(FakeWriteFault fault, string code)
    {
        writer.Script(fault);
        var approved = await Approve();
        var result = await Run(approved);
        Assert.Equal(M365ExecutionState.Failed, result.State);
        Assert.Equal(code, result.Code);
        Assert.Equal(fault == FakeWriteFault.Throttled ? writer.RetryAfter : (TimeSpan?)null, result.RetryAfter);
        Assert.DoesNotContain("example.test", result.Message);
        Assert.Equal(result, await Run(approved));
        Assert.Equal(result, await Reconcile());
        Assert.Single(writer.Calls);
        Assert.Empty(provider.CurrentUser(Tenant, User).Assignments!);
        Assert.Equal(M365ExecutionState.Succeeded, (await Run(approved, Guid.NewGuid())).State);
    }

    [Theory]
    [InlineData(FakeWriteFault.TimeoutBeforeCommit, M365ExecutionState.Failed)]
    [InlineData(FakeWriteFault.TimeoutAfterCommit, M365ExecutionState.Succeeded)]
    [InlineData(FakeWriteFault.WrongTenant, M365ExecutionState.Failed)]
    public async Task An_uncertain_send_blocks_every_key_until_read_back(FakeWriteFault fault, M365ExecutionState expected)
    {
        writer.Script(fault);
        var approved = await Approve();
        var uncertain = await Run(approved);
        Assert.Equal(M365ExecutionState.Unknown, uncertain.State);
        Assert.Equal(uncertain, journal[key].Result);
        Assert.Equal(uncertain, await Run(approved));
        Assert.Equal(uncertain, await Run(approved, Guid.NewGuid()));
        provider.ScriptTimeout(Tenant, FakeOperation.Assignments);
        Assert.Equal(uncertain, await Reconcile());
        clock.Now += TimeSpan.FromDays(1);
        var resolved = await Reconcile();
        Assert.Equal(expected, resolved.State);
        Assert.Equal(resolved, await Reconcile());
        Assert.Equal(resolved, await Run(approved));
        Assert.Single(writer.Calls);
        Assert.Equal(10, provider.Calls.Count);
        Assert.All(provider.Calls.Skip(8), call => Assert.Equal(FakeOperation.Assignments, call.Operation));
        Assert.Null(await assign.ProposeUndoAsync(journal[key], Token));
    }

    [Fact]
    public async Task A_lost_last_seat_is_a_refusal_and_never_changes_the_purchased_quantity()
    {
        var approved = await Approve();
        Assert.Equal("1", approved.Facts["seats_free"]);
        writer.BeforeCommit = () =>
        {
            provider.UpdateSku(Tenant, Sku, s => s with { Consumed = 5 });
            return Task.CompletedTask;
        };
        Assert.Equal("no_free_seat", (await Run(approved)).Code);
        Assert.Single(writer.Calls);
        var sku = Assert.Single((await provider.GetSkusAsync(Tenant, Token)).Value!);
        Assert.Equal(5, sku.Enabled);
        Assert.Equal(5, sku.Consumed);
        Assert.Empty(provider.CurrentUser(Tenant, User).Assignments!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancellation_or_an_unexpected_error_after_commit_cannot_leak_or_repeat(bool cancel)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var approved = await Approve();
        writer.AfterCommit = () =>
        {
            if (cancel) source.Cancel();
            else throw new InvalidOperationException("private-provider-text");
        };
        var result = await runner.RunAsync(requestId, key, assign, Request, approved, source.Token);
        Assert.Equal(M365ExecutionState.Unknown, result.State);
        Assert.DoesNotContain("private-provider-text", result.ToString());
        Assert.Equal(result, journal[key].Result);
        Assert.Equal(M365ExecutionState.Succeeded, (await Reconcile()).State);
        Assert.Single(writer.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_process_stop_after_saving_sending_is_recovered_by_reading_only(bool committed)
    {
        var approved = await Approve();
        // Simulate process loss by retaining only the durable marker, with or without a provider commit.
        await using (var claim = await journal.ClaimAsync(requestId, key, Token))
            await claim.SaveAsync(new(requestId, Request, approved, clock.Now, new(key, M365ExecutionState.Sending, "sending", "Sending.")));
        if (committed) SetAssignments(new M365LicenseAssignment(Sku, null, "Active", null));
        Assert.Equal(M365ExecutionState.Sending, (await Run(approved, Guid.NewGuid())).State);
        Assert.Equal(committed ? M365ExecutionState.Succeeded : M365ExecutionState.Failed, (await Reconcile()).State);
        Assert.Empty(writer.Calls);
        Assert.Equal(5, provider.Calls.Count);
    }

    [Fact]
    public async Task The_writer_cannot_run_without_a_successful_sending_commit()
    {
        journal.BeforeSave = _ => throw new InvalidOperationException("lost store");
        var result = await Run(await Approve());
        Assert.Equal(M365ExecutionState.Unknown, result.State);
        Assert.Empty(writer.Calls);
    }

    [Fact]
    public async Task Lost_result_commit_leaves_sending_recoverable_without_a_second_write()
    {
        journal.BeforeSave = execution =>
        {
            if (execution.Result.State != M365ExecutionState.Sending) throw new InvalidOperationException("lost store");
        };
        var approved = await Approve();
        Assert.Equal(M365ExecutionState.Unknown, (await Run(approved)).State);
        Assert.Equal(M365ExecutionState.Sending, journal[key].Result.State);
        journal.BeforeSave = null;
        Assert.Equal(M365ExecutionState.Sending, (await Run(approved)).State);
        Assert.Equal(M365ExecutionState.Succeeded, (await Reconcile()).State);
        Assert.Single(writer.Calls);
    }

    [Fact]
    public async Task A_negative_read_that_contradicts_confirmation_requires_reconciliation()
    {
        writer.AfterCommit = () => SetAssignments();
        var approved = await Approve();
        Assert.Equal(M365ExecutionState.Unknown, (await Run(approved)).State);
        Assert.Equal(M365ExecutionState.Unknown, (await Run(approved, Guid.NewGuid())).State);
        Assert.Equal(M365ExecutionState.Failed, (await Reconcile()).State);
        Assert.Single(writer.Calls);
    }

    [Fact]
    public async Task Cancellation_after_saving_the_marker_never_sends_or_retries()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var approved = await Approve();
        journal.AfterSave = e =>
        {
            if (e.Result.State == M365ExecutionState.Sending) source.Cancel();
        };
        var result = await runner.RunAsync(requestId, key, assign, Request, approved, source.Token);
        Assert.Equal(M365ExecutionState.Unknown, result.State);
        Assert.Equal(result, await Run(approved, Guid.NewGuid()));
        Assert.Equal(M365ExecutionState.Failed, (await Reconcile()).State);
        Assert.Empty(writer.Calls);
    }

    [Fact]
    public async Task An_answer_from_another_tenant_does_not_confirm_a_write()
    {
        writer.AfterCommit = () => provider.ScriptAnswersFrom(Tenant, Guid.NewGuid().ToString(), FakeOperation.Assignments);
        Assert.Equal(M365ExecutionState.Unknown, (await Run(await Approve())).State);
        Assert.Equal(M365ExecutionState.Unknown, (await Reconcile()).State);
        Assert.Single(writer.Calls);
    }

    [Fact]
    public async Task A_group_alone_is_never_proof_of_a_direct_assignment_and_errors_are_not_success()
    {
        var approved = await Approve();
        Task<M365ReadBack> Read() => assign.ReadBackAsync(Request, approved, clock.Now, Token);
        SetAssignments(new M365LicenseAssignment(Sku, Guid.NewGuid(), "Active", null));
        Assert.Equal(M365ReadBack.NotDone, await Read());
        SetAssignments(new M365LicenseAssignment(Sku, null, "Error", "CountViolation"));
        Assert.Equal(M365ReadBack.NotDone, await Read());
        SetAssignments(new M365LicenseAssignment(Sku, null, "Active", "private-provider-text"));
        Assert.Equal(M365ReadBack.Unknown, await Read());
        SetAssignments(new M365LicenseAssignment(Sku, null, null, null));
        Assert.Equal(M365ReadBack.Unknown, await Read());
        SetAssignments(new(Sku, null, "Active", null), new(Sku, null, "Active", null));
        Assert.Equal(M365ReadBack.Unknown, await Read());
        SetAssignments(null);
        Assert.Equal(M365ReadBack.Unknown, await Read());
    }

    [Fact]
    public async Task Removal_refuses_absent_group_only_and_unreadable_assignments()
    {
        var inverse = Request with { Kind = remove.Kind };
        async Task<string> Refusal(M365PreviewRequest request) =>
            Assert.Single((await remove.CheckAsync(request, Token)).Refusals).Code;
        Assert.Equal("sku_not_chosen", await Refusal(inverse with { SkuId = null }));
        Assert.Equal("user_not_found", await Refusal(inverse with { TargetAddress = "other@example.test" }));
        Assert.Equal("not_assigned", await Refusal(inverse));
        SetAssignments(new M365LicenseAssignment(Sku, Guid.NewGuid(), "Active", null));
        var group = Assert.Single((await remove.CheckAsync(inverse, Token)).Refusals);
        Assert.Equal("assigned_by_group", group.Code);
        Assert.Contains("group", group.Message);
        SetAssignments(new(Sku, null, "Active", null), new(Sku, Guid.NewGuid(), "Error", "CountViolation"));
        Assert.Equal("group_state_unknown", await Refusal(inverse));
        SetAssignments(null);
        Assert.Equal("assignments_unknown", await Refusal(inverse));
        SetAssignments(new M365LicenseAssignment(Sku, Guid.Empty, "Active", null));
        Assert.Equal("assignments_unknown", await Refusal(inverse));
        provider.ScriptAnswersFrom(Tenant, Guid.NewGuid().ToString(), FakeOperation.Assignments);
        Assert.Equal("tenant_mismatch", await Refusal(inverse));
        Assert.Empty(writer.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removal_checks_only_direct_ownership_and_preserves_groups_and_purchased_seats(bool both)
    {
        var inverse = Request with { Kind = remove.Kind };
        var direct = new M365LicenseAssignment(Sku, null, "Active", null);
        var group = direct with { AssignedByGroup = Guid.NewGuid() };
        provider.ReplaceUser(Tenant, provider.CurrentUser(Tenant, User) with
        {
            AccountEnabled = false, UsageLocation = null, Assignments = both ? [direct, group] : [direct]
        });
        provider.UpdateSku(Tenant, Sku, s => s with { Consumed = 5 });
        var approved = await remove.CheckAsync(inverse, Token);
        Assert.True(approved.Allowed);
        Assert.Contains(both ? "keeps the license through a group" : "mailbox and files", approved.Impact);
        var result = await runner.RunAsync(requestId, key, remove, inverse, approved, Token);
        Assert.Equal(M365ExecutionState.Succeeded, result.State);
        Assert.Equal("remove_license", Assert.Single(writer.Calls));
        var remaining = provider.CurrentUser(Tenant, User).Assignments!;
        if (both) Assert.Equal(group, Assert.Single(remaining));
        else Assert.Empty(remaining);
        var sku = Assert.Single((await provider.GetSkusAsync(Tenant, Token)).Value!);
        Assert.Equal(5, sku.Enabled);
        Assert.Equal(both ? 5 : 4, sku.Consumed);
    }

    [Fact]
    public async Task A_change_in_group_coverage_requires_new_removal_approval()
    {
        var inverse = Request with { Kind = remove.Kind };
        var direct = new M365LicenseAssignment(Sku, null, "Active", null);
        SetAssignments(direct, direct with { AssignedByGroup = Guid.NewGuid() });
        var approved = await remove.CheckAsync(inverse, Token);
        SetAssignments(direct);
        Assert.Equal("preview_changed", (await runner.RunAsync(requestId, key, remove, inverse, approved, Token)).Code);
        Assert.Empty(writer.Calls);
    }

    [Fact]
    public async Task Undo_is_a_separate_proposal_and_cannot_remove_a_replacement_assignment()
    {
        Assert.Equal(M365ExecutionState.Succeeded, (await Run(await Approve())).State);
        var execution = journal[key];
        var proposal = await assign.ProposeUndoAsync(execution, Token);
        Assert.NotNull(proposal);
        Assert.Equal(requestId, proposal.UndoOf);
        Assert.Equal(key, proposal.OriginalOperationKey);
        Assert.Equal(Request with { Kind = remove.Kind, AssignmentToUndo = new(User, execution.ProviderRequestId!.Value) }, proposal.Request);
        var ordinary = await remove.CheckAsync(Request with { Kind = remove.Kind }, Token);
        Assert.NotEqual(ordinary.Hash, proposal.Preview.Hash);
        var noHistory = new RemoveLicenseChange(provider, writer, clock);
        Assert.False((await noHistory.CheckAsync(proposal.Request, Token)).Allowed);
        Assert.True(proposal.Preview.Allowed);
        Assert.Equal(User.ToString("D"), proposal.Preview.Facts["user_id"]);
        Assert.Null(await assign.ProposeUndoAsync(execution with { ProviderRequestId = null }, Token));
        SetAssignments();
        Assert.Null(await assign.ProposeUndoAsync(execution, Token));
        SetAssignments(new M365LicenseAssignment(Sku, null, "Active", null));
        Assert.Null(await assign.ProposeUndoAsync(execution, Token));
        var result = await runner.RunAsync(Guid.NewGuid(), Guid.NewGuid(), remove, proposal.Request, proposal.Preview, Token);
        Assert.Equal("preview_changed", result.Code);
        Assert.Single(writer.Calls);
    }

    [Fact]
    public async Task An_approved_inverse_runs_only_as_a_new_request()
    {
        await Run(await Approve());
        var proposal = await assign.ProposeUndoAsync(journal[key], Token);
        Assert.NotNull(proposal);
        var sameRequest = await runner.RunAsync(requestId, Guid.NewGuid(), remove, proposal.Request, proposal.Preview, Token);
        Assert.Equal("request_mismatch", sameRequest.Code);
        var result = await runner.RunAsync(Guid.NewGuid(), Guid.NewGuid(), remove, proposal.Request, proposal.Preview, Token);
        Assert.Equal(M365ExecutionState.Succeeded, result.State);
        Assert.Equal(["assign_license", "remove_license"], writer.Calls);
        Assert.Empty(provider.CurrentUser(Tenant, User).Assignments!);
        Assert.Equal(M365ExecutionState.Succeeded, journal[key].Result.State);
    }
}
