using Lanyard.Application.Services.Clients;
using Moq;

namespace Lanyard.Tests.Services.Clients;

internal static class NoKioskEvents
{
    public static readonly IKioskEventLog Instance = Mock.Of<IKioskEventLog>();
}
