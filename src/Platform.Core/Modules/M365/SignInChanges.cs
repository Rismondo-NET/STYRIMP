namespace Platform.Core.Modules.M365;

public sealed class BlockSignInChange(IM365Provider provider, IM365Writer writer, TimeProvider? clock = null)
    : M365UserChange("disable_user", provider, clock)
{
    public const string RevocationWarning = "Sign-in was blocked, but Microsoft did not confirm session revocation. Check existing sessions in Microsoft 365.";

    private protected override async Task<M365Written> SendCheckedAsync(M365PreviewSnapshot fresh, CancellationToken cancellationToken)
    {
        var tenant = fresh.TenantId;
        var id = Guid.Parse(fresh.Facts["user_id"]);
        var block = await writer.SetAccountEnabledAsync(tenant, id, false, cancellationToken);
        if (block is null || !SameTenant(tenant, block.TenantId) || (block.ObjectId ?? id) != id)
            throw new M365WriteException(M365WriteFault.Unconfirmed);

        try
        {
            var revoke = await writer.RevokeSessionsAsync(tenant, id, cancellationToken);
            if (revoke is not null && SameTenant(tenant, revoke.TenantId) && (revoke.ObjectId ?? id) == id)
                return block;
        }
        catch (Exception)
        {
            // Even cancellation or a lost second response cannot undo the confirmed block.
        }
        return block with { RevocationUnconfirmed = true };
    }

    // Reading accountEnabled proves only the block. The provider has no read that can prove revocation.
    private protected override M365ReadBack Inspect(M365PreviewRequest request, M365PreviewSnapshot check,
        M365UserState state, DateTimeOffset sentAt, DateTimeOffset now) => state.AccountEnabled switch
    {
        false => M365ReadBack.BlockedRevocationUnconfirmed,
        true => M365ReadBack.NotDone,
        null => M365ReadBack.Unknown
    };
}

public sealed class UnblockSignInChange(IM365Provider provider, IM365Writer writer, TimeProvider? clock = null)
    : M365UserChange("enable_user", provider, clock)
{
    private protected override async Task<M365Written> SendCheckedAsync(M365PreviewSnapshot fresh, CancellationToken cancellationToken)
    {
        var id = Guid.Parse(fresh.Facts["user_id"]);
        var unblock = await writer.SetAccountEnabledAsync(fresh.TenantId, id, true, cancellationToken);
        if (unblock is null || !SameTenant(fresh.TenantId, unblock.TenantId) || (unblock.ObjectId ?? id) != id)
            throw new M365WriteException(M365WriteFault.Unconfirmed);
        return unblock;
    }

    private protected override M365ReadBack Inspect(M365PreviewRequest request, M365PreviewSnapshot check,
        M365UserState state, DateTimeOffset sentAt, DateTimeOffset now) => state.AccountEnabled switch
    {
        true => M365ReadBack.Done,
        false => M365ReadBack.NotDone,
        null => M365ReadBack.Unknown
    };
}
