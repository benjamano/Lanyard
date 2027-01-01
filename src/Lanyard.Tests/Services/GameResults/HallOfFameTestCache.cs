using Lanyard.Application.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lanyard.Tests.Services.GameResults;

internal static class HallOfFameTestCache
{
    public static HallOfFameCache Create() => new(new MemoryCache(new MemoryCacheOptions()), NullLogger<HallOfFameCache>.Instance);
}
