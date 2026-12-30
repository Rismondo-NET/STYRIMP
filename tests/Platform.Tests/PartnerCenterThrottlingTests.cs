using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Routes;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

/// <summary>A person's request waits for Partner Center at most 10 seconds in all. Nothing here really waits.</summary>
public sealed class PartnerCenterThrottlingTests : IAsyncLifetime
{
    private readonly DatabaseFactory host = new();
    public ValueTask InitializeAsync() => host.InitializeAsync();
    public ValueTask DisposeAsync() => host.DisposeAsync();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly string[] Items = ["""{"items":[{"id":"one"}]}"""];

    /// <summary>Every timer fires at once and moves the clock by its delay.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        private readonly DateTimeOffset start;
        public ManualClock() => start = now;
        public override DateTimeOffset GetUtcNow() => now;
        public TimeSpan Waited => now - start;
        public void Advance(TimeSpan time) => now += time;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.Zero) now += dueTime;
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new Done();
        }

        private sealed class Done : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>Time moves only when the test says so, and a timer fires when the clock reaches it. Tests wait for registered timers.</summary>
    private sealed class GatedClock : TimeProvider
    {
        private readonly Lock gate = new();
        private readonly List<GatedTimer> timers = [];
        private readonly DateTimeOffset start = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        private DateTimeOffset now;
        public GatedClock() => now = start;
        public override DateTimeOffset GetUtcNow() { lock (gate) return now; }
        public TimeSpan Waited { get { lock (gate) return now - start; } }
        private int Waiting { get { lock (gate) return timers.Count(timer => timer.Due != null); } }

        /// <summary>Whether exactly this many timers are armed and not yet due.</summary>
        public bool WaitFor(int count) => SpinWait.SpinUntil(() => Waiting == count, TimeSpan.FromSeconds(10));

        public void Advance(TimeSpan time)
        {
            List<GatedTimer> due;
            lock (gate)
            {
                now += time;
                due = timers.Where(timer => timer.Due <= now).ToList();
                foreach (var timer in due) timer.Due = null;
            }
            foreach (var timer in due) timer.Fire();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new GatedTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        private sealed class GatedTimer(GatedClock clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? Due;
            public void Fire() => ThreadPool.QueueUserWorkItem(_ => callback(state));

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                bool immediate;
                lock (clock.gate)
                {
                    if (!clock.timers.Contains(this)) clock.timers.Add(this);
                    immediate = dueTime == TimeSpan.Zero;
                    Due = dueTime == Timeout.InfiniteTimeSpan || immediate ? null : clock.now + dueTime;
                }
                if (immediate) Fire();
                return true;
            }

            public void Dispose()
            {
                lock (clock.gate)
                {
                    Due = null;
                    clock.timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static HttpResponseMessage Throttled(string? retryAfter, HttpStatusCode status = HttpStatusCode.TooManyRequests)
    {
        var answer = new HttpResponseMessage(status);
        if (retryAfter != null) answer.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        return answer;
    }

    private static PartnerCenterAdapter Adapter(Func<int, HttpResponseMessage> answer, Action? onSend = null, string? writes = null)
    {
        var calls = 0;
        return PartnerCenterAdapterTests.CreateWithHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
                return Json("""{"access_token":"synthetic-token","expires_in":3600}""");
            onSend?.Invoke();
            return answer(Interlocked.Increment(ref calls));
        }, writes);
    }

    private static async Task<PartnerCenterApiException> Failure(PartnerCenterAdapter adapter) =>
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetSubscriptionsAsync("customer", Token));

    [Fact]
    public async Task A_pause_that_fits_is_waited_out_once_and_not_shortened()
    {
        var clock = new ManualClock();
        var sent = new List<TimeSpan>();
        using var adapter = Adapter(call => call == 1 ? Throttled("5") : Json(Items[0]), () => sent.Add(clock.Waited));
        using var _ = InteractiveWait.Begin(clock);

        var result = await adapter.GetSubscriptionsAsync("customer", Token);

        Assert.Single(result);
        Assert.Equal([TimeSpan.Zero, TimeSpan.FromSeconds(5)], sent);
    }

    [Theory]
    [InlineData("3600", "3600")]
    [InlineData("11", "11")]
    [InlineData("2147483647", "86400")]
    [InlineData("Fri, 31 Dec 9999 23:59:59 GMT", "86400")]
    public async Task A_pause_that_does_not_fit_answers_at_once_with_the_time_to_try_again(string header, string advised)
    {
        var clock = new ManualClock();
        var calls = 0;
        using var adapter = Adapter(_ => Throttled(header), () => calls++);
        using var _ = InteractiveWait.Begin(clock);

        var error = await Failure(adapter);

        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal(advised, error.RetryAfter);
        Assert.Equal(1, calls);
        Assert.Equal(TimeSpan.Zero, clock.Waited);
    }

    [Fact]
    public async Task A_date_header_is_waited_for_until_that_time()
    {
        var clock = new ManualClock();
        var sent = new List<TimeSpan>();
        using var adapter = Adapter(call => call == 1 ? Throttled(clock.GetUtcNow().AddSeconds(4).ToString("R")) : Json(Items[0]), () => sent.Add(clock.Waited));
        using var _ = InteractiveWait.Begin(clock);

        await adapter.GetSubscriptionsAsync("customer", Token);

        Assert.True(sent[1] >= TimeSpan.FromSeconds(4), sent[1].ToString());
        Assert.True(sent[1] <= TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Every_pause_of_one_request_uses_the_same_budget()
    {
        var clock = new ManualClock();
        var calls = 0;
        using var adapter = Adapter(_ => Throttled("6"), () => calls++);
        using var _ = InteractiveWait.Begin(clock);

        var error = await Failure(adapter);

        // 6 seconds fit, a second 6 do not fit into the 4 that are left.
        Assert.Equal(2, calls);
        Assert.Equal(TimeSpan.FromSeconds(6), clock.Waited);
        Assert.Equal("6", error.RetryAfter);
    }

    [Fact]
    public async Task Paging_does_not_get_a_new_budget_for_each_page()
    {
        var clock = new ManualClock();
        var calls = 0;
        using var adapter = Adapter(call => call switch
        {
            1 => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Items[0]), Headers = { { "MS-ContinuationToken", "next" } }
            },
            2 or 4 => Throttled("8"),
            3 => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Items[0]), Headers = { { "MS-ContinuationToken", "last" } }
            },
            _ => Json(Items[0])
        }, () => calls++);
        using var _ = InteractiveWait.Begin(clock);

        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetSubscriptionsAsync("customer", Token));

        // Page 2 waits 8 seconds and succeeds on its retry. Page 3 would need 8 more of the 2 that are left.
        Assert.Equal(TimeSpan.FromSeconds(8), clock.Waited);
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task Nothing_more_is_sent_by_the_same_request_before_the_asked_time()
    {
        var clock = new ManualClock();
        var calls = 0;
        using var adapter = Adapter(_ => Throttled("3600"), () => calls++);
        using var _ = InteractiveWait.Begin(clock, TimeSpan.FromHours(3));

        await Failure(adapter);
        var second = await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetBatchDevicesAsync("customer", "group", Token));

        Assert.Equal(1, calls);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Equal("3600", second.RetryAfter);

        // Shortly before the time the rest fits into the budget. The request is sent exactly when Microsoft said.
        clock.Advance(TimeSpan.FromSeconds(3595));
        var sent = clock.Waited;
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetBatchDevicesAsync("customer", "group", Token));
        Assert.Equal(2, calls);
        Assert.Equal(TimeSpan.FromSeconds(3600), clock.Waited);
        Assert.Equal(TimeSpan.FromSeconds(3595), sent);
    }

    [Fact]
    public async Task Parallel_reads_wait_side_by_side_and_pay_once()
    {
        var clock = new GatedClock();
        using var barrier = new Barrier(2);
        using var adapter = Adapter(call =>
        {
            if (call > 2) return Json(Items[0]);
            // Both answers arrive before either read starts waiting.
            Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(10)));
            return Throttled("8");
        });
        using var _ = InteractiveWait.Begin(clock);

        var one = Task.Run(() => adapter.GetSubscriptionsAsync("one", Token), Token);
        var two = Task.Run(() => adapter.GetSubscriptionsAsync("two", Token), Token);
        // The clock moves only after both reads wait, so neither can pay for the time the other used.
        Assert.True(clock.WaitFor(2));
        clock.Advance(TimeSpan.FromSeconds(8));
        var reads = await Task.WhenAll(one, two).WaitAsync(TimeSpan.FromSeconds(10), Token);

        Assert.All(reads, read => Assert.Single(read));
        Assert.Equal(TimeSpan.FromSeconds(8), clock.Waited);
    }

    [Fact]
    public async Task A_pause_that_another_read_extends_while_one_waits_is_waited_for_again()
    {
        var clock = new GatedClock();
        var sends = new ConcurrentQueue<(string Customer, TimeSpan At)>();
        using var slowSent = new ManualResetEventSlim();
        using var slowRelease = new ManualResetEventSlim();
        int slow = 0, quick = 0;
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
                return Json("""{"access_token":"synthetic-token","expires_in":3600}""");
            var customer = request.RequestUri.AbsolutePath.Split('/')[3];
            sends.Enqueue((customer, clock.Waited));
            if (customer == "slow" && Interlocked.Increment(ref slow) == 1)
            {
                slowSent.Set();
                Assert.True(slowRelease.Wait(TimeSpan.FromSeconds(10)));
                return Throttled("6");
            }
            return customer == "quick" && Interlocked.Increment(ref quick) == 1 ? Throttled("3") : Json(Items[0]);
        });
        using var _ = InteractiveWait.Begin(clock);

        var slowRead = Task.Run(() => adapter.GetSubscriptionsAsync("slow", Token), Token);
        Assert.True(slowSent.Wait(TimeSpan.FromSeconds(10)));
        var quickRead = Task.Run(() => adapter.GetSubscriptionsAsync("quick", Token), Token);
        Assert.True(clock.WaitFor(1));
        var lateRead = Task.Run(() => adapter.GetSubscriptionsAsync("late", Token), Token);
        Assert.True(clock.WaitFor(2));
        // The slow answer asks for 6 seconds while the others wait for 3.
        slowRelease.Set();
        Assert.True(clock.WaitFor(3));
        clock.Advance(TimeSpan.FromSeconds(3));
        // Neither waiting read may send now. Both wait for the new time.
        Assert.True(clock.WaitFor(3));
        clock.Advance(TimeSpan.FromSeconds(3));
        await Task.WhenAll(slowRead, quickRead, lateRead).WaitAsync(TimeSpan.FromSeconds(10), Token);

        Assert.Equal(TimeSpan.FromSeconds(6), Assert.Single(sends, send => send.Customer == "late").At);
        Assert.All(sends.Skip(2), send => Assert.Equal(TimeSpan.FromSeconds(6), send.At));
    }

    [Fact]
    public async Task A_pause_that_arrives_while_the_sign_in_runs_is_waited_for_before_sending()
    {
        var clock = new GatedClock();
        var sends = new ConcurrentQueue<(string Customer, TimeSpan At)>();
        using var firstSent = new ManualResetEventSlim();
        using var firstRelease = new ManualResetEventSlim();
        using var secondSigningIn = new ManualResetEventSlim();
        using var secondRelease = new ManualResetEventSlim();
        int tokens = 0, first = 0;
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref tokens) == 2)
                {
                    secondSigningIn.Set();
                    Assert.True(secondRelease.Wait(TimeSpan.FromSeconds(10)));
                }
                // Too short to be kept, so every read signs in.
                return Json("""{"access_token":"synthetic-token","expires_in":299}""");
            }
            var customer = request.RequestUri.AbsolutePath.Split('/')[3];
            sends.Enqueue((customer, clock.Waited));
            if (customer == "first" && Interlocked.Increment(ref first) == 1)
            {
                firstSent.Set();
                Assert.True(firstRelease.Wait(TimeSpan.FromSeconds(10)));
                return Throttled("5");
            }
            return Json(Items[0]);
        });
        using var _ = InteractiveWait.Begin(clock);

        var firstRead = Task.Run(() => adapter.GetSubscriptionsAsync("first", Token), Token);
        Assert.True(firstSent.Wait(TimeSpan.FromSeconds(10)));
        var secondRead = Task.Run(() => adapter.GetSubscriptionsAsync("second", Token), Token);
        Assert.True(secondSigningIn.Wait(TimeSpan.FromSeconds(10)));
        firstRelease.Set();
        Assert.True(clock.WaitFor(1));
        secondRelease.Set();
        // The second read has its token and must now wait for the 5 seconds that the first answer asked for.
        Assert.True(clock.WaitFor(2));
        clock.Advance(TimeSpan.FromSeconds(5));
        await Task.WhenAll(firstRead, secondRead).WaitAsync(TimeSpan.FromSeconds(10), Token);

        Assert.Equal(TimeSpan.FromSeconds(5), Assert.Single(sends, send => send.Customer == "second").At);
    }

    [Fact]
    public async Task A_pause_that_ends_after_the_deadline_is_not_waited_for()
    {
        var clock = new ManualClock();
        var calls = 0;
        using var adapter = Adapter(_ => Throttled("8"), () => calls++);
        using var _ = InteractiveWait.Begin(clock, TimeSpan.FromSeconds(5));

        var error = await Failure(adapter);

        // 8 seconds fit into the 10 of the budget, but not into the 5 that the request has left.
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal("8", error.RetryAfter);
        Assert.Equal(1, calls);
        Assert.Equal(TimeSpan.Zero, clock.Waited);
    }

    [Fact]
    public async Task A_visitor_waits_for_the_shared_customer_list_only_as_long_as_its_request_allows()
    {
        var clock = new GatedClock();
        var pending = new TaskCompletionSource<IReadOnlyCollection<PartnerCenterCustomer>>();
        host.PartnerCenter.Customers = token => pending.Task.WaitAsync(token);
        using var scope = host.Factory.Services.CreateScope();
        var adapter = scope.ServiceProvider.GetRequiredService<IPartnerCenterAdapter>();
        var cache = ActivatorUtilities.CreateInstance<CustomerDiscoveryCache>(host.Factory.Services);
        var before = host.PartnerCenter.Calls.Count;
        var read = cache.ReadAsync(adapter, Token);
        using var _ = InteractiveWait.Begin(clock, TimeSpan.FromSeconds(30));

        var waiting = cache.ReadAsync(adapter, Token);
        Assert.True(clock.WaitFor(1));
        clock.Advance(TimeSpan.FromSeconds(31));
        var error = await Assert.ThrowsAsync<PartnerCenterApiException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10), Token));

        Assert.Equal("Partner Center did not answer in time.", error.Message);
        // The visitor that left does not cancel the read that others may wait for.
        pending.SetResult([]);
        Assert.Empty((await read).Customers);
        Assert.Equal(before + 1, host.PartnerCenter.Calls.Count);
    }

    [Fact]
    public async Task A_visitor_who_waited_for_the_shared_read_does_not_get_a_new_full_time_for_its_own()
    {
        var clock = new GatedClock();
        var pending = new TaskCompletionSource<IReadOnlyCollection<PartnerCenterCustomer>>();
        host.PartnerCenter.Customers = token => pending.Task.WaitAsync(token);
        using var scope = host.Factory.Services.CreateScope();
        var failing = scope.ServiceProvider.GetRequiredService<IPartnerCenterAdapter>();
        var sent = 0;
        using var real = PartnerCenterAdapterTests.CreateWithHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
                return Json("""{"access_token":"synthetic-token","expires_in":3600}""");
            Interlocked.Increment(ref sent);
            return Throttled("8");
        });
        var cache = ActivatorUtilities.CreateInstance<CustomerDiscoveryCache>(host.Factory.Services);
        var first = cache.ReadAsync(failing, Token);
        using var _ = InteractiveWait.Begin(clock, TimeSpan.FromSeconds(20));

        var second = cache.ReadAsync(real, Token);
        Assert.True(clock.WaitFor(1));
        clock.Advance(TimeSpan.FromSeconds(15));
        pending.SetException(new InvalidOperationException("synthetic"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        var error = await Assert.ThrowsAsync<PartnerCenterApiException>(() => second.WaitAsync(TimeSpan.FromSeconds(10), Token));

        // 5 seconds are left, so a pause of 8 is not waited for. A new budget of four minutes would wait for it.
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal("8", error.RetryAfter);
        Assert.Equal(1, sent);
        Assert.Equal(TimeSpan.FromSeconds(15), clock.Waited);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("soon")]
    [InlineData("-5")]
    [InlineData("99999999999999")]
    public async Task A_missing_or_invalid_header_gets_the_short_pauses_and_then_the_default_advice(string? header)
    {
        var clock = new ManualClock();
        var calls = 0;
        using var adapter = Adapter(_ => Throttled(header), () => calls++);
        using var _ = InteractiveWait.Begin(clock);

        var error = await Failure(adapter);

        // 1, 2 and 4 seconds fit. The 8 that would follow do not.
        Assert.Equal(4, calls);
        Assert.Equal(TimeSpan.FromSeconds(7), clock.Waited);
        // Microsoft named no time, so none is passed on. The answer for the person applies the one minute default.
        Assert.Null(error.RetryAfter);
    }

    [Fact]
    public async Task A_date_in_the_past_names_no_time_and_is_treated_like_a_missing_header()
    {
        var clock = new ManualClock();
        var calls = 0;
        using var adapter = Adapter(_ => Throttled(clock.GetUtcNow().AddHours(-1).ToString("R")), () => calls++);
        using var _ = InteractiveWait.Begin(clock);

        var error = await Failure(adapter);

        Assert.Equal(4, calls);
        Assert.Null(error.RetryAfter);
    }

    [Fact]
    public async Task A_failing_server_and_a_lost_connection_also_count_against_the_budget()
    {
        var clock = new ManualClock();
        var calls = 0;
        using var adapter = Adapter(call => call == 3 ? Json(Items[0]) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), () => calls++);
        using (InteractiveWait.Begin(clock))
        {
            await adapter.GetSubscriptionsAsync("customer", Token);
            Assert.Equal(TimeSpan.FromSeconds(3), clock.Waited);
        }

        var lost = new ManualClock();
        var attempts = 0;
        using var broken = Adapter(_ => throw new HttpRequestException("synthetic"), () => attempts++);
        using var _ = InteractiveWait.Begin(lost);
        var error = await Failure(broken);
        Assert.Equal(4, attempts);
        Assert.Equal(TimeSpan.FromSeconds(7), lost.Waited);
        Assert.Equal("Partner Center could not be reached.", error.Message);
    }

    [Fact]
    public async Task A_request_ends_at_its_overall_limit_even_if_every_pause_fits()
    {
        var clock = new ManualClock();
        var calls = 0;
        using var adapter = Adapter(_ => Throttled("1"), () => { calls++; clock.Advance(TimeSpan.FromSeconds(40)); });
        using var _ = InteractiveWait.Begin(clock, TimeSpan.FromSeconds(60));

        var error = await Failure(adapter);

        // The second slow answer ends the request. No third attempt is started.
        Assert.Equal(2, calls);
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
    }

    [Fact]
    public async Task A_request_whose_time_is_up_sends_nothing()
    {
        var clock = new ManualClock();
        var calls = 0;
        using var adapter = Adapter(_ => Json(Items[0]), () => calls++);
        using var _ = InteractiveWait.Begin(clock, TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(6));

        var error = await Failure(adapter);

        Assert.Equal(0, calls);
        Assert.Equal("Partner Center did not answer in time.", error.Message);
        Assert.Null(error.StatusCode);
    }

    [Fact]
    public async Task A_browser_that_goes_away_ends_the_pause()
    {
        var clock = new ManualClock();
        using var browser = new CancellationTokenSource();
        var calls = 0;
        using var adapter = Adapter(_ => Throttled("5"), () => { calls++; browser.Cancel(); });
        using var _ = InteractiveWait.Begin(clock);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.GetSubscriptionsAsync("customer", browser.Token));

        Assert.Equal(1, calls);
        Assert.Equal(TimeSpan.Zero, clock.Waited);
    }

    [Fact]
    public async Task A_change_is_never_retried_inside_a_request()
    {
        var clock = new ManualClock();
        var calls = 0;
        using var adapter = Adapter(_ => Throttled("1"), () => calls++, writes: "true");
        using var _ = InteractiveWait.Begin(clock);

        var result = await adapter.DeleteDeviceAsync("customer", "group", "device", Token);

        Assert.Equal(HttpStatusCode.TooManyRequests, result.StatusCode);
        Assert.Equal(1, calls);
        Assert.Equal(TimeSpan.Zero, clock.Waited);
    }

    [Fact]
    public async Task A_throttled_customer_check_keeps_the_time_to_try_again()
    {
        var clock = new ManualClock();
        using var adapter = Adapter(_ => Throttled("125"));
        using var _ = InteractiveWait.Begin(clock);

        var result = await adapter.GetCustomerByTenantAsync("tenant", Token);

        Assert.True(result.IsThrottled);
        Assert.True(result.IsTransientError);
        Assert.Equal("125", result.RetryAfter);
        var error = Assert.Throws<CustomerVerificationUnavailableException>(() => CustomerVerification.RequirePartnerCenterId(result));
        Assert.Equal("125", error.RetryAfter);
        Assert.Equal("Partner Center is busy. Try again in about 3 minutes. The customer was not created.", error.Message);
    }

    [Fact]
    public async Task A_503_that_names_a_time_is_throttling_for_a_person()
    {
        var clock = new ManualClock();
        var calls = 0;
        using var adapter = Adapter(_ => Throttled("3600", HttpStatusCode.ServiceUnavailable), () => calls++);
        using var _ = InteractiveWait.Begin(clock);

        var error = await Failure(adapter);

        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal("3600", error.RetryAfter);
        Assert.Equal(1, calls);
        Assert.Equal(TimeSpan.Zero, clock.Waited);
    }

    [Fact]
    public async Task A_503_that_names_a_short_time_is_waited_for_and_a_503_without_one_stays_a_failure()
    {
        var clock = new ManualClock();
        var sent = new List<TimeSpan>();
        using (var adapter = Adapter(call => call == 1 ? Throttled("5", HttpStatusCode.ServiceUnavailable) : Json(Items[0]), () => sent.Add(clock.Waited)))
        using (InteractiveWait.Begin(clock))
        {
            Assert.Single(await adapter.GetSubscriptionsAsync("customer", Token));
            Assert.Equal([TimeSpan.Zero, TimeSpan.FromSeconds(5)], sent);
        }

        using var failing = Adapter(_ => Throttled(null, HttpStatusCode.ServiceUnavailable));
        using var _ = InteractiveWait.Begin(new ManualClock());
        var error = await Failure(failing);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Null(error.RetryAfter);
    }

    [Fact]
    public async Task A_503_from_the_sign_in_is_throttling_and_the_sign_in_is_not_tried_again_before_the_time()
    {
        var clock = new ManualClock();
        int tokens = 0, sends = 0;
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
            {
                tokens++;
                return Throttled("3600", HttpStatusCode.ServiceUnavailable);
            }
            sends++;
            return Json(Items[0]);
        });
        using var _ = InteractiveWait.Begin(clock);

        var first = await Failure(adapter);
        var second = await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetBatchDevicesAsync("customer", "group", Token));
        var lookup = await adapter.GetCustomerByTenantAsync("tenant", Token);

        Assert.All([first, second], error => Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode));
        Assert.All([first, second], error => Assert.Equal("3600", error.RetryAfter));
        Assert.Equal(1, tokens);
        Assert.Equal(0, sends);
        Assert.Equal(TimeSpan.Zero, clock.Waited);
        Assert.True(lookup.IsThrottled);
        Assert.False(lookup.IsCredentialRejected);
        Assert.Equal("3600", lookup.RetryAfter);
    }

    [Fact]
    public async Task A_customer_check_that_gets_a_503_with_a_time_is_throttled_and_a_408_is_not_a_refusal()
    {
        using var unavailable = Adapter(_ => Throttled("3600", HttpStatusCode.ServiceUnavailable));
        using (InteractiveWait.Begin(new ManualClock()))
        {
            var result = await unavailable.GetCustomerByTenantAsync("tenant", Token);
            Assert.True(result.IsThrottled);
            Assert.True(result.IsTransientError);
            Assert.Equal("3600", result.RetryAfter);
        }

        // A timeout says nothing about the customer, so it must not end as "not registered".
        using var timeout = Adapter(_ => new HttpResponseMessage(HttpStatusCode.RequestTimeout));
        var late = await timeout.GetCustomerByTenantAsync("tenant", Token);
        Assert.True(late.IsTransientError);
        Assert.False(late.IsCustomer);
    }

    [Fact]
    public async Task A_known_customer_still_signs_in_while_Partner_Center_is_throttled()
    {
        var customer = await host.AddCustomerAsync("Customer.Viewer", c => c.PcLastVerifiedAt = DateTimeOffset.UtcNow.AddDays(-2));
        host.PartnerCenter.Tenants[customer.Customer.TenantId] = new PartnerCenterCustomerResult { IsTransientError = true, IsThrottled = true, RetryAfter = "3600" };

        var answer = await customer.Client.PostAsync("/api/auth/sync-login", null, Token);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var stored = await host.UseDatabaseAsync(db => db.Customers.SingleAsync(c => c.Id == customer.Customer.Id, Token));
        Assert.True(stored.PcLastVerifiedAt < DateTimeOffset.UtcNow.AddDays(-1));
    }

    [Theory]
    [InlineData(0, "in a few seconds")]
    [InlineData(30, "in about 30 seconds")]
    [InlineData(61, "in about a minute")]
    [InlineData(125, "in about 3 minutes")]
    [InlineData(3000, "in about 50 minutes")]
    [InlineData(3600, "in about an hour")]
    [InlineData(3601, "in about 2 hours")]
    [InlineData(100000000, "in about 24 hours")]
    public void The_message_names_the_time_in_plain_words(int seconds, string words) =>
        Assert.Equal($"Partner Center is busy. Try again {words}.", RetryAdvice.BusyMessage(TimeSpan.FromSeconds(seconds)));

    [Theory]
    [InlineData(null, "60")]
    [InlineData("", "60")]
    [InlineData("later", "60")]
    [InlineData("0", "1")]
    [InlineData("90", "90")]
    [InlineData("999999999", "86400")]
    [InlineData("Mon, 01 Jan 2001 00:00:00 GMT", "60")]
    public void Any_header_becomes_a_bounded_number_of_seconds(string? header, string seconds) =>
        Assert.Equal(seconds, RetryAdvice.Seconds(header));

    [Fact]
    public async Task Sign_in_of_a_new_organisation_says_when_to_try_again_instead_of_failing()
    {
        await host.UseDatabaseAsync(db => db.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(a => a.NewGuests, true), Token));
        var tenant = Guid.NewGuid().ToString("D");
        host.PartnerCenter.Tenants[tenant] = new PartnerCenterCustomerResult { IsTransientError = true, IsThrottled = true, RetryAfter = "3600" };
        var client = host.CreateClient(Guid.NewGuid().ToString("D"), tenant, "Customer.Viewer");

        var answer = await client.PostAsync("/api/auth/sync-login", null, Token);

        Assert.Equal(HttpStatusCode.TooManyRequests, answer.StatusCode);
        Assert.Equal("3600", Assert.Single(answer.Headers.GetValues("Retry-After")));
        Assert.Equal("Partner Center is busy. Try again in about an hour.", (await answer.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("message").GetString());
        Assert.False(await host.UseDatabaseAsync(db => db.Customers.AnyAsync(c => c.TenantId == tenant, Token)));
    }

    [Theory]
    [InlineData("/api/v1/admin/customers/verify")]
    [InlineData("/api/admin/customers")]
    public async Task Adding_a_customer_during_a_throttle_says_when_to_try_again(string path)
    {
        var tenant = Guid.NewGuid().ToString("D");
        host.PartnerCenter.Tenants[tenant] = new PartnerCenterCustomerResult { IsTransientError = true, IsThrottled = true, RetryAfter = "125" };
        var admin = await host.AddPartnerAsync();

        var answer = await admin.PostAsJsonAsync(path, new { tenantId = tenant, name = "Synthetic" }, Token);

        Assert.Equal(HttpStatusCode.TooManyRequests, answer.StatusCode);
        Assert.Equal("125", Assert.Single(answer.Headers.GetValues("Retry-After")));
        var message = (await answer.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("message").GetString();
        Assert.Equal("Partner Center is busy. Try again in about 3 minutes. The customer was not created.", message);
        Assert.False(await host.UseDatabaseAsync(db => db.Customers.AnyAsync(c => c.TenantId == tenant, Token)));
    }

    [Theory]
    [InlineData("3600", "3600", "about an hour")]
    [InlineData(null, "60", "about a minute")]
    [InlineData("Mon, 01 Jan 2001 00:00:00 GMT", "60", "about a minute")]
    [InlineData("2147483647", "86400", "about 24 hours")]
    public async Task The_customer_list_names_the_wait_whatever_the_provider_sent(string? header, string seconds, string words)
    {
        var admin = await host.AddPartnerAsync();
        host.PartnerCenter.Customers = _ => throw new PartnerCenterApiException("private text", "private text", HttpStatusCode.TooManyRequests, header);

        var answer = await admin.GetAsync("/api/v1/admin/customers/partner-center", Token);

        Assert.Equal(HttpStatusCode.TooManyRequests, answer.StatusCode);
        Assert.Equal(seconds, Assert.Single(answer.Headers.GetValues("Retry-After")));
        Assert.Equal($"Partner Center is busy. Try again in {words}.", (await answer.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("/api/v1/customers/{0}/devices/autopilot/device-groups")]
    [InlineData("/api/v1/admin/customers/{0}/devices/autopilot/device-groups")]
    public async Task Device_groups_during_a_throttle_answer_429_with_the_wait_and_not_502(string path)
    {
        var customer = await host.AddCustomerAsync();
        var admin = await host.AddPartnerAsync();
        host.PartnerCenter.OnDeviceBatches[customer.Customer.PartnerCenterId] = () =>
            throw new PartnerCenterApiException("private text", "private text", HttpStatusCode.TooManyRequests, "125");
        var client = path.Contains("/admin/") ? admin : customer.Client;

        var answer = await client.GetAsync(string.Format(path, customer.Customer.Id), Token);

        Assert.Equal(HttpStatusCode.TooManyRequests, answer.StatusCode);
        Assert.Equal("125", Assert.Single(answer.Headers.GetValues("Retry-After")));
        var body = await answer.Content.ReadAsStringAsync(Token);
        Assert.Contains("Partner Center is busy. Try again in about 3 minutes.", body);
        Assert.DoesNotContain("private text", body);
    }
}
