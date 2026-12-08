namespace TunisiaEInvoicing.Modules.Documents;

using System;
using QRCoder;

internal static class MockQrCodeGenerator
{
    public static byte[] GeneratePng(string payloadText, int pixelsPerModule = 10)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadText);

        using var generator = new QRCodeGenerator();
        using var qrData = generator.CreateQrCode(payloadText, QRCodeGenerator.ECCLevel.M);
        using var pngRenderer = new PngByteQRCode(qrData);
        return pngRenderer.GetGraphic(pixelsPerModule, drawQuietZones: true);
    }
}
