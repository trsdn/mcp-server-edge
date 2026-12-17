# Benchmarks

All scripts need only the Python standard library. The settle and batch benchmarks serve the local pages in
[fixtures](fixtures) themselves, so they measure edgecli and not the network.

| Script | Question |
| --- | --- |
| [compare_luna.py](compare_luna.py) | Plan + System One vs. a Luna-only tool loop on real journeys (see the main README) |
| [settle_bench.py](settle_bench.py) | Does `act` return the page after its effect, and how long does it take? Old vs. new build |
| [batch_bench.py](batch_bench.py) | Five `edgecli-fast` calls vs. the same five commands as one `edgecli-fast batch` |

Every round runs both variants and alternates which one goes first. The first round is a warm-up and is
dropped. Raw data and summaries are in [results](results).

## Fixtures

- `wizard.html?ms=<n>`: four steps, each with one button. Step 2 ("Check availability") fetches
  `/availability`, which the bench server answers after `n` ms; step 3 and the text "Available" appear only
  after the answer.
- `ticker.html`: a clock that changes every 20 ms, and an "Add item" button that updates a status text
  ("Items: N") at once.

## Settle: is the page `act` returns already the result? (2026-12-17)

`python bench/settle_bench.py act --base <old edgecli.exe> --new <new edgecli.exe> --page wizard --ms 80`.
The old build is `94a9ca2`; both are the managed `edgecli` with its background service, so times include the
.NET client start. A step is correct when the page in the `act` result already shows the step's result;
otherwise the script observes again, as an agent would have to. 24 measured rounds of 4 steps each:

| Page | Build | Page total, median / p95 | Correct steps | Extra `observe` calls |
| --- | --- | --- | --- | --- |
| wizard, 80 ms answer | old | 1610 / 1663 ms | 96/96 | 0 |
| | new | **1195 / 1262 ms** | 96/96 | 0 |
| wizard, 300 ms answer | old | 1883 / 1982 ms | **72/96** | **24** |
| | new | **1452 / 1521 ms** | 96/96 | 0 |
| ticker (changes every 20 ms) | old | 1626 / 1683 ms | 96/96 | 0 |
| | new | **1122 / 1185 ms** | 96/96 | 0 |

The old build waited a fixed 150 ms after a click and missed the 300 ms answer every time (step 2 needed an
extra observation, 652 ms median including it). The new build waits for the page's own requests and was correct
in every step: 286 ms per plain click instead of 410 ms, 594 ms for the step with the 300 ms request. Without the
background-change filter the ticker took 625–690 ms per click, because the clock kept the page from ever
becoming quiet.

## Batch: five calls vs. one (2026-12-17)

`python bench/batch_bench.py --rounds 25 --ms 80` with the installed `edgecli-fast` 0.1.0-local.6: `open` and
four `act` clicks through the wizard. 24 measured rounds:

| Variant | Process starts | Median | p95 | Correct rounds |
| --- | --- | --- | --- | --- |
| 5 × `edgecli-fast` | 5 | 975 ms | 1054 ms | 24/24 |
| 1 × `edgecli-fast batch` | 1 | **675 ms** | **718 ms** | 24/24 |
| Saved per round | | **317 ms** | 368 ms | |

The batch spent 592 ms median inside the service, so its own overhead was about 80 ms. Each separate call costs
one process start, one pipe round trip and one DevTools attach. Model round trips between the separate calls
come on top in real use.
