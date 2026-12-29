using System.Net.Mail;
using System.Text.RegularExpressions;

namespace Platform.Core.Services;

public static partial class NotificationAddress
{
    // One bare mailbox per field. Reject lists, display names, folded headers and comments.
    [GeneratedRegex(@"\A[A-Za-z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Za-z0-9.-]+\z")]
    private static partial Regex Mailbox();

    public static bool IsValid(string? value) =>
        value is { Length: > 0 and <= 254 } && Mailbox().IsMatch(value)
        && !value.Contains("..") && MailAddress.TryCreate(value, out var address)
        && address.Address == value && address.User.Length <= 64
        && !address.User.StartsWith('.') && !address.User.EndsWith('.')
        && address.Host.Contains('.') && !address.Host.EndsWith('.')
        && address.Host.Split('.').All(label => label.Length is > 0 and <= 63 && !label.StartsWith('-') && !label.EndsWith('-'));
}
