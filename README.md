# EdgeMcp

Fast, plan-driven Microsoft Edge automation for AI agents, as a CLI (`edgecli`) and an MCP server (`mcp-edge`).

It follows the jev-browser idea: the page is read as a numbered table of its real controls, and a small,
fast decision model (Microsoft Decision 1.1 / System One, through your GitHub sign-in) maps each planned step
to one control. The calling agent writes the plan once instead of thinking between every click. Steps the
fast model is unsure about are re-asked once with Luna.

## The agent's own Edge session

`edgecli` runs its own Edge process with a separate, persistent profile (`%LOCALAPPDATA%\edgemcp\profile`).
It never touches your browser and needs no approval dialog.

| Command | Effect |
| --- | --- |
| `edgecli start [--visible\|--headless]` | Start or return the session (default mode from `mode`) |
| `edgecli mode visible\|headless` | Set the default and switch a running session; Edge restarts on the same profile and reopens its pages, sign-ins stay |
| `edgecli handover --tab <id> --message "Please sign in"` | Make the session visible and bring the tab to the front so you can take over; temporary, the default mode is unchanged |
| `edgecli status` / `edgecli stop` | Inspect or close the session |

Use `visible` to watch the agent work and step in at any time; `headless` keeps the desktop quiet. Sign in once
in visible mode and later headless runs reuse the session.

Only the agent uses its profile, so an Edge still holding it (for example one that restarted itself to apply an
update) is ended at the next `start` or `stop`. With `--profile <dir>` that Edge is left alone and the command
fails with the process id instead.

## Pages

```powershell
edgecli open --url https://example.org/orders           # new tab + numbered controls
edgecli observe --tab <id> --filter order               # numbered controls, headings/status texts, version
edgecli act --tab <id> --n 62 --action type --value 4711 --version <v>
edgecli act --tab <id> --n 65 --action click --version <v>
edgecli screenshot --tab <id>
edgecli navigate --tab <id> --url <address>
edgecli tabs / edgecli close --tab <id>
```

`act` refuses to act when the page changed since the observation whose `version` you pass. Actions:
`click`, `type`, `choose` (list option by text), `toggle`, `select`.

```powershell
edgecli key --tab <id> --keys "Control+A Backspace" [--n 12]   # Enter, Tab, Escape, arrows, F5, chords
edgecli scroll --tab <id> --direction down --amount 800         # or --n <number> to scroll it into view
edgecli upload --tab <id> --n 14 --file "C:\docs\invoice.pdf"   # also hidden file inputs; '|' separates files
edgecli drag --tab <id> --from 21 --to 30                       # HTML5 drag-and-drop or a mouse drag
edgecli wait --tab <id> --text "Saved" [--gone] [--timeout 10000]
```

## Several commands in one call

`edgecli batch` runs NDJSON or a JSON array of commands in one process start and one service round trip:

```powershell
@'
{"command":"open","args":{"url":"https://example.org/orders"}}
{"command":"act","args":{"n":62,"action":"type","value":"4711"}}
{"command":"act","args":{"n":65,"action":"click"}}
{"command":"close"}
'@ | edgecli-fast batch --stop-on-error
```

- `args` holds the options without `--` (`true` for a bare flag such as `gone`, arrays and objects for `--steps`
  and `--values`), or an array of raw tokens. The command may carry positionals: `{"command":"mode headless"}`.
- The tab from `open`, `handover` or `run` is passed to later steps that have no `--tab` (`run` only without
  `--url`), until that tab is closed. `stop`, and `start` or `mode` when they restart Edge, drop it, because the
  reopened pages get new ids.
- Output: one line per step `{"index","command","success","result"|"error","errorType","elapsedMs"}` whose
  `result` is what the single command prints, then `{"summary":{"steps","succeeded","failed","skipped","tab",
  "elapsedMs"}}`. Exit code 1 when a step failed; `--stop-on-error` skips the rest.
- Every line is checked before the first one runs: an invalid line rejects the batch with its line number.
- `--input <file>` reads a file instead of standard input. `serve`, `help`, `version`, `decision` and `batch`
  cannot run inside a batch.

## Plan runs

```powershell
$env:EDGEMCP_DECISIONS = 'on'     # or: edgecli decision enable
edgecli run --url https://example.org/orders --goal "Look up order 4711 and show shipping" `
  --steps '["enter the order number","find the order","show the shipping details"]' `
  --values '{"order":"4711"}' --close-tab --allow-cloud
```

- Each step is one control action; write steps with the visible labels.
- `--values` names text the run may type; only slot names reach the model.
- `--escalate auto` (default) re-asks an unsure step once with Luna; `luna`, `ms11`, a model id, or `none` to
  disable. Without `--escalate` the run uses the value saved with `edgecli decision set --escalate`.
- `edgecli run --help` lists every option.
- An unfinished run keeps its tab, so you can observe, act directly or hand it over.
- The model sees the goal, steps, page title and host/path (only the file name for local files), control labels
  and visible headings/status texts. Field values are never read.

## How pages are read and driven

- Controls are read in an isolated JavaScript world (page scripts cannot see or change it), including open
  shadow roots, file inputs, draggable elements and iframes. Same-site frames are read through their own world;
  cross-site frames (out-of-process) through their own DevTools session. Frame controls are marked `inFrame`.
  Duplicate labels get their section as context.
- Clicks are trusted mouse events at the element centre (a DOM click when the element is covered); background
  tabs do not delay them. Clicks in frames scroll the frame into view first. Typing uses the native value setter
  plus input/change events; keys are trusted key events including editing chords such as Control+A.
- Scrolling is done by script, because background tabs ignore mouse-wheel events.
- After an action, `act`, `key`, `scroll`, `upload` and `drag` report the page once it has settled: no DOM change
  for 30 ms and none of the page's own fetch/XHR requests still running (followed over DevTools). A click,
  `key`, `scroll`, `upload` and `drag` wait at least 150 ms; `type`, `choose`, `toggle` and `select` 50 ms. A page
  that keeps changing is cut off 250 ms after that, a request still running 2 s after the action as well; the
  page is then shown as it is. Elements that keep changing on their own between actions (at least three changes,
  the last one within 10 s: clocks, tickers, carousels) do not count. Work that only waits on timers, without a
  request, is not seen; the next `observe` shows its result.
- In the own headless session every tab gets its own (invisible) window, because Edge throttles a tab behind
  another one: timers about once per second, no animation frames. Visible mode keeps tabs, so no window pops up
  on your desktop; the session starts with `--disable-background-timer-throttling`,
  `--disable-renderer-backgrounding` and `--disable-backgrounding-occluded-windows` (from the next start of the
  agent's Edge). Other browsers (`--browser`, `--cdp`) keep their own throttling.

## Speed

`edgecli` hands each call to a background service that keeps the DevTools connection open (started on first
use, ends after 15 idle minutes, one pipe per user and build). `edgecli-fast`, installed alongside, sends the
call without starting .NET. Measured on a local page: `observe` 130 ms with `edgecli-fast`, 440–500 ms
in-process; `status` 115 ms vs. 300–600 ms. `EDGEMCP_DAEMON=off` runs every call in-process.

Measured (headless, warm decision service): a five-step form journey in 2.9 s including one Luna escalation;
a three-step search on en.wikipedia.org in 4.4 s including page loads; about 15 ms per observation and 5 ms per click.

On local fixture pages ([bench](bench/README.md)): a click whose result needs a 300 ms server answer is correct in
the `act` result 96 of 96 times (before: 72 of 96, an extra observation each time); a plain click takes 286 ms
instead of 410 ms with `edgecli`. Five commands as one `edgecli-fast batch` take 675 ms instead of 975 ms as
five calls.

## Benchmark: plan + System One vs. Luna only

`python bench/compare_luna.py --reps 2` runs three real journeys both ways through the same `mcp-edge`
connection and checks the final page independently over DevTools:

- **plan+system1**: Luna sees the first page once and writes the plan; `edge_run` executes it (System One per
  step, Luna only for unsure steps).
- **luna-only**: a tool-calling loop; Luna sees the numbered page after every action and picks the next one.

Results from 2026-12-15 (headless, warm). Login has 2 runs per approach, Wikipedia 2, pizza 4. Tokens are
input + output per run. "Large-model tokens" counts only Luna as a chat model; the System One column includes
the Luna escalations made through the decisions endpoint.

| Journey | Approach | Success | Time | Large-model calls | Large-model tokens | System One calls / tokens |
| --- | --- | --- | --- | --- | --- | --- |
| Login + logout (the-internet) | luna-only | 2/2 | 10.7 s | 6 | 2,566 | – |
| | plan+system1 | 2/2 | 4.7 s | 1 | 764 | 5 / 2,723 |
| Wikipedia search, article, Talk page | luna-only | 2/2 | 10.2 s | 6 | 7,996 | – |
| | plan+system1 | 2/2 | 7.2 s | 1 | 2,346 | 5 / 4,716 |
| Pizza order form, 9 fields (httpbin) | luna-only | 2/4 | 39.1 s | 14.8 | 9,588 | – |
| | plan+system1 | 4/4 | 7.4 s | 1 | 419 | 9 / 6,542 |

The failed luna-only pizza runs submitted the form without the "Extra Cheese" topping.

## MCP

`mcp-edge` exposes the same operations: `edge_start`, `edge_stop`, `edge_status`, `edge_mode`, `edge_handover`,
`edge_tabs`, `edge_open`, `edge_navigate`, `edge_close`, `edge_observe`, `edge_act`, `edge_key`, `edge_scroll`,
`edge_upload`, `edge_drag`, `edge_wait`, `edge_run`, `edge_screenshot`.

## Decisions

Decisions are off until `edgecli decision enable` (or `EDGEMCP_DECISIONS=on`). Each run needs `--allow-cloud`
(`allowCloud`) for non-loopback endpoints. `edgecli decision set --endpoint ... --model ...` configures another
endpoint and `edgecli decision set --escalate auto|luna|ms11|none|<model>` the escalation that `run`/`edge_run`
use when no per-call `--escalate`/`escalate` is given. `edgecli decision status` shows `escalate` (the setting)
and `escalation` (the resolved model, or null). `decision set` without an option, or with `--help`, prints its
usage and changes nothing.

`edgecli-fast` forwards `decision` commands to a running service like any other command (the service runs them
with the caller's working directory and `EDGEMCP_*` variables and reads the configuration file per call). The
service runs one request at a time, so `decision status` waits for a run in progress; with no service the
managed `edgecli` answers in-process.

## Other browsers

`--browser edge|edge-beta|edge-dev|edge-canary|chrome` drives that browser after remote debugging was allowed in
`edge://inspect` (Edge asks for approval per connection); `--cdp ws://127.0.0.1:<port>/devtools/browser/<id>`
(or `EDGEMCP_CDP_ENDPOINT`) connects to any loopback DevTools endpoint.

## Build and install locally

```powershell
dotnet test tests\EdgeMcp.Tests
.\scripts\install-local.ps1 -Version 0.1.0-local.1
```
