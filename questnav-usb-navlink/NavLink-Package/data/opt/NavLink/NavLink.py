#!/usr/bin/env python3
import http.client
import http.server
import json
import os
import re
import socket
import socketserver
import subprocess
import threading
import time
import urllib.parse

ADB_BIN = "/opt/NavLink/bin/adb"
QUEST_PKG = "gg.QuestNav.QuestNav"
QUEST_ACTIVITY = f"{QUEST_PKG}/com.unity3d.player.UnityPlayerGameActivity"

STATUS_PORT = 5821          # Bridge dashboard & API (http://robot.local:5821)
PUBLIC_QUEST_PORT = 5811    # Exposed QuestNav UI & MJPEG stream (http://robot.local:5811)
INTERNAL_ADB_PORT = 15801   # Localhost ADB forward target -> Quest tcp:5801
NT4_PORT = 5810             # NetworkTables 4 reverse tunnel target

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
MEDIA_DIR = os.path.join(SCRIPT_DIR, "media")
ADB_HOME = "/home/systemcore" if os.path.isdir("/home/systemcore") else (os.environ.get("HOME") or "/home/systemcore")
CONFIG_PATH = (
    os.path.join(ADB_HOME, ".navlink_config.json")
    if os.path.isdir(ADB_HOME)
    else os.path.join(SCRIPT_DIR, "navlink_config.json")
)
ADB_ENV = {
    k: v for k, v in os.environ.items() if k != "ADB_SERVER_SOCKET"
}
ADB_ENV["HOME"] = ADB_HOME

HOST_RE = re.compile(r"^(?:[A-Za-z0-9.-]+|\[[0-9A-Fa-f:]+\])$")


def load_bridge_config():
    cfg = {
        "zero_brightness_on_connect": False,
    }
    try:
        with open(CONFIG_PATH, "r", encoding="utf-8") as f:
            data = json.load(f)
            if isinstance(data, dict):
                cfg["zero_brightness_on_connect"] = bool(data.get("zero_brightness_on_connect", False))
    except Exception:
        pass
    return cfg


def save_bridge_config(cfg):
    try:
        tmp_path = CONFIG_PATH + ".tmp"
        with open(tmp_path, "w", encoding="utf-8") as f:
            json.dump(cfg, f)
        os.replace(tmp_path, CONFIG_PATH)
    except OSError:
        pass


_initial_cfg = load_bridge_config()

state_lock = threading.Lock()
state = {
    "status": "disconnected",
    "serial": None,
    "battery": None,
    "brightness": None,
    "zero_brightness_on_connect": _initial_cfg["zero_brightness_on_connect"],
    "tunnels": [],
    "ui_ready": False,
    "ui_error": None,
    "ip_configured": False,
    "last_event": "Daemon started",
}

# Monotonic timestamp until which the passthrough watchdog pauses (e.g. during launch/restart).
suppress_watchdog_until = 0.0
last_ip_post_attempt = -999.0
connect_presets_applied = False


def load_asset(filename):
    path = os.path.join(MEDIA_DIR, filename)
    try:
        with open(path, "rb") as f:
            return f.read()
    except OSError:
        return None


STATIC_SVGS = {
    "/logo.svg": load_asset("logo.svg"),
    "/logo-dark.svg": load_asset("logo-dark.svg"),
}


def get_state_snapshot():
    with state_lock:
        snap = dict(state)
        snap["tunnels"] = list(state["tunnels"])
        return snap


def update_state(**kwargs):
    with state_lock:
        state.update(kwargs)


def pause_watchdog(seconds):
    global suppress_watchdog_until
    target = time.monotonic() + seconds
    with state_lock:
        if target > suppress_watchdog_until:
            suppress_watchdog_until = target


def run_adb(*args, timeout=5):
    cmd = [ADB_BIN, "-P", "5037", *args]
    try:
        res = subprocess.run(cmd, env=ADB_ENV, capture_output=True, text=True, timeout=timeout)
        return res.returncode, res.stdout.strip(), res.stderr.strip()
    except subprocess.TimeoutExpired:
        return -1, "", f"adb timed out after {timeout}s"
    except OSError as exc:
        return -1, "", f"adb os error: {exc}"


def is_questnav_foreground(serial):
    """Returns True if QuestNav is currently the focused foreground activity on the headset."""
    pkg_lower = QUEST_PKG.lower()
    code, out, _ = run_adb("-s", serial, "shell", "dumpsys", "window", "displays", timeout=2)
    if code == 0:
        for line in out.splitlines():
            if ("mCurrentFocus" in line or "mFocusedApp" in line) and pkg_lower in line.lower():
                return True

    code, out, _ = run_adb("-s", serial, "shell", "dumpsys", "activity", "activities", timeout=2)
    if code == 0:
        for line in out.splitlines():
            if ("mResumedActivity" in line or "topResumedActivity" in line) and pkg_lower in line.lower():
                return True
    return False


def setup_tunnels(serial, need_rev=True, need_fwd=True):
    """Establishes NT4 reverse tunnel and/or Web UI forward tunnel. Returns (ok, error_msg)."""
    errors = []
    if need_rev:
        rev_code, _, rev_err = run_adb("-s", serial, "reverse", f"tcp:{NT4_PORT}", f"tcp:{NT4_PORT}")
        if rev_code != 0:
            errors.append(rev_err or f"reverse failed ({rev_code})")
    if need_fwd:
        fwd_code, _, fwd_err = run_adb("-s", serial, "forward", f"tcp:{INTERNAL_ADB_PORT}", "tcp:5801")
        if fwd_code != 0:
            errors.append(fwd_err or f"forward failed ({fwd_code})")
    if errors:
        return False, "; ".join(errors)
    return True, ""


def set_quest_brightness(serial, percent):
    """Sets Quest display brightness (0-100%, mapped to 0.00-1.00 via `cmd display set-brightness`)."""
    pct = max(0, min(100, int(round(percent))))
    val = f"{pct / 100.0:.2f}"
    code, _, err = run_adb("-s", serial, "shell", "cmd", "display", "set-brightness", val, timeout=5)
    if code != 0:
        return False, err or f"adb exit {code}"
    return True, ""


def get_quest_brightness(serial):
    """Reads Quest display brightness as 0-100% (or None on error), supporting 0..1 float and 0..255."""
    code, out, _ = run_adb("-s", serial, "shell", "settings", "get", "system", "screen_brightness_float", timeout=3)
    if code == 0 and out:
        val_str = out.splitlines()[0].strip()
        if val_str and val_str.lower() != "null":
            try:
                val = float(val_str)
                if 0.0 <= val <= 1.0:
                    return max(0, min(100, int(round(val * 100))))
            except ValueError:
                pass

    code, out, _ = run_adb("-s", serial, "shell", "dumpsys", "display", timeout=3)
    if code == 0 and out:
        m = re.search(
            r"(?:mCurrentScreenBrightnessSetting|currentBrightness|mScreenBrightness|screenBrightness)\s*=\s*([0-9]+(?:\.[0-9]+)?)",
            out,
        )
        if m:
            try:
                val = float(m.group(1))
                if val <= 1.0:
                    return max(0, min(100, int(round(val * 100))))
                return max(0, min(100, int(round(val * 100 / 255))))
            except ValueError:
                pass

    code, out, _ = run_adb("-s", serial, "shell", "settings", "get", "system", "screen_brightness", timeout=3)
    if code == 0 and out:
        val_str = out.splitlines()[0].strip()
        if val_str and val_str.lower() != "null":
            try:
                val = float(val_str)
                if 0.0 <= val <= 1.0 and "." in val_str:
                    return max(0, min(100, int(round(val * 100))))
                return max(0, min(100, int(round(val * 100 / 255))))
            except ValueError:
                pass
    return None


def apply_device_settings(serial):
    """Applies Quest runtime settings (including volatile setprop lost across headset reboots)."""
    cmds = [
        "setprop debug.oculus.double_tap_passthrough 0",
        "settings put system screen_off_timeout 2147483647",
        f"pm grant {QUEST_PKG} horizonos.permission.HEADSET_CAMERA",
        "svc wifi disable",
        "svc bluetooth disable",
    ]
    run_adb("-s", serial, "shell", "; ".join(cmds), timeout=10)


def apply_connect_display(serial):
    """Applies on-connect brightness preset separately so slow svc calls cannot block it."""
    global connect_presets_applied
    with state_lock:
        zero_brightness = state["zero_brightness_on_connect"]

    if not zero_brightness:
        connect_presets_applied = True
        return True

    ok, err = set_quest_brightness(serial, 0)
    with state_lock:
        if state["serial"] == serial:
            if ok:
                state["brightness"] = 0
            else:
                state["last_event"] = f"Retrying on-connect brightness (brightness: {err})"

    connect_presets_applied = ok
    return ok


def quest_http_request(method, path, body_bytes=None, headers=None, timeout=1.5):
    """Performs a direct loopback HTTP request to QuestNav (:15801), bypassing host proxies."""
    conn = http.client.HTTPConnection("127.0.0.1", INTERNAL_ADB_PORT, timeout=timeout)
    try:
        conn.request(method, path, body=body_bytes, headers=headers or {})
        resp = conn.getresponse()
        data = resp.read()
        return resp.status, data, ""
    except Exception as exc:
        return None, b"", str(exc)
    finally:
        try:
            conn.close()
        except Exception:
            pass


def probe_quest_ui(timeout=1.5):
    """Probes QuestNav's internal /api/config endpoint. Returns (is_up, cfg_dict_or_None, err_str)."""
    status, data, err = quest_http_request("GET", "/api/config", timeout=timeout)
    if status != 200:
        return False, None, err or f"HTTP {status}"
    try:
        # EmbedIO SendStringAsync with Encoding.UTF8 can emit a UTF-8 BOM; utf-8-sig handles both.
        cfg = json.loads(data.decode("utf-8-sig"))
        return True, cfg if isinstance(cfg, dict) else None, ""
    except Exception as exc:
        return True, None, f"config JSON parse error: {exc}"


def configure_quest(serial):
    """Prioritizes NT4/UI tunnel restoration, applies headset settings, and launches QuestNav if needed."""
    global last_ip_post_attempt, connect_presets_applied
    last_ip_post_attempt = -999.0
    connect_presets_applied = False
    pause_watchdog(10.0)
    ok, err = setup_tunnels(serial, need_rev=True, need_fwd=True)
    if not ok:
        update_state(
            status="disconnected",
            serial=None,
            battery=None,
            brightness=None,
            tunnels=[],
            ui_ready=False,
            ui_error=None,
            ip_configured=False,
            last_event=f"Tunnel setup failed on {serial}: {err}",
        )
        return

    apply_device_settings(serial)

    if not is_questnav_foreground(serial):
        pause_watchdog(10.0)
        run_adb("-s", serial, "shell", "am", "start", "-n", QUEST_ACTIVITY)
        event = f"Connected & launched QuestNav on {serial}"
    else:
        event = f"Fast-reconnected tunnels (QuestNav already open on {serial})"

    update_state(
        status="connected",
        serial=serial,
        ui_ready=False,
        ui_error=None,
        ip_configured=False,
        last_event=event,
    )
    apply_connect_display(serial)
    refresh_telemetry(serial)


def refresh_telemetry(serial):
    """Reads battery level and active ADB tunnels, healing only missing tunnels."""
    battery = None
    code, out, _ = run_adb("-s", serial, "shell", "dumpsys", "battery", timeout=3)
    if code == 0:
        for line in out.splitlines():
            stripped = line.strip()
            if stripped.startswith("level:"):
                try:
                    battery = int(stripped.split(":", 1)[1].strip())
                except ValueError:
                    pass
                break

    rev_code, rev_out, _ = run_adb("-s", serial, "reverse", "--list", timeout=3)
    fwd_code, fwd_out, _ = run_adb("-s", serial, "forward", "--list", timeout=3)

    if rev_code == 0 and fwd_code == 0:
        need_rev = f"tcp:{NT4_PORT}" not in rev_out
        need_fwd = f"tcp:{INTERNAL_ADB_PORT}" not in fwd_out
        if need_rev or need_fwd:
            ok, _ = setup_tunnels(serial, need_rev=need_rev, need_fwd=need_fwd)
            if ok:
                if need_rev:
                    rev_code, rev_out, _ = run_adb("-s", serial, "reverse", "--list", timeout=3)
                if need_fwd:
                    fwd_code, fwd_out, _ = run_adb("-s", serial, "forward", "--list", timeout=3)

    brightness = get_quest_brightness(serial)
    tunnels = [line for line in (rev_out + "\n" + fwd_out).splitlines() if line.strip()]

    with state_lock:
        if state["status"] == "connected" and state["serial"] == serial:
            if battery is not None:
                state["battery"] = battery
            if brightness is not None:
                state["brightness"] = brightness
            if rev_code == 0 and fwd_code == 0:
                state["tunnels"] = tunnels


def parse_api_error(status, data, fallback_err):
    """Extracts the server's SimpleResponse message when available."""
    if data:
        try:
            body = json.loads(data.decode("utf-8-sig"))
            if isinstance(body, dict) and body.get("message"):
                return f"HTTP {status}: {body['message']}"
        except Exception:
            pass
    return fallback_err or f"HTTP {status}"


def verify_and_configure_ip(serial):
    """Checks QuestNav /api/config over the ADB forward and ensures debugIpOverride == 127.0.0.1."""
    global last_ip_post_attempt
    is_up, cfg, err = probe_quest_ui(timeout=2.0)
    if not is_up:
        with state_lock:
            if state["serial"] == serial:
                state["ui_ready"] = False
                state["ui_error"] = err or "QuestNav web server not responding"
        return

    with state_lock:
        if state["status"] != "connected" or state["serial"] != serial:
            return
        state["ui_ready"] = True
        state["ui_error"] = None
        already_configured = state["ip_configured"]

    if not isinstance(cfg, dict):
        if err:
            with state_lock:
                if state["serial"] == serial:
                    state["last_event"] = f"QuestNav UI ready ({err})"
        return

    current_override = (cfg.get("debugIpOverride") or "").strip()
    if current_override == "127.0.0.1":
        if not already_configured:
            with state_lock:
                if state["status"] == "connected" and state["serial"] == serial:
                    state["ip_configured"] = True
        return

    if already_configured:
        return

    now = time.monotonic()
    if (now - last_ip_post_attempt) < 5.0:
        return
    last_ip_post_attempt = now

    # QuestNav 2027 1.0 requires Content-Type: application/json and no mismatched Origin header.
    # SetDebugIpOverrideAsync updates NetworkTables live (no /api/restart needed).
    payload = json.dumps({"debugIpOverride": "127.0.0.1"}).encode("utf-8")
    post_status, post_data, post_err = quest_http_request(
        "POST",
        "/api/config",
        body_bytes=payload,
        headers={
            "Content-Type": "application/json",
            "Accept": "application/json",
        },
        timeout=5.0,
    )

    ok = False
    if post_status == 200:
        try:
            resp_json = json.loads(post_data.decode("utf-8-sig")) if post_data else {}
            ok = resp_json.get("success", True) is True
        except Exception:
            ok = True

    if ok:
        # Confirm the override actually persisted (invalid values return 200 but are ignored).
        _, verify_cfg, _ = probe_quest_ui(timeout=2.0)
        if isinstance(verify_cfg, dict) and (verify_cfg.get("debugIpOverride") or "").strip() == "127.0.0.1":
            with state_lock:
                if state["status"] == "connected" and state["serial"] == serial:
                    state["ip_configured"] = True
                    state["last_event"] = "Configured debugIpOverride -> 127.0.0.1"
            return

    detail = parse_api_error(post_status, post_data, post_err)
    with state_lock:
        if state["serial"] == serial:
            state["last_event"] = f"Retrying debugIpOverride setup ({detail})"


def handle_device_lines(lines):
    connected = None
    unauthorized = None
    offline = None

    for line in lines:
        parts = line.strip().split("\t")
        if len(parts) >= 2:
            serial, dev_state = parts[0], parts[1]
            if dev_state == "device":
                connected = serial
                break
            elif dev_state == "unauthorized" and unauthorized is None:
                unauthorized = serial
            elif dev_state == "offline" and offline is None:
                offline = serial

    snap = get_state_snapshot()
    if connected:
        if snap["serial"] != connected or snap["status"] != "connected":
            update_state(
                status="configuring",
                serial=connected,
                battery=None,
                brightness=None,
                tunnels=[],
                ui_ready=False,
                ui_error=None,
                ip_configured=False,
                last_event=f"Configuring Quest ({connected})...",
            )
            configure_quest(connected)
    elif unauthorized:
        if snap["status"] != "unauthorized" or snap["serial"] != unauthorized:
            update_state(
                status="unauthorized",
                serial=unauthorized,
                battery=None,
                brightness=None,
                tunnels=[],
                ui_ready=False,
                ui_error=None,
                ip_configured=False,
                last_event="Approve USB debugging prompt inside Quest headset",
            )
    elif offline:
        if snap["status"] != "offline" or snap["serial"] != offline:
            update_state(
                status="offline",
                serial=offline,
                battery=None,
                brightness=None,
                tunnels=[],
                ui_ready=False,
                ui_error=None,
                ip_configured=False,
                last_event="Quest detected (offline) — waiting for USB connection",
            )
    elif snap["status"] != "disconnected":
        update_state(
            status="disconnected",
            serial=None,
            battery=None,
            brightness=None,
            tunnels=[],
            ui_ready=False,
            ui_error=None,
            ip_configured=False,
            last_event="Quest disconnected",
        )


def track_devices_loop():
    """Starts ADB server and polls `adb devices` every 1s for reliable hotplug detection."""
    server_started = False
    while True:
        try:
            if not server_started:
                code, _, err = run_adb("start-server", timeout=10)
                if code == 0:
                    server_started = True
                else:
                    update_state(last_event=f"Waiting for ADB server: {err or code}")
                    time.sleep(2.0)
                    continue

            code, out, err = run_adb("devices", timeout=5)
            if code == 0:
                lines = [l for l in out.splitlines()[1:] if l.strip()]
                handle_device_lines(lines)
            else:
                server_started = False
                update_state(last_event=f"ADB error: {err or code}")
        except Exception as exc:
            update_state(last_event=f"ADB watcher error: {exc}")
        time.sleep(1.0)


def telemetry_and_health_loop():
    """Refreshes QuestNav Web UI readiness, IP override config, battery, and tunnels in the background."""
    global connect_presets_applied
    last_telemetry = 0.0
    while True:
        try:
            snap = get_state_snapshot()
            if snap["status"] == "connected" and snap["serial"]:
                serial = snap["serial"]
                if not connect_presets_applied:
                    apply_connect_display(serial)
                verify_and_configure_ip(serial)
                now = time.monotonic()
                if (now - last_telemetry) >= 5.0:
                    refresh_telemetry(serial)
                    last_telemetry = now
            else:
                last_telemetry = 0.0
                connect_presets_applied = False
        except Exception as exc:
            update_state(last_event=f"Telemetry loop error: {exc}")
        time.sleep(1.5)


def passthrough_watchdog_loop():
    """Relaunches QuestNav only when Horizon OS actually backgrounds it into passthrough."""
    lost_since = None
    last_fix = 0.0
    retries = 0

    while True:
        time.sleep(5.0 if retries >= 5 else 1.0)
        try:
            with state_lock:
                status = state["status"]
                serial = state["serial"]
                paused_until = suppress_watchdog_until

            now = time.monotonic()
            if status != "connected" or not serial or now < paused_until:
                lost_since = None
                if status != "connected":
                    retries = 0
                continue

            in_foreground = is_questnav_foreground(serial)
            now = time.monotonic()
            if not in_foreground:
                if lost_since is None:
                    lost_since = now
                elif (now - lost_since) >= 1.0 and (now - last_fix) >= 3.0 and retries < 5:
                    retries += 1
                    last_fix = now
                    pause_watchdog(4.0)
                    run_adb("-s", serial, "shell", "am", "start", "-n", QUEST_ACTIVITY)
                    with state_lock:
                        if state["serial"] == serial:
                            state["last_event"] = f"Relaunched QuestNav from passthrough (attempt {retries}/5)"
            else:
                lost_since = None
                retries = 0
        except Exception as exc:
            update_state(last_event=f"Watchdog error: {exc}")


def close_quietly(sock):
    try:
        sock.close()
    except Exception:
        pass


def pipe_sockets(src, dst, error_event):
    try:
        while True:
            data = src.recv(16384)
            if not data:
                break
            dst.sendall(data)
    except Exception:
        error_event.set()
    finally:
        try:
            dst.shutdown(socket.SHUT_WR)
        except Exception:
            pass


def parse_safe_host(req_text):
    """Extracts a validated hostname or bracketed IPv6 literal (without port) from an HTTP Host header."""
    for line in req_text.splitlines():
        if line.lower().startswith("host:"):
            raw = line.split(":", 1)[1].strip()
            if raw.startswith("["):
                end = raw.find("]")
                host = raw[: end + 1] if end != -1 else ""
            else:
                host = raw.split(":", 1)[0]
            if host and HOST_RE.match(host):
                return host
            break
    return "robot.local"


def send_fallback_redirect(client_sock):
    """Redirects HTTP browsers on :5811 to :5821 when QuestNav (:15801) is offline."""
    try:
        client_sock.settimeout(1.0)
        req = client_sock.recv(2048).decode("utf-8", errors="ignore")
        host = parse_safe_host(req)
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
        close_quietly(client_sock)


def handle_proxy_client(client_sock):
    """Proxies one client connection to QuestNav (:15801) when ready, else redirects to :5821."""
    upstream = None
    try:
        snap = get_state_snapshot()
        ready = snap["status"] == "connected" and snap["ui_ready"]
        if snap["status"] == "connected" and not ready:
            # One live probe in this worker thread (never blocks accept()) in case UI just came up.
            is_up, _, _ = probe_quest_ui(timeout=0.5)
            if is_up:
                with state_lock:
                    if state["status"] == "connected" and state["serial"] == snap["serial"]:
                        state["ui_ready"] = True
                        state["ui_error"] = None
                        ready = True

        if not ready:
            send_fallback_redirect(client_sock)
            return

        try:
            upstream = socket.create_connection(("127.0.0.1", INTERNAL_ADB_PORT), timeout=2.0)
            # Clear the connect timeout so idle HTTP keep-alive & MJPEG streams are not killed after 2s.
            upstream.settimeout(None)
            client_sock.settimeout(None)
            for s in (client_sock, upstream):
                try:
                    s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                    s.setsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1)
                except OSError:
                    pass
        except Exception:
            close_quietly(upstream)
            upstream = None
            send_fallback_redirect(client_sock)
            return

        error_event = threading.Event()
        t_c2u = threading.Thread(target=pipe_sockets, args=(client_sock, upstream, error_event), daemon=True)
        t_c2u.start()
        # Run upstream -> client in this thread so closing upstream tears down idle client sockets cleanly.
        pipe_sockets(upstream, client_sock, error_event)
        if error_event.is_set():
            close_quietly(client_sock)
            close_quietly(upstream)
        t_c2u.join(timeout=2.0)
    finally:
        close_quietly(upstream)
        close_quietly(client_sock)


def start_tcp_proxy():
    """Exposes 0.0.0.0:5811 -> 127.0.0.1:15801 for QuestNav Web UI and MJPEG video, or redirects to :5821."""
    while True:
        server = None
        try:
            server = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            server.bind(("0.0.0.0", PUBLIC_QUEST_PORT))
            server.listen(64)

            while True:
                try:
                    client_sock, _ = server.accept()
                except OSError as exc:
                    update_state(last_event=f"Proxy accept error: {exc}")
                    time.sleep(0.1)
                    continue
                threading.Thread(target=handle_proxy_client, args=(client_sock,), daemon=True).start()
        except Exception as exc:
            update_state(last_event=f"Proxy error on :{PUBLIC_QUEST_PORT}: {exc}")
            close_quietly(server)
            time.sleep(2.0)


STATUS_PAGE_HTML = f"""<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>QuestNav NavLink Bridge</title>
<style>
:root {{
  --primary-color: #33A1FD;
  --primary-dark: #1E92F6;
  --teal: #00BCD4;
  --teal-dark: #0097A7;
  --success-color: #4CAF50;
  --danger-color: #dc3545;
  --warning-color: #ffc107;
  --amber-dark: #FFB300;
  --bg-color: #FFFFFF;
  --bg-tertiary: #F4F4F9;
  --border-color: #E5E7EB;
  --text-primary: #1F2937;
  --text-secondary: #6B7280;
  --text-muted: #9CA3AF;
  --header-bg: #FFFFFF;
  --card-bg: #FFFFFF;
}}
[data-theme="dark"] {{
  --primary-color: #4EAEFE;
  --primary-dark: #33A1FD;
  --teal: #26C6DA;
  --teal-dark: #00BCD4;
  --success-color: #66BB6A;
  --bg-color: #1B1B1D;
  --bg-tertiary: #31393C;
  --border-color: #3A3A3A;
  --text-primary: #F9FAFB;
  --text-secondary: #B4B4B4;
  --text-muted: #8A8A8A;
  --header-bg: #242526;
  --card-bg: #242526;
}}
* {{ margin: 0; padding: 0; box-sizing: border-box; }}
body {{
  font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Helvetica, Arial, sans-serif;
  background: var(--bg-color);
  color: var(--text-primary);
  min-height: 100vh;
  display: flex;
  flex-direction: column;
  line-height: 1.5;
}}
.app-header {{
  background: var(--header-bg);
  border-bottom: 1px solid var(--border-color);
  padding: 0.85rem 1.5rem;
  position: sticky;
  top: 0;
  z-index: 10;
  box-shadow: 0 1px 3px rgba(0,0,0,0.06);
}}
.header-inner {{
  max-width: 960px;
  margin: 0 auto;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 1rem;
  flex-wrap: wrap;
}}
.brand {{ display: flex; align-items: center; gap: 0.85rem; }}
.logo {{
  height: 40px;
  width: auto;
  display: block;
  filter: drop-shadow(0 2px 6px rgba(51,161,253,0.35));
}}
.bridge-tag {{
  font-size: 0.78rem;
  font-weight: 600;
  color: var(--text-secondary);
  padding: 0.2rem 0.55rem;
  border-radius: 6px;
  background: var(--bg-tertiary);
  border: 1px solid var(--border-color);
}}
.header-right {{ display: flex; align-items: center; gap: 0.75rem; }}
.pill {{
  display: inline-flex; align-items: center; gap: 0.45rem;
  font-size: 0.85rem; font-weight: 600; padding: 0.25rem 0.75rem;
  border-radius: 12px; border: 2px solid var(--border-color);
}}
.dot {{ width: 8px; height: 8px; border-radius: 50%; }}
.pill.connected {{
  color: var(--success-color); background: rgba(76,175,80,0.18); border-color: var(--success-color);
}}
.pill.connected .dot {{ background: var(--success-color); box-shadow: 0 0 8px var(--success-color); }}
.pill.disconnected {{
  color: var(--danger-color); background: rgba(220,53,69,0.14); border-color: var(--danger-color);
}}
.pill.disconnected .dot {{ background: var(--danger-color); }}
.pill.pending {{
  color: var(--amber-dark); background: rgba(255,193,7,0.15); border-color: var(--amber-dark);
}}
.pill.pending .dot {{ background: var(--warning-color); animation: pulse 1.8s ease-in-out infinite; }}
@keyframes pulse {{ 0%,100% {{ opacity: 1; transform: scale(1); }} 50% {{ opacity: 0.35; transform: scale(0.8); }} }}
.theme-btn {{
  background: transparent; color: var(--text-primary); border: 1px solid var(--border-color);
  border-radius: 6px; padding: 0.45rem 0.55rem; cursor: pointer; display: grid; place-items: center;
  transition: border-color 0.2s, background 0.2s, color 0.2s;
}}
.theme-btn:hover {{ background: var(--bg-tertiary); border-color: var(--primary-color); color: var(--primary-color); }}
main {{
  flex: 1; width: 100%; max-width: 960px; margin: 0 auto; padding: 1.5rem;
  display: flex; flex-direction: column; gap: 1.25rem;
}}
.banner {{
  background: var(--card-bg); border: 1px solid var(--border-color); border-radius: 10px;
  padding: 1.15rem 1.35rem; display: flex; align-items: center; justify-content: space-between;
  gap: 1rem; flex-wrap: wrap;
}}
.banner.ready {{
  border-color: var(--primary-color);
  box-shadow: 0 2px 10px rgba(51,161,253,0.15);
}}
.banner-text h2 {{ font-size: 1.05rem; margin-bottom: 0.15rem; }}
.banner-text p {{ font-size: 0.875rem; color: var(--text-secondary); }}
.cta {{
  display: inline-flex; align-items: center; gap: 0.5rem;
  background: var(--primary-color); color: #fff; text-decoration: none;
  font-weight: 600; font-size: 0.9rem; padding: 0.6rem 1.15rem;
  border-radius: 6px; border: 2px solid var(--primary-dark);
  box-shadow: 0 2px 4px rgba(51,161,253,0.3);
  transition: background 0.2s, transform 0.15s;
}}
.cta:hover {{ background: var(--primary-dark); transform: translateY(-1px); }}
.hidden {{ display: none !important; }}
.grid {{ display: grid; grid-template-columns: repeat(auto-fit, minmax(290px, 1fr)); gap: 1.25rem; }}
.card {{
  background: var(--card-bg); border: 1px solid var(--border-color);
  border-radius: 10px; padding: 1.25rem; transition: border-color 0.2s, box-shadow 0.2s;
}}
.card:hover {{ border-color: var(--primary-color); box-shadow: 0 4px 12px rgba(51,161,253,0.12); }}
.card h3 {{ font-size: 1rem; font-weight: 600; margin-bottom: 0.9rem; }}
.items {{ display: flex; flex-direction: column; gap: 0.6rem; }}
.row {{
  display: flex; justify-content: space-between; align-items: center; gap: 0.75rem;
  padding: 0.6rem 0.75rem; background: var(--bg-tertiary);
  border-radius: 6px; border-left: 3px solid transparent; font-size: 0.875rem;
}}
.row:hover {{ border-left-color: var(--primary-color); }}
.label {{ color: var(--text-secondary); font-weight: 600; white-space: nowrap; }}
.val {{ font-weight: 600; text-align: right; word-break: break-word; }}
.mono {{ font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; font-size: 0.82rem; font-weight: 500; }}
.bat-bar {{
  flex: 1; max-width: 180px; height: 22px; background: var(--bg-color);
  border: 1px solid var(--border-color); border-radius: 11px; overflow: hidden;
}}
.bat-fill {{
  height: 100%; background: linear-gradient(90deg, var(--teal-dark), var(--teal), var(--primary-color));
  color: #fff; font-size: 0.78rem; font-weight: 700; display: flex;
  align-items: center; justify-content: center; text-shadow: 0 1px 2px rgba(0,0,0,0.45);
  transition: width 0.4s ease;
}}
.bat-fill.low {{ background: linear-gradient(90deg, var(--danger-color), #ff6b6b); }}
.muted {{ color: var(--text-muted); font-size: 0.85rem; }}
.slider-row {{ flex-direction: column; align-items: stretch; gap: 0.5rem; }}
.slider-head {{ display: flex; justify-content: space-between; align-items: center; }}
input[type="range"] {{
  width: 100%; height: 8px; background: var(--bg-color);
  border: 2px solid var(--border-color); border-radius: 6px;
  outline: none; -webkit-appearance: none; appearance: none; cursor: pointer;
}}
input[type="range"]:disabled {{ opacity: 0.45; cursor: not-allowed; }}
input[type="range"]::-webkit-slider-thumb {{
  -webkit-appearance: none; appearance: none; width: 18px; height: 18px;
  border-radius: 50%; background: var(--primary-color);
  border: 2px solid var(--bg-color); box-shadow: 0 2px 5px rgba(0,0,0,0.25);
}}
input[type="range"]::-moz-range-thumb {{
  width: 18px; height: 18px; border-radius: 50%; background: var(--primary-color);
  border: 2px solid var(--bg-color); box-shadow: 0 2px 5px rgba(0,0,0,0.25);
}}
.check-label {{
  display: flex; align-items: center; gap: 0.6rem; cursor: pointer;
  font-weight: 500; font-size: 0.875rem; color: var(--text-primary); width: 100%;
}}
input[type="checkbox"] {{
  width: 1.15rem; height: 1.15rem; cursor: pointer; flex-shrink: 0;
  -webkit-appearance: none; appearance: none; position: relative;
  border: 2px solid var(--border-color); border-radius: 4px; background: var(--bg-color);
  transition: background 0.15s, border-color 0.15s;
}}
input[type="checkbox"]:checked {{ background: var(--primary-color); border-color: var(--primary-color); }}
input[type="checkbox"]:checked::after {{
  content: ''; position: absolute; left: 50%; top: 50%;
  width: 4px; height: 8px; border: solid #fff; border-width: 0 2px 2px 0;
  transform: translate(-50%, -60%) rotate(45deg);
}}
footer {{
  background: var(--header-bg); border-top: 1px solid var(--border-color);
  padding: 0.9rem 1.5rem; font-size: 0.8rem; color: var(--text-secondary); text-align: center;
}}
</style>
</head>
<body>
<header class="app-header">
  <div class="header-inner">
    <div class="brand">
      <img id="brand-logo" src="/logo.svg" alt="QuestNav" class="logo" />
      <span class="bridge-tag">NavLink USB Bridge</span>
    </div>
    <div class="header-right">
      <span id="pill" class="pill pending"><span class="dot"></span><span id="pill-text">Connecting...</span></span>
      <button id="theme-btn" class="theme-btn" title="Toggle theme" aria-label="Toggle theme"></button>
    </div>
  </div>
</header>

<main>
  <section id="banner" class="banner">
    <div class="banner-text">
      <h2 id="banner-title">Waiting for Meta Quest</h2>
      <p id="banner-msg">Connect a Quest headset over USB to start the NT4 and Web UI tunnels.</p>
    </div>
    <a id="qlink" class="cta hidden">Open QuestNav Web UI &amp; Passthrough &rarr;</a>
  </section>

  <div class="grid">
    <section class="card">
      <h3>Headset</h3>
      <div class="items">
        <div class="row"><span class="label">Serial</span><span id="serial" class="val mono">--</span></div>
        <div class="row">
          <span class="label">Battery</span>
          <div id="bat-wrap" class="bat-bar hidden"><div id="bat-fill" class="bat-fill">0%</div></div>
          <span id="bat-na" class="val muted">--</span>
        </div>
        <div class="row"><span class="label">Web UI (:{PUBLIC_QUEST_PORT})</span><span id="ui-state" class="val">Offline</span></div>
        <div class="row"><span class="label">Last Event</span><span id="event" class="val">--</span></div>
      </div>
    </section>

    <section class="card">
      <h3>Display</h3>
      <div class="items">
        <div class="row slider-row">
          <div class="slider-head">
            <span class="label">Brightness</span>
            <span id="bright-val" class="val mono">--</span>
          </div>
          <input id="bright-slider" type="range" min="0" max="100" step="1" value="50" disabled />
        </div>
        <div class="row">
          <label class="check-label">
            <input id="zero-on-connect" type="checkbox" />
            <span>Set brightness to 0% on connect</span>
          </label>
        </div>
      </div>
    </section>
  </div>

  <section class="card">
    <h3>Active ADB Tunnels</h3>
    <div id="tunnels" class="items"><div class="row"><span class="muted">No active tunnels</span></div></div>
  </section>
</main>

<footer>
  NavLink USB Bridge &bull; NT4 :{NT4_PORT} &bull; QuestNav UI :{PUBLIC_QUEST_PORT} &bull; Status :{STATUS_PORT}
</footer>

<script>
const SUN = '<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><circle cx="12" cy="12" r="5"/><line x1="12" y1="1" x2="12" y2="3"/><line x1="12" y1="21" x2="12" y2="23"/><line x1="4.22" y1="4.22" x2="5.64" y2="5.64"/><line x1="18.36" y1="18.36" x2="19.78" y2="19.78"/><line x1="1" y1="12" x2="3" y2="12"/><line x1="21" y1="12" x2="23" y2="12"/><line x1="4.22" y1="19.78" x2="5.64" y2="18.36"/><line x1="18.36" y1="5.64" x2="19.78" y2="4.22"/></svg>';
const MOON = '<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><path d="M21 12.79A9 9 0 1 1 11.21 3 7 7 0 0 0 21 12.79z"/></svg>';

let dark = localStorage.getItem('questnav-theme')
  ? localStorage.getItem('questnav-theme') === 'dark'
  : window.matchMedia('(prefers-color-scheme: dark)').matches;

function applyTheme() {{
  if (dark) {{
    document.documentElement.setAttribute('data-theme', 'dark');
  }} else {{
    document.documentElement.removeAttribute('data-theme');
  }}
  document.getElementById('brand-logo').src = dark ? '/logo-dark.svg' : '/logo.svg';
  document.getElementById('theme-btn').innerHTML = dark ? MOON : SUN;
}}
document.getElementById('theme-btn').onclick = () => {{
  dark = !dark;
  localStorage.setItem('questnav-theme', dark ? 'dark' : 'light');
  applyTheme();
}};
applyTheme();

const host = location.hostname.includes(':') && !location.hostname.startsWith('[')
  ? '[' + location.hostname + ']'
  : location.hostname;
const qlink = document.getElementById('qlink');
qlink.href = 'http://' + host + ':{PUBLIC_QUEST_PORT}/';

const brightSlider = document.getElementById('bright-slider');
const brightVal = document.getElementById('bright-val');
const zeroCheck = document.getElementById('zero-on-connect');
let draggingBrightness = false;
let savingSettings = false;

window.addEventListener('pointerup', () => {{
  draggingBrightness = false;
}});
window.addEventListener('pointercancel', () => {{
  draggingBrightness = false;
}});

brightSlider.addEventListener('pointerdown', () => {{ draggingBrightness = true; }});
brightSlider.addEventListener('input', () => {{
  draggingBrightness = true;
  brightVal.textContent = brightSlider.value + '%';
}});
brightSlider.addEventListener('change', async () => {{
  draggingBrightness = false;
  const pct = Number(brightSlider.value);
  brightVal.textContent = pct + '%';
  try {{
    const r = await fetch('/api/brightness', {{
      method: 'POST',
      headers: {{ 'Content-Type': 'application/json' }},
      body: JSON.stringify({{ brightness: pct }})
    }});
    if (r.ok) render(await r.json());
  }} catch (_) {{}}
}});

async function updateSetting(payload) {{
  savingSettings = true;
  try {{
    const r = await fetch('/api/settings', {{
      method: 'POST',
      headers: {{ 'Content-Type': 'application/json' }},
      body: JSON.stringify(payload)
    }});
    if (r.ok) {{
      const snap = await r.json();
      savingSettings = false;
      render(snap);
      return;
    }}
  }} catch (_) {{}}
  savingSettings = false;
  await poll();
}}

zeroCheck.addEventListener('change', () => updateSetting({{ zero_brightness_on_connect: zeroCheck.checked }}));

function render(d) {{
  const pill = document.getElementById('pill');
  const pillText = document.getElementById('pill-text');
  const banner = document.getElementById('banner');
  const bTitle = document.getElementById('banner-title');
  const bMsg = document.getElementById('banner-msg');

  const ready = d.status === 'connected' && d.ui_ready === true;
  qlink.classList.toggle('hidden', !ready);
  banner.classList.toggle('ready', ready);

  if (ready) {{
    pill.className = 'pill connected';
    pillText.textContent = 'Connected';
    bTitle.textContent = 'QuestNav Ready';
    bMsg.textContent = 'USB tunnels are active and QuestNav is responding on port {PUBLIC_QUEST_PORT}.';
  }} else if (d.status === 'connected' || d.status === 'configuring') {{
    pill.className = 'pill pending';
    pillText.textContent = d.status === 'configuring' ? 'Configuring...' : 'Starting UI...';
    bTitle.textContent = 'Headset Connected';
    bMsg.textContent = d.ui_error
      ? 'Waiting for QuestNav Web UI (' + d.ui_error + ')'
      : 'Waiting for QuestNav Web UI to respond before enabling the redirect link...';
  }} else if (d.status === 'unauthorized') {{
    pill.className = 'pill pending';
    pillText.textContent = 'Unauthorized';
    bTitle.textContent = 'Approve USB Debugging';
    bMsg.textContent = 'Put on the Quest headset and accept the "Allow USB debugging" prompt.';
  }} else if (d.status === 'offline') {{
    pill.className = 'pill pending';
    pillText.textContent = 'Offline';
    bTitle.textContent = 'Headset Offline';
    bMsg.textContent = 'ADB sees the Quest in an offline state. Waiting for USB recovery...';
  }} else {{
    pill.className = 'pill disconnected';
    pillText.textContent = 'Disconnected';
    bTitle.textContent = 'Waiting for Meta Quest';
    bMsg.textContent = 'Connect a Quest headset over USB to start the NT4 and Web UI tunnels.';
  }}

  document.getElementById('serial').textContent = d.serial || '--';
  document.getElementById('ui-state').textContent = ready ? 'Ready' : (d.ui_error ? 'Offline (' + d.ui_error + ')' : 'Offline');
  document.getElementById('event').textContent = d.last_event || '--';

  const batWrap = document.getElementById('bat-wrap');
  const batNa = document.getElementById('bat-na');
  const batFill = document.getElementById('bat-fill');
  if (typeof d.battery === 'number') {{
    const pct = Math.max(0, Math.min(100, d.battery));
    batWrap.classList.remove('hidden');
    batNa.classList.add('hidden');
    batFill.style.width = pct + '%';
    batFill.textContent = pct + '%';
    batFill.classList.toggle('low', pct < 20);
  }} else {{
    batWrap.classList.add('hidden');
    batNa.classList.remove('hidden');
  }}

  if (!savingSettings) {{
    if (typeof d.zero_brightness_on_connect === 'boolean') {{
      zeroCheck.checked = d.zero_brightness_on_connect;
    }}
  }}

  const isConnected = d.status === 'connected';
  brightSlider.disabled = !isConnected;
  if (!draggingBrightness) {{
    if (isConnected && typeof d.brightness === 'number') {{
      const bpct = Math.max(0, Math.min(100, d.brightness));
      brightSlider.value = String(bpct);
      brightVal.textContent = bpct + '%';
    }} else {{
      brightVal.textContent = '--';
    }}
  }}

  const tunnelsEl = document.getElementById('tunnels');
  tunnelsEl.innerHTML = '';
  const list = Array.isArray(d.tunnels) ? d.tunnels : [];
  if (list.length === 0) {{
    const row = document.createElement('div');
    row.className = 'row';
    const span = document.createElement('span');
    span.className = 'muted';
    span.textContent = 'No active tunnels';
    row.appendChild(span);
    tunnelsEl.appendChild(row);
  }} else {{
    for (const t of list) {{
      const row = document.createElement('div');
      row.className = 'row';
      const span = document.createElement('span');
      span.className = 'val mono';
      span.textContent = t;
      row.appendChild(span);
      tunnelsEl.appendChild(row);
    }}
  }}
}}

async function poll() {{
  try {{
    const r = await fetch('/api/status', {{ cache: 'no-store' }});
    if (!r.ok) throw new Error('HTTP ' + r.status);
    render(await r.json());
  }} catch (_) {{
    render({{ status: 'disconnected', ui_ready: false, last_event: 'NavLink bridge unreachable' }});
  }}
}}
poll();
setInterval(poll, 2000);
</script>
</body>
</html>
""".encode("utf-8")


class ReusableThreadingTCPServer(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True


class StatusHandler(http.server.BaseHTTPRequestHandler):
    def _send_bytes(self, code, content_type, body, extra_headers=None):
        self.send_response(code)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        if extra_headers:
            for k, v in extra_headers.items():
                self.send_header(k, v)
        self.end_headers()
        self.wfile.write(body)

    def _send_json(self, code, payload):
        body = json.dumps(payload).encode("utf-8")
        self._send_bytes(code, "application/json", body, {"Cache-Control": "no-store"})

    def _read_json_body(self, max_bytes=4096):
        try:
            length = int(self.headers.get("Content-Length", "0"))
        except ValueError:
            return None
        if length <= 0 or length > max_bytes:
            return None
        try:
            raw = self.rfile.read(length)
            data = json.loads(raw.decode("utf-8-sig"))
            return data if isinstance(data, dict) else None
        except Exception:
            return None

    def do_GET(self):
        path = urllib.parse.urlsplit(self.path).path
        if path == "/api/status":
            self._send_json(200, get_state_snapshot())
        elif path in ("/", "/index.html"):
            self._send_bytes(200, "text/html; charset=utf-8", STATUS_PAGE_HTML, {"Cache-Control": "no-store"})
        elif path in STATIC_SVGS and STATIC_SVGS[path] is not None:
            self._send_bytes(200, "image/svg+xml", STATIC_SVGS[path], {"Cache-Control": "public, max-age=3600"})
        else:
            self._send_bytes(404, "text/plain; charset=utf-8", b"Not Found")

    def do_POST(self):
        path = urllib.parse.urlsplit(self.path).path
        body = self._read_json_body()
        if body is None:
            self._send_json(400, {"success": False, "message": "Invalid JSON body"})
            return

        if path == "/api/brightness":
            val = body.get("brightness")
            if isinstance(val, bool) or not isinstance(val, (int, float)) or val < 0 or val > 100:
                self._send_json(400, {"success": False, "message": "brightness must be 0..100"})
                return
            snap = get_state_snapshot()
            if snap["status"] != "connected" or not snap["serial"]:
                self._send_json(409, {"success": False, "message": "Quest not connected"})
                return
            pct = int(round(val))
            ok, err = set_quest_brightness(snap["serial"], pct)
            if not ok:
                self._send_json(500, {"success": False, "message": err})
                return
            with state_lock:
                if state["serial"] == snap["serial"]:
                    state["brightness"] = pct
                    state["last_event"] = f"Set brightness to {pct}%"
            self._send_json(200, {"success": True, **get_state_snapshot()})
        elif path == "/api/settings":
            if "zero_brightness_on_connect" not in body or not isinstance(body["zero_brightness_on_connect"], bool):
                self._send_json(400, {"success": False, "message": "zero_brightness_on_connect must be boolean"})
                return
            enabled = body["zero_brightness_on_connect"]
            with state_lock:
                state["zero_brightness_on_connect"] = enabled
                state["last_event"] = (
                    "Enabled 0% brightness on connect" if enabled else "Disabled 0% brightness on connect"
                )
                persisted = {"zero_brightness_on_connect": enabled}
                connected_serial = state["serial"] if state["status"] == "connected" else None
            save_bridge_config(persisted)

            if connected_serial and enabled:
                ok, err = set_quest_brightness(connected_serial, 0)
                with state_lock:
                    if state["serial"] == connected_serial:
                        if ok:
                            state["brightness"] = 0
                        else:
                            state["last_event"] = f"Setting saved, apply failed (brightness: {err})"

            self._send_json(200, {"success": True, **get_state_snapshot()})
        else:
            self._send_json(404, {"success": False, "message": "Not Found"})

    def log_message(self, format, *args):
        return


if __name__ == "__main__":
    os.makedirs(os.path.join(ADB_HOME, ".android"), exist_ok=True)
    print(f"Starting NavLink on :{PUBLIC_QUEST_PORT} (proxy) and :{STATUS_PORT} (status)...", flush=True)
    threading.Thread(target=track_devices_loop, daemon=True).start()
    threading.Thread(target=telemetry_and_health_loop, daemon=True).start()
    threading.Thread(target=passthrough_watchdog_loop, daemon=True).start()
    threading.Thread(target=start_tcp_proxy, daemon=True).start()
    with ReusableThreadingTCPServer(("0.0.0.0", STATUS_PORT), StatusHandler) as httpd:
        httpd.serve_forever()
