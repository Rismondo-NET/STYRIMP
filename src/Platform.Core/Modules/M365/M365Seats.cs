namespace Platform.Core.Modules.M365;

public enum M365SkuTarget { Unknown = 0, User, Company }

/// <summary>Only enabled units can contribute. Warning, suspended and locked-out units are separate.</summary>
internal readonly record struct M365Seats(int? Enabled, int? Assigned, int? NotAssigned)
{
    public static M365Seats Count(M365Sku sku)
    {
        var enabled = NonNegative(sku.Enabled);
        var assigned = NonNegative(sku.Consumed);
        return new(enabled, assigned, assigned <= enabled ? enabled - assigned : null);
    }

    public static int? NonNegative(int? count) => count >= 0 ? count : null;
}
