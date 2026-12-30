using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Lanyard.Application.Services.Parties;

/// <summary>What a party's laser tag certificates are printed with. There is deliberately no child or party in it.</summary>
public record PartyCertificateModel(
    IReadOnlyList<PartyCertificate> Certificates,
    DateOnly Day,
    byte[]? LogoBytes,
    string AccentColorHex,
    string? CompanyName = null,
    PartyArtwork? Artwork = null);

// The laser tag certificates: the gun's name and score, and a line for a name to be written by hand.
// Laid out on A4 like the other A5 printouts, so two share a sheet.
public static partial class PartyDocumentRenderer
{
    public static byte[] RenderCertificates(PartyCertificateModel model) =>
        Document.Create(container => ComposeSheets(container, [.. model.Certificates.Select(certificate =>
            Place(PieceSize(PartyArtworkDocument.LaserCertificate, model.Artwork), x => Certificate(x, model, certificate)))]))
        .WithMetadata(new DocumentMetadata { Title = "Laser tag certificate", Author = "Lanyard" })
        .GeneratePdf();

    private static void Certificate(IContainer container, PartyCertificateModel model, PartyCertificate certificate)
    {
        if (model.Artwork?.Artwork is byte[] image)
        {
            OwnArtwork(container, model.Artwork, image, kind => CertificateValue(kind, model, certificate));
        }
        else
        {
            StandardCertificate(container.Width(A5Long, Unit.Millimetre).Height(A5Short, Unit.Millimetre), model, certificate);
        }
    }

    // Empty for a box that isn't a certificate's.
    public static string CertificateValue(PartyTemplateFieldKind kind, PartyCertificateModel model, PartyCertificate certificate) => kind switch
    {
        PartyTemplateFieldKind.CertificateTitle => certificate.Title,
        PartyTemplateFieldKind.GunName => certificate.GunName,
        PartyTemplateFieldKind.Score => $"{certificate.Score.ToString("N0", Uk)} {(certificate.Score == 1 ? "point" : "points")}",
        PartyTemplateFieldKind.PartyDate => model.Day.ToString("d MMMM yyyy", Uk),
        _ => string.Empty
    };

    private static void StandardCertificate(IContainer container, PartyCertificateModel model, PartyCertificate certificate)
    {
        container.Padding(7, Unit.Millimetre).Border(2.5f).BorderColor(model.AccentColorHex).PaddingVertical(6, Unit.Millimetre).PaddingHorizontal(10, Unit.Millimetre).Column(column =>
        {
            if (model.LogoBytes is not null)
            {
                column.Item().AlignCenter().Height(16, Unit.Millimetre).Image(model.LogoBytes).FitArea();
            }
            else if (model.CompanyName is { Length: > 0 } company)
            {
                column.Item().Height(9, Unit.Millimetre).AlignCenter().ScaleToFit().Text(company).FontSize(15).SemiBold().FontColor(Colors.Grey.Darken4);
            }

            column.Item().PaddingTop(3, Unit.Millimetre).Height(20, Unit.Millimetre).AlignCenter().AlignMiddle().ScaleToFit()
                .Text(certificate.Title).FontFamily(HandwrittenFont).FontSize(46).FontColor(model.AccentColorHex);

            // Room to write a name above the line.
            column.Item().Height(20, Unit.Millimetre).AlignCenter().Width(120, Unit.Millimetre).AlignBottom().LineHorizontal(1).LineColor(Colors.Grey.Darken2);

            column.Item().PaddingTop(5, Unit.Millimetre).Height(23, Unit.Millimetre).AlignCenter().AlignMiddle().ScaleToFit()
                .Text(certificate.GunName).FontSize(54).Bold().FontColor(Colors.Grey.Darken4);
            column.Item().AlignCenter().Text(CertificateValue(PartyTemplateFieldKind.Score, model, certificate)).FontSize(23).SemiBold().FontColor(Colors.Grey.Darken4);

            column.Item().ExtendVertical().AlignBottom().AlignCenter()
                .Text($"Laser tag, {CertificateValue(PartyTemplateFieldKind.PartyDate, model, certificate)}").FontSize(11).FontColor(Colors.Grey.Darken2);
        });
    }
}
