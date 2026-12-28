---
name: automation-engine
description: How AutomationEngineService actually works — why adding a new automation action type requires touching 3 separate places with no compile-time enforcement (and fails silently, not loudly, if you miss one), plus the per-company on/off switch and the rule cache, how only-if conditions are evaluated (venue time, fail closed, tenancy, skip logging) and how rule saves sync child rows. Use whenever adding a new automation action type or condition type, debugging a rule that silently doesn't fire or shows as Skipped, or touching AutomationEngineService/IActionExecutor/AutomationActionTypes/AutomationRuleService.
---

# Automation engine

`AutomationEngineService` is registered `AddSingleton` in `Program.cs`, same pattern (and same reasoning — see the `dmx-scene-engine` skill for why singleton services here must use `IDbContextFactory` rather than an injected `DbContext`) as the DMX scene engine.

## Adding a new automation action type — 3 touchpoints, silent failure if you miss one

1. Add a new constant in `AutomationActionTypes.cs`.
2. Add a new `IActionExecutor` implementation, registered `AddSingleton` in `Program.cs` (alongside the existing ones, e.g. `DmxSceneControlActionExecutor`).
3. Wire it into the UI in `Components/Automation/`: an option and its fields in `AutomationActionFields.razor`, loading and saving in `AutomationActionRow.cs` (in `LanyardServices/Services/Automation/`, with `AutomationRuleForm.cs` and `ConditionRows.cs`, because the AI agent tool `lanyard_automation_save_rule` uses them too; add its fields to `AutomationTools.cs`), and an icon in `AutomationRuleText.cs`. The rule page (`/automation/{id}`, new look) and `AddEditAutomationRuleDialog.razor` (classic look) both use these, along with `AutomationTriggerFields.razor`, `AutomationRuleForm.cs` and `AutomationRuleEditorBase.cs`, so nothing is added twice.

Safety net: `AutomationActionDispatchCoverageTests` fails if a constant has no registered executor, no `AutomationActionTargets` entry, no plain-words `AutomationActionDescriptions` text or no option in `AutomationActionFields`. `AutomationConditionAndTriggerCoverageTests` does the same for condition types (`ConditionRows`, `Validate`, the evaluator, `ConditionFields`) and trigger types (`AutomationTriggerFields`, and named in `AutomationEngineService`).

**`AutomationEngineService.ExecuteRuleAsync` does not throw or log an error if an action type has no matching executor — it silently records "Action type not supported" and moves on.** This is a classic silent-miss failure mode: a rule can be created and saved successfully (the constant/type exists), but if step 2 or step 3 was skipped, the rule appears to work from the UI while doing nothing at runtime. If a rule "isn't firing" and there's no exception anywhere, check first whether every action type it references actually has a registered `IActionExecutor` — don't assume the bug is in the rule's trigger/condition logic.

## Each company's switch and the rule cache

One engine serves every company, and each company has its own on/off switch (`AppSettings` key `AutomationEngine.Enabled`). The switch is applied when the rule cache loads: the query only returns enabled rules of companies whose setting is `"true"`, so a switched-off company has no rules in the cache. There is no engine-wide flag; don't add one back, because it made one company's switch stop everyone's rules. `SetEngineEnabledAsync` saves the setting and calls `InvalidateRuleCache()`. If a reload fails (say Postgres isn't ready at startup) it throws, the hosted service logs it, and the cache stays dirty so the next tick retries. Tests must seed the setting with the rule's own `CompanyId`. The rule cache reloads under a `SemaphoreSlim` when `IsRuleCacheDirty` is true. `InvalidateRuleCache()` (called by `AutomationRuleService` on every save, and by the switch) bumps `_ruleCacheVersion`, and a reload stores the version it *started* from in `_loadedRuleCacheVersion`, so a save that lands mid-reload keeps the cache dirty. Don't go back to a bool cleared at the end of the reload: that swallowed mid-reload saves (fixed in `fix/automation-rule-cache-race`, test `InvalidateRuleCache_DuringReload_IsNotLost`). (An older version of this note described a blocking `.GetAwaiter().GetResult()` inside a `lock`; that code is gone.)

Transitions still go through **one channel with one consumer** (`AutomationEngineHostedService`), so per-rule state touched only by the consumer needs no locking. Keep it that way, or add locking, if you add another reader.

## Conditions ("only if")

`AutomationRuleCondition` rows (type + `ParametersJson`, soft-deleted with `IsActive`) hang off a rule like actions do. All active conditions must pass (AND); a rule with none behaves exactly as before.

- **Logic lives in two pure places:** `AutomationConditionParameters` (Infrastructure: typed records, parse, `Validate`) and `AutomationConditionEvaluator` (Services: `Evaluate`). The rule editors, `AutomationRuleService.ValidateConditions` and the engine all use these, so they can't disagree.
- **Venue time, not server time.** Conditions use `RotaTime.ToVenueLocal`. The production container is UTC, so `DateTime.Now` would be an hour out all summer. Scheduled triggers use venue time too, since `ScheduledTriggerHostedService` passes `RotaTime.ToVenueLocal(DateTime.UtcNow)`.
- **Fail closed.** Unparsable JSON, an unknown type, a deleted kiosk or a kiosk in another company stops the rule (logged as a warning) rather than letting it run.
- **Tenancy.** The engine's context is unfiltered (`ISystemDbContextFactory`), so it checks a condition's kiosk `CompanyId` against the rule's itself. On save, `AutomationRuleService` looks the kiosk up through the tenant-filtered context, so another company's kiosk is "not found".
- **Opening hours** (`DuringOpeningHours`) go through `OpeningCalendar.IsOpen` (Lanyard.Infrastructure/Models), which picks the usual or holiday week and honours days marked closed; hours past midnight carry into the next morning, and a location with no hours counts as closed (a normal skip, not misconfigured). The engine loads the named locations, their active hours and their holidays with the rule cache, leaving out deactivated locations so their conditions fail closed. **Locations aren't tenant-filtered**, so both the engine and `AutomationRuleService` compare the location's `CompanyId` to the rule's explicitly. `LocationOpeningHoursService` and `RotaHolidayService` call `InvalidateRuleCache()` on save; anything else that changes what a condition reads must do the same, or rules keep using stale data until the next rule edit.
- **"In game" comes from `ILaserGameStatusStore`**, not `_lastKnownStatus`. The hub clears the store on disconnect, so an offline kiosk is "not in game".
- **Skips are logged** as an `AutomationRuleExecution` with `SkipReason` set, `OverallSuccess = false` and no action rows, and `OnRuleExecuted` isn't raised. Anything reading the log must treat `SkipReason != null` as "not a run": the failures filter, the widget's latest-execution lookup and the scheduled reseed (which only counts `OverallSuccess` rows) all do.
- **A skip doesn't consume an idle stretch or a scheduled day.** Those rules re-check each tick and fire once the conditions hold; the skip itself is logged once per stretch or day. A status-transition edge is one-shot, so a skip consumes it.

## Game-data triggers (TimeRemainingBelow, ScoreThreshold)

These run from a **second channel with its own single consumer** (`GameDataTriggerHostedService` -> `ProcessGameDataAsync`), separate from the status-transition channel.

- **Coalesced.** The kiosk publishes on every score packet and countdown tick. `EnqueueGameData` keeps only the latest `GameSnapshot` per kiosk, and lets at most one `GameDataEvent` per kiosk wait in the channel (`_gameDataPending`). It does nothing at all while `_hasGameDataRules` is false and the cache is current, so venues without these rules pay nothing.
- **Once per game.** `EnqueueTransition` counts games per kiosk (bumped on each move into InGame), and each snapshot is stamped with that number at enqueue time. That makes the order the two channels drain in irrelevant. Per-rule state (`_gameDataFiredForGame`, `_timeRemainingObserved`) belongs to the single consumer only.
- **Only while InGame.** After a game the kiosk zeroes the countdown and keeps republishing the final scores; neither is a crossing.
- **Time remaining** needs a reading above the threshold earlier in the same game, because kiosks report 0 before their first countdown packet.
- **Score** uses `IsScoreThresholdReached` (pure): any player, or a team's total (players with no team don't count), optionally one team.
- A crossing is consumed whether the rule runs, is skipped by a condition, or fails. A moment in a game isn't retried.
- Security Issue 9.1: a rogue kiosk can claim any client ID and fake these. Not addressed.

## GameEnded (a team wins)

GameEnded rules run on the **status-transition channel**, not the game-data one. The InGame -> NotStarted edge is never coalesced, so a game end can't be missed.

- The hub passes the full publish to `EnqueueTransition(clientId, status, dto)`. On the ending edge only, the engine attaches a `GameSnapshot` of the final scores as `GameStatusTransitionEvent.FinalSnapshot`. The kiosk publishes the ended status before clearing anything, and keeps its scores until the next start.
- `GameWinner.Determine` is pure: it returns the strictly highest team total, and null on a draw, a solo game, a single team or an empty game.
- Rules match on the winner (`TriggerTeam` null means any team). The log label is `GameEnded (Red won)`.
- A caller that passes only the status gets no snapshot, and GameEnded rules simply don't run for it.

## PartyMilestone (party time)

`ProcessPartyRulesAsync(nowUtc)` is ticked every 60s by `PartyTriggerHostedService` (UTC, since party times are stored in UTC). It reads parties live from `IPartyScheduleProvider` (singleton, system context, 60s cache, `Invalidate(locationId)` from `PartyBookingService` and `BookingImportService` on every write), so nothing is scheduled ahead and moves/cancellations need no extra handling. Pure timing and wording live in `PartyTriggerRules`.

- Due when `0 <= now - (milestone - lead) <= ScheduleCatchUpWindow`.
- Once per (rule, party) via `_partyFired`. Due parties in one tick are **merged into one run**, logged against the earliest with `PartyBookingId` and a "+N other" label.
- `_partyLastRunUtc` + `EnsurePartyRuleSeededAsync` reseed from the log after a restart. The log keeps only the first party's id, so "anything due at or before the last run" covers the merged ones too.
- **Never put the child's name in the log**: `TriggerEvent` is name-free and `AutomationRuleExecution.PartyBookingId` (FK SetNull) is the only link. A test asserts this.
- The **PartyInProgress** condition (4) reads the same provider: `CheckConditionsAsync` fetches today's parties for the rule's party-condition locations before calling the pure evaluator (`partiesAt` lookup). A failed read gives NotMet ("couldn't be loaded"), not Misconfigured. Its location's name/company come from `_conditionLocations`, loaded alongside opening-hours locations.
- Provisional Just Step holds, private hires and cancelled parties are excluded by the provider. A company with Parties off gets no slots, and `AutomationRuleService` refuses to save the rule.

## Saving rules: don't `ctx.Update` the detached graph

`UpdateRuleAsync` loads the tracked rule and syncs `Actions` and `Conditions` (add new, update changed, soft-delete missing). `ctx.Update(rule)` on the editor's detached graph used to mark a newly added child (client-generated Guid) as Modified, which failed the save, and overwrote `IsEnabled`. A saved rule's `IsEnabled` changes only when asked for: `SetRuleEnabledAsync`, or `UpdateRuleAsync`'s `isEnabled` argument (the rule page, so both go in one save); `CreateRuleAsync` stores a new rule's as given.
