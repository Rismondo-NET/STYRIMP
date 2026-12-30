using System.Globalization;

namespace Platform.API.Services.Billing;

// Null currency denotes a seat count. Month is the first day of the UTC month.
internal sealed record MonthlyValue(Guid Tenant, string Subscription, DateOnly Month, string? Currency,
    decimal Value, Coverage Coverage);
internal enum ChangeStatus { NotEnoughData, Normal, Unusual }
internal sealed record ChangeCheck(ChangeStatus Status, decimal Current, decimal? Median, decimal? Delta, string Reason);

internal static class UnusualCosts
{
    internal static ChangeCheck Check(MonthlyValue current, IEnumerable<MonthlyValue> history,
        decimal absoluteThreshold, decimal relativeThreshold, bool increasesOnly = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(absoluteThreshold);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(relativeThreshold);
        ChangeCheck Unknown(string reason) => new(ChangeStatus.NotEnoughData, current.Value, null, null, reason);
        if (current.Coverage != Coverage.Complete || current.Month.Day != 1 || current.Currency == "")
            return Unknown("The current month is incomplete or missing its unit.");

        var prior = history.Where(m => m.Tenant == current.Tenant && m.Subscription == current.Subscription &&
            (m.Currency == null) == (current.Currency == null)).ToLookup(m => m.Month);
        var values = new decimal[3];
        for (var i = 0; i < values.Length; i++)
        {
            var month = prior[current.Month.AddMonths(-i - 1)];
            if (month.Count() != 1 || month.Single().Coverage != Coverage.Complete)
                return Unknown("Three consecutive complete earlier months are required.");
            if (month.Single().Currency != current.Currency)
                return Unknown("The billing currency changed.");
            values[i] = month.Single().Value;
        }

        Array.Sort(values);
        var median = values[1];
        var delta = current.Value - median;
        // A nonzero change from zero clears the relative test without dividing by zero.
        if (increasesOnly)
        {
            var seats = current.Currency == null;
            var flag = seats ? delta >= absoluteThreshold :
                delta > absoluteThreshold && delta > Math.Abs(median) * relativeThreshold;
            return new(flag ? ChangeStatus.Unusual : ChangeStatus.Normal, current.Value, median, delta,
                string.Create(CultureInfo.InvariantCulture,
                    $"Current {current.Value} {current.Currency ?? "seats"}, previous three months' median {median}, change {delta}."));
        }
        var unusual = Math.Abs(delta) >= absoluteThreshold && Math.Abs(delta) >= Math.Abs(median) * relativeThreshold;
        var unit = current.Currency ?? "seats";
        var reason = string.Create(CultureInfo.InvariantCulture,
            $"Current {current.Value} {unit}, previous three months' median {median}, change {delta}. Flag increases or decreases of at least {absoluteThreshold} {unit} and {relativeThreshold * 100}% of the absolute median.");
        return new(unusual ? ChangeStatus.Unusual : ChangeStatus.Normal, current.Value, median, delta, reason);
    }
}
