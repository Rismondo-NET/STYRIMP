using System.Globalization;
using System.Text;
using Platform.API.Services.Notifications;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;
using static Platform.API.Services.Notifications.LicenseNoticePlanner;

namespace Platform.Tests;

public sealed class LicenseNoticeTests
{
    private static readonly DateTimeOffset Now = Utc("2027-03-20T12:00:00Z");
    private static readonly Uri Console = new("https://console.example.test");
    private static DateTimeOffset Utc(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);

    private static LicenseNoticeInventory Inventory(DateTimeOffset now, int? days = null, DateTimeOffset? until = null,
        EndOfTerm? action = null)
    {
        var customer = new Customer
        {
            Id = Guid.NewGuid(), Name = "Example", AllowedModules = ["licenses"],
            LicensesLastSyncSuccessAt = now, LicensesLastSyncStatus = "success"
        };
        var lastDay = SubscriptionDates.LocalDate(now).AddDays(days ?? 0);
        var item = new LicenseSubscription
        {
            CustomerId = customer.Id, PartnerCenterSubscriptionId = Guid.NewGuid().ToString(), LastSeenAt = now,
            FriendlyName = "Office", Status = "active", Quantity = 99,
            CommitmentEndAt = days == null ? null : new DateTimeOffset(lastDay.ToDateTime(new TimeOnly(23, 59, 59)), TimeSpan.Zero),
            RawPayload = until == null ? null : $$"""{"cancellationAllowedUntilDate":"{{until:O}}"}"""
        };
        return new(customer, [item], [], action == null ? [] :
            [new(customer.Id, item.PartnerCenterSubscriptionId, lastDay, now, action)]);
    }

    private static LicenseNoticePlan Run(LicenseNoticeInventory input, DateTimeOffset? at = null, params LicenseNoticeKey[] keys) =>
        Plan(input, at ?? Now, keys.ToHashSet());

    private static NotificationMessage Mail(params LicenseNotice[] notices) =>
        Assert.Single(LicenseNoticeDigest.Compose(notices, ["staff@example.test"], Console)).Value;

    [Theory]
    [InlineData(-1, null)]
    [InlineData(0, "0d")]
    [InlineData(1, "1d")]
    [InlineData(2, "7d")]
    [InlineData(7, "7d")]
    [InlineData(8, "30d")]
    [InlineData(30, "30d")]
    [InlineData(31, null)]
    public void Catch_up_only_the_most_urgent_term_stage(int days, string? stage)
    {
        var input = Inventory(Now, days, action: new("renew"));
        var result = Run(input);
        if (stage == null) { Assert.Empty(result.Due); return; }
        var notice = Assert.Single(result.Due);
        Assert.Equal("renewal", notice.Key.Kind);
        Assert.Equal(stage, notice.Key.Stage);
        Assert.Empty(Run(input, Now, notice.Key).Due);
        Assert.Empty(Run(input, Now, notice.Key with { Stage = "0d" }).Due);
        Assert.Single(Run(input, Now, notice.Key with { CustomerId = Guid.NewGuid() }).Due);
        Assert.Single(Run(input, Now, notice.Key with { SubscriptionId = "other" }).Due);
    }

    [Theory]
    [InlineData(-1, null)]
    [InlineData(0, null)]
    [InlineData(1, "24h")]
    [InlineData(86400, "24h")]
    [InlineData(86401, "48h")]
    [InlineData(172800, "48h")]
    [InlineData(172801, null)]
    public void Window_is_open_until_the_exact_instant(int seconds, string? stage)
    {
        var input = Inventory(Now, until: Now.AddSeconds(seconds));
        var result = Run(input);
        if (stage == null) { Assert.Empty(result.Due); return; }
        var notice = Assert.Single(result.Due);
        Assert.Equal("return_window", notice.Key.Kind);
        Assert.Equal(stage, notice.Key.Stage);
        Assert.Empty(Run(input, Now, notice.Key).Due);
        Assert.Empty(Run(input, Now, notice.Key with { Stage = "24h" }).Due);
        Assert.DoesNotContain("99", Mail(notice).Body);
    }

    [Fact]
    public void Occurrences_use_the_inclusive_UTC_day_and_the_exact_UTC_instant()
    {
        var now = Utc("2027-12-30T12:00:00Z");
        var input = Inventory(now, 1, now.AddHours(25));
        var first = Run(input, now).Due;
        var keys = first.Select(n => n.Key).ToArray();
        Assert.Equal(2, keys.Length);
        Assert.Contains(keys, k => k.Occurrence == "2027-12-31" && k.Stage == "1d");
        Assert.Contains(keys, k => k.Occurrence == "2027-12-31T13:00:00.0000000Z" && k.Stage == "48h");
        var item = input.Subscriptions[0];
        item.PartnerCenterSubscriptionId = Guid.Parse(item.PartnerCenterSubscriptionId).ToString("N").ToUpperInvariant();
        item.RawPayload = """{"cancellationAllowedUntilDate":"2027-12-31T14:00:00+01:00"}""";
        Assert.Empty(Run(input, now, keys).Due);
        var next = Run(input, now.AddHours(12), keys).Due;
        Assert.Contains(next, n => n.Key.Stage == "0d");
        Assert.Contains(next, n => n.Key.Stage == "24h");
        Assert.Contains("Last day of term 31.12.2027", Mail(next.ToArray()).Body);
        item.CommitmentEndAt = item.CommitmentEndAt!.Value.AddDays(1);
        item.RawPayload = """{"cancellationAllowedUntilDate":"2027-12-31T14:00:01+01:00"}""";
        Assert.Equal(2, Run(input, now, keys).Due.Count);
    }

    [Theory]
    [InlineData("2027-03-27T23:00:00Z", "2027-03-28T01:30:00Z", "28.03.2027 03:30 (UTC+02:00)")]
    [InlineData("2027-10-30T22:00:00Z", "2027-10-31T00:30:00Z", "31.10.2027 02:30 (UTC+02:00)")]
    [InlineData("2027-10-30T22:00:00Z", "2027-10-31T01:30:00Z", "31.10.2027 02:30 (UTC+01:00)")]
    [InlineData("2027-02-27T23:00:00Z", "2027-02-28T23:30:00Z", "01.03.2027 00:30 (UTC+01:00)")]
    public void Term_stages_change_at_Vienna_midnight_and_windows_use_elapsed_hours(string midnight, string until, string display)
    {
        var now = Utc(midnight);
        var input = Inventory(now.AddSeconds(-1), 1, Utc(until));
        Assert.Contains(Run(input, now.AddSeconds(-1)).Due, n => n.Key.Stage == "1d");
        var notices = Run(input, now).Due;
        Assert.Contains(notices, n => n.Key.Stage == "0d");
        Assert.Contains(display, Mail(notices.ToArray()).Body);
        var boundary = Utc(until).AddHours(-24);
        var window = Inventory(boundary.AddSeconds(-1), until: Utc(until));
        Assert.Equal("48h", Assert.Single(Run(window, boundary.AddSeconds(-1)).Due).Key.Stage);
        Assert.Equal("24h", Assert.Single(Run(window, boundary).Due).Key.Stage);
    }

    [Fact]
    public void Disabled_customers_and_unreliable_inventory_have_distinct_results_and_no_mail()
    {
        var input = Inventory(Now, 1, Now.AddHours(20), new("change", 4));
        var queued = Run(input).Due;
        Assert.Equal(2, queued.Count);
        void Check(LicenseNoticeSync expected)
        {
            var result = Run(input);
            Assert.Equal(expected, result.Sync);
            Assert.Empty(result.Due);
            Assert.All(queued, n => Assert.Equal(LicenseNoticeValidity.Obsolete, Recheck(n, input, Now)));
        }
        var customer = input.Customer;
        customer.Status = "suspended";
        Check(LicenseNoticeSync.Disabled);
        customer.Status = "active";
        customer.AllowedModules = ["azure"];
        Check(LicenseNoticeSync.Disabled);
        customer.AllowedModules = ["licenses"];
        customer.LicensesSyncEnabled = false;
        Check(LicenseNoticeSync.Disabled);
        customer.LicensesSyncEnabled = true;
        customer.LicensesLastSyncStatus = "failed";
        Check(LicenseNoticeSync.Failed);
        customer.LicensesLastSyncStatus = "success";
        customer.LicensesLastSyncSuccessAt = null;
        Check(LicenseNoticeSync.Unchecked);
        customer.LicensesLastSyncSuccessAt = Now.AddTicks(1);
        Check(LicenseNoticeSync.Unchecked);
        customer.LicensesLastSyncSuccessAt = Now.AddHours(-48).AddTicks(-1);
        Check(LicenseNoticeSync.Stale);
        customer.LicensesLastSyncSuccessAt = Now.AddHours(-48);
        Check(LicenseNoticeSync.Current); // The subscription belongs to a different snapshot.
        input.Subscriptions[0].LastSeenAt = Now.AddHours(-48);
        Assert.Equal(2, Run(input).Due.Count);
    }

    [Fact]
    public void No_cross_customer_inactive_usage_based_or_unlimited_term_notices()
    {
        var input = Inventory(Now, 1, Now.AddHours(1));
        var item = input.Subscriptions[0];
        item.CustomerId = Guid.NewGuid();
        Assert.Empty(Run(input).Due);
        item.CustomerId = input.Customer.Id;
        foreach (var status in new[] { "deleted", "disabled", "suspended", "not_returned", null })
        {
            item.Status = status;
            Assert.Empty(Run(input).Due);
        }
        item.Status = "active";
        item.IsAzurePlan = true;
        Assert.Empty(Run(input).Due);
        item.IsAzurePlan = false;
        item.RawPayload = """{"billingType":"usage"}""";
        Assert.Empty(Run(input).Due);
        item.RawPayload = null;
        item.CommitmentEndAt = DateTimeOffset.MaxValue;
        Assert.Empty(Run(input).Due);
        item.CommitmentEndAt = null;
        Assert.Empty(Run(input).Due);
    }

    [Fact]
    public void Request_job_owns_open_renewals_and_only_this_terms_unconfirmed_completion_is_flagged()
    {
        var input = Inventory(Now, 1, Now.AddHours(1));
        var request = new LicenseCommerceAction
        {
            CustomerId = input.Customer.Id, Status = "renewal_pending", ActionType = "cancel",
            PartnerCenterSubscriptionId = Guid.Parse(input.Subscriptions[0].PartnerCenterSubscriptionId).ToString("B"),
            RenewalDate = SubscriptionDates.LocalDate(Now).AddDays(2)
        };
        input = input with { Requests = [request] };
        foreach (var state in new[] { "renewal_pending", "renewal_approved" })
        {
            request.Status = state;
            Assert.Equal("return_window", Assert.Single(Run(input).Due).Key.Kind);
        }
        request.CustomerId = Guid.NewGuid();
        Assert.Equal(2, Run(input).Due.Count);
        request.Status = "executed";
        request.ExecutedAt = Now.AddHours(-1);
        Assert.DoesNotContain("unconfirmed", Mail(Run(input).Due.ToArray()).Body);
        request.CustomerId = input.Customer.Id;
        Assert.Contains("Completion unconfirmed", Mail(Run(input).Due.ToArray()).Body);
        request.RenewalDate = request.RenewalDate!.Value.AddDays(-30);
        Assert.DoesNotContain("unconfirmed", Mail(Run(input).Due.ToArray()).Body);
    }

    [Theory]
    [InlineData("renew", null, "renewal", "Renews.")]
    [InlineData("change", 1, "renewal", "Renews with 1 seat.")]
    [InlineData("change", 2, "renewal", "Renews with 2 seats.")]
    [InlineData("change", null, "end_of_term", "action unknown")]
    [InlineData("change", 0, "end_of_term", "action unknown")]
    [InlineData("extended", null, "end_of_term", "extended service term")]
    [InlineData("cancel", null, "end_of_term", "Cancellation scheduled")]
    [InlineData("unknown", null, "end_of_term", "action unknown")]
    [InlineData("<script>", null, "end_of_term", "action unknown")]
    public void Only_explicit_actions_support_a_renewal_claim(string state, int? quantity, string kind, string wording)
    {
        var input = Inventory(Now, 6, action: new(state, quantity));
        var notice = Assert.Single(Run(input).Due);
        Assert.Equal(kind, notice.Key.Kind);
        var mail = Mail(notice);
        Assert.Contains(wording, mail.Body);
        Assert.Contains(wording, mail.Html);
        Assert.DoesNotContain("<script>", mail.Html);
        if (kind != "renewal") Assert.DoesNotContain("renews", mail.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Missing_mismatched_stale_or_contradictory_evidence_stays_unknown()
    {
        var input = Inventory(Now, 6, action: new("change", 7));
        input.Subscriptions[0].AutoRenewEnabled = true;
        var read = input.Schedules[0];
        void Unknown(params LicenseNoticeSchedule[] evidence)
        {
            var notice = Assert.Single(Run(input with { Schedules = evidence }).Due);
            Assert.Equal(EndOfTerm.Unknown, notice.Action);
            Assert.DoesNotContain("Renews", Mail(notice).Body);
        }
        Unknown();
        Unknown(read with { CustomerId = Guid.NewGuid() });
        Unknown(read with { SubscriptionId = "other" });
        Unknown(read with { TermEnd = read.TermEnd.AddDays(-1) });
        Unknown(read with { ReadAt = Now.AddHours(-49) });
        Unknown(read with { ReadAt = Now.AddSeconds(1) });
        Unknown(read with { Action = new("renew", EffectiveDate: Now.AddDays(8)) });
        Unknown(read with { ReadAt = Now.AddHours(-1) }, read with { Action = EndOfTerm.Unknown });
        Unknown(read, read with { Action = EndOfTerm.Unknown });
        input.Subscriptions[0].AutoRenewEnabled = false;
        Unknown(read);
    }

    [Fact]
    public void A_second_row_under_an_alias_cannot_choose_the_wrong_subscription()
    {
        var input = Inventory(Now, 1, Now.AddHours(1));
        var item = input.Subscriptions[0];
        Assert.Equal(2, Run(input with { Subscriptions = [item, item] }).Due.Count);
        var other = new LicenseSubscription
        {
            CustomerId = item.CustomerId, LastSeenAt = Now, Status = "active", FriendlyName = "Other",
            PartnerCenterSubscriptionId = Guid.Parse(item.PartnerCenterSubscriptionId).ToString("N")
        };
        Assert.Empty(Run(input with { Subscriptions = [item, other] }).Due);
        Assert.Empty(Run(input with { Subscriptions = [other, item] }).Due);
    }

    [Fact]
    public void Recheck_detects_changed_content_and_stage_and_drops_replaced_or_expired_occurrences()
    {
        var input = Inventory(Now, 2, Now.AddHours(25), new("change", 7));
        var due = Run(input).Due;
        var term = Assert.Single(due, n => n.Key.Kind == "renewal");
        var window = Assert.Single(due, n => n.Key.Kind == "return_window");
        Assert.All(due, n => Assert.Equal(LicenseNoticeValidity.Valid, Recheck(n, input, Now)));
        Assert.All(due, n => Assert.Equal(LicenseNoticeValidity.Changed, Recheck(n, input, Now.AddDays(1))));
        var changed = input with { Schedules = [input.Schedules[0] with { Action = new("change", 8) }] };
        Assert.Equal(LicenseNoticeValidity.Changed, Recheck(term, changed, Now));
        Assert.Equal(LicenseNoticeValidity.Valid, Recheck(window, changed, Now));
        var opened = input with { Requests = [new LicenseCommerceAction
        {
            CustomerId = input.Customer.Id, PartnerCenterSubscriptionId = input.Subscriptions[0].PartnerCenterSubscriptionId,
            Status = "renewal_approved"
        }] };
        Assert.Equal(LicenseNoticeValidity.Obsolete, Recheck(term, opened, Now));
        Assert.Equal(LicenseNoticeValidity.Valid, Recheck(window, opened, Now));
        Assert.Equal(LicenseNoticeValidity.Obsolete, Recheck(window, input, Now.AddHours(25)));
        input.Subscriptions[0].CommitmentEndAt = Now.AddDays(3);
        Assert.Equal(LicenseNoticeValidity.Obsolete, Recheck(term, input, Now));
        Assert.Equal(LicenseNoticeValidity.Obsolete, Recheck(window, Inventory(Now, until: Now.AddHours(25)), Now));
    }

    [Fact]
    public void One_message_per_staff_address_with_safe_grouped_rows_and_no_request_or_price_details()
    {
        var first = Inventory(Now, 7, Now.AddHours(1));
        first.Customer.Name = "A & <B>\r\nBcc: other";
        first.Subscriptions[0].FriendlyName = "X <img>\u2028Y\u202e!";
        first.Subscriptions[0].RawPayload = """{"cancellationAllowedUntilDate":"2027-03-20T13:00:00Z","partnerCost":"private-price"}""";
        var second = Inventory(Now, 1);
        second.Customer.Name = "Other";
        var notices = Run(first).Due.Concat(Run(second).Due).ToArray();
        var result = LicenseNoticeDigest.Compose([.. notices, .. notices],
            ["one@example.test", "ONE@example.test", "two@example.test", "bad\r\nBcc: other@example.test"], Console);
        Assert.Equal(2, result.Count);
        var message = result["one@example.test"];
        Assert.Same(message, result["two@example.test"]);
        Assert.Equal("3 license deadlines", message.Subject);
        Assert.Equal(["Customer", "X <img> Y !", "X <img> Y !", "Customer", "Office"],
            message.Content.Facts.Select(f => f.Name));
        Assert.Contains("A &amp; &lt;B&gt;", message.Html);
        Assert.Contains("X &lt;img&gt; Y !", message.Html);
        Assert.Contains("A & <B>", message.Body);
        Assert.DoesNotContain("\nBcc:", message.Body);
        Assert.DoesNotContain("private-price", message.Body + message.Html);
        Assert.DoesNotContain("@example.test", message.Body + message.Html);
        Assert.Contains("https://console.example.test/msp/licenses", message.Body);
        Assert.Equal("1 license deadline", Mail(notices[0]).Subject);
        Assert.Empty(LicenseNoticeDigest.Compose([], ["one@example.test"], Console));
        Assert.Empty(LicenseNoticeDigest.Compose(notices, [], Console));
    }

    [Fact]
    public void Bound_both_parts_and_count_only_omitted_unique_deadlines()
    {
        var notices = Enumerable.Range(0, LicenseNoticeDigest.Limit + 3).Select(i =>
        {
            var input = Inventory(Now, until: Now.AddHours(i + 1));
            input.Customer.Name = new string('&', 10000);
            input.Subscriptions[0].FriendlyName = new string('<', 79) + "📬" + i;
            return Assert.Single(Run(input).Due);
        }).Reverse().ToArray();
        var message = Mail([.. notices, notices[0]]);
        Assert.Contains("and 3 more", message.Body);
        Assert.Contains("and 3 more", message.Html);
        Assert.Contains("20.03.2027 14:00", message.Body);
        Assert.DoesNotContain("21.03.2027 12:00", message.Body);
        Assert.DoesNotContain('\ufffd', message.Body);
        Assert.True(Encoding.UTF8.GetByteCount(message.Body) < 10000);
        Assert.True(Encoding.UTF8.GetByteCount(message.Html) < 64000);
        Assert.DoesNotContain("more", Mail(notices[..LicenseNoticeDigest.Limit]).Body);
    }
}
