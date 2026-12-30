#nullable enable

using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services;

public class AutomationLogService(IDbContextFactory<ApplicationDbContext> factory) : IAutomationLogService
{
    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;

    public async Task<Result<IEnumerable<AutomationRuleExecution>>> GetRecentExecutionsAsync(int count)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();
            IEnumerable<AutomationRuleExecution> executions = await ctx.AutomationRuleExecutions
                .TagWith("Most recent automation rule executions with their action results, for the log")
                .TagWithCallSite()
                .Include(e => e.ActionExecutions)
                    .ThenInclude(ae => ae.AutomationRuleAction)
                .OrderByDescending(e => e.ExecutedAt)
                .Take(count)
                .AsNoTracking()
                .ToListAsync();
            return Result<IEnumerable<AutomationRuleExecution>>.Ok(executions);
        }
        catch (Exception ex)
        {
            return Result<IEnumerable<AutomationRuleExecution>>.Fail(ex.Message);
        }
    }

    public async Task<Result<AutomationRuleExecution?>> GetLatestExecutionForRuleAsync(Guid ruleId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();
            AutomationRuleExecution? execution = await ctx.AutomationRuleExecutions
                .TagWith("Latest real (non-skipped, non-test) execution of one rule, for the widget's last run")
                // A skip isn't a run, and nor is a manual test: the widget's "last run" should
                // show the last time the rule's trigger ran its actions and whether they worked.
                .Where(e => e.AutomationRuleId == ruleId && e.SkipReason == null && !e.IsTestRun)
                .OrderByDescending(e => e.ExecutedAt)
                .AsNoTracking()
                .TagWithCallSite()
                .FirstOrDefaultAsync();
            return Result<AutomationRuleExecution?>.Ok(execution);
        }
        catch (Exception ex)
        {
            return Result<AutomationRuleExecution?>.Fail(ex.Message);
        }
    }
}
