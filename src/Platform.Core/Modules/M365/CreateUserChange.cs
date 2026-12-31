using System.Security.Cryptography;

namespace Platform.Core.Modules.M365;

public sealed class CreateUserChange(IM365Provider provider, IM365Writer writer, TimeProvider? clock = null)
    : M365UserChange("create_user", provider, clock)
{
    public const string PasswordLostMessage = "The initial password is unavailable. Check the account before trying again. If it was created, reset its password in the Microsoft 365 admin center.";

    private protected override async Task<M365Written> SendCheckedAsync(M365PreviewSnapshot fresh, CancellationToken cancellationToken)
    {
        var password = GeneratePassword();
        var user = new M365NewUser(fresh.TargetAddress, fresh.Facts["display_name"], password);
        M365Written result;
        try
        {
            result = await writer.CreateUserAsync(fresh.TenantId, user, cancellationToken);
        }
        catch (M365WriteException e) when (e.Fault != M365WriteFault.Unconfirmed)
        {
            throw new M365WriteException(e.Fault, e.RetryAfter);
        }
        catch (Exception)
        {
            // A writer could have included the password in an exception or committed before cancellation.
            throw M365WriteException.UnconfirmedCreation();
        }
        finally
        {
            user.InitialPassword.Take();
        }

        if (result?.ObjectId is not { } id || id == Guid.Empty || !SameTenant(fresh.TenantId, result.TenantId))
            throw M365WriteException.UnconfirmedCreation();

        // Only a valid request ID can pass through. Never echo arbitrary text from a create response.
        var requestId = Guid.TryParseExact(result.RequestId, "D", out var request) ? request.ToString("D") : null;
        return new M365Written(fresh.TenantId, id, requestId) { InitialPassword = new(password) };
    }

    private static string GeneratePassword()
    {
        // 144 random bits give exactly 24 uniform base64 characters with no padding. Reject whole
        // samples missing a class so every accepted password is equally likely, with no fixed positions.
        while (true)
        {
            var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
            if (password.Any(char.IsAsciiLetterUpper) && password.Any(char.IsAsciiLetterLower) &&
                password.Any(char.IsAsciiDigit) && password.Any(c => c is '+' or '/')) return password;
        }
    }

    private protected override M365ReadBack Inspect(M365PreviewRequest request, M365PreviewSnapshot check,
        M365UserState state, DateTimeOffset sentAt, DateTimeOffset now)
    {
        // An absent user can be replication lag. A conflicting user never justifies a retry or a deletion.
        var name = check.Facts.GetValueOrDefault("display_name");
        return check.Facts.GetValueOrDefault("address_use") == nameof(M365AddressUse.Free) &&
            state.UserType == M365UserType.Member && state.OnPremisesSynced == false &&
            string.Equals(state.UserPrincipalName, check.TargetAddress, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(name) && name == request.DisplayName?.Trim() && name == state.DisplayName &&
            state.CreatedAt is { } created && created > sentAt && created <= now
                ? M365ReadBack.Done : M365ReadBack.Unknown;
    }
}
