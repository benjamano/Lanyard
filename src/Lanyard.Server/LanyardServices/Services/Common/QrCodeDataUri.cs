using QRCoder;

namespace Lanyard.Application.Services.Common;

// PNG QR code as a data: URI, for dropping straight into an <img src>. Shared by authenticator
// enrolment (two-factor) and the clock-in terminal's rotating code.
public static class QrCodeDataUri
{
    public static string Create(string content, int pixelsPerModule = 10) =>
        Draw(content, pixelsPerModule, QRCodeGenerator.ECCLevel.Q).Uri;

    // For a code drawn small on a screen: fewer, bigger squares than Create makes, and how many there are across
    // (the white border included), so the page can give each one a whole number of screen pixels.
    public static (string Uri, int Squares) CreateForScreen(string content) =>
        Draw(content, 8, QRCodeGenerator.ECCLevel.M);

    private static (string Uri, int Squares) Draw(string content, int pixelsPerModule, QRCodeGenerator.ECCLevel level)
    {
        using QRCodeGenerator generator = new();
        using QRCodeData data = generator.CreateQrCode(content, level);
        PngByteQRCode code = new(data);
        byte[] bytes = code.GetGraphic(pixelsPerModule);

        return ($"data:image/png;base64,{Convert.ToBase64String(bytes)}", data.ModuleMatrix.Count);
    }
}
