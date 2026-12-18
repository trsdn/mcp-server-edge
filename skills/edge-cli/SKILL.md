---
name: edge-cli
description: Browser and web page (Webseite) tasks without a dedicated domain skill - open a URL, read, click, fill and submit forms in the agent's own Microsoft Edge session with edgecli instead of Playwright. Plan runs decided by System One (Luna for unsure steps), numbered page controls, visible/headless switch and handover to the user.
---

Use `edgecli` for web pages instead of Playwright or UIA clicks on a browser window. It runs the agent's own
Edge (separate profile, never the user's browser). Output is JSON; errors are `{"success":false,"error":...}`.

## Workflow

1. Several actions on a page: write a short plan (one control action per step, visible labels) and run it once:
   `edgecli run --url <address> --goal "<goal>" --steps '["...","..."]' --values '{"slot":"text"}' --close-tab --allow-cloud`
   Text goes in `--values`; only slot names reach the model. Check `run.outcome` and `run.screen`.
2. Single action or an unfinished run: `edgecli observe --tab <id> [--filter <text>]`, then
   `edgecli act --tab <id> --n <number> --action click|type|choose|toggle|select [--value ...] --version <v>`.
   On `stale`, observe again. Never repeat steps that already acted. The page in the `act` result is taken after
   the page settled (its requests included, up to 2 s): do not observe again just to check it.
   Also: `key --tab <id> --keys "Enter"` (chords like `Control+A`), `scroll --tab <id> --direction down`,
   `upload --tab <id> --n <number> --file "<path>"`, `drag --tab <id> --from <n> --to <n>`,
   `wait --tab <id> --text "<text>" [--gone]`. Controls inside iframes are included (`inFrame`).
   Several known commands in a row: pipe them as NDJSON into `edgecli-fast batch --stop-on-error`
   (`{"command":"act","args":{"n":3,"action":"click"}}` per line); the tab from `open` or `handover` is used by
   later lines, and `mode` drops it (restarted Edge, new tab ids): take the new id from `edgecli tabs` afterwards.
3. Sign-in, captcha or unclear page: `edgecli handover --tab <id> --message "<what the user should do>"`, tell the
   user, wait, then observe again. `edgecli mode headless` hides the window afterwards.

## Session

- `edgecli mode visible` when the user wants to watch; `edgecli mode headless` to keep the desktop quiet.
- `edgecli start`, `status`, `stop`, `tabs`, `open --url`, `navigate`, `close`, `screenshot --tab <id>`.
- Decisions need `edgecli decision enable` (or `EDGEMCP_DECISIONS=on`) and `--allow-cloud` per run. Supply the
  flag yourself for an already approved task; do not ask again for the same scope. `edgecli decision status`
  shows the endpoint and escalation; change them (`decision set`, e.g. `--escalate none`) only when asked.
  `edgecli run --help` lists every run option.
- Use the user's own Edge (`--browser edge`) only when explicitly asked.
- Never drive banking, payment or admin pages without explicit instruction.
