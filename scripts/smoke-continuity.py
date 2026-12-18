#!/usr/bin/env python3
"""Exercise the project hooks and stdio tools with two scripted Codex processes.

Run after dotnet build src/Atlas.Api. Requires Python 3.10+, git, dotnet and a
Codex CLI with hooks/list. No model account or tokens. This checks delivery only.
Run the separate live Desktop pilot to assess autonomous tool use.
"""

import http.server
import json
import os
from pathlib import Path
import re
import shlex
import shutil
import socket
import subprocess
import tempfile
import traceback
import threading
import time
import urllib.request


FIRST = "Correction for editor navigation. Use indigo tabs, never a sidebar."
NEXT = "Continue designing editor navigation."
ANSWER = "Recorded the choice."
DLL = Path(__file__).resolve().parents[1] / "src/Atlas.Api/bin/Debug/net10.0/Atlas.Api.dll"


class Responses(http.server.BaseHTTPRequestHandler):
    """Supply the exact model actions so an unexpected request fails the smoke."""

    def log_message(self, *_):
        pass

    def do_POST(self):
        if self.path != "/v1/responses" or self.headers.get("Authorization"):
            self.send_error(400)
            return
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        try:
            item = next(self.server.steps)(request)
        except (AssertionError, StopIteration, KeyError, IndexError, ValueError):
            traceback.print_exc()
            self.send_error(400)
            return
        response = {"id": "resp_fixture", "object": "response", "status": "in_progress", "output": []}
        events = [
            {"type": "response.created", "response": response},
            {"type": "response.output_item.done", "output_index": 0, "item": item},
            {"type": "response.completed", "response": dict(response, status="completed", output=[item])},
        ]
        body = "".join("data: " + json.dumps(e) + "\n\n" for e in events).encode()
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


def message(text):
    return {"type": "message", "id": "msg_fixture", "role": "assistant", "status": "completed",
            "content": [{"type": "output_text", "text": text, "annotations": []}]}


def handle(request):
    instructions = " ".join(c["text"] for m in request["input"] if m.get("role") == "developer"
                            for c in m["content"] if "ATLAS handle" in c.get("text", ""))
    assert "atlas_context" in instructions and FIRST not in instructions and ANSWER not in instructions
    return re.findall(r'ATLAS handle "([0-9a-f]{32})"', instructions)[-1]


def call(request, tool, **arguments):
    call = {"type": "function_call", "id": "fc_" + tool, "call_id": "call_" + tool,
            "arguments": json.dumps(arguments)}
    if any(t.get("name") == "mcp__atlas_project" for t in request["tools"]):
        return dict(call, namespace="mcp__atlas_project", name=tool)
    return dict(call, name="mcp__atlas_project__" + tool)


def result(request, tool):
    block, = [m for m in request["input"] if m["type"] == "function_call_output" and m["call_id"] == "call_" + tool]
    return json.dumps(block["output"])


def session_steps():
    # These calls are deliberately scripted. No actual agent makes a retrieval or checkpoint decision.
    handles = []

    def open_brief(request):
        handles.append(handle(request))
        assert len(set(handles)) == len(handles)
        if len(handles) == 2:
            visible = json.dumps(request["input"])
            assert NEXT in visible and "indigo" not in visible and ANSWER not in visible
        return call(request, "atlas_context", task="editor navigation", handle=handles[-1])

    def checkpoint(request):
        assert "empty" in result(request, "atlas_context")
        return call(request, "atlas_contribute", handle=handles[-1], expectedHead="empty", retryKey="fixture-editor",
                    changes=[{"specialist": "Editor", "kind": "decision", "text": FIRST, "basis": "User correction"}])

    def saved(request):
        assert "head" in result(request, "atlas_contribute")
        return message(ANSWER)

    def verify(request):
        brief = result(request, "atlas_context")
        assert "Editor" in brief
        return call(request, "atlas_search", handle=handles[-1], query="navigation")

    def inspect(request):
        assert "indigo" in result(request, "atlas_search")
        return call(request, "atlas_inspect", handle=handles[-1], specialist="Editor")

    def complete(request):
        assert "User correction" in result(request, "atlas_inspect")
        return message("Use indigo tabs.")

    return iter([open_brief, checkpoint, saved, open_brief, verify, inspect, complete])


def trust_fixture_hooks(repo, env, command):
    """Inspect the temporary hook definitions, then trust only their exact hashes."""
    home = Path(env["CODEX_HOME"])
    path = repo / ".codex" / "config.toml"
    events = ["SessionStart", "UserPromptSubmit", "Stop", "Interrupt"]
    with path.open("a") as config:
        for event in events:
            print(f'[[hooks.{event}]]\n[[hooks.{event}.hooks]]\ntype = "command"\ncommand = {json.dumps(command)}\ntimeout = 6', file=config)
    with subprocess.Popen(["codex", "app-server"], cwd=repo, env=env,
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as server:
        timer = threading.Timer(15, server.kill)
        timer.start()
        try:
            def call(i, method, params):
                print(json.dumps({"method": method, "id": i, "params": params}), file=server.stdin, flush=True)
                for line in server.stdout:
                    response = json.loads(line)
                    if response.get("id") == i:
                        return response["result"]
                raise RuntimeError("Codex app-server closed before answering " + method)

            call(1, "initialize", {"clientInfo": {"name": "atlas_fixture", "version": "1"},
                                   "capabilities": {"experimentalApi": True}})
            print('{"method":"initialized"}', file=server.stdin, flush=True)
            hooks = call(2, "hooks/list", {"cwds": [str(repo)]})["data"][0]["hooks"]
        finally:
            timer.cancel()
            server.terminate()

    if len(hooks) != len(events) or any(Path(h["sourcePath"]) != path or h["command"] != command for h in hooks):
        raise RuntimeError("Expected only the generated fixture hooks.")
    with (home / "config.toml").open("a") as config:
        for h in hooks:
            print(f'[hooks.state.{json.dumps(h["key"])}]\ntrusted_hash={json.dumps(h["currentHash"])}', file=config)


def exercise(tmp, base, env, model, dotnet):
    def api(path, data=None):
        body = json.dumps(data).encode() if data else None
        req = urllib.request.Request(base + path, body, {"Content-Type": "application/json"})
        with urllib.request.build_opener(urllib.request.ProxyHandler({})).open(req, timeout=45) as response:
            return json.load(response)

    repo = tmp / "project"
    subprocess.run(["git", "init", "-q", repo], check=True, env=env)
    grant = api("/api/projects", {"name": "Fixture", "root": str(repo)})
    api(f'/api/projects/{grant["project"]["id"]}/options', {"writable": True})
    env.update(ATLAS_AGENT_URL=grant["agentUrl"], ATLAS_PROJECT_TOKEN=grant["token"])
    config = Path(env["CODEX_HOME"]) / "config.toml"
    config.write_text(f"""
project_doc_max_bytes=0
model_provider="fixture"
model="fixture"
web_search="disabled"
[analytics]
enabled=false
[model_providers.fixture]
name="Fixture"
base_url="http://127.0.0.1:{model.server_port}/v1"
wire_api="responses"
request_max_retries=0
stream_max_retries=0
[projects.{json.dumps(str(repo))}]
trust_level="trusted"
""")
    (repo / ".codex").mkdir()
    (repo / ".codex" / "config.toml").write_text(f"""
[mcp_servers.atlas_project]
# Require readiness for the scripted fixture only. Real work must continue through an outage.
startup_timeout_sec=30
required=true
command={json.dumps(dotnet)}
cwd={json.dumps(str(repo))}
args={json.dumps([str(DLL), "--project-mcp"])}
env_vars=["ATLAS_PROJECT_TOKEN", "ATLAS_AGENT_URL"]
""")
    trust_fixture_hooks(repo, env, shlex.join([dotnet, str(DLL), "--codex-hook"]))
    model.steps = session_steps()
    threading.Thread(target=model.serve_forever, daemon=True).start()
    try:
        for prompt in [FIRST, NEXT]:
            subprocess.run(["codex", "exec", "--json", "--sandbox", "read-only", prompt], env=env, cwd=repo,
                           stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, check=True, timeout=75)
    finally:
        model.shutdown()
    assert next(model.steps, None) is None
    health = api(f'/api/projects/{grant["project"]["id"]}/open', {"limit": 3})["health"]
    assert health["lastHint"] and health["lastOpen"] and health["lastCheckpoint"]
    print("PASS: distinct hook handles, a project checkpoint and targeted reads over stdio.")


def main():
    dotnet = shutil.which("dotnet")
    if not __debug__ or os.name != "posix" or not DLL.is_file() or not dotnet:
        raise SystemExit("Requires POSIX, assertions enabled, dotnet and a Debug build of Atlas.Api.")
    with tempfile.TemporaryDirectory() as directory, http.server.HTTPServer(("127.0.0.1", 0), Responses) as model:
        tmp = Path(directory).resolve()
        (tmp / ".codex").mkdir()
        env = {"HOME": str(tmp), "CODEX_HOME": str(tmp / ".codex"), "PATH": os.environ["PATH"],
               "DOTNET_PROCESSOR_COUNT": "2", "LANG": "C.UTF-8", "SHELL": "/bin/sh", "Integrations__AgentPort": "0"}
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            port = sock.getsockname()[1]
        with subprocess.Popen([dotnet, DLL, "--service", "--port", str(port), "--data-dir", tmp / "data"],
                              cwd=tmp, env=env, stdout=subprocess.DEVNULL) as atlas:
            try:
                for _ in range(450):
                    if atlas.poll() is not None:
                        raise RuntimeError("ATLAS failed to start.")
                    with socket.socket() as sock:
                        if sock.connect_ex(("127.0.0.1", port)) == 0:
                            break
                    time.sleep(0.1)
                else:
                    raise TimeoutError("ATLAS did not become ready.")
                exercise(tmp, f"http://127.0.0.1:{port}", env, model, dotnet)
            finally:
                atlas.terminate()


if __name__ == "__main__":
    main()
