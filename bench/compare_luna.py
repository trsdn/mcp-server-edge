"""Compare plan + System One (edge_run) with a Luna-only tool-calling loop on the same journeys.

Both approaches use the same mcp-edge server (one persistent stdio connection) and the same page
observation. Success is checked independently by reading the final page over DevTools.

    python bench/compare_luna.py [--reps 1] [--only login,wiki,pizza]

Needs: mcp-edge on PATH, `gh auth login`, `edgecli decision enable`, Python package websocket-client.
"""
import argparse
import json
import os
import subprocess
import sys
import time
import urllib.request

import websocket

COPILOT = "https://api.githubcopilot.com"
LUNA = "gpt-6-luna"

JOURNEYS = {
    "login": {
        "url": "https://the-internet.herokuapp.com/",
        "goal": "Open the Form Authentication example, log in with the given username and password, then log out again.",
        "values": {"username": "tomsmith", "password": "SuperSecretPassword!"},
        "check": lambda title, text: "You logged out of the secure area!" in text,
    },
    "wiki": {
        "url": "https://en.wikipedia.org/wiki/Main_Page",
        "goal": "Search Wikipedia for the given term, open the article about her from the results, then open the article's Talk page.",
        "values": {"term": "Ada Lovelace"},
        "check": lambda title, text: title.startswith("Talk:Ada Lovelace"),
    },
    "pizza": {
        "url": "https://httpbin.org/forms/post",
        "goal": "Order a medium pizza with bacon and extra cheese for the given customer with the given phone, email, "
                "delivery time and comment, then submit the order.",
        "values": {"name": "Ada Lovelace", "phone": "555-0100", "email": "ada@example.org", "time": "19:30",
                   "comment": "Ring twice"},
        "check": lambda title, text: all(s in text for s in ['"custname": "Ada Lovelace"', '"size": "medium"', '"bacon"',
                                                              '"cheese"', '"delivery": "19:30"', '"comments": "Ring twice"']),
    },
}

HEADERS = {
    "Content-Type": "application/json", "User-Agent": "GitHubCopilotChat/0.48.1", "Editor-Version": "vscode/1.132.0",
    "Editor-Plugin-Version": "copilot-chat/0.48.1", "Openai-Intent": "conversation-panel",
    "Copilot-Integration-Id": "vscode-chat",
}


def token():
    return subprocess.run(["gh", "auth", "token"], capture_output=True, text=True, check=True).stdout.strip()


def luna(body):
    """One Luna call through the responses API; returns (response, ms, (input tokens, output tokens))."""
    headers = dict(HEADERS, Authorization="Bearer " + TOKEN)
    started = time.time()
    request = urllib.request.Request(COPILOT + "/responses", data=json.dumps(dict(body, model=LUNA)).encode(), headers=headers)
    response = json.load(urllib.request.urlopen(request, timeout=180))
    usage = response.get("usage") or {}
    return response, int((time.time() - started) * 1000), (usage.get("input_tokens", 0), usage.get("output_tokens", 0))


class Mcp:
    def __init__(self):
        self.process = subprocess.Popen(["mcp-edge"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                        stderr=subprocess.DEVNULL, text=True, encoding="utf-8")
        self.next = 0
        self._rpc("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                 "clientInfo": {"name": "bench", "version": "1"}})
        self._send({"jsonrpc": "2.0", "method": "notifications/initialized"})

    def _send(self, message):
        self.process.stdin.write(json.dumps(message) + "\n")
        self.process.stdin.flush()

    def _rpc(self, method, params):
        self.next += 1
        self._send({"jsonrpc": "2.0", "id": self.next, "method": method, "params": params})
        while True:
            message = json.loads(self.process.stdout.readline())
            if message.get("id") == self.next:
                return message

    def call(self, tool, **arguments):
        text = self._rpc("tools/call", {"name": tool, "arguments": arguments})["result"]["content"][0]["text"]
        result = json.loads(text)
        if not result.get("success"):
            raise RuntimeError(f"{tool}: {result.get('error')}")
        return result["item"]

    def close(self):
        self.process.stdin.close()
        self.process.terminate()


def page_text(tab):
    """Ground truth: title and body text of the tab, read over a separate DevTools connection."""
    with open(os.path.join(os.environ["LOCALAPPDATA"], "edgemcp", "web-session.json"), encoding="utf-8") as handle:
        endpoint = json.load(handle)["Endpoint"]
    ws = websocket.create_connection(endpoint, timeout=30)
    try:
        def send(i, method, params=None, session=None):
            message = {"id": i, "method": method, "params": params or {}}
            if session:
                message["sessionId"] = session
            ws.send(json.dumps(message))
            while True:
                reply = json.loads(ws.recv())
                if reply.get("id") == i:
                    return reply.get("result", {})
        session = send(1, "Target.attachToTarget", {"targetId": tab, "flatten": True})["sessionId"]
        value = send(2, "Runtime.evaluate", {"expression": "JSON.stringify([document.title, document.body.innerText])",
                                             "returnByValue": True}, session)["result"]["value"]
        send(3, "Target.detachFromTarget", {"sessionId": session})
        return json.loads(value)
    finally:
        ws.close()


def render(observation):
    lines = [f"Page: {observation['title']}", "Visible texts: " + " | ".join(observation.get("texts") or [])]
    for c in observation["controls"]:
        lines.append(f"{c['n']} {c['role']} '{c['name']}'" + (" (disabled)" if c.get("enabled") is False else ""))
    return "\n".join(lines)


ACT_TOOLS = [
    {"type": "function", "name": "act", "description": "Act on control n of the current page.",
     "parameters": {"type": "object", "properties": {
         "n": {"type": "integer"},
         "action": {"type": "string", "enum": ["click", "type", "choose", "toggle", "select"]},
         "value": {"type": "string", "description": "Text for type, option text for choose."}},
         "required": ["n", "action"]}},
    {"type": "function", "name": "finish", "description": "Stop: the goal is achieved, or it cannot be achieved.",
     "parameters": {"type": "object", "properties": {"achieved": {"type": "boolean"}, "note": {"type": "string"}},
                    "required": ["achieved"]}},
]


def count(stats, ms, usage):
    stats["model_ms"] += ms
    stats["calls"] += 1
    stats["in"] += usage[0]
    stats["out"] += usage[1]


def luna_loop(mcp, tab, journey, stats, max_turns=20):
    """Baseline: Luna sees the page after every action and calls one tool per turn."""
    history = []
    observation = mcp.call("edge_observe", tab=tab)
    for _ in range(max_turns):
        prompt = (f"You operate a web browser. Goal: {journey['goal']}\nValues to use: {json.dumps(journey['values'])}\n"
                  f"Actions so far: {json.dumps(history)}\n\nCurrent page (numbered controls):\n{render(observation)}\n\n"
                  "Call act for the next single action, or finish when the goal is achieved.")
        response, ms, usage = luna({"input": prompt, "tools": ACT_TOOLS, "tool_choice": "required"})
        count(stats, ms, usage)
        call = next((o for o in response.get("output", []) if o.get("type") == "function_call"), None)
        if call is None or call["name"] == "finish":
            return
        arguments = json.loads(call["arguments"])
        try:
            result = mcp.call("edge_act", tab=tab, n=arguments["n"], action=arguments["action"],
                              value=arguments.get("value"), version=observation["version"])
            history.append({**arguments, "acted": result.get("acted")})
        except RuntimeError as error:
            history.append({**arguments, "error": str(error)[:200]})
        observation = mcp.call("edge_observe", tab=tab)
    stats["note"] = "turn limit"


def plan_and_run(mcp, tab, journey, stats, model=None, escalate=None):
    """Luna writes the plan once from the first page; edge_run executes it with System One (Luna if unsure)."""
    observation = mcp.call("edge_observe", tab=tab)
    prompt = (f"Plan a browser task. Goal: {journey['goal']}\nValue slots the executor can type (their texts stay hidden "
              f"from the executor's model): {', '.join(journey['values'])}\n\nFirst page (numbered controls):\n"
              f"{render(observation)}\n\nWrite the ordered steps, one control action each, using the visible control "
              "labels (later pages are not visible yet; use their likely labels). Mention which slot a typing step "
              'enters. Reply with JSON only: {"steps": ["..."]}')
    response, ms, usage = luna({"input": prompt, "text": {"format": {"type": "json_object"}}})
    count(stats, ms, usage)
    text = "".join(c.get("text", "") for o in response.get("output", []) if o.get("type") == "message"
                   for c in o.get("content", []))
    steps = json.loads(text)["steps"]
    stats["plan"] = steps
    extra = {k: v for k, v in (("model", model), ("escalate", escalate)) if v}
    run = mcp.call("edge_run", goal=journey["goal"], tab=tab, steps=steps, values=journey["values"], allowCloud=True,
                   **extra)["run"]
    stats["s1_calls"] = run["decisions"]
    stats["escalations"] = run.get("escalations", 0)
    stats["s1_in"] = run["tokens"]["input"]
    stats["s1_out"] = run["tokens"]["output"]
    stats["model_ms"] += run["timingsMs"]["decide"]
    stats["run_outcome"] = run["outcome"]
    stats["run_last"] = run.get("lastDecision")
    if run["outcome"] != "completed":
        stats["fallback"] = True
        luna_loop(mcp, tab, journey, stats)


def measure(mcp, name, approach):
    journey = JOURNEYS[name]
    stats = {"journey": name, "approach": approach, "calls": 0, "in": 0, "out": 0, "model_ms": 0}
    tab = mcp.call("edge_open", url=journey["url"])["tab"]
    started = time.time()
    try:
        if approach == "luna-only":
            luna_loop(mcp, tab, journey, stats)
        else:
            # "plan+system1" (default model, Luna escalation) or "plan:<model>:<escalate>"
            _, model, escalate = (approach.split(":") + [None, None])[:3] if ":" in approach else (None, None, None)
            plan_and_run(mcp, tab, journey, stats, model, escalate)
    except Exception as error:  # noqa: BLE001 - a benchmark records failures instead of stopping
        stats["error"] = str(error)[:300]
    stats["wall_ms"] = int((time.time() - started) * 1000)
    time.sleep(0.5)
    title, text = page_text(tab)
    stats["success"] = bool(journey["check"](title, text))
    stats["final_title"] = title[:80]
    if not stats["success"]:
        stats["final_text"] = text[:600]
    mcp.call("edge_close", tab=tab)
    return stats


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--reps", type=int, default=1)
    parser.add_argument("--only", default=",".join(JOURNEYS))
    parser.add_argument("--out", default="bench-results.json")
    parser.add_argument("--approaches", default="plan+system1,luna-only",
                        help="comma list: plan+system1, luna-only, plan:<model>:<escalate> (e.g. plan:microsoft-decision-1:none)")
    args = parser.parse_args()
    mcp = Mcp()
    mcp.call("edge_start", visible=False)
    results = []
    try:
        for rep in range(args.reps):
            for name in args.only.split(","):
                for approach in args.approaches.split(","):
                    stats = measure(mcp, name, approach)
                    stats["rep"] = rep + 1
                    results.append(stats)
                    print(json.dumps({k: stats.get(k) for k in (
                        "journey", "approach", "success", "wall_ms", "model_ms", "calls", "in", "out", "s1_calls",
                        "s1_in", "s1_out", "escalations", "run_outcome", "fallback", "error")}), flush=True)
    finally:
        mcp.close()
        with open(args.out, "w", encoding="utf-8") as handle:
            json.dump(results, handle, indent=2)


TOKEN = token()
if __name__ == "__main__":
    sys.exit(main())
