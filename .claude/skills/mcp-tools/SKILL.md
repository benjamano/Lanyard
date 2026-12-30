---
name: mcp-tools
description: How to add or change the tools AI agents use in Lanyard's MCP server (src/Lanyard.Server/LanyardMcp) - permissions, feature switches, location checks, naming, results, tests, and the AgentToolCoverageTests check that fails when a service method has no tool. Use whenever a feature is added or changed, when that test fails, or when working on /mcp, AgentCaller, AgentToolRules or access keys.
---

# AI agent tools

**The rule:** an agent can do whatever the person it works as can do in Lanyard, and nothing more. A new or changed feature gets its tool in the same piece of work.

`Tools/PartyTools.cs` is the example to copy. A tool calls the same service as the page. It never queries the database itself.

## Permissions: read this first

Many services don't check permissions. They rely on the page's `[Authorize]`. So:

- Give the class or method **exactly** the page's `[Authorize(Roles = "...")]` and, if the page has one, `[RequiresFeature(CompanyFeature.X)]`. If one action on a page has a stricter role than the page, its tool has that stricter role.
- Read the page's code for checks made there (hidden buttons, "is this mine", company filters) and repeat them in the tool. A page that only lists what you may touch is a check: the tool must refuse an id that isn't on that list.
- `Location` rows aren't company-filtered, and an Admin's scope passes every location check. Any location id from an agent goes through `AgentCaller.ResolveLocationAsync`.
- Any id of something that isn't `ICompanyOwned` (kiosks, DMX, automation, dashboards: check the model) must be shown to belong to the caller's company before use.
- User ids: check the person is one the caller could pick on the page.
- `PlatformAdmin` pages keep that role.

## Writing one

- Name: `lanyard_<area>_<verb>`. One tool per thing a person would ask for, not one per service method: `_list`, `_get`, `_save` or `_add`/`_update`, `_remove`. Fold small getters into the tool that needs them.
- Set `ReadOnly = true`, or `Destructive = true`/`false`; and `Idempotent`, `OpenWorld = false`, `UseStructuredContent = true`. Read-only keys and connected apps can only call tools marked `ReadOnly`, so never mark one that changes, sends or plays anything.
- Update tools change only what's passed: null means leave alone. Say how to clear a value.
- Dates are `yyyy-MM-dd`, times `HH:mm` venue time (`AgentCaller.ParseDate`/`ParseTime`, `RotaTime`). Enums are names (`ParseEnum`). Lists have a sensible cap and say when they were cut.
- Return small records made for the answer, never EF entities, secrets, tokens, PINs or hashes.
- Failures: `AgentCaller.Unwrap(result)` or `throw new McpException("what's wrong and what to do")`. Other exceptions reach the agent as a bare error.
- `[Description]` says what a person would need to know to use it, especially anything that notifies people, plays out loud or can't be undone. Leave out what the name already says.
- Shared logic that only exists in a page's `@code` moves to a service, and the page uses it too.

Helpers beside `AgentCaller`: `AgentText` (dates and times as text, and clearing a text or id with an empty string), `AgentFile` (send back a PDF, picture or text file) and `AgentLookups` (names and ids the caller may use from an area this tool isn't about, without that area's service counting as covered).

## Coverage

`AgentToolCoverageTests` reads the tools' source and expects every `I*Service` method to be called from one, as `injectedName.Method(`.

- `src/Lanyard.Tests/Agents/Exempt/*.txt`: `IService.Method | reason`. Only for what a person can't do from a page either (background jobs, kiosk and sign-in plumbing), what another tool already gives, or the agent's own keys. "Hard" and "risky" aren't reasons.
- `Pending/*.txt`: what had no tool when the check was added. Take lines off; never add.

## Tests

Extend `AgentMcpTestBase` (`src/Lanyard.Tests/Integration`): it runs the real app and connects with a real key. For each area test the main flow, that someone without the role is refused, and that another company's or location's ids are refused. `EveryTool_SaysWhoMayUseItAndWhetherItChangesAnything` covers the attributes. `EveryReadToolThatNeedsNoDetails_Answers` calls every read tool that has no required parameter; if yours needs one of several optional ones, add it to `_needOneOf`.

Also update the AI agents help tab (`Components/Help/Account/AiAgentsHelpTab.razor`) when agents gain a new area, and the release notes.

## Keys and connected apps

A connected app (`AgentConnectionService`, signed in through `/oauth/authorize`) is an `AgentAccessKey` row with `ClientId` set and no secret; its short-lived tokens are `AgentOAuthToken` rows. Both are checked by `AgentAccessKeyService.ValidateAsync` on every request, with the rules in `AgentKeyRules`, so a new rule about who may use an agent goes there and covers both. `AgentSignInIntegrationTests` signs in with the SDK's own client.
