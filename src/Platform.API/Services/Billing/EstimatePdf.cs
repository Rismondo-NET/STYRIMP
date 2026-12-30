using System.Globalization;
using System.Text;

namespace Platform.API.Services.Billing;

// Streams and offsets use one byte per character. Only Text writes variable strings.
internal sealed class EstimatePdf
{
    private static readonly Encoding WinAnsi = CodePagesEncodingProvider.Instance.GetEncoding(1252,
        new EncoderReplacementFallback("?"), DecoderFallback.ExceptionFallback)!;

    // Helvetica advance widths in thousandths of an em, starting at WinAnsi space.
    private static readonly int[] Widths =
    [
        278,278,355,556,556,889,667,191,333,333,389,584,278,333,278,278,
        556,556,556,556,556,556,556,556,556,556,278,278,584,584,584,556,
        1015,667,667,722,722,667,611,778,722,278,500,667,556,833,722,778,
        667,778,722,667,611,722,667,944,667,667,611,278,278,278,469,556,
        333,556,556,500,556,556,278,556,556,222,222,500,222,833,556,556,
        556,556,333,500,278,556,500,722,500,500,500,334,260,334,584,350,
        556,350,222,556,333,1000,556,556,333,1000,667,333,1000,350,611,350,
        350,222,222,333,333,350,556,1000,333,1000,500,333,944,350,500,667,
        278,333,556,556,556,556,260,556,333,737,370,556,584,333,737,333,
        400,584,333,333,333,556,537,278,333,333,365,556,834,834,834,611,
        667,667,667,667,667,667,1000,722,667,667,667,667,278,278,278,278,
        722,722,778,778,778,778,778,584,778,722,722,722,722,667,667,611,
        556,556,556,556,556,556,889,500,556,556,556,556,278,278,278,278,
        556,556,556,556,556,556,556,584,611,556,556,556,556,500,556,500
    ];

    // The standard fonts lack letters such as ř or ő. Print the base letter instead of a question mark.
    private static string Encode(string value)
    {
        var text = new StringBuilder();
        foreach (var c in value.Normalize(NormalizationForm.FormC))
        {
            if (char.IsControl(c)) text.Append(' ');
            else if (WinAnsi.GetBytes([c]) is not [(byte)'?']) text.Append(c);
            else text.Append(c switch
            {
                'ł' => "l", 'Ł' => "L", 'đ' => "d", 'Đ' => "D", 'ı' => "i",
                _ when char.IsSurrogate(c) => "?",
                _ => c.ToString().Normalize(NormalizationForm.FormD)[..1]
            });
        }
        return Encoding.Latin1.GetString(WinAnsi.GetBytes(text.ToString()));
    }

    private static IEnumerable<string> Wrap(string text, int size, int width)
    {
        var rest = Encode(text).Trim(' ');
        while (rest.Length > 0)
        {
            int length = 0, space = -1, used = 0;
            while (length < rest.Length && (used += Widths[rest[length] - 32] * size) <= width * 1000)
            {
                if (rest[length] == ' ') space = length;
                length++;
            }
            if (length < rest.Length && space > 0) length = space;
            yield return rest[..length];
            rest = rest[length..].TrimStart(' ');
        }
    }

    private readonly List<StringBuilder> pages = [];
    private StringBuilder Page => pages[^1];
    private int y;

    private void Text(int x, int top, string encoded, int size = 10, bool bold = false, int rightWidth = 0)
    {
        double left = x, fontSize = size;
        if (rightWidth > 0)
        {
            var width = encoded.Sum(c => Widths[c - 32]) / 1000d;
            fontSize = Math.Min(size, rightWidth / width);
            left -= width * fontSize;
        }
        var escaped = encoded.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
        Page.Append(CultureInfo.InvariantCulture, $"BT /F{(bold ? 2 : 1)} {fontSize:0.###} Tf {left:0.###} {842 - top} Td ({escaped}) Tj ET\n");
    }

    private void Rule(int top) => Page.Append($"0.8 G 0.6 w 36 {842 - top} m 559 {842 - top} l S\n");

    private void StartPage(EstimateDocument doc, bool table)
    {
        pages.Add(new());
        Page.Append("0.02 0.36 0.74 rg\n");
        Text(36, 46, "STYRIMP", 14, true);
        Page.Append("0.10 0.15 0.21 rg\n");
        Text(559, 46, $"Page {pages.Count}", 9, rightWidth: 100);
        if (doc.Quotation == null) Text(36, 86, "Price estimate", 24, true);
        else Text(36, 86, "Quotation " + doc.Quotation, 17, true);
        Text(559, 72, FormattableString.Invariant($"Created  {doc.Created:dd.MM.yyyy}"), rightWidth: 170);
        Text(559, 89, FormattableString.Invariant($"Valid until  {doc.ValidUntil:dd.MM.yyyy}"), rightWidth: 170);
        y = 110;
        // Every page repeats the header, so a very long name must not push the table off the page.
        var name = Wrap(doc.Customer, 12, 500).Take(4).ToArray();
        if (name.Length == 4) name = [name[0], name[1], name[2][..^1].TrimEnd(' ') + Encode("…")];
        foreach (var line in name)
        {
            Text(36, y, line, 12);
            y += 15;
        }
        Text(36, y + 6, Encode(FormattableString.Invariant($"Price list  {doc.Month:MM.yyyy}    /    {doc.Currency} excluding VAT")), 10);
        Rule(764);
        if (doc.Quotation != null)
            Text(36, 783, "Non-binding. Accepting does not place an order. Microsoft's prices at the time of ordering apply.", 9);
        else
        {
            Text(36, 783, "This price estimate is non-binding. Microsoft's prices at the time of the order apply.", 9);
            Text(36, 797, "This is not an offer or an invoice.", 9);
        }
        y += 34;
        if (!table) return;
        Page.Append($"0.94 0.96 0.98 rg 36 {842 - y - 9} 523 26 re f 0.10 0.15 0.21 rg\n");
        Text(42, y, "Product", 9, true);
        Text(227, y, "Term", 9, true);
        Text(276, y, "Billing", 9, true);
        Text(350, y, "Quantity", 9, true);
        Text(426, y, "Unit price", 9, true);
        Text(530, y, "Total", 9, true);
        y += 27;
    }

    internal static byte[] Render(EstimateDocument doc)
    {
        var pdf = new EstimatePdf();
        pdf.StartPage(doc, true);
        foreach (var line in doc.Lines)
        {
            var name = Wrap(line.Name, 10, 175).ToArray();
            if (pdf.y + name.Length * 13 > 750) pdf.StartPage(doc, true);
            var term = line.Term switch { "P1M" => "1 month", "P1Y" => "1 year", _ => "3 years" };
            pdf.Text(227, pdf.y, term, 9);
            pdf.Text(276, pdf.y, Cycle(line.Cycle), 9);
            pdf.Text(388, pdf.y, line.Quantity.ToString(CultureInfo.InvariantCulture), rightWidth: 54);
            pdf.Text(469, pdf.y, Money(line.UnitPrice), rightWidth: 75);
            pdf.Text(553, pdf.y, Money(line.Total), rightWidth: 78);
            foreach (var part in name)
            {
                pdf.Text(42, pdf.y, part);
                pdf.y += 13;
            }
            pdf.Rule(pdf.y - 4);
            pdf.y += 13;
        }
        var totals = doc.Totals;
        if (pdf.y + 24 + totals.Length * 19 > 750) pdf.StartPage(doc, false);
        pdf.Text(36, pdf.y + 6, "Totals excluding VAT", 12, true);
        pdf.y += 27;
        foreach (var total in totals)
        {
            pdf.Text(36, pdf.y, Cycle(total.BillingCycle), 11);
            pdf.Text(553, pdf.y, Encode($"{doc.Currency}  {Money(total.Amount)}"), 11, rightWidth: 240);
            pdf.y += 19;
        }
        string[] note = string.IsNullOrWhiteSpace(doc.Note) ? [] : Wrap(doc.Note, 10, 510).ToArray();
        if (note.Length > 0)
        {
            if (pdf.y + 36 + note.Length * 14 > 750) pdf.StartPage(doc, false);
            pdf.Text(36, pdf.y + 12, "Note", 11, true);
            pdf.y += 31;
            foreach (var part in note)
            {
                pdf.Text(36, pdf.y, part);
                pdf.y += 14;
            }
        }
        return pdf.Finish();

        static string Money(decimal amount) => amount.ToString("N2", CultureInfo.InvariantCulture);
        static string Cycle(string plan) => plan switch { "MONTHLY" => "Monthly", "ANNUAL" => "Annual", _ => "Triennial" };
    }

    private byte[] Finish()
    {
        var file = new StringBuilder("%PDF-1.4\n%âãÏÓ\n");
        var offsets = new List<int>();
        void Add(string body)
        {
            offsets.Add(file.Length);
            file.Append($"{offsets.Count} 0 obj\n{body}\nendobj\n");
        }

        Add("<< /Type /Catalog /Pages 2 0 R >>");
        var kids = string.Join(" ", pages.Select((_, i) => $"{5 + i * 2} 0 R"));
        Add($"<< /Type /Pages /Count {pages.Count} /Kids [{kids}] >>");
        foreach (var font in new[] { "Helvetica", "Helvetica-Bold" })
            Add($"<< /Type /Font /Subtype /Type1 /BaseFont /{font} /Encoding /WinAnsiEncoding >>");
        foreach (var page in pages)
        {
            Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> " +
                $"/Contents {offsets.Count + 2} 0 R >>");
            Add($"<< /Length {page.Length} >>\nstream\n{page}endstream");
        }
        var xref = file.Length;
        file.Append($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) file.Append($"{offset:D10} 00000 n \n");
        file.Append($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(file.ToString());
    }
}
