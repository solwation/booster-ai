# #294: credits, balances and money per agent

Investigation for codex, claude and agy: which credit, balance or money fields exist, what unit they have, whether there is a
cap that makes a meter meaningful, and what BoosterAI can read without credentials or network calls of its own.

**Sources.** This was done in a cloud container without the user's Codex logs and without the codex or agy binaries.

- Codex: the open source of `openai/codex` (`main` at 065e18b, 28 Nov 2026), mainly `codex-rs/protocol/src/protocol.rs`,
  `codex-rs/codex-api/src/rate_limits.rs`, `codex-rs/backend-client/src/client.rs`, `codex-rs/tui/src/status/rate_limits.rs`
  and the app-server schema `codex-rs/app-server-protocol/schema/typescript/v2/`. The issue's data from the user's own logs
  (1,086 readings in November 2026) is used as the real example.
- Claude: the JavaScript bundled in Claude Code 2.1.332 (`/opt/claude-code/bin/claude`), the code that builds the status line
  input. No request was sent to Anthropic for this. A live dump of the status line input was not possible here, because this
  container has no interactive Claude tab whose status line BoosterAI controls.
- AGY: BoosterAI's own `AgyStatusLine` (#206), built against AGY 1.5.17's status line input. AGY's documentation site
  (`antigravity.google`) could not be reached from this container, and no official AGY package is on npm.
- BoosterAI's existing readers: `AccountLimitsProbe`, `ClaudeStatusLine.Script`, `AgyStatusLine.Script` (`AccountLimits.cs`)
  and `CodexResets` (`codex app-server`, `account/rateLimits/read`).

All values below are anonymised or invented; no personal data was sent anywhere.

## Summary

| Agent | Field | Unit | Cap / meter | Readable by BoosterAI | Shown after #294 |
| --- | --- | --- | --- | --- | --- |
| codex | `rate_limits.credits.balance` (string or `null`) | Codex credits, not money | no (only `unlimited`) | yes, rollout `token_count` events (already read) | *Krediter: 1 250* when a positive number; *okänt antal* otherwise |
| codex | `individualLimit` / `individual_limit` (`limit`, `used`, `remainingPercent`, `resetsAt`) | Codex credits | yes, a monthly credit limit | only through `codex app-server` (`account/rateLimits/read`), not in rollouts | since #297: its own meter, *Krediter per månad: 1 200 av 5 000 använda · återställs …*, in credits |
| claude | `rate_limits.spend_limit` (`used_percentage`, `resets_at`, `used_usd`, `limit_usd`, `period`) | USD | yes | yes, status line input (gateway sign-in only) | bar, amount and converted amount |
| claude | extra usage / prepaid credits (`extra_usage.*`, `prepaid/credits.amount`) | USD cents | monthly limit | no: only via Anthropic's API with the login token | no |
| claude | `cost.total_cost_usd` | USD | no | yes, status line input | no: a session cost estimate, not a balance |
| agy | `quota.*.remaining_fraction`, `reset_time` | share | per bucket | yes (already read) | unchanged; no credit field exists |

## Codex

**Credits in every turn.** Each response carries the account's credits in headers (`x-codex-credits-has-credits`,
`x-codex-credits-unlimited`, `x-codex-credits-balance`); Codex writes them into the rollout's `token_count` event, which
BoosterAI already reads (#199):

```json
{"type":"event_msg","payload":{"type":"token_count","rate_limits":{
  "primary":{"used_percent":100.0,"window_minutes":10080,"resets_at":1796000000},
  "secondary":null,
  "credits":{"has_credits":true,"unlimited":false,"balance":null},
  "individual_limit":null,"spend_control_reached":null,
  "plan_type":"self_serve_business_prolite"}}}
```

This is the user's account type: in all 1,086 readings of November 2026 `balance` is `null`. With a balance, the same object reads
for example `"credits":{"has_credits":true,"unlimited":false,"balance":"1250"}` (invented value).

**Unit: credits, not dollars.** `CreditsSnapshot.balance` is `Option<String>` ("raw balance text as provided by the backend").
Codex's own `/status` shows it as `"{rounded} credits"` (`credit_status_row`: `12.5` → *13 credits*), *Unlimited* for
`unlimited`, and *Available* when the balance is missing, empty, zero or not a positive number. Nothing in Codex converts credits
to dollars, so BoosterAI does not either: the balance is shown as a number of credits in the UI language and never in a currency.

**No total for a percentage.** The token-count credits have no allotment or cap, so a credits meter or percentage would be
guessed. Exception: workspaces with spend control get `individual_limit` (*Monthly credit limit: 1,200 of 5,000 credits used*,
`remaining_percent`, `resets_at`), but only from the backend's usage endpoint, which `codex app-server`'s
`account/rateLimits/read` returns as `rateLimits.individualLimit`:

```json
{"rateLimits":{"credits":{"hasCredits":true,"unlimited":false,"balance":null},
  "individualLimit":{"limit":"5000","used":"1200","remainingPercent":76,"resetsAt":1796000000},
  "spendControlReached":false,"planType":"team"},
 "rateLimitResetCredits":{"availableCount":1}}
```

(invented values). The header path that feeds the rollouts always sets `individual_limit: null`. BoosterAI already starts the
app-server every 5 minutes for the reset count (#274), so reading `individualLimit` there is possible; it was left as a follow-up
because it is unknown whether the user's plan has it, and its own meter needed a design. #297 reads it there and shows it as its own meter.

**Other fields.** `rate_limit_reached_type` can say `workspace_owner_credits_depleted` / `workspace_member_credits_depleted`;
`plan_type` names the plan. Neither gives an amount.

## Claude Code

**Status line input (2.1.332).** Top-level keys: `session_id`, `transcript_path`, `cwd`, `session_name`, `model`, `workspace`,
`version`, `output_style`, `cost`, `context_window`, `exceeds_200k_tokens`, `fast_mode`, `effort`, `thinking`, `prompt_cache`,
`rate_limits`, `vim`, `agent`, `remote`, `pr`, `worktree` (several only when they apply). `rate_limits` is built as:

```json
"rate_limits": {
  "five_hour": {"used_percentage": 37.0, "resets_at": 1796000000},
  "seven_day": {"used_percentage": 62.0, "resets_at": 1796300000},
  "spend_limit": {"used_percentage": 24.8, "resets_at": 1796500000,
                  "used_usd": 12.4, "limit_usd": 50, "period": "monthly"}
}
```

`five_hour`/`seven_day` come from the subscription's unified rate-limit headers. `spend_limit` is added only when Claude Code is
signed in through an enterprise gateway (`forceLoginMethod: "gateway"`) and the gateway reports an overage cap; `used_usd`,
`limit_usd` and `period` only for a USD cap (Claude stores cents and divides by 100). The bundled status line example reads
`.rate_limits.spend_limit.used_usd` / `.limit_usd`. For a Pro/Max subscription (the user's case) there is no `spend_limit`.

**Cost.** `cost.total_cost_usd` (with durations and line counts) is the session's API-equivalent cost estimate, not a balance or
a cap. It is not saved.

**Extra usage and prepaid credits.** Claude Code's `/usage` and extra-usage dialog fetch `GET /api/oauth/usage`
(`{"extra_usage":{"is_enabled":true,"monthly_limit":50000,"used_credits":27140,"utilization":54,"currency":"USD"}}`, cents; the
example is Claude Code's own) and `GET /api/oauth/organizations/:orgUUID/prepaid/credits` (`amount` in minor units, `currency`,
`auto_reload_settings`) with the login's OAuth token. BoosterAI does not read credentials or call Anthropic's API (#199), and
none of this reaches the status line or a local file, so extra usage and prepaid credits are not readable. There is no
non-interactive `claude` command that prints them.

**Result.** BoosterAI's status line now also saves `rate_limits.spend_limit` (only those five fields) and shows it: a bar on the
Accounts page, a row and an amount line in the status popup, a line in the Agent box's tooltip, and the compact status counts it
like a window. Without the amounts only the share is shown. Claude never reports an "using credits" state that BoosterAI can see.

## AGY

AGY's status line input has `quota` buckets keyed by id (for example `gemini-5h`, `gemini-weekly`, `3p-5h`, `3p-weekly`):

```json
"quota": {"gemini-5h": {"remaining_fraction": 0.72, "reset_time": "2026-11-28T15:00:00Z",
                        "reset_in_seconds": 9000, "disabled": false}}
```

No credit, balance, money or extra-usage field is known in this input or in `~/.gemini/antigravity-cli`. AGY has no Codex-like
"continue on credits" mode that BoosterAI can see, and no reset interface (#274). Nothing changes for AGY; the documentation
says the information is missing.

## Currency

The conversion applies to money only, which after this investigation means Claude's spend limit (USD). Rates: the European
Central Bank's daily reference rates (`https://www.ecb.europa.eu/stats/eurofxref/eurofxref-daily.xml`, keyless, euro based,
cross rates through the euro). Fetched only while a currency other than USD is chosen, at most once a day, cached in
`exchange-rates.json` next to the config; the request carries only BoosterAI's user agent. Offline or without a rate the amount
stays in dollars. (This container's proxy blocks both `ecb.europa.eu` and `api.frankfurter.app`, so the live fetch was not run
here; it is behind `IExchangeRateSource` and tested with a fake source.)
