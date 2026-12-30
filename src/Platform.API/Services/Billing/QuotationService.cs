using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services.Billing;

internal sealed record QuotationChange(DateTimeOffset UpdatedAt, EstimateInput? Estimate = null, string? Note = null, bool Confirm = false);

internal sealed class QuotationService(PlatformDbContext db, EstimateService estimates, LicenseCatalog catalog,
    ILicenseOfferChecker offers, ILicenseCommerceService requests, IAuditService audit)
{
    // This is the entire financial snapshot. Keep the customer's printed name with the first line.
    private sealed record Line(EstimateItem Item, string Name, decimal UnitPrice, string? Customer, Guid? RequestId = null);
    private static Line[] Lines(Quotation q) => JsonSerializer.Deserialize<Line[]>(q.Items, JsonSerializerOptions.Web)!;
    private static string Label(Quotation q) => FormattableString.Invariant($"Q-{q.Number:D6} v{q.Version}");
    private static BillingError Missing() => new("This quotation is unavailable. Reload Quotations.", 404);
    private static BillingError Changed() => new("This quotation changed. Reload Quotations and check the latest version.", 409);
    private static DateTimeOffset Now() => DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    internal static bool Expired(DateOnly until, DateTimeOffset instant) => SubscriptionDates.LocalDate(instant) > until;

    private static EstimateDocument Document(Quotation q, Line[] lines)
    {
        var created = SubscriptionDates.LocalDate(q.CreatedAt);
        return new(lines[0].Customer!, created, q.ValidUntil.DayNumber - created.DayNumber, q.PriceListMonth,
            q.Currency, lines.Select(l => new EstimateLine(l.Name, l.Item.TermDuration, Pricing.Plan(l.Item.BillingPlan),
                l.Item.Quantity, l.UnitPrice)).ToArray(), q.Note, Label(q));
    }

    private static string Amount(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private static object View(Quotation q, bool staff, DateOnly today, bool replaced = false)
    {
        var lines = Lines(q);
        var doc = Document(q, lines);
        return new
        {
            q.Id, q.Number, q.Version, label = Label(q), q.Status, q.Currency, q.Note, q.PriceListMonth,
            q.ValidUntil, expired = today > q.ValidUntil, q.CreatedAt, q.SentAt, q.AnsweredAt, q.AnswerNote, q.ConvertedAt, q.UpdatedAt,
            replaced, items = lines.Select(l => new
            {
                l.Item, l.Name, unitPrice = Amount(l.UnitPrice), total = Amount(l.Item.Quantity * l.UnitPrice),
                requestId = staff ? l.RequestId : null
            }),
            totals = doc.Totals.Select(t => new { t.BillingCycle, amount = Amount(t.Amount) })
        };
    }

    private IQueryable<Quotation> Visible(Guid customerId, bool staff) =>
        db.Quotations.AsNoTracking().Where(q => q.CustomerId == customerId && (staff || q.Status != "draft")
            && db.Customers.Any(c => c.Id == q.CustomerId && c.Status == "active"));

    internal async Task<IResult> PdfAsync(Guid customerId, Guid id, bool staff, CancellationToken token)
    {
        var q = await Visible(customerId, staff).SingleOrDefaultAsync(q => q.Id == id, token) ?? throw Missing();
        return Results.File(EstimatePdf.Render(Document(q, Lines(q))), "application/pdf", $"STYRIMP-Q-{q.Number:D6}-v{q.Version}.pdf");
    }

    // A deleted replacement must not reopen an earlier declined version or allow reusing its reference.
    private sealed record Removed(int Number, int Version, bool Published);
    private IQueryable<Removed> Deleted() => db.Database.SqlQuery<Removed>($"""
        SELECT (detail->>'Number')::integer AS "Number", (detail->>'Version')::integer AS "Version",
            (detail->>'Published')::boolean AS "Published"
        FROM audit_events WHERE action = 'quotation.deleted'
        """);

    internal async Task<object> ListAsync(Guid customerId, bool staff, IQueryCollection query, CancellationToken token)
    {
        var today = SubscriptionDates.LocalDate(Now());
        // Staff must not read an empty list as "there are none". A suspended customer cannot sign in at all.
        // The page clears its rows, details and editor on a 403.
        if (staff && await db.Customers.AnyAsync(c => c.Id == customerId && c.Status != "active", token))
            throw new BillingError("Quotations are unavailable while this customer is suspended.", 403);
        var search = query["search"].ToString().Trim().ToLowerInvariant();
        if (search.Length > 100 || search.Any(char.IsControl)) throw new BillingError("Search with up to 100 characters.");
        var rows = Visible(customerId, staff);
        if (search.Length > 0)
        {
            var ids = db.Database.SqlQuery<Guid>($"""
                SELECT id AS "Value" FROM quotations WHERE customer_id = {customerId}
                AND ({staff} OR status <> 'draft') AND
                (strpos(lower('q-' || lpad(number::text, greatest(6,length(number::text)), '0') || ' v' || version), {search}) > 0
                OR EXISTS (SELECT FROM jsonb_array_elements(items) i WHERE strpos(lower(i->>'name'), {search}) > 0))
                """);
            rows = rows.Where(q => ids.Contains(q.Id));
        }
        rows = query["requests"].ToString() switch
        {
            "" or "all" => rows,
            "created" => rows.Where(q => q.ConvertedAt != null),
            "none" => rows.Where(q => q.ConvertedAt == null),
            _ => throw new BillingError("Choose a request filter.")
        };
        var grouped = rows.Select(q => new { Row = q, State = q.ValidUntil < today && q.ConvertedAt == null &&
            (q.Status == "sent" || q.Status == "accepted" || q.Status == "declined") ? "expired" : q.Status });
        var counts = await grouped.GroupBy(x => x.State).Select(g => new { State = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.State, x => x.Count, token);
        counts["all"] = counts.Values.Sum();
        var state = query["state"].ToString();
        if (state.Length == 0) state = "all";
        if (state != "all") grouped = grouped.Where(x => x.State == state);
        if (query.TryGetValue("cursor", out var cursor))
        {
            if (cursor.ToString().Split('-') is not [var n, var v] || !int.TryParse(n, out var number) || !int.TryParse(v, out var version))
                throw new BillingError("Reload Quotations to continue.");
            grouped = grouped.Where(x => x.Row.Number < number || (x.Row.Number == number && x.Row.Version < version));
        }
        var deleted = Deleted();
        var page = await grouped.OrderByDescending(x => x.Row.Number).ThenByDescending(x => x.Row.Version).Take(51)
            .Select(x => new
            {
                x.Row, Replaced = x.Row.Status == "declined" &&
                    (db.Quotations.Any(q => q.CustomerId == customerId && q.Number == x.Row.Number &&
                        q.Version > x.Row.Version && q.SentAt != null) ||
                     deleted.Any(d => d.Number == x.Row.Number && d.Version > x.Row.Version && d.Published))
            }).ToArrayAsync(token);
        return new
        {
            counts, total = counts.GetValueOrDefault(state),
            items = page.Take(50).Select(x => View(x.Row, staff, today, x.Replaced)),
            nextCursor = page.Length > 50 ? $"{page[49].Row.Number}-{page[49].Row.Version}" : null
        };
    }

    private async Task<Customer> LockCustomerAsync(Guid id, CancellationToken token)
    {
        var c = await db.Customers.FromSql($"SELECT * FROM customers WHERE id = {id} FOR SHARE")
            .AsNoTracking().SingleOrDefaultAsync(token) ?? throw Missing();
        if (c.Status != "active") throw new BillingError("Quotations are unavailable while this customer is suspended.", 409);
        return c;
    }

    private async Task PriceAsync(Quotation q, EstimateInput input, CancellationToken token)
    {
        var doc = await estimates.DocumentAsync(q.CustomerId, input, catalog, token);
        q.Items = JsonSerializer.Serialize(doc.Lines.Select((l, i) =>
        {
            var key = input.Items[i].Key();
            var plan = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(key.Plan.ToLowerInvariant());
            return new Line(new(key.Product, key.Sku, key.Term, plan, l.Quantity), l.Name, l.UnitPrice, i == 0 ? doc.Customer : null);
        }), JsonSerializerOptions.Web);
        q.Note = doc.Note;
        q.Currency = doc.Currency;
        q.PriceListMonth = doc.Month;
        q.ValidUntil = doc.ValidUntil;
    }

    internal async Task<object> CreateAsync(Guid customerId, Guid userId, EstimateInput input, CancellationToken token)
    {
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await LockCustomerAsync(customerId, token);
        var q = new Quotation { Id = Guid.NewGuid(), CustomerId = customerId, CreatedBy = userId, Version = 1 };
        await PriceAsync(q, input, token);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(716279, 0)", token);
        q.Number = 1 + Math.Max(await db.Quotations.MaxAsync(x => (int?)x.Number, token) ?? 0,
            await Deleted().MaxAsync(x => (int?)x.Number, token) ?? 0);
        q.CreatedAt = q.UpdatedAt = Now();
        db.Quotations.Add(q);
        await audit.WriteAsync(customerId, userId, "quotation.created", "quotation", q.Id, "success", new { q.Number, q.Version }, token);
        await tx.CommitAsync(token);
        return View(q, true, SubscriptionDates.LocalDate(q.CreatedAt));
    }

    internal async Task<object> ChangeAsync(Guid customerId, Guid id, ResolvedRequestContext actor, string operation,
        QuotationChange change, CancellationToken token)
    {
        var staff = actor.IsPartnerUser;
        var user = actor.UserId;
        await using var tx = await db.Database.BeginTransactionAsync(token);
        var customer = await LockCustomerAsync(customerId, token);
        bool Enabled(string key) => customer.AllowedModules.Contains(key, StringComparer.OrdinalIgnoreCase) &&
            !customer.DisabledModules.Contains(key, StringComparer.OrdinalIgnoreCase);
        if (!staff && (!Enabled("prices") || !Enabled("licenses") || !CustomerRoles.CanRequestLicenses(actor.Roles)
            || customer.LicensesCommerceMode is not ("approval_required" or "self_service")))
            throw new BillingError("You need permission to request licenses to answer a quotation.", 403);
        var number = await Visible(customerId, staff).Where(q => q.Id == id).Select(q => (int?)q.Number).SingleOrDefaultAsync(token)
            ?? throw Missing();
        // Take the family lock before reading versions. A concurrent revision may have just inserted a new row.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(716279, {number})", token);
        var family = await db.Quotations.FromSql($"""
            SELECT * FROM quotations WHERE customer_id = {customerId} AND number = {number} ORDER BY version FOR UPDATE
            """).ToListAsync(token);
        var q = family.SingleOrDefault(x => x.Id == id) ?? throw Changed();
        if (q.UpdatedAt != change.UpdatedAt || q.ConvertedAt != null) throw Changed();
        var now = Now();
        var today = SubscriptionDates.LocalDate(now);
        var expired = Expired(q.ValidUntil, now);
        var detail = new { q.Number, q.Version };
        var next = now > q.UpdatedAt ? now : q.UpdatedAt.AddMilliseconds(1);
        switch (operation)
        {
            case "edit" when staff && q.Status == "draft":
                await PriceAsync(q, change.Estimate ?? throw new BillingError("Choose products for this quotation."), token);
                q.UpdatedAt = next;
                await audit.WriteAsync(customerId, user, "quotation.edited", "quotation", id, "success", detail, token);
                break;
            case "revise" when staff && q.Status is "sent" or "declined" or "withdrawn":
                if (family[^1] != q) throw Changed();
                var last = await Deleted().Where(x => x.Number == number).MaxAsync(x => (int?)x.Version, token) ?? 0;
                var draft = new Quotation { Id = Guid.NewGuid(), CustomerId = customerId, Number = number,
                    Version = Math.Max(q.Version, last) + 1, CreatedAt = now, UpdatedAt = now, CreatedBy = user };
                await PriceAsync(draft, new(Lines(q).Select(l => l.Item).ToArray(), Note: q.Note), token);
                db.Quotations.Add(draft);
                q = draft;
                await audit.WriteAsync(customerId, user, "quotation.revised", "quotation", q.Id, "success", new { q.Number, q.Version }, token);
                break;
            case "send" when staff && q.Status == "draft":
                if (family.Any(x => x.Status == "accepted"))
                    throw new BillingError("The customer accepted the previous version. Withdraw it or delete this draft.", 409);
                if (expired) throw new BillingError("This draft expired. Edit its validity before sending.", 409);
                if (!Enabled("prices")) throw new BillingError("Enable prices for this customer before sending a quotation.", 409);
                if (family.SingleOrDefault(x => x.Status == "sent") is { } previous)
                {
                    previous.Status = "superseded";
                    previous.UpdatedAt = now;
                    await audit.WriteAsync(customerId, user, "quotation.superseded", "quotation", previous.Id, "success",
                        new { previous.Number, previous.Version }, token);
                }
                q.Status = "sent";
                q.SentAt = now;
                q.SentBy = user;
                q.UpdatedAt = next;
                await audit.WriteAsync(customerId, user, "quotation.sent", "quotation", id, "success", detail, token);
                break;
            case "accept" or "decline" when !staff && q.Status is "sent" or "accepted" or "declined":
                if (expired) throw new BillingError("This quotation expired. Ask your partner for a new one.", 409);
                if (family.Any(x => x.Version > q.Version && x.SentAt != null) ||
                    await Deleted().AnyAsync(x => x.Number == number && x.Version > q.Version && x.Published, token))
                    throw new BillingError("A newer version was sent. Check Quotations before answering.", 409);
                EstimateService.CheckNote(change.Note);
                q.Status = operation == "accept" ? "accepted" : "declined";
                q.AnsweredAt = now;
                q.AnsweredBy = user;
                q.AnswerNote = change.Note?.Trim();
                q.UpdatedAt = next;
                await audit.WriteAsync(customerId, user, operation == "accept" ? "quotation.accepted" : "quotation.declined",
                    "quotation", id, "success", detail, token);
                break;
            case "withdraw" when staff && q.Status is "sent" or "accepted":
                q.Status = "withdrawn";
                q.UpdatedAt = next;
                await audit.WriteAsync(customerId, user, "quotation.withdrawn", "quotation", id, "success", detail, token);
                break;
            case "delete" when staff:
                if (!change.Confirm) throw new BillingError("Confirm deletion of this quotation version.");
                db.Quotations.Remove(q);
                await audit.WriteAsync(customerId, user, "quotation.deleted", "quotation", id, "success",
                    new { q.Number, q.Version, Published = q.SentAt != null }, token);
                break;
            case "convert" when staff && q.Status == "accepted":
                if (!Enabled("licenses")) throw new BillingError("Enable licenses for this customer before creating requests.", 403);
                if (family.Any(x => x.Status == "draft"))
                    throw new BillingError("Delete the newer draft before creating requests from this version.", 409);
                if (expired) throw new BillingError("This quotation expired. Create a new quotation before making requests.", 409);
                await ConvertAsync(q, customer, actor, token);
                q.ConvertedAt = now;
                q.UpdatedAt = next;
                await audit.WriteAsync(customerId, user, "quotation.converted", "quotation", id, "success", detail, token);
                break;
            default: throw Changed();
        }
        await tx.CommitAsync(token);
        return operation == "delete" ? new { id } : View(q, staff, today);
    }

    private async Task ConvertAsync(Quotation q, Customer customer, ResolvedRequestContext actor, CancellationToken token)
    {
        var lines = Lines(q);
        var inputs = lines.Select((line, i) => new CreateLicenseCommerceActionInput
        {
            ActionType = "buy", TargetOfferId = line.Item.ProductId, TargetSkuId = $"{line.Item.ProductId}:{line.Item.SkuId}",
            RequestedQuantity = line.Item.Quantity, TermDuration = line.Item.TermDuration, BillingPlan = line.Item.BillingPlan,
            ConfirmationNote = $"{Label(q)}, line {i + 1}"
        }).ToArray();
        var partner = new AuthenticatedUserContext { UserId = actor.UserId, IsPartnerUser = true, Roles = actor.Roles };
        try
        {
            foreach (var input in inputs)
            {
                LicenseRequestPolicy.ValidateRequest(customer.LicensesCommerceMode, input);
                if (await offers.CheckAsync(q.CustomerId, input, token) == null)
                    throw new BillingError("The catalogue is unavailable. Check the price list and try again.", 409);
            }
            for (var i = 0; i < inputs.Length; i++)
            {
                var request = await requests.CreateActionAsync(q.CustomerId, inputs[i], partner, false, token);
                lines[i] = lines[i] with { RequestId = request.Id };
            }
            q.Items = JsonSerializer.Serialize(lines, JsonSerializerOptions.Web);
        }
        catch (LicenseRequestRejectedException ex)
        {
            throw new BillingError(ex.Message, ex.IsForbidden ? 403 : 409);
        }
    }
}
