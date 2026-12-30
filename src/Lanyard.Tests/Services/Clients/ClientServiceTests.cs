using Lanyard.Tests.Services.GameResults;
using Lanyard.Tests.Services.Projection.Shows;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.VideoDevices;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Audio;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.SignalR;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Clients;
using Lanyard.Application.SignalR;
using Microsoft.AspNetCore.SignalR;

namespace Lanyard.Tests.Services.Clients
{
    [TestClass]
    public class ClientServiceTests
    {
        public TestContext TestContext { get; set; }

        private DbContextOptions<ApplicationDbContext> GetInMemoryOptions()
        {
            return new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
        }

        private ClientService GetService(DbContextOptions<ApplicationDbContext> options, IKioskFleetEventBus? fleetEvents = null, IClientEqualiserEventBus? equaliserEvents = null, IHallOfFameCache? hallOfFame = null)
        {
            var factoryMock = new Mock<IDbContextFactory<ApplicationDbContext>>();
            factoryMock.Setup(f => f.CreateDbContextAsync(It.IsAny<System.Threading.CancellationToken>()))
                .ReturnsAsync(() => new ApplicationDbContext(options));

            var signalRProjectionControlHubMock = new Mock<ISignalRProjectionControlHub>();

            var hubContextMock = new Mock<IHubContext<SignalRControlHub>>();

            var loggerMock = new Mock<Microsoft.Extensions.Logging.ILogger<ClientService>>();

            // UpdateClientAsync now writes through the cache (to keep connection-ID lookups fresh
            // on reconnect), so a real MemoryCache is needed here - an unconfigured Mock<IMemoryCache>
            // throws on .Set() since CreateEntry() isn't stubbed.
            var cacheMock = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());

            return new ClientService(factoryMock.Object, hubContextMock.Object, loggerMock.Object, cacheMock, fleetEvents ?? new KioskFleetEventBus(), equaliserEvents ?? new ClientEqualiserEventBus(), hallOfFame ?? HallOfFameTestCache.Create());
        }

        // SignalRControlHub.ConnectedIds is a private static set with no InternalsVisibleTo, so
        // connectivity is exercised through the overridable seam on ClientService - the same
        // approach the automation action executor tests use for IsClientConnected.
        private sealed class TestableClientService : ClientService
        {
            private readonly IReadOnlyCollection<string> _connectedIds;

            public TestableClientService(IDbContextFactory<ApplicationDbContext> factory,
                IHubContext<SignalRControlHub> hubContext,
                Microsoft.Extensions.Logging.ILogger<ClientService> logger,
                Microsoft.Extensions.Caching.Memory.IMemoryCache cache,
                IReadOnlyCollection<string> connectedIds,
                IClientEqualiserEventBus? equaliserEvents = null)
                : base(factory, hubContext, logger, cache, new KioskFleetEventBus(), equaliserEvents ?? new ClientEqualiserEventBus(), HallOfFameTestCache.Create())
            {
                _connectedIds = connectedIds;
            }

            // protected, not protected internal: overriding a protected internal member from
            // another assembly narrows it, matching the action executor test subclasses.
            protected override IReadOnlyCollection<string> GetConnectedConnectionIds()
            {
                return _connectedIds;
            }
        }

        private static TestableClientService GetServiceWithConnectedIds(DbContextOptions<ApplicationDbContext> options, params string[] connectedIds)
        {
            var factoryMock = new Mock<IDbContextFactory<ApplicationDbContext>>();
            factoryMock.Setup(f => f.CreateDbContextAsync(It.IsAny<System.Threading.CancellationToken>()))
                .ReturnsAsync(() => new ApplicationDbContext(options));

            var hubContextMock = new Mock<IHubContext<SignalRControlHub>>();

            var loggerMock = new Mock<Microsoft.Extensions.Logging.ILogger<ClientService>>();

            // UpdateClientAsync now writes through the cache (to keep connection-ID lookups fresh
            // on reconnect), so a real MemoryCache is needed here - an unconfigured Mock<IMemoryCache>
            // throws on .Set() since CreateEntry() isn't stubbed.
            var cacheMock = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());

            return new TestableClientService(factoryMock.Object, hubContextMock.Object, loggerMock.Object, cacheMock, connectedIds);
        }

        private static ProjectionProgramService GetProjectionProgramService(DbContextOptions<ApplicationDbContext> options)
        {
            var factoryMock = new Mock<IDbContextFactory<ApplicationDbContext>>();
            factoryMock.Setup(f => f.CreateDbContextAsync(It.IsAny<System.Threading.CancellationToken>()))
                .ReturnsAsync(() => new ApplicationDbContext(options));

            var clientServiceMock = new Mock<IClientService>();

            return new ProjectionProgramService(factoryMock.Object, clientServiceMock.Object, TestShowConversion.NoOp());
        }

        [TestMethod]
        public async Task CreateClientAsync_ShouldAddClient()
        {
            var options = GetInMemoryOptions();

            var ctx = new ApplicationDbContext(options);

            var service = GetService(options);

            var client = new Client { Id = Guid.NewGuid(), Name = "Test Client" };

            var result = await service.CreateClientAsync(client);

            Assert.IsTrue(result.Success);
            Assert.IsNotNull(await ctx.Clients.FindAsync(client.Id));
        }

        [TestMethod]
        public async Task GetClientFromIdAsync_ShouldReturnClient()
        {
            var options = GetInMemoryOptions();

            var ctx = new ApplicationDbContext(options);

            var client = new Client { Id = Guid.NewGuid(), Name = "Test Client" };

            ctx.Clients.Add(client);

            ctx.SaveChanges();

            var service = GetService(options);

            var result = await service.GetClientFromIdAsync(client.Id);

            Assert.IsTrue(result.Success);

            Assert.AreEqual(client.Id, result.Data?.Id);
        }

        [TestMethod]
        public async Task UpdateClientAsync_ShouldUpdateClient()
        {
            var options = GetInMemoryOptions();

            var ctx = new ApplicationDbContext(options);

            var client = new Client { Id = Guid.NewGuid(), Name = "Old Name" };

            ctx.Clients.Add(client);

            ctx.SaveChanges();

            var service = GetService(options);

            client.Name = "New Name";

            var result = await service.UpdateClientAsync(client);

            Assert.IsTrue(result.Success);
            Assert.AreEqual("New Name", (await ctx.Clients.FindAsync(client.Id))?.Name);
        }

        [TestMethod]
        public async Task UpdateClientAsync_PopulatesConnectionIdCacheInBothDirections()
        {
            var options = GetInMemoryOptions();

            var factoryMock = new Mock<IDbContextFactory<ApplicationDbContext>>();
            factoryMock.Setup(f => f.CreateDbContextAsync(It.IsAny<System.Threading.CancellationToken>()))
                .ReturnsAsync(() => new ApplicationDbContext(options));

            var hubContextMock = new Mock<IHubContext<SignalRControlHub>>();
            var loggerMock = new Mock<Microsoft.Extensions.Logging.ILogger<ClientService>>();
            var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());

            var service = new ClientService(factoryMock.Object, hubContextMock.Object, loggerMock.Object, cache, new KioskFleetEventBus(), new ClientEqualiserEventBus(), HallOfFameTestCache.Create());

            var client = new Client { Id = Guid.NewGuid(), Name = "Kiosk", MostRecentConnectionId = "connection-1" };

            await using (var ctx = new ApplicationDbContext(options))
            {
                ctx.Clients.Add(client);
                await ctx.SaveChangesAsync();
            }

            var updateResult = await service.UpdateClientAsync(client);
            Assert.IsTrue(updateResult.Success, updateResult.Error);

            int invocationsAfterUpdate = factoryMock.Invocations.Count;

            var byClientId = await service.GetClientCurrentConnectionIdAsync(client.Id);
            var byConnectionId = await service.GetClientIdFromConnectionIdAsync("connection-1");

            // UpdateClientAsync must populate the cache immediately - otherwise a client that
            // reconnects with a new connection ID keeps routing commands to the dead old one for
            // up to the cache's 10-minute TTL. Asserting no further DB calls happened confirms
            // both lookups above were served from cache, not a fresh query.
            Assert.AreEqual(invocationsAfterUpdate, factoryMock.Invocations.Count,
                "Expected the connection ID lookups to be served from cache without hitting the database.");

            Assert.IsTrue(byClientId.Success);
            Assert.AreEqual("connection-1", byClientId.Data);

            Assert.IsTrue(byConnectionId.Success);
            Assert.AreEqual(client.Id, byConnectionId.Data);
        }

        [TestMethod]
        public async Task GetConnectedClientsAsync_ShouldReturnClientsWithoutError()
        {
            var options = GetInMemoryOptions();

            var service = GetService(options);

            var result = await service.GetConnectedClientsAsync();

            Assert.IsTrue(result.Success);
            Assert.IsNotNull(result.Data);
        }

        [TestMethod]
        public async Task GetClientsAsync_ShouldReturnAddedClients()
        {
            var options = GetInMemoryOptions();

            var service = GetService(options);

            var result = await service.CreateClientAsync(new Client { Id = Guid.NewGuid(), Name = "Client 1", MostRecentConnectionId = Guid.NewGuid().ToString() });

            Assert.IsTrue(result.Success);

            var result1 = await service.GetClientsAsync();

            TestContext.WriteLine("Connected Clients Count: " + result1.Data?.Count());

            Assert.IsTrue(result1.Success);
            Assert.IsNotNull(result1.Data);
            Assert.AreEqual(1, result1.Data?.Count(), "Expected one connected client.");
        }

        [TestMethod]
        public async Task GetClientsAsync_ShouldReturnEmptyListWhenNoClients()
        {
            var options = GetInMemoryOptions();

            var service = GetService(options);

            var result = await service.GetClientsAsync();

            Assert.IsTrue(result.Success);
            Assert.IsNotNull(result.Data);
            Assert.AreEqual(0, result.Data?.Count(), "Expected zero connected clients.");
        }

        [TestMethod]
        public async Task GetClientsAsync_ShouldProjectLastDisconnectDate()
        {
            var options = GetInMemoryOptions();

            var service = GetService(options);

            var disconnectedAt = new DateTime(2026, 8, 27, 9, 30, 0, DateTimeKind.Utc);

            var createResult = await service.CreateClientAsync(new Client
            {
                Id = Guid.NewGuid(),
                Name = "Kiosk 1",
                MostRecentConnectionId = Guid.NewGuid().ToString(),
                LastDisconnectDate = disconnectedAt
            });

            Assert.IsTrue(createResult.Success, createResult.Error);

            var result = await service.GetClientsAsync();

            Assert.IsTrue(result.Success, result.Error);
            Assert.IsNotNull(result.Data);

            var client = result.Data!.Single();

            Assert.AreEqual(disconnectedAt, client.LastDisconnectDate, "Expected LastDisconnectDate to survive the projection.");
        }

        [TestMethod]
        public async Task GetClientsWithCapabilitiesAsync_ShouldProjectLastDisconnectDate()
        {
            var options = GetInMemoryOptions();

            var service = GetService(options);

            var disconnectedAt = new DateTime(2026, 8, 27, 9, 30, 0, DateTimeKind.Utc);

            var createResult = await service.CreateClientAsync(new Client
            {
                Id = Guid.NewGuid(),
                Name = "Kiosk 1",
                MostRecentConnectionId = Guid.NewGuid().ToString(),
                LastDisconnectDate = disconnectedAt
            });

            Assert.IsTrue(createResult.Success, createResult.Error);

            var result = await service.GetClientsWithCapabilitiesAsync();

            Assert.IsTrue(result.Success, result.Error);
            Assert.IsNotNull(result.Data);

            var client = result.Data!.Single();

            Assert.AreEqual(disconnectedAt, client.LastDisconnectDate, "Expected LastDisconnectDate to survive the projection.");
        }

        [TestMethod]
        public async Task GetClientsWithCapabilitiesAsync_ShouldReturnNullLastDisconnectDateForClientThatHasNeverDisconnected()
        {
            var options = GetInMemoryOptions();

            var service = GetService(options);

            var createResult = await service.CreateClientAsync(new Client
            {
                Id = Guid.NewGuid(),
                Name = "Kiosk 1",
                MostRecentConnectionId = Guid.NewGuid().ToString(),
                LastLogin = DateTime.UtcNow
            });

            Assert.IsTrue(createResult.Success, createResult.Error);

            var result = await service.GetClientsWithCapabilitiesAsync();

            Assert.IsTrue(result.Success, result.Error);
            Assert.IsNotNull(result.Data);

            var client = result.Data!.Single();

            Assert.IsNull(client.LastDisconnectDate, "A client that has never dropped should project a null disconnect date.");
        }

        [TestMethod]
        public async Task GetClientsAsync_ShouldMarkClientConnectedWhenItsConnectionIdIsConnected()
        {
            var options = GetInMemoryOptions();

            var connectionId = Guid.NewGuid().ToString();

            var service = GetServiceWithConnectedIds(options, connectionId);

            var createResult = await service.CreateClientAsync(new Client
            {
                Id = Guid.NewGuid(),
                Name = "Kiosk 1",
                MostRecentConnectionId = connectionId
            });

            Assert.IsTrue(createResult.Success, createResult.Error);

            var result = await service.GetClientsAsync();

            Assert.IsTrue(result.Success, result.Error);
            Assert.IsNotNull(result.Data);
            Assert.IsTrue(result.Data!.Single().IsCurrentlyConnected, "Expected the client to read as connected.");
        }

        [TestMethod]
        public async Task GetClientsWithCapabilitiesAsync_ShouldMarkClientDisconnectedWhenItsConnectionIdIsAbsent()
        {
            var options = GetInMemoryOptions();

            var service = GetServiceWithConnectedIds(options, Guid.NewGuid().ToString());

            var createResult = await service.CreateClientAsync(new Client
            {
                Id = Guid.NewGuid(),
                Name = "Kiosk 1",
                MostRecentConnectionId = Guid.NewGuid().ToString(),
                LastDisconnectDate = DateTime.UtcNow.AddMinutes(-42)
            });

            Assert.IsTrue(createResult.Success, createResult.Error);

            var result = await service.GetClientsWithCapabilitiesAsync();

            Assert.IsTrue(result.Success, result.Error);
            Assert.IsNotNull(result.Data);
            Assert.IsFalse(result.Data!.Single().IsCurrentlyConnected, "A connection ID absent from the hub set should read as offline.");
        }

        [TestMethod]
        public async Task GetClientsWithCapabilitiesAsync_ShouldReturnEmptyListWhenNoClients()
        {
            var options = GetInMemoryOptions();

            var service = GetService(options);

            var result = await service.GetClientsWithCapabilitiesAsync();

            Assert.IsTrue(result.Success);
            Assert.IsNotNull(result.Data);
            Assert.AreEqual(0, result.Data?.Count(), "Expected zero connected clients with capabilities.");
        }

        [TestMethod]
        public async Task GetClientsWithCapabilitiesAsync_ShouldReturnClientWithCapabilities()
        {
            var options = GetInMemoryOptions();

            var service = GetService(options);

            var resultCreate = await service.CreateClientAsync(new Client
            {
                Id = Guid.NewGuid(),
                Name = "Client 1",
                MostRecentConnectionId = Guid.NewGuid().ToString(),
            });

            Assert.IsTrue(resultCreate.Success);
            Assert.IsNotNull(resultCreate.Data);

            var resultCreate1 = await service.AddClientProjectionAsync(new ClientProjectionSettings
            {
                ClientId = resultCreate.Data.Id,
                IsActive = true,
                ProjectionProgramId = Guid.NewGuid(),
                DisplayIndex = 0,
                Height = 1080,
                Width = 1920,
            });

            Assert.IsTrue(resultCreate1.Success, resultCreate1.Error);

            var result = await service.GetClientsWithCapabilitiesAsync();

            TestContext.WriteLine("Clients with Capabilities Count: " + result.Data?.Count());

            Assert.IsTrue(result.Success);
            Assert.IsNotNull(result.Data);
            Assert.AreEqual(1, result.Data?.Count(), "Expected one connected client with capabilities.");
        }

        [TestMethod]
        public async Task GetClientProjectionSettingsAsync_ShouldReturnEmptyListWithInvalidClient()
        {
            var options = GetInMemoryOptions();

            var service = GetService(options);

            var result = await service.GetClientProjectionSettingsAsync(Guid.NewGuid());

            Assert.IsTrue(result.Success);
            Assert.IsNotNull(result.Data);
            Assert.AreEqual(0, result.Data?.Count(), "Expected zero client projection settings.");
        }

        [TestMethod]
        public async Task AddClientProjectionAsync_ShouldNotAddProjectionForInvalidClient()
        {
            var options = GetInMemoryOptions();

            var service = GetService(options);

            var result = await service.AddClientProjectionAsync(new ClientProjectionSettings
            {
                ClientId = Guid.Empty,
                ProjectionProgramId = Guid.NewGuid(),
            });

            Assert.IsFalse(result.Success);
            Assert.AreEqual("Client ID is required.", result.Error);
        }

        [TestMethod]
        public async Task AddClientProjectionAsync_ShouldNotAddProjectionForInvalidProjectionProgram()
        {
            var options = GetInMemoryOptions();

            var service = GetService(options);

            var result = await service.AddClientProjectionAsync(new ClientProjectionSettings
            {
                ProjectionProgramId = Guid.Empty,
            });

            Assert.IsFalse(result.Success);
            Assert.AreEqual("Projection program ID is required.", result.Error);
        }

        [TestMethod]
        public async Task AddClientProjectionAsync_ShouldNotAddProjectionForInvalidDisplayIndex()
        {
            var options = GetInMemoryOptions();

            var service = GetService(options);

            var result = await service.AddClientProjectionAsync(new ClientProjectionSettings
            {
                ProjectionProgramId = Guid.NewGuid(),
                ClientId = Guid.NewGuid(),
                DisplayIndex = -1,
            });

            Assert.IsFalse(result.Success);
            Assert.AreEqual("Display index must be zero or greater.", result.Error);
        }

        [TestMethod]
        public async Task AddClientProjectionAsync_ShouldNotAddProjectionForInvalidWidthOrHeight()
        {
            var options = GetInMemoryOptions();

            var service = GetService(options);

            var result = await service.AddClientProjectionAsync(new ClientProjectionSettings
            {
                ProjectionProgramId = Guid.NewGuid(),
                ClientId = Guid.NewGuid(),
                DisplayIndex = 0,
                Height = -1,
            });

            Assert.IsFalse(result.Success);
            Assert.AreEqual("Height must be greater than zero.", result.Error);

            var result1 = await service.AddClientProjectionAsync(new ClientProjectionSettings
            {
                ProjectionProgramId = Guid.NewGuid(),
                ClientId = Guid.NewGuid(),
                DisplayIndex = 0,
                Height = 0,
            });

            Assert.IsFalse(result1.Success);
            Assert.AreEqual("Height must be greater than zero.", result.Error);

            var result2 = await service.AddClientProjectionAsync(new ClientProjectionSettings
            {
                ProjectionProgramId = Guid.NewGuid(),
                ClientId = Guid.NewGuid(),
                DisplayIndex = 0,
                Height = 1080,
                Width = -1
            });

            Assert.IsFalse(result2.Success);
            Assert.AreEqual("Width must be greater than zero.", result2.Error);

            var result3 = await service.AddClientProjectionAsync(new ClientProjectionSettings
            {
                ProjectionProgramId = Guid.NewGuid(),
                ClientId = Guid.NewGuid(),
                DisplayIndex = 0,
                Height = 1080,
                Width = 0
            });

            Assert.IsFalse(result3.Success);
            Assert.AreEqual("Width must be greater than zero.", result3.Error);
        }

        [TestMethod]
        public async Task GetClientProjectionSettingsAsync_ShouldReturnClientProjectionSettings()
        {
            var options = GetInMemoryOptions();

            var service = GetService(options);

            var projectionService = GetProjectionProgramService(options);

            var resultCreate2 = await projectionService.CreateProjectionProgramAsync(new ProjectionProgram
            {
                Name = "Projection Program",
                IsActive = true
            });

            Assert.IsTrue(resultCreate2.Success);
            Assert.IsNotNull(resultCreate2.Data);

            var resultCreate = await service.CreateClientAsync(new Client
            {
                Name = "Client 1",
                MostRecentConnectionId = Guid.NewGuid().ToString(),
            });

            Assert.IsTrue(resultCreate.Success, resultCreate.Error);
            Assert.IsNotNull(resultCreate.Data);

            var resultCreate1 = await service.AddClientProjectionAsync(new ClientProjectionSettings
            {
                ClientId = resultCreate.Data.Id,
                IsActive = true,
                ProjectionProgramId = resultCreate2.Data.Id,
                DisplayIndex = 0,
                Height = 1080,
                Width = 1920,
            });
            Assert.IsTrue(resultCreate1.Success, resultCreate1.Error);

            var result = await service.GetClientProjectionSettingsAsync(resultCreate.Data.Id);

            Assert.IsTrue(result.Success);
            Assert.IsNotNull(result.Data);
            Assert.AreEqual(1, result.Data?.Count(), "Expected one client projection setting.");
        }

        private static async Task<(Guid ClientId, Guid ActiveStepId, Guid DeletedStepId)> SeedClientWithProgramAsync(DbContextOptions<ApplicationDbContext> options, bool programIsActive)
        {
            await using var ctx = new ApplicationDbContext(options);

            Guid clientId = Guid.NewGuid();
            Guid programId = Guid.NewGuid();
            Guid activeStepId = Guid.NewGuid();
            Guid deletedStepId = Guid.NewGuid();

            ctx.Clients.Add(new Client { Id = clientId, Name = "Client 1" });
            ctx.ProjectionPrograms.Add(new ProjectionProgram { Id = programId, Name = "Program", IsActive = programIsActive });
            ctx.ProjectionProgramSteps.Add(new ProjectionProgramStep { Id = activeStepId, ProjectionProgramId = programId, SortOrder = 0, IsActive = true });
            ctx.ProjectionProgramSteps.Add(new ProjectionProgramStep { Id = deletedStepId, ProjectionProgramId = programId, SortOrder = 1, IsActive = false });
            ctx.ClientProjectionSettings.Add(new ClientProjectionSettings
            {
                Id = Guid.NewGuid(), ClientId = clientId, ProjectionProgramId = programId, DisplayIndex = 0, Width = 1920, Height = 1080, IsActive = true,
            });
            await ctx.SaveChangesAsync();

            return (clientId, activeStepId, deletedStepId);
        }

        [TestMethod]
        public async Task GetClientProjectionSettingsAsync_LeavesOutSoftDeletedSteps()
        {
            var options = GetInMemoryOptions();
            var service = GetService(options);
            var (clientId, activeStepId, _) = await SeedClientWithProgramAsync(options, programIsActive: true);

            var result = await service.GetClientProjectionSettingsAsync(clientId);

            Assert.IsTrue(result.Success, result.Error);
            List<ProjectionProgramStep> steps = result.Data!.Single().ProjectionProgram!.ProjectionProgramSteps;
            Assert.AreEqual(1, steps.Count, "A deleted step must not be sent to the kiosk.");
            Assert.AreEqual(activeStepId, steps[0].Id);
        }

        [TestMethod]
        public async Task ConvertIntoClientProjectionSettingsDTO_SkipsAssignmentsToDeletedPrograms()
        {
            var options = GetInMemoryOptions();
            var service = GetService(options);
            var (clientId, _, _) = await SeedClientWithProgramAsync(options, programIsActive: false);

            var settings = await service.GetClientProjectionSettingsAsync(clientId);
            var dtos = service.ConvertIntoClientProjectionSettingsDTO(settings.Data!);

            Assert.IsTrue(dtos.Success, dtos.Error);
            Assert.AreEqual(0, dtos.Data!.Count());
        }

        [TestMethod]
        public async Task ConvertIntoClientProjectionSettingsDTO_SendsOnlyActiveSteps()
        {
            var options = GetInMemoryOptions();
            var service = GetService(options);
            var (clientId, _, _) = await SeedClientWithProgramAsync(options, programIsActive: true);

            var settings = await service.GetClientProjectionSettingsAsync(clientId);
            var dtos = service.ConvertIntoClientProjectionSettingsDTO(settings.Data!);

            Assert.IsTrue(dtos.Success, dtos.Error);
            Assert.AreEqual(1, dtos.Data!.Single().ProjectionProgram.ProjectionProgramSteps.Count());
        }

        [TestMethod]
        public async Task UpdateOfflineFallbackSettingsAsync_SavesTheSettings()
        {
            var options = GetInMemoryOptions();
            var service = GetService(options);
            var (clientId, _, _) = await SeedClientWithProgramAsync(options, programIsActive: true);

            var result = await service.UpdateOfflineFallbackSettingsAsync(clientId, enabled: false, offlineAfterSeconds: 120, cacheLimitMb: 4096);

            Assert.IsTrue(result.Success, result.Error);
            await using var ctx = new ApplicationDbContext(options);
            Client saved = await ctx.Clients.SingleAsync(x => x.Id == clientId);
            Assert.IsFalse(saved.OfflineFallbackEnabled);
            Assert.AreEqual(120, saved.OfflineAfterSeconds);
            Assert.AreEqual(4096, saved.ProjectionCacheLimitMb);
        }

        [TestMethod]
        [DataRow(9, 2048)]
        [DataRow(601, 2048)]
        [DataRow(30, 255)]
        public async Task UpdateOfflineFallbackSettingsAsync_RejectsOutOfRangeValues(int offlineAfterSeconds, int cacheLimitMb)
        {
            var options = GetInMemoryOptions();
            var service = GetService(options);
            var (clientId, _, _) = await SeedClientWithProgramAsync(options, programIsActive: true);

            var result = await service.UpdateOfflineFallbackSettingsAsync(clientId, enabled: true, offlineAfterSeconds, cacheLimitMb);

            Assert.IsFalse(result.Success);
        }

        [TestMethod]
        public async Task UpdateClientAsync_DoesNotOverwriteOfflineSettingsWithAStaleCopy()
        {
            var options = GetInMemoryOptions();
            var service = GetService(options);
            var (clientId, _, _) = await SeedClientWithProgramAsync(options, programIsActive: true);

            // Another settings tab loaded the client before the offline settings were changed.
            Client stale = (await service.GetClientFromIdAsync(clientId)).Data!;

            await service.UpdateOfflineFallbackSettingsAsync(clientId, enabled: false, offlineAfterSeconds: 90, cacheLimitMb: 512);

            await using (var other = new ApplicationDbContext(options))
            {
                Client row = await other.Clients.SingleAsync(x => x.Id == clientId);
                row.NightlyTestEnabled = true;
                row.NightlyTestParts = SelfTestParts.Speakers;
                row.NightlyTestHandledUtc = new DateTime(2026, 12, 28, 4, 5, 0, DateTimeKind.Utc);
                await other.SaveChangesAsync();
            }

            stale.Notes = "Saved from another tab";
            await service.UpdateClientAsync(stale);

            await using var ctx = new ApplicationDbContext(options);
            Client saved = await ctx.Clients.SingleAsync(x => x.Id == clientId);
            Assert.AreEqual("Saved from another tab", saved.Notes);
            Assert.IsFalse(saved.OfflineFallbackEnabled);
            Assert.AreEqual(90, saved.OfflineAfterSeconds);
            Assert.AreEqual(512, saved.ProjectionCacheLimitMb);
            Assert.IsTrue(saved.NightlyTestEnabled);
            Assert.AreEqual(SelfTestParts.Speakers, saved.NightlyTestParts);
            Assert.IsNotNull(saved.NightlyTestHandledUtc);
        }

        [TestMethod]
        public async Task UpdateClientAsync_AChangedRestart_LeavesASelfTestAtItsOwnTimeAlone()
        {
            var options = GetInMemoryOptions();
            var service = GetService(options);
            var (clientId, _, _) = await SeedClientWithProgramAsync(options, programIsActive: true);
            DateTime lastNight = DateTime.UtcNow.AddHours(-10);

            await using (var other = new ApplicationDbContext(options))
            {
                Client row = await other.Clients.SingleAsync(x => x.Id == clientId);
                row.NightlyTestEnabled = true;
                row.NightlyTestAfterRestart = false;
                row.NightlyTestHandledUtc = lastNight;
                await other.SaveChangesAsync();
            }

            Client client = (await service.GetClientFromIdAsync(clientId)).Data!;
            client.AutoRestartTimeOfDay = client.AutoRestartTimeOfDay.AddHours(3);
            await service.UpdateClientAsync(client);

            await using var ctx = new ApplicationDbContext(options);
            Assert.AreEqual(lastNight, (await ctx.Clients.SingleAsync(x => x.Id == clientId)).NightlyTestHandledUtc, "Tonight's may still be waiting to start");
        }

        [TestMethod]
        public async Task UpdateClientAsync_AChangedRestart_DoesntBringTonightsSelfTestForward()
        {
            var options = GetInMemoryOptions();
            var service = GetService(options);
            var (clientId, _, _) = await SeedClientWithProgramAsync(options, programIsActive: true);
            DateTime lastNight = DateTime.UtcNow.AddHours(-10);

            await using (var other = new ApplicationDbContext(options))
            {
                Client row = await other.Clients.SingleAsync(x => x.Id == clientId);
                row.NightlyTestEnabled = true;
                row.NightlyTestHandledUtc = lastNight;
                await other.SaveChangesAsync();
            }

            async Task<DateTime?> HandledAfterAsync(Action<Client> change)
            {
                Client client = (await service.GetClientFromIdAsync(clientId)).Data!;
                change(client);
                await service.UpdateClientAsync(client);

                await using var ctx = new ApplicationDbContext(options);
                return (await ctx.Clients.SingleAsync(x => x.Id == clientId)).NightlyTestHandledUtc;
            }

            Assert.AreEqual(lastNight, await HandledAfterAsync(x => x.Notes = "By the bar"));
            Assert.IsTrue(await HandledAfterAsync(x => x.AutoRestartTimeOfDay = x.AutoRestartTimeOfDay.AddHours(3)) > lastNight.AddHours(9));
        }

        [TestMethod]
        public async Task SetClientAvailableScreensAsync_ShouldUpdateScreens()
        {
            var options = GetInMemoryOptions();

            var ctx = new ApplicationDbContext(options);

            var service = GetService(options);

            var resultCreate = await service.CreateClientAsync(new Client
            {
                Name = "Client 1",
                MostRecentConnectionId = Guid.NewGuid().ToString(),
            });

            Assert.IsTrue(resultCreate.Success);
            Assert.IsNotNull(resultCreate.Data);

            var screens = new List<ClientAvailableScreenDTO>
            {
                new() { Name = "Screen1", Width = 1920, Height = 1080 },
                new() { Name = "Screen2", Width = 1280, Height = 720 }
            };

            var result = await service.SetClientAvailableScreensAsync(resultCreate.Data.Id, screens);

            Assert.IsTrue(result.Success);

            var updatedClientResult = await service.GetClientAvailableScreensAsync(resultCreate.Data.Id);

            Assert.IsTrue(updatedClientResult.Success);
            Assert.IsNotNull(updatedClientResult.Data);
            Assert.AreEqual(2, updatedClientResult.Data!.Count(), "Expected two available screens.");
        }

        [TestMethod]
        public async Task SetClientAvailableScreensAsync_ReturnsFailureWhenClientNotFound()
        {
            var options = GetInMemoryOptions();

            var ctx = new ApplicationDbContext(options);

            var service = GetService(options);

            var screens = new List<ClientAvailableScreenDTO>
            {
                new() { Name = "Screen1", Width = 1920, Height = 1080 },
                new() { Name = "Screen2", Width = 1280, Height = 720 }
            };

            var result = await service.SetClientAvailableScreensAsync(Guid.NewGuid(), screens);

            Assert.IsFalse(result.Success);
            Assert.AreEqual("Client not found for the given client ID.", result.Error);
        }

        [TestMethod]
        public async Task GetClientAvailableScreensAsync_ReturnsEmptyListWhenClientNotFound()
        {
            var options = GetInMemoryOptions();

            var ctx = new ApplicationDbContext(options);

            var service = GetService(options);

            var result = await service.GetClientAvailableScreensAsync(Guid.NewGuid());

            Assert.IsTrue(result.Success);
            Assert.IsNotNull(result.Data);
            Assert.AreEqual(0, result.Data!.Count(), "Expected no available screens.");
        }

        [TestMethod]
        public async Task SetClientAvailableVideoDevicesAsync_ShouldAddDevices()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            ClientService service = GetService(options);

            Result<Client?> resultCreate = await service.CreateClientAsync(new Client
            {
                Name = "Client 1",
                MostRecentConnectionId = Guid.NewGuid().ToString(),
            });

            Assert.IsTrue(resultCreate.Success);
            Assert.IsNotNull(resultCreate.Data);

            List<ClientAvailableVideoDeviceDTO> devices =
            [
                new() { ClientId = resultCreate.Data.Id, DeviceName = "Webcam 1", DeviceId = Guid.NewGuid() },
                new() { ClientId = resultCreate.Data.Id, DeviceName = "Capture Card", DeviceId = Guid.NewGuid() }
            ];

            Result<bool> result = await service.SetClientAvailableVideoDevicesAsync(resultCreate.Data.Id, devices);

            Assert.IsTrue(result.Success, result.Error);

            Result<IEnumerable<ClientAvailableVideoDevice>> getResult = await service.GetClientAvailableVideoDevicesAsync(resultCreate.Data.Id);

            Assert.IsTrue(getResult.Success);
            Assert.IsNotNull(getResult.Data);
            Assert.AreEqual(2, getResult.Data!.Count(), "Expected two available video devices.");
        }

        [TestMethod]
        public async Task SetClientAvailableVideoDevicesAsync_ShouldDeactivateUnseenDevices()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            ClientService service = GetService(options);

            Result<Client?> resultCreate = await service.CreateClientAsync(new Client
            {
                Name = "Client 1",
                MostRecentConnectionId = Guid.NewGuid().ToString(),
            });

            Assert.IsTrue(resultCreate.Success);
            Assert.IsNotNull(resultCreate.Data);

            Guid clientId = resultCreate.Data.Id;

            List<ClientAvailableVideoDeviceDTO> initialDevices =
            [
                new() { ClientId = clientId, DeviceName = "Webcam 1", DeviceId = Guid.NewGuid() },
                new() { ClientId = clientId, DeviceName = "Capture Card", DeviceId = Guid.NewGuid() }
            ];

            Result<bool> firstResult = await service.SetClientAvailableVideoDevicesAsync(clientId, initialDevices);

            Assert.IsTrue(firstResult.Success, firstResult.Error);

            List<ClientAvailableVideoDeviceDTO> secondReport =
            [
                new() { ClientId = clientId, DeviceName = "Webcam 1", DeviceId = Guid.NewGuid() }
            ];

            Result<bool> secondResult = await service.SetClientAvailableVideoDevicesAsync(clientId, secondReport);

            Assert.IsTrue(secondResult.Success, secondResult.Error);

            Result<IEnumerable<ClientAvailableVideoDevice>> getResult = await service.GetClientAvailableVideoDevicesAsync(clientId);

            Assert.IsTrue(getResult.Success);
            Assert.IsNotNull(getResult.Data);
            Assert.AreEqual(1, getResult.Data!.Count(), "Expected only the still-present video device to be active.");
            Assert.AreEqual("Webcam 1", getResult.Data!.First().DeviceName);

            ApplicationDbContext ctx = new(options);

            ClientAvailableVideoDevice? deactivatedDevice = await ctx.ClientAvailableVideoDevices
                .Where(x => x.ClientId == clientId)
                .Where(x => x.DeviceName == "Capture Card")
                .FirstOrDefaultAsync();

            Assert.IsNotNull(deactivatedDevice, "Expected the unseen device to still exist in the database.");
            Assert.IsFalse(deactivatedDevice!.IsActive, "Expected the unseen device to be deactivated.");
        }

        [TestMethod]
        public async Task SetClientAvailableVideoDevicesAsync_ShouldReactivateReturningDevice()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            ClientService service = GetService(options);

            Result<Client?> resultCreate = await service.CreateClientAsync(new Client
            {
                Name = "Client 1",
                MostRecentConnectionId = Guid.NewGuid().ToString(),
            });

            Assert.IsTrue(resultCreate.Success);
            Assert.IsNotNull(resultCreate.Data);

            Guid clientId = resultCreate.Data.Id;

            List<ClientAvailableVideoDeviceDTO> initialDevices =
            [
                new() { ClientId = clientId, DeviceName = "Webcam 1", DeviceId = Guid.NewGuid() }
            ];

            Result<bool> firstResult = await service.SetClientAvailableVideoDevicesAsync(clientId, initialDevices);

            Assert.IsTrue(firstResult.Success, firstResult.Error);

            Result<bool> secondResult = await service.SetClientAvailableVideoDevicesAsync(clientId, []);

            Assert.IsTrue(secondResult.Success, secondResult.Error);

            Result<IEnumerable<ClientAvailableVideoDevice>> afterRemoval = await service.GetClientAvailableVideoDevicesAsync(clientId);

            Assert.IsTrue(afterRemoval.Success);
            Assert.AreEqual(0, afterRemoval.Data!.Count(), "Expected no active video devices after removal.");

            Result<bool> thirdResult = await service.SetClientAvailableVideoDevicesAsync(clientId, initialDevices);

            Assert.IsTrue(thirdResult.Success, thirdResult.Error);

            Result<IEnumerable<ClientAvailableVideoDevice>> afterReturn = await service.GetClientAvailableVideoDevicesAsync(clientId);

            Assert.IsTrue(afterReturn.Success);
            Assert.AreEqual(1, afterReturn.Data!.Count(), "Expected the returning video device to be reactivated.");

            ApplicationDbContext ctx = new(options);

            int totalRows = await ctx.ClientAvailableVideoDevices
                .Where(x => x.ClientId == clientId)
                .CountAsync();

            Assert.AreEqual(1, totalRows, "Expected the returning device to reuse its existing row, not create a duplicate.");
        }

        [TestMethod]
        public async Task SetClientAvailableVideoDevicesAsync_ReturnsFailureWhenClientNotFound()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            ClientService service = GetService(options);

            List<ClientAvailableVideoDeviceDTO> devices =
            [
                new() { ClientId = Guid.NewGuid(), DeviceName = "Webcam 1", DeviceId = Guid.NewGuid() }
            ];

            Result<bool> result = await service.SetClientAvailableVideoDevicesAsync(Guid.NewGuid(), devices);

            Assert.IsFalse(result.Success);
            Assert.AreEqual("Client not found for the given client ID.", result.Error);
        }

        [TestMethod]
        public async Task GetAllActiveVideoDeviceNamesAsync_ReturnsDistinctSortedNamesAcrossClients()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            ClientService service = GetService(options);

            Result<Client?> clientOneResult = await service.CreateClientAsync(new Client { Name = "Client 1" });
            Result<Client?> clientTwoResult = await service.CreateClientAsync(new Client { Name = "Client 2" });

            Assert.IsTrue(clientOneResult.Success);
            Assert.IsTrue(clientTwoResult.Success);

            Result<bool> setOneResult = await service.SetClientAvailableVideoDevicesAsync(clientOneResult.Data!.Id,
            [
                new ClientAvailableVideoDeviceDTO { DeviceName = "Webcam 1", DeviceId = Guid.NewGuid() },
                new ClientAvailableVideoDeviceDTO { DeviceName = "Capture Card", DeviceId = Guid.NewGuid() }
            ]);

            Result<bool> setTwoResult = await service.SetClientAvailableVideoDevicesAsync(clientTwoResult.Data!.Id,
            [
                new ClientAvailableVideoDeviceDTO { DeviceName = "Webcam 1", DeviceId = Guid.NewGuid() }
            ]);

            Assert.IsTrue(setOneResult.Success, setOneResult.Error);
            Assert.IsTrue(setTwoResult.Success, setTwoResult.Error);

            Result<IEnumerable<string>> result = await service.GetAllActiveVideoDeviceNamesAsync();

            Assert.IsTrue(result.Success, result.Error);
            Assert.IsNotNull(result.Data);

            List<string> deviceNames = result.Data!.ToList();

            Assert.AreEqual(2, deviceNames.Count, "Expected the shared device name to be de-duplicated.");
            Assert.AreEqual("Capture Card", deviceNames[0], "Expected device names to be sorted alphabetically.");
            Assert.AreEqual("Webcam 1", deviceNames[1]);
        }

        [TestMethod]
        public async Task GetAllActiveVideoDeviceNamesAsync_ExcludesInactiveDevices()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            ClientService service = GetService(options);

            Result<Client?> clientResult = await service.CreateClientAsync(new Client { Name = "Client 1" });

            Assert.IsTrue(clientResult.Success);

            Guid clientId = clientResult.Data!.Id;

            Result<bool> firstSetResult = await service.SetClientAvailableVideoDevicesAsync(clientId,
            [
                new ClientAvailableVideoDeviceDTO { DeviceName = "Webcam 1", DeviceId = Guid.NewGuid() },
                new ClientAvailableVideoDeviceDTO { DeviceName = "Capture Card", DeviceId = Guid.NewGuid() }
            ]);

            Assert.IsTrue(firstSetResult.Success, firstSetResult.Error);

            Result<bool> secondSetResult = await service.SetClientAvailableVideoDevicesAsync(clientId,
            [
                new ClientAvailableVideoDeviceDTO { DeviceName = "Webcam 1", DeviceId = Guid.NewGuid() }
            ]);

            Assert.IsTrue(secondSetResult.Success, secondSetResult.Error);

            Result<IEnumerable<string>> result = await service.GetAllActiveVideoDeviceNamesAsync();

            Assert.IsTrue(result.Success, result.Error);
            Assert.IsNotNull(result.Data);
            Assert.AreEqual(1, result.Data!.Count(), "Expected the deactivated device name to be excluded.");
            Assert.AreEqual("Webcam 1", result.Data!.First());
        }

        [TestMethod]
        public async Task GetAllActiveVideoDeviceNamesAsync_ReturnsEmptyWhenNoDevices()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            ClientService service = GetService(options);

            Result<IEnumerable<string>> result = await service.GetAllActiveVideoDeviceNamesAsync();

            Assert.IsTrue(result.Success, result.Error);
            Assert.IsNotNull(result.Data);
            Assert.AreEqual(0, result.Data!.Count(), "Expected no device names when nothing has been reported.");
        }

        [TestMethod]
        public async Task GetAllActiveVideoDevicesWithClientNamesAsync_ReturnsJoinedClientNamesSorted()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            ClientService service = GetService(options);

            Result<Client?> clientBravo = await service.CreateClientAsync(new Client { Name = "Bravo PC" });
            Result<Client?> clientAlpha = await service.CreateClientAsync(new Client { Name = "Alpha PC" });

            Assert.IsTrue(clientBravo.Success);
            Assert.IsTrue(clientAlpha.Success);

            Result<bool> setBravo = await service.SetClientAvailableVideoDevicesAsync(clientBravo.Data!.Id,
            [
                new ClientAvailableVideoDeviceDTO { DeviceName = "Webcam 1", DeviceId = Guid.NewGuid() }
            ]);

            Result<bool> setAlpha = await service.SetClientAvailableVideoDevicesAsync(clientAlpha.Data!.Id,
            [
                new ClientAvailableVideoDeviceDTO { DeviceName = "Capture Card", DeviceId = Guid.NewGuid() }
            ]);

            Assert.IsTrue(setBravo.Success, setBravo.Error);
            Assert.IsTrue(setAlpha.Success, setAlpha.Error);

            Result<IEnumerable<ActiveVideoDeviceInfoDTO>> result = await service.GetAllActiveVideoDevicesWithClientNamesAsync();

            Assert.IsTrue(result.Success, result.Error);
            Assert.IsNotNull(result.Data);

            List<ActiveVideoDeviceInfoDTO> devices = result.Data!.ToList();

            Assert.AreEqual(2, devices.Count);
            Assert.AreEqual("Alpha PC", devices[0].ClientName, "Expected devices sorted by client name.");
            Assert.AreEqual("Capture Card", devices[0].DeviceName);
            Assert.AreEqual(clientAlpha.Data!.Id, devices[0].ClientId);
            Assert.AreEqual("Bravo PC", devices[1].ClientName);
            Assert.AreEqual("Webcam 1", devices[1].DeviceName);
        }

        [TestMethod]
        public async Task GetAllActiveVideoDevicesWithClientNamesAsync_ExcludesInactiveDevices()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            ClientService service = GetService(options);

            Result<Client?> clientResult = await service.CreateClientAsync(new Client { Name = "Client 1" });

            Assert.IsTrue(clientResult.Success);

            Guid clientId = clientResult.Data!.Id;

            Result<bool> firstSet = await service.SetClientAvailableVideoDevicesAsync(clientId,
            [
                new ClientAvailableVideoDeviceDTO { DeviceName = "Webcam 1", DeviceId = Guid.NewGuid() },
                new ClientAvailableVideoDeviceDTO { DeviceName = "Capture Card", DeviceId = Guid.NewGuid() }
            ]);

            Assert.IsTrue(firstSet.Success, firstSet.Error);

            Result<bool> secondSet = await service.SetClientAvailableVideoDevicesAsync(clientId,
            [
                new ClientAvailableVideoDeviceDTO { DeviceName = "Webcam 1", DeviceId = Guid.NewGuid() }
            ]);

            Assert.IsTrue(secondSet.Success, secondSet.Error);

            Result<IEnumerable<ActiveVideoDeviceInfoDTO>> result = await service.GetAllActiveVideoDevicesWithClientNamesAsync();

            Assert.IsTrue(result.Success, result.Error);
            Assert.AreEqual(1, result.Data!.Count());
            Assert.AreEqual("Webcam 1", result.Data!.First().DeviceName);
        }

        [TestMethod]
        public async Task StartVideoPublisherOnClientAsync_FailsForUnknownClient()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            ClientService service = GetService(options);

            Result<bool> result = await service.StartVideoPublisherOnClientAsync(Guid.NewGuid(), "publisher-token");

            Assert.IsFalse(result.Success);
            Assert.AreEqual("Failed to get client.", result.Error);
        }

        [TestMethod]
        public async Task StartVideoPublisherOnClientAsync_FailsWhenClientHasNoConnection()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            ClientService service = GetService(options);

            Result<Client?> clientResult = await service.CreateClientAsync(new Client { Name = "Client 1" });

            Assert.IsTrue(clientResult.Success);

            Result<bool> result = await service.StartVideoPublisherOnClientAsync(clientResult.Data!.Id, "publisher-token");

            Assert.IsFalse(result.Success);
            Assert.AreEqual("Client has no active connection.", result.Error);
        }

        [TestMethod]
        public async Task StartVideoPublisherOnClientAsync_SendsCommandToClientConnection()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            var factoryMock = new Mock<IDbContextFactory<ApplicationDbContext>>();
            factoryMock.Setup(f => f.CreateDbContextAsync(It.IsAny<System.Threading.CancellationToken>()))
                .ReturnsAsync(() => new ApplicationDbContext(options));

            Mock<ISingleClientProxy> clientProxyMock = new();
            Mock<IHubClients> hubClientsMock = new();
            hubClientsMock.Setup(c => c.Client("connection-1")).Returns(clientProxyMock.Object);

            Mock<IHubContext<SignalRControlHub>> hubContextMock = new();
            hubContextMock.Setup(h => h.Clients).Returns(hubClientsMock.Object);

            ClientService service = new(
                factoryMock.Object,
                hubContextMock.Object,
                new Mock<Microsoft.Extensions.Logging.ILogger<ClientService>>().Object,
                new Mock<Microsoft.Extensions.Caching.Memory.IMemoryCache>().Object,
                new KioskFleetEventBus(),
                new ClientEqualiserEventBus(),
                HallOfFameTestCache.Create());

            Result<Client?> clientResult = await service.CreateClientAsync(new Client
            {
                Name = "Client 1",
                MostRecentConnectionId = "connection-1"
            });

            Assert.IsTrue(clientResult.Success);

            Result<bool> result = await service.StartVideoPublisherOnClientAsync(clientResult.Data!.Id, "publisher-token");

            Assert.IsTrue(result.Success, result.Error);
            clientProxyMock.Verify(p => p.SendCoreAsync("StartVideoPublisher",
                It.Is<object?[]>(args => args.Length == 1 && (string)args[0]! == "publisher-token"),
                It.IsAny<System.Threading.CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task SetClientAvailableAudioDevicesAsync_DeactivatesUnseenAndReactivatesReturningDevices()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            ClientService service = GetService(options);

            Result<Client?> resultCreate = await service.CreateClientAsync(new Client { Name = "Client 1" });

            Assert.IsTrue(resultCreate.Success);

            Guid clientId = resultCreate.Data!.Id;

            // Two identical TVs report the same friendly name - the endpoint ID is what tells them apart.
            List<ClientAvailableAudioDeviceDTO> firstReport =
            [
                new() { ClientId = clientId, Id = "{0.0.0.00000000}.{speakers}", Name = "Speakers (Realtek)" },
                new() { ClientId = clientId, Id = "{0.0.0.00000000}.{tv-1}", Name = "LG TV (NVIDIA High Definition Audio)" },
                new() { ClientId = clientId, Id = "{0.0.0.00000000}.{tv-2}", Name = "LG TV (NVIDIA High Definition Audio)" }
            ];

            Result<bool> firstResult = await service.SetClientAvailableAudioDevicesAsync(clientId, firstReport);

            Assert.IsTrue(firstResult.Success, firstResult.Error);

            Result<IEnumerable<ClientAvailableAudioDevice>> afterFirst = await service.GetClientAvailableAudioDevicesAsync(clientId);

            Assert.AreEqual(3, afterFirst.Data!.Count());

            // A TV goes to sleep and drops off the list.
            Result<bool> secondResult = await service.SetClientAvailableAudioDevicesAsync(clientId, firstReport.Take(2));

            Assert.IsTrue(secondResult.Success, secondResult.Error);

            Result<IEnumerable<ClientAvailableAudioDevice>> afterSecond = await service.GetClientAvailableAudioDevicesAsync(clientId);

            CollectionAssert.AreEquivalent(new[] { "{0.0.0.00000000}.{speakers}", "{0.0.0.00000000}.{tv-1}" }, afterSecond.Data!.Select(x => x.DeviceId).ToArray());

            // It wakes back up: the existing row is reactivated rather than duplicated.
            Result<bool> thirdResult = await service.SetClientAvailableAudioDevicesAsync(clientId, firstReport);

            Assert.IsTrue(thirdResult.Success, thirdResult.Error);

            await using ApplicationDbContext ctx = new(options);

            List<ClientAvailableAudioDevice> rows = await ctx.ClientAvailableAudioDevices.Where(x => x.ClientId == clientId).ToListAsync();

            Assert.AreEqual(3, rows.Count, "Expected the returning device to reuse its row.");
            Assert.IsTrue(rows.All(x => x.IsActive));
        }

        [TestMethod]
        public async Task SetClientAvailableAudioDevicesAsync_ReturnsFailureWhenClientNotFound()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            ClientService service = GetService(options);

            Result<bool> result = await service.SetClientAvailableAudioDevicesAsync(Guid.NewGuid(),
                [new() { Id = "{speakers}", Name = "Speakers" }]);

            Assert.IsFalse(result.Success);
        }

        private static (TestableClientService Service, Mock<ISingleClientProxy> Proxy) GetEqualiserService(DbContextOptions<ApplicationDbContext> options, params string[] connectedIds)
        {
            var factoryMock = new Mock<IDbContextFactory<ApplicationDbContext>>();
            factoryMock.Setup(f => f.CreateDbContextAsync(It.IsAny<System.Threading.CancellationToken>()))
                .ReturnsAsync(() => new ApplicationDbContext(options));

            Mock<ISingleClientProxy> clientProxyMock = new();
            Mock<IHubClients> hubClientsMock = new();
            hubClientsMock.Setup(c => c.Client(It.IsAny<string>())).Returns(clientProxyMock.Object);

            Mock<IHubContext<SignalRControlHub>> hubContextMock = new();
            hubContextMock.Setup(h => h.Clients).Returns(hubClientsMock.Object);

            TestableClientService service = new(
                factoryMock.Object,
                hubContextMock.Object,
                new Mock<Microsoft.Extensions.Logging.ILogger<ClientService>>().Object,
                new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
                connectedIds);

            return (service, clientProxyMock);
        }

        private static void VerifyEqualiserSent(Mock<ISingleClientProxy> proxy, MusicEqualiserSettings expected, Times times)
        {
            proxy.Verify(p => p.SendCoreAsync(ClientHubMethods.ReceiveEqualiserSettings,
                It.Is<object?[]>(args => args.Length == 1 && Equals(args[0], expected)),
                It.IsAny<System.Threading.CancellationToken>()), times);
        }

        // Open EQ buttons (Music page, Now playing widgets on dashboards) listen for this to
        // re-read the preset, so it must fire for the saved kiosk, even one that's offline.
        [TestMethod]
        public async Task SetClientEqualiserAsync_TellsOpenPagesTheKioskChanged()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
            var factoryMock = new Mock<IDbContextFactory<ApplicationDbContext>>();
            factoryMock.Setup(f => f.CreateDbContextAsync(It.IsAny<System.Threading.CancellationToken>()))
                .ReturnsAsync(() => new ApplicationDbContext(options));
            ClientEqualiserEventBus bus = new();
            List<Guid> published = [];
            bus.OnChanged += published.Add;

            TestableClientService service = new(
                factoryMock.Object,
                new Mock<IHubContext<SignalRControlHub>>().Object,
                new Mock<Microsoft.Extensions.Logging.ILogger<ClientService>>().Object,
                new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
                [],
                bus);

            Result<Client?> created = await service.CreateClientAsync(new Client { Name = "Bar" });

            Result<ClientEqualiserStateDTO> result = await service.SetClientEqualiserAsync(created.Data!.Id, new MusicEqualiserSettings(3, 0, 0));

            Assert.IsTrue(result.Success, result.Error);
            CollectionAssert.AreEqual(new[] { created.Data.Id }, published);
        }

        [TestMethod]
        public async Task SetClientEqualiserAsync_SavesAndPushesToAConnectedUpToDateKiosk()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
            (TestableClientService service, Mock<ISingleClientProxy> proxy) = GetEqualiserService(options, "connection-1");

            Result<Client?> created = await service.CreateClientAsync(new Client { Name = "Bar", MostRecentConnectionId = "connection-1", ReportedClientVersion = "1.0.48" });

            Result<ClientEqualiserStateDTO> result = await service.SetClientEqualiserAsync(created.Data!.Id, new MusicEqualiserSettings(6, 0, 1));

            Assert.IsTrue(result.Success, result.Error);
            Assert.AreEqual(EqualiserApplyStatus.Applied, result.Data!.Status);
            VerifyEqualiserSent(proxy, new MusicEqualiserSettings(6, 0, 1), Times.Once());

            Result<Client?> saved = await service.GetClientFromIdAsync(created.Data.Id);
            Assert.AreEqual(6, saved.Data!.EqBassDb);
            Assert.AreEqual(0, saved.Data.EqMidDb);
            Assert.AreEqual(1, saved.Data.EqTrebleDb);
        }

        [TestMethod]
        public async Task SetClientEqualiserAsync_SavesWithoutPushingWhenTheKioskIsOffline()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
            (TestableClientService service, Mock<ISingleClientProxy> proxy) = GetEqualiserService(options);

            Result<Client?> created = await service.CreateClientAsync(new Client { Name = "Bar", MostRecentConnectionId = "connection-1", ReportedClientVersion = "1.0.48" });

            Result<ClientEqualiserStateDTO> result = await service.SetClientEqualiserAsync(created.Data!.Id, new MusicEqualiserSettings(3, 1, -2));

            Assert.IsTrue(result.Success, result.Error);
            Assert.AreEqual(EqualiserApplyStatus.SavedKioskOffline, result.Data!.Status);
            proxy.Verify(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<System.Threading.CancellationToken>()), Times.Never);

            Result<ClientEqualiserStateDTO> reloaded = await service.GetClientEqualiserAsync(created.Data.Id);
            Assert.AreEqual(new MusicEqualiserSettings(3, 1, -2), reloaded.Data!.Settings);
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("1.0.47")]
        public async Task SetClientEqualiserAsync_ReportsAnOutdatedKioskWithoutSending(string? version)
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
            (TestableClientService service, Mock<ISingleClientProxy> proxy) = GetEqualiserService(options, "connection-1");

            Result<Client?> created = await service.CreateClientAsync(new Client { Name = "Bar", MostRecentConnectionId = "connection-1", ReportedClientVersion = version });

            Result<ClientEqualiserStateDTO> result = await service.SetClientEqualiserAsync(created.Data!.Id, new MusicEqualiserSettings(6, 0, 0));

            Assert.IsTrue(result.Success, result.Error);
            Assert.AreEqual(EqualiserApplyStatus.SavedKioskOutdated, result.Data!.Status);
            proxy.Verify(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<System.Threading.CancellationToken>()), Times.Never);
        }

        [TestMethod]
        public async Task SetClientEqualiserAsync_ClampsToTwelveDecibels()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
            (TestableClientService service, Mock<ISingleClientProxy> proxy) = GetEqualiserService(options, "connection-1");

            Result<Client?> created = await service.CreateClientAsync(new Client { Name = "Bar", MostRecentConnectionId = "connection-1", ReportedClientVersion = "1.1.0" });

            Result<ClientEqualiserStateDTO> result = await service.SetClientEqualiserAsync(created.Data!.Id, new MusicEqualiserSettings(40, -40, 5));

            Assert.AreEqual(new MusicEqualiserSettings(12, -12, 5), result.Data!.Settings);
            VerifyEqualiserSent(proxy, new MusicEqualiserSettings(12, -12, 5), Times.Once());
        }

        [TestMethod]
        public async Task SetClientEqualiserAsync_FailsForAnUnknownClient()
        {
            (TestableClientService service, _) = GetEqualiserService(GetInMemoryOptions());

            Result<ClientEqualiserStateDTO> result = await service.SetClientEqualiserAsync(Guid.NewGuid(), MusicEqualiserSettings.Flat);

            Assert.IsFalse(result.Success);
        }

        [TestMethod]
        public async Task UpdateClientAsync_LeavesTheEqualiserAlone()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
            (TestableClientService service, _) = GetEqualiserService(options);

            Result<Client?> created = await service.CreateClientAsync(new Client { Name = "Bar" });

            // A settings dialog loaded the client before the Music page turned the bass up...
            Result<Client?> stale = await service.GetClientFromIdAsync(created.Data!.Id);
            await service.SetClientEqualiserAsync(created.Data.Id, new MusicEqualiserSettings(6, 0, 0));

            // ...and then saves its copy.
            stale.Data!.Name = "Bar renamed";
            await service.UpdateClientAsync(stale.Data);

            Result<ClientEqualiserStateDTO> reloaded = await service.GetClientEqualiserAsync(created.Data.Id);
            Assert.AreEqual(6, reloaded.Data!.Settings.BassDb);
        }

        [TestMethod]
        public async Task SetClientPreferredAudioDeviceAsync_PushesSettingsToConnectedClient()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            var factoryMock = new Mock<IDbContextFactory<ApplicationDbContext>>();
            factoryMock.Setup(f => f.CreateDbContextAsync(It.IsAny<System.Threading.CancellationToken>()))
                .ReturnsAsync(() => new ApplicationDbContext(options));

            Mock<ISingleClientProxy> clientProxyMock = new();
            Mock<IHubClients> hubClientsMock = new();
            hubClientsMock.Setup(c => c.Client("connection-1")).Returns(clientProxyMock.Object);

            Mock<IHubContext<SignalRControlHub>> hubContextMock = new();
            hubContextMock.Setup(h => h.Clients).Returns(hubClientsMock.Object);

            TestableClientService service = new(
                factoryMock.Object,
                hubContextMock.Object,
                new Mock<Microsoft.Extensions.Logging.ILogger<ClientService>>().Object,
                new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
                ["connection-1"]);

            Result<Client?> clientResult = await service.CreateClientAsync(new Client
            {
                Name = "Client 1",
                MostRecentConnectionId = "connection-1"
            });

            Result<bool> result = await service.SetClientPreferredAudioDeviceAsync(clientResult.Data!.Id, "{speakers}", "Speakers (Realtek)");

            Assert.IsTrue(result.Success, result.Error);
            Assert.IsTrue(result.Data, "Expected the setting to be delivered live to the connected client.");

            clientProxyMock.Verify(p => p.SendCoreAsync("ReceiveAudioSettings",
                It.Is<object?[]>(args => args.Length == 1
                    && ((ClientAudioSettingsDTO)args[0]!).PreferredDeviceId == "{speakers}"
                    && ((ClientAudioSettingsDTO)args[0]!).PreferredDeviceName == "Speakers (Realtek)"),
                It.IsAny<System.Threading.CancellationToken>()), Times.Once);

            Result<Client?> saved = await service.GetClientFromIdAsync(clientResult.Data.Id);

            Assert.AreEqual("{speakers}", saved.Data!.PreferredAudioDeviceId);
            Assert.AreEqual("Speakers (Realtek)", saved.Data.PreferredAudioDeviceName);
        }

        [TestMethod]
        public async Task SetClientPreferredAudioDeviceAsync_SavesWithoutPushingWhenClientOffline()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            TestableClientService service = GetServiceWithConnectedIds(options);

            Result<Client?> clientResult = await service.CreateClientAsync(new Client
            {
                Name = "Client 1",
                MostRecentConnectionId = "connection-1"
            });

            Result<bool> result = await service.SetClientPreferredAudioDeviceAsync(clientResult.Data!.Id, "{speakers}", "Speakers (Realtek)");

            Assert.IsTrue(result.Success, result.Error);
            Assert.IsFalse(result.Data, "Expected an offline client to get the setting on its next connect instead.");

            Result<Client?> saved = await service.GetClientFromIdAsync(clientResult.Data.Id);

            Assert.AreEqual("{speakers}", saved.Data!.PreferredAudioDeviceId);
        }

        [TestMethod]
        public async Task SetClientPreferredAudioDeviceAsync_BlankIdClearsSetting()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            TestableClientService service = GetServiceWithConnectedIds(options);

            Result<Client?> clientResult = await service.CreateClientAsync(new Client
            {
                Name = "Client 1",
                PreferredAudioDeviceId = "{speakers}",
                PreferredAudioDeviceName = "Speakers (Realtek)"
            });

            Result<bool> result = await service.SetClientPreferredAudioDeviceAsync(clientResult.Data!.Id, "", "ignored");

            Assert.IsTrue(result.Success, result.Error);

            Result<Client?> saved = await service.GetClientFromIdAsync(clientResult.Data.Id);

            Assert.IsNull(saved.Data!.PreferredAudioDeviceId);
            Assert.IsNull(saved.Data.PreferredAudioDeviceName);
        }

        [TestMethod]
        public async Task GetClientAvailableVideoDevicesAsync_ReturnsEmptyListWhenClientNotFound()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();

            ClientService service = GetService(options);

            Result<IEnumerable<ClientAvailableVideoDevice>> result = await service.GetClientAvailableVideoDevicesAsync(Guid.NewGuid());

            Assert.IsTrue(result.Success);
            Assert.IsNotNull(result.Data);
            Assert.AreEqual(0, result.Data!.Count(), "Expected no available video devices.");
        }

        [TestMethod]
        public async Task DeleteClientProjectionSettingsAsync_ReturnsFailureWhenProjectionSettingsNotFound()
        {
            var options = GetInMemoryOptions();

            var ctx = new ApplicationDbContext(options);

            var service = GetService(options);

            var result = await service.DeleteClientProjectionSettingsAsync(Guid.NewGuid());

            Assert.IsFalse(result.Success);
            Assert.AreEqual("Client projection settings not found.", result.Error);
        }

        [TestMethod]
        public async Task DeleteClientProjectionSettingsAsync_DeletesClientProjectionSettings()
        {
            var options = GetInMemoryOptions();

            var ctx = new ApplicationDbContext(options);

            var service = GetService(options);

            var resultCreate = await service.CreateClientAsync(new Client
            {
                Id = Guid.NewGuid(),
                Name = "Client 1",
                MostRecentConnectionId = Guid.NewGuid().ToString(),
            });

            Assert.IsTrue(resultCreate.Success);
            Assert.IsNotNull(resultCreate.Data);

            var resultCreate1 = await service.AddClientProjectionAsync(new ClientProjectionSettings
            {
                ClientId = resultCreate.Data.Id,
                IsActive = true,
                ProjectionProgramId = Guid.NewGuid(),
                DisplayIndex = 0,
                Height = 1080,
                Width = 1920,
            });

            Assert.IsTrue(resultCreate1.Success, resultCreate1.Error);

            var result = await service.DeleteClientProjectionSettingsAsync(resultCreate1.Data);

            Assert.IsTrue(result.Success);

            var projectionSettings = await service.GetClientProjectionSettingsAsync(resultCreate.Data.Id);

            Assert.IsTrue(projectionSettings.Success);

            Assert.AreEqual(0, projectionSettings.Data?.Count(), "Expected zero client projection settings after deletion.");
        }

        [TestMethod]
        public async Task GetProjectionProgramAsync_ShouldReturnErrorWhenNotFound()
        {
            var options = GetInMemoryOptions();

            var service = GetProjectionProgramService(options);

            var result = await service.GetProjectionProgramAsync(Guid.NewGuid());

            Assert.IsFalse(result.Success);
            Assert.AreEqual("Projection program not found.", result.Error);
        }

        [TestMethod]
        public async Task GetProjectionProgramAsync_ShouldReturnProjectionProgram()
        {
            var options = GetInMemoryOptions();

            var service = GetProjectionProgramService(options);

            var result1 = await service.CreateProjectionProgramAsync(new ProjectionProgram
            {
                Name = "Test Program",
                IsActive = true
            });

            Assert.IsTrue(result1.IsSuccess);
            Assert.IsNotNull(result1.Data);

            var result = await service.GetProjectionProgramAsync(result1.Data.Id);

            Assert.IsTrue(result.Success);
            Assert.IsNotNull(result.Data);
            Assert.AreEqual("Test Program", result.Data.Name);
        }

        [TestMethod]
        public async Task GetProjectionProgramAsync_ShouldReturnProjectionProgramWithAllIncludes()
        {
            var options = GetInMemoryOptions();

            var service = GetProjectionProgramService(options);

            var result1 = await service.CreateProjectionProgramAsync(new ProjectionProgram
            {
                Name = "Test Program",
                IsActive = true,
                ProjectionProgramSteps =
                [
                    new()
                    {
                        IsActive = true,
                        SortOrder = 0,
                        Template = new ProjectionProgramStepTemplate
                        {
                            Name = "Template 1",
                            IsActive = true,
                            Parameters =
                            [
                                new()
                                {
                                    TemplateId = Guid.NewGuid(),
                                    DataType = "String",
                                    IsActive = true,
                                    Name = "Parameter 1",
                                    IsRequired = false
                                }
                            ]
                        },
                    }
                ]
            });

            Assert.IsTrue(result1.IsSuccess);
            Assert.IsNotNull(result1.Data);

            var result = await service.GetProjectionProgramAsync(result1.Data.Id);

            Assert.IsTrue(result.Success);
            Assert.IsNotNull(result.Data);
            Assert.IsNotNull(result.Data.ProjectionProgramSteps);
            Assert.HasCount(1, result.Data.ProjectionProgramSteps);
            Assert.IsNotNull(result.Data.ProjectionProgramSteps[0].Template);
            Assert.IsNotNull(result.Data.ProjectionProgramSteps[0].Template!.Parameters);
            Assert.HasCount(1, result.Data.ProjectionProgramSteps[0].Template!.Parameters);
            Assert.AreEqual("Test Program", result.Data.Name);
        }

        [TestMethod]
        public async Task DeleteProjectionProgramAsync_ShouldReturnErrorWhenNotFound()
        {
            var options = GetInMemoryOptions();

            var service = GetProjectionProgramService(options);

            var result = await service.DeleteProjectionProgramAsync(Guid.NewGuid());

            Assert.IsFalse(result.Success);
            Assert.AreEqual("Projection program not found.", result.Error);
        }

        [TestMethod]
        public async Task DeleteProjectionProgramAsync_ShouldReturnTrueWhenFound()
        {
            var options = GetInMemoryOptions();

            var service = GetProjectionProgramService(options);

            var result1 = await service.CreateProjectionProgramAsync(new ProjectionProgram
            {
                Name = "Test Program",
                IsActive = true
            });

            Assert.IsTrue(result1.IsSuccess);
            Assert.IsNotNull(result1.Data);

            var result = await service.DeleteProjectionProgramAsync(result1.Data.Id);

            Assert.IsTrue(result.Success);
        }

        [TestMethod]
        public async Task GetClientsWithCapabilitiesAsync_ShouldProjectReportedClientVersion()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
            ClientService service = GetService(options);
            DateTime reportedAt = new(2026, 10, 12, 9, 0, 0, DateTimeKind.Utc);

            await service.CreateClientAsync(new Client { Id = Guid.NewGuid(), Name = "Reported", ReportedClientVersion = "1.0.41", ClientVersionReportedAt = reportedAt });
            await service.CreateClientAsync(new Client { Id = Guid.NewGuid(), Name = "Old build" });

            Result<IEnumerable<ClientConnectedWithCapabilitiesDTO>> result = await service.GetClientsWithCapabilitiesAsync();

            Assert.IsTrue(result.Success, result.Error);
            ClientConnectedWithCapabilitiesDTO reported = result.Data!.Single(x => x.Name == "Reported");
            ClientConnectedWithCapabilitiesDTO oldBuild = result.Data!.Single(x => x.Name == "Old build");

            Assert.AreEqual("1.0.41", reported.ReportedClientVersion);
            Assert.AreEqual(reportedAt, reported.ClientVersionReportedAt);
            Assert.IsNull(oldBuild.ReportedClientVersion);
            Assert.IsNull(oldBuild.ClientVersionReportedAt);
        }

        [TestMethod]
        public async Task GetClientsAsync_ShouldProjectReportedClientVersion()
        {
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
            ClientService service = GetService(options);

            await service.CreateClientAsync(new Client { Id = Guid.NewGuid(), Name = "Reported", ReportedClientVersion = "1.0.41" });

            Result<IEnumerable<ClientConnectedDTO>> result = await service.GetClientsAsync();

            Assert.IsTrue(result.Success, result.Error);
            Assert.AreEqual("1.0.41", result.Data!.Single().ReportedClientVersion);
        }

        [TestMethod]
        public async Task UpdateClientAsync_DoesNotOverwriteUpdateRingOrPin_FromAStaleCopy()
        {
            // The settings tabs and the hub write back a whole Client loaded earlier; that must not
            // undo an update setting an admin saved in between.
            DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
            ClientService service = GetService(options);
            Guid id = Guid.NewGuid();

            await service.CreateClientAsync(new Client { Id = id, Name = "Kiosk" });
            Client staleCopy = (await service.GetClientFromIdAsync(id)).Data!;

            await using (ApplicationDbContext ctx = new(options))
            {
                Client stored = await ctx.Clients.SingleAsync(x => x.Id == id);
                stored.UpdateRing = Lanyard.Shared.Enum.ClientUpdateRing.Pinned;
                stored.PinnedClientVersion = "1.0.40";
                await ctx.SaveChangesAsync();
            }

            staleCopy.Name = "Renamed";
            Result<Client?> result = await service.UpdateClientAsync(staleCopy);

            Assert.IsTrue(result.Success, result.Error);

            await using ApplicationDbContext check = new(options);
            Client after = await check.Clients.AsNoTracking().SingleAsync(x => x.Id == id);
            Assert.AreEqual("Renamed", after.Name);
            Assert.AreEqual(Lanyard.Shared.Enum.ClientUpdateRing.Pinned, after.UpdateRing);
            Assert.AreEqual("1.0.40", after.PinnedClientVersion);
        }

        private static async Task<(int OwnLocationId, int OtherCompanyLocationId, Guid ClientId)> SeedClientWithLocationsAsync(DbContextOptions<ApplicationDbContext> options)
        {
            await using var ctx = new ApplicationDbContext(options);

            var own = new Company { Name = "Play2Day" };
            var other = new Company { Name = "Partyman" };
            ctx.Companies.AddRange(own, other);
            await ctx.SaveChangesAsync();

            var ownLocation = new Location { CompanyId = own.Id, Name = "Ipswich" };
            var otherLocation = new Location { CompanyId = other.Id, Name = "Colchester" };
            ctx.Locations.AddRange(ownLocation, otherLocation);

            var client = new Client { Id = Guid.NewGuid(), CompanyId = own.Id, Name = "Lobby kiosk" };
            ctx.Clients.Add(client);
            await ctx.SaveChangesAsync();

            return (ownLocation.Id, otherLocation.Id, client.Id);
        }

        [TestMethod]
        public async Task SetClientLocationAsync_PutsTheKioskInOneOfItsCompanysLocations()
        {
            var options = GetInMemoryOptions();
            (int ownLocationId, _, Guid clientId) = await SeedClientWithLocationsAsync(options);

            Result<bool> result = await GetService(options).SetClientLocationAsync(clientId, ownLocationId);

            Assert.IsTrue(result.IsSuccess, result.Error);
            await using var ctx = new ApplicationDbContext(options);
            Assert.AreEqual(ownLocationId, (await ctx.Clients.SingleAsync()).LocationId);
        }

        [TestMethod]
        public async Task SetClientLocationAsync_ClearsTheHallOfFame_AsOldScoresTakeTheNewPlacesGunNames()
        {
            var options = GetInMemoryOptions();
            (int ownLocationId, int otherCompanyLocationId, Guid clientId) = await SeedClientWithLocationsAsync(options);
            HallOfFameCache hallOfFame = HallOfFameTestCache.Create();
            List<int> cleared = [];
            hallOfFame.Changed += cleared.Add;
            ClientService service = GetService(options, hallOfFame: hallOfFame);

            await service.SetClientLocationAsync(clientId, otherCompanyLocationId);
            Assert.IsEmpty(cleared, "It didn't move.");

            await service.SetClientLocationAsync(clientId, ownLocationId);

            await using var ctx = new ApplicationDbContext(options);
            CollectionAssert.AreEqual(new[] { (await ctx.Clients.SingleAsync()).CompanyId }, cleared);
        }

        [TestMethod]
        public async Task SetClientLocationAsync_RefusesAnotherCompanysLocation()
        {
            var options = GetInMemoryOptions();
            (_, int otherCompanyLocationId, Guid clientId) = await SeedClientWithLocationsAsync(options);

            Result<bool> result = await GetService(options).SetClientLocationAsync(clientId, otherCompanyLocationId);

            Assert.IsFalse(result.IsSuccess);
            await using var ctx = new ApplicationDbContext(options);
            Assert.IsNull((await ctx.Clients.SingleAsync()).LocationId);
        }

        [TestMethod]
        public async Task UpdateClientAsync_LeavesTheLocationAlone()
        {
            var options = GetInMemoryOptions();
            (int ownLocationId, _, Guid clientId) = await SeedClientWithLocationsAsync(options);
            ClientService service = GetService(options);

            // A copy loaded before the location was set, as the hub holds on connect.
            Client stale = (await service.GetClientFromIdAsync(clientId)).Data!;
            await service.SetClientLocationAsync(clientId, ownLocationId);

            stale.Name = "Renamed";
            await service.UpdateClientAsync(stale);

            await using var ctx = new ApplicationDbContext(options);
            Client saved = await ctx.Clients.SingleAsync();
            Assert.AreEqual("Renamed", saved.Name);
            Assert.AreEqual(ownLocationId, saved.LocationId, "A stale copy must not wipe the location.");
        }

        [TestMethod]
        public async Task RecordDisconnectAsync_StampsOnlyTheDisconnectTime_WhileTheConnectionIsCurrent()
        {
            var options = GetInMemoryOptions();
            var lastUpdate = new DateTime(2026, 10, 16, 9, 0, 0, DateTimeKind.Utc);
            var client = new Client { Id = Guid.NewGuid(), Name = "Kiosk", MostRecentConnectionId = "connection-1", LastUpdateDate = lastUpdate };

            await using (var ctx = new ApplicationDbContext(options))
            {
                ctx.Clients.Add(client);
                await ctx.SaveChangesAsync();
            }

            var disconnectedAt = new DateTime(2026, 10, 16, 9, 5, 0, DateTimeKind.Utc);
            Result<bool> result = await GetService(options).RecordDisconnectAsync(client.Id, "connection-1", disconnectedAt);

            Assert.IsTrue(result.IsSuccess, result.Error);
            Assert.IsTrue(result.Data);

            await using (var ctx = new ApplicationDbContext(options))
            {
                Client saved = await ctx.Clients.SingleAsync(x => x.Id == client.Id);
                Assert.AreEqual(disconnectedAt, saved.LastDisconnectDate);
                Assert.AreEqual("connection-1", saved.MostRecentConnectionId);
                Assert.AreEqual(lastUpdate, saved.LastUpdateDate);
            }
        }

        [TestMethod]
        public async Task RecordDisconnectAsync_LeavesAReconnectedClientAlone()
        {
            // The old socket's disconnect fires after the kiosk has reconnected. Before, the hub
            // wrote back the whole row it had loaded, putting the dead connection ID back and
            // clearing the reconnect's LastUpdateDate, so a live kiosk looked disconnected.
            var options = GetInMemoryOptions();
            var reconnectedAt = new DateTime(2026, 10, 16, 9, 0, 1, DateTimeKind.Utc);
            var client = new Client { Id = Guid.NewGuid(), Name = "Kiosk", MostRecentConnectionId = "connection-2", LastUpdateDate = reconnectedAt };

            await using (var ctx = new ApplicationDbContext(options))
            {
                ctx.Clients.Add(client);
                await ctx.SaveChangesAsync();
            }

            Result<bool> result = await GetService(options).RecordDisconnectAsync(client.Id, "connection-1", reconnectedAt.AddSeconds(1));

            Assert.IsTrue(result.IsSuccess, result.Error);
            Assert.IsFalse(result.Data);

            await using (var ctx = new ApplicationDbContext(options))
            {
                Client saved = await ctx.Clients.SingleAsync(x => x.Id == client.Id);
                Assert.AreEqual("connection-2", saved.MostRecentConnectionId);
                Assert.AreEqual(reconnectedAt, saved.LastUpdateDate);
                Assert.IsNull(saved.LastDisconnectDate);
            }
        }

        [TestMethod]
        public async Task RecordDisconnectAsync_IsFalseForAnUnknownClient()
        {
            Result<bool> result = await GetService(GetInMemoryOptions()).RecordDisconnectAsync(Guid.NewGuid(), "connection-1", DateTime.UtcNow);

            Assert.IsTrue(result.IsSuccess, result.Error);
            Assert.IsFalse(result.Data);
        }

        [TestMethod]
        public async Task GetClientsWithCapabilitiesAsync_ShouldProjectTheUpdateSettingAndCompany()
        {
            var options = GetInMemoryOptions();

            await using (var ctx = new ApplicationDbContext(options))
            {
                ctx.Clients.Add(new Client
                {
                    Id = Guid.NewGuid(),
                    Name = "Kiosk 1",
                    CompanyId = 7,
                    UpdateRing = Lanyard.Shared.Enum.ClientUpdateRing.Pinned,
                    PinnedClientVersion = "1.0.40"
                });
                await ctx.SaveChangesAsync();
            }

            var result = await GetService(options).GetClientsWithCapabilitiesAsync();

            var client = result.Data!.Single();

            Assert.AreEqual(7, client.CompanyId);
            Assert.AreEqual(Lanyard.Shared.Enum.ClientUpdateRing.Pinned, client.UpdateRing, "The Clients page works out update targets from this list.");
            Assert.AreEqual("1.0.40", client.PinnedClientVersion);
        }

        [TestMethod]
        public async Task CreateAndUpdateClientAsync_ShouldTellTheClientsCompanysPages()
        {
            var options = GetInMemoryOptions();
            var fleetEvents = new KioskFleetEventBus();
            var published = new List<int>();
            fleetEvents.OnChanged += published.Add;

            var service = GetService(options, fleetEvents);
            var client = new Client { Id = Guid.NewGuid(), Name = "Kiosk 1", CompanyId = 3 };

            await service.CreateClientAsync(client);

            client.Name = "Renamed";
            await service.UpdateClientAsync(client);

            CollectionAssert.AreEqual(new[] { 3, 3 }, published);
        }

        [TestMethod]
        public async Task SetClientAvailableDmxDevicesAsync_ShouldTellTheClientsCompanysPages()
        {
            var options = GetInMemoryOptions();
            var clientId = Guid.NewGuid();

            await using (var ctx = new ApplicationDbContext(options))
            {
                ctx.Clients.Add(new Client { Id = clientId, Name = "Kiosk 1", CompanyId = 4 });
                await ctx.SaveChangesAsync();
            }

            var fleetEvents = new KioskFleetEventBus();
            var published = new List<int>();
            fleetEvents.OnChanged += published.Add;

            await GetService(options, fleetEvents).SetClientAvailableDmxDevicesAsync(clientId, ["Enttec USB Pro"]);

            CollectionAssert.AreEqual(new[] { 4 }, published, "DmxEnabled on the Clients page comes from these devices.");
        }

        [TestMethod]
        public async Task SetClientPartyRoomAsync_TidiesTheRoom_AndBlankClearsIt()
        {
            var options = GetInMemoryOptions();
            (_, _, Guid clientId) = await SeedClientWithLocationsAsync(options);
            ClientService service = GetService(options);

            Assert.IsTrue((await service.SetClientPartyRoomAsync(clientId, "  Room   2 ")).IsSuccess);
            await using (var ctx = new ApplicationDbContext(options))
            {
                Assert.AreEqual("Room 2", (await ctx.Clients.SingleAsync()).PartyRoom);
            }

            Assert.IsTrue((await service.SetClientPartyRoomAsync(clientId, "   ")).IsSuccess);
            await using (var ctx = new ApplicationDbContext(options))
            {
                Assert.IsNull((await ctx.Clients.SingleAsync()).PartyRoom);
            }

            Assert.IsFalse((await service.SetClientPartyRoomAsync(clientId, new string('x', 101))).IsSuccess);
        }

        // Changing what a screen plays removes its row and adds another. If the new one forgot, a
        // screen that hid everything before sign-in would start showing it to customers.
        [TestMethod]
        public async Task SignIn_StaysOnAScreenWhenItsShowIsChanged()
        {
            var options = GetInMemoryOptions();
            (_, _, Guid clientId) = await SeedClientWithLocationsAsync(options);
            ClientService service = GetService(options);
            ClientProjectionSettings Screen(int display) => new() { ClientId = clientId, ProjectionProgramId = Guid.NewGuid(), DisplayIndex = display, Width = 1920, Height = 1080 };

            Guid first = (await service.AddClientProjectionAsync(Screen(0))).Data;
            await service.AddClientProjectionAsync(Screen(1));
            Assert.IsTrue((await service.SetClientSignInAsync(clientId, new(true, true, false, 5, [new(0, KioskSignInMode.HideEverything)]))).IsSuccess);

            await service.DeleteClientProjectionSettingsAsync(first);

            // Saved again while the screen had nothing on it.
            Assert.IsTrue((await service.SetClientSignInAsync(clientId, new(true, true, false, 10, []))).IsSuccess);
            await service.AddClientProjectionAsync(Screen(0));

            await using var ctx = new ApplicationDbContext(options);
            List<ClientProjectionSettings> screens = await ctx.ClientProjectionSettings.Where(x => x.IsActive).OrderBy(x => x.DisplayIndex).ToListAsync();
            CollectionAssert.AreEqual(new[] { KioskSignInMode.HideEverything, KioskSignInMode.Off }, screens.Select(x => x.SignInMode).ToArray());
            Assert.AreEqual((true, 10), await ctx.Clients.Where(x => x.Id == clientId).Select(x => new ValueTuple<bool, int>(x.SignInEnabled, x.SignInIdleMinutes)).SingleAsync());
        }

        // It would open a window of its own over the screen, signing out whoever is using it.
        [TestMethod]
        public async Task TriggerShow_OnAScreenStaffSignInOn_IsRefused()
        {
            var options = GetInMemoryOptions();
            (_, _, Guid clientId) = await SeedClientWithLocationsAsync(options);
            ClientService service = GetService(options);

            await using (var ctx = new ApplicationDbContext(options))
            {
                (await ctx.Clients.SingleAsync()).MostRecentConnectionId = "connection-1";
                await ctx.SaveChangesAsync();
            }

            await service.AddClientProjectionAsync(new() { ClientId = clientId, ProjectionProgramId = Guid.NewGuid(), DisplayIndex = 0, Width = 1920, Height = 1080 });
            await service.SetClientSignInAsync(clientId, new(true, true, false, 2, [new(0, KioskSignInMode.HideEverything)]));

            StringAssert.Contains((await service.TriggerProjectionProgramOnClientAsync(clientId, Guid.NewGuid())).Error, "Staff sign in on that screen");
            Assert.AreNotEqual("Staff sign in on that screen, so a show can't be played on it.", (await service.TriggerProjectionProgramOnClientAsync(clientId, Guid.NewGuid(), 1)).Error);
        }

        // The kiosk has one screen, so a command for display 5 lands on the one staff sign in on.
        [TestMethod]
        [DataRow(0)]
        [DataRow(5)]
        public async Task PlayAndClose_OnAScreenStaffSignInOn_AreRefused_WhicheverNumberIsUsed(int display)
        {
            var options = GetInMemoryOptions();
            (_, _, Guid clientId) = await SeedClientWithLocationsAsync(options);
            ClientService service = GetService(options);
            Guid staffShow = Guid.NewGuid();

            await using (var ctx = new ApplicationDbContext(options))
            {
                (await ctx.Clients.SingleAsync()).MostRecentConnectionId = "connection-1";
                ctx.ClientAvailableScreens.Add(new() { Id = Guid.NewGuid(), ClientId = clientId, Name = "Screen 1", Index = 0, IsActive = true });
                await ctx.SaveChangesAsync();
            }

            await service.AddClientProjectionAsync(new() { ClientId = clientId, ProjectionProgramId = staffShow, DisplayIndex = 0, Width = 1920, Height = 1080 });
            await service.SetClientSignInAsync(clientId, new(true, true, false, 2, [new(0, KioskSignInMode.HideEverything)]));

            StringAssert.Contains((await service.TriggerProjectionProgramOnClientAsync(clientId, Guid.NewGuid(), display)).Error, "Staff sign in on that screen");
            StringAssert.Contains((await service.CloseTemporaryProjectionWindowOnClientAsync(clientId, display)).Error, "Staff sign in on that screen");
            Assert.AreNotEqual("Staff sign in on that screen, so it stays open.", (await service.CloseTemporaryWindowBehindSignInAsync(clientId, display)).Error);

            await service.SetClientSignInAsync(clientId, new(false, true, false, 2, []));
            Assert.AreNotEqual("Staff sign in on that screen, so it stays open.", (await service.CloseTemporaryProjectionWindowOnClientAsync(clientId, display)).Error);
        }

        [TestMethod]
        public async Task TriggerShow_ThatStaffSignInToSee_OnAnotherScreen_IsRefused()
        {
            var options = GetInMemoryOptions();
            (_, _, Guid clientId) = await SeedClientWithLocationsAsync(options);
            ClientService service = GetService(options);
            Guid staffShow = Guid.NewGuid();

            await using (var ctx = new ApplicationDbContext(options))
            {
                (await ctx.Clients.SingleAsync()).MostRecentConnectionId = "connection-1";
                await ctx.SaveChangesAsync();
            }

            await service.AddClientProjectionAsync(new() { ClientId = clientId, ProjectionProgramId = staffShow, DisplayIndex = 0, Width = 1920, Height = 1080 });
            await service.SetClientSignInAsync(clientId, new(true, true, false, 2, [new(0, KioskSignInMode.HideEverything)]));

            StringAssert.Contains((await service.TriggerProjectionProgramOnClientAsync(clientId, staffShow, 1)).Error, "can't be played on another one");
        }

        [TestMethod]
        [DataRow(true, KioskSignInMode.HideEverything, true)]
        [DataRow(true, KioskSignInMode.Off, false)]
        [DataRow(false, KioskSignInMode.HideEverything, false)]
        public void Convert_TellsTheKioskWhichWindowsToKeepOffline(bool enabled, KioskSignInMode mode, bool kept)
        {
            ClientProjectionSettings screen = new()
            {
                DisplayIndex = 0, Width = 1920, Height = 1080, SignInMode = mode,
                Client = new Client { Name = "Arena PC", SignInEnabled = enabled },
                ProjectionProgram = new ProjectionProgram { Name = "Show", IsActive = true }
            };

            Assert.AreEqual(kept, GetService(GetInMemoryOptions()).ConvertIntoClientProjectionSettingsDTO([screen]).Data!.Single().KeepWhenOffline);
        }

        [TestMethod]
        public async Task UpdateClientAsync_LeavesThePartyRoomAlone()
        {
            var options = GetInMemoryOptions();
            (_, _, Guid clientId) = await SeedClientWithLocationsAsync(options);
            ClientService service = GetService(options);

            // A copy loaded before the room was set, as the hub holds on connect.
            Client stale = (await service.GetClientFromIdAsync(clientId)).Data!;
            await service.SetClientPartyRoomAsync(clientId, "Room 2");

            stale.Name = "Renamed";
            await service.UpdateClientAsync(stale);

            await using var ctx = new ApplicationDbContext(options);
            Client saved = await ctx.Clients.SingleAsync();
            Assert.AreEqual("Renamed", saved.Name);
            Assert.AreEqual("Room 2", saved.PartyRoom);
        }
    }
}
