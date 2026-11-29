using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection;

namespace Lanyard.Application.Services.Projection;

/// <summary>
/// A Play a Video step with Wait Until Video Ends switched on holds until the kiosk page reports
/// that its video finished, instead of for the step's fixed time. The runner and the kiosk's
/// video template both decide with <see cref="WaitsForVideoEnd"/>, so they can't disagree.
/// </summary>
public static class VideoEndWait
{
    /// <summary>
    /// How long a step waits for the kiosk page to report the video's length before giving up
    /// and moving on: no kiosk page is showing it, or the file never loads.
    /// </summary>
    public static readonly TimeSpan DefaultLoadTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Slack on top of the video's reported length before the step stops waiting for the end,
    /// for buffering and for an ended report that never arrives.
    /// </summary>
    public static readonly TimeSpan DefaultEndGrace = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a step waits, once its video has loaded, for a video whose length the browser
    /// can't tell (some recorded WebMs). Long, because the end report is all there is to go on.
    /// </summary>
    public static readonly TimeSpan DefaultUnknownLengthTimeout = TimeSpan.FromHours(4);

    public static bool WaitsForVideoEnd(ProjectionProgramStep step)
    {
        if (!string.Equals(step.Template?.Name, ProjectionTemplateNames.PlayVideo, StringComparison.Ordinal))
        {
            return false;
        }

        // With no video chosen the kiosk shows an error and has nothing to finish, so the step
        // keeps its fixed time rather than sitting out the load timeout.
        return bool.TryParse(ValueOf(step, ProjectionParameterNames.WaitUntilVideoEnds), out bool waits) && waits
            && Guid.TryParse(ValueOf(step, ProjectionParameterNames.Video), out _);
    }

    private static string? ValueOf(ProjectionProgramStep step, string parameterName) =>
        step.ParameterValues
            .FirstOrDefault(v => v.Parameter is { IsActive: true } p && p.Name == parameterName)
            ?.Value;
}
