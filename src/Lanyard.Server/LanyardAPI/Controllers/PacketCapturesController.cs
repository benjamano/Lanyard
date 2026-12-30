using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.LaserGame.Capture;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Lanyard.API.Controllers;

// Kiosk-facing: a kiosk uploads a laser game recording it made. Only a kiosk, and only for itself.
//
// The status codes matter to the kiosk, which reads them to decide what to do with its copy:
// 400 means "this file will never be accepted" (it deletes it), anything else means "try again
// later" (it keeps it). So a server-side failure is a 500, never the 400 ToActionResult would give.
[ApiController]
public class PacketCapturesController(IPacketRecordingUploadService uploads) : ControllerBase
{
    private readonly IPacketRecordingUploadService _uploads = uploads;

    [HttpPost(PacketCaptureRoutes.UploadTemplate)]
    [RequestSizeLimit(PacketRecordingUploadService.MaxUploadBytes + 64 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = PacketRecordingUploadService.MaxUploadBytes + 64 * 1024)]
    public async Task<IActionResult> Upload(Guid clientId, CancellationToken cancellationToken)
    {
        switch (await KioskRequestAuthorization.AuthorizeAsync(HttpContext, clientId))
        {
            case KioskRequestAccess.Denied:
                return Challenge(KioskAuthenticationDefaults.Scheme);
            case KioskRequestAccess.NotThisKiosk:
                return NotFound();
            case KioskRequestAccess.Staff:
                // Staff add recordings by uploading the file in File Manager instead.
                return Forbid();
        }

        // A kiosk still on the old shared secret has no id of its own, so it can't show the route
        // is its own; AuthorizeAsync lets that through, so check here.
        if (KioskRequestAuthorization.GetClientId(User) != clientId)
        {
            return NotFound();
        }

        if (!Request.HasFormContentType)
        {
            return BadRequest(Result<bool>.Fail("Send the recording as a multipart form."));
        }

        IFormCollection form = await Request.ReadFormAsync(cancellationToken);
        IFormFile? file = form.Files.GetFile(PacketCaptureRoutes.FileField);

        if (file == null)
        {
            return BadRequest(Result<bool>.Fail($"No \"{PacketCaptureRoutes.FileField}\" file was sent."));
        }

        Result<LaserCapture> valid = await _uploads.ValidateAsync(file, cancellationToken);

        if (!valid.IsSuccess)
        {
            return BadRequest(Result<bool>.Fail(valid.Error!));
        }

        Result<PacketRecording> saved = await _uploads.SaveAsync(clientId, file, valid.Data!, cancellationToken);

        if (!saved.IsSuccess)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, Result<bool>.Fail(saved.Error!));
        }

        return Ok(Result<Guid>.Ok(saved.Data!.Id));
    }
}
