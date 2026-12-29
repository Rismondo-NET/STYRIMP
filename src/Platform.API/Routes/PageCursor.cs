using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;
using System.Text.Json;

namespace Platform.API.Routes;

/// <summary>Marks where the next page starts. It hides the position and works only for the same list, scope and filters.</summary>
internal static class PageCursor
{
    // A restart expires marks in use. The lists then read again from the start.
    private static readonly IDataProtectionProvider Keys = new EphemeralDataProtectionProvider();

    public static string? Write<T>(string list, object scope, T? position) where T : class =>
        position == null ? null : Protector(list, scope).Protect(JsonSerializer.Serialize(position));

    /// <summary>False for a mark of another list, scope, filter or server start.</summary>
    public static bool TryRead<T>(string list, object scope, string cursor, out T? position) where T : class
    {
        position = null;
        try { position = JsonSerializer.Deserialize<T>(Protector(list, scope).Unprotect(cursor)); }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException) { }
        return position != null;
    }

    private static IDataProtector Protector(string list, object scope) => Keys.CreateProtector(list, JsonSerializer.Serialize(scope));
}
