# Changelog

## [Unreleased]

### Added
- `edgecli decision set --escalate auto|luna|ms11|none|<model>` persists the escalation; `run`/`edge_run` use it
  when no per-call `--escalate` is given. `decision status` shows `escalate` and the resolved `escalation` model.
- `edgecli run --help` (and `edgecli help run`) prints the run usage; `edgecli decision set --help` the set options.

### Changed
- `edgecli-fast` forwards `decision` commands to the running service instead of always starting the managed CLI.

### Fixed
- `edgecli run --help` printed the `--allow-cloud` consent error instead of help.
- `edgecli decision set` without an option, or with `--help`/`-h`, prints usage and no longer rewrites the
  configuration.

## [0.1.0] - 2026-12-17

### Added
- `edgecli` and `mcp-edge`: the agent's own Edge session (separate persistent profile, headless or visible),
  `mode` switch that keeps pages and sign-ins, `handover` to the user, numbered page observation with a page
  version that `act` checks, trusted clicks, screenshots, and plan runs decided by System One with Luna escalation.
  Moved from `uiamcp web-*`.
- `key`, `scroll`, `upload`, `drag` and `wait` (CLI and `edge_*` tools); controls inside same-site and
  cross-site iframes are observed and driven.
- Background service for `edgecli` (`edgecli serve`, per user and build, `EDGEMCP_DAEMON=off` to disable) and the
  NativeAOT client `edgecli-fast`; `observe` drops from about 470 ms to 130 ms per call.
- Plan runs report System One and escalation token usage (`run.tokens`) and wait for the page to settle first.
- `bench/compare_luna.py`: plan + System One vs. a Luna-only tool loop on real journeys.
- `edgecli batch` (also in `edgecli-fast`): NDJSON or a JSON array of commands in one call and one service round
  trip, one result line per step plus a summary, `--stop-on-error`, `--input <file>`; the tab from `open`,
  `handover` or `run` fills `--tab` for later steps; `stop`, and `start`/`mode` when they restart Edge, drop it.
  Five commands take 675 ms instead of 975 ms as five calls.
- `bench/settle_bench.py`, `bench/batch_bench.py` and local fixture pages, with results in `bench/README.md`.
- CI (build, tests, NativeAOT `edgecli-fast`, packages) and a release workflow that tags, publishes to NuGet.org
  when `NUGET_USER` is set, and attaches both packages and `edgecli-fast.exe` to the GitHub release.

### Changed
- `act`, `key`, `scroll`, `upload`, `drag` and plan runs wait for the page's own fetch/XHR requests (up to 2 s)
  instead of a fixed time, and ignore elements that keep changing on their own (clocks, tickers). With a 300 ms
  server answer the returned page is correct 96 of 96 times instead of 72; a plain click takes 286 ms instead of
  410 ms.

### Fixed
- Tabs in the headless session open in their own window: a hidden background tab ran its timers only about once
  per second and no animation frames. The session also starts with background throttling disabled (from the next
  start of the agent's Edge).
- `stop`, `mode` and `handover` no longer fail while an Edge update is pending: Edge restarted itself on close and
  kept the profile, so the next start timed out after about 27 s. The restart is ended, an Edge left over on the
  agent's own profile is ended at the next `start`/`stop`, and another Edge using a custom `--profile` gives a clear
  error naming its process. `stop` only waits for a restart when the closed Edge started one (1.3 s instead of up
  to 7.6 s in the handover/mode test).
