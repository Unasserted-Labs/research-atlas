#!/usr/bin/env python3
"""Exercise the published executable without its publish directory, SDK, or Node."""

import argparse
import json
import os
from pathlib import Path
import re
import queue
import shutil
import socket
import subprocess
import tempfile
import threading
import time
import urllib.error
import urllib.request


def free_port():
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        return listener.getsockname()[1]


def request(base, path, *, data=None, workspace=None, method=None):
    headers = {}
    if workspace:
        headers["X-Atlas-Workspace"] = workspace
    body = None
    if data is not None:
        body = json.dumps(data).encode("utf-8")
        headers["Content-Type"] = "application/json"
    with urllib.request.urlopen(urllib.request.Request(base + path, body, headers, method=method), timeout=10) as response:
        return response.read(), response.headers.get("Content-Type", "")


def wait_ready(process, base):
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError(f"Standalone executable exited with code {process.returncode} before becoming ready.")
        try:
            payload, _ = request(base, "/api/workspaces")
            json.loads(payload)
            return
        except (OSError, ValueError, urllib.error.URLError):
            time.sleep(0.2)
    raise RuntimeError("Standalone executable did not become ready within 60 seconds.")


def stop(process):
    if process.poll() is not None:
        return
    process.terminate()
    try:
        process.wait(timeout=10)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait(timeout=10)


def check_mcp(executable, environment, grant, workspace, base, output):
    """Use the published stdio server and real loopback grant surface."""
    configured = grant["configuration"]["mcpServers"]["researchAtlas"]
    environment = {**environment, **configured["env"]}
    process = subprocess.Popen([str(executable), "--mcp"], env=environment,
                               stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=output,
                               text=True, encoding="utf-8", bufsize=1)
    lines = queue.Queue()

    def collect():
        for line in process.stdout:
            lines.put(line)
        lines.put(None)

    threading.Thread(target=collect, daemon=True).start()

    def send(message):
        process.stdin.write(json.dumps(message) + "\n")
        process.stdin.flush()

    def call(identifier, method, params):
        send({"jsonrpc": "2.0", "id": identifier, "method": method, "params": params})
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            try:
                line = lines.get(timeout=max(0.01, deadline - time.monotonic()))
            except queue.Empty as error:
                raise RuntimeError(f"MCP {method} timed out.") from error
            if line is None:
                raise RuntimeError(f"MCP exited while waiting for {method}.")
            message = json.loads(line)  # stdout must contain protocol messages only.
            if message.get("id") == identifier:
                assert "error" not in message, f"MCP {method} returned a protocol error."
                return message["result"]
        raise RuntimeError(f"MCP {method} timed out.")

    try:
        initialized = call(1, "initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
            "clientInfo": {"name": "atlas-packaged-smoke", "version": "1.0"}})
        assert initialized["serverInfo"]["name"] == "research-atlas"
        send({"jsonrpc": "2.0", "method": "notifications/initialized"})
        tools = call(2, "tools/list", {})["tools"]
        names = {tool["name"] for tool in tools}
        assert {"atlas_consult", "atlas_context", "atlas_specialists", "atlas_learn", "atlas_remember", "atlas_specialist_status"} <= names
        assert {"get_research", "get_citation", "request_investigation", "get_request"} <= names
        assert not any("approve" in name or "provider" in name or "grant" in name for name in names)
        research = call(3, "tools/call", {"name": "get_research", "arguments": {}})
        assert not research.get("isError") and workspace["rootNodeId"] in json.dumps(research)
        denied = call(4, "tools/call", {"name": "request_investigation", "arguments": {
            "idempotencyKey": "packaged-read-only", "title": "Evidence quality",
            "question": "How should source provenance be recorded?", "rationale": "Exercise the read-only grant boundary."}})
        assert denied.get("isError"), "A read-only MCP grant submitted research."
        specialist_denied = call(6, "tools/call", {"name": "atlas_context", "arguments": {"task": "private expertise"}})
        assert specialist_denied.get("isError"), "A workspace-scoped MCP grant obtained installation-wide specialist data."
        request(base, f'/api/integrations/grants/{grant["grant"]["id"]}', method="PATCH",
                data={"capabilities": ["read", "readSpecialists"]}, workspace=workspace["id"])
        context = call(8, "tools/call", {"name": "atlas_context", "arguments": {"task": "chunked solver"}})
        assert not context.get("isError") and "synthetic benchmark" in json.dumps(context)
        denied = call(9, "tools/call", {"name": "atlas_learn", "arguments": {
            "question": "chunked solver", "specialistName": "Solver", "idempotencyKey": "read-only"}})
        assert denied.get("isError"), "A read-only MCP grant started specialist research."
        request(base, f'/api/integrations/grants/{grant["grant"]["id"]}/revoke', data={}, workspace=workspace["id"])
        revoked = call(5, "tools/call", {"name": "get_research", "arguments": {}})
        assert revoked.get("isError"), "The MCP adapter used a revoked grant."
    finally:
        process.stdin.close()
        try:
            process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            stop(process)
        process.stdout.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    args = parser.parse_args()
    source = args.executable.resolve(strict=True)

    with tempfile.TemporaryDirectory(prefix="atlas-standalone-smoke-") as temporary:
        directory = Path(temporary)
        install = directory / "install"
        install.mkdir()
        executable = install / source.name
        shutil.copy2(source, executable)
        executable.chmod(executable.stat().st_mode | 0o100)
        data_dir = directory / "research"
        log = directory / "host.log"
        port = free_port()
        agent_port = free_port()
        while agent_port == port:
            agent_port = free_port()
        base = f"http://127.0.0.1:{port}"
        environment = dict(os.environ)
        for key in list(environment):
            if key.upper().startswith(("DOTNET_ROOT", "ASPNETCORE_URLS", "ASPNETCORE_HTTP_PORTS", "ASPNETCORE_HTTPS_PORTS")):
                environment.pop(key)
        environment.update({
            "PATH": str(install),
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
            "DOTNET_BUNDLE_EXTRACT_BASE_DIR": str(directory / "native-cache"),
            "Research__Provider": "demo",
            "Research__DataPath": str(data_dir / "provider"),
            "OpenAI__ApiKey": "",
            "OPENAI_API_KEY": "",
            "Omnigraph__Url": "",
            "Integrations__AgentPort": str(agent_port),
        })

        def start(output):
            return subprocess.Popen(
                [str(executable), "--service", "--port", str(port), "--data-dir", str(data_dir)],
                cwd=install, env=environment, stdout=output, stderr=subprocess.STDOUT,
            )

        try:
            with log.open("wb") as output:
                process = start(output)
                try:
                    wait_ready(process, base)
                    html, content_type = request(base, "/")
                    assert "text/html" in content_type, f"Unexpected document content type: {content_type}"
                    document = html.decode("utf-8")
                    assert 'id="root"' in document, "The embedded React document is missing."
                    asset = re.search(r'(?:src|href)="(/assets/[^\"]+\.js)"', document)
                    assert asset, "The document does not reference an embedded JavaScript asset."
                    javascript, asset_type = request(base, asset.group(1))
                    assert javascript and "javascript" in asset_type, "The embedded JavaScript asset was not served."
                    report = {"text": "synthetic benchmark for a chunked solver", "mode": "remember",
                              "specialist": "Chunked solver", "idempotencyKey": "packaged-report"}
                    saved, _ = request(base, "/api/library/turns", data=report)
                    snapshot = json.loads(saved)["result"]["published"]["id"]
                    payload, _ = request(base, "/api/workspaces", data={"name": "Standalone verification", "seedExample": False})
                    workspace = json.loads(payload)
                    state, _ = request(base, "/api/state", workspace=workspace["id"])
                    assert json.loads(state)["workspace"]["name"] == "Standalone verification"
                    payload, _ = request(base, "/api/integrations/grants", workspace=workspace["id"], data={
                        "name": "Packaged MCP verification", "scopeNodeId": workspace["rootNodeId"], "capabilities": ["read"]})
                    grant = json.loads(payload)
                    check_mcp(executable, environment, grant, workspace, base, output)
                finally:
                    stop(process)

            # A second start with the same data directory must retain accepted research.
            with log.open("ab") as output:
                process = start(output)
                try:
                    wait_ready(process, base)
                    state, _ = request(base, "/api/state", workspace=workspace["id"])
                    assert json.loads(state)["workspace"]["rootNodeId"] == workspace["rootNodeId"]
                    repeated, _ = request(base, "/api/library/turns", data=report)
                    assert json.loads(repeated)["result"]["published"]["id"] == snapshot
                    history, _ = request(base, "/api/library/snapshot/" + snapshot)
                    assert json.loads(history)["history"] == [snapshot]
                finally:
                    stop(process)
        except BaseException:
            if log.exists():
                print(log.read_text(encoding="utf-8", errors="replace")[-12000:])
            raise

        assert list(install.iterdir()) == [executable], "The app wrote runtime data beside its executable."
        print("PASS: isolated executable serves embedded UI/API, preserves workspace and specialist history across restarts, and runs MCP stdio with enforced read-only and revocation checks, without SDK or Node on PATH.")


if __name__ == "__main__":
    main()
