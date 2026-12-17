---
name: edge-mcp
description: Drive web pages fast through the mcp-edge MCP server in the agent's own Microsoft Edge session - one edge_run call per planned journey (System One per step, Luna for unsure steps), numbered page controls, keys, scrolling, uploads, drag-and-drop, iframes, visible/headless switch and handover to the user.
---

Use `mcp-edge` for web pages instead of Playwright, browser screenshots or UIA clicks on a browser window. It runs
the agent's own Edge (separate profile, never the user's browser). Every tool returns JSON; errors are
`{"success":false,"error":...}`.

## Workflow

1. Two or more actions on a page: write a short plan (one control action per step, visible labels, page order)
   and call `edge_run` once with `url` or `tab`, `goal`, `steps`, `values` (text slots; only slot names reach the
   model) and `allowCloud:true`. On `run.outcome` `completed`, check `run.screen`; otherwise read
   `run.lastDecision` and `run.steps` and never repeat steps that already acted.
2. Single action or an unfinished run: `edge_observe` (optionally `filter`), then `edge_act` with `n`, `action`
   (`click`, `type`, `choose`, `toggle`, `select`), `value` and the observed `version`. On `stale`, observe again.
   The page in the `edge_act` result is taken after the page settled (its requests included, up to 2 s): do not
   observe again just to check it.
3. Beyond controls: `edge_key` (`Enter`, `Tab`, chords like `Control+A`), `edge_scroll`, `edge_upload` (`n` and
   local `files`), `edge_drag` (`from`, `to`), `edge_wait` (`text`, `gone`). Controls inside iframes are included
   and marked `inFrame`.
4. Sign-in, captcha or unclear page: `edge_handover` with a `message`, tell the user, wait, then observe again.

## Tools

| Tool | Purpose |
| --- | --- |
| `edge_run` | Planned multi-step journey in one call |
| `edge_open` / `edge_navigate` / `edge_close` / `edge_tabs` | Tabs (open returns the numbered controls) |
| `edge_observe` / `edge_act` | Numbered controls with page version; act on one |
| `edge_key` / `edge_scroll` / `edge_upload` / `edge_drag` / `edge_wait` | Keys, scrolling, files, drag-and-drop, waiting for text |
| `edge_screenshot` | PNG of a tab |
| `edge_start` / `edge_stop` / `edge_status` / `edge_mode` / `edge_handover` | Session, visible/headless switch, handing over to the user |

## Rules

- `edge_mode` `visible` when the user wants to watch, `headless` to keep the desktop quiet.
- Decisions need `edgecli decision enable` (or `EDGEMCP_DECISIONS=on`). Pass `allowCloud:true` yourself for an
  already approved task; do not ask again for the same scope. `edge_run` `escalate` overrides the escalation
  saved with `edgecli decision set --escalate` (default auto: Luna for unsure steps).
- Never drive banking, payment or admin pages without explicit instruction.
