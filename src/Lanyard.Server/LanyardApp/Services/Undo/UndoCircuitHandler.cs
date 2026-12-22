using Microsoft.AspNetCore.Components.Server.Circuits;

namespace Lanyard.App.Services.Undo;

// Closing the tab doesn't cancel what was held back for Undo. The clock carries on while a circuit
// is only disconnected; this is for a circuit that ends inside the window, and runs while its
// services are still there to call.
public sealed class UndoCircuitHandler(IUndoService undo) : CircuitHandler
{
    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken) => undo.FlushAsync();
}
