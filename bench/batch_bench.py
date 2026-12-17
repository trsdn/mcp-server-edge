"""Batch benchmark: the same five commands as five edgecli-fast calls and as one `edgecli-fast batch`.

    python bench/batch_bench.py [--exe edgecli-fast] [--page wizard|ticker] [--rounds 25] [--ms 80] [--out FILE]

Each round opens a fixture and clicks through its four steps (open + 4 act = 5 commands), once with a
call per command and once as a batch, alternating which goes first; closing the tab is not timed. A
round counts as correct when every act result already shows its step's result. The first round is a
warm-up and is dropped. Serves bench/fixtures itself; only the standard library is needed.
"""
import argparse
import json
import shutil
import subprocess
import sys
import time

from settle_bench import PAGES, cli, describe, serve, shows


def separate_round(exe, url, steps_of_page):
    total = 0.0
    opened, ms = cli(exe, "open", "--url", url)
    total += ms
    tab, correct = opened["tab"], True
    try:
        for name, expected in steps_of_page:
            result, ms = cli(exe, "act", "--tab", tab, "--n", "1", "--action", "click")
            total += ms
            correct &= result.get("control", {}).get("name") == name and shows(result["page"]["texts"], expected)
    finally:
        cli(exe, "close", "--tab", tab)
    return {"ms": total, "calls": 1 + len(steps_of_page), "correct": correct}


def batch_round(exe, url, steps_of_page):
    lines = [{"command": "open", "args": {"url": url}}]
    lines += [{"command": "act", "args": {"n": 1, "action": "click"}} for _ in steps_of_page]
    start = time.perf_counter()
    done = subprocess.run([exe, "batch"], input="\n".join(json.dumps(line) for line in lines), capture_output=True,
                          text=True, encoding="utf-8")
    ms = (time.perf_counter() - start) * 1000
    rows = [json.loads(row) for row in done.stdout.splitlines() if row.strip()]
    if not rows or "summary" not in rows[-1]:
        raise RuntimeError(f"batch failed: {done.stdout or done.stderr}")
    summary = rows[-1]["summary"]
    if summary.get("tab"):
        cli(exe, "close", "--tab", summary["tab"])
    acts = rows[1:-1]
    correct = summary["failed"] == 0 and all(
        row["result"]["control"]["name"] == name and shows(row["result"]["page"]["texts"], expected)
        for row, (name, expected) in zip(acts, steps_of_page))
    return {"ms": ms, "calls": 1, "correct": correct, "serviceMs": summary["elapsedMs"]}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--exe", default="edgecli-fast")
    parser.add_argument("--page", choices=sorted(PAGES), default="wizard")
    parser.add_argument("--rounds", type=int, default=25)
    parser.add_argument("--ms", type=int, default=80)
    parser.add_argument("--port", type=int, default=47812)
    parser.add_argument("--out")
    options = parser.parse_args()

    exe = shutil.which(options.exe) or options.exe
    server = serve(options.port)
    path, steps_of_page = PAGES[options.page]
    url = f"http://127.0.0.1:{options.port}/" + path.format(ms=options.ms)
    rounds = []
    try:
        for index in range(options.rounds):
            order = ["separate", "batch"] if index % 2 == 0 else ["batch", "separate"]
            run = {"separate": separate_round, "batch": batch_round}
            rounds.append({mode: run[mode](exe, url, steps_of_page) for mode in order})
            print(f"round {index}: " + ", ".join(f"{m} {rounds[-1][m]['ms']:.0f} ms" for m in order), file=sys.stderr)
    finally:
        server.shutdown()

    measured = rounds[1:]
    summary = {}
    for mode in ("separate", "batch"):
        data = [r[mode] for r in measured]
        summary[mode] = {"ms": describe([d["ms"] for d in data]), "calls": data[0]["calls"],
                         "correctRounds": sum(d["correct"] for d in data), "of": len(data)}
        if mode == "batch":
            summary[mode]["serviceMs"] = describe([d["serviceMs"] for d in data])
    summary["savedMs"] = describe([r["separate"]["ms"] - r["batch"]["ms"] for r in measured])
    result = {"exe": exe, "page": options.page, "ms": options.ms, "rounds": options.rounds, "warmupDropped": 1,
              "summary": summary, "data": rounds}
    text = json.dumps(result, indent=2)
    if options.out:
        with open(options.out, "w", encoding="utf-8") as handle:
            handle.write(text + "\n")
    print(json.dumps(summary, indent=2))


if __name__ == "__main__":
    main()
