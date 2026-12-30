using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;

namespace Platform.API.Services;

internal sealed class DatabaseVersionCheck(PlatformDbContext db)
{
    public async Task<bool> CompatibleAsync() =>
        !(await db.Database.GetAppliedMigrationsAsync()).Except(db.Database.GetMigrations(), StringComparer.Ordinal).Any();
}
