using Platform.API.Services;
using System.Text.Json;
using Platform.Core.Modules.Customers;
using Platform.Devices.Modules.Autopilot;

namespace Platform.API.Routes;

public static class DeviceOperationRoutes
{
    public static void MapDeviceOperationRoutes(this IEndpointRouteBuilder app,
        Func<IEnumerable<string>, bool> hasPartnerRole, Func<IEnumerable<string>, bool> hasCustomerDeviceWriteRole)
    {
        Map("/api/v1/customers/{customerId:guid}/devices/autopilot", false);
        Map("/api/v1/admin/customers/{customerId:guid}/devices/autopilot", true);

        void Map(string prefix, bool admin)
        {
            var group = app.MapGroup(prefix).RequireAuthorization();
            if (admin) group.OpenToDeviceOperators();
            else group.RequireCustomerScope().OpenToCustomers().RequireModule("autopilot");

            bool Allowed(HttpContext context)
            {
                var roles = context.GetRequiredResolvedRequestContext().Roles;
                return admin ? hasPartnerRole(roles) : hasCustomerDeviceWriteRole(roles);
            }

            group.MapGet("/operations", async (Guid customerId, HttpContext context, DeviceOperationReader reader, CancellationToken token) =>
            {
                if (!Allowed(context)) return Forbidden();
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok(new { items = await reader.RecentAsync(customerId, token) });
            });
            group.MapGet("/operations/{operationId:guid}", async (Guid customerId, Guid operationId, HttpContext context,
                DeviceOperationReader reader, CancellationToken token) =>
            {
                if (!Allowed(context)) return Forbidden();
                context.Response.Headers.CacheControl = "no-store";
                var result = await reader.GetAsync(customerId, operationId, token);
                return result == null ? JsonError(404, "OPERATION_NOT_FOUND", "This operation was not found. Refresh the list.") : Results.Ok(result);
            });

            foreach (var preview in new[] { true, false })
            {
                group.MapPost(preview ? "/moves/preflight" : "/moves", async (Guid customerId, HttpContext context,
                    IConfiguration configuration, DeviceOperationQueue jobs, CancellationToken token) =>
                {
                    if (!Allowed(context)) return Forbidden();
                    if (!DeviceProviderWrites.AreEnabled(configuration))
                        return JsonError(403, DeviceProviderWrites.DisabledCode, DeviceProviderWrites.DisabledMessage);
                    if (!jobs.Enabled)
                        return JsonError(403, DeviceProviderWrites.DisabledCode, DeviceMoveService.JobsDisabled);

                    try
                    {
                        if (!context.Request.HasJsonContentType()) return InvalidRequest();
                        var request = await context.Request.ReadFromJsonAsync<DeviceMoveRequest>(token);
                        if (request == null) return InvalidRequest();
                        var service = context.RequestServices.GetRequiredService<DeviceMoveService>();
                        var result = await service.PrepareAsync(customerId, context.GetRequiredResolvedRequestContext().UserId,
                            request, preview, token);
                        return Results.Json(result, statusCode: preview ? 200 : 202);
                    }
                    catch (JsonException) { return InvalidRequest(); }
                    catch (PartnerCenterDeviceGroupOperationException ex) { return JsonError(ex.StatusCode, ex.ErrorCode, ex.Message); }
                    catch (PartnerCenterApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                    {
                        if (ex.RetryAfter != null) context.Response.Headers.RetryAfter = ex.RetryAfter;
                        return JsonError(429, "PROVIDER_THROTTLED", "Partner Center is busy. Try again later.");
                    }
                    catch (Exception ex) when (PartnerCenterFailure.Is(ex, token))
                    {
                        return JsonError(502, "PARTNER_CENTER_REQUEST_FAILED", "Could not check the devices in Partner Center. Try again later.");
                    }
                    catch (Exception) when (!token.IsCancellationRequested)
                    {
                        return JsonError(503, "MOVE_UNAVAILABLE", "Could not confirm the move request. Check recent operations before trying again.");
                    }
                });
            }
        }
    }

    private static IResult Forbidden() => JsonError(403, "FORBIDDEN", "You do not have permission to manage Autopilot devices. Ask your administrator for a role that can change devices.");
    private static IResult InvalidRequest() => JsonError(400, "VALIDATION_FAILED", "Check the selected devices and target Device Group.");
    private static IResult JsonError(int status, string code, string message) =>
        Results.Json(new { error = new { code, message, details = Array.Empty<object>() } }, statusCode: status);
}
