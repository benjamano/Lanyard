using System.Text;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.LaserGame.Capture;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Clients;

[TestClass]
public class PacketRecordingUploadServiceTests
{
    private const int CompanyId = 7;

    private static readonly string GoodRecording =
        """{"format":"lanyard-laser-capture","version":1,"recordedAtUtc":"2026-11-28T15:04:00Z","clientVersion":"1.0.50","note":"Saturday 3pm"}""" + "\n"
        + """{"t":0,"s":"192.168.0.10","d":"192.168.0.255","p":"342c403031352c30"}""" + "\n"
        + """{"t":900000,"p":"342c403031342c30"}""" + "\n"
        + """{"end":true,"packets":2,"dropped":3,"durationMs":900000,"games":1}""" + "\n";

    private sealed record Harness(PacketRecordingUploadService Service, Mock<IFileService> Files, PacketCaptureStore Store, DbContextOptions<ApplicationDbContext> Options, Guid ClientId);

    private static async Task<Harness> BuildAsync(bool folderExists = false)
    {
        DbContextOptions<ApplicationDbContext> options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        Guid clientId = Guid.NewGuid();
        Guid folderId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Clients.Add(new Client { Id = clientId, CompanyId = CompanyId, Name = "Arena / PC #1" });

            if (folderExists)
            {
                ctx.Folders.Add(new Folder { Id = folderId, CompanyId = CompanyId, Name = "Packet captures", IsActive = true, CreatedBy = "Lanyard" });
            }

            await ctx.SaveChangesAsync();
        }

        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(options));

        Mock<IFileService> files = new();
        files.Setup(f => f.CreateFolderAsync(PacketRecordingUploadService.FolderName, null, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<Folder>.Ok(new Folder { Id = folderId, Name = PacketRecordingUploadService.FolderName }));
        files.Setup(f => f.UploadFileAsync(It.IsAny<IFormFile>(), It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<FileUploadOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IFormFile file, Guid? folder, string by, FileUploadOptions _, CancellationToken _) =>
                Result<FileMetadata>.Ok(new FileMetadata { Id = Guid.NewGuid(), FileName = file.FileName, FolderId = folder, UploadedBy = by, FilePath = "x", ContentType = "application/x-ndjson" }));

        PacketCaptureStore store = new(TimeProvider.System);

        return new Harness(new PacketRecordingUploadService(files.Object, store, factory.Object, NullLogger<PacketRecordingUploadService>.Instance), files, store, options, clientId);
    }

    private static FormFile File(string content, string name = "20261128-150400-abcd1234.lanyardcap")
    {
        byte[] bytes = Encoding.UTF8.GetBytes(content);

        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, PacketCaptureRoutes.FileField, name)
        {
            Headers = new HeaderDictionary(),
        };
    }

    [TestMethod]
    public async Task Validate_AcceptsARecording()
    {
        Harness h = await BuildAsync();

        Result<LaserCapture> result = await h.Service.ValidateAsync(File(GoodRecording), CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.HasCount(2, result.Data!.Packets);
    }

    [TestMethod]
    public async Task Validate_RejectsFilesThatArentRecordings()
    {
        Harness h = await BuildAsync();

        Assert.IsFalse((await h.Service.ValidateAsync(File(""), CancellationToken.None)).IsSuccess);
        Assert.IsFalse((await h.Service.ValidateAsync(File(GoodRecording, "notes.txt"), CancellationToken.None)).IsSuccess);
        Assert.IsFalse((await h.Service.ValidateAsync(File("{\"format\":\"something-else\",\"version\":1}\n"), CancellationToken.None)).IsSuccess);
        Assert.IsFalse((await h.Service.ValidateAsync(File(GoodRecording.Split('\n')[0] + "\n"), CancellationToken.None)).IsSuccess, "No packets.");
    }

    [TestMethod]
    public async Task Save_StoresTheFileInThePacketCapturesFolder_AndListsTheRecording()
    {
        Harness h = await BuildAsync();
        h.Store.RememberRecordingRequester(h.ClientId, "admin-1", new DateTime(2026, 11, 28, 15, 3, 0, DateTimeKind.Utc));

        FormFile file = File(GoodRecording);
        LaserCapture capture = (await h.Service.ValidateAsync(file, CancellationToken.None)).Data!;

        Result<PacketRecording> result = await h.Service.SaveAsync(h.ClientId, file, capture, CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.Error);

        h.Files.Verify(f => f.CreateFolderAsync("Packet captures", null, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        h.Files.Verify(f => f.UploadFileAsync(It.Is<IFormFile>(x => x.FileName == "Laser game 2026-11-28 15-04 Arena PC 1.lanyardcap"), It.IsAny<Guid?>(), "admin-1", It.IsAny<FileUploadOptions>(), It.IsAny<CancellationToken>()), Times.Once);

        await using ApplicationDbContext ctx = new(h.Options);
        PacketRecording saved = await ctx.PacketRecordings.SingleAsync();

        Assert.AreEqual(h.ClientId, saved.ClientId);
        Assert.AreEqual(2, saved.PacketCount);
        Assert.AreEqual(3, saved.DroppedCount);
        Assert.AreEqual(1, saved.GameCount);
        Assert.AreEqual(900000, saved.DurationMs);
        Assert.IsTrue(saved.IsComplete);
        Assert.AreEqual("Saturday 3pm", saved.Note);
        Assert.AreEqual("1.0.50", saved.ClientVersion);
        Assert.AreEqual("admin-1", saved.RecordedByUserId);
        Assert.AreEqual(new DateTime(2026, 11, 28, 15, 4, 0, DateTimeKind.Utc), DateTime.SpecifyKind(saved.RecordedAtUtc, DateTimeKind.Utc));
    }

    [TestMethod]
    public async Task Save_TheSameRecordingTwice_KeepsOneCopy()
    {
        Harness h = await BuildAsync();
        FormFile first = File(GoodRecording);
        FormFile again = File(GoodRecording);

        Result<PacketRecording> one = await h.Service.SaveAsync(h.ClientId, first, (await h.Service.ValidateAsync(first, CancellationToken.None)).Data!, CancellationToken.None);
        Result<PacketRecording> two = await h.Service.SaveAsync(h.ClientId, again, (await h.Service.ValidateAsync(again, CancellationToken.None)).Data!, CancellationToken.None);

        Assert.AreEqual(one.Data!.Id, two.Data!.Id);
        h.Files.Verify(f => f.UploadFileAsync(It.IsAny<IFormFile>(), It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<FileUploadOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task Save_AnOlderRecording_IsntCreditedToWhoeverPressedRecordSince()
    {
        Harness h = await BuildAsync();
        h.Store.RememberRecordingRequester(h.ClientId, "admin-2", new DateTime(2026, 11, 28, 18, 0, 0, DateTimeKind.Utc));
        FormFile file = File(GoodRecording);

        await h.Service.SaveAsync(h.ClientId, file, (await h.Service.ValidateAsync(file, CancellationToken.None)).Data!, CancellationToken.None);

        await using ApplicationDbContext ctx = new(h.Options);
        Assert.IsNull((await ctx.PacketRecordings.SingleAsync()).RecordedByUserId);
        Assert.AreEqual("admin-2", h.Store.FindRecordingRequester(h.ClientId, new DateTime(2026, 11, 28, 18, 0, 5, DateTimeKind.Utc)), "Still waiting for its own recording.");
    }

    [TestMethod]
    public async Task Save_TellsOpenListsARecordingArrived()
    {
        Harness h = await BuildAsync();
        List<Guid> saved = [];
        h.Store.RecordingSaved += saved.Add;
        FormFile file = File(GoodRecording);

        await h.Service.SaveAsync(h.ClientId, file, (await h.Service.ValidateAsync(file, CancellationToken.None)).Data!, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { h.ClientId }, saved);
    }

    [TestMethod]
    public void ClearState_ForgetsAKioskThatWentAway()
    {
        PacketCaptureStore store = new(TimeProvider.System);
        Guid kiosk = Guid.NewGuid();
        int changes = 0;
        store.StateChanged += _ => changes++;

        store.SaveState(kiosk, new Lanyard.Shared.DTO.PacketCaptureStateDTO { Mode = Lanyard.Shared.DTO.PacketCaptureMode.Recording });
        store.ClearState(kiosk);

        Assert.IsNull(store.GetState(kiosk));
        Assert.AreEqual(2, changes);
    }

    [TestMethod]
    public async Task Save_UsesTheExistingFolder()
    {
        Harness h = await BuildAsync(folderExists: true);
        FormFile file = File(GoodRecording);

        await h.Service.SaveAsync(h.ClientId, file, (await h.Service.ValidateAsync(file, CancellationToken.None)).Data!, CancellationToken.None);

        h.Files.Verify(f => f.CreateFolderAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public async Task Save_WithoutAKnownRequester_CreditsTheKiosk()
    {
        Harness h = await BuildAsync();
        FormFile file = File(GoodRecording);

        await h.Service.SaveAsync(h.ClientId, file, (await h.Service.ValidateAsync(file, CancellationToken.None)).Data!, CancellationToken.None);

        h.Files.Verify(f => f.UploadFileAsync(It.IsAny<IFormFile>(), It.IsAny<Guid?>(), "Kiosk: Arena / PC #1", It.IsAny<FileUploadOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task Save_ACutOffRecording_IsMarkedIncomplete()
    {
        Harness h = await BuildAsync();
        FormFile file = File(string.Join('\n', GoodRecording.Split('\n').Take(3)) + "\n");

        await h.Service.SaveAsync(h.ClientId, file, (await h.Service.ValidateAsync(file, CancellationToken.None)).Data!, CancellationToken.None);

        await using ApplicationDbContext ctx = new(h.Options);
        Assert.IsFalse((await ctx.PacketRecordings.SingleAsync()).IsComplete);
    }

    [TestMethod]
    public void BuildFileName_UsesVenueTime_AndOnlySafeCharacters()
    {
        // 28 July is in British Summer Time, an hour ahead of UTC.
        Assert.AreEqual("Laser game 2026-07-28 16-04 Arena PC.lanyardcap", PacketRecordingUploadService.BuildFileName("Arena PC", new DateTime(2026, 7, 28, 15, 4, 0, DateTimeKind.Utc)));
        Assert.AreEqual("Laser game 2026-11-28 15-04.lanyardcap", PacketRecordingUploadService.BuildFileName("../..", new DateTime(2026, 11, 28, 15, 4, 0, DateTimeKind.Utc)));
    }
}
