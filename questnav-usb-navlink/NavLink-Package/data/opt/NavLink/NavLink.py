#!/usr/bin/env python3
import http.server
import json
import os
import socket
import socketserver
import subprocess
import threading
import time
import urllib.request

ADB_BIN = "/opt/NavLink/bin/adb"
QUEST_PKG = "gg.QuestNav.QuestNav"
QUEST_ACTIVITY = f"{QUEST_PKG}/com.unity3d.player.UnityPlayerGameActivity"

STATUS_PORT = 5821          # Bridge dashboard & API (http://robot.local:5821)
PUBLIC_QUEST_PORT = 5811    # Exposed QuestNav UI & MJPEG stream (http://robot.local:5811)
INTERNAL_ADB_PORT = 15801   # Localhost ADB forward target -> Quest tcp:5801

ADB_ENV = {
    k: v for k, v in os.environ.items() if k != "ADB_SERVER_SOCKET"
}
ADB_ENV["HOME"] = "/home/systemcore"


def run_adb(*args, timeout=5):
    cmd = [ADB_BIN, "-P", "5037", *args]
    res = subprocess.run(cmd, env=ADB_ENV, capture_output=True, text=True, timeout=timeout)
    return res.returncode, res.stdout.strip(), res.stderr.strip()

state = {
    "status": "disconnected",
    "serial": None,
    "battery": None,
    "tunnels": [],
    "last_event": "Daemon started",
}

ip_verified_serials = set()


def is_questnav_foreground(serial):
    """Returns True if QuestNav is currently the focused foreground activity on the headset."""
    code, out, _ = run_adb("-s", serial, "shell", "dumpsys", "window", "displays", timeout=2)
    if code == 0:
        for line in out.splitlines():
            if ("mCurrentFocus" in line or "mFocusedApp" in line) and QUEST_PKG.lower() in line.lower():
                return True

    code, out, _ = run_adb("-s", serial, "shell", "dumpsys", "activity", "activities", timeout=2)
    if code == 0:
        for line in out.splitlines():
            if ("mResumedActivity" in line or "topResumedActivity" in line) and QUEST_PKG.lower() in line.lower():
                return True
    return False


def configure_quest(serial):
    """Prioritize NT4 tunnel restoration, then only launch/configure if needed."""
    run_adb("-s", serial, "reverse", "tcp:5810", "tcp:5810")
    run_adb("-s", serial, "forward", f"tcp:{INTERNAL_ADB_PORT}", "tcp:5801")

    if not is_questnav_foreground(serial):
        run_adb("-s", serial, "shell", "am", "start", "-n", QUEST_ACTIVITY)
        state["last_event"] = f"Reconnected & launched QuestNav on {serial}"
    else:
        state["last_event"] = f"Fast-reconnected tunnels (QuestNav already open on {serial})"

    if serial not in ip_verified_serials:
        run_adb("-s", serial, "shell", "svc", "wifi", "disable")
        run_adb("-s", serial, "shell", "svc", "bluetooth", "disable")
        run_adb("-s", serial, "shell", "settings", "put", "system", "screen_off_timeout", "2147483647")
        run_adb("-s", serial, "shell", "pm", "grant", QUEST_PKG, "horizonos.permission.HEADSET_CAMERA")
        run_adb("-s", serial, "shell", "setprop", "debug.oculus.double_tap_passthrough", "0")
        #Any other config steps can be added here, So If we wanted to add sound effects we can set volume to 100% automatically,
        #Or reset brightness to 0% (I didnt do the brightness thing because its a nuicance to use and some users will take the worse 
        # battery life) also its configured by setup.questnav.gg, so if they change it after they obv wanted too.
        base_url = f"http://127.0.0.1:{INTERNAL_ADB_PORT}"
        for _ in range(15):
            try:
                with urllib.request.urlopen(f"{base_url}/api/config", timeout=0.5) as resp:
                    cfg = json.loads(resp.read().decode("utf-8"))

                if cfg.get("debugIpOverride") != "127.0.0.1":
                    req = urllib.request.Request(
                        f"{base_url}/api/config",
                        data=json.dumps({"debugIpOverride": "127.0.0.1"}).encode("utf-8"),
                        headers={"Content-Type": "application/json"},
                        method="POST",
                    )
                    with urllib.request.urlopen(req, timeout=0.5) as post_resp:
                        if post_resp.status == 200:
                            restart_req = urllib.request.Request(f"{base_url}/api/restart", method="POST")
                            urllib.request.urlopen(restart_req, timeout=0.5)
                            state["last_event"] = "Configured debugIpOverride -> 127.0.0.1 & restarted QuestNav"
                ip_verified_serials.add(serial)
                break
            except Exception:
                time.sleep(0.3)

    refresh_telemetry(serial)


def refresh_telemetry(serial):
    code, out, _ = run_adb("-s", serial, "shell", "dumpsys", "battery")
    if code == 0:
        for line in out.splitlines():
            if "level:" in line:
                state["battery"] = int(line.split(":")[1].strip())
    _, rev_out, _ = run_adb("-s", serial, "reverse", "--list")
    _, fwd_out, _ = run_adb("-s", serial, "forward", "--list")
    state["tunnels"] = [line for line in (rev_out + "\n" + fwd_out).splitlines() if line.strip()]


def handle_device_lines(lines):
    connected = None
    for line in lines:
        parts = line.strip().split("\t")
        if len(parts) >= 2:
            serial, dev_state = parts[0], parts[1]
            if dev_state == "device":
                connected = serial
                break
            elif dev_state == "unauthorized":
                state["status"] = "unauthorized"
                state["serial"] = serial
                state["last_event"] = "Approve USB debugging prompt inside Quest headset"

    if connected:
        if state["serial"] != connected or state["status"] != "connected":
            state["status"] = "connected"
            state["serial"] = connected
            state["last_event"] = f"Connected to {connected}"
            configure_quest(connected)
    elif state["status"] == "connected":
        state["status"] = "disconnected"
        state["serial"] = None
        state["battery"] = None
        state["tunnels"] = []
        state["last_event"] = "Quest disconnected"


def track_devices_loop():
    """Starts ADB server and polls `adb devices` every 1s for reliable hotplug detection."""
    run_adb("start-server", timeout=5)
    while True:
        try:
            code, out, err = run_adb("devices", timeout=5)
            if code == 0:
                lines = [l for l in out.splitlines()[1:] if l.strip()]
                handle_device_lines(lines)
            else:
                state["last_event"] = f"ADB error: {err or code}"
        except Exception as exc:
            state["last_event"] = f"ADB watcher error: {exc}"
        time.sleep(1.0)


def passthrough_watchdog_loop():
    """Relaunches QuestNav only when Horizon OS actually backgrounds it into passthrough."""
    lost_since = None
    last_fix = 0.0
    retries = 0

    while True:
        time.sleep(0.5)
        if state["status"] != "connected" or not state["serial"]:
            lost_since = None
            retries = 0
            continue

        in_foreground = is_questnav_foreground(state["serial"])
        now = time.monotonic()
        if not in_foreground:
            if lost_since is None:
                lost_since = now
            elif (now - lost_since) >= 0.5 and (now - last_fix) >= 2.5 and retries < 5:
                retries += 1
                last_fix = now
                run_adb("-s", state["serial"], "shell", "am", "start", "-n", QUEST_ACTIVITY)
                state["last_event"] = f"Relaunched QuestNav from passthrough (attempt {retries}/5)"
        else:
            lost_since = None
            retries = 0


def pipe_sockets(src, dst):
    try:
        while True:
            data = src.recv(16384)
            if not data:
                break
            dst.sendall(data)
    except Exception:
        pass
    finally:
        try:
            dst.shutdown(socket.SHUT_WR)
        except Exception:
            pass


def is_quest_ui_ready():
    """Returns True only if QuestNav's internal web server on tcp:5801 answers over ADB forward."""
    if state["status"] != "connected":
        return False
    try:
        with urllib.request.urlopen(f"http://127.0.0.1:{INTERNAL_ADB_PORT}/api/config", timeout=0.25) as resp:
            return resp.status == 200
    except Exception:
        return False


def send_fallback_redirect(client_sock):
    """Redirects HTTP browsers on :5811 to :5821 when QuestNav (:15801) is offline."""
    try:
        client_sock.settimeout(1.0)
        req = client_sock.recv(2048).decode("utf-8", errors="ignore")
        host = "robot.local"
        for line in req.splitlines():
            if line.lower().startswith("host:"):
                host = line.split(":", 1)[1].strip().split(":")[0]
                break

        target = f"http://{host}:{STATUS_PORT}/"
        resp = (
            "HTTP/1.1 302 Found\r\n"
            f"Location: {target}\r\n"
            "Cache-Control: no-store\r\n"
            "Content-Length: 0\r\n"
            "Connection: close\r\n\r\n"
        ).encode("utf-8")
        client_sock.sendall(resp)
    except Exception:
        pass
    finally:
        client_sock.close()


def start_tcp_proxy():
    """Exposes 0.0.0.0:5811 -> 127.0.0.1:15801 for QuestNav Web UI and MJPEG video, or redirects to :5821."""
    server = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    server.bind(("0.0.0.0", PUBLIC_QUEST_PORT))
    server.listen(32)

    while True:
        client_sock, _ = server.accept()
        if is_quest_ui_ready():
            try:
                upstream = socket.create_connection(("127.0.0.1", INTERNAL_ADB_PORT), timeout=2)
                threading.Thread(target=pipe_sockets, args=(client_sock, upstream), daemon=True).start()
                threading.Thread(target=pipe_sockets, args=(upstream, client_sock), daemon=True).start()
                continue
            except Exception:
                pass
        threading.Thread(target=send_fallback_redirect, args=(client_sock,), daemon=True).start()


class ReusableThreadingTCPServer(socketserver.ThreadingTCPServer):
    allow_reuse_address = True


class StatusHandler(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path == "/api/status":
            if state["status"] == "connected" and state["serial"]:
                refresh_telemetry(state["serial"])
            body = json.dumps(state).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            self.wfile.write(body)
        else:
            self.send_response(200)
            self.send_header("Content-Type", "text/html")
            self.end_headers()
            #I wouldve mocked the config ui but idk vue, its plain text rn. 
            self.wfile.write(f"""<!doctype html>
<html><body style="font-family:sans-serif;background:#111;color:#eee;padding:2rem">
<h2>QuestNav USB Bridge</h2>
<pre id="out">Loading...</pre>
<p><a id="qlink" style="color:#4af;font-size:1.1rem">Open QuestNav Config UI &amp; Passthrough (Port {PUBLIC_QUEST_PORT})</a></p>
<script>
document.getElementById('qlink').href = 'http://' + location.hostname + ':{PUBLIC_QUEST_PORT}';
setInterval(async () => {{
  const r = await fetch('/api/status');
  document.getElementById('out').textContent = JSON.stringify(await r.json(), null, 2);
}}, 2000);
</script></body></html>""".encode("utf-8"))

    def log_message(self, format, *args):
        return


if __name__ == "__main__":
    os.makedirs("/home/systemcore/.android", exist_ok=True)
    print(f"Starting NavLink on :{PUBLIC_QUEST_PORT} (proxy) and :{STATUS_PORT} (status)...", flush=True)
    threading.Thread(target=track_devices_loop, daemon=True).start()
    threading.Thread(target=passthrough_watchdog_loop, daemon=True).start()
    threading.Thread(target=start_tcp_proxy, daemon=True).start()
    with ReusableThreadingTCPServer(("0.0.0.0", STATUS_PORT), StatusHandler) as httpd:
        httpd.serve_forever()