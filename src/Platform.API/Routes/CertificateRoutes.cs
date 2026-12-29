using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services.Certificates;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Routes;

public static class CertificateRoutes
{
    private sealed record CreateCredential(string? Name, bool CanRead, bool CanWrite, DateTimeOffset? ExpiresAt,
        string[]? Actions, Guid[]? CustomerIds);

    // PostgreSQL stores this value as infinity. Clients read null.
    private static readonly DateTimeOffset Never = DateTimeOffset.MaxValue;

    internal static DateTimeOffset? Expiry(CertificateCredential c) => c.ExpiresAt == Never ? null : c.ExpiresAt;

    public static void MapCertificateRoutes(this IEndpointRouteBuilder app)
    {
        var machine = app.MapGroup("/api/v1/platform-certificate")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = CertificateAuthentication.Method })
            .SkipResolvedRequestContext();
        machine.MapGet("", StatusAsync).WithMetadata(new CertificateAccess(false));
        machine.MapGet("/deployments/{id}", DeploymentAsync).WithMetadata(new CertificateAccess(false));
        machine.MapPost("/deployments", SubmitAsync).WithMetadata(new CertificateAccess(true));

        var admin = app.MapGroup("/api/v1/admin/certificate").RequireAuthorization();
        admin.MapGet("", SettingsAsync);
        admin.MapPost("/preview", PreviewAsync);
        admin.MapPost("/deployments", InstallAsync);
        admin.MapPost("/internal", InstallAsync).WithMetadata(new InternalCertificate());
        admin.MapPost("/credentials", CreateAsync);
        admin.MapDelete("/credentials/{id:guid}", RevokeAsync);
        admin.MapDelete("/credentials/{id:guid}/record", DeleteAsync);
    }

    private static async Task<IResult> StatusAsync(HttpContext context, CertificateExchange exchange,
        CertificateOperations operations, CancellationToken token)
    {
        try
        {
            var host = exchange.Host();
            var deployment = await operations.ReadAsync(null, token);
            var certificate = await exchange.ServedAsync(host, token);
            var (customerCertificate, customerProblem) = await CustomerAsync(exchange, host, token);
            var row = CertificateAuthentication.Current(context);
            var actions = new List<string>();
            if (row.CanRead) actions.Add("platform-certificate:read");
            if (row.CanWrite) actions.Add("platform-certificate:write");
            return Results.Ok(new { host.InstanceId, platformVersion = exchange.Version, host.Hostname, host.ExternalHostname, host.CustomerHostname, host.Port,
                customerCertificate, customerCertificateCode = customerProblem?.Code,
                certificate, deployment, credential = new { ExpiresAt = Expiry(row), actions } });
        }
        catch (CertificateRefusal e) { return e.Result(); }
    }

    // A problem on the customer address must not hide the console certificate, which is needed to replace both.
    private static async Task<(ServedCertificate? Certificate, CertificateRefusal? Problem)> CustomerAsync(
        CertificateExchange exchange, CertificateHost host, CancellationToken token)
    {
        try { return (await exchange.CustomerCertificateAsync(host, token), null); }
        catch (CertificateRefusal e) { return (null, e); }
    }

    private static async Task<IResult> DeploymentAsync(string id, CertificateExchange exchange,
        CertificateOperations operations, CancellationToken token)
    {
        try
        {
            exchange.Host();
            return Guid.TryParseExact(id, "D", out var guid) && await operations.ReadAsync(guid, token) is { } view
                ? Results.Ok(view)
                : Results.NotFound(new { code = "DEPLOYMENT_NOT_FOUND", error = "Certificate deployment not found." });
        }
        catch (CertificateRefusal e) { return e.Result(); }
    }

    private static async Task<IResult> SubmitAsync(HttpContext context, CertificateOperations operations,
        IAuditService audit, CancellationToken token)
    {
        var credentialId = CertificateAuthentication.Current(context).Id;
        DeploymentInput? input = null;
        try
        {
            input = await DeploymentInput.ReadAsync(context.Request, token);
            var result = await operations.SubmitAsync(input.AsUpload(), credentialId, null, token);
            return Results.Json(result, statusCode: result.State == "installing" ? 202 : 200);
        }
        catch (CertificateRefusal e)
        {
            await audit.WriteAsync(null, null, "certificate.refused", "certificate_deployment",
                input == null ? null : Guid.Parse(input.DeploymentId), "failure", new { credentialId, e.Code }, token);
            return e.Result();
        }
    }

    private static bool IsAdmin(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        return context.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal);
    }

    private static IResult Forbidden() => Results.Json(new { code = "PARTNER_ADMIN_REQUIRED",
        message = "Only partner administrators can manage console certificates." }, statusCode: 403);

    internal static object Public(CertificateCredential c) =>
        new { c.Id, c.Name, c.CanRead, c.CanWrite, c.Actions, c.CustomerIds, c.CreatedAt, ExpiresAt = Expiry(c), c.LastUsedAt, c.RevokedAt };

    private static async Task<IResult> SettingsAsync(HttpContext context, CertificateExchange exchange,
        CertificateOperations operations, PlatformDbContext db, CancellationToken token)
    {
        if (!IsAdmin(context)) return Forbidden();
        ServedCertificate? certificate = null;
        ServedCertificate? customerCertificate = null;
        string? message = null;
        var automatic = false;
        try
        {
            var host = exchange.Host();
            automatic = host.SavedFingerprint is null; // Caddy issues and renews its internal certificate.
            certificate = await exchange.ServedAsync(host, token);
            (customerCertificate, var problem) = await CustomerAsync(exchange, host, token);
            message = problem?.Message;
        }
        catch (CertificateRefusal e) { message = e.Message; }
        var rows = await db.CertificateCredentials.AsNoTracking().OrderByDescending(c => c.CreatedAt).ToListAsync(token);
        var deployment = await operations.ReadAsync(null, token);
        return Results.Ok(new { certificate, customerCertificate, issuer = certificate?.Issuer, automatic, message,
            deployment, internalDeployment = deployment?.Automatic == true, credentials = rows.Select(Public) });
    }

    private static async Task<IResult> PreviewAsync(HttpContext context, CertificateExchange exchange, CancellationToken token)
    {
        if (!IsAdmin(context)) return Forbidden();
        try
        {
            var input = await CertificateUpload.ReadAsync(context.Request, true, token);
            var host = exchange.Host();
            var certificate = CertificateMaterial.Open(input, host).Certificate;
            var served = await exchange.ServedAsync(host, token);
            return Results.Ok(new { certificate, expectedFingerprint = served.Fingerprint, deploymentId = Guid.NewGuid() });
        }
        catch (CertificateRefusal e) { return e.Result(); }
    }

    private sealed record InternalCertificate;

    private static async Task<IResult> InstallAsync(HttpContext context, CertificateOperations operations,
        IAuditService audit, CancellationToken token)
    {
        if (!IsAdmin(context)) return Forbidden();
        var actor = context.GetRequiredResolvedRequestContext().UserId;
        CertificateUpload? input = null;
        try
        {
            input = context.GetEndpoint()?.Metadata.GetMetadata<InternalCertificate>() != null
                ? await CertificateUpload.ReadInternalAsync(context.Request, token)
                : await CertificateUpload.ReadAsync(context.Request, false, token);
            var result = await operations.SubmitAsync(input, null, actor, token);
            return Results.Json(result, statusCode: result.State == "installing" ? 202 : 200);
        }
        catch (CertificateRefusal e)
        {
            await audit.WriteAsync(null, actor, "certificate.refused", "certificate_deployment",
                input == null ? null : Guid.Parse(input.DeploymentId!), "failure", new { e.Code }, token);
            return e.Result();
        }
    }

    private static async Task<IResult> CreateAsync(HttpContext context, CreateCredential request,
        PlatformDbContext db, IAuditService audit, CancellationToken token)
    {
        if (!IsAdmin(context)) return Forbidden();
        var now = DateTimeOffset.UtcNow;
        var actions = request.Actions?.Distinct().ToArray() ?? [];
        if (actions.Any(action => !IntegrationActions.All.Contains(action)))
            return Results.BadRequest(new { code = "ACTION_INVALID", message = "Choose a supported read permission." });
        if (request.Name?.Trim() is not { Length: > 0 and <= 100 } name || name.Any(char.IsControl) ||
            !request.CanRead && !request.CanWrite && actions.Length == 0 || request.ExpiresAt <= now)
            return Results.BadRequest(new { code = "CREDENTIAL_INVALID",
                message = "Enter a name, choose a permission and select an expiry in the future." });
        var customerIds = request.CustomerIds?.Distinct().ToArray();
        if (customerIds != null && (customerIds.Length == 0 || !actions.Any(IntegrationActions.Customer.Contains) ||
            await db.Customers.CountAsync(c => customerIds.Contains(c.Id), token) != customerIds.Length))
            return Results.BadRequest(new { code = "CUSTOMER_SCOPE_INVALID",
                message = "Choose a customer permission and select at least one existing customer." });
        var id = Guid.NewGuid();
        var value = CertificateAuthentication.Issue(id, request.CanRead || request.CanWrite);
        var row = new CertificateCredential { Id = id, TokenHash = CertificateAuthentication.Hash(value),
            Name = name, CanRead = request.CanRead, CanWrite = request.CanWrite, Actions = actions, CustomerIds = customerIds,
            CreatedAt = now, ExpiresAt = request.ExpiresAt?.ToUniversalTime() ?? Never };
        db.CertificateCredentials.Add(row);
        await audit.WriteAsync(null, context.GetRequiredResolvedRequestContext().UserId,
            "certificate.credential.created", "certificate_credential", id, "success",
            new { row.CanRead, row.CanWrite, actions, customerIds, ExpiresAt = Expiry(row) }, token);
        return Results.Ok(new { credential = Public(row), token = value });
    }

    private static async Task<IResult> RevokeAsync(Guid id, HttpContext context,
        PlatformDbContext db, IAuditService audit, CancellationToken token)
    {
        if (!IsAdmin(context)) return Forbidden();
        await using var tx = await db.Database.BeginTransactionAsync(token);
        var row = await db.CertificateCredentials.FromSqlInterpolated(
            $"SELECT * FROM certificate_credentials WHERE id = {id} FOR UPDATE").SingleOrDefaultAsync(token);
        if (row == null) return Results.NotFound(new { message = "Credential not found. Refresh the page." });
        if (row.RevokedAt == null)
        {
            row.RevokedAt = DateTimeOffset.UtcNow;
            await audit.WriteAsync(null, context.GetRequiredResolvedRequestContext().UserId,
                "certificate.credential.revoked", "certificate_credential", id, "success", new { row.RevokedAt }, token);
            await tx.CommitAsync(token);
        }
        return Results.Ok(Public(row));
    }

    // Revoking stops the service. Deleting only clears an entry that can no longer sign in.
    private static async Task<IResult> DeleteAsync(Guid id, HttpContext context,
        PlatformDbContext db, IAuditService audit, CancellationToken token)
    {
        if (!IsAdmin(context)) return Forbidden();
        await using var tx = await db.Database.BeginTransactionAsync(token);
        var row = await db.CertificateCredentials.FromSqlInterpolated(
            $"SELECT * FROM certificate_credentials WHERE id = {id} FOR UPDATE").SingleOrDefaultAsync(token);
        if (row == null) return Results.NotFound(new { message = "Credential not found. Refresh the page." });
        if (row.RevokedAt == null && row.ExpiresAt > DateTimeOffset.UtcNow)
            return Results.Conflict(new { code = "CREDENTIAL_ACTIVE", message = "Revoke this credential before you delete it." });
        // The outcome of a running deployment is still recorded for its credential.
        if (await db.CertificateDeployments.AnyAsync(d => d.CredentialId == id && d.State == "installing", token))
            return Results.Conflict(new { code = "DEPLOYMENT_RUNNING", message = "This credential has a certificate deployment in progress. Try again when it has finished." });
        await db.CertificateDeployments.Where(d => d.CredentialId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.CredentialId, (Guid?)null), token);
        db.CertificateCredentials.Remove(row);
        await audit.WriteAsync(null, context.GetRequiredResolvedRequestContext().UserId,
            "certificate.credential.deleted", "certificate_credential", id, "success", new { row.Name }, token);
        await tx.CommitAsync(token);
        return Results.Ok(new { id, deleted = true });
    }
}
