#nullable enable

using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services;

public sealed class AutomationButtonService(
    IDbContextFactory<ApplicationDbContext> factory,
    IAutomationEngineService engine,
    DashboardPressCheck check,
    ILogger<AutomationButtonService> logger) : IAutomationButtonService
{
    public const string NotAllowed = "You don't have permission to run automation rules.";

    public async Task<Result<RuleButton>> GetAsync(Guid ruleId, int? companyId)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            RuleButton? rule = await ctx.AutomationRules
                .AsNoTracking()
                .TagWith("The rule a dashboard button runs, and whether it and the company's automation are on")
                .TagWithCallSite()
                .Where(r => r.Id == ruleId && r.IsActive && (companyId == null || r.CompanyId == companyId))
                .Select(r => new RuleButton(r.Name, r.IsEnabled,
                    ctx.AppSettings.Any(s => s.CompanyId == r.CompanyId && s.Key == AutomationEngineService.EnabledSettingKey && s.Value == "true")))
                .FirstOrDefaultAsync();

            return Result<RuleButton>.Ok(rule ?? new RuleButton(null, false, false));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error loading rule {RuleId} for a dashboard button", ruleId);
            return Result<RuleButton>.Fail("Couldn't load the rule.");
        }
    }

    public bool IsRunning(Guid ruleId) => engine.IsButtonRunInProgress(ruleId);

    public IDisposable Watch(Guid ruleId, Action changed)
    {
        void RunChanged(Guid id)
        {
            if (id == ruleId)
            {
                changed();
            }
        }

        void EnabledChanged(Guid id, bool isEnabled) => RunChanged(id);

        engine.OnButtonRunChanged += RunChanged;
        engine.OnRuleEnabledChanged += EnabledChanged;

        return new Watching(() =>
        {
            engine.OnButtonRunChanged -= RunChanged;
            engine.OnRuleEnabledChanged -= EnabledChanged;
        });
    }

    public async Task<bool> CanPressAsync(DashboardWidget widget, WidgetPress press) => await check.WhyNotAsync(widget, press, NotAllowed) is null;

    public async Task<Result<AutomationButtonRunResult>> PressAsync(WidgetPress press)
    {
        try
        {
            Result<PressedWidget> pressed;

            // Not held while the rule runs.
            await using (ApplicationDbContext ctx = await factory.CreateDbContextAsync())
            {
                pressed = await check.CheckAsync(ctx, press, NotAllowed, w => w is ButtonWidget { ActionType: ButtonActionType.RunAutomationRule });
            }

            if (pressed.Data is not { Widget: ButtonWidget button, CompanyId: int companyId })
            {
                return Result<AutomationButtonRunResult>.Fail(pressed.Error ?? DashboardPressCheck.WidgetGone);
            }

            if (button.AutomationRuleId is not Guid ruleId)
            {
                return Result<AutomationButtonRunResult>.Fail("This button has no rule chosen.");
            }

            // There's always somebody, as a rule can't be run by nobody.
            if (await check.WhoAsync(press) is not string who)
            {
                return Result<AutomationButtonRunResult>.Fail(DashboardPressCheck.SignInAgain);
            }

            return await engine.RunFromButtonAsync(new AutomationButtonRunRequest(ruleId, companyId, $"Button pressed by {who}", press.IsTap));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error running a rule from widget {WidgetId}", press.WidgetId);
            return Result<AutomationButtonRunResult>.Fail("That didn't work. Try again.");
        }
    }

    private sealed class Watching(Action stop) : IDisposable
    {
        private Action? _stop = stop;

        public void Dispose() => Interlocked.Exchange(ref _stop, null)?.Invoke();
    }
}
