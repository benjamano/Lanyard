using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services;

public interface IDashboardPressCheck
{
    /// <param name="notAllowed">What to say to somebody signed in without a role for it.</param>
    /// <param name="isFor">Whether the widget is still one that does what was asked.</param>
    /// <param name="actsOn">The kiosk it acts on, if it acts on one, which has to be the company's too.</param>
    Task<Result<PressedWidget>> CheckAsync(
        ApplicationDbContext ctx, WidgetPress press, string notAllowed, Func<DashboardWidget, bool> isFor, Func<DashboardWidget, Guid?>? actsOn = null);

    /// <summary>
    /// Null when they may: staff signed in on the kiosk, somebody signed in to Lanyard with a role for it, or
    /// a kiosk's own screen with nobody signed in, if the widget is set to work there.
    /// </summary>
    Task<string?> WhyNotAsync(DashboardWidget widget, WidgetPress press, string notAllowed);

    /// <summary>The name of whoever is signed in, for a log staff read. Null when nobody is.</summary>
    Task<string?> WhoAsync(WidgetPress press);
}
