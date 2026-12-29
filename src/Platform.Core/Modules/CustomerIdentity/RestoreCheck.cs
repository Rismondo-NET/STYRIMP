namespace Platform.Core.Modules.CustomerIdentity;

public enum RestoreResult { Hold, CatchUp, Normal, Initialize }

/// <summary>What the database and the record outside it say when STYRIMP starts.</summary>
/// <param name="HoldSet">Customers were locked out on purpose or by an earlier check, and nobody has cleared that yet.</param>
/// <param name="HasData">The database holds at least one customer or user.</param>
/// <param name="DatabaseInstallation">Null when the database never had a counter.</param>
/// <param name="RecordExists">A record is there, readable or not.</param>
/// <param name="RecordInstallation">Null when there is no readable record.</param>
/// <param name="AwaitingFrom">The record's counter when the database began waiting to write it, null when nothing waits.</param>
/// <param name="UpdateInPlace">Proof that this very database was running just before the migration.</param>
public sealed record RestoreFacts(bool HoldSet, bool HasData, Guid? DatabaseInstallation, long? DatabaseCounter,
    bool RecordExists, Guid? RecordInstallation, long? RecordCounter, bool UpdateInPlace, long? AwaitingFrom = null);

/// <summary>
/// Restrictions are counted in the database and in a record outside it. A database behind that record came from a
/// backup and may have lost suspensions, so customers stay out until an administrator has checked them.
/// </summary>
public static class RestoreCheck
{
    public static RestoreResult Evaluate(RestoreFacts facts)
    {
        if (facts.HoldSet) return RestoreResult.Hold;
        if (facts is { RecordExists: true, DatabaseInstallation: { } database, DatabaseCounter: >= 0 and var counted,
                RecordInstallation: { } record, RecordCounter: >= 0 and var recorded } && database != Guid.Empty && database == record)
            return (counted - recorded) switch
            {
                0 => RestoreResult.Normal,
                // The database commits first, so a crash can leave it one ahead. The record is written before anyone enters.
                1 => RestoreResult.CatchUp,
                // Several changes were saved while the record could not be written, for example on a full disk.
                > 1 when recorded == facts.AwaitingFrom => RestoreResult.CatchUp,
                // A record further behind was itself replaced and proves nothing.
                _ => RestoreResult.Hold
            };
        // A crash in the very first start, before the record was written. There is nobody to protect yet.
        if (facts is { HasData: false, DatabaseInstallation: { } first, DatabaseCounter: 0, RecordExists: false, RecordInstallation: null, RecordCounter: null }
            && first != Guid.Empty) return RestoreResult.CatchUp;
        // Nothing was counted yet. A failed setup or update leaves an unused record behind.
        var unused = facts is { DatabaseInstallation: null, DatabaseCounter: null }
            && (facts.RecordExists ? facts.RecordInstallation is { } id && id != Guid.Empty && facts.RecordCounter == 0
                : facts is { RecordInstallation: null, RecordCounter: null });
        return unused && (!facts.HasData || facts.UpdateInPlace) ? RestoreResult.Initialize : RestoreResult.Hold;
    }
}
