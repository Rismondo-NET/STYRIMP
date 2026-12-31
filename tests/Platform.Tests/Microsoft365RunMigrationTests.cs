using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Core.Entities;

namespace Platform.Tests;

public sealed class Microsoft365RunMigrationTests
{
    [Theory]
    [InlineData("sending")]
    [InlineData("unknown")]
    [InlineData("succeeded")]
    [InlineData("failed")]
    public async Task Downgrade_preserves_the_run_and_its_replay_protection(string state)
    {
        const string migration = "20261231024412_AddMicrosoft365RunsAndLicenseNotices";
        var token = TestContext.Current.CancellationToken;
        await using var host = new DatabaseFactory();
        await host.InitializeAsync();
        var customer = (await host.AddLegacyCustomerAsync()).Customer;
        using var partner = await host.AddPartnerAsync();
        await host.UseDatabaseAsync(async db =>
        {
            var actor = await db.Users.Where(u => u.CustomerId == null).Select(u => u.Id).SingleAsync(token);
            var creator = await db.Users.Where(u => u.CustomerId == customer.Id).Select(u => u.Id).SingleAsync(token);
            var now = DateTimeOffset.UtcNow;
            var done = state == "succeeded";
            var request = new ChangeRequest
            {
                Id = Guid.NewGuid(), CustomerId = customer.Id, CreatedByUserId = creator,
                ClientKey = Guid.NewGuid(), Kind = "enable_user", SubjectAddress = "account@example.test",
                Status = done ? "completed" : "approved", DecidedBy = actor, DecidedAt = now,
                CompletedBy = done ? actor : null, CompletedAt = done ? now : null,
                Confirmed = done ? ["enabled"] : [], CreatedAt = now, UpdatedAt = now
            };
            var run = new ChangeRequestExecution
            {
                Id = Guid.NewGuid(), ChangeRequestId = request.Id, CustomerId = customer.Id,
                Mode = "run", State = state, OperationKey = Guid.NewGuid(), Preview = "{}",
                PreviewHash = "test", StartedBy = actor, SentAt = now, CreatedAt = now, UpdatedAt = now,
                FinishedAt = state is "succeeded" or "failed" ? now : null
            };
            db.AddRange(request, run);
            await db.SaveChangesAsync(token);
            db.ChangeTracker.Clear();
            var previous = db.Database.GetMigrations().TakeWhile(id => id != migration).Last();
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync(previous, token));
            Assert.Equal(PostgresErrorCodes.RaiseException, error.SqlState);
            Assert.Contains(migration, await db.Database.GetAppliedMigrationsAsync(token));
            var saved = await db.ChangeRequestExecutions.SingleAsync(e => e.Id == run.Id, token);
            Assert.Equal(state, saved.State);
            Assert.Equal(run.OperationKey, saved.OperationKey);
            return true;
        });
    }
}
