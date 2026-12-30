using Hangfire;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Core.Infrastructure;

namespace Platform.API.Services.Billing;

internal static class BillingSchedule
{
    internal static void Register(IRecurringJobManager jobs)
    {
        jobs.AddOrUpdate<AzureCostJob>("azure-cost-sync", job => job.RunAsync(CancellationToken.None), Cron.Minutely());
        jobs.AddOrUpdate<PartnerInvoiceJob>("partner-invoice-sync", job => job.RunAsync(CancellationToken.None), Cron.Minutely());
    }

    // One small read on an idle minute. Use the existing connection directly so EF does not
    // write a command log for each check. Both workers recheck eligibility under the export lock.
    internal static async Task<(bool Due, bool Maintain)> Check(PlatformDbContext db, bool invoices,
        DateTimeOffset now, CancellationToken token)
    {
        await db.Database.OpenConnectionAsync(token);
        try
        {
            await using var command = ((NpgsqlConnection)db.Database.GetDbConnection()).CreateCommand();
            command.CommandText = invoices ? """
                SELECT enabled AND (next_attempt_at IS NULL OR next_attempt_at <= @now)
                    AND (poll_at IS NULL OR poll_at <= @now), last_maintenance IS NULL OR last_maintenance < @day
                FROM partner_invoice_sync WHERE id = 1
                """ : """
                SELECT enabled AND next_attempt_at IS NOT NULL AND next_attempt_at <= @now, false
                FROM azure_cost_sync WHERE id = 1
                """;
            command.Parameters.AddWithValue("now", now);
            if (invoices) command.Parameters.AddWithValue("day", DateOnly.FromDateTime(now.UtcDateTime));
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) throw new InvalidOperationException("Billing sync settings are missing.");
            return (reader.GetBoolean(0), reader.GetBoolean(1));
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }
}
