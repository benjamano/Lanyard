using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.Application.Services.Parties;

public record PartyDocument(byte[] Pdf, string FileName);

public interface IPartyDocumentService
{
    // Same access rule as viewing the booking. A cancelled party still prints (it might be
    // reinstated), so nothing about its status is checked here. authorisedBy is the name signed
    // on the voucher: whoever is printing it, never stored.
    // hideAllergies prints that some were given but not what they are, for a copy an AI agent reads.
    Task<Result<PartyDocument>> BuildAsync(LocationScope scope, Guid bookingId, PartyDocumentType type, string? authorisedBy, bool hideAllergies = false, CancellationToken cancellationToken = default);

    // A party's laser tag certificates, for anyone who works at its location. A private hire can have
    // them too. Nothing in the file, its title or its name says whose party it was.
    Task<Result<PartyDocument>> BuildCertificateAsync(LocationScope scope, Guid bookingId, PartyCertificateChoice choice, CancellationToken cancellationToken = default);

    // The company's saved voucher or feedback form filled in with a made-up party, so the box
    // positions can be checked before any real party is printed.
    Task<Result<PartyDocument>> BuildPreviewAsync(LocationScope scope, int companyId, PartyArtworkDocument document, string? authorisedBy, CancellationToken cancellationToken = default);
}
