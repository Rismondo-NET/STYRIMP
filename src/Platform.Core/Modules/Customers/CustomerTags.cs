using System.Globalization;
using System.Text;

namespace Platform.Core.Modules.Customers;

/// <summary>The rules for the labels that staff put on customers. Customers never see them.</summary>
public static class CustomerTags
{
    public const int MaxPerCustomer = 10;
    public const int MaxLength = 32;

    public static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// One tag as it is stored: trimmed, composed, inner white space collapsed to one space.
    /// Returns an error in plain language when the text cannot be a tag.
    /// </summary>
    public static string? Normalize(string? input, out string tag)
    {
        tag = string.Empty;
        if (input is null) return "Enter a tag of 1 to 32 characters.";
        var text = new StringBuilder(input.Length);
        var space = false;
        foreach (var rune in input.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
                or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator || rune == Rune.ReplacementChar)
                return "Tags cannot contain control or hidden characters.";
            if (Rune.IsWhiteSpace(rune))
            {
                space = text.Length > 0;
                continue;
            }
            if (space) text.Append(' ');
            space = false;
            text.Append(rune.ToString());
        }
        tag = text.ToString().Normalize(NormalizationForm.FormC);
        var length = tag.EnumerateRunes().Count();
        return length is < 1 or > MaxLength ? "Enter a tag of 1 to 32 characters." : null;
    }

    /// <summary>
    /// Checks a list that a person chose and returns it without duplicates, in alphabetical order.
    /// Where a tag is already in use in another spelling, the spelling in use wins.
    /// </summary>
    public static string? Prepare(IEnumerable<string?>? input, IEnumerable<string> inUse, out string[] tags)
    {
        tags = [];
        if (input is null) return "Choose the tags to keep.";
        var known = new Dictionary<string, string>(Comparer);
        foreach (var name in inUse.OrderBy(name => name, StringComparer.Ordinal)) known.TryAdd(name, name);
        var chosen = new Dictionary<string, string>(Comparer);
        var count = 0;
        foreach (var raw in input)
        {
            // A request far above the limit is rejected before it is examined further.
            if (++count > 4 * MaxPerCustomer) return "Choose up to 10 tags.";
            if (Normalize(raw, out var tag) is { } problem) return problem;
            chosen.TryAdd(tag, known.GetValueOrDefault(tag, tag));
        }
        if (chosen.Count > MaxPerCustomer) return "Choose up to 10 tags.";
        tags = [.. chosen.Values.Order(StringComparer.Create(CultureInfo.InvariantCulture, true)).ThenBy(tag => tag, StringComparer.Ordinal)];
        return null;
    }

    public static bool SameSet(IEnumerable<string> left, IEnumerable<string> right) =>
        left.ToHashSet(Comparer).SetEquals(right);

    public static (string[] Added, string[] Removed) Difference(IEnumerable<string> before, IEnumerable<string> after)
    {
        var old = before.ToArray();
        var next = after.ToArray();
        return ([.. next.Except(old, Comparer)], [.. old.Except(next, Comparer)]);
    }
}
