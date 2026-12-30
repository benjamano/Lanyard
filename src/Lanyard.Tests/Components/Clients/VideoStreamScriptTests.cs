using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components.Clients;

// Runs video-stream.js and liveCapture.js themselves in Node, with a pretend connection in place of the browser's.
[TestClass]
public class VideoStreamScriptTests
{
    // Addresses the camera can be reached at arrive while its offer is still being taken in. Losing
    // one can mean no picture.
    private const string AddressesDuringTheOffer = """
        import { videoViewer } from './video-stream.js';

        const added = [];
        let takeOffer;
        globalThis.RTCPeerConnection = class {
            addEventListener() { }
            setRemoteDescription() { return new Promise(done => takeOffer = done); }
            async addIceCandidate(candidate) { added.push(candidate.candidate); }
            async createAnswer() { return { sdp: 'answer' }; }
            async setLocalDescription() { }
        };
        const page = { invokeMethodAsync: async () => { } };
        const arrives = name => videoViewer.addIceCandidate('session', JSON.stringify({ candidate: name }));

        await arrives('before');
        const answer = videoViewer.receiveOffer('video', 'session', 'offer', false, page, '[]');
        await arrives('during');
        await arrives('during too');
        takeOffer();
        await answer;
        await arrives('after');

        console.log(added.join(', '));
        """;

    [TestMethod]
    public async Task Viewer_AddsEveryAddressThatArrivesAroundTheOffer()
    {
        Assert.AreEqual("before, during, during too, after", await RunAsync(AddressesDuringTheOffer));
    }

    // The first camera's offer fails, a second one goes live on the same video, and only then is the
    // first one tidied up. Last, the second is stopped too.
    private const string StoppingAFailedCamera = """
        import { videoViewer } from './video-stream.js';

        const video = { srcObject: null, play: async () => { } };
        globalThis.document = { getElementById: () => video };
        globalThis.RTCPeerConnection = class {
            addEventListener() { }
            async setRemoteDescription({ sdp }) {
                if (sdp === 'broken') throw new Error('broken offer');
                await this.ontrack({ streams: [sdp] });
            }
            async createAnswer() { return { sdp: 'answer' }; }
            async setLocalDescription() { }
            close() { }
        };
        const page = { invokeMethodAsync: async () => { } };

        await videoViewer.receiveOffer('video', 'first', 'broken', false, page, '[]').catch(() => { });
        await videoViewer.receiveOffer('video', 'second', 'second picture', false, page, '[]');
        videoViewer.stop('first', 'video');
        const afterFirst = video.srcObject;
        videoViewer.stop('second', 'video');

        console.log(`${afterFirst}, then ${video.srcObject}`);
        """;

    [TestMethod]
    public async Task Stop_CameraThatNeverHadAPicture_LeavesTheNewerOneShowing()
    {
        Assert.AreEqual("second picture, then null", await RunAsync(StoppingAFailedCamera));
    }

    // The network lets nothing through at first, then it does. Last, news of a camera already stopped.
    private const string Connecting = """
        import { videoViewer } from './video-stream.js';

        const said = [];
        const connections = [];
        globalThis.document = { getElementById: () => null };
        globalThis.RTCPeerConnection = class {
            constructor() { connections.push(this); }
            addEventListener() { }
            async setRemoteDescription() { }
            async createAnswer() { return { sdp: 'answer' }; }
            async setLocalDescription() { }
            close() { }
        };
        const page = { invokeMethodAsync: async (name, id) => { said.push(`${name} ${id}`); } };
        const becomes = (index, state) => { connections[index].connectionState = state; connections[index].onconnectionstatechange(); };

        await videoViewer.receiveOffer('video', 'blocked', 'offer', false, page, '[]');
        becomes(0, 'connecting');
        becomes(0, 'failed');
        await videoViewer.receiveOffer('video', 'open', 'offer', false, page, '[]');
        becomes(1, 'connected');
        await videoViewer.receiveOffer('video', 'stopped', 'offer', false, page, '[]');
        videoViewer.stop('stopped', 'video');
        becomes(2, 'connected');

        console.log(said.join(', '));
        """;

    [TestMethod]
    public async Task Viewer_SaysItsConnectedOnlyOnceItIs()
    {
        Assert.AreEqual("OnViewerConnectionLost blocked, OnViewerConnected open", await RunAsync(Connecting));
    }

    // With no address to try, a browser never says the connection failed.
    private const string NothingToTry = """
        import { videoViewer } from './video-stream.js';

        const said = [];
        const connections = [];
        globalThis.RTCPeerConnection = class {
            constructor() { connections.push(this); }
            addEventListener() { }
            async setRemoteDescription() { }
            async createAnswer() { return { sdp: 'answer' }; }
            async setLocalDescription() { }
        };
        const page = { invokeMethodAsync: async (name, id) => { said.push(`${name} ${id}`); } };

        await videoViewer.receiveOffer('video', 'open', 'offer', false, page, '[]');
        connections[0].connectionState = 'connected';
        connections[0].onconnectionstatechange();
        await videoViewer.receiveOffer('video', 'blocked', 'offer', false, page, '[]');
        endLongWaits();

        console.log(said.join(', '));
        """;

    [TestMethod]
    public async Task Viewer_GivesUpOnAConnectionThatNeverGetsThrough()
    {
        Assert.AreEqual("OnViewerConnected open, OnViewerConnectionLost blocked", await RunAsync(NothingToTry));
    }

    // Seconds, which a test hasn't got: they end when it says so.
    private const string HeldWaits = """
        const wait = globalThis.setTimeout, stopWaiting = globalThis.clearTimeout, longWaits = new Map();
        globalThis.setTimeout = (run, ms) => {
            if (ms < 1000) return wait(run, ms);
            const id = {};
            longWaits.set(id, run);
            return id;
        };
        globalThis.clearTimeout = id => longWaits.delete(id) || stopWaiting(id);
        globalThis.endLongWaits = () => longWaits.forEach(run => run());
        """;

    // The page opens a camera itself, which takes a while, and is given another one meanwhile.
    private const string ReplacedWhileOpening = """
        import { startLiveCapture, stopLiveCapture } from './js/liveCapture.js';

        const stopped = [];
        const opening = {};
        const open = id => new Promise(done => opening[id] = () => done({
            name: id,
            getVideoTracks: () => [],
            getTracks: () => [{ stop: () => stopped.push(id) }]
        }));
        Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { mediaDevices: {
            enumerateDevices: async () => ['first', 'second'].map(id => ({ kind: 'videoinput', label: id, deviceId: id })),
            getUserMedia: request => open(request.video.deviceId.exact)
        } } });
        const video = { srcObject: null, play: async () => { } };
        globalThis.document = { getElementById: () => video };
        globalThis.window = { screen: {} };
        const asked = async id => { while (!opening[id]) await new Promise(done => setTimeout(done, 1)); };

        const first = startLiveCapture('video', 'first', false);
        await asked('first');
        const second = startLiveCapture('video', 'second', false);
        await asked('second');
        opening.second();
        await second;
        opening.first();
        await first;
        const showing = video.srcObject?.name;

        delete opening.first;
        const third = startLiveCapture('video', 'first', false);
        await asked('first');
        stopLiveCapture('video');
        opening.first();
        await third;

        console.log(`${showing}, then ${video.srcObject}; stopped ${stopped.join(', ')}`);
        """;

    [TestMethod]
    public async Task StartLiveCapture_ReplacedWhileOpening_LeavesTheNewerOneShowing()
    {
        Assert.AreEqual("second, then null; stopped first, second, first", await RunAsync(ReplacedWhileOpening));
    }

    // Two screens ask for the camera while it's still opening. A camera is often refused a second time, and
    // one opened twice stays on after everybody has gone.
    private const string TwoViewersAtOnce = """
        import { videoPublisher } from './video-stream.js';

        let opened = 0;
        const stopped = [], said = [], opening = [];
        const track = id => ({ kind: 'video', label: 'Webcam', stop: () => stopped.push(id) });
        Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { mediaDevices: {
            enumerateDevices: async () => [{ kind: 'videoinput', label: 'Webcam', deviceId: 'cam' }],
            getUserMedia: () => new Promise((open, refuse) => {
                const tracks = [track(++opened)];
                opening.push({ open: () => open({ getVideoTracks: () => tracks, getTracks: () => tracks }), refuse: () => refuse(new Error('No camera')) });
            })
        } } });
        globalThis.RTCPeerConnection = class {
            addEventListener() { }
            addTransceiver() { return { sender: { getParameters: () => ({}), setParameters: async () => { } } }; }
            async createOffer() { return { sdp: 'offer' }; }
            async setLocalDescription() { }
            close() { }
        };
        const start = id => videoPublisher.startSession(id, 'Webcam', false, 1280, 720, '[]');
        const settle = () => new Promise(done => setTimeout(done, 20));
        const finish = async how => { await settle(); opening.splice(0).forEach(x => x[how]()); };
        videoPublisher.init({ invokeMethodAsync: async (name, id) => { if (name !== 'OnIceDiagnostic') said.push(`${name} ${id}`); } });

        const both = [start('a'), start('b')];
        await finish('open');
        await Promise.all(both);
        const openedForBoth = opened;
        videoPublisher.endSession('a');
        const stoppedAfterOne = stopped.length;
        videoPublisher.endSession('b');
        const leftOn = opened - stopped.length;

        SECOND_PART
        console.log(`opened ${openedForBoth}, stopped ${stoppedAfterOne} after one left, ${leftOn} left on; ${said.join(', ')}`);
        """;

    [TestMethod]
    public async Task Publisher_TwoViewersAtOnce_OpenTheCameraOnce_AndLetGoOfIt()
    {
        Assert.AreEqual("opened 1, stopped 0 after one left, 0 left on; OnPublisherOffer a, OnPublisherOffer b", await RunAsync(TwoViewersAtOnce.Replace("SECOND_PART", "")));
    }

    // Then the camera is refused to two at once, and works for the next one.
    private const string ThenRefused = """
        said.length = 0;
        const refused = [start('c'), start('d')];
        await finish('refuse');
        while (said.length < 2) await finish('refuse');
        await Promise.all(refused);
        const next = start('e');
        await finish('open');
        await next;
        """;

    [TestMethod]
    public async Task Publisher_CameraRefused_TellsEveryViewer_AndTheNextOneCanTryAgain()
    {
        StringAssert.EndsWith(await RunAsync(TwoViewersAtOnce.Replace("SECOND_PART", ThenRefused)), "OnPublisherSessionError c, OnPublisherSessionError d, OnPublisherOffer e");
    }

    // One of two viewers gives up while the camera is opening, then the only one does.
    private const string LeftWhileOpening = """
        said.length = 0;
        const two = [start('c'), start('d')];
        await settle();
        videoPublisher.endSession('c');
        await finish('open');
        await Promise.all(two);
        const onForTheOther = opened - stopped.length;
        videoPublisher.endSession('d');
        const alone = start('e');
        await settle();
        videoPublisher.endSession('e');
        await finish('open');
        await alone;
        said.push(`${onForTheOther} on for the other, ${opened - stopped.length} at the end`);
        """;

    [TestMethod]
    public async Task Publisher_ViewerLeavesWhileTheCameraOpens_LetsGoOfIt()
    {
        StringAssert.EndsWith(await RunAsync(TwoViewersAtOnce.Replace("SECOND_PART", LeftWhileOpening)), "; OnPublisherOffer d, 1 on for the other, 0 at the end");
    }

    private static async Task<string> RunAsync(string script)
    {
        string folder = Directory.CreateTempSubdirectory("video-stream").FullName;

        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "js"));
            File.Copy(Path.Combine(WebRoot(), "video-stream.js"), Path.Combine(folder, "video-stream.js"));
            File.Copy(Path.Combine(WebRoot(), "js", "liveCapture.js"), Path.Combine(folder, "js", "liveCapture.js"));
            await File.WriteAllTextAsync(Path.Combine(folder, "package.json"), """{ "type": "module" }""");
            await File.WriteAllTextAsync(Path.Combine(folder, "test.js"), script);
            await File.WriteAllTextAsync(Path.Combine(folder, "waits.js"), HeldWaits);

            using Process node = StartNode(folder);
            Task<string> output = node.StandardOutput.ReadToEndAsync();
            Task<string> errors = node.StandardError.ReadToEndAsync();

            try
            {
                await node.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException)
            {
                node.Kill(entireProcessTree: true);
                await node.WaitForExitAsync();
                throw;
            }

            Assert.AreEqual(0, node.ExitCode, await errors);
            return (await output).Trim();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static Process StartNode(string folder)
    {
        try
        {
            return Process.Start(new ProcessStartInfo("node", "--import ./waits.js test.js")
            {
                WorkingDirectory = folder,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
        }
        // CI's machines all have Node, so there it's a failure rather than a skip.
        catch (System.ComponentModel.Win32Exception) when (Environment.GetEnvironmentVariable("CI") is null)
        {
            Assert.Inconclusive("Node isn't installed on this PC.");
            throw;
        }
    }

    private static string WebRoot([CallerFilePath] string thisFile = "") =>
        Path.Combine(Path.GetDirectoryName(thisFile)!, "../../../Lanyard.Server/LanyardApp/wwwroot");
}
