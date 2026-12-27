"""Isolated macOS probe. No real model endpoint, provider key or Codex profile."""
import argparse
import contextlib
import http.client
import http.server
import json
import os
from pathlib import Path
import plistlib
import select
import shutil
import signal
import socket
import subprocess
import sys
import tempfile
import threading
import time
import uuid

HERE = Path(__file__).resolve().parent


def build(root):
    bundle = root / "build" / "AMI Probe.app"
    contents = bundle / "Contents"
    binary = contents / "MacOS" / "AMIProbe"
    service = contents / "Resources" / "Service"
    service.mkdir(parents=True)
    binary.parent.mkdir()
    icon = contents / "Resources" / "AMI.icns"
    source = HERE.parents[1] / "docs" / "AMI-monochrome-v3.svg"
    subprocess.run(["/usr/bin/sips", "-s", "format", "icns", source, "--out", icon], check=True)
    plist = dict(CFBundleIconFile=icon.name,
                 CFBundleExecutable=binary.name, CFBundleName="AMI Probe",
                 CFBundleIdentifier="local.ami.probe.p" + uuid.uuid4().hex,
                 CFBundlePackageType="APPL", CFBundleVersion="22", LSUIElement=True)
    (contents / "Info.plist").write_bytes(plistlib.dumps(plist))
    subprocess.run(["dotnet", "publish", "Probe.csproj", "-c", "Release", "--nologo",
                    "-o", service], cwd=HERE, check=True)
    subprocess.run(["swiftc", "-emit-library", "FixtureVault.swift", "-o",
                    service / "libFixtureVault.dylib"], cwd=HERE, check=True)
    subprocess.run(["swiftc", "main.swift", "-o", binary], cwd=HERE, check=True)
    subprocess.run(["codesign", "--sign", "-", "--force", bundle], check=True)
    installed = root / "Applications" / bundle.name
    shutil.copytree(bundle, installed)
    subprocess.run(["codesign", "--verify", "--strict", installed], check=True)
    return installed / binary.relative_to(bundle)


class Mock(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        assert self.rfile.read(int(self.headers["Content-Length"])) == b"17+26"
        self.server.calls.append((self.path, self.headers["Authorization"]))
        if self.server.mode == "hold":
            self.server.waiting.set()
            self.connection.settimeout(6)
            try:
                if not self.connection.recv(1):
                    self.server.cancelled.set()
            except ConnectionResetError:
                self.server.cancelled.set()
            return
        if self.server.mode == "timeout":
            time.sleep(4)
            return
        self.send_response(503 if self.server.mode == "unavailable" else 200)
        self.end_headers()
        self.wfile.write(b"43")

    def do_GET(self):
        self.server.calls.append(("unexpected", None))
        self.send_response(200)
        self.end_headers()
        self.wfile.write(b'{"state":"ready","version":"0.2.0-probe.22"}')


@contextlib.contextmanager
def listener():
    with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Mock) as server:
        server.calls = []
        server.mode = "ready"
        server.waiting = threading.Event()
        server.cancelled = threading.Event()
        thread = threading.Thread(target=server.serve_forever, args=(0.05,), daemon=True)
        thread.start()
        try:
            yield server
        finally:
            server.shutdown()
            thread.join()


def available_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def check_free(port):
    with socket.socket() as sock:
        sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        sock.bind(("127.0.0.1", port))


@contextlib.contextmanager
def app(exe, folder, port, mock, show=False):
    folder.mkdir(mode=0o700, exist_ok=True)
    args = [exe, str(port), str(mock)] + (["--show"] if show else [])
    env = dict(HOME=str(folder), CFFIXED_USER_HOME=str(folder), TMPDIR=str(folder) + "/",
               PATH="/usr/bin:/bin", DOTNET_ROOT=str(Path(shutil.which("dotnet")).resolve().parent),
               DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1")
    with subprocess.Popen(args, cwd=folder, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          bufsize=0) as proc:
        def receive(cmd=None, event="status"):
            if cmd:
                proc.stdin.write((cmd + "\n").encode())
            if not select.select([proc.stdout], [], [], 15)[0]:
                raise TimeoutError(cmd or "start")
            line = proc.stdout.readline()
            if not line:
                raise RuntimeError("app terminated", proc.poll())
            result = json.loads(line)
            assert result["event"] == event, (event, result["event"])
            return result
        try:
            yield receive, proc
        finally:
            if proc.poll() is None:
                proc.stdin.close()
                try:
                    proc.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    proc.terminate()
                    proc.wait(timeout=5)


def quit_app(receive, proc, expected=0):
    event = receive("quit", "terminated")
    assert event["childExit"] == expected, event
    assert proc.wait(timeout=5) == 0


def capture(receive, folder, output, name):
    if output is not None:
        receive("capture", "capture")
        target = output / (name + ".png")
        with target.open("xb") as file:
            file.write((folder / "panel.png").read_bytes())


def ask(folder, port, model="cloud-708", effort="none", expected=200, suffix="/responses"):
    path = folder / "route"
    assert path.stat().st_mode & 0o777 == 0o600
    route = "/" + path.read_text().strip() + "/v1"
    body = json.dumps(dict(model=model, effort=effort, input="17+26"))
    with contextlib.closing(http.client.HTTPConnection("127.0.0.1", port, timeout=6)) as client:
        client.request("POST", route + suffix, body, {"Content-Type": "application/json"})
        reply = client.getresponse()
        assert reply.status == expected, (reply.status, expected)
        payload = reply.read()
        if expected == 200:
            assert json.loads(payload)["answer"] == 43
            return json.loads(payload)["instance"]


def quit_during_stream(folder, port, receive, proc, mock):
    mock.mode = "hold"
    route = "/" + (folder / "route").read_text().strip() + "/v1/responses"
    body = json.dumps(dict(model="sber-37", effort="none", input="17+26", stream=True))
    with contextlib.closing(http.client.HTTPConnection("127.0.0.1", port, timeout=8)) as client:
        started = time.monotonic()
        client.request("POST", route, body, {"Content-Type": "application/json"})
        reply = client.getresponse()
        assert reply.status == 200 and reply.readline() == b"data: start\n" and reply.readline() == b"\n"
        assert mock.waiting.wait(2)
        quit_app(receive, proc)
        assert mock.cancelled.wait(2)
        elapsed = time.monotonic() - started
        assert elapsed < 2, "cannot distinguish cancellation from the 3 s upstream timeout"
        try:
            reply.read()
        except http.client.IncompleteRead as cut:
            assert not cut.partial
        except ConnectionResetError:
            pass
        else:
            raise AssertionError("interrupted stream ended normally")
    print(f"exit during stream: connection closed in {elapsed:.3f} s, no completion", flush=True)


def check(exe, root, output):
    folder = root / "user"
    port = available_port()
    with listener() as mock, app(exe, folder, port, mock.server_port) as (receive, proc):
        initial = receive()
        print("startup", initial["state"], initial["version"], initial["title"], flush=True)
        assert initial["state"] == "ready" and initial["version"] == "0.2.0-probe.22"
        assert initial["visible"] and initial["menu"] and initial["permissionsOff"]
        assert initial["pid"] > 1 and initial["pid"] != proc.pid and not mock.calls
        catalog = initial["models"]
        assert [item["slug"] for item in catalog] == ["cloud-708", "sber-708", "sber-37"]
        assert len({item["display_name"] for item in catalog}) == 3
        capture(receive, folder, output, "first")
        auth = receive("auth", "authentication")
        assert not auth["verified"] and not auth["opened"]
        print("LocalAuthentication", auth, flush=True)
        with app(exe, folder, port, mock.server_port) as (second, duplicate):
            assert second()["state"] == "occupied"
            quit_app(second, duplicate, 3)
        assert not receive("close", "closed")["visible"]
        ask(folder, port, "unknown", expected=400)
        ask(folder, port, effort="high", expected=400)
        ask(folder, port, suffix="/quit", expected=404)
        assert not mock.calls
        for model in ["cloud-708", "cloud-708", "sber-708", "sber-37"]:
            assert ask(folder, port, model) == initial["instance"]
        assert not receive("status")["visible"]
        again = receive("reopen")
        assert again["visible"] and again["last"] == "answered"
        assert again["instance"] == initial["instance"] and again["pid"] == initial["pid"]
        print("window closed → four answers → same instance via menu", flush=True)
        assert receive("replace")["state"] == "changed"
        ask(folder, port)
        ask(folder, port, "sber-708")
        assert [path for path, _ in mock.calls] == ["/fixture/" + x for x in "112212"]
        a, b, c, d, e, f = [token for _, token in mock.calls]
        assert a == b and c == d == f and len({a, c, e}) == 3
        assert receive("lock")["state"] == "changed"
        ask(folder, port, expected=503)
        assert len(mock.calls) == 6 and receive("status")["last"] == "key_unavailable"
        print("Keychain: separate reads, replace, locked without send", flush=True)
        quit_app(receive, proc)
    check_free(port)
    with listener() as offline:
        offline.mode = "unavailable"
        with app(exe, folder, port, offline.server_port) as (receive, proc):
            restarted = receive()
            assert restarted["instance"] != initial["instance"]
            assert not receive("close", "closed")["visible"]
            ask(folder, port, expected=502)
            status = receive("reopen")
            assert status["state"] == "ready" and status["last"] == "unavailable"
            capture(receive, folder, output, "offline")
            offline.mode = "timeout"
            ask(folder, port, expected=504)
            assert receive("status")["last"] == "unavailable"
            offline.mode = "ready"
            assert ask(folder, port) == restarted["instance"]
            assert receive("status")["last"] == "answered"
            quit_during_stream(folder, port, receive, proc, offline)
    check_free(port)
    print("restart, provider offline, service ready, port released", flush=True)
    other = root / "conflict"
    with listener() as foreign, app(exe, other, foreign.server_port, available_port()) as (receive, proc):
        status = receive()
        print("conflict", status["state"], status["title"], flush=True)
        assert status["state"] == "occupied" and not (other / "route").exists()
        capture(receive, other, output, "occupied")
        quit_app(receive, proc, 3)
        assert not foreign.calls
        with contextlib.closing(http.client.HTTPConnection("127.0.0.1", foreign.server_port, timeout=2)) as client:
            client.request("GET", "/")
            assert client.getresponse().status == 200
    print("foreign server untouched", flush=True)
    with app(exe, folder, 0, mock.server_port) as (receive, proc):
        assert receive(event="lost")["visible"]
        quit_app(receive, proc, 2)
    print("early termination reported", flush=True)
    with listener() as mock, app(exe, folder, port, mock.server_port) as (receive, proc):
        pid = receive()["pid"]
        assert pid > 1 and pid != proc.pid
        # приостанавливаем только что созданную тестовую службу, идентификатор получен по каналу запуска
        os.kill(pid, signal.SIGSTOP)
        try:
            assert receive("quit", "lost")["visible"]
            assert proc.poll() is None
            proc.stdin.write(b"quit\n")
        finally:
            os.kill(pid, signal.SIGCONT)
        assert receive(event="terminated")["childExit"] == 0
        assert proc.wait(timeout=5) == 0
    check_free(port)
    print("exit timeout reported, retry succeeded", flush=True)


def main():
    if not __debug__ or sys.platform != "darwin" or os.getuid() == 0:
        raise SystemExit("Run on macOS as a regular user with Python assertions enabled.")
    parser = argparse.ArgumentParser()
    parser.add_argument("--capture", type=Path, help="new directory for three window captures")
    parser.add_argument("--show", action="store_true", help="interactive demo, exit via AMI menu")
    args = parser.parse_args()
    os.umask(0o077)
    if args.capture:
        args.capture.mkdir()
    with tempfile.TemporaryDirectory(prefix="ami022-") as tmp:
        root = Path(tmp).resolve()
        exe = build(root)
        if args.show:
            with listener() as mock, app(exe, root / "demo", available_port(), mock.server_port, True) as (receive, proc):
                initial = receive()
                print(initial["title"], flush=True)
                for _ in proc.stdout:
                    pass
                assert proc.wait() == 0
        else:
            check(exe, root, args.capture)
    assert not root.exists()
    print("temporary installation removed")


if __name__ == "__main__":
    main()
