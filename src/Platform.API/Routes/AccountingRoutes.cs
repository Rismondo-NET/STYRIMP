using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Services;

namespace Platform.API.Routes;

internal static class AccountingRoutes
{
    private sealed record Settings(int? Revision, [property: JsonRequired] string? Address, bool? AllowPrivateAddress,
        bool? Enabled, string? Token, bool RemoveToken = false);
    private sealed record Link(int? Revision, [property: JsonRequired] string? Number);
    private sealed record Check(int? Revision);
    private const string Unavailable = "Invoices cannot be read at the moment. Try again later.";

    internal static void MapAccountingRoutes(this IEndpointRouteBuilder app, Func<int, string, string, object?, IResult> jsonError)
    {
        var admin = app.MapGroup("/api/v1/admin").RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore());
        var own = app.MapGroup("/api/v1/customers/{customerId:guid}/accounting").RequireAuthorization()
            .RequireCustomerScope().OpenToCustomers().RequireModule("invoices").WithMetadata(new FlytimpRoutes.NoStore());
        admin.AddEndpointFilter((context, next) => Filter(context, next, true));
        own.AddEndpointFilter((context, next) => Filter(context, next, false));
        admin.MapGet("/accounting", Status);
        admin.MapPut("/accounting", Save);
        admin.MapPost("/accounting/check", Test);
        admin.MapPut("/accounting/customers/{customerId:guid}", ChangeLink);
        var staff = admin.MapGroup("/customers/{customerId:guid}/accounting").RequireCustomerScope().RequireModule("invoices");
        foreach (var group in new[] { own, staff })
        {
            group.MapGet("/invoices", Read);
            group.MapGet("/balances", Read);
            group.MapGet("/document", Read);
        }

        async ValueTask<object?> Filter(EndpointFilterInvocationContext context, EndpointFilterDelegate next, bool staff)
        {
            var http = context.HttpContext;
            var user = http.GetRequiredResolvedRequestContext();
            if (staff ? !user.IsPartnerUser || !user.Roles.Contains("Partner.Admin", StringComparer.Ordinal)
                : user.IsPartnerUser || !CustomerRoles.CanReadBilling(user.Roles))
                return jsonError(403, "ACCOUNTING_FORBIDDEN", "Your role does not include this area.", null);
            try { return await next(context); }
            catch (BillingError e) { return jsonError(e.Status, "ACCOUNTING_REQUEST", e.Message, null); }
            catch (System.Text.Json.JsonException) { return jsonError(400, "ACCOUNTING_INPUT", "Check the accounting fields and try again.", null); }
            catch (BadHttpRequestException e) { return jsonError(e.StatusCode, "ACCOUNTING_INPUT", "Check the request size and format.", null); }
            catch (ClientSecretException e) { return jsonError(e.StatusCode, e.Code, e.Message, null); }
            catch (TryLater later)
            {
                http.Response.Headers.RetryAfter = Math.Ceiling(later.Delay.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                return jsonError(429, "ACCOUNTING_WAIT", "Wait before checking the connection again.", null);
            }
            catch (Exception) when (!http.RequestAborted.IsCancellationRequested)
            {
                if (http.Request.RouteValues["customerId"] is string value && Guid.TryParse(value, out var id)
                    && HttpMethods.IsGet(http.Request.Method)) LogFailure(http, id, AccountingFailure.Internal);
                return jsonError(503, "ACCOUNTING_UNAVAILABLE", "Accounting is unavailable. Reload the page before trying again.", null);
            }
        }
    }

    private static async Task<AccountingConnection> Locked(PlatformDbContext db, int? revision, CancellationToken token)
    {
        var state = await db.Set<AccountingConnection>().FromSqlRaw("SELECT * FROM accounting_connection FOR UPDATE").SingleAsync(token);
        if (state.Revision != revision) throw new BillingError("Accounting settings changed. Reload the page and try again.", 409);
        state.Revision++;
        return state;
    }

    private static async Task<IResult> Status(PlatformDbContext db, AccountingTokenStore store, CancellationToken token)
    {
        await using var tx = await db.Database.BeginTransactionAsync(token);
        var state = await db.Set<AccountingConnection>().FromSqlRaw("SELECT * FROM accounting_connection FOR SHARE").AsNoTracking().SingleAsync(token);
        var tokenState = store.State(state.Address, state.Revision, out _);
        var customers = await db.Customers.OrderBy(c => c.Name).ThenBy(c => c.Id)
            .Select(c => new { c.Id, c.Name, c.TenantId, c.Status, number = c.AccountingNumber }).ToArrayAsync(token);
        await tx.CommitAsync(token);
        return Results.Ok(new { state.Address, state.AllowPrivateAddress, state.Enabled, state.Revision, state.UpdatedAt, tokenState, customers });
    }

    private static async Task<IResult> Save(HttpContext http, PlatformDbContext db, AccountingTokenStore store,
        AccountingReads reads, IAuditService audit, CancellationToken token)
    {
        var input = await BillingRoutes.ReadAsync<Settings>(http, token);
        if (input.Address != null && FlytimpClient.Address(input.Address) == null)
            throw new BillingError("Enter an HTTPS address with no path, query or sign-in details.");
        if (input.AllowPrivateAddress is not bool allow || input.Enabled is not bool enabled)
            throw new BillingError("Choose both connection switches.");
        if (input.Token != null && (input.RemoveToken || input.Address == null || !AccountingTokenStore.Valid(input.Token)))
            throw new BillingError("Enter the service address and a valid access token without spaces.");
        await using var tx = await db.Database.BeginTransactionAsync(token);
        var state = await Locked(db, input.Revision, token);
        var changed = state.Address != input.Address;
        var saved = store.State(state.Address, state.Revision - 1, out _);
        var remove = input.RemoveToken || changed && saved is ("saved" or "unreadable");
        if (saved == "unreadable" && input.Token == null && !remove) store.GuardRevision(state.Revision - 1);
        if (enabled && (input.Address == null || input.Token == null && (changed || remove || saved != "saved")))
            throw new BillingError("Save the address and a token for that address before turning on accounting.");
        state.Address = input.Address;
        state.AllowPrivateAddress = allow;
        state.Enabled = enabled;
        // Dates the connection itself. Earlier checks and reads prove nothing about new settings.
        state.UpdatedAt = DateTimeOffset.UtcNow;
        await audit.WriteAsync(null, http.GetRequiredResolvedRequestContext().UserId, "accounting.settings",
            "accounting", null, "success", new { state.Revision, enabled, allow, addressChanged = changed,
                replaced = input.Token != null, removed = remove && input.Token == null }, token);
        if (input.Token != null || remove) await store.ReplaceAsync(state.Address, state.Revision, input.Token, token);
        await reads.CommitAsync(tx, state.Revision, CancellationToken.None);
        return Results.Ok(new { state.Revision });
    }

    private static async Task<IResult> ChangeLink(Guid customerId, HttpContext http, PlatformDbContext db,
        AccountingReads reads, AccountingTokenStore store, IAuditService audit, CancellationToken token)
    {
        var input = await BillingRoutes.ReadAsync<Link>(http, token);
        if (input.Number != null && !AccountingReader.Identifier(input.Number))
            throw new BillingError("Enter the exact customer number, up to 128 characters with no spaces at either end.");
        await using var tx = await db.Database.BeginTransactionAsync(token);
        var state = await Locked(db, input.Revision, token);
        store.GuardRevision(state.Revision - 1);
        var customer = await db.Customers.FromSql($"SELECT * FROM customers WHERE id = {customerId} FOR UPDATE").SingleOrDefaultAsync(token)
            ?? throw new BillingError("Customer not found. Reload the list.", 404);
        if (input.Number != null)
        {
            if (customer.Status != "active") throw new BillingError("Reactivate the customer before linking a number.", 409);
            if (customer.AccountingNumber != null) throw new BillingError("Unlink the current number first.", 409);
            if (await db.Customers.AnyAsync(c => c.AccountingNumber == input.Number, token))
                throw new BillingError("This number is already linked. Check the number and try again.", 409);
        }
        else if (customer.AccountingNumber == null) throw new BillingError("This customer is already unlinked. Reload the list.", 409);
        customer.AccountingNumber = input.Number;
        customer.UpdatedAt = DateTimeOffset.UtcNow;
        await audit.WriteAsync(customerId, http.GetRequiredResolvedRequestContext().UserId,
            input.Number == null ? "accounting.unlinked" : "accounting.linked", "customer", customerId, "success", new { state.Revision }, token);
        await reads.CommitAsync(tx, state.Revision, CancellationToken.None);
        return Results.Ok(new { state.Revision });
    }

    private static void LogFailure(HttpContext http, Guid? customerId, AccountingFailure reason)
    {
        if (!http.Items.TryAdd(typeof(AccountingFailure), reason)) return;
        var logger = http.RequestServices.GetRequiredService<ILogger<AccountingReads>>();
        logger.Log(reason == AccountingFailure.ForeignCustomerNumber ? LogLevel.Warning : LogLevel.Information,
            "Accounting read failed for {CustomerId} ({Reason})", customerId, reason);
    }

    private static async Task<IResult> Test(HttpContext http, PlatformDbContext db, AccountingTokenStore store,
        AccountingReads reads, AccountingReaderFactory create, IAuditService audit, CancellationToken token)
    {
        var input = await BillingRoutes.ReadAsync<Check>(http, token);
        var state = await db.Set<AccountingConnection>().AsNoTracking().SingleAsync(token);
        if (state.Revision != input.Revision) throw new BillingError("Settings changed. Reload the page.", 409);
        if (!state.Enabled || state.Address == null || store.State(state.Address, state.Revision, out var bearer) != "saved")
            throw new BillingError("Save the address and token and turn on accounting first.", 409);
        using var operation = reads.Begin(state.Revision, token);
        reads.Reserve(check: true);

        async Task RecordAsync(string result)
        {
            // A reply for an earlier configuration must never validate the next one.
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var active = await db.Set<AccountingConnection>().FromSqlRaw("SELECT * FROM accounting_connection FOR SHARE")
                .AsNoTracking().SingleAsync(token);
            if (active.Revision != state.Revision) throw new BillingError("Settings changed. Reload the page.", 409);
            await audit.WriteAsync(null, http.GetRequiredResolvedRequestContext().UserId,
                "accounting.check", "accounting", null, result, new { }, token);
            await tx.CommitAsync(token);
        }

        try
        {
            using var reader = create(state.Address, bearer!, state.AllowPrivateAddress);
            reader.Dispatch = reads.Dispatch;
            var info = await reader.InfoAsync(operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (info.InterfaceVersion != 1 || !AccountingReader.DisplayText(info.Source, 200) ||
                !TimeZoneInfo.TryFindSystemTimeZoneById(info.TimeZone, out _)) throw new InvalidDataException();
        }
        catch (TryLater later)
        {
            LogFailure(http, null, AccountingFailure.Throttled);
            reads.Delay(later.Delay, state.Revision);
            // The service answered. A limit says nothing about the address or token.
            throw;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            var changed = reads.Changed(state.Revision);
            LogFailure(http, null, changed ? AccountingFailure.Changed : AccountingReader.Reason(error));
            if (changed) throw new BillingError("Settings changed. Reload the page.", 409);
            await RecordAsync("failure");
            throw new BillingError("Could not read the service details. Check the address and token.", 502);
        }
        await RecordAsync("success");
        return Results.Ok(new { message = "Connection checked. The service supports invoice reads." });
    }

    private static async Task<IResult> Read(Guid customerId, HttpContext http, PlatformDbContext db,
        IAuditService audit, AccountingReads reads, AccountingTokenStore store, AccountingReaderFactory create, CancellationToken token)
    {
        var actor = http.GetRequiredResolvedRequestContext();
        var document = http.Request.Path.Value!.TrimEnd('/').EndsWith("/document", StringComparison.OrdinalIgnoreCase);
        var balances = http.Request.Path.Value!.TrimEnd('/').EndsWith("/balances", StringComparison.OrdinalIgnoreCase);
        var state = await db.Set<AccountingConnection>().AsNoTracking().SingleAsync(token);
        async Task<string?> Number()
        {
            var row = await db.Customers.AsNoTracking().Where(c => c.Id == customerId)
                .Select(c => new { c.Status, c.AllowedModules, c.DisabledModules, c.AccessHold, c.AccountingNumber }).SingleOrDefaultAsync(token);
            if (row?.Status != "active" || !actor.IsPartnerUser && (row.AccessHold ||
                !row.AllowedModules.Contains("invoices", StringComparer.OrdinalIgnoreCase) ||
                row.DisabledModules.Contains("invoices", StringComparer.OrdinalIgnoreCase) || await db.Access.IsHeldAsync(token)))
                throw new BillingError("Invoice access is closed. Contact your administrator.", 403);
            return row.AccountingNumber;
        }
        var number = await Number();
        IResult Missing(string status, string message, DateTimeOffset? lastGoodRead = null)
        {
            if (document) throw new BillingError(message, 409);
            return Results.Ok(new { state = status, message, lastGoodRead, balances = (object?)null, invoices = (object?)null });
        }
        if (!state.Enabled) return Missing("disabled", "Accounting is turned off. Contact your administrator.");
        if (number == null) return Missing("unlinked", "No accounting number is linked. Contact your administrator.");
        var link = new AccountingLink(customerId, number);
        var revision = state.Revision;
        var connection = state.UpdatedAt;
        async Task<bool> Current() => await Number() == number &&
            await db.Set<AccountingConnection>().AnyAsync(c => c.Revision == revision && c.Enabled && c.Address == state.Address, token);
        using var operation = reads.Begin(revision, token);
        token = operation.Token;
        void Failed(AccountingFailure reason) => LogFailure(http, customerId, reason);
        IResult Unknown() => Missing("unreadable", Unavailable, reads.Last(link, connection, revision));
        IResult Changed()
        {
            Failed(AccountingFailure.Changed);
            return Missing("changed", "The connection changed. Reload the page.");
        }
        var gate = reads.Gate(customerId);
        var entered = false;
        try
        {
            await gate.WaitAsync(token);
            entered = true;
            if (!await Current()) return Changed();
            if (state.Address == null || store.State(state.Address, revision, out var bearer) != "saved")
            {
                Failed(AccountingFailure.RefusedCredentials);
                return Unknown();
            }
            using var reader = create(state.Address, bearer!, state.AllowPrivateAddress);
            reader.Dispatch = reads.Dispatch;
            try
            {
                if (document)
                {
                    var q = http.Request.Query;
                    var id = q["id"].ToString();
                    if (!AccountingReader.Identifier(id) || !long.TryParse(q["version"], NumberStyles.None, CultureInfo.InvariantCulture, out var version)
                        || !int.TryParse(q["revision"], out var expected) || expected != revision)
                        throw new BillingError("Reload the invoices and select the document again.", 409);
                    reads.Reserve();
                    reads.Forget(link, revision);
                    var pdf = await AccountingReader.DownloadAsync(reader, customerId, [link], id, version, () => DateTimeOffset.UtcNow,
                        AccountingReads.MaxAge, reads.Last(link, connection, revision), token, Current, Failed);
                    token.ThrowIfCancellationRequested();
                    if (pdf == null || !await Current())
                    {
                        Failed(AccountingFailure.Changed);
                        throw new BillingError("The PDF changed or cannot be read. Reload the invoices.", 409);
                    }
                    await audit.WriteAsync(customerId, actor.UserId, "accounting.download", "customer", customerId, "success",
                        new { revision, version, documentIdSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id))) }, token);
                    if (!await Current()) throw new BillingError("Invoice access changed. Reload the page.", 409);
                    http.Response.Headers.XContentTypeOptions = "nosniff";
                    return Results.File(pdf.Bytes, "application/pdf", pdf.FileName);
                }
                var result = await reads.Read(reader, link, connection, revision, token, Failed);
                if (!await Current()) return Changed();
                if (result.Unknown) return Unknown();
                static string Amount(decimal value) => value.ToString(CultureInfo.InvariantCulture);
                var amounts = result.Balances!.ToDictionary(p => p.Key, p => Amount(p.Value));
                if (balances) return Results.Ok(new { state = "ready", revision, result.LastGoodRead, balances = amounts });
                var invoices = result.Invoices!.OrderByDescending(view => view.Invoice.Date).Select(view =>
                {
                    var item = view.Invoice;
                    return new { item.Id, version = item.Version.ToString(CultureInfo.InvariantCulture), item.Number,
                        kind = item.Kind.ToString(), item.Date, item.Due, item.Currency, total = Amount(item.Total), open = Amount(item.Open),
                        item.Disputed, item.HasDocument, payment = view.Payment.ToString(), timing = view.Timing.ToString() };
                });
                return Results.Ok(new { state = "ready", revision, result.LastGoodRead, balances = amounts, invoices });
            }
            catch (TryLater later)
            {
                if (!later.Local)
                {
                    Failed(AccountingFailure.Throttled);
                    reads.Delay(later.Delay, revision);
                }
                http.Response.Headers.RetryAfter = Math.Ceiling(later.Delay.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                if (!await Current()) throw new BillingError("Invoice access changed. Reload the page.", 409);
                return Unknown();
            }
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            if (reads.Changed(revision)) return Changed();
            Failed(AccountingFailure.Timeout);
            return Unknown();
        }
        finally { if (entered) gate.Release(); }
    }
}
