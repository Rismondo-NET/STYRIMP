namespace Platform.Core.Modules.CustomerIdentity;

public enum RestoreResult { Hold, Normal, Initialize }

/// <summary>
/// Restrictions are counted in the database and in a record outside it. A database behind that record came from a
/// backup and may have lost suspensions, so customers stay out until an administrator has checked them.
/// </summary>
public static class RestoreCheck
{
    /// <param name="hasData">The database holds at least one customer or user.</param>
    /// <param name="databaseCounter">Null when the database never had a counter.</param>
    /// <param name="recordExists">A record is there, readable or not.</param>
    /// <param name="recordCounter">Null when there is no readable record.</param>
    /// <param name="updateInPlace">Proof that this very database was running just before the migration.</param>
    public static RestoreResult Evaluate(bool hasData, long? databaseCounter, bool recordExists, long? recordCounter, bool updateInPlace) =>
        (databaseCounter, recordExists, recordCounter) switch
        {
            ( >= 0, true, >= 0) when databaseCounter >= recordCounter => RestoreResult.Normal,
            (null, false, null) when !hasData || updateInPlace => RestoreResult.Initialize,
            // A failed update leaves an unused record behind.
            (null, true, 0) when updateInPlace => RestoreResult.Initialize,
            _ => RestoreResult.Hold
        };
}
