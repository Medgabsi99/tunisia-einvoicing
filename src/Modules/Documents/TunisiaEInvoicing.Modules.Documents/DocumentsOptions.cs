namespace TunisiaEInvoicing.Modules.Documents;

using System;

internal sealed class DocumentsOptions
{
    public const string SectionName = "Documents";

    public TimeSpan MaxGenerationTime { get; set; } = TimeSpan.FromSeconds(10);

    public int MaxLines { get; set; } = 500;

    public int MaxPartyTextLength { get; set; } = 240;

    public int MaxLineDescriptionLength { get; set; } = 500;

    public int MaxPdfBytes { get; set; } = 10 * 1024 * 1024;
}
