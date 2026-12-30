using Lanyard.Client.SelfTest;
using Lanyard.Client.SignalR;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace Lanyard.Client.Controllers;

public class KioskSelfTestController(KioskSelfTestRunner runner, ILogger<KioskSelfTestController> logger)
{
    private readonly KioskSelfTestRunner _runner = runner;
    private readonly ILogger<KioskSelfTestController> _logger = logger;

    // With the slowest check this still leaves the server, which waits 20 seconds, time to hear back.
    private static readonly TimeSpan _camerasTimeout = TimeSpan.FromSeconds(5);

    public void Register(HubConnection connection)
    {
        // A client result, like the other diagnostics: the server waits for the checklist, and a
        // kiosk too old to have this handler comes back to it as a HubException.
        connection.On<KioskSelfTestRequestDTO, KioskSelfTestResultDTO>(ClientHubMethods.RunSelfTest, async request =>
        {
            request ??= new KioskSelfTestRequestDTO();

            _logger.LogInformation("Running the hardware self-test {RunId} for the server: {Parts}", request.RunId, request.Parts);

            if (request.Parts.HasFlag(SelfTestParts.Camera))
            {
                try
                {
                    await SignalRClient.SendVideoDevicesAsync(connection).WaitAsync(_camerasTimeout);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Couldn't send the cameras for self-test {RunId}, so the server uses the ones from when this kiosk connected", request.RunId);
                }
            }

            KioskSelfTestResultDTO result = await _runner.RunAsync(request, ClientDiagnosticsController.GetClientVersion());

            _logger.LogInformation("Hardware self-test {RunId} finished in {Milliseconds} ms: {Passed} passed, {Problems} need attention",
                request.RunId,
                (int)(result.FinishedUtc - result.StartedUtc).TotalMilliseconds,
                result.Checks.Count(x => x.Outcome == SelfTestOutcome.Pass),
                result.Checks.Count(x => x.Outcome is SelfTestOutcome.Fail or SelfTestOutcome.Warn));

            return result;
        });
    }
}
