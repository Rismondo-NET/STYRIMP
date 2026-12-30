namespace Platform.Core.Services;

public sealed record SecurityCheck(string Id, string Name, string Result, string Evidence, DateTimeOffset ReadAt,
    string Scope, string NextStep, string Destination);

public static class SecurityChecks
{
    public sealed record Mail(bool Enabled, string Security);
    public sealed record Run(DateTimeOffset At, string State);
    public sealed record Counts(int Customers, int People, int Affected, int Missing = 0);
    public sealed record Keys(int Total, int Idle, int Unlimited, int Missing);
    public sealed record Snapshot(DateTimeOffset ReadAt, DateTimeOffset? Staff = null, DateTimeOffset? Integration = null,
        DateTimeOffset? Customer = null, Mail? MailSettings = null, Run? Backup = null, bool? Paused = null,
        Counts? Requests = null, Counts? Approved = null, Counts? Hooks = null, Keys? Credentials = null, bool CustomerAppUnused = false,
        bool? BackupsScheduled = null);

    public static SecurityCheck[] Evaluate(Snapshot data, DateTimeOffset now)
    {
        var rows = new List<SecurityCheck>();
        var fresh = data.ReadAt <= now && data.ReadAt >= now.AddMinutes(-5);
        void Add(string id, string name, bool? needsAction, string evidence, string next, string destination,
            string scope = "Installation")
        {
            if (!fresh) (needsAction, evidence) = (null, "The reading is out of date. Reload the page.");
            rows.Add(new(id, name, needsAction switch { true => "Action needed", false => "Passed", null => "Not known" },
                evidence, data.ReadAt, scope, next, destination));
        }

        void Secret(string id, string name, DateTimeOffset? expiry)
        {
            var known = expiry.HasValue && expiry != default(DateTimeOffset);
            Add(id, name, known ? expiry <= now.AddDays(30) : null,
                known ? $"Recorded expiry: {expiry:dd.MM.yyyy HH:mm} UTC." : "No confirmed expiry date.",
                !known ? "Check the app setup and record its expiry date." : expiry <= now ? "Replace the expired secret now." :
                "Plan a replacement when 30 days or less remain.",
                "clientSecrets");
        }
        Secret("staff", "Staff sign-in secret", data.Staff);
        Secret("integration", "Partner Center secret", data.Integration);
        if (data.CustomerAppUnused)
            Add("customer", "Customer sign-in secret", false, "Customer sign-in is not set up.", "Set up customer sign-in when you need it.", "clientSecrets");
        else Secret("customer", "Customer sign-in secret", data.Customer);

        var mail = data.MailSettings;
        Add("mail", "Mail encryption", mail switch
        {
            { Enabled: false } or { Security: "starttls" } => false,
            { Security: "none" } => true, _ => null
        }, mail switch
        {
            { Enabled: false } => "Mail notifications are off.",
            { Security: "starttls" } => "Mail requires an encrypted connection.",
            { Security: "none" } => "Mail can be sent without encryption.",
            _ => "Mail settings are unavailable."
        }, "Choose STARTTLS before sending mail.", "notifications");

        var run = data.Backup;
        var valid = run != null && run.At != default && run.At <= now;
        var recent = valid && run!.At >= now.AddHours(-48);
        var verified = run?.State == "verified";
        var failed = run?.State is "failed" or "interrupted" or "space" or "busy";
        // A failure stays current until a later run replaces it. With the schedule on, a missing run is a finding too.
        bool? backupFinding = data.BackupsScheduled == false || valid && failed ? true :
            !valid || !verified ? null : recent ? false : data.BackupsScheduled == true ? true : null;
        Add("backup", "Latest backup", backupFinding,
            (data.BackupsScheduled == false ? "Scheduled backups are off. " : "") + (!valid ? "No confirmed backup time." :
            $"{run!.At:dd.MM.yyyy HH:mm} UTC · {(verified ? "Verified" : failed ? "Unsuccessful" : "Result unavailable")}{(recent ? "" : " · Over 48 hours ago")}"),
            data.BackupsScheduled == false ? "Turn on scheduled backups." : "Run a backup and confirm that it passes verification.", "backups");

        Add("recovery", "Access recovery", data.Paused, data.Paused switch
        {
            true => "Customer access needs a recovery review.", false => "No recovery pause recorded.",
            null => "Recovery status is unavailable."
        }, "Review paused access before reopening it.", "recovery");

        void People(string id, string name, Counts? counts, string finding, string next)
        {
            Add(id, name, counts switch { { Affected: > 0 } => true, { Missing: 0 } => false, _ => null },
                counts == null ? "Access records are unavailable." :
                $"{counts.Affected} {finding}." + (counts.Missing > 0 ? $" {counts.Missing} dates unavailable." : ""),
                next, "accessRequests", counts == null ? "All customers" : $"Customers: {counts.Customers} · People: {counts.People}");
        }
        People("requests", "Pending access requests", data.Requests, "waiting over 14 days",
            "Review the oldest pending requests and approve or reject each one.");
        People("signins", "Approved customer accounts", data.Approved, "last signed in over 90 days ago",
            "Choose Approved and suspend accounts that no longer need access.");

        var hooks = data.Hooks;
        Add("hooks", "Suspended customer webhooks", hooks == null ? null : hooks.Affected > 0,
            hooks == null ? "Webhook settings are unavailable." : $"{hooks.Affected} enabled, unexpired webhooks for suspended customers.",
            "Disable webhooks assigned to suspended customers.", "webhooks",
            hooks == null ? "All customers" : $"Suspended customers: {hooks.Customers}");

        var keys = data.Credentials;
        var keyScope = keys == null ? "Installation" : $"Active API credentials: {keys.Total}";
        Add("idle", "Unused API credentials", keys switch { { Idle: > 0 } => true, { Missing: 0 } => false, _ => null },
            keys == null ? "Usage dates are unavailable." : $"{keys.Idle} unused for over 90 days." + (keys.Missing > 0 ? $" {keys.Missing} dates unavailable." : ""),
            "Revoke credentials that services no longer use.", "api", keyScope);
        Add("unlimited", "API credentials without expiry", keys == null ? null : keys.Unlimited > 0,
            keys == null ? "Expiry settings are unavailable." : $"{keys.Unlimited} have no expiry date.",
            "Replace credentials that have no expiry with ones that expire.", "api", keyScope);
        return rows.OrderBy(r => r.Result switch { "Action needed" => 0, "Not known" => 1, _ => 2 }).ToArray();
    }
}
