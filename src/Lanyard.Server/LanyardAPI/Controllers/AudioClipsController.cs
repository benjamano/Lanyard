using Lanyard.API.Extensions;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Shared.AudioClips;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.API.Controllers;

/// <summary>
/// Serves audio clips to kiosks, which download them before playing them over the music.
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class AudioClipsController(IDbContextFactory<ApplicationDbContext> factory, IFileService fileService, Lanyard.Application.Services.Speech.ILiveSpeechStore liveSpeech, Lanyard.Application.Services.Tenancy.ITenantContext tenant) : ControllerBase
{
    // A kiosk (its credential, or the media token in the URL it streams from) or a signed-in user,
    // as for songs (MusicController.GetAudioFile). Either way the tenant filter keeps it to their company.
    [HttpGet("{id:guid}/audio")]
    public async Task<IActionResult> GetAudio(Guid id, CancellationToken cancellationToken)
    {
        if (await KioskRequestAuthorization.AuthorizeAsync(HttpContext) == KioskRequestAccess.Denied)
        {
            return Challenge(KioskAuthenticationDefaults.Scheme);
        }

        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

        var clip = await ctx.AudioClips
            .AsNoTracking()
            .TagWith("File and kind of an audio clip, to stream it to the player")
            .TagWithCallSite()
            .Where(x => x.Id == id && x.DeleteDate == null)
            .Select(x => new { x.FileMetadataId, FileName = x.FileMetadata!.FileName, x.Kind })
            .FirstOrDefaultAsync(cancellationToken);

        if (clip?.FileMetadataId is not Guid fileMetadataId)
        {
            return NotFound("Audio clip not found.");
        }

        Result<FileContent> download = await fileService.OpenFileContentAsync(fileMetadataId, FileContentStreamingExtensions.ParseRequestedRange(Request), cancellationToken);

        if (!download.IsSuccess || download.Data is null)
        {
            return this.FileContentFailure(download.Error);
        }

        // A typed announcement's audio changes under the same clip id when its words change, and
        // its words could name someone, so browsers don't keep it. (Kiosks cache clips themselves,
        // by ContentVersion, so they never relied on this header.)
        if (clip.Kind == AudioClipKind.Speech)
        {
            Response.Headers.CacheControl = "no-store";
        }

        // From the stored file name, never the type the uploader's browser claimed.
        return await this.StreamFileContentAsync(
            download.Data,
            contentType: AudioClipFormats.ContentTypeFor(clip.FileName),
            cacheFor: clip.Kind == AudioClipKind.Speech ? null : TimeSpan.FromDays(1));
    }

    // A live announcement filled in for one play ("Ava's party, please..."). The kiosk it was made
    // for fetches it straight away; it lives only in server memory for a few minutes and is
    // never cached anywhere, since it can name a child. The clip id is checked through the
    // tenant-filtered context, so another company's kiosk gets "not found" like a wrong id.
    [HttpGet("{id:guid}/live/{liveId:regex(^[[0-9a-f]]{{32}}$)}")]
    public async Task<IActionResult> GetLive(Guid id, string liveId, CancellationToken cancellationToken)
    {
        if (await KioskRequestAuthorization.AuthorizeAsync(HttpContext) == KioskRequestAccess.Denied)
        {
            return Challenge(KioskAuthenticationDefaults.Scheme);
        }

        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

        int? companyId = await ctx.AudioClips
            .AsNoTracking()
            .TagWith("Company that owns an audio clip, to fetch its live speech preview")
            .TagWithCallSite()
            .Where(x => x.Id == id && x.DeleteDate == null)
            .Select(x => (int?)x.CompanyId)
            .FirstOrDefaultAsync(cancellationToken);

        if (companyId is not int company || liveSpeech.Get(id, company, liveId) is not byte[] wav)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-store";
        return File(wav, "audio/wav", enableRangeProcessing: true);
    }

    // A live (typed) announcement from the Announce page: no clip behind it, so it's checked
    // against the caller's own company (the kiosk's, from its credential). In memory only and
    // never cached, like the filled-in kind above.
    [HttpGet("live/{liveId:regex(^[[0-9a-f]]{{32}}$)}")]
    public async Task<IActionResult> GetLiveAnnouncement(string liveId)
    {
        if (await KioskRequestAuthorization.AuthorizeAsync(HttpContext) == KioskRequestAccess.Denied)
        {
            return Challenge(KioskAuthenticationDefaults.Scheme);
        }

        if (tenant.CompanyId is not int companyId || liveSpeech.Get(Guid.Empty, companyId, liveId) is not byte[] wav)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-store";
        return File(wav, "audio/wav", enableRangeProcessing: true);
    }
}

