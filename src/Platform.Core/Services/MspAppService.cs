using System.Security.Cryptography;
using System.Text;

namespace Platform.Core.Services;

public sealed record MspTrialStart(string Ticket, string Target, Guid ClientId, DateTimeOffset ExpiresAt)
{
    public override string ToString() => "[redacted trial]";
}

public sealed partial class ClientSecretRotationService
{
    private const string MspKey = ClientSecretKeys.AzureAd;

    private bool Bound(TrialBinding binding, AppEntry entry) =>
        entry.TargetPair is { } pair && binding.Target == MspAppTrial.Target(entry.Facts) &&
        CryptographicOperations.FixedTimeEquals(binding.Binding, store.BindTrial(binding.Target, pair));

    private void CheckStep(string step, AppEntry entry, Guid? actor, bool ssh)
    {
        var refusal = MspAppTrial.Refuse(step, entry.Facts, actor, ssh, Now);
        if (refusal == null && (step is "switch" or "back" or "force-switch" or "trial"))
        {
            if (entry.TargetPair?.ExpiresAt <= Now)
                throw new ClientSecretException("APP_PREPARATION_INVALID", "This secret has expired. Check the app or use SSH recovery.", 409);
            if (!ssh && step != "trial" && (entry.Proof == null || !Bound(entry.Proof, entry)))
                refusal = MspAppTrial.TrialRequired;
        }
        if (refusal != null) throw new ClientSecretException(refusal, refusal switch
        {
            MspAppTrial.TrialRequired when ssh => "Use the console for a trial sign-in or force-switch for emergency recovery.",
            MspAppTrial.TrialRequired => "Run the trial sign-in before switching apps.",
            MspAppTrial.TrialExpired => "The trial is older than 15 minutes. Run it again.",
            MspAppTrial.TrialOtherPerson => "Another administrator ran the trial. Run your own before switching.",
            MspAppTrial.Unconfirmed => "Sign in as an administrator to confirm this app or wait for the automatic return.",
            _ => InvalidState().Message
        }, 409);
    }

    private static byte[] TicketHash(string ticket) => SHA256.HashData(Encoding.UTF8.GetBytes(ticket));

    public async Task<MspTrialStart> StartTrialAsync(Guid revision, Guid user, Guid actor, CancellationToken token)
    {
        if (actor == Guid.Empty) throw InvalidState();
        await using var lease = await store.AcquireLockAsync(token);
        var (apps, _, _) = await ForEditAsync(MspKey, revision, token);
        var entry = apps.Apps.GetValueOrDefault(MspKey) ?? throw InvalidState();
        CheckStep("trial", entry, actor, false);
        var target = MspAppTrial.Target(entry.Facts)!;
        var pair = entry.TargetPair!;
        EnsureDistinct(apps, MspKey, pair.ClientId);
        var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var trial = new TrialBinding(target, actor, Now, store.BindTrial(target, pair), TicketHash(ticket));
        apps.Apps[MspKey] = entry with { Trial = trial, Proof = null, TrialError = null };
        var op = AppOperation(apps, MspKey, user, "console", "Trial of " + target + " app", null);
        op.Completion = "trial_started";
        await PublishAppAsync(apps, op, false, token);
        return new(ticket, target, pair.ClientId, trial.At + MspAppTrial.TrialLifetime);
    }

    public async Task<string?> CompleteTrialAsync(string ticket, Guid user, Guid actor,
        Func<MspTrialTicket, CancellationToken, Task<MspTrialRefusal?>>? validate, CancellationToken token)
    {
        await using var lease = await store.AcquireLockAsync(token);
        await ReconcileAppsAsync(token, true);
        var apps = store.ReadApps(true);
        var entry = apps.Apps.GetValueOrDefault(MspKey);
        if (entry?.Trial is not { } trial || trial.Actor != actor || !Bound(trial, entry) ||
            !CryptographicOperations.FixedTimeEquals(trial.TicketHash!, TicketHash(ticket))) throw InvalidState();

        var pair = entry.TargetPair!;
        var op = AppOperation(apps, MspKey, user, "console", "Trial of " + trial.Target + " app", null);
        string? failure = "Microsoft";
        if (validate != null)
        {
            try
            {
                var result = await validate(new(pair.ClientId, actor, trial.At), token);
                failure = result?.ToString();
                if (failure == null) await CheckPairAsync(op, pair, entry.Previous != null, token);
            }
            catch { failure = "Microsoft"; }
        }
        var now = Now;
        if (now < trial.At || now > trial.At + MspAppTrial.TrialLifetime) failure = nameof(MspTrialRefusal.Expired);
        if (pair.ExpiresAt <= now) failure = "SecretExpired";
        op.Completion = failure == null ? "trial_passed" : "trial_failed";
        if (failure != null) op.Reason += " · " + failure;
        var message = failure == null ? null : Enum.TryParse<MspTrialRefusal>(failure, out var reason)
            ? MspAppTrial.Message(reason) : failure == "SecretExpired" ? "The app secret expired. Check the app and start again."
            : "Microsoft did not confirm the sign-in. Check the secret, redirect address, admin consent and offline access, then try again.";
        apps.Apps[MspKey] = entry with { Trial = null, TrialError = message,
            Proof = failure == null ? trial with { At = now, TicketHash = null } : null };
        await PublishAppAsync(apps, op, false, CancellationToken.None);
        return message;
    }

    // Only the generation authenticated for this request can be confirmed. A late sign-in cannot
    // race the watcher and keep an app after its deadline.
    public async Task ConfirmMspAsync(MspActivation authenticated, Guid user, CancellationToken token)
    {
        if (authenticated.ConfirmBy == null) return;
        await using var lease = await store.AcquireLockAsync(token);
        await ReconcileAppsAsync(token, true);
        var apps = store.ReadApps(true);
        if (apps.Apps.GetValueOrDefault(MspKey) is not { ConfirmBy: { } deadline } entry ||
            entry.Generation != authenticated.Generation || entry.Current?.ClientId != authenticated.ClientId || Now > deadline) return;
        apps.Apps[MspKey] = entry with { ConfirmBy = null };
        var op = AppOperation(apps, MspKey, user, "console", "Administrator signed in", null);
        op.Completion = "confirmed";
        await PublishAppAsync(apps, op, false, token);
    }

    public async Task RecoverMspAsync(CancellationToken token, bool restored = false)
    {
        if (!store.Enabled) return;
        try
        {
            if (!restored && store.ReadAppPending(true) == null &&
                (store.Msp().ConfirmBy is not { } due || Now <= due)) return;
        }
        catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE")
        {
            // Reconcile a damaged journal only when the published file can still be read.
            store.Msp();
        }
        await using var lease = await store.AcquireLockAsync(token);
        await ReconcileAppsAsync(token, true);
        var apps = store.ReadApps(true);
        var entry = apps.Apps.GetValueOrDefault(MspKey);
        // A backup may predate a ticket's consumption or a later failed trial.
        if (restored && entry is { Trial: not null } or { Proof: not null })
        {
            apps.Apps[MspKey] = entry with { Trial = null, Proof = null };
            var reset = AppOperation(apps, MspKey, null, "system", "End the saved MSP trial during restore", null);
            reset.Completion = "interrupted";
            await PublishAppAsync(apps, reset, false, token);
            return;
        }
        if (entry is not { ConfirmBy: { } deadline, Previous: { } previous } ||
            !restored && Now <= deadline) return;
        // The kept pair was active at the switch. Recovery cannot depend on Microsoft being reachable.
        apps.Apps[MspKey] = RestorePair(MspKey, previous);
        var op = AppOperation(apps, MspKey, null, "system", "Return to the last confirmed app", null);
        op.Completion = "reverted_unconfirmed";
        await PublishAppAsync(apps, op, true, token);
    }
}
