using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;

namespace Platform.API.Services;

internal sealed class DatabaseVersionCheck(PlatformDbContext db)
{
    // The first installations of April 2026 recorded the baseline twice: under an ID that was replaced
    // before the first commit, and under the final one. The leftover alone, or any other unknown ID, stays refused.
    private const string ReplacedBaseline = "20260414214951_AddBaselineTables", Baseline = "20260416064336_AddBaselineTables";

    public async Task<bool> CompatibleAsync()
    {
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToHashSet(StringComparer.Ordinal);
        if (applied.Contains(Baseline)) applied.Remove(ReplacedBaseline);
        return applied.IsSubsetOf(db.Database.GetMigrations());
    }
}
