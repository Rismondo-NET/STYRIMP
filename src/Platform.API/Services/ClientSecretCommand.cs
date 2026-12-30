using Platform.Core.Infrastructure;
using Platform.Core.Services;
using Platform.Devices.Modules.Autopilot;

namespace Platform.API.Services;

public static class ClientSecretCommand
{
    public static async Task<int> RunAsync(string[] args, IServiceProvider services)
    {
        try
        {
            // The installed updater reads the same activation as the API, including after a return.
            if (args is ["--client-secrets", "staff-binding"] or ["--client-secrets", "staff-binding", "--activated-at"])
            {
                var store = services.GetRequiredService<EncryptedClientSecretStore>();
                var activation = store.Msp();
                if (activation.ClientId == Guid.Empty || activation.ConfirmBy.HasValue || store.MspJournalPending()) return 1;
                var binding = activation.Generation == Guid.Empty ? "installation" : $"{activation.ClientId:D}/{activation.Generation:D}";
                if (args.Length == 3 && activation.ActivatedAt is { } at) binding += $"/{at.UtcDateTime:O}";
                Console.WriteLine(binding);
                return 0;
            }
            if (args is ["--client-secrets", "active-replacement", var appKey])
            {
                var store = services.GetRequiredService<EncryptedClientSecretStore>();
                if (!store.HasActiveReplacement(appKey)) return 1;
                Console.WriteLine("active");
                return 0;
            }
            if (args is ["--client-secrets", "check"])
            {
                // restore.sh asks before it replaces the store. Nothing is written and no value is printed.
                var candidate = services.GetRequiredService<EncryptedClientSecretStore>();
                candidate.Read();
                candidate.ReadPending();
                candidate.Read(true);
                candidate.ReadPending(true);
                candidate.CheckApps();
                services.GetRequiredService<AccountingTokenStore>().CheckArchive();
                var active = candidate.Msp();
                Console.WriteLine("The encrypted client secrets can be read.");
                if (active.ClientId != Guid.Empty) Console.WriteLine($"MSP client ID: {active.ClientId:D}.");
                if (active.ConfirmBy != null) Console.WriteLine("This switch is unconfirmed. Restore returns to the previous MSP app.");
                return 0;
            }
            if (args.Length < 5 || args[0] != "--client-secrets" || args[1] is not ("replace" or "clear" or "clear-app" or "back" or "force-back" or "force-switch" or "discard" or "finish" or "switch" or "prepare" or "review"))
            {
                throw new ClientSecretException("CREDENTIAL_COMMAND_INVALID", Usage(), 400);
            }
            var command = args[1];
            var key = args[2];
            if (command == "force-switch" && key != ClientSecretKeys.AzureAd)
                throw new ClientSecretException("CREDENTIAL_COMMAND_INVALID", "Only the MSP app supports force-switch.", 400);
            if (command == "force-switch") Console.Error.WriteLine("Emergency switch without trial or automatic return. Staff must sign in again. Keep SSH access open.");
            if (command == "switch" && key == ClientSecretKeys.AzureAd)
                throw new ClientSecretException("APP_TRIAL_REQUIRED", "Use the console for a trial sign-in or force-switch for emergency recovery.", 409);
            var app = command is not ("replace" or "clear" or "clear-app");
            if (app || command == "clear-app") ClientSecretRotationService.EnsureReplaceable(key);
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var index = 3; index < args.Length; index += 2)
            {
                if (index + 1 >= args.Length || args[index] is not ("--expires-at" or "--reason" or "--client-id" or "--revision") ||
                    !options.TryAdd(args[index], args[index + 1]))
                {
                    throw new ClientSecretException("CREDENTIAL_COMMAND_INVALID", Usage(), 400);
                }
            }
            if (!options.TryGetValue("--reason", out var reason) || string.IsNullOrWhiteSpace(reason) || reason.Length > 500)
            {
                throw new ClientSecretException("CREDENTIAL_REASON_REQUIRED", "Provide a recovery reason of at most 500 characters. Do not include any secret in the reason.", 400);
            }
            reason = RedactIds(reason);
            var needsReview = app && command is not ("prepare" or "review");
            Guid reviewed = default;
            if (needsReview ? !Guid.TryParseExact(options.GetValueOrDefault("--revision"), "D", out reviewed) : options.ContainsKey("--revision"))
                throw new ClientSecretException("CREDENTIAL_COMMAND_INVALID", "Use review first. Supply its --revision only for switch, force-switch, back, force-back, discard or finish.", 400);
            Guid? clientId = null;
            if (options.TryGetValue("--client-id", out var id))
            {
                if (command != "prepare" && (command != "replace" || key != ClientSecretKeys.Customer) || !Guid.TryParseExact(id, "D", out var parsed))
                    throw new ClientSecretException("CREDENTIAL_COMMAND_INVALID", Usage(), 400);
                clientId = parsed;
            }
            if ((command == "prepare" || command == "replace" && key == ClientSecretKeys.Customer) && clientId is null)
                throw new ClientSecretException("CREDENTIAL_COMMAND_INVALID", "Provide --client-id with the application ID.", 400);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            using var scope = services.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<ClientSecretRotationService>();
            async Task ChangeApp(string? value = null, DateTimeOffset? expires = null)
            {
                var revision = needsReview ? reviewed : (await service.GetMetadataAsync(cancellation.Token))
                    .Credentials.Single(c => c.Key == key).Revision!.Value;
                if (command == "force-back") await ReportRecoveryAsync(services);
                var result = await service.ChangeAppAsync(key, command, revision, null, cancellation.Token,
                    clientId, value, expires, reason.Trim());
                if (result.Impact is { } impact)
                {
                    Console.WriteLine(key == ClientSecretKeys.AzureAd
                        ? $"Staff accounts: {impact.Staff}. All staff must sign in again. Customers stay signed in."
                        : key == ClientSecretKeys.Customer
                        ? $"Sign-in enabled for {impact.Customers} customers. Approved people: {impact.Approved}. Everyone must sign in again. Get consent again in every directory."
                        : $"Customers: {impact.Customers}. Syncs, device changes, costs and invoices use the selected app. Write rights are not verified.");
                    if (key == ClientSecretKeys.PartnerCenter)
                        ReportDevices(impact.DeviceOperations, impact.UnknownDeviceOperations);
                    Console.WriteLine($"Use --revision {result.Metadata.Credentials.Single(c => c.Key == key).Revision:D} for the next step.");
                }
            }
            if (app && command != "prepare")
            {
                if (options.ContainsKey("--expires-at")) throw new ClientSecretException("CREDENTIAL_COMMAND_INVALID", Usage(), 400);
                await ChangeApp();
            }
            else if (command is "clear" or "clear-app")
            {
                if (options.ContainsKey("--expires-at"))
                {
                    throw new ClientSecretException("CREDENTIAL_COMMAND_INVALID", Usage(), 400);
                }
                await ReportRecoveryAsync(services);
                if (command == "clear-app") await service.ClearAppAsync(key, reason.Trim(), cancellation.Token);
                else await service.ClearAsync(key, reason.Trim(), cancellation.Token,
                    () => Console.WriteLine("Removed the unreadable accounting token. Save a replacement in Settings > Accounting."));
            }
            else
            {
                EncryptedClientSecretStore.EnsureSupported(key);
                if (!options.TryGetValue("--expires-at", out var expiryText) ||
                    !DateTimeOffset.TryParse(expiryText, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var expiry))
                {
                    throw new ClientSecretException("CREDENTIAL_EXPIRY_INVALID", "Provide --expires-at as an ISO 8601 UTC timestamp.", 400);
                }
                if (!Console.IsInputRedirected)
                {
                    throw new ClientSecretException("CREDENTIAL_STDIN_REQUIRED", "Provide the replacement through standard input. Never put a client secret in command arguments.", 400);
                }
                var buffer = new char[8195];
                var count = 0;
                while (count < buffer.Length)
                {
                    var read = await Console.In.ReadAsync(buffer.AsMemory(count), cancellation.Token);
                    if (read == 0)
                    {
                        break;
                    }
                    count += read;
                }
                var value = new string(buffer, 0, count).TrimEnd('\r', '\n');
                Array.Clear(buffer);
                if (count == buffer.Length || value.Length > 8192)
                {
                    throw new ClientSecretException("CREDENTIAL_VALUE_INVALID", "The replacement is too long. Use a client secret of at most 8,192 characters.", 400);
                }
                if (value.Length != 0 && reason.Contains(value, StringComparison.Ordinal))
                    throw new ClientSecretException("CREDENTIAL_REASON_INVALID", "Keep secret values out of the recovery reason.", 400);
                // Service performs a second revision check under the inter-process lock.
                if (app) await ChangeApp(value, expiry);
                else
                {
                    var revision = (await service.GetMetadataAsync(cancellation.Token)).Credentials.Single(c => c.Key == key).Revision!.Value;
                    await service.ReplaceAsync(key, value, expiry, revision, null, "break-glass", reason.Trim(), cancellation.Token, clientId);
                }
            }
            Console.WriteLine("Client secret recovery completed. Changes are listed in Activity.");
            return 0;
        }
        catch (ClientSecretException exception)
        {
            Console.Error.WriteLine(RedactIds(exception.Message));
            return 1;
        }
        catch
        {
            Console.Error.WriteLine("Client secret recovery could not be confirmed. Check encrypted storage and the audit database, then retry.");
            return 1;
        }
    }

    private static void ReportDevices(int? running, int? unknown)
    {
        Console.WriteLine($"Running device operations: {running}. Device operations with an unknown result: {unknown}.");
        if (unknown > 0)
            Console.WriteLine("Unknown results do not block the switch. Keep the previous app until you have checked those devices in Partner Center.");
    }

    private static async Task ReportRecoveryAsync(IServiceProvider services)
    {
        // Recovery must remain available even if a device table is busy or counts cannot be read.
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var scope = services.CreateScope();
            var counts = await DeviceOperationReader.CountForSwitchAsync(
                scope.ServiceProvider.GetRequiredService<PlatformDbContext>(), timeout.Token);
            ReportDevices(counts.Running, counts.Unknown);
            if (counts.Running > 0) Console.WriteLine("Recovery will proceed. Check running operations in Partner Center.");
        }
        catch
        {
            Console.WriteLine("Device counts are unavailable. Recovery will proceed. Check devices in Partner Center.");
        }
    }

    private static string RedactIds(string text) => System.Text.RegularExpressions.Regex.Replace(text,
        @"(?i)[0-9a-f]{8}(-?[0-9a-f]{4}){3}-?[0-9a-f]{12}", "[ID]");

    private static string Usage() => "Usage: --client-secrets replace KEY [--client-id GUID] --expires-at ISO-UTC --reason REASON (secret via stdin), --client-secrets clear-app KEY --reason REASON, or --client-secrets clear KEY|apps|all --reason REASON. For app changes see client-secrets.sh --help.";
}
