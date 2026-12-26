using System.Collections.Concurrent;
using Lanyard.Application.Services.Speech;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Models;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Agents;
using Lanyard.Mcp;
using Lanyard.Shared.AudioClips;
using Lanyard.Shared.DTO;
using Lanyard.Tests.Services.Speech;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

// What the sound tools' tests share: a voice that needs no model files, and a pretend kiosk on a
// real SignalR connection that remembers what it was told to do.
public abstract class AgentSoundTestBase : AgentMcpTestBase
{
    protected sealed class TestKiosk(Guid id, HubConnection connection) : IAsyncDisposable
    {
        public Guid Id => id;

        public ConcurrentQueue<string> Told { get; } = new();

        public HubConnection Connection => connection;

        public async Task WasToldAsync(string command)
        {
            for (int attempt = 0; attempt < 50; attempt++)
            {
                if (Told.Contains(command))
                {
                    return;
                }

                await Task.Delay(100);
            }

            Assert.Fail($"The kiosk was never told {command}. It was told: {string.Join(", ", Told)}");
        }

        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }

    private sealed class SpeakingFactory : CustomWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISpeechEngine>();
                services.AddSingleton<ISpeechEngine>(new FakeSpeechEngine());
            });
        }
    }

    protected override CustomWebApplicationFactory CreateFactory()
    {
        LiveAnnouncementService.ResetRateLimitForTests();

        return new SpeakingFactory();
    }

    protected async Task<McpClient> ConnectAsAsync(string userName, params string[] roles)
    {
        string userId = await AddUserAsync(userName, [.. roles, .. roles.Contains("Admin") ? Array.Empty<string>() : [AgentAccess.CanUseAiAgents]]);

        return await ConnectAsync((await MakeKeyAsync(userId)).Token);
    }

    protected async Task<TestKiosk> AddOnlineKioskAsync(int locationId = Ipswich)
    {
        Guid id = Guid.NewGuid();
        string token = await KioskTestSupport.RegisterKioskWithCredentialAsync(_factory, id);
        HubConnection connection = KioskTestSupport.CreateCredentialConnection(_factory, token);
        TestKiosk kiosk = new(id, connection);

        connection.On<Guid, Guid>("Load", (song, playlist) => kiosk.Told.Enqueue($"Load {song} {playlist}"));
        connection.On<Dictionary<Guid, Guid>>("LoadPlaylist", songs => kiosk.Told.Enqueue($"LoadPlaylist of {songs.Count} from {songs.Values.FirstOrDefault()}"));
        connection.On("Play", () => kiosk.Told.Enqueue("Play"));
        connection.On("Pause", () => kiosk.Told.Enqueue("Pause"));
        connection.On<int>("SetVolume", volume => kiosk.Told.Enqueue($"SetVolume {volume}"));

        await connection.StartAsync();
        Assert.IsNotNull(await KioskTestSupport.WaitForClientAsync(_factory, id, x => !string.IsNullOrEmpty(x.MostRecentConnectionId)));

        // The hub saves the connection a moment before it tells the player the kiosk is there.
        IMusicPlayerService player = _factory.Services.GetRequiredService<IMusicPlayerService>();

        for (int attempt = 0; attempt < 50 && !player.GetSnapshot(id).IsConnected; attempt++)
        {
            await Task.Delay(100);
        }

        Assert.IsTrue(player.GetSnapshot(id).IsConnected, "The kiosk never came online.");

        await WithDbAsync(async (ctx, _) =>
        {
            Client client = await ctx.Clients.SingleAsync(x => x.Id == id);
            client.LocationId = locationId;
            client.ReportedClientVersion = SpeechAnnouncementRules.MinimumLiveClientVersion;
            await ctx.SaveChangesAsync();
        });

        return kiosk;
    }

    protected async Task<Guid> AddOtherCompanyKioskAsync()
    {
        Guid id = Guid.NewGuid();
        await KioskTestSupport.RegisterKioskAsync(_factory, id, await KioskTestSupport.AddCompanyAsync(_factory, $"Other {id:N}"), "Their kiosk");

        return id;
    }

    protected async Task<Guid> AddSongAsync(string name, int companyId = ApplicationDbContext.SeedPlay2DayCompanyId, bool active = true)
    {
        Guid id = Guid.NewGuid();
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.Songs.Add(new Song { Id = id, CompanyId = companyId, Name = name, AlbumName = "Album", FilePath = $"{id}.mp3", DurationSeconds = 180, CreateDate = DateTime.UtcNow, IsActive = active, IsDownloaded = true });
            await ctx.SaveChangesAsync();
        });

        return id;
    }

    protected async Task<Guid> AddPlaylistAsync(string name, Guid[] songs, int companyId = ApplicationDbContext.SeedPlay2DayCompanyId)
    {
        Guid id = Guid.NewGuid();
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.Playlists.Add(new Playlist
            {
                Id = id, CompanyId = companyId, Name = name, CreateDate = DateTime.UtcNow,
                Members = [.. songs.Select((x, i) => new PlaylistSongMember { SongId = x, PlaylistId = id, Position = i, CreateDate = DateTime.UtcNow })]
            });
            await ctx.SaveChangesAsync();
        });

        return id;
    }

    // Half a second of silence as a WAV file.
    protected static byte[] SilentWav()
    {
        const int rate = 8000;
        const int bytes = rate;
        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + bytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(bytes);
        writer.Write(new byte[bytes]);

        return stream.ToArray();
    }
}
