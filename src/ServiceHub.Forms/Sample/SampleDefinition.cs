using Microsoft.AspNetCore.Http;

namespace ServiceHub.Forms;

internal sealed record SampleInput(string Label, string Reference)
{
    public static SampleInput Empty => new("", "");

    public static SampleInput? Read(IFormCollection form)
    {
        var label = form["label"].ToString().Trim();
        var reference = form["reference"].ToString().Trim();
        return IsPrintable(label) && IsPrintable(reference) ? new(label, reference) : null;
    }

    private static bool IsPrintable(string value) =>
        value.Length is > 0 and <= 64 && value.All(character => character is >= ' ' and <= '~');
}

internal static class SampleDefinition
{
    public static bool Supports(int version) => version is 1 or 2;

    public static Stream Blank(int version) =>
        typeof(SampleDefinition).Assembly.GetManifestResourceStream(
            $"ServiceHub.Forms.Sample.BlankV{version}.pdf")
        ?? throw new InvalidOperationException("The versioned blank form is unavailable.");

    public static string PageContent(int version, SampleInput input)
    {
        var title = version switch
        {
            1 => "Sample record - version 1",
            2 => "Sample record - version 2",
            _ => throw new InvalidOperationException("The saved form version is unavailable.")
        };
        return $"BT /F1 16 Tf 72 730 Td ({title}) Tj /F1 9 Tf " +
            $"0 -32 Td (Label: {Escape(input.Label)}) Tj " +
            $"0 -24 Td (Reference: {Escape(input.Reference)}) Tj ET\n";
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
}
