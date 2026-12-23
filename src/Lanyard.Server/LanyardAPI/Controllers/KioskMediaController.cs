using Lanyard.API.Extensions;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.Projection.Shows;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.API.Controllers
{
    /// <summary>
    /// Media for the anonymous kiosk page (/kiosk/{clientId}/{programId}). Like the company
    /// logo endpoint, it never accepts a raw file id: the file is resolved server-side from the
    /// projection program step an admin configured, so it can only ever serve a video that is
    /// already part of a program. The kiosk page previously embedded the entire video in its
    /// (equally anonymous) HTML as a base64 data: URL, so this exposes nothing new while letting
    /// the browser stream it with Range requests instead of the server buffering it in memory.
    /// </summary>
    [ApiController]
    [Route("api/kiosk")]
    public class KioskMediaController(IDbContextFactory<ApplicationDbContext> factory, IFileService fileService) : ControllerBase
    {
        public const string VideoParameterName = Lanyard.Shared.Projection.ProjectionParameterNames.Video;

        [HttpGet("programs/{programId:guid}/steps/{stepId:guid}/video")]
        [AllowAnonymous]
        public async Task<IActionResult> GetStepVideo(Guid programId, Guid stepId, CancellationToken cancellationToken)
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

            string? fileIdValue = await ctx.ProjectionProgramSteps
                .AsNoTracking()
                .TagWith("File id set on a live show step's video parameter, to stream the video to a kiosk")
                .TagWithCallSite()
                .Where(s => s.Id == stepId && s.ProjectionProgramId == programId)
                // A deleted step or program stops serving its video, so a stale kiosk page can't keep playing it.
                .Where(s => s.IsActive && s.ProjectionProgram != null && s.ProjectionProgram.IsActive)
                .SelectMany(s => s.ParameterValues)
                .Where(pv => pv.Parameter != null && pv.Parameter.Name == VideoParameterName)
                .Select(pv => pv.Value)
                .FirstOrDefaultAsync(cancellationToken);

            if (!Guid.TryParse(fileIdValue, out Guid fileId))
            {
                return NotFound();
            }

            Result<FileContent> content = await fileService.OpenFileContentAsync(fileId, FileContentStreamingExtensions.ParseRequestedRange(Request), cancellationToken);

            if (!content.Success || content.Data is null)
            {
                return this.FileContentFailure(content.Error);
            }

            if (content.Data.Metadata.ContentType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) != true)
            {
                await content.Data.DisposeAsync();
                return NotFound();
            }

            return await this.StreamFileContentAsync(content.Data, cacheFor: TimeSpan.FromDays(1));
        }

        /// <summary>
        /// A picture or video a show's scenes use, for the kiosk page and its preloading. Served
        /// only if a live revision (draft or published) of that show uses the file, as a
        /// background or in a slot, so the anonymous URL can't be pointed at any other file.
        /// </summary>
        [HttpGet("shows/{showId:guid}/media/{fileId:guid}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetShowMedia(Guid showId, Guid fileId, CancellationToken cancellationToken)
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

            // Layer settings are JSON; the id is matched in the text the serializer writes for it.
            string idText = fileId.ToString("D");

            bool used = await ctx.ShowScenes
                .AsNoTracking()
                .TagWith("Whether a live show revision uses this file, so the anonymous media URL only serves show files")
                .TagWithCallSite()
                .Where(s => s.IsActive && s.ShowRevision != null && s.ShowRevision.IsActive
                    && s.ShowRevision.State != ShowRevisionState.Superseded
                    && s.ShowRevision.ProjectionProgramId == showId
                    && s.ShowRevision.ProjectionProgram != null && s.ShowRevision.ProjectionProgram.IsActive)
                .AnyAsync(s => s.BackgroundFileId == fileId
                    || s.Layers.Any(l => l.IsActive
                        && (l.Kind == SceneLayerKind.Image || l.Kind == SceneLayerKind.Video || l.Kind == SceneLayerKind.Slideshow)
                        && l.SettingsJson.Contains(idText)), cancellationToken);

            if (!used)
            {
                return NotFound();
            }

            Result<FileContent> content = await fileService.OpenFileContentAsync(fileId, FileContentStreamingExtensions.ParseRequestedRange(Request), cancellationToken);

            if (!content.Success || content.Data is null)
            {
                return this.FileContentFailure(content.Error);
            }

            string? type = content.Data.Metadata.ContentType;

            if (type?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) != true
                && type?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true)
            {
                await content.Data.DisposeAsync();
                return NotFound();
            }

            return await this.StreamFileContentAsync(content.Data, cacheFor: TimeSpan.FromDays(1));
        }
    }
}
