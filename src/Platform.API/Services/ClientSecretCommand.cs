using Platform.Core.Services;

namespace Platform.API.Services;

public static class ClientSecretCommand
{
    public static async Task<int> RunAsync(string[] args, IServiceProvider services)
    {
        try
        {
            if (args is ["--client-secrets", "check"])
            {
                // restore.sh asks before it replaces the store. Nothing is written and no value is printed.
                var candidate = services.GetRequiredService<EncryptedClientSecretStore>();
                candidate.Read();
                candidate.ReadPending();
                candidate.Read(true);
                candidate.ReadPending(true);
                candidate.CheckApps();
                Console.WriteLine("The encrypted client secrets can be read.");
                return 0;
            }
            if (args.Length < 5 || args[0] != "--client-secrets" || args[1] is not ("replace" or "clear" or "back" or "force-back" or "discard" or "finish" or "switch" or "prepare" or "review"))
            {
                throw new ClientSecretException("CREDENTIAL_COMMAND_INVALID", Usage(), 400);
            }
            var command = args[1];
            var key = args[2];
            var app = command is not ("replace" or "clear");
            if (app) ClientSecretRotationService.EnsureReplaceable(key);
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
                throw new ClientSecretException("CREDENTIAL_COMMAND_INVALID", "Use review first. Supply its --revision only for switch, back, force-back, discard or finish.", 400);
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
                var result = await service.ChangeAppAsync(key, command, revision, null, cancellation.Token,
                    clientId, value, expires, reason.Trim());
                if (result.Impact is { } impact)
                {
                    Console.WriteLine(key == ClientSecretKeys.Customer
                        ? $"Sign-in enabled for {impact.Customers} customers. Approved people: {impact.Approved}. Everyone must sign in again. Get consent again in every directory."
                        : $"Customers: {impact.Customers}. Blocking device operations: {impact.DeviceOperations}. Syncs, device changes, costs and invoices use the selected app. Write rights are not verified.");
                    Console.WriteLine($"Use --revision {result.Metadata.Credentials.Single(c => c.Key == key).Revision:D} for the next step.");
                }
            }
            if (app && command != "prepare")
            {
                if (options.ContainsKey("--expires-at")) throw new ClientSecretException("CREDENTIAL_COMMAND_INVALID", Usage(), 400);
                await ChangeApp();
            }
            else if (command == "clear")
            {
                if (options.ContainsKey("--expires-at"))
                {
                    throw new ClientSecretException("CREDENTIAL_COMMAND_INVALID", Usage(), 400);
                }
                await service.ClearAsync(key, reason.Trim(), cancellation.Token);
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
            Console.WriteLine("Client secret recovery completed and audited.");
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

    private static string RedactIds(string text) => System.Text.RegularExpressions.Regex.Replace(text,
        @"(?i)[0-9a-f]{8}(-?[0-9a-f]{4}){3}-?[0-9a-f]{12}", "[ID]");

    private static string Usage() => "Usage: --client-secrets replace KEY [--client-id GUID] --expires-at ISO-UTC --reason REASON (secret via stdin), or --client-secrets clear KEY|apps|all --reason REASON. For app changes see client-secrets.sh --help.";
}
