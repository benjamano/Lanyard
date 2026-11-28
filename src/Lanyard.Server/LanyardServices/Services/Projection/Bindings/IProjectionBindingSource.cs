using Lanyard.Infrastructure.DTO;

namespace Lanyard.Application.Services.Projection.Bindings;

/// <summary>
/// Who a binding is resolved for. CompanyId is the program's company, which the runner has already
/// checked matches the kiosk's; LocationId is the kiosk's location, null when none is assigned.
/// PartyRoom is the kiosk's party room (Client.PartyRoom), read when the program starts; null =
/// the whole location.
/// </summary>
/// <param name="Purpose">On a screen, or spoken aloud: names have a separate switch for each.</param>
/// <param name="GameClientId">
/// The kiosk whose laser game the game.* live parts describe, when that isn't the kiosk itself
/// (an automation rule's trigger kiosk, for an announcement on the arena speakers).
/// </param>
public sealed record ProjectionBindingContext(
    int CompanyId,
    int? LocationId,
    Guid ClientId,
    DateTime NowUtc,
    string? PartyRoom = null,
    BindingPurpose Purpose = BindingPurpose.Screen,
    Guid? GameClientId = null);

public enum BindingPurpose
{
    Screen,
    Speech
}

/// <summary>
/// One live data source a projection parameter can be bound to. Sources are singletons and run
/// outside any signed-in tenant (the runner uses the system context factory), so each one must
/// filter by <see cref="ProjectionBindingContext.CompanyId"/> itself.
/// </summary>
public interface IProjectionBindingSource
{
    /// <summary>One of <see cref="ProjectionBindingKeys"/>.</summary>
    string Key { get; }

    /// <summary>The text to show, or Ok(null) when there's no data yet and the fallback should show.</summary>
    Task<Result<string?>> ResolveAsync(ProjectionBindingContext context, CancellationToken cancellationToken);
}
