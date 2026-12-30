using Lanyard.App.Components.Manager;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Clients;
using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.Enum;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Lanyard.App.Components.Clients;

public sealed class KioskActions(
    IDialogService dialogs,
    IClientService clients,
    IDisplayIdentifyService displays,
    INotificationService notifications) : IKioskActions
{
    public async Task<bool> RestartAsync(ClientConnectedWithCapabilitiesDTO kiosk)
    {
        DialogResult result = await dialogs.ShowDialogAsync<RestartClientDialog>(options =>
        {
            options.Header.Title = $"Restart {kiosk.Name}";
            options.Width = "min(480px, 95vw)";
            options.Modal = true;
            options.Parameters.Add(nameof(RestartClientDialog.ClientName), kiosk.Name);
        });

        if (result.Cancelled || result.Value is not ClientRestartType restartType)
        {
            return false;
        }

        Result<bool> restartResult = await clients.RestartClientAsync(kiosk.Id, restartType);

        if (restartResult.IsSuccess)
        {
            notifications.ShowSuccess(restartType == ClientRestartType.Computer
                ? $"{kiosk.Name} accepted the restart, its PC will restart shortly."
                : $"{kiosk.Name} accepted the restart, it will reconnect in a few seconds.");
        }
        else
        {
            notifications.ShowError($"Couldn't restart {kiosk.Name}: {restartResult.Error}");
        }

        return true;
    }

    public async Task UpdateNowAsync(Guid clientId)
    {
        Result<bool> result = await clients.RequestUpdateCheckAsync(clientId);

        if (!result.IsSuccess)
        {
            notifications.ShowError(result.Error ?? "The update check failed.");
        }
        else if (result.Data)
        {
            notifications.ShowSuccess("The kiosk is downloading the update. It restarts by itself when it's done.");
        }
        else
        {
            notifications.ShowInfo("This kiosk is already on the version it should be on.");
        }
    }

    public Task OpenDiagnosticsAsync(ClientConnectedWithCapabilitiesDTO kiosk) =>
        dialogs.ShowDialogAsync<ClientDiagnosticsDialog>(options =>
        {
            options.Header.Title = $"Diagnostics for {kiosk.Name}";
            options.Width = "min(1100px, 95vw)";
            options.Modal = true;
            options.Parameters.Add(nameof(ClientDiagnosticsDialog.ClientId), kiosk.Id);
            options.Parameters.Add(nameof(ClientDiagnosticsDialog.ClientName), kiosk.Name);
        });

    public Task OpenScreensAsync(ClientConnectedWithCapabilitiesDTO kiosk) =>
        dialogs.ShowDialogAsync<ClientScreensDialog>(options =>
        {
            options.Header.Title = $"Screens on {kiosk.Name}";
            options.Width = "min(1100px, 95vw)";
            options.Modal = true;
            options.Parameters.Add(nameof(ClientScreensDialog.ClientId), kiosk.Id);
            options.Parameters.Add(nameof(ClientScreensDialog.ClientName), kiosk.Name);
        });

    public Task OpenCameraAsync(ClientConnectedWithCapabilitiesDTO kiosk) =>
        dialogs.ShowDialogAsync<ClientCameraDialog>(options =>
        {
            options.Header.Title = $"Live camera on {kiosk.Name}";
            options.Width = "min(900px, 95vw)";
            options.Modal = true;
            options.Parameters.Add(nameof(ClientCameraDialog.ClientId), kiosk.Id);
            options.Parameters.Add(nameof(ClientCameraDialog.ClientName), kiosk.Name);
        });

    public Task OpenSelfTestAsync(ClientConnectedWithCapabilitiesDTO kiosk) =>
        dialogs.ShowDialogAsync<ClientSelfTestDialog>(options =>
        {
            options.Header.Title = $"Test {kiosk.Name}";
            options.Width = "min(560px, 95vw)";
            options.Modal = true;
            options.Parameters.Add(nameof(ClientSelfTestDialog.ClientId), kiosk.Id);
            options.Parameters.Add(nameof(ClientSelfTestDialog.ClientVersion), kiosk.ReportedClientVersion);
        });

    public Task OpenPacketCaptureAsync(ClientConnectedWithCapabilitiesDTO kiosk) =>
        dialogs.ShowDialogAsync<ClientPacketCaptureDialog>(options =>
        {
            options.Header.Title = $"Record and replay games on {kiosk.Name}";
            options.Width = "min(760px, 95vw)";
            options.Modal = true;
            options.Parameters.Add(nameof(ClientPacketCaptureDialog.ClientId), kiosk.Id);
            options.Parameters.Add(nameof(ClientPacketCaptureDialog.ClientName), kiosk.Name);
            options.Parameters.Add(nameof(ClientPacketCaptureDialog.IsConnected), kiosk.IsCurrentlyConnected);
        });

    public async Task IdentifyDisplaysAsync(ClientConnectedWithCapabilitiesDTO kiosk)
    {
        Result<DisplayIdentifyView> result = await displays.IdentifyAsync(kiosk.Id);

        if (!result.IsSuccess || result.Data is not DisplayIdentifyView view)
        {
            notifications.ShowError(result.Error ?? "Couldn't identify the displays.");
            return;
        }

        string summary = IdentifyDisplaysButton.SummaryFor(view, kiosk.Name);

        if (view.AnyChanged)
        {
            notifications.ShowWarning($"{summary} Some screen numbers changed since this kiosk last reported its screens; open Settings, then Screens, to see which.");
        }
        else
        {
            notifications.ShowSuccess(summary);
        }
    }
}
