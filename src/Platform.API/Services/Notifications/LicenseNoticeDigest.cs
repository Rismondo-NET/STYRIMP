using System.Globalization;
using System.Text;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services.Notifications;

internal static class LicenseNoticeDigest
{
    internal const int Limit = 20;
    private static readonly TimeZoneInfo Vienna = TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna");

    internal static IEnumerable<LicenseNotice> Ordered(IEnumerable<LicenseNotice> notices) =>
        notices.DistinctBy(n => n.Key).OrderBy(n => n.Deadline).ThenBy(n => n.Key.CustomerId)
            .ThenBy(n => n.Key.SubscriptionId, StringComparer.Ordinal).ThenBy(n => n.Key.Kind, StringComparer.Ordinal);

    // Call once with the rechecked notices for the run and the still-enabled staff addresses.
    // No recipient address, request notes, raw payloads or prices belong in the message.
    public static IReadOnlyDictionary<string, NotificationMessage> Compose(IEnumerable<LicenseNotice> notices,
        IEnumerable<string> staffRecipients, Uri console)
    {
        var messages = new Dictionary<string, NotificationMessage>(StringComparer.OrdinalIgnoreCase);
        var items = Ordered(notices).ToArray();
        if (items.Length == 0) return messages;

        // Apply the limit before grouping so a large customer cannot crowd out earlier deadlines.
        var facts = new List<(string, string)>();
        foreach (var group in items.Take(Limit).GroupBy(n => n.Key.CustomerId))
        {
            facts.Add(("Customer", Label(group.First().Customer, "Unnamed customer")));
            foreach (var item in group) facts.Add((Label(item.Product, "Subscription"), Describe(item)));
        }
        if (items.Length > Limit) facts.Add(("Other deadlines", $"and {items.Length - Limit} more"));
        var title = items.Length == 1 ? "1 license deadline" : $"{items.Length} license deadlines";
        var message = new NotificationMessage(title, new NotificationContent("License reminders", title,
            "Check the subscriptions in Partner Center before making changes. Times are shown for Vienna.",
            facts, "Open licenses", new Uri(console, "/msp/licenses"),
            "Sent by STYRIMP because this address is on the list in Settings > Notifications."));
        foreach (var address in staffRecipients.Where(NotificationAddress.IsValid))
            messages.TryAdd(address, message);
        return messages;
    }

    internal static NotificationMessage Sample(Uri console)
    {
        var end = new DateTimeOffset(2027, 5, 15, 0, 0, 0, TimeSpan.Zero);
        return Compose([
            new(new(Guid.Empty, "one", "renewal", "2027-05-15", "7d"), "Example customer", "Office", end, new("change", 12)),
            new(new(Guid.Empty, "two", "return_window", "2027-05-09T10:00:00.0000000Z", "24h"),
                "Example customer", "Business", end.AddDays(-6).AddHours(10))
        ], ["staff@example.test"], console).Single().Value;
    }

    private static string Describe(LicenseNotice notice)
    {
        if (notice.Key.Kind == "return_window")
        {
            // The offset distinguishes the two occurrences of 02:30 when daylight saving ends.
            var time = TimeZoneInfo.ConvertTime(notice.Deadline, Vienna);
            return $"Return window closes {time.ToString("dd.MM.yyyy HH:mm (UTCzzz)", CultureInfo.InvariantCulture)}.";
        }

        var end = SubscriptionDates.LocalDate(notice.Deadline);
        var action = notice.Action switch
        {
            { State: "renew" } => "Renews.",
            { State: "change", Quantity: 1 } => "Renews with 1 seat.",
            { State: "change", Quantity: > 1 } change => $"Renews with {change.Quantity} seats.",
            { State: "cancel" } => "Cancellation scheduled.",
            { State: "extended" } => "Moves to an extended service term.",
            _ => "End-of-term action unknown."
        };
        var check = notice.UnconfirmedCompletion ? " Completion unconfirmed. Check Orders." : "";
        return $"Last day of term {end.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)}. {action}{check}";
    }

    // NotificationContent writes plain text. NotificationHtml encodes both columns at render time.
    private static string Label(string value, string fallback)
    {
        var text = new StringBuilder();
        foreach (var rune in value.EnumerateRunes())
        {
            if (text.Length >= 80) { text.Append('…'); break; }
            if (Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) text.Append(' ');
            else text.Append(rune);
        }
        var label = text.ToString().Trim();
        return label.Length == 0 ? fallback : label;
    }
}
