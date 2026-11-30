using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Microsoft.Extensions.Logging.Abstractions;
using Lanyard.Infrastructure.DTO;
using Moq;

namespace Lanyard.Tests.Services.Projection.Shows;

/// <summary>A show conversion that does nothing, for tests of the old step editor's service.</summary>
public static class TestShowConversion
{
    public static IShowConversionService NoOp()
    {
        Mock<IShowConversionService> mock = new();
        mock.Setup(m => m.EnsureConvertedAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<bool>.Ok(true));
        mock.Setup(m => m.ConvertAllMissingAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<int>.Ok(0));
        return mock.Object;
    }

    /// <summary>The real conversion, so runner tests that seed old steps play them as converted shows.</summary>
    public static IShowConversionService Real(ISystemDbContextFactory factory) =>
        new ShowConversionService(factory, new ShowLocks(), Events(), NullLogger<ShowConversionService>.Instance);

    public static ShowPublishEvents Events() => new(NullLogger<ShowPublishEvents>.Instance);
}
