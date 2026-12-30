using Platform.Core.Services;
using System.Text.RegularExpressions;
using Platform.API.Routes;

namespace Platform.Tests;

public sealed class ActivityActionTests
{
    [Fact]
    public void Every_audit_write_has_an_explicit_description_and_audience()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Platform.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var actions = new HashSet<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin" or "Migrations")) continue;
            var code = File.ReadAllText(file);
            // Inspect the action argument, including both branches of a conditional.
            // New ways of constructing an action must teach this check how to follow them.
            foreach (Match call in Regex.Matches(code, @"\.WriteAsync\s*\((?:[^,;]+,){2}\s*([^,;]+),"))
            {
                var argument = call.Groups[1].Value.Trim();
                if (argument == "auditAction" && file.EndsWith("PartnerCenterDeviceGroupCommandService.cs")) continue;
                if (argument == "Prefix + phase" && file.EndsWith("ClientSecretRotationAudit.cs"))
                {
                    Assert.Contains("const string Prefix = \"client_secret.\"", code);
                    continue;
                }
                if (argument == "$\"billing.price_list.{action}\"" && file.EndsWith("PriceListImport.cs"))
                {
                    foreach (Match audit in Regex.Matches(code, @"await AuditAsync\(\w+,\s*([^,)]+),"))
                        AddLiterals(audit.Groups[1].Value.Trim(), "billing.price_list.");
                    continue;
                }
                AddLiterals(argument);
            }

            // Device writes receive the action from the caller. Credential changes
            // concatenate a fixed prefix with a phase, including reconciliation.
            foreach (Match call in Regex.Matches(code, @"await SubmitWriteAsync\s*\((?:[^,]+,){5}\s*([^,)]+),"))
                AddLiterals(call.Groups[1].Value.Trim());
            if (file.EndsWith("ClientSecretModels.cs") || file.EndsWith("MspAppService.cs"))
            {
                foreach (Match assignment in Regex.Matches(code, @"(?:\w+\.Completion|Completion \{ get; set; \}) = ([^;]+);"))
                    AddLiterals(assignment.Groups[1].Value, "client_secret.");
            }
            if (file.EndsWith("ClientSecretRotationService.cs") || file.EndsWith("AppReplacementService.cs"))
            {
                foreach (Match call in Regex.Matches(code, @"await WriteAuditAsync\((?:operation|op),\s*([^,)]+),"))
                {
                    var phase = call.Groups[1].Value;
                    if (phase == "phase") phase = Regex.Match(code, @"var phase = ([^;]+);").Groups[1].Value;
                    AddLiterals(phase, "client_secret.");
                }
            }

            void AddLiterals(string argument, string prefix = "")
            {
                var values = argument.Contains('?') ? argument[(argument.IndexOf('?') + 1)..].Split(':') : [argument];
                foreach (var value in values)
                {
                    // Both publication and reconciliation read the assigned completion values above.
                    if (prefix == "client_secret." && value.Trim() is "op.Completion" or "operation.Completion") continue;
                    var literal = Regex.Match(value.Trim(), "^\"([a-zA-Z0-9_.-]+)\"$");
                    Assert.True(literal.Success, $"Unrecognized audit argument in {file}: {argument}");
                    actions.Add(prefix + literal.Groups[1].Value);
                }
            }
        }

        Assert.NotEmpty(actions);
        // Old audit entries still need their original descriptions and audiences.
        string[] historical = ["customer.verified", "guest.suspended", "guest.reinstated", "new_guests.changed",
            "customer_identity.returned", "user.login.rejected", "user.role.changed"];
        Assert.Empty(actions.Intersect(historical));
        Assert.Equal(actions.Concat(historical).Order(), ActivityActions.All.Keys.Order());
        Assert.All(ActivityActions.All.Values, action => Assert.EndsWith(".", action.Message));
    }
}
