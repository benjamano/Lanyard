using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services;

/// <param name="ActionType">One of <see cref="AutomationActionTypes"/>.</param>
/// <param name="ParametersJson">The same settings an automation action of that type stores.</param>
/// <param name="CompanyId">
/// Whose action this is. Take it from a row the server already trusts (the show, the dashboard),
/// never from the browser: everything the action points at is checked against it.
/// </param>
/// <param name="Source">What asked for it, for the log ("Scene cue").</param>
/// <param name="SourceClientId">The kiosk it came from, if any. Live announcements talk about its game.</param>
/// <param name="ClipSource">What an audio clip's play log says played it.</param>
public sealed record ActionRequest(
    string ActionType, string ParametersJson, int CompanyId, string Source, Guid? SourceClientId = null,
    AudioClipPlaySource ClipSource = AudioClipPlaySource.Automation);

/// <summary>An action that belongs to no rule and is never saved, with what an ordinary one has no place for.</summary>
public sealed class OneOffAction : AutomationRuleAction
{
    public AudioClipPlaySource ClipSource { get; init; }
}

/// <summary>
/// Runs one automation action outside a rule, through the executor the rules use.
/// </summary>
/// <remarks>
/// System level: it checks whose kiosk, playlist, show, scene and clip the action names, but not who
/// is asking. For a signed-in person, check their role first, or use a service that does
/// (IDmxDeskService for lights).
/// </remarks>
public interface IActionRunner
{
    /// <summary>Never throws, except when <paramref name="ct"/> is cancelled. A failure says why in plain words.</summary>
    Task<Result<bool>> RunAsync(ActionRequest request, CancellationToken ct = default);
}
