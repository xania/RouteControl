using System.Globalization;
using System.Text;

namespace ServiceHub.Forms;

internal static class PdfDocument
{
    // Content is an ASCII PDF operator stream using the page's F1 Courier resource.
    public static byte[] SinglePage(string stream)
    {
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Courier >>",
            FormattableString.Invariant($"<< /Length {stream.Length} >>\nstream\n{stream}endstream")
        ];
        var document = new StringBuilder("%PDF-1.4\n");
        var entries = new StringBuilder("0000000000 65535 f \n");
        for (var index = 0; index < objects.Length; index++)
        {
            entries.Append(CultureInfo.InvariantCulture, $"{document.Length:D10} 00000 n \n");
            document.Append(CultureInfo.InvariantCulture, $"{index + 1} 0 obj\n{objects[index]}\nendobj\n");
        }
        var crossReference = document.Length;
        document.Append(CultureInfo.InvariantCulture,
            $"xref\n0 6\n{entries}trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n{crossReference}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(document.ToString());
    }
}
