using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class LicenseSeatDirectoryTests
{
    private static readonly SeatRequest Request = new(Guid.NewGuid(),
        new(new(Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(), Guid.NewGuid(), SeatAction.Assign));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Timeout_requires_read_back_before_retry(bool applied)
    {
        var fake = new DirectoryFake(Request.Target, SeatWriteStatus.Uncertain, applied);
        var token = TestContext.Current.CancellationToken;
        Assert.Equal(SeatWriteStatus.Uncertain, (await fake.ApplyAsync(Request, token)).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fake.ApplyAsync(Request, token));
        var read = await fake.ReadAsync(Request.Target, token);
        Assert.Equal(applied, read.Assignments!.Value.Any(a => a.SkuId == Request.Target.SkuId));
        if (!applied)
            Assert.Equal(SeatWriteStatus.Applied, (await fake.ApplyAsync(Request, token)).Status);
        Assert.Equal(applied ? 1 : 2, fake.Attempts);
        Assert.Equal(SeatWriteStatus.Applied, (await fake.ApplyAsync(Request, token)).Status);
        Assert.Equal(1, fake.Changes);
    }

    [Fact]
    public async Task Partial_failure_stays_unresolved_even_if_the_assignment_appears()
    {
        var fake = new DirectoryFake(Request.Target, SeatWriteStatus.Partial);
        var token = TestContext.Current.CancellationToken;
        Assert.Equal(SeatWriteStatus.Partial, (await fake.ApplyAsync(Request, token)).Status);
        var read = await fake.ReadAsync(Request.Target, token);
        Assert.Single(read.Assignments!.Value);
        Assert.Null(read.HasPlanConflict!.Value);
        Assert.Equal(SeatWriteStatus.Partial, (await fake.ApplyAsync(Request, token)).Status);
        Assert.Equal(1, fake.Attempts);
    }

    [Fact]
    public async Task Throttling_respects_retry_after_and_keys_cannot_be_rebound()
    {
        var fake = new DirectoryFake(Request.Target, SeatWriteStatus.Throttled);
        var token = TestContext.Current.CancellationToken;
        var result = await fake.ApplyAsync(Request, token);
        Assert.Equal(TimeSpan.FromSeconds(30), result.RetryAfter);
        Assert.Equal(result, await fake.ApplyAsync(Request, token));
        Assert.Equal(1, fake.Attempts);
        Assert.Equal(0, fake.Changes);
        fake.Now += result.RetryAfter!.Value;
        Assert.Equal(SeatWriteStatus.Applied, (await fake.ApplyAsync(Request, token)).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fake.ApplyAsync(Request with
        {
            Target = Request.Target with { Action = SeatAction.Remove }
        }, token));
    }

    // One target and one scripted first response. Reads are authoritative in this fake.
    private sealed class DirectoryFake(SeatTarget target, SeatWriteStatus first, bool appliedOnTimeout = false)
        : ILicenseSeatDirectory
    {
        private readonly Dictionary<Guid, SeatWriteResult> results = [];
        private Guid? uncertain;
        private DateTimeOffset retryAt;
        private bool assigned = target.Action == SeatAction.Remove;
        private readonly Guid plan = Guid.NewGuid();
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public int Attempts { get; private set; }
        public int Changes { get; private set; }

        public Task<SeatDirectoryRead> ReadAsync(SeatTarget key, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (key != target) throw new InvalidOperationException();
            if (uncertain is Guid id && assigned == (target.Action == SeatAction.Assign))
                results[id] = new(SeatWriteStatus.Applied);
            uncertain = null;
            var partial = results.Values.Any(r => r.Status == SeatWriteStatus.Partial);
            return Task.FromResult(new SeatDirectoryRead(new(target, Now, new(true, "Member", "US", false)),
                new(target, Now, false), new(target, Now, assigned ? [new(target.SkuId, false)] : []),
                new(target, Now, new(1, 0, assigned ? 1 : 0, [plan])), new(target, Now, partial ? null : false)));
        }

        public Task<SeatWriteResult> ApplyAsync(SeatRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Target != target || uncertain.HasValue) throw new InvalidOperationException();
            if (results.TryGetValue(request.Id, out var saved)) return Task.FromResult(saved);
            if (Now < retryAt) return Task.FromResult(new SeatWriteResult(SeatWriteStatus.Throttled, retryAt - Now));

            var status = ++Attempts == 1 ? first : SeatWriteStatus.Applied;
            if (status == SeatWriteStatus.Throttled)
            {
                retryAt = Now.AddSeconds(30);
                return Task.FromResult(new SeatWriteResult(status, retryAt - Now));
            }

            var result = new SeatWriteResult(status);
            if (status == SeatWriteStatus.Uncertain)
            {
                uncertain = request.Id;
                if (!appliedOnTimeout) return Task.FromResult(result);
            }
            else results[request.Id] = result;

            assigned = target.Action == SeatAction.Assign;
            Changes++;
            return Task.FromResult(result);
        }
    }
}
