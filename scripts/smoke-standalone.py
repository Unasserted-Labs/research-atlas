#!/usr/bin/env python3
"""Exercise the published executable without its publish directory, SDK, or Node."""

import argparse
from contextlib import contextmanager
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


def request(base, path, *, data=None, method=None):
    headers = {}
    body = None
    if data is not None:
        body = json.dumps(data).encode("utf-8")
        headers["Content-Type"] = "application/json"
    with urllib.request.build_opener(urllib.request.ProxyHandler({})).open(urllib.request.Request(base + path, body, headers, method=method), timeout=10) as response:
        return response.read(), response.headers.get("Content-Type", "")


def wait_ready(process, base):
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError(f"Standalone executable exited with code {process.returncode} before becoming ready.")
        try:
            payload, _ = request(base, "/api/projects")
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


@contextmanager
def mcp(executable, environment, grant, output, local=False):
    """Talk to the packaged project MCP server from the matching source checkout."""
    if local:
        assert Path(grant["command"]).resolve() == executable.resolve()
        assert grant["args"][0] == "--local-mcp"
        command, cwd = [grant["command"], *grant["args"]], grant["cwd"]
        environment = {**environment, **grant["env"]}
    else:
        command, cwd = [str(executable), "--project-mcp"], grant["project"]["root"]
        environment = {**environment, "ATLAS_AGENT_URL": grant["agentUrl"], "ATLAS_PROJECT_TOKEN": grant["token"]}
    process = subprocess.Popen(command, env=environment, cwd=cwd,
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
        assert initialized["serverInfo"]["name"] == "atlas-project"
        send({"jsonrpc": "2.0", "method": "notifications/initialized"})
        names = {tool["name"] for tool in call(2, "tools/list", {})["tools"]}
        assert names == {"atlas_context", "atlas_search", "atlas_inspect", "atlas_contribute", "atlas_history"}
        identifier = 2

        def tool(name, denied=False, **arguments):
            nonlocal identifier
            identifier += 1
            result = call(identifier, "tools/call", {"name": name, "arguments": arguments})
            if denied:
                assert result.get("isError"), f"Expected the project server to deny {name}."
                return
            assert not result.get("isError"), result["content"][0]["text"]
            return json.loads(result["content"][0]["text"])

        yield tool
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
    if not __debug__:
        parser.error("Enable Python assertions to run the smoke test.")
    source = args.executable.resolve(strict=True)

    with tempfile.TemporaryDirectory(prefix="atlas-standalone-smoke-") as temporary:
        directory = Path(temporary).resolve()
        install = directory / "ATLAS install"
        install.mkdir()
        executable = install / source.name
        shutil.copy2(source, executable)
        shutil.copytree(source.parent / "atlas-git", install / "atlas-git", symlinks=True)
        # Only the test harness uses the machine's Git to prepare and inspect the fixture.
        system_git = shutil.which("git")
        assert system_git
        private_path = directory / "empty-path"
        private_path.mkdir()
        executable.chmod(executable.stat().st_mode | 0o100)
        def installation_files():
            return {file: file.lstat().st_mtime_ns for file in install.rglob("*")}

        installed = installation_files()
        data_dir = directory / "data"
        data_dir.mkdir()
        original = data_dir / "atlas.db"
        original.write_bytes(b"untouched")
        older = data_dir / "specialists-v2"
        older.mkdir()
        (older / "projects").mkdir()
        old_registry = older / "projects" / "bindings.json"
        old_registry.write_text("invalid legacy data must stay untouched")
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
            "PATH": str(private_path if os.name != "nt" else Path(os.environ["SystemRoot"]) / "System32"),
            "GIT_CONFIG_NOSYSTEM": "1",
            "GIT_CONFIG_GLOBAL": os.devnull,
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
            "DOTNET_BUNDLE_EXTRACT_BASE_DIR": str(directory / "native-cache"),
            "Integrations__AgentPort": str(agent_port),
        })

        assert not any(shutil.which(tool, path=environment["PATH"]) for tool in ("node", "dotnet", "git"))

        def git(cwd, *args):
            return subprocess.check_output([system_git, *args], cwd=cwd, env={**environment, "PATH": os.environ["PATH"]}, text=True, timeout=20).strip()

        root = directory / "source with spaces"
        git(directory, "init", "-q", "-b", "main", str(root))
        git(root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.org", "commit", "-qm", "start", "--allow-empty")
        revision = git(root, "rev-parse", "HEAD")
        (root / "untracked.txt").write_text("Leave this alone.")
        before = git(root, "status", "--porcelain")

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
                    assert not json.loads(request(base, "/api/projects")[0])["projects"]
                    setup = json.loads(request(base, "/api/projects", data={"name": "Fixture", "root": str(root)})[0])
                    owner = "/api/projects/" + setup["project"]["id"]
                    failure = dict(expectedHead="empty", retryKey="initial", changes=[{
                        "specialist": "Fluids", "kind": "failure", "text": "Uncapped demand creates mass.",
                        "basis": "Transferring 5 from 3 left 0 and credited 5.", "appliesWhen": "Demand exceeds supply",
                        "check": "Assert total after transfer is 3."}])
                    with mcp(executable, environment, setup, output) as tool:
                        assert not tool("atlas_context")["writable"]
                        tool("atlas_contribute", denied=True, **failure)
                        request(base, owner + "/options", data={"writable": True})
                        first = tool("atlas_contribute", **failure)["head"]
                        item, = tool("atlas_search", query="uncapped")["records"]
                        assert tool("atlas_inspect", id=item["id"])["records"][0]["check"] == failure["changes"][0]["check"]
                        correction = dict(expectedHead=first, retryKey="revision", changes=[{
                            "specialist": "Fluids", "kind": "correction", "text": "Cap the shared transfer.",
                            "supersedes": item["id"], "basis": "This case now totals 3."}])
                        second = tool("atlas_contribute", **correction)["head"]
                        assert second != first
                        assert tool("atlas_search", query="uncapped")["records"][0]["kind"] == "correction"
                        assert not tool("atlas_search", query="typography")["records"]
                        assert tool("atlas_inspect", specialist="Fluids", pin=first)["records"][0]["kind"] == "failure"
                    expertise = Path(json.loads(request(base, owner + "/open", data={})[0])["repositoryPath"])
                    assert expertise.is_relative_to(data_dir / "expertise")
                    assert git(expertise, "rev-parse", "main") == second
                    assert git(expertise, "rev-parse", "main^") == first
                finally:
                    stop(process)

            with log.open("ab") as output:
                process = start(output)
                try:
                    wait_ready(process, base)
                    with mcp(executable, environment, setup, output) as tool:
                        assert tool("atlas_contribute", **correction)["head"] == second
                        assert tool("atlas_context")["head"] == second
                        assert first in json.dumps(tool("atlas_history"))
                        request(base, owner + "/rotate", data={})
                        tool("atlas_context", denied=True)
                    assert original.read_bytes() == b"untouched"
                    assert old_registry.read_text() == "invalid legacy data must stay untouched"
                    assert git(root, "rev-parse", "HEAD") == revision
                    assert git(root, "status", "--porcelain") == before
                    assert (root / "untracked.txt").read_text() == "Leave this alone."
                    for retired in ("/api/library", "/api/connections", owner + "/timeline"):
                        try:
                            request(base, retired)
                            raise AssertionError(f"Unexpected route {retired}")
                        except urllib.error.HTTPError as e:
                            assert e.code == 404
                finally:
                    stop(process)
            plain = directory / "Plain project"
            plain.mkdir()
            direct = json.loads(subprocess.check_output(
                [str(executable), "init", "--write", "--data-dir", str(directory / "plain-data")],
                cwd=plain, env=environment, timeout=30))
            with log.open("ab") as output, mcp(executable, environment, direct, output, local=True) as tool:
                initial = tool("atlas_contribute", **failure)["head"]
                assert tool("atlas_context")["head"] == initial
            assert not list(plain.iterdir()), "ATLAS wrote to the selected folder"
            # Exercise the generated direct configuration with both listeners stopped.
            local = json.loads(subprocess.check_output(
                [str(executable), "init", "--from", str(expertise), "--data-dir", str(directory / "direct")],
                cwd=root, env=environment, timeout=30))
            with log.open("ab") as output, mcp(executable, environment, local, output, local=True) as tool:
                brief = tool("atlas_context", task="How do we avoid uncapped demand?", budget=256)
                assert brief["head"] == second and not brief["writable"]
                assert brief["records"][0]["kind"] == "correction"
                tool("atlas_contribute", denied=True, **correction)
            assert git(root, "status", "--porcelain") == before
        except BaseException:
            if log.exists():
                print(log.read_text(encoding="utf-8", errors="replace")[-12000:])
            raise

        assert installation_files() == installed, "The app wrote runtime data beside its executable."
        print("PASS: packaged UI and project MCP, real Git history, pinned reads, corrections, restart, "
              "retry, permissions and token rotation without system Git, SDK or Node.")


if __name__ == "__main__":
    main()
