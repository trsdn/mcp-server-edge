"""Settle benchmark: an old and a new edgecli build drive the same local pages in turns.

    python bench/settle_bench.py serve [--port 47811]
    python bench/settle_bench.py act --base OLD.exe --new NEW.exe [--page wizard|ticker] [--rounds 25] [--ms 80]
    python bench/settle_bench.py run --base OLD.exe --new NEW.exe [--rounds 25] [--ms 80]

`serve` serves bench/fixtures and answers /availability after ?ms= milliseconds (default 80).
`act` opens a fixture and clicks through its four steps with single `act` calls: the order wizard
(fixtures/wizard.html, step 2 waits for the server) or the ticker (fixtures/ticker.html, a clock
that changes every 20 ms). A step is correct when the page `act` returns already shows the step's
result; when it does not, the script observes again until it does, as an agent would have to, and
counts that time and those calls. `run` lets `edgecli run` do the wizard in one call (needs
--allow-cloud, so `gh auth login`). Each round runs both builds, alternating which goes first; the
first round is a warm-up and is dropped. Only the standard library is needed.
"""
import argparse
import http.server
import json
import os
import statistics
import subprocess
import sys
import threading
import time
import urllib.parse

FIXTURES = os.path.join(os.path.dirname(os.path.abspath(__file__)), "fixtures")
PAGES = {
    # Four wizard steps; step 2 waits for the server.
    "wizard": ("wizard.html?ms={ms}", [
        ("Start order", ["Step 2 of 4"]),
        ("Check availability", ["Step 3 of 4", "Available"]),
        ("Confirm order", ["Step 4 of 4"]),
        ("Finish", ["Done", "Order complete"]),
    ]),
    # A clock that changes every 20 ms; each click adds an item at once.
    "ticker": ("ticker.html", [("Add item", [f"Items: {n}"]) for n in range(1, 5)]),
}


class Handler(http.server.SimpleHTTPRequestHandler):
    def __init__(self, *args, **kwargs):
        super().__init__(*args, directory=FIXTURES, **kwargs)

    def log_message(self, *args):
        pass

    def do_GET(self):
        url = urllib.parse.urlsplit(self.path)
        if url.path != "/availability":
            return super().do_GET()
        delay = int(urllib.parse.parse_qs(url.query).get("ms", ["80"])[0])
        time.sleep(delay / 1000)
        body = json.dumps({"status": "Available"}).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


def serve(port):
    server = http.server.ThreadingHTTPServer(("127.0.0.1", port), Handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server


def cli(exe, *args):
    start = time.perf_counter()
    done = subprocess.run([exe, *args], capture_output=True, text=True, encoding="utf-8")
    ms = (time.perf_counter() - start) * 1000
    try:
        return json.loads(done.stdout), ms
    except json.JSONDecodeError:
        raise RuntimeError(f"{exe} {' '.join(args)}: {done.stdout or done.stderr}")


def shows(texts, expected):
    return all(any(e in t for t in texts) for e in expected)


def act_round(exe, url, steps_of_page):
    opened, open_ms = cli(exe, "open", "--url", url)
    tab = opened["tab"]
    steps = []
    try:
        for name, expected in steps_of_page:
            result, ms = cli(exe, "act", "--tab", tab, "--n", "1", "--action", "click")
            if result.get("control", {}).get("name") != name:
                raise RuntimeError(f"expected to click {name!r}, got {result}")
            ok = shows(result["page"]["texts"], expected)
            catchup_ms, catchup_calls = 0.0, 0
            while not ok and catchup_ms < 3000:
                observed, extra = cli(exe, "observe", "--tab", tab)
                catchup_ms += extra
                catchup_calls += 1
                ok = shows(observed["texts"], expected)
            steps.append({"step": name, "ms": ms, "correct": catchup_calls == 0, "catchupMs": catchup_ms,
                          "catchupCalls": catchup_calls})
    finally:
        cli(exe, "close", "--tab", tab)
    return {"openMs": open_ms, "steps": steps}


def run_round(exe, url, steps_of_page):
    goal = "Finish the order wizard"
    steps = json.dumps([f"click {name}" for name, _ in steps_of_page])
    result, ms = cli(exe, "run", "--goal", goal, "--url", url, "--steps", steps, "--close-tab", "--allow-cloud",
                     "--escalate", "none")
    run = result.get("run") or {}
    if not run:
        raise RuntimeError(f"run failed: {result}")
    if not result.get("closedTab") and result.get("tab"):
        cli(exe, "close", "--tab", result["tab"])
    timings = run["timingsMs"]
    return {"wallMs": ms, "outcome": run["outcome"], "steps": len(run["steps"]), "settleMs": timings["settle"],
            "totalMs": timings["total"], "decideMs": timings["decide"]}


def percentile(values, p):
    ordered = sorted(values)
    return ordered[min(len(ordered) - 1, max(0, int(round(p / 100 * len(ordered) + 0.5)) - 1))]


def describe(values):
    return {"median": round(statistics.median(values), 1), "p95": round(percentile(values, 95), 1),
            "mean": round(statistics.fmean(values), 1), "n": len(values)}


def summarize(mode, rounds, steps_of_page):
    summary = {}
    for build in ("base", "new"):
        data = [r[build] for r in rounds]
        if mode == "act":
            steps = [s for r in data for s in r["steps"]]
            per_step = {}
            for index, (name, _) in enumerate(steps_of_page):
                mine = [r["steps"][index] for r in data]
                per_step[f"{index + 1} {name}"] = {"actMs": describe([s["ms"] for s in mine]),
                                                   "correct": sum(s["correct"] for s in mine), "of": len(mine),
                                                   "withCatchupMs": describe([s["ms"] + s["catchupMs"] for s in mine])}
            summary[build] = {
                "pageMs": describe([sum(s["ms"] + s["catchupMs"] for s in r["steps"]) for r in data]),
                "correctSteps": sum(s["correct"] for s in steps), "of": len(steps),
                "extraObserveCalls": sum(s["catchupCalls"] for s in steps), "perStep": per_step}
        else:
            summary[build] = {"settleMs": describe([r["settleMs"] for r in data]),
                              "totalMs": describe([r["totalMs"] for r in data]),
                              "wallMs": describe([r["wallMs"] for r in data]),
                              "completed": sum(r["outcome"] == "completed" for r in data), "of": len(data),
                              "stepsMedian": statistics.median(r["steps"] for r in data)}
    return summary


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("mode", choices=["serve", "act", "run"])
    parser.add_argument("--page", choices=sorted(PAGES), default="wizard", help="fixture for act (run uses the wizard)")
    parser.add_argument("--base")
    parser.add_argument("--new")
    parser.add_argument("--rounds", type=int, default=25, help="rounds including the dropped warm-up round")
    parser.add_argument("--ms", type=int, default=80, help="server delay of the availability check")
    parser.add_argument("--port", type=int, default=47811)
    parser.add_argument("--out", help="write rounds and summary as JSON")
    args = parser.parse_args()

    server = serve(args.port)
    if args.mode == "serve":
        print(f"serving {FIXTURES} on http://127.0.0.1:{args.port}/ (Ctrl+C stops)", flush=True)
        try:
            while True:
                time.sleep(3600)
        except KeyboardInterrupt:
            return
    if not (args.base and args.new):
        parser.error("act and run need --base and --new")

    page = "wizard" if args.mode == "run" else args.page
    path, steps_of_page = PAGES[page]
    url = f"http://127.0.0.1:{args.port}/" + path.format(ms=args.ms)
    one = act_round if args.mode == "act" else run_round
    rounds = []
    for index in range(args.rounds):
        order = ("base", "new") if index % 2 == 0 else ("new", "base")
        rounds.append({build: one(args.base if build == "base" else args.new, url, steps_of_page) for build in order})
        print(f"round {index + 1}/{args.rounds} done", file=sys.stderr, flush=True)
    server.shutdown()

    measured = rounds[1:]
    summary = summarize(args.mode, measured, steps_of_page)
    print(json.dumps(summary, indent=2))
    if args.out:
        with open(args.out, "w", encoding="utf-8") as out:
            json.dump({"mode": args.mode, "page": page, "ms": args.ms, "rounds": measured, "summary": summary}, out,
                      indent=1)


if __name__ == "__main__":
    main()
