# Changelog

## [Unreleased]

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
