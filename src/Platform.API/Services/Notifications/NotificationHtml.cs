using System.Net;
using System.Text;

namespace Platform.API.Services.Notifications;

/// <summary>What a mail says. The HTML and the plain-text part are both written from this.</summary>
internal sealed record NotificationContent(string Label, string Title, string Intro,
    IReadOnlyList<(string Name, string Value)> Facts, string LinkText, Uri Link, string Footer)
{
    public string ToText() => string.Join("\n",
        [Label, Title, Intro, "", .. Facts.Select(fact => $"{fact.Name}: {fact.Value}"), "", $"{LinkText}: {Link}", "", Footer]);
}

/// <summary>
/// The console design for mail clients: tables and inline styles, because Outlook ignores most style sheets.
/// The colours are the light console palette in globals.css. Nothing is loaded from the network.
/// </summary>
internal static class NotificationHtml
{
    public const string LogoId = "styrimp-logo";
    private const string Font = "font-family:'Segoe UI',Arial,sans-serif";

    public static byte[] Logo { get; } = ReadLogo();

    public static string Render(NotificationContent mail, NotificationBrand? brand = null, bool preview = false)
    {
        brand ??= NotificationBrand.From(new());
        var image = preview ? $"data:image/png;base64,{Convert.ToBase64String(brand.Logo)}" : $"cid:{LogoId}";
        var policy = preview ? """<meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">""" : "";
        var link = preview ? "#" : Encode(mail.Link.AbsoluteUri);
        var foreground = brand.Foreground;
        var rows = new StringBuilder();
        for (var i = 0; i < mail.Facts.Count; i++)
        {
            var line = i == 0 ? "" : "border-top:1px solid #e8edf2;";
            rows.Append($"""
                <tr>
                <th scope="row" align="left" valign="top" width="34%" style="{line}padding:10px 14px;background-color:#f7f9fb;{Font};font-size:13px;line-height:20px;font-weight:normal;color:#596875">{Encode(mail.Facts[i].Name)}</th>
                <td valign="top" style="{line}padding:10px 14px;{Font};font-size:14px;line-height:20px;color:#293540;word-break:break-word">{Encode(mail.Facts[i].Value)}</td>
                </tr>

                """);
        }
        var facts = mail.Facts.Count == 0 ? "" : $"""
            <tr><td style="padding:20px 28px 0">
            <table width="100%" cellpadding="0" cellspacing="0" border="0" style="border:1px solid #bdc9d5;border-collapse:separate;border-radius:6px">
            {rows}</table>
            </td></tr>
            """;
        return $"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            {policy}
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="color-scheme" content="light">
            <title>{Encode(mail.Title)}</title>
            </head>
            <body style="margin:0;padding:0;background-color:#e7ecf0">
            <div style="display:none;max-height:0;overflow:hidden">{Encode(mail.Intro)}</div>
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" bgcolor="#e7ecf0">
            <tr><td align="center" style="padding:24px 12px">
            <!--[if mso]><table role="presentation" width="600" cellpadding="0" cellspacing="0" border="0"><tr><td><![endif]-->
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" bgcolor="#ffffff" style="max-width:600px;background-color:#ffffff;border:1px solid #bdc9d5;border-collapse:separate;border-radius:6px">
            <tr><td bgcolor="{brand.Color}" style="padding:16px 28px;background-color:{brand.Color};border-radius:5px 5px 0 0;{Font};font-size:18px;font-weight:bold;color:{foreground}"><img src="{image}" width="{brand.Width}" height="{brand.Height}" alt="{Encode(brand.Name)}" style="display:block;border:0;color:{foreground}"></td></tr>
            <tr><td style="padding:28px 28px 0;{Font}">
            <p style="margin:0 0 4px;font-size:13px;line-height:20px;color:#596875">{Encode(mail.Label)}</p>
            <h1 style="margin:0 0 8px;font-size:22px;line-height:30px;font-weight:600;color:#293540">{Encode(mail.Title)}</h1>
            <p style="margin:0;font-size:14px;line-height:22px;color:#293540">{Encode(mail.Intro)}</p>
            </td></tr>
            {facts}
            <tr><td style="padding:24px 28px 28px">
            <table role="presentation" cellpadding="0" cellspacing="0" border="0"><tr><td bgcolor="#0078d4" style="background-color:#0078d4;border-radius:6px;padding:11px 20px"><a href="{link}" style="{Font};font-size:14px;line-height:20px;font-weight:600;color:#ffffff;text-decoration:none">{Encode(mail.LinkText)}</a></td></tr></table>
            </td></tr>
            <tr><td bgcolor="#f7f9fb" style="padding:14px 28px;background-color:#f7f9fb;border-top:1px solid #e8edf2;border-radius:0 0 5px 5px;{Font};font-size:12px;line-height:18px;color:#596875;overflow-wrap:anywhere">{Encode(mail.Footer)}</td></tr>
            </table>
            <!--[if mso]></td></tr></table><![endif]-->
            </td></tr>
            </table>
            </body>
            </html>
            """;
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    private static byte[] ReadLogo()
    {
        using var stream = typeof(NotificationHtml).Assembly.GetManifestResourceStream("mail-logo.png")
            ?? throw new InvalidOperationException("The mail logo is missing from the build.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
