using Lanyard.Application.Services.LaserGuns;

namespace Lanyard.Tests.Services.LaserGuns;

/// <summary>For tests about something else: every gun goes by its number.</summary>
internal sealed class NoGunNames : ILiveGunNames
{
    public static readonly NoGunNames Instance = new();

    public Task<GunNameLookup> ForKioskAsync(Guid clientId) => Task.FromResult(GunNameLookup.Empty);

    public void Clear()
    {
    }
}
