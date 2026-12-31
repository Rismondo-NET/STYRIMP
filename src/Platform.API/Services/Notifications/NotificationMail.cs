using System.Text.RegularExpressions;
using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Net.Sockets;
using System.Text;
using Platform.Core.Entities;
using Platform.Core.Services;

namespace Platform.API.Services.Notifications;

internal sealed class NotificationMail
{
    public SmtpPasswordStore Passwords { get; }
    public const string MissingKey = "Configure CLIENT_SECRETS_ENCRYPTION_KEY on the API host before using email.";
    /// <summary>Saved with a delivery. Connection status tells it apart from a mail server or login that does not work.</summary>
    public const string RecipientRefused = "The mail server refused a recipient address. Check the address.";
    public bool JobsEnabled { get; }
    public Uri? PublicUrl { get; }

    public NotificationMail(SmtpPasswordStore passwords, string? publicUrl, bool jobsEnabled)
    {
        Passwords = passwords;
        JobsEnabled = jobsEnabled;
        if (Uri.TryCreate(publicUrl, UriKind.Absolute, out var url)
            && (url.Scheme == "https" || url.Scheme == "http" && url.IsLoopback)
            && url.UserInfo == "" && url.PathAndQuery == "/" && url.Fragment == "")
            PublicUrl = url;
    }

    public static string? Validate(NotificationSettings settings)
    {
        if (settings.Host.Length > 253 || settings.Host != "" && Uri.CheckHostName(settings.Host) == UriHostNameType.Unknown)
            return "Enter the mail server host name without a protocol or port.";
        if (settings.Port is < 1 or > 65535)
            return "Enter a port from 1 to 65535.";
        if (settings.Security is not ("starttls" or "none"))
            return "Choose STARTTLS or no encryption.";
        if (settings.From != "" && !ValidAddress(settings.From))
            return "Enter a valid sender email address.";
        if (settings.Username.Length > 254 || settings.Username.Any(char.IsControl))
            return "Enter a username of up to 254 characters without line breaks.";
        if (settings.Username != "" && settings.Security != "starttls")
            return "Select STARTTLS before using a username and password.";
        if (settings.Host == "" && (settings.From != "" || settings.Username != "") || settings.Host != "" && settings.From == "")
            return "Enter both a mail server host and a sender email address.";
        return null;
    }

    public string? SetupMessage(NotificationSettings settings)
    {
        if (Validate(settings) is string issue) return issue;
        if (settings.Host == "") return "Enter the mail server host and sender email address below.";
        // A relay that needs no login needs no key.
        if ((settings.Username != "" || settings.PasswordEncrypted != null) && !Passwords.Available) return MissingKey;
        if (settings.PasswordEncrypted != null && (settings.Username == "" || string.IsNullOrEmpty(Passwords.Read(settings))))
            return "The SMTP password could not be read. Restore the original encryption key or replace the password.";
        if (settings.Username != "" && settings.PasswordEncrypted == null)
            return "Set a password for this username or clear the username.";
        return PublicUrl == null ? "Set STYRIMP_PUBLIC_URL to the HTTPS address of the console." : null;
    }

    public static bool ValidAddress(string? value) => NotificationAddress.IsValid(value);

    public SmtpClient CreateClient(NotificationSettings settings)
    {
        if (SetupMessage(settings) is string problem) throw new InvalidOperationException(problem);
        var secret = settings.Username == "" ? null : Passwords.Read(settings);
        if (settings.Username != "" && string.IsNullOrEmpty(secret)) throw new InvalidOperationException();
        return new SmtpClient(settings.Host, settings.Port)
        {
            EnableSsl = settings.Security == "starttls",
            Credentials = secret is null ? null : new NetworkCredential(settings.Username, secret)
        };
    }

    public static MailMessage CreateMessage(string from, string recipient, NotificationMessage content)
    {
        var message = new MailMessage(from, recipient)
        {
            Subject = content.Subject.Replace("\r", "").Replace("\n", ""),
            SubjectEncoding = Encoding.UTF8, Body = content.Body, BodyEncoding = Encoding.UTF8, IsBodyHtml = false
        };
        // Clients show the last part they support, so the designed version follows the plain text.
        var html = AlternateView.CreateAlternateViewFromString(content.Html, Encoding.UTF8, MediaTypeNames.Text.Html);
        html.TransferEncoding = TransferEncoding.Base64;
        var logo = new LinkedResource(new MemoryStream(content.Brand?.Logo ?? NotificationHtml.Logo), MediaTypeNames.Image.Png)
        {
            ContentId = NotificationHtml.LogoId, TransferEncoding = TransferEncoding.Base64
        };
        logo.ContentType.Name = "styrimp.png";
        html.LinkedResources.Add(logo);
        message.AlternateViews.Add(html);
        return message;
    }
}

internal sealed record NotificationMessage(string Subject, NotificationContent Content, NotificationBrand? Brand = null)
{
    public NotificationMessage Branded(NotificationSettings settings)
    {
        var brand = NotificationBrand.From(settings);
        var footer = Content.Footer.Replace("STYRIMP", brand.Name);
        if (brand.Footer != "") footer += " " + brand.Footer;
        var subject = Content.Label == "Notification test" ? $"{brand.Name} notification test"
            : settings.BrandName == "" ? Subject : $"{Subject} — {brand.Name}";
        return new(subject, Content with { Footer = footer }, brand);
    }

    public string Body => Content.ToText();
    public string Html => NotificationHtml.Render(Content, Brand);
}
internal enum MailResult { Accepted, TemporaryFailure, Rejected, RecipientRefused, Unconfirmed }

internal interface INotificationSender
{
    Task<MailResult> SendAsync(NotificationSettings server, string recipient, NotificationMessage content, CancellationToken token);
}

internal sealed partial class SmtpNotificationSender(NotificationMail settings) : INotificationSender
{
    public async Task<MailResult> SendAsync(NotificationSettings server, string recipient, NotificationMessage content, CancellationToken token)
    {
        if (settings.SetupMessage(server) != null || !NotificationMail.ValidAddress(recipient)) return MailResult.Rejected;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var client = settings.CreateClient(server);
            using var message = NotificationMail.CreateMessage(server.From, recipient, content);
            await client.SendMailAsync(message, timeout.Token);
            return MailResult.Accepted;
        }
        // Only retry an explicit temporary refusal or a failure to establish a connection.
        // A timeout or disconnect following DATA could mean the server accepted the message.
        catch (SmtpException ex) when ((int)ex.StatusCode is >= 400 and < 500
            || ex.GetBaseException() is SocketException { SocketErrorCode: SocketError.ConnectionRefused
                or SocketError.HostNotFound or SocketError.TryAgain or SocketError.NetworkUnreachable })
        {
            return MailResult.TemporaryFailure;
        }
        // The server took the connection, the login and the sender, and turned down only this address.
        catch (SmtpException ex) when ((int)ex.StatusCode is >= 500 and < 600 && RefusedRecipient(ex))
        {
            return MailResult.RecipientRefused;
        }
        catch (SmtpException ex) when ((int)ex.StatusCode is >= 500 and < 600)
        {
            return MailResult.Rejected;
        }
        catch { return MailResult.Unconfirmed; }
    }

    // .NET reports only some refusals after RCPT as a recipient error. For the others the answer itself must say so:
    // 556 exists only for a recipient domain without mail, 5.1.x (RFC 3463) names a bad destination address.
    // A plain 554 can concern the sender or the content and stays a general failure. The text is never stored.
    private static bool RefusedRecipient(SmtpException ex) =>
        ex is SmtpFailedRecipientException || (int)ex.StatusCode == 556 || BadDestination().IsMatch(ex.Message);

    [GeneratedRegex(@"^[^:]*server response was: 5\.1\.(1|2|3|6|10)(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex BadDestination();
}
