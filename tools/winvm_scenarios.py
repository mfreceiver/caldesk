#!/usr/bin/env python3
"""CalDesk Win11 VM 实机端到端验收场景（第二批 / 第三批 / 第四批复演）。

由 tools/winvm.py scenario <batch2|...> 调用，复用 Vm 通道与 tools/caldav_test_server.py。
"""

from __future__ import annotations

import base64
from collections.abc import Callable, Sequence
from contextlib import ExitStack, contextmanager
from dataclasses import dataclass, field
from datetime import datetime, timedelta, timezone
import json
import os
from pathlib import Path
import re
import secrets
import socket
import struct
import subprocess
import sys
import tempfile
import time
from typing import Any
import urllib.error
import urllib.request
import uuid
import zlib

# The error ``winvm.need`` raises; its own module so that the script's copy of winvm.py (``python3 tools/winvm.py
# scenario batch3``) raises the same class this module catches (tools/winvm_errors.py).
from winvm_errors import WvmError

try:
    from zoneinfo import ZoneInfo
except ImportError:  # pragma: no cover
    ZoneInfo = None  # type: ignore[assignment]

ROOT = Path(__file__).resolve().parent.parent
CALDAV_SERVER_SCRIPT = ROOT / "tools" / "caldav_test_server.py"

_WIN_RUN_REG_PATH = r"HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"

_WIN_TO_IANA = {
    "UTC": "UTC",
    "Coordinated Universal Time": "UTC",
    "China Standard Time": "Asia/Shanghai",
    "Tokyo Standard Time": "Asia/Tokyo",
    "Taipei Standard Time": "Asia/Taipei",
    "Singapore Standard Time": "Asia/Singapore",
    "GMT Standard Time": "Europe/London",
    "W. Europe Standard Time": "Europe/Berlin",
    "Central European Standard Time": "Europe/Warsaw",
    "Eastern Standard Time": "America/New_York",
    "Central Standard Time": "America/Chicago",
    "Mountain Standard Time": "America/Denver",
    "Pacific Standard Time": "America/Los_Angeles",
}


def _rgb_max_diff(px: tuple[int, int, int], target: tuple[int, int, int]) -> int:
    return max(abs(px[0] - target[0]), abs(px[1] - target[1]), abs(px[2] - target[2]))


def _resolve_ics_tz(tzid: str, guest_win_tz_id: str, guest_offset_minutes: int):
    clean = tzid.strip().strip('"').lstrip("/")
    if clean.upper() in ("UTC", "ETC/UTC", "GMT"):
        return timezone.utc
    if ZoneInfo is not None:
        mapped = _WIN_TO_IANA.get(clean, clean)
        try:
            return ZoneInfo(mapped)
        except Exception:
            pass
    if clean == guest_win_tz_id:
        return timezone(timedelta(minutes=guest_offset_minutes))
    raise ScenarioFailure(f"Unresolvable iCalendar TZID={tzid!r} (guest={guest_win_tz_id!r})")


def _split_ics_content_line(line: str) -> tuple[str, dict[str, str], str]:
    """Parse an unfolded RFC 5545 content line into (PROP_NAME, params, raw_value), honoring quotes."""
    in_quotes = False
    colon_idx = -1
    semicolons: list[int] = []
    for idx, ch in enumerate(line):
        if ch == '"':
            in_quotes = not in_quotes
        elif not in_quotes:
            if ch == ":" and colon_idx < 0:
                colon_idx = idx
                break
            if ch == ";":
                semicolons.append(idx)
    if in_quotes:
        raise ScenarioFailure(f"Unclosed double quote in iCalendar line: {line!r}")
    if colon_idx < 0:
        raise ScenarioFailure(f"Missing unquoted ':' delimiter in iCalendar line: {line!r}")

    left = line[:colon_idx]
    val = line[colon_idx + 1:]

    parts: list[str] = []
    prev = 0
    for sc in semicolons:
        parts.append(left[prev:sc])
        prev = sc + 1
    parts.append(left[prev:])

    prop_name_raw = parts[0]
    if not re.fullmatch(r"[A-Za-z0-9-]+", prop_name_raw, re.ASCII):
        raise ScenarioFailure(f"Invalid iCalendar property name {prop_name_raw!r} in {line!r}")
    prop_name = prop_name_raw.upper()

    def _split_unquoted_commas(raw_pv: str) -> list[str]:
        items: list[str] = []
        q = False
        start = 0
        for i, c in enumerate(raw_pv):
            if c == '"':
                q = not q
            elif c == "," and not q:
                items.append(raw_pv[start:i])
                start = i + 1
        items.append(raw_pv[start:])
        return items

    params: dict[str, str] = {}
    for p in parts[1:]:
        if "=" not in p:
            raise ScenarioFailure(f"Malformed iCalendar parameter {p!r} without '=' in {line!r}")
        pk, pv = p.split("=", 1)
        if not re.fullmatch(r"[A-Za-z0-9-]+", pk, re.ASCII):
            raise ScenarioFailure(f"Invalid iCalendar parameter name {pk!r} in {line!r}")
        p_key = pk.upper()
        if p_key in params:
            raise ScenarioFailure(f"Duplicate iCalendar parameter {pk!r} in {line!r}")

        parsed_vals: list[str] = []
        for sub in _split_unquoted_commas(pv):
            if any((ord(c) < 0x20 and c != "\t") or ord(c) == 0x7F for c in sub):
                raise ScenarioFailure(f"Control/NUL character in parameter {p!r} of {line!r}")
            if '"' in sub:
                if not (len(sub) >= 2 and sub.startswith('"') and sub.endswith('"') and '"' not in sub[1:-1]):
                    raise ScenarioFailure(f"Malformed quoted parameter value {sub!r} in {line!r}")
                parsed_vals.append(sub[1:-1])
            else:
                if any(bad_ch in sub for bad_ch in (":", ";", '"')):
                    raise ScenarioFailure(f"Forbidden unquoted delimiter in parameter {p!r} of {line!r}")
                parsed_vals.append(sub)
        params[p_key] = ",".join(parsed_vals)
    return prop_name, params, val


def _exception_priority(err: BaseException | None) -> int:
    """Priority ranking for competing failures (strict '>' keeps the first error at each tier)."""
    if err is None:
        return 0
    if isinstance(err, KeyboardInterrupt):
        return 4
    if isinstance(err, SystemExit):
        return 3 if err.code not in (None, 0) else 1
    return 2


def _annotate_exception(exc: BaseException, label: str, secondary: BaseException) -> None:
    extra = f"{label}: {secondary}" if label else str(secondary)
    if hasattr(exc, "add_note"):
        exc.add_note(extra)
    prev = f"{exc.args[0]} ({extra})" if exc.args else extra
    exc.args = (prev,) + exc.args[1:]


def _raise_with_secondary_error(primary: BaseException | None, role: str, secondary: BaseException) -> None:
    """Propagate teardown/restore failures while preserving the highest-priority (and earliest) signal."""
    if primary is None:
        if isinstance(secondary, KeyboardInterrupt):
            raise secondary
        if isinstance(secondary, SystemExit) and secondary.code not in (None, 0):
            raise secondary
        raise ScenarioFailure(f"{role} failed: {secondary}") from secondary

    if _exception_priority(secondary) > _exception_priority(primary):
        winner, loser, tag = secondary, primary, "prior error"
    else:
        winner, loser, tag = primary, secondary, f"{role} also failed"

    if isinstance(winner, (KeyboardInterrupt, SystemExit)):
        _annotate_exception(winner, tag, loser)
        raise winner
    raise ScenarioFailure(f"{winner} ({tag}: {loser})") from loser


def _parse_vevent_dt_to_utc(raw_ics: str, prop_name: str, guest_win_tz_id: str, guest_offset_minutes: int) -> datetime:
    """Strictly parse a VEVENT DTSTART/DTEND (ignoring VALARM/nested components) into UTC datetime."""
    normalized = raw_ics.replace("\r\n", "\n").replace("\r", "\n")
    unfolded = re.sub(r"\n[ \t]", "", normalized)
    in_vevent = False
    nested_depth = 0
    found_line: str | None = None
    target_prefix = prop_name.upper()
    found_params: dict[str, str] | None = None
    found_val: str | None = None
    for line in unfolded.split("\n"):
        stripped = line.strip()
        if not stripped:
            continue
        upper = stripped.upper()
        if upper == "BEGIN:VEVENT":
            in_vevent = True
            nested_depth = 0
            continue
        if upper == "END:VEVENT":
            break
        if not in_vevent:
            continue
        if upper.startswith("BEGIN:"):
            nested_depth += 1
            continue
        if upper.startswith("END:"):
            if nested_depth > 0:
                nested_depth -= 1
            continue
        if nested_depth > 0:
            continue
        if upper.startswith(target_prefix + ":") or upper.startswith(target_prefix + ";"):
            _, found_params, found_val = _split_ics_content_line(line)
            found_line = line
            break
    if found_line is None or found_params is None or found_val is None:
        raise ScenarioFailure(f"Missing {prop_name} inside VEVENT of raw_ics")

    raw_val = found_val
    params = found_params
    val_type = params.get("VALUE")
    if val_type is not None and val_type.upper() != "DATE-TIME":
        raise ScenarioFailure(f"Unsupported VALUE={val_type!r} for {prop_name} DATE-TIME ({found_line!r})")
    if re.fullmatch(r"[0-9]{8}", raw_val, re.ASCII):
        raise ScenarioFailure(f"Expected DATE-TIME for {prop_name}, got DATE value {raw_val!r}")

    has_tzid = "TZID" in params
    tzid = params.get("TZID", "")
    if has_tzid and raw_val.endswith("Z"):
        raise ScenarioFailure(f"Invalid iCalendar {prop_name}: TZID cannot be combined with UTC 'Z' ({found_line!r})")

    if raw_val.endswith("Z"):
        if not re.fullmatch(r"[0-9]{8}T[0-9]{6}Z", raw_val, re.ASCII):
            raise ScenarioFailure(f"Malformed UTC {prop_name} datetime value {raw_val!r}")
        try:
            return datetime.strptime(raw_val, "%Y%m%dT%H%M%SZ").replace(tzinfo=timezone.utc)
        except ValueError as exc:
            raise ScenarioFailure(f"Invalid UTC {prop_name} value {raw_val!r}: {exc}") from None

    if not has_tzid or not tzid:
        raise ScenarioFailure(f"Floating or empty-TZID datetime for {prop_name}: {found_line!r}")

    if not re.fullmatch(r"[0-9]{8}T[0-9]{6}", raw_val, re.ASCII):
        raise ScenarioFailure(f"Malformed TZID {prop_name} datetime value {raw_val!r}")
    try:
        naive = datetime.strptime(raw_val, "%Y%m%dT%H%M%S")
    except ValueError as exc:
        raise ScenarioFailure(f"Invalid {prop_name} datetime value {raw_val!r}: {exc}") from None
    tz = _resolve_ics_tz(tzid, guest_win_tz_id, guest_offset_minutes)
    return naive.replace(tzinfo=tz).astimezone(timezone.utc)


@dataclass
class StepResult:
    name: str
    status: str  # PASS | FAIL | WARN
    detail: str
    evidence: dict = field(default_factory=dict)


class ScenarioFailure(RuntimeError):
    """Raised when a strict E2E scenario assertion fails."""


class ScriptFailedError(ScenarioFailure):
    """A desktop script RAN and failed, as opposed to no answer at all - a timeout, a lost connection, an agent
    that cannot be reached, ``SystemExit`` from the ssh layer. The kind is the class: a caller that must tell the
    two apart tests for it and never reads the message text, which quotes the agent's error and may quote the
    script itself (``tools/winvm_batch3.py`` ``_stop_explorer_if_quiet``). ``detail`` is the agent's error text.
    ``code`` says on which path the agent reported the failure, by the structured fields of its reply - never
    guessed from the text:

    - ``SCRIPT_FAILED``: the ``eval`` reply was ``ok`` and carried PowerShell's error record in its ``error`` field
      (a helper ``Add-Type`` refused, a parser error, a command not found, a ``Stop-Process`` throwing).
    - ``COMMAND_FAILED``: the reply was ``{ok: false, error: 'COMMAND_FAILED', detail: ...}`` - the agent's own
      handler for a command that threw (``winvm-agent.ps1``), raised by ``winvm.need`` as ``WvmError`` and mapped
      here.

    Any other ``WvmError`` code is not a script that ran: it is re-raised as it was."""

    def __init__(self, detail: str, *, code: str = "SCRIPT_FAILED") -> None:
        super().__init__(f"Desktop eval failed: {detail}")
        self.detail = detail
        self.code = code


def _require_caldesk_down_ps(action: str) -> str:
    """Guest-side guard for a script that rewrites CalDesk's live state; throws while CalDesk runs.

    The check runs inside the guest script, right before it touches anything, so the app cannot
    slip in between a host-side check and the write; ``action`` names the guarded step in the error.
    """
    return (
        "$alive = @(Get-Process -Name 'CalDesk' -ErrorAction SilentlyContinue)\n"
        "if ($alive.Count -gt 0) { throw (\"Refusing to " + action + " while CalDesk is running (pid \" + "
        "(($alive | ForEach-Object { $_.Id }) -join ', ') + \"); stop it first\") }\n"
    )


def decode_png_rgba(png_path: Path) -> tuple[int, int, list[tuple[int, int, int, int]]]:
    """Decode an 8-bit RGB/RGBA PNG using Python stdlib only (zlib + struct)."""
    raw = png_path.read_bytes()
    if raw[:8] != b"\x89PNG\r\n\x1a\n":
        raise ValueError(f"Not a PNG: {png_path}")
    pos = 8
    width = height = bit_depth = color_type = 0
    idat_parts: list[bytes] = []
    while pos + 8 <= len(raw):
        length = struct.unpack(">I", raw[pos:pos + 4])[0]
        ctype = raw[pos + 4:pos + 8]
        data = raw[pos + 8:pos + 8 + length]
        pos += 12 + length
        if ctype == b"IHDR":
            width, height, bit_depth, color_type, _, _, _ = struct.unpack(">IIBBBBB", data)
        elif ctype == b"IDAT":
            idat_parts.append(data)
        elif ctype == b"IEND":
            break
    if bit_depth != 8 or color_type not in (2, 6):
        raise ValueError(f"Unsupported PNG format bit={bit_depth} color={color_type}")
    bpp = 3 if color_type == 2 else 4
    stride = width * bpp
    decomp = zlib.decompress(b"".join(idat_parts))

    def paeth(a: int, b: int, c: int) -> int:
        p = a + b - c
        pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
        if pa <= pb and pa <= pc:
            return a
        return b if pb <= pc else c

    pixels: list[tuple[int, int, int, int]] = []
    prev = bytearray(stride)
    idx = 0
    for _ in range(height):
        filt = decomp[idx]
        idx += 1
        row = bytearray(decomp[idx:idx + stride])
        idx += stride
        for x in range(stride):
            left = row[x - bpp] if x >= bpp else 0
            up = prev[x]
            up_left = prev[x - bpp] if x >= bpp else 0
            if filt == 1:
                row[x] = (row[x] + left) & 0xFF
            elif filt == 2:
                row[x] = (row[x] + up) & 0xFF
            elif filt == 3:
                row[x] = (row[x] + ((left + up) >> 1)) & 0xFF
            elif filt == 4:
                row[x] = (row[x] + paeth(left, up, up_left)) & 0xFF
        for x in range(0, stride, bpp):
            r, g, b = row[x], row[x + 1], row[x + 2]
            a = row[x + 3] if bpp == 4 else 255
            pixels.append((r, g, b, a))
        prev = row
    return width, height, pixels


def sample_region_rgb(png_path: Path, x0: int, y0: int, x1: int, y1: int) -> list[tuple[int, int, int]]:
    w, h, pixels = decode_png_rgba(png_path)
    x0, x1 = max(0, x0), min(w, x1)
    y0, y1 = max(0, y0), min(h, y1)
    return [(pixels[y * w + x][0], pixels[y * w + x][1], pixels[y * w + x][2]) for y in range(y0, y1) for x in range(x0, x1)]


class CalDavControl:
    """Starts and controls the disposable Python CalDAV test server on the Linux host."""

    def __init__(self, bind_host: str = "0.0.0.0", lan_host: str = "", port: int = 18440,
                 user: str = "caltest", password: str = "calpass") -> None:
        self.bind_host = bind_host
        self.lan_host = lan_host
        self.port = port
        self.user = user
        self.password = password
        self.control_token = secrets.token_hex(24)
        self._token_file: Path | None = None
        self._log_file = None
        self.proc: subprocess.Popen | None = None
        self.base_url = f"http://{lan_host}:{port}/"
        self.local_url = f"http://127.0.0.1:{port}"

    def start(self, log_path: Path | None = None) -> None:
        tok_fd, tok_name = tempfile.mkstemp(prefix="caldav-ctrl-", dir=str(log_path.parent) if log_path else None)
        self._token_file = Path(tok_name)
        with os.fdopen(tok_fd, "w", encoding="utf-8") as fh:
            fh.write(self.control_token)
        os.chmod(self._token_file, 0o600)

        cmd = [
            sys.executable,
            str(CALDAV_SERVER_SCRIPT),
            "--host", self.bind_host,
            "--port", str(self.port),
            "--user", self.user,
            "--password", self.password,
            "--control-token-file", str(self._token_file),
        ]
        self._log_file = open(log_path, "w", encoding="utf-8") if log_path else None
        out_target = self._log_file if self._log_file is not None else subprocess.DEVNULL
        self.proc = subprocess.Popen(cmd, stdout=out_target, stderr=subprocess.STDOUT, text=True)
        deadline = time.monotonic() + 10
        while time.monotonic() < deadline:
            if self.proc.poll() is not None:
                raise RuntimeError(f"caldav_test_server exited early ({self.proc.returncode}); see {log_path}")
            try:
                self.state()
                return
            except Exception:
                time.sleep(0.15)
        raise RuntimeError("Timed out starting caldav_test_server")

    def stop(self) -> None:
        if self.proc and self.proc.poll() is None:
            self.proc.terminate()
            try:
                self.proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                self.proc.kill()
        self.proc = None
        if self._log_file:
            try:
                self._log_file.close()
            except Exception:
                pass
            self._log_file = None
        if self._token_file and self._token_file.exists():
            try:
                self._token_file.unlink()
            except Exception:
                pass
            self._token_file = None

    def _req(self, method: str, path: str, payload: dict | None = None) -> dict:
        data = None if payload is None else json.dumps(payload).encode("utf-8")
        req = urllib.request.Request(self.local_url + path, data=data, method=method)
        req.add_header("X-Control-Token", self.control_token)
        if data is not None:
            req.add_header("Content-Type", "application/json")
        with urllib.request.urlopen(req, timeout=10) as resp:
            return json.loads(resp.read().decode("utf-8"))

    def state(self) -> dict:
        return self._req("GET", "/_control/state")

    def reset(self, seed: bool = True, tz_offset_minutes: int | None = None) -> dict:
        body: dict = {"seed": seed}
        if tz_offset_minutes is not None:
            body["tz_offset_minutes"] = tz_offset_minutes
        return self._req("POST", "/_control/reset", body)

    def set_offline(self, offline: bool, status: int = 503) -> dict:
        return self._req("POST", "/_control/offline", {"offline": offline, "status": status})

    def delete_calendar(self, slug: str) -> dict:
        return self._req("POST", "/_control/calendar/delete", {"slug": slug})

    def upsert_event(self, slug: str, uid: str, **kwargs) -> dict:
        body: dict = {"slug": slug, "uid": uid}
        if "ics" in kwargs:
            body["ics"] = kwargs["ics"]
        else:
            body["fields"] = kwargs
        return self._req("POST", "/_control/event/upsert", body)

    def arm_bump_on_put(self, slug: str, uid: str, **kwargs) -> dict:
        body: dict = {"slug": slug, "uid": uid}
        if "ics" in kwargs:
            body["ics"] = kwargs["ics"]
        else:
            body["fields"] = kwargs
        return self._req("POST", "/_control/bump_on_put", body)

    def delete_event(self, slug: str, uid: str) -> dict:
        return self._req("POST", "/_control/event/delete", {"slug": slug, "uid": uid})


WS_VISIBLE = 0x10000000


def _has_style(win: dict, bit: int) -> bool:
    return (int(win.get("Style") or 0) & bit) != 0


def _positive_int(value: Any) -> int:
    if isinstance(value, bool) or not isinstance(value, int) or value <= 0:
        return 0
    return int(value)


def _hit_bounds(rect: dict | None) -> dict[str, int] | None:
    """Normalise a UIA rect (x/y/width/height) or Win32 window dict (Left/Top/Width/Height) to requireHitBounds."""
    if not isinstance(rect, dict):
        return None
    if all(k in rect for k in ("x", "y", "width", "height")):
        keys = ("x", "y", "width", "height")
    elif all(k in rect for k in ("Left", "Top", "Width", "Height")):
        keys = ("Left", "Top", "Width", "Height")
    else:
        return None
    vals: list[int] = []
    for k in keys:
        v = rect[k]
        if isinstance(v, bool) or not isinstance(v, (int, float)) or int(v) != v:
            return None
        vals.append(int(v))
    return {"x": vals[0], "y": vals[1], "width": vals[2], "height": vals[3]}


def _format_window_brief(win: Any) -> str:
    if not isinstance(win, dict) or not win:
        return "none"
    hwnd = win.get("Hwnd", win.get("hwnd"))
    hwnd_str = (
        f"0x{int(hwnd):X}({int(hwnd)})"
        if isinstance(hwnd, int) and not isinstance(hwnd, bool)
        else str(hwnd)
    )
    cls = win.get("Class", win.get("class"))
    pid = win.get("Pid", win.get("pid"))
    proc = win.get("Process", win.get("process"))
    title = win.get("Title", win.get("title"))
    rect = _hit_bounds(win)
    rect_str = (
        f"({rect['x']},{rect['y']} {rect['width']}x{rect['height']})"
        if rect is not None
        else "unknown"
    )
    return f"hwnd={hwnd_str} class={cls!r} pid={pid} process={proc!r} title={title!r} rect={rect_str}"


def _format_expected_target(expected: dict[str, Any]) -> str:
    parts: list[str] = []
    if "classes" in expected:
        parts.append(f"classes={expected['classes']!r}")
    if "process" in expected:
        parts.append(f"process={expected['process']!r}")
    if "pid" in expected:
        parts.append(f"pid={expected['pid']}")
    if "hwnd" in expected:
        h = expected["hwnd"]
        parts.append(
            f"hwnd=0x{int(h):X}({int(h)})"
            if isinstance(h, int) and not isinstance(h, bool)
            else f"hwnd={h!r}"
        )
    if "hwnds" in expected:
        parts.append(f"hwnds={expected['hwnds']!r}")
    if "bounds" in expected:
        b = expected["bounds"]
        if isinstance(b, dict) and all(k in b for k in ("x", "y", "width", "height")):
            parts.append(f"bounds=({b['x']},{b['y']} {b['width']}x{b['height']})")
        else:
            parts.append(f"bounds={b!r}")
    for k, v in expected.items():
        if k not in ("classes", "process", "pid", "hwnd", "hwnds", "bounds"):
            parts.append(f"{k}={v!r}")
    return ", ".join(parts) if parts else "none"


def _in_taskbar_row(icon: dict, chevron: dict) -> bool:
    """True when ``icon`` sits on the taskbar's own icon row (the row of the overflow ``chevron``), i.e. not in the
    overflow flyout above it; a promoted icon is on screen without any flyout."""
    try:
        return abs(int(icon["rect"]["cy"]) - int(chevron["rect"]["cy"])) <= max(4, int(chevron["rect"]["height"]) // 2)
    except (KeyError, TypeError, ValueError):
        return False


class CalDeskVmDriver:
    """High-level UIA + input + VM state helper built on tools/winvm.py Vm."""

    # Windows shows its security / consent questions (the firewall "Do you want to allow public and private networks
    # to access this app?" prompt, ...) as a top-most shell dialog of this class. While one is up it owns the
    # foreground and the desktop: the taskbar tray overflow flyout does not open, so no tray click and no foreground
    # verdict is valid. It is NOT a top-level window - window enumeration never lists it, only its 0x0
    # ``Shell_SystemDialogProxy`` placeholder, which is still there after the question is answered - so it is
    # found through the foreground window (agent command ``fg``).
    SYSTEM_DIALOG_CLASS = "Shell_SystemDialog"
    # Taskbar tray overflow flyout. The window outlives the flyout: closed = hidden, showing = visible and not
    # minimized, minimized = stuck (``repair_tray_overflow``).
    TRAY_OVERFLOW_CLASS = "TopLevelWindowForOverflowXamlIsland"
    TRAY_TASKBAR_CLASSES = ("Shell_TrayWnd", "Shell_SecondaryTrayWnd")
    TRAY_MENU_CLASS = "#32768"

    def __init__(self, vm, artifacts_dir: Path, need_fn) -> None:
        self.vm = vm
        self.artifacts = artifacts_dir
        self.artifacts.mkdir(parents=True, exist_ok=True)
        self.need = need_fn
        self._shot_seq = 0
        self._guest_lock_token: str | None = None
        self._owned_backup_roots: set[str] = set()
        self._last_tray_icon_location: str | None = None
        self._last_tray_icon_rect: dict[str, int] | None = None
        self._last_tray_menu_window: dict | None = None

    @contextmanager
    def guest_run_lock(self, label: str):
        """Acquire an exclusive guest-side lock BEFORE touching CalDesk, restarting the agent, or taking/clearing backups,
        so overlapping or post-crash runs never disturb an active run or treat test state as user state."""
        token = secrets.token_hex(12)
        may_have_acquired = False
        try_exc: BaseException | None = None

        def _exec_lock_ps(script: str, marker: str) -> None:
            use_ssh = type(self).desktop_eval is CalDeskVmDriver.desktop_eval and hasattr(self.vm, "run_powershell")
            out = self.vm.run_powershell(script) if use_ssh else self.desktop_eval(script)
            if marker not in (out or ""):
                raise ScenarioFailure(f"guest_run_lock did not confirm {marker!r}: {out!r}")

        acquire_script = f"""
$ErrorActionPreference = 'Stop'
$bakBase = Join-Path $env:LOCALAPPDATA 'CalDesk-e2e-backups'
New-Item -ItemType Directory -Force -Path $bakBase | Out-Null
$lockPath = Join-Path $bakBase 'scenario.lock'
$gatePath = Join-Path $bakBase 'scenario-gate.lock'
$gateFs = $null
$gateDeadline = (Get-Date).AddSeconds(90)
while ($null -eq $gateFs) {{
    try {{
        $gateFs = [IO.File]::Open($gatePath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    }} catch [System.IO.IOException] {{
        if ((Get-Date) -ge $gateDeadline) {{ throw 'Timed out waiting for CalDesk scenario-gate.lock' }}
        Start-Sleep -Milliseconds 30
    }}
}}
try {{
    $staleProof = 'C:/ProgramData/CalDesk/wvm/gate.proof'
    if (Test-Path -LiteralPath $staleProof) {{ Remove-Item -LiteralPath $staleProof -Force -ErrorAction SilentlyContinue }}
    try {{
        $fs = [IO.File]::Open($lockPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    }} catch [IO.IOException] {{
        $holder = ''
        try {{ $holder = [IO.File]::ReadAllText($lockPath, [Text.UTF8Encoding]::new($false)) }} catch {{}}
        throw ("Refusing to start {label}: another scenario run already holds guest lock " + $lockPath + $(if ($holder) {{ " (" + $holder + ")" }} else {{ "" }}))
    }}
    $acquiredHere = $true
    try {{
        $existingBaks = @(Get-ChildItem -LiteralPath $bakBase -Directory -Filter 'e2e-backup-*' -ErrorAction SilentlyContinue)
        if ($existingBaks.Count -gt 0) {{
            $names = ($existingBaks | ForEach-Object {{ $_.FullName }}) -join ', '
            throw ("Refusing to start {label}: existing unrestored backup(s) found (" + $names + "); refusing to overwrite original state")
        }}
        $payload = ([ordered]@{{ token = '{token}'; label = '{label}'; acquiredUtc = [DateTime]::UtcNow.ToString('o') }} | ConvertTo-Json -Compress)
        $bytes = [Text.Encoding]::UTF8.GetBytes($payload)
        $fs.Write($bytes, 0, $bytes.Length)
        $fs.Flush()
        $fs.Dispose()
        $fs = $null
    }} catch {{
        if ($null -ne $fs) {{ try {{ $fs.Dispose() }} catch {{}} }}
        if ($acquiredHere) {{ Remove-Item -LiteralPath $lockPath -Force -ErrorAction SilentlyContinue }}
        throw
    }}
}} finally {{
    if ($null -ne $gateFs) {{ try {{ $gateFs.Dispose() }} catch {{}} }}
}}
Write-Output 'LOCK_ACQUIRED:{token}'
"""
        release_script = f"""
$ErrorActionPreference = 'Stop'
$bakBase = Join-Path $env:LOCALAPPDATA 'CalDesk-e2e-backups'
New-Item -ItemType Directory -Force -Path $bakBase | Out-Null
$lockPath = Join-Path $bakBase 'scenario.lock'
$gatePath = Join-Path $bakBase 'scenario-gate.lock'
$gateFs = $null
$gateDeadline = (Get-Date).AddSeconds(90)
while ($null -eq $gateFs) {{
    try {{
        $gateFs = [IO.File]::Open($gatePath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    }} catch [System.IO.IOException] {{
        if ((Get-Date) -ge $gateDeadline) {{ throw 'Timed out waiting for CalDesk scenario-gate.lock before release' }}
        Start-Sleep -Milliseconds 30
    }}
}}
try {{
    $staleProof = 'C:/ProgramData/CalDesk/wvm/gate.proof'
    if (Test-Path -LiteralPath $staleProof) {{ Remove-Item -LiteralPath $staleProof -Force -ErrorAction SilentlyContinue }}
    if (Test-Path -LiteralPath $lockPath) {{
        $raw = [IO.File]::ReadAllText($lockPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
        if ($raw -and [string]$raw.token -eq '{token}') {{
            $leftBaks = @(Get-ChildItem -LiteralPath $bakBase -Directory -Filter 'e2e-backup-*' -ErrorAction SilentlyContinue)
            if ($leftBaks.Count -gt 0) {{
                $names = ($leftBaks | ForEach-Object {{ $_.FullName }}) -join ', '
                throw ("Refusing to release guest lock " + $lockPath + ": unrestored backup(s) remain: " + $names)
            }}
            Remove-Item -LiteralPath $lockPath -Force -ErrorAction Stop
        }}
    }}
}} finally {{
    if ($null -ne $gateFs) {{ try {{ $gateFs.Dispose() }} catch {{}} }}
}}
Write-Output 'LOCK_RELEASED:{token}'
"""
        try:
            may_have_acquired = True
            _exec_lock_ps(acquire_script, f"LOCK_ACQUIRED:{token}")
            self._guest_lock_token = token
            try:
                setattr(self.vm, "active_guest_lock_token", token)
            except Exception:
                pass
            yield token
        except BaseException as exc:
            try_exc = exc
            raise
        finally:
            prev_token = self._guest_lock_token
            self._guest_lock_token = None
            try:
                if getattr(self.vm, "active_guest_lock_token", None) == token:
                    setattr(self.vm, "active_guest_lock_token", None)
            except Exception:
                pass
            if may_have_acquired:
                try:
                    _exec_lock_ps(release_script, f"LOCK_RELEASED:{token}")
                except BaseException as rel_ex:
                    if try_exc is None:
                        raise
                    try_exc.add_note(f"guest_run_lock release failed (token={prev_token or token}): {rel_ex}")

    def shot(self, name: str, title: str | None = None, process: str | None = "CalDesk", exact_title: bool = False) -> Path:
        self._shot_seq += 1
        args = {}
        if title or process:
            wins = self.windows(title=title, process=process, exact=exact_title)
            if wins:
                args["hwnd"] = wins[0]["Hwnd"]
        data = self.need(self.vm.request("shot", args))
        out = self.artifacts / f"{self._shot_seq:03d}-{name}.png"
        out.write_bytes(base64.b64decode(data["png"]))
        return out

    def desktop_shot(self, name: str) -> Path:
        self._shot_seq += 1
        data = self.need(self.vm.request("shot", {}))
        out = self.artifacts / f"{self._shot_seq:03d}-{name}.png"
        out.write_bytes(base64.b64decode(data["png"]))
        return out

    def guest_utc_offset_minutes(self) -> int:
        out = self.vm.run_powershell("[int][TimeZoneInfo]::Local.GetUtcOffset([DateTime]::UtcNow).TotalMinutes").strip()
        return int(out.splitlines()[-1].strip())

    def guest_timezone_id(self) -> str:
        out = self.vm.run_powershell("[TimeZoneInfo]::Local.Id").strip()
        return out.splitlines()[-1].strip()

    def guest_utc_now(self) -> datetime:
        out = self.vm.run_powershell("[DateTime]::UtcNow.ToString('o')").strip()
        text = out.splitlines()[-1].strip()
        if text.endswith("Z"):
            text = text[:-1] + "+00:00"
        return datetime.fromisoformat(text).astimezone(timezone.utc)

    def guest_today(self) -> datetime:
        out = self.vm.run_powershell("(Get-Date).ToString('yyyy-MM-dd')").strip()
        return datetime.strptime(out.splitlines()[-1].strip(), "%Y-%m-%d")

    def desktop_eval(self, script: str) -> str:
        # ``need`` raises the shared ``WvmError`` (tools/winvm_errors.py) whether it is the imported module's or the
        # script's copy: this catch sees both.
        try:
            res = self.need(self.vm.request("eval", {"script": script}))
        except WvmError as exc:
            # The agent answered, and its answer is its own failure record for the command: {ok: false, error:
            # 'COMMAND_FAILED', detail: ...} (the agent's command handler, winvm-agent.ps1). The script ran up to
            # the point where it threw. Judged by the code only; every other code (agent not running, unreachable,
            # unknown command, a timeout) means nobody can say whether the script ran.
            if exc.code == "COMMAND_FAILED":
                raise ScriptFailedError(exc.detail, code=exc.code) from exc
            raise
        if res.get("error"):
            # The agent ran the script and it threw: its reply carries PowerShell's error record. Raised as its own
            # kind, so that a caller can tell "ran and failed" from "no answer" without reading the text.
            raise ScriptFailedError(str(res["error"]))
        return str(res.get("text") or "").strip()

    def _cred_helper_cs(self) -> str:
        return r"""
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

public class WvmCredStoreV2 {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct CREDENTIAL {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string TargetAlias;
        public string UserName;
    }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredEnumerateW(string filter, uint flags, out int count, out IntPtr pCredentials);
    [DllImport("advapi32.dll")]
    static extern void CredFree(IntPtr buffer);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredDeleteW(string target, uint type, uint flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredWriteW(ref CREDENTIAL userCredential, uint flags);

    public static List<Dictionary<string, object>> Export(string filter) {
        var result = new List<Dictionary<string, object>>();
        int count = 0; IntPtr ptr = IntPtr.Zero;
        if (!CredEnumerateW(filter, 0, out count, out ptr)) {
            int err = Marshal.GetLastWin32Error();
            if (err == 1168) return result; // ERROR_NOT_FOUND
            throw new Win32Exception(err, "CredEnumerateW failed");
        }
        try {
            for (int i = 0; i < count; i++) {
                IntPtr itemPtr = Marshal.ReadIntPtr(ptr, i * IntPtr.Size);
                var c = Marshal.PtrToStructure<CREDENTIAL>(itemPtr);
                if (c.Type != 1) continue; // Only preserve/manage CRED_TYPE_GENERIC (1) that CalDesk owns
                if (c.Persist < 1 || c.Persist > 3)
                    throw new InvalidOperationException("Unsupported persist for restorable generic credential " + c.TargetName + ": " + c.Persist);
                if (string.IsNullOrWhiteSpace(c.TargetName))
                    throw new InvalidOperationException("Generic credential missing TargetName");
                byte[] blob = new byte[c.CredentialBlobSize];
                if (c.CredentialBlobSize > 0 && c.CredentialBlob != IntPtr.Zero)
                    Marshal.Copy(c.CredentialBlob, blob, 0, (int)c.CredentialBlobSize);
                byte[] protectedBlob = System.Security.Cryptography.ProtectedData.Protect(
                    blob, null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
                System.Security.Cryptography.ProtectedData.Unprotect(
                    protectedBlob, null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
                result.Add(new Dictionary<string, object> {
                    { "target", c.TargetName },
                    { "type", c.Type },
                    { "persist", c.Persist },
                    { "user", c.UserName ?? "" },
                    { "comment", c.Comment ?? "" },
                    { "dpapiB64", Convert.ToBase64String(protectedBlob) }
                });
            }
        } finally {
            CredFree(ptr);
        }
        return result;
    }

    public static void DeleteMatching(string filter) {
        int count = 0; IntPtr ptr = IntPtr.Zero;
        if (!CredEnumerateW(filter, 0, out count, out ptr)) {
            int err = Marshal.GetLastWin32Error();
            if (err == 1168) return;
            throw new Win32Exception(err, "CredEnumerateW failed");
        }
        try {
            for (int i = 0; i < count; i++) {
                var c = Marshal.PtrToStructure<CREDENTIAL>(Marshal.ReadIntPtr(ptr, i * IntPtr.Size));
                if (c.Type != 1) continue; // Leave non-generic credentials untouched
                if (!CredDeleteW(c.TargetName, c.Type, 0))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "CredDeleteW failed for " + c.TargetName);
            }
        } finally { CredFree(ptr); }
    }

    public static void ValidateProtected(byte[] protectedBlob) {
        System.Security.Cryptography.ProtectedData.Unprotect(
            protectedBlob, null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
    }

    public static void WriteProtected(string target, uint type, uint persist, string user, string comment, byte[] protectedBlob) {
        byte[] blob = System.Security.Cryptography.ProtectedData.Unprotect(
            protectedBlob, null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
        IntPtr pBlob = blob.Length > 0 ? Marshal.AllocHGlobal(blob.Length) : IntPtr.Zero;
        try {
            if (pBlob != IntPtr.Zero) Marshal.Copy(blob, 0, pBlob, blob.Length);
            var cred = new CREDENTIAL {
                Type = type, TargetName = target, Persist = persist,
                UserName = user, Comment = comment,
                CredentialBlobSize = (uint)blob.Length, CredentialBlob = pBlob
            };
            if (!CredWriteW(ref cred, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CredWriteW failed for " + target);
        } finally {
            if (pBlob != IntPtr.Zero) Marshal.FreeHGlobal(pBlob);
        }
    }

    public static void WritePlain(string target, string user, string secret) {
        byte[] blob = Encoding.Unicode.GetBytes(secret);
        IntPtr pBlob = Marshal.AllocHGlobal(blob.Length);
        try {
            Marshal.Copy(blob, 0, pBlob, blob.Length);
            var cred = new CREDENTIAL {
                Type = 1, TargetName = target, Persist = 2,
                UserName = user, CredentialBlobSize = (uint)blob.Length, CredentialBlob = pBlob
            };
            if (!CredWriteW(ref cred, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CredWriteW failed for " + target);
        } finally { Marshal.FreeHGlobal(pBlob); }
    }

    public static string ReadPlain(string filter, string exactTarget) {
        int count = 0; IntPtr ptr = IntPtr.Zero;
        if (!CredEnumerateW(filter, 0, out count, out ptr)) return "";
        try {
            for (int i = 0; i < count; i++) {
                var c = Marshal.PtrToStructure<CREDENTIAL>(Marshal.ReadIntPtr(ptr, i * IntPtr.Size));
                if (c.TargetName == exactTarget && c.CredentialBlobSize > 0 && c.CredentialBlob != IntPtr.Zero) {
                    byte[] blob = new byte[c.CredentialBlobSize];
                    Marshal.Copy(c.CredentialBlob, blob, 0, (int)c.CredentialBlobSize);
                    return Encoding.Unicode.GetString(blob);
                }
            }
        } finally { CredFree(ptr); }
        return "";
    }
}
"""

    def ensure_cred_helper(self) -> None:
        """Ensure WvmCredStoreV2 is compiled once inside the desktop agent without resending 6KB C# on every eval."""
        status = self.desktop_eval("if ('WvmCredStoreV2' -as [type]) { 'ready' } else { 'missing' }")
        if status.splitlines()[-1].strip() == "ready":
            return
        compact_cs = "\n".join(line.strip() for line in self._cred_helper_cs().splitlines() if line.strip())
        self.desktop_eval(f"""
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security
if (-not ('WvmCredStoreV2' -as [type])) {{
Add-Type -TypeDefinition @"
{compact_cs}
"@ -ReferencedAssemblies 'System.Security.dll'
}}
""")

    def verify_cred_roundtrip(self) -> None:
        """Verify backup/restore preserves unique probe AppData/CredMan, exact Run value, and sibling Run entries."""
        self.ensure_cred_helper()
        probe_nonce = secrets.token_hex(6)
        probe_target = f"CalDesk:e2e-roundtrip-probe-{probe_nonce}"
        probe_secret = f"probe-secret-value-{probe_nonce}"
        sibling_name = f"CalDeskE2ERoundtripSibling_{probe_nonce}"
        sibling_val = rf'"C:\Windows\System32\notepad.exe" --sib-{probe_nonce}'
        probe_caldesk_val = rf'"C:\CalDesk\CalDesk.exe" --probe-{probe_nonce}'
        probe_app_file = f"e2e-probe-{probe_nonce}.txt"
        probe_app_content = f"probe-appdata-{probe_nonce}"
        orig_raw = self.desktop_eval(f"""
$ErrorActionPreference = 'Stop'
$app = Join-Path $env:APPDATA 'CalDesk'
$hasOrigApp = Test-Path -LiteralPath $app
if ($hasOrigApp -and (Test-Path -LiteralPath (Join-Path $app '{probe_app_file}'))) {{
    throw "Probe AppData file already exists: {probe_app_file}"
}}
$runPath = '{_WIN_RUN_REG_PATH}'
$hasOrig = $false
$origVal = $null
if (Test-Path -LiteralPath $runPath) {{
    $p = Get-ItemProperty -LiteralPath $runPath -Name 'CalDesk' -ErrorAction SilentlyContinue
    if ($null -ne $p) {{ $hasOrig = $true; $origVal = [string]$p.CalDesk }}
    $sibExist = Get-ItemProperty -LiteralPath $runPath -Name '{sibling_name}' -ErrorAction SilentlyContinue
    if ($null -ne $sibExist) {{ throw "Probe sibling Run entry already exists: {sibling_name}" }}
}}
$credExist = [WvmCredStoreV2]::ReadPlain('CalDesk*', '{probe_target}')
if ($credExist) {{ throw "Probe CredMan entry already exists: {probe_target}" }}
[ordered]@{{ hasOrig = $hasOrig; origVal = $origVal; hasOrigApp = $hasOrigApp }} | ConvertTo-Json -Compress
""")
        orig_info = json.loads(orig_raw.splitlines()[-1])
        has_orig_run = bool(orig_info.get("hasOrig"))
        orig_run_val = orig_info.get("origVal")
        has_orig_app = bool(orig_info.get("hasOrigApp"))
        expected_caldesk_val = str(orig_run_val) if has_orig_run else probe_caldesk_val

        bak: dict | None = None
        main_exc: BaseException | None = None
        try:
            self.desktop_eval(f"""
$ErrorActionPreference = 'Stop'
$app = Join-Path $env:APPDATA 'CalDesk'
if (-not (Test-Path -LiteralPath $app)) {{ New-Item -ItemType Directory -Force -Path $app | Out-Null }}
[IO.File]::WriteAllText((Join-Path $app '{probe_app_file}'), '{probe_app_content}', (New-Object Text.UTF8Encoding($false)))
[WvmCredStoreV2]::WritePlain('{probe_target}', 'probe-user', '{probe_secret}')
$runPath = '{_WIN_RUN_REG_PATH}'
if (-not (Test-Path -LiteralPath $runPath)) {{ New-Item -Path $runPath -Force | Out-Null }}
Set-ItemProperty -LiteralPath $runPath -Name '{sibling_name}' -Value '{sibling_val}' -ErrorAction Stop
if (-not ${"true" if has_orig_run else "false"}) {{
    Set-ItemProperty -LiteralPath $runPath -Name 'CalDesk' -Value '{probe_caldesk_val}' -ErrorAction Stop
}}
""")
            bak = self.create_verified_backup()
            inner_exc: BaseException | None = None
            try:
                if int(bak.get("credCount", 0)) < 1:
                    raise ScenarioFailure(f"Backup cred roundtrip expected credCount>=1, got {bak}")
                if not bak.get("hadAutostart"):
                    raise ScenarioFailure(f"Autostart roundtrip expected hadAutostart=true, got {bak}")
                if not bak.get("hadAppData"):
                    raise ScenarioFailure(f"AppData roundtrip expected hadAppData=true, got {bak}")
                self.clear_live_app_state(bak)
                after_clear = json.loads(self.desktop_eval(f"""
$ErrorActionPreference = 'Stop'
$app = Join-Path $env:APPDATA 'CalDesk'
$hasApp = Test-Path -LiteralPath $app
$cred = [WvmCredStoreV2]::ReadPlain('CalDesk*', '{probe_target}')
$runPath = '{_WIN_RUN_REG_PATH}'
$calProp = Get-ItemProperty -LiteralPath $runPath -Name 'CalDesk' -ErrorAction SilentlyContinue
$sibProp = Get-ItemProperty -LiteralPath $runPath -Name '{sibling_name}' -ErrorAction SilentlyContinue
[ordered]@{{
    hasApp = $hasApp
    cred = $cred
    hasCal = ($null -ne $calProp)
    sibVal = if ($null -ne $sibProp) {{ [string]$sibProp.{sibling_name} }} else {{ $null }}
}} | ConvertTo-Json -Compress
""").splitlines()[-1])
                if after_clear.get("hasApp") or after_clear.get("cred") != "" or after_clear.get("hasCal"):
                    raise ScenarioFailure(f"Probe AppData, CredMan, or CalDesk Run was not cleared: {after_clear!r}")
                if after_clear.get("sibVal") != sibling_val:
                    raise ScenarioFailure(f"Clear deleted/modified sibling Run entry! {after_clear!r}")
            except BaseException as exc:
                inner_exc = exc
                raise
            finally:
                try:
                    self.restore_app_state(bak)
                except BaseException as restore_exc:
                    _raise_with_secondary_error(inner_exc, "Probe restore", restore_exc)

            restored = json.loads(self.desktop_eval(f"""
$ErrorActionPreference = 'Stop'
$app = Join-Path $env:APPDATA 'CalDesk'
$probeFilePath = Join-Path $app '{probe_app_file}'
$appProbeVal = if (Test-Path -LiteralPath $probeFilePath) {{ [IO.File]::ReadAllText($probeFilePath, [Text.Encoding]::UTF8) }} else {{ $null }}
$cred = [WvmCredStoreV2]::ReadPlain('CalDesk*', '{probe_target}')
$runPath = '{_WIN_RUN_REG_PATH}'
$calProp = Get-ItemProperty -LiteralPath $runPath -Name 'CalDesk' -ErrorAction SilentlyContinue
$sibProp = Get-ItemProperty -LiteralPath $runPath -Name '{sibling_name}' -ErrorAction SilentlyContinue
[ordered]@{{
    appProbeVal = $appProbeVal
    cred = $cred
    calVal = if ($null -ne $calProp) {{ [string]$calProp.CalDesk }} else {{ $null }}
    sibVal = if ($null -ne $sibProp) {{ [string]$sibProp.{sibling_name} }} else {{ $null }}
}} | ConvertTo-Json -Compress
""").splitlines()[-1])
            if restored.get("appProbeVal") != probe_app_content:
                raise ScenarioFailure(f"Restored probe AppData file mismatch: got {restored!r}")
            if restored.get("cred") != probe_secret:
                raise ScenarioFailure(f"Restored probe credential mismatch: got {restored!r}")
            if restored.get("calVal") != expected_caldesk_val:
                raise ScenarioFailure(f"Restored CalDesk autostart value mismatch: expected {expected_caldesk_val!r}, got {restored!r}")
            if restored.get("sibVal") != sibling_val:
                raise ScenarioFailure(f"Autostart restore erased or altered sibling Run entry: {restored!r}")
        except BaseException as exc:
            main_exc = exc
            raise
        finally:
            restore_orig_cal = ""
            if not has_orig_run:
                restore_orig_cal = """
if ((Test-Path -LiteralPath $runPath) -and ($null -ne (Get-ItemProperty -LiteralPath $runPath -Name 'CalDesk' -ErrorAction SilentlyContinue))) {
    Remove-ItemProperty -LiteralPath $runPath -Name 'CalDesk' -ErrorAction Stop
}"""
            else:
                escaped_orig = str(orig_run_val or "").replace("'", "''")
                restore_orig_cal = f"""
if (-not (Test-Path -LiteralPath $runPath)) {{ New-Item -Path $runPath -Force | Out-Null }}
Set-ItemProperty -LiteralPath $runPath -Name 'CalDesk' -Value '{escaped_orig}' -ErrorAction Stop"""
            cleanup_app = ""
            if has_orig_app:
                cleanup_app = f"""
$probePath = Join-Path (Join-Path $env:APPDATA 'CalDesk') '{probe_app_file}'
if (Test-Path -LiteralPath $probePath) {{ Remove-Item -LiteralPath $probePath -Force -ErrorAction Stop }}"""
            else:
                cleanup_app = f"""
$app = Join-Path $env:APPDATA 'CalDesk'
$probePath = Join-Path $app '{probe_app_file}'
if (Test-Path -LiteralPath $probePath) {{ Remove-Item -LiteralPath $probePath -Force -ErrorAction Stop }}
if ((Test-Path -LiteralPath $app) -and (@(Get-ChildItem -LiteralPath $app -Force -ErrorAction Stop).Count -eq 0)) {{
    Remove-Item -LiteralPath $app -Force -ErrorAction Stop
}}"""
            try:
                self.desktop_eval(f"""
$ErrorActionPreference = 'Stop'
if ('WvmCredStoreV2' -as [type]) {{ [WvmCredStoreV2]::DeleteMatching('{probe_target}') }}
$runPath = '{_WIN_RUN_REG_PATH}'
if ((Test-Path -LiteralPath $runPath) -and ($null -ne (Get-ItemProperty -LiteralPath $runPath -Name '{sibling_name}' -ErrorAction SilentlyContinue))) {{
    Remove-ItemProperty -LiteralPath $runPath -Name '{sibling_name}' -ErrorAction Stop
}}
{restore_orig_cal}
{cleanup_app}
""")
            except BaseException as cleanup_exc:
                _raise_with_secondary_error(main_exc, "Probe cleanup", cleanup_exc)

    @staticmethod
    def _ps_validate_creds_json(cred_bak_var: str, parsed_var: str, expected_count_expr: str) -> str:
        """Shared strict creds.json parser & validator used before clear AND before restore."""
        return f"""
if (-not (Test-Path -LiteralPath ${cred_bak_var})) {{ throw "Cred backup missing: ${cred_bak_var}" }}
$credJsonRaw = [IO.File]::ReadAllText(${cred_bak_var}, [Text.Encoding]::UTF8)
${parsed_var} = @()
if ($credJsonRaw.Trim() -and $credJsonRaw.Trim() -ne 'null') {{
    $credArr = $credJsonRaw | ConvertFrom-Json
    foreach ($item in $credArr) {{
        $targetProp = $item.PSObject.Properties['target']
        if ($null -eq $targetProp -or -not ($targetProp.Value -is [string]) -or [string]::IsNullOrWhiteSpace([string]$targetProp.Value)) {{
            throw "Backup cred entry missing string target"
        }}
        $targetStr = [string]$targetProp.Value
        $typeProp = $item.PSObject.Properties['type']
        $persistProp = $item.PSObject.Properties['persist']
        if ($null -eq $typeProp -or $null -eq $typeProp.Value) {{ throw "Backup cred entry missing type" }}
        if ($null -eq $persistProp -or $null -eq $persistProp.Value) {{ throw "Backup cred entry missing persist" }}
        $tv = $typeProp.Value
        $pv = $persistProp.Value
        if (-not ($tv -is [int] -or $tv -is [long] -or $tv -is [uint32] -or $tv -is [uint64] -or $tv -is [byte] -or $tv -is [sbyte] -or $tv -is [int16] -or $tv -is [uint16])) {{
            throw ("Backup cred entry non-integer type: " + $tv.GetType().FullName)
        }}
        if (-not ($pv -is [int] -or $pv -is [long] -or $pv -is [uint32] -or $pv -is [uint64] -or $pv -is [byte] -or $pv -is [sbyte] -or $pv -is [int16] -or $pv -is [uint16])) {{
            throw ("Backup cred entry non-integer persist: " + $pv.GetType().FullName)
        }}
        $typeNum = [uint32]$tv
        $persistNum = [uint32]$pv
        if ($typeNum -ne 1) {{ throw ("Unsupported Win32 credential type (valid Generic=1): " + $typeNum) }}
        if ($persistNum -lt 1 -or $persistNum -gt 3) {{ throw ("Invalid Win32 credential persist (valid 1..3): " + $persistNum) }}
        $userStr = if ($null -ne $item.user) {{ [string]$item.user }} else {{ '' }}
        $commentStr = if ($null -ne $item.comment) {{ [string]$item.comment }} else {{ '' }}
        $b64Prop = $item.PSObject.Properties['dpapiB64']
        if ($null -eq $b64Prop -or -not ($b64Prop.Value -is [string])) {{ throw "Backup cred entry missing dpapiB64" }}
        $bytes = [Convert]::FromBase64String([string]$b64Prop.Value)
        [WvmCredStoreV2]::ValidateProtected($bytes)
        ${parsed_var} += [ordered]@{{
            target = $targetStr; type = $typeNum; persist = $persistNum
            user = $userStr; comment = $commentStr; bytes = $bytes
        }}
    }}
}}
$expectedCredCount = {expected_count_expr}
if ($expectedCredCount -ge 0 -and ${parsed_var}.Count -ne $expectedCredCount) {{
    throw ("Cred backup count mismatch: expected " + $expectedCredCount + ", got " + ${parsed_var}.Count)
}}"""

    def create_verified_backup(self) -> dict:
        """Back up and VERIFY %AppData%\\CalDesk, CredMan, and autostart Run key BEFORE returning."""
        self.ensure_cred_helper()
        cred_check = self._ps_validate_creds_json("credBak", "verArr", "$creds.Count")
        lock_token = self._guest_lock_token or ""
        lock_guard = (
            f"""
$lockPath = Join-Path $bakBase 'scenario.lock'
if (-not (Test-Path -LiteralPath $lockPath)) {{ throw "Guest lock missing before backup ($lockPath)" }}
$lockObj = ([IO.File]::ReadAllText($lockPath, [Text.UTF8Encoding]::new($false))) | ConvertFrom-Json
if (-not $lockObj -or [string]$lockObj.token -ne '{lock_token}') {{
    throw "Guest lock token mismatch before backup"
}}"""
            if lock_token
            else ""
        )
        script = f"""
$ErrorActionPreference = 'Stop'
$bakBase = Join-Path $env:LOCALAPPDATA 'CalDesk-e2e-backups'
{lock_guard}
$existingBaks = @(Get-ChildItem -LiteralPath $bakBase -Directory -Filter 'e2e-backup-*' -ErrorAction SilentlyContinue)
if ($existingBaks.Count -gt 0) {{
    $names = ($existingBaks | ForEach-Object {{ $_.FullName }}) -join ', '
    throw ("Refusing to create backup: prior unrestored backup(s) exist (" + $names + ")")
}}
$bakRoot = Join-Path $bakBase ('e2e-backup-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + ([guid]::NewGuid().ToString('N').Substring(0,6)))
New-Item -ItemType Directory -Force -Path $bakRoot | Out-Null

$app = Join-Path $env:APPDATA 'CalDesk'
$appBak = Join-Path $bakRoot 'appdata'
$hadApp = Test-Path -LiteralPath $app
if ($hadApp) {{
    Copy-Item -LiteralPath $app -Destination $appBak -Recurse -Force
    if (-not (Test-Path -LiteralPath $appBak)) {{ throw "Failed to verify appdata backup at $appBak" }}
}}

$creds = [WvmCredStoreV2]::Export('CalDesk*')
$credBak = Join-Path $bakRoot 'creds.json'
[IO.File]::WriteAllText($credBak, (ConvertTo-Json -InputObject @($creds) -Depth 6 -Compress), (New-Object Text.UTF8Encoding($false)))
{cred_check}

$runPath = '{_WIN_RUN_REG_PATH}'
$runProp = if (Test-Path -LiteralPath $runPath) {{ Get-ItemProperty -LiteralPath $runPath -Name 'CalDesk' -ErrorAction SilentlyContinue }} else {{ $null }}
$autoBak = Join-Path $bakRoot 'autostart.json'
$autoObj = if ($null -ne $runProp) {{
    $autoVal = if ($null -ne $runProp.CalDesk) {{ [string]$runProp.CalDesk }} else {{ '' }}
    [ordered]@{{ exists = $true; value = $autoVal }}
}} else {{
    [ordered]@{{ exists = $false; value = $null }}
}}
[IO.File]::WriteAllText($autoBak, ($autoObj | ConvertTo-Json -Compress), (New-Object Text.UTF8Encoding($false)))
if (-not (Test-Path -LiteralPath $autoBak)) {{ throw "Failed to write autostart backup $autoBak" }}

[ordered]@{{ backupRoot = $bakRoot; hadAppData = $hadApp; credCount = $creds.Count; hadAutostart = $autoObj.exists }} | ConvertTo-Json -Compress
"""
        raw = self.desktop_eval(script)
        return json.loads(raw.splitlines()[-1])

    def clear_live_app_state(self, backup_info: dict) -> None:
        """Clear %AppData%\\CalDesk, CalDesk* CredMan entries, and CalDesk autostart AFTER backup exists."""
        if not backup_info or not backup_info.get("backupRoot"):
            raise ScenarioFailure("Refusing to clear live state without a verified backup")
        bak_root = str(backup_info["backupRoot"])
        expected_cred_count = int(backup_info["credCount"]) if backup_info.get("credCount") is not None else -1
        self.ensure_cred_helper()
        cred_check = self._ps_validate_creds_json("credBak", "parsedCreds", str(expected_cred_count))
        script = f"""
$ErrorActionPreference = 'Stop'
$bakRoot = '{bak_root}'
if (-not (Test-Path -LiteralPath $bakRoot)) {{ throw "Backup missing before clear: $bakRoot" }}
$credBak = Join-Path $bakRoot 'creds.json'
{cred_check}
$autoBak = Join-Path $bakRoot 'autostart.json'
if (-not (Test-Path -LiteralPath $autoBak)) {{ throw "Autostart backup missing before clear: $autoBak" }}
$autoObj = ([IO.File]::ReadAllText($autoBak, [Text.Encoding]::UTF8)) | ConvertFrom-Json
if ($null -eq $autoObj -or $null -eq $autoObj.PSObject.Properties['exists'] -or -not ($autoObj.exists -is [bool])) {{
    throw "Invalid autostart backup JSON: $autoBak"
}}
{_require_caldesk_down_ps('clear')}
$stageApp = Join-Path $bakRoot 'clear-stage-appdata'
$app = Join-Path $env:APPDATA 'CalDesk'
$runPath = '{_WIN_RUN_REG_PATH}'
$movedApp = $false
$clearedCreds = $false
$clearedRun = $false
try {{
    if ((Test-Path -LiteralPath $runPath) -and ($null -ne (Get-ItemProperty -LiteralPath $runPath -Name 'CalDesk' -ErrorAction SilentlyContinue))) {{
        Remove-ItemProperty -LiteralPath $runPath -Name 'CalDesk' -ErrorAction Stop
        $clearedRun = $true
    }}
    $clearedCreds = $true
    [WvmCredStoreV2]::DeleteMatching('CalDesk*')
    $aliveMid = @(Get-Process -Name 'CalDesk' -ErrorAction SilentlyContinue)
    if ($aliveMid.Count -gt 0) {{
        throw ("Refusing to clear: concurrent CalDesk launch detected (pid " + (($aliveMid | ForEach-Object {{ $_.Id }}) -join ', ') + "); rolling back")
    }}
    if (Test-Path -LiteralPath $app) {{
        if (Test-Path -LiteralPath $stageApp) {{ Remove-Item -LiteralPath $stageApp -Recurse -Force }}
        Move-Item -LiteralPath $app -Destination $stageApp -Force
        $movedApp = $true
    }}
    $aliveEnd = @(Get-Process -Name 'CalDesk' -ErrorAction SilentlyContinue)
    if ($aliveEnd.Count -gt 0) {{
        throw ("Refusing to clear: concurrent CalDesk launch detected (pid " + (($aliveEnd | ForEach-Object {{ $_.Id }}) -join ', ') + "); rolling back")
    }}
    if ($movedApp -and (Test-Path -LiteralPath $stageApp)) {{
        Remove-Item -LiteralPath $stageApp -Recurse -Force
    }}
}} catch {{
    $primaryMsg = [string]$_.Exception.Message
    $rollbackErrs = @()
    if ($movedApp -and (Test-Path -LiteralPath $stageApp)) {{
        try {{
            if (-not (Test-Path -LiteralPath $app)) {{
                Move-Item -LiteralPath $stageApp -Destination $app -Force -ErrorAction Stop
            }} else {{
                Get-ChildItem -LiteralPath $stageApp -Force | ForEach-Object {{
                    $dst = Join-Path $app $_.Name
                    if (-not (Test-Path -LiteralPath $dst)) {{
                        Move-Item -LiteralPath $_.FullName -Destination $dst -Force -ErrorAction Stop
                    }} elseif ($_.PSIsContainer -and (Test-Path -LiteralPath $dst -PathType Container)) {{
                        $srcSub = $_.FullName
                        Get-ChildItem -LiteralPath $srcSub -Recurse -File -Force | ForEach-Object {{
                            $rel = $_.FullName.Substring($srcSub.Length).TrimStart([char]92, [char]47)
                            $subDst = Join-Path $dst $rel
                            if (-not (Test-Path -LiteralPath $subDst)) {{
                                $subParent = Split-Path $subDst -Parent
                                if (-not (Test-Path -LiteralPath $subParent)) {{ New-Item -ItemType Directory -Force -Path $subParent | Out-Null }}
                                Move-Item -LiteralPath $_.FullName -Destination $subDst -Force -ErrorAction Stop
                            }}
                        }}
                    }}
                }}
                $leftover = @(Get-ChildItem -LiteralPath $stageApp -Recurse -File -Force -ErrorAction SilentlyContinue)
                if ($leftover.Count -eq 0) {{
                    Remove-Item -LiteralPath $stageApp -Recurse -Force -ErrorAction Stop
                }} else {{
                    $rollbackErrs += ("staged AppData still contains " + $leftover.Count + " file(s) at " + $stageApp)
                }}
            }}
        }} catch {{ $rollbackErrs += ("AppData rollback failed: " + $_.Exception.Message) }}
    }}
    if ($clearedCreds) {{
        try {{
            $existingTargets = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
            foreach ($curCred in @([WvmCredStoreV2]::Export('CalDesk*'))) {{
                if ($curCred -and $curCred.target) {{ [void]$existingTargets.Add([string]$curCred.target) }}
            }}
            foreach ($entry in $parsedCreds) {{
                if (-not $existingTargets.Contains([string]$entry.target)) {{
                    [WvmCredStoreV2]::WriteProtected([string]$entry.target, [uint32]$entry.type, [uint32]$entry.persist, [string]$entry.user, [string]$entry.comment, $entry.bytes)
                }}
            }}
        }} catch {{ $rollbackErrs += ("CredMan rollback failed: " + $_.Exception.Message) }}
    }}
    if ($clearedRun -and $autoObj.exists) {{
        try {{
            if (-not (Test-Path -LiteralPath $runPath)) {{ New-Item -Path $runPath -Force | Out-Null }}
            Set-ItemProperty -LiteralPath $runPath -Name 'CalDesk' -Value ([string]$autoObj.value) -ErrorAction Stop
        }} catch {{ $rollbackErrs += ("Run-key rollback failed: " + $_.Exception.Message) }}
    }}
    if ($rollbackErrs.Count -gt 0) {{
        throw ($primaryMsg + " | rollback errors: " + ($rollbackErrs -join "; "))
    }}
    throw
}}
"""
        self.desktop_eval(script)

    def restore_app_state(self, backup_info: dict | None, cleanup_backup: bool = True) -> None:
        if not backup_info or not backup_info.get("backupRoot"):
            return
        bak_root = str(backup_info["backupRoot"])
        had_app = "true" if backup_info.get("hadAppData") else "false"
        expected_cred_count = int(backup_info["credCount"]) if backup_info.get("credCount") is not None else -1
        cleanup_ps = "true" if cleanup_backup else "false"
        lock_token = self._guest_lock_token or ""
        lock_guard = (
            f"""
$bakBase = Join-Path $env:LOCALAPPDATA 'CalDesk-e2e-backups'
$lockPath = Join-Path $bakBase 'scenario.lock'
if (-not (Test-Path -LiteralPath $lockPath)) {{ throw "Guest lock missing before restore ($lockPath)" }}
$lockObj = ([IO.File]::ReadAllText($lockPath, [Text.UTF8Encoding]::new($false))) | ConvertFrom-Json
if (-not $lockObj -or [string]$lockObj.token -ne '{lock_token}') {{
    throw "Guest lock token mismatch before restore"
}}"""
            if lock_token
            else ""
        )
        self.ensure_cred_helper()
        cred_check = self._ps_validate_creds_json("credBak", "parsedCreds", str(expected_cred_count))
        script = f"""
$ErrorActionPreference = 'Stop'
{lock_guard}

# Phase 1: Validate ALL backup components (AppData staging, cred metadata + DPAPI decryptability, autostart schema/value) BEFORE modifying ANY live state.
$bakRoot = '{bak_root}'
if (-not (Test-Path -LiteralPath $bakRoot)) {{ throw "Backup missing: $bakRoot" }}
{_require_caldesk_down_ps('restore')}
$app = Join-Path $env:APPDATA 'CalDesk'
$appBak = Join-Path $bakRoot 'appdata'
$stageApp = $null

$credBak = Join-Path $bakRoot 'creds.json'
{cred_check}

$autoBak = Join-Path $bakRoot 'autostart.json'
if (-not (Test-Path -LiteralPath $autoBak)) {{ throw "Autostart backup missing: $autoBak" }}
$autoObj = ([IO.File]::ReadAllText($autoBak, [Text.Encoding]::UTF8)) | ConvertFrom-Json
if ($null -eq $autoObj -or $null -eq $autoObj.PSObject.Properties['exists'] -or -not ($autoObj.exists -is [bool])) {{
    throw "Invalid autostart backup JSON: $autoBak"
}}
if ($autoObj.exists) {{
    $valProp = $autoObj.PSObject.Properties['value']
    if ($null -eq $valProp -or -not ($valProp.Value -is [string])) {{
        throw "Invalid autostart backup JSON (exists=true missing string value): $autoBak"
    }}
}}

try {{
    if (${had_app}) {{
        if (-not (Test-Path -LiteralPath $appBak)) {{ throw "AppData backup missing: $appBak" }}
        $stageApp = Join-Path (Split-Path $app -Parent) ('CalDesk-restore-stage-' + [guid]::NewGuid().ToString('N').Substring(0,8))
        Copy-Item -LiteralPath $appBak -Destination $stageApp -Recurse -Force -ErrorAction Stop
        if (-not (Test-Path -LiteralPath $stageApp)) {{ throw "Failed to stage AppData backup at $stageApp" }}
    }}

    # Phase 2: All backup artifacts verified and AppData staged -> re-verify CalDesk is NOT running immediately before modifying live state.
    {_require_caldesk_down_ps('restore (before live-state mutation)')}
    if (Test-Path -LiteralPath $app) {{ Remove-Item -LiteralPath $app -Recurse -Force -ErrorAction Stop }}
    if ($null -ne $stageApp) {{
        Move-Item -LiteralPath $stageApp -Destination $app -Force -ErrorAction Stop
        $stageApp = $null
    }}
    [WvmCredStoreV2]::DeleteMatching('CalDesk*')
    foreach ($entry in $parsedCreds) {{
        [WvmCredStoreV2]::WriteProtected([string]$entry.target, [uint32]$entry.type, [uint32]$entry.persist, [string]$entry.user, [string]$entry.comment, $entry.bytes)
    }}
    $runPath = '{_WIN_RUN_REG_PATH}'
    if ($autoObj.exists) {{
        if (-not (Test-Path -LiteralPath $runPath)) {{
            New-Item -Path $runPath -Force | Out-Null
        }}
        Set-ItemProperty -LiteralPath $runPath -Name 'CalDesk' -Value ([string]$autoObj.value) -ErrorAction Stop
    }} else {{
        if ((Test-Path -LiteralPath $runPath) -and ($null -ne (Get-ItemProperty -LiteralPath $runPath -Name 'CalDesk' -ErrorAction SilentlyContinue))) {{
            Remove-ItemProperty -LiteralPath $runPath -Name 'CalDesk' -ErrorAction Stop
        }}
    }}
    if (${cleanup_ps}) {{
        Remove-Item -LiteralPath $bakRoot -Recurse -Force -ErrorAction Stop
    }}
}} finally {{
    if ($null -ne $stageApp -and (Test-Path -LiteralPath $stageApp)) {{
        Remove-Item -LiteralPath $stageApp -Recurse -Force -ErrorAction SilentlyContinue
    }}
}}
"""
        self.desktop_eval(script)

    def kill_caldesk(self) -> None:
        """Ends every CalDesk process and returns only once none is left.

        The agent stops its targets, waits up to 5 s for them to leave the process table and reports
        whoever is still there along with every Stop-Process error. Survivors get one more poll of up
        to 5 s here, then this fails: no restore or clear may go on under a live app after a kill
        that silently did nothing.
        """
        res = self.need(self.vm.request("kill", {"name": "CalDesk"}))
        if isinstance(res, dict) and (res.get("refused") or res.get("skipped")):
            raise ScenarioFailure(
                f"agent refused or skipped kill for CalDesk: reason={res.get('reason')!r}, skipped={res.get('skipped')!r}"
            )
        errors = res.get("errors") or []
        deadline = time.monotonic() + 5
        while True:
            survivors = self.need(self.vm.request("ps", {"name": "CalDesk"})).get("processes") or []
            if not survivors or time.monotonic() >= deadline:
                break
            time.sleep(0.3)
        if survivors:
            pids = [p.get("id") for p in survivors]
            raise ScenarioFailure(
                f"CalDesk still running after kill (pid {pids}); Stop-Process errors: {errors or 'none'}"
            )

    def launch_and_wait(
        self,
        wait_tray: bool = True,
        timeout: float = 20,
        on_pid: Callable[[int], None] | None = None,
        on_launch: Callable[[dict], None] | None = None,
        on_pending_launch: Callable[..., None] | None = None,
    ) -> int:
        exe_info = self.need(self.vm.request("app"))
        exe_path = str(exe_info["exe"])
        op_id = uuid.uuid4().hex
        if on_pending_launch is not None:
            on_pending_launch(exe_path, op_id)
        res = self.need(self.vm.request("launch", {"exe": exe_path, "opId": op_id}))
        pid = int(res.get("pid") or 0) if isinstance(res, dict) and res.get("pid") else 0
        if on_launch is not None and pid > 0:
            on_launch({
                "pid": pid,
                "path": exe_path,
                "startUtc": str(res.get("processStartUtc") or ""),
            })
        if pid <= 0:
            raise ScenarioFailure(f"launch did not return a valid pid: {res!r}")
        if on_pid is not None and pid > 0:
            on_pid(pid)
        w = self.need(self.vm.request("wait", {"pid": pid, "process": "CalDesk", "timeoutSec": timeout}, timeout=timeout + 15))
        if w.get("timedOut"):
            raise ScenarioFailure(f"CalDesk window for pid {pid} did not appear within timeout")
        win = w.get("window")
        if isinstance(win, dict) and win.get("Pid") and int(win["Pid"]) != pid:
            raise ScenarioFailure(f"CalDesk wait matched external window pid {win['Pid']} instead of launched pid {pid}")
        if wait_tray:
            deadline = time.monotonic() + 10
            while time.monotonic() < deadline:
                logs = self.need(self.vm.request("logs", {"lines": 40}))
                if "Tray: Created" in logs.get("text", ""):
                    break
                time.sleep(0.3)
        time.sleep(0.5)
        return pid

    def windows(self, title: str | None = None, process: str | None = "CalDesk", all_: bool = False, exact: bool = False) -> list[dict]:
        wins = self.need(self.vm.request("windows", {"process": process, "title": None if exact else title, "all": all_}))["windows"]
        if exact and title is not None:
            wins = [w for w in wins if w.get("Title") == title]
        return wins

    def uia_query(self, *, process: str | None = "CalDesk", title: str | None = None,
                  name: str | None = None, control_type: str | None = None,
                  automation_id: str | None = None, hwnd: int | None = None,
                  exact: bool = False, exact_title: bool = False, limit: int = 250) -> dict:
        return self.need(self.vm.request("uia", {
            "process": process,
            "pid": 0,
            "hwnd": hwnd,
            "title": title,
            "exactTitle": exact_title,
            "name": name,
            "automationId": automation_id,
            "controlType": control_type,
            "exact": exact,
            "limit": limit,
        }))

    def uia(self, *, process: str | None = "CalDesk", title: str | None = None,
            name: str | None = None, control_type: str | None = None,
            automation_id: str | None = None, hwnd: int | None = None,
            exact: bool = False, exact_title: bool = False, limit: int = 250) -> list[dict]:
        return self.uia_query(
            process=process,
            title=title,
            name=name,
            control_type=control_type,
            automation_id=automation_id,
            hwnd=hwnd,
            exact=exact,
            exact_title=exact_title,
            limit=limit,
        ).get("items") or []

    def focus_window(self, exact_title: str, process: str | None = "CalDesk") -> dict:
        wins = self.windows(title=exact_title, process=process, exact=True)
        if not wins:
            raise ScenarioFailure(f"Cannot focus missing window {exact_title!r}")
        res = self.need(self.vm.request("activate", {"hwnd": wins[0]["Hwnd"]}))
        time.sleep(0.15)
        return res

    def uia_wait(self, what: str, timeout: float = 12, **kwargs) -> list[dict]:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            items = [it for it in self.uia(**kwargs) if it.get("rect") and not it.get("isOffscreen")]
            if items:
                return items
            time.sleep(0.25)
        raise ScenarioFailure(f"Timed out waiting for UIA element: {what} ({kwargs})")

    def click_uia(self, what: str, *, index: int = 0, button: str = "left", count: int = 1,
                  timeout: float = 10, require_enabled: bool = True, scroll_in_view: bool = False, **kwargs) -> dict:
        deadline = time.monotonic() + timeout
        last = []
        scrolled = 0
        while time.monotonic() < deadline:
            items = self.uia(**kwargs)
            last = items
            usable = [
                it for it in items
                if it.get("rect") and (not require_enabled or it.get("isEnabled"))
            ]
            if (index >= 0 and len(usable) > index) or (index < 0 and len(usable) >= abs(index)):
                t = usable[index]
                r = t["rect"]
                if scroll_in_view and kwargs.get("title") in ("CalDesk", "CalDesk 月视图") and scrolled < 12:
                    sv_list = [s for s in self.uia(title=kwargs["title"], control_type="Pane") if s.get("className") == "ScrollViewer" and s.get("rect")]
                    if sv_list:
                        sv = sv_list[-1]["rect"]
                        sv_top, sv_bot = sv["y"] + 4, sv["y"] + sv["height"] - 4
                        if t.get("isOffscreen") or r["cy"] >= sv_bot:
                            self.need(self.vm.request("scroll", {"x": sv["cx"], "y": sv["cy"], "amount": -5, "horizontal": False}))
                            scrolled += 1
                            time.sleep(0.2)
                            continue
                        if r["cy"] <= sv_top:
                            self.need(self.vm.request("scroll", {"x": sv["cx"], "y": sv["cy"], "amount": 5, "horizontal": False}))
                            scrolled += 1
                            time.sleep(0.2)
                            continue
                if not t.get("isOffscreen") or scroll_in_view:
                    self.need(self.vm.request("click", {"x": r["cx"], "y": r["cy"], "button": button, "count": count, "modifiers": ""}))
                    time.sleep(0.25)
                    return t
            time.sleep(0.25)
        raise ScenarioFailure(f"Could not click UIA element '{what}' ({kwargs}); last={last[:5]}")

    def _save_clipboard(self) -> dict:
        resp = self.need(self.vm.request("clipboard", {"action": "save"}))
        if isinstance(resp, dict) and resp.get("snapshotId"):
            out = {"snapshotId": str(resp["snapshotId"])}
            if resp.get("seq") is not None:
                out["seq"] = int(resp["seq"])
            return out
        return {"text": str((resp or {}).get("text") or "") if isinstance(resp, dict) else ""}

    def _restore_clipboard(
        self,
        snap: dict,
        *,
        expected_seq: int | None = None,
        expected_text: str | None = None,
        preserve_if_seq: int | None = None,
        op_id: str | None = None,
        expected_owner_pid: int | None = None,
        expected_owner_title: str | None = None,
    ) -> dict:
        if "snapshotId" in snap:
            args: dict = {"action": "restore", "snapshotId": snap["snapshotId"]}
        elif (
            expected_seq is not None
            or expected_text is not None
            or preserve_if_seq is not None
            or op_id is not None
            or expected_owner_pid is not None
        ):
            args = {"action": "restore_text", "text": snap.get("text", "")}
        else:
            args = {"text": snap.get("text", "")}
        if expected_seq is not None:
            args["expectedSeq"] = int(expected_seq)
        if expected_text is not None:
            args["expectedText"] = expected_text
        if preserve_if_seq is not None:
            args["preserveIfSeq"] = int(preserve_if_seq)
        if op_id:
            args["opId"] = op_id
        if expected_owner_pid is not None and int(expected_owner_pid) > 0:
            args["expectedOwnerPid"] = int(expected_owner_pid)
            if expected_owner_title:
                args["expectedOwnerTitleContains"] = expected_owner_title
        res = self.need(self.vm.request("clipboard", args))
        if isinstance(res, dict) and res.get("refused"):
            raise ScenarioFailure(
                f"clipboard was concurrently modified before restore (reason={res.get('reason')!r}); preserving new clipboard content"
            )
        return res if isinstance(res, dict) else {}

    def paste_into_uia(self, what: str, text: str, clear: bool = True, **kwargs) -> dict:
        el = self.click_uia(what, **kwargs)
        target_hwnd = int((el or {}).get("windowHwnd") or kwargs.get("hwnd") or 0)
        target_title = str(kwargs.get("title") or (el or {}).get("windowTitle") or "")
        target_proc = str(kwargs.get("process") or "CalDesk")
        focus_name = str((el or {}).get("name") or kwargs.get("name") or "")
        focus_auto_id = str((el or {}).get("automationId") or kwargs.get("automation_id") or "")
        focus_type = str((el or {}).get("controlType") or kwargs.get("control_type") or "")
        fg = (self.need(self.vm.request("fg")) or {}).get("foreground")
        if not isinstance(fg, dict):
            raise ScenarioFailure(f"paste_into_uia({what!r}) could not verify foreground window before typing")
        fg_hwnd = int(fg.get("Hwnd") or 0)
        fg_title = str(fg.get("Title") or "")
        fg_proc = str(fg.get("Process") or "")
        if target_hwnd > 0 and fg_hwnd != target_hwnd:
            raise ScenarioFailure(
                f"paste_into_uia({what!r}) refused: foreground HWND 0x{fg_hwnd:X} ({fg_proc!r}, {fg_title!r}) "
                f"does not match target 0x{target_hwnd:X} ({target_title!r})"
            )
        if target_title and target_title not in fg_title:
            raise ScenarioFailure(
                f"paste_into_uia({what!r}) refused: foreground title {fg_title!r} ({fg_proc!r}) "
                f"does not contain {target_title!r}"
            )
        if target_proc and target_proc.lower() not in fg_proc.lower():
            raise ScenarioFailure(
                f"paste_into_uia({what!r}) refused: foreground process {fg_proc!r} is not {target_proc!r}"
            )
        if target_hwnd <= 0 and fg_hwnd > 0:
            target_hwnd = fg_hwnd
        if not focus_name and not focus_auto_id:
            raise ScenarioFailure(f"paste_into_uia({what!r}) has no target control identity to guard keyboard focus")
        uia_items = self.uia(
            process=target_proc,
            hwnd=target_hwnd or None,
            title=None if target_hwnd else (target_title or None),
            control_type=focus_type or None,
        )
        if uia_items:
            focused_items = [it for it in uia_items if it.get("hasFocus")]
            if not focused_items:
                raise ScenarioFailure(f"paste_into_uia({what!r}) refused: target field does not have UIA keyboard focus")
            for fit in focused_items:
                if (focus_name and str(fit.get("name") or "") != focus_name) or (
                    focus_auto_id and str(fit.get("automationId") or "") != focus_auto_id
                ):
                    raise ScenarioFailure(
                        f"paste_into_uia({what!r}) refused: keyboard focus moved to {fit.get('name')!r}/{fit.get('automationId')!r}"
                    )
        guard: dict = {"requireSendInput": True}
        if target_hwnd > 0:
            guard["hwnd"] = target_hwnd
            guard["requireForegroundHwnd"] = target_hwnd
        if target_title:
            guard["requireTitleContains"] = target_title
        if focus_name:
            guard["requireFocusName"] = focus_name
        if focus_auto_id:
            guard["requireFocusAutomationId"] = focus_auto_id
        if focus_type:
            guard["requireFocusControlType"] = focus_type
        if "requireForegroundHwnd" not in guard and "requireTitleContains" not in guard:
            raise ScenarioFailure(f"paste_into_uia({what!r}) has no foreground window guard")
        if clear:
            clear_res = self.need(
                self.vm.request("key", {"combos": ["ctrl+a", "backspace"], "intervalMs": 50, **guard}, retry=False)
            )
            if isinstance(clear_res, dict) and clear_res.get("refused"):
                raise ScenarioFailure(
                    f"paste_into_uia({what!r}) clear refused: reason={clear_res.get('reason')!r}, fg={clear_res.get('foreground')!r}"
                )
            time.sleep(0.1)
        if text:
            saved_snap = self._save_clipboard()
            clipboard_written = False
            written_seq: int | None = None
            op_id = uuid.uuid4().hex
            primary_err: BaseException | None = None
            try:
                write_args: dict = {"text": text, "opId": op_id}
                if saved_snap.get("seq") is not None:
                    write_args["expectedSeq"] = int(saved_snap["seq"])
                clipboard_written = True
                clip_write = self.need(self.vm.request("clipboard", write_args))
                if isinstance(clip_write, dict) and clip_write.get("refused"):
                    clipboard_written = False
                    if "snapshotId" in saved_snap:
                        try:
                            self.vm.request("clipboard", {"action": "discard", "snapshotId": saved_snap["snapshotId"]})
                        except BaseException:
                            pass
                    raise ScenarioFailure(
                        f"clipboard was concurrently modified before paste_into_uia({what!r}) wrote (reason={clip_write.get('reason')!r}); preserving newer copy"
                    )
                if isinstance(clip_write, dict) and clip_write.get("seq") is not None:
                    written_seq = int(clip_write["seq"])
                key_args: dict = {"combos": ["ctrl+v"], "intervalMs": 50, "requireClipboardText": text, **guard}
                if written_seq is not None:
                    key_args["requireClipboardSeq"] = written_seq
                paste_res = self.need(
                    self.vm.request(
                        "key",
                        key_args,
                        retry=False,
                    )
                )
                if isinstance(paste_res, dict) and paste_res.get("refused"):
                    raise ScenarioFailure(
                        f"paste_into_uia({what!r}) paste refused: reason={paste_res.get('reason')!r}, fg={paste_res.get('foreground')!r}"
                    )
                time.sleep(0.15)
            except BaseException as ex:
                primary_err = ex
                raise
            finally:
                if clipboard_written:
                    try:
                        if written_seq is not None:
                            self._restore_clipboard(
                                saved_snap,
                                expected_seq=written_seq,
                                expected_text=text,
                                op_id=op_id,
                            )
                        else:
                            self._restore_clipboard(
                                saved_snap,
                                preserve_if_seq=saved_snap.get("seq"),
                                op_id=op_id,
                            )
                    except BaseException as restore_ex:
                        if primary_err is None:
                            raise
                        primary_err.add_note(f"clipboard restore failed after paste_into_uia({what!r}): {restore_ex}")
        return el

    def scroll_week_item_into_view(self, name: str, control_type: str = "Button") -> dict:
        """Scroll WeekScrollViewer until the named item's bounding box is strictly inside the viewport."""
        for _ in range(14):
            items = [it for it in self.uia(title="CalDesk", exact_title=True, name=name, control_type=control_type, exact=True) if it.get("rect")]
            sv_list = [s for s in self.uia(title="CalDesk", exact_title=True, control_type="Pane") if s.get("className") == "ScrollViewer" and s.get("rect")]
            if not items or not sv_list:
                raise ScenarioFailure(f"Missing {control_type} '{name}' or ScrollViewer in WeekWindow")
            t = items[0]
            r = t["rect"]
            sv = sv_list[-1]["rect"]
            sv_top, sv_bot = sv["y"] + 6, sv["y"] + sv["height"] - 6
            if not t.get("isOffscreen") and r["y"] >= sv_top and (r["y"] + r["height"]) <= sv_bot:
                return t
            direction = -4 if (r["y"] + r["height"]) > sv_bot or t.get("isOffscreen") else 4
            self.need(self.vm.request("scroll", {"x": sv["cx"], "y": sv["cy"], "amount": direction, "horizontal": False}))
            time.sleep(0.25)
        raise ScenarioFailure(f"Could not bring WeekWindow item '{name}' strictly into ScrollViewer viewport")

    def system_prompts(self) -> list[dict]:
        """A system security / consent prompt standing on the desktop (see SYSTEM_DIALOG_CLASS).

        Observed on the Win11 VM (2026-12-08 22:01, firewall question visibly up): the foreground window was the
        ``Shell_SystemDialog`` itself (458x417, top-most) and neither window listing contained it. The window rows
        are therefore no evidence either way - an earlier version that looked for the placeholder's rectangle said
        "no system prompt" while the question was in the middle of the desktop."""
        foreground = (self.need(self.vm.request("fg", {})) or {}).get("foreground")
        if not isinstance(foreground, dict) or str(foreground.get("Class") or "") != self.SYSTEM_DIALOG_CLASS:
            return []
        return [{"hwnd": foreground.get("Hwnd"), "pid": foreground.get("Pid"), "process": foreground.get("Process"),
                 "title": foreground.get("Title"), "foreground": True}]

    def describe_system_prompts(self, prompts: list[dict] | None = None) -> str:
        prompts = self.system_prompts() if prompts is None else prompts
        if not prompts:
            return "no system prompt on the desktop"
        return "system prompt(s) on the desktop: " + "; ".join(
            f"{p.get('title')!r} (pid {p.get('pid')}, {p.get('process')}, foreground={p.get('foreground')})" for p in prompts
        )

    def tray_overflow_windows(self) -> list[dict]:
        """Explorer's tray-overflow flyout windows, the hidden one included (Windows keeps the window alive after the
        flyout closes)."""
        return [w for w in self.windows(process="explorer", all_=True) if str(w.get("Class")) == self.TRAY_OVERFLOW_CLASS]

    def tray_overflow_open(self) -> bool:
        """True exactly while the flyout is on screen: its window is visible (``WS_VISIBLE``) and not minimized.

        Observed on the Win11 VM (2026-12-09): the closed flyout stays alive as a hidden window that is NOT minimized,
        so "not minimized" alone reported an open flyout all day long."""
        return any(not w.get("Minimized") and _has_style(w, WS_VISIBLE) for w in self.tray_overflow_windows())

    def click_point_guarded(
        self,
        what: str,
        x: int,
        y: int,
        *,
        button: str = "left",
        count: int = 1,
        modifiers: str = "",
        require_hit_hwnd: int | None = None,
        require_hit_hwnds: Sequence[int] | None = None,
        require_hit_pid: int | None = None,
        require_hit_process: str | None = None,
        require_hit_classes: Sequence[str] | None = None,
        require_hit_bounds: dict | None = None,
    ) -> dict:
        """Click ``(x, y)`` only after the guest agent verifies hit-test guards in the same call.

        Raises ``ScenarioFailure`` on a refused click or malformed reply, naming what was clicked, the point,
        expected hit target, actual root and direct windows, agent reason/warnings and desktop prompts."""
        px, py = int(x), int(y)
        args: dict[str, Any] = {
            "x": px,
            "y": py,
            "button": button,
            "count": int(count),
            "modifiers": modifiers,
        }
        expected: dict[str, Any] = {}
        if require_hit_hwnd is not None:
            hwnd_val = _positive_int(require_hit_hwnd)
            if hwnd_val <= 0:
                raise ScenarioFailure(
                    f"click_point_guarded({what!r}) requires positive require_hit_hwnd, got {require_hit_hwnd!r}"
                )
            args["requireHitHwnd"] = hwnd_val
            expected["hwnd"] = hwnd_val
        if require_hit_hwnds is not None:
            hwnds = [_positive_int(h) for h in require_hit_hwnds]
            if not hwnds or any(h <= 0 for h in hwnds):
                raise ScenarioFailure(
                    f"click_point_guarded({what!r}) requires positive require_hit_hwnds, got {require_hit_hwnds!r}"
                )
            args["requireHitHwnds"] = hwnds
            expected["hwnds"] = hwnds
        if require_hit_pid is not None:
            pid_val = _positive_int(require_hit_pid)
            if pid_val <= 0:
                raise ScenarioFailure(
                    f"click_point_guarded({what!r}) requires positive require_hit_pid, got {require_hit_pid!r}"
                )
            args["requireHitPid"] = pid_val
            expected["pid"] = pid_val
        if require_hit_process is not None:
            proc_val = str(require_hit_process).strip()
            if not proc_val:
                raise ScenarioFailure(f"click_point_guarded({what!r}) requires non-empty require_hit_process")
            args["requireHitProcess"] = proc_val
            expected["process"] = proc_val
        if require_hit_classes is not None:
            classes = [str(c) for c in require_hit_classes if str(c)]
            if not classes:
                raise ScenarioFailure(f"click_point_guarded({what!r}) requires non-empty require_hit_classes")
            args["requireHitClasses"] = classes
            expected["classes"] = classes
        if require_hit_bounds is not None:
            bounds = _hit_bounds(require_hit_bounds)
            if bounds is None:
                raise ScenarioFailure(
                    f"click_point_guarded({what!r}) got unreadable require_hit_bounds={require_hit_bounds!r}"
                )
            args["requireHitBounds"] = bounds
            expected["bounds"] = bounds
        if not expected:
            raise ScenarioFailure(f"click_point_guarded({what!r}) at ({px},{py}) requires at least one hit guard")

        data = self.need(self.vm.request("click", args))
        if not isinstance(data, dict):
            raise ScenarioFailure(
                f"guarded click on {what} at ({px},{py}) returned malformed reply {data!r} | "
                f"expected={_format_expected_target(expected)} | {self.describe_system_prompts()}"
            )
        if data.get("refused"):
            reason = data.get("reason") or "unknown"
            warnings = data.get("warnings")
            if warnings is None:
                warnings = []
            actual_hit = data.get("actualHit") if isinstance(data.get("actualHit"), dict) else {}
            root_win = actual_hit.get("root")
            direct_win = actual_hit.get("direct")
            agent_expected = data.get("expectedTarget")
            merged_expected = dict(expected)
            if isinstance(agent_expected, dict):
                for k, v in agent_expected.items():
                    merged_expected.setdefault(k, v)
            raise ScenarioFailure(
                f"guarded click on {what} at ({px},{py}) refused: reason={reason!r} | "
                f"expected={_format_expected_target(merged_expected)} | "
                f"actual root={_format_window_brief(root_win)} | "
                f"actual direct={_format_window_brief(direct_win)} | "
                f"warnings={warnings!r} | {self.describe_system_prompts()}"
            )
        # A non-refused reply must carry the verified hit window: an agent that ignored the guards (older script)
        # answers without ``actualHit``, and that must not pass for a checked click.
        actual_hit = data.get("actualHit")
        if not isinstance(actual_hit, dict) or not isinstance(actual_hit.get("root"), dict):
            raise ScenarioFailure(
                f"guarded click on {what} at ({px},{py}) did not report a verified hit window "
                f"(actualHit={actual_hit!r}) | expected={_format_expected_target(expected)} | "
                f"{self.describe_system_prompts()}"
            )
        return data

    def click_tray_chevron(self, chevron: dict, *, what: str = "tray overflow chevron") -> dict:
        """Click Explorer's tray overflow chevron with taskbar root-class, process and bounds guards."""
        cr = chevron["rect"]
        return self.click_point_guarded(
            what,
            cr["cx"],
            cr["cy"],
            button="left",
            count=1,
            require_hit_classes=self.TRAY_TASKBAR_CLASSES,
            require_hit_process="explorer",
            require_hit_bounds=cr,
        )

    def tray_icon_hit_classes(self, location: str | None = None) -> list[str]:
        """Expected top-level hit window classes for clicking a CalDesk tray icon.

        ``location`` is ``"flyout"`` (overflow flyout window), ``"taskbar"`` (primary/secondary taskbar),
        ``"unknown"`` (no chevron found: allow both sets so the guard still proves the click lands on an
        Explorer tray window), or ``None`` (fall back to ``tray_overflow_open()``)."""
        if location == "flyout":
            return [self.TRAY_OVERFLOW_CLASS]
        if location == "taskbar":
            return list(self.TRAY_TASKBAR_CLASSES)
        if location == "unknown":
            return [self.TRAY_OVERFLOW_CLASS, *self.TRAY_TASKBAR_CLASSES]
        if self.tray_overflow_open():
            return [self.TRAY_OVERFLOW_CLASS]
        return list(self.TRAY_TASKBAR_CLASSES)

    def click_tray_icon(
        self,
        icon: dict,
        *,
        button: str = "left",
        count: int = 1,
        what: str = "CalDesk tray icon",
        location: str | None = None,
    ) -> dict:
        """Click the CalDesk tray icon with Explorer tray-window class, process and bounds guards."""
        r = icon["rect"]
        bounds = _hit_bounds(r)
        loc = location
        if loc is None and self._last_tray_icon_location is not None and bounds == self._last_tray_icon_rect:
            loc = self._last_tray_icon_location
        classes = self.tray_icon_hit_classes(loc)
        return self.click_point_guarded(
            what,
            r["cx"],
            r["cy"],
            button=button,
            count=count,
            require_hit_classes=classes,
            require_hit_process="explorer",
            require_hit_bounds=bounds,
        )

    def repair_tray_overflow(self) -> list[int]:
        """Un-stick a minimized tray-overflow flyout window; returns the handles that had to be restored (``[]`` whenever
        the flyout is healthy, so this may run before every use).

        Observed on the Win11 VM (2026-12-09): the flyout window was minimized - who minimized it was not established; a
        deliberate ``SW_MINIMIZE`` of the shown flyout reproduces the state exactly - and stayed so. The chevron then
        only toggled the visible flag of a minimized window: nothing was painted and the flyout closed again at once,
        while UIA kept listing the tray icons with their rectangles, so a right-click "on the icon" hit the wallpaper
        and left a desktop context menu standing. The guest agent's ``repair-tray-overflow`` command checks window
        identity (hwnd, pid, class, process) in the same call before restoring and closing it."""
        stuck_wins = [w for w in self.tray_overflow_windows() if w.get("Minimized")]
        repaired: list[int] = []
        for w in stuck_wins:
            hwnd = _positive_int(w.get("Hwnd"))
            pid = _positive_int(w.get("Pid"))
            win_class = str(w.get("Class") or "").strip()
            win_proc = str(w.get("Process") or "").strip()
            if hwnd <= 0 or pid <= 0 or not win_class or not win_proc:
                raise ScenarioFailure(
                    f"tray overflow flyout window is minimized but lacks identity fields to repair safely: "
                    f"{_format_window_brief(w)} | {self.describe_system_prompts()}"
                )
            expected = {"hwnd": hwnd, "pid": pid, "class": win_class, "process": win_proc}
            res = self.need(self.vm.request("repair-tray-overflow", expected))
            if not isinstance(res, dict):
                raise ScenarioFailure(
                    f"repair-tray-overflow returned malformed reply {res!r} | expected={expected!r} | "
                    f"{self.describe_system_prompts()}"
                )
            if res.get("refused"):
                expected_rep = res.get("expected") if isinstance(res.get("expected"), dict) else expected
                raise ScenarioFailure(
                    f"repair-tray-overflow refused for hwnd 0x{hwnd:X}({hwnd}): reason={res.get('reason')!r} | "
                    f"expected={expected_rep!r} | actual={_format_window_brief(res.get('actual'))} | "
                    f"{self.describe_system_prompts()}"
                )
            final = res.get("final") if isinstance(res.get("final"), dict) else {}
            # ``closed`` must be a real true and the flyout must not be minimized: an agent that counts a still-minimized
            # window as "closed" (it is not on screen either) must not pass here.
            if res.get("closed") is not True or final.get("minimized") is True:
                raise ScenarioFailure(
                    f"repair-tray-overflow did not close flyout hwnd 0x{hwnd:X}({hwnd}): "
                    f"expected={expected!r} | actual final={res.get('final')!r} "
                    f"how={res.get('how')!r} restored={res.get('restored')!r} "
                    f"foreground={_format_window_brief(res.get('foreground'))} | the flyout cannot be shown, "
                    f"restart explorer.exe and rerun | {self.describe_system_prompts()}"
                )
            repaired.append(hwnd)
        if repaired:
            # The repair replies are checked against a fresh listing: the chevron click that follows trusts it.
            still = [int(w.get("Hwnd") or 0) for w in self.tray_overflow_windows() if w.get("Minimized")]
            if still:
                raise ScenarioFailure(
                    f"tray overflow flyout window(s) {still} are still minimized after repair-tray-overflow reported them "
                    f"closed: the flyout cannot be shown, restart explorer.exe and rerun | "
                    f"{self.describe_system_prompts()}"
                )
        return repaired

    def open_tray_overflow_icon(self) -> dict:
        # Locale-neutral tray overflow lookup: see whether the CalDesk icon is really on screen; otherwise toggle the
        # leftmost SystemTrayIcon button (the overflow chevron) in Explorer until the flyout shows it.
        self._last_tray_icon_location = None
        self._last_tray_icon_rect = None

        def find_caldesk():
            return [
                it for it in self.uia(process="explorer", name="CalDesk", control_type="Button", exact=True)
                if it.get("rect") and not it.get("isOffscreen")
            ]

        def remember(icon: dict) -> dict:
            if chevron is None:
                self._last_tray_icon_location = "unknown"
            elif _in_taskbar_row(icon, chevron):
                self._last_tray_icon_location = "taskbar"
            else:
                self._last_tray_icon_location = "flyout"
            self._last_tray_icon_rect = _hit_bounds(icon.get("rect"))
            return icon

        tray_btns = [
            it for it in self.uia(process="explorer", automation_id="SystemTrayIcon", control_type="Button")
            if it.get("rect") and not it.get("isOffscreen")
        ]
        chevron = min(tray_btns, key=lambda it: it["rect"]["x"]) if tray_btns else None
        # UIA lists the icons of the overflow with their rectangles whether or not the flyout is painted (see
        # repair_tray_overflow), so the icon's rectangle only tells where to click once the flyout is on screen.
        for _ in range(3):
            icons = find_caldesk()
            if icons and (chevron is None or self.tray_overflow_open() or _in_taskbar_row(icons[0], chevron)):
                return remember(icons[0])
            if chevron is None:
                break
            if self.tray_overflow_open():
                time.sleep(0.55)  # the flyout is up but holds no CalDesk icon yet: toggling would only close it
                continue
            self.repair_tray_overflow()
            self.click_tray_chevron(chevron)
            time.sleep(0.55)
        try:
            icons = self.uia_wait("CalDesk tray icon", timeout=6, process="explorer", name="CalDesk", control_type="Button")
        except ScenarioFailure as ex:
            # "Timed out waiting for UIA element" alone cannot be acted on. Name the two states seen in practice:
            # the flyout never opened (something owns the desktop), or it is open but the icon is not in it.
            raise ScenarioFailure(
                f"{ex} | tray overflow flyout open={self.tray_overflow_open()} | {self.describe_system_prompts()}"
            ) from None
        if chevron is not None and not (self.tray_overflow_open() or _in_taskbar_row(icons[0], chevron)):
            raise ScenarioFailure(
                f"CalDesk tray icon is listed by UIA at {icons[0].get('rect')} but the tray overflow flyout is not on "
                f"screen - clicking there would hit whatever lies under it | tray overflow flyout "
                f"open={self.tray_overflow_open()} | {self.describe_system_prompts()}"
            )
        return remember(icons[0])

    def get_tray_menu_items(self) -> list[dict]:
        self._last_tray_menu_window = None
        icon = self.open_tray_overflow_icon()
        self.click_tray_icon(icon, button="right", count=1, what="CalDesk tray icon (context menu)")
        deadline = time.monotonic() + 4
        while time.monotonic() < deadline:
            data = self.need(self.vm.request("menu", {"process": "CalDesk"}))
            items = data.get("items") or []
            if items:
                menu_win = data.get("menuWindow")
                if not isinstance(menu_win, dict):
                    menu_wins = data.get("menuWindows") or []
                    menu_win = menu_wins[0] if menu_wins and isinstance(menu_wins[0], dict) else None
                self._last_tray_menu_window = dict(menu_win) if isinstance(menu_win, dict) else None
                return items
            time.sleep(0.15)
        raise ScenarioFailure("Native tray context menu (#32768) did not appear")

    def click_tray_menu(self, menu_item: str, *, on_before_open=None, on_menu_open=None) -> None:
        """Right-click the tray icon and click ``menu_item``.

        ``on_before_open`` runs before the overflow flyout is touched - the last moment at which the foreground can
        be sampled as the user left it. ``on_menu_open`` runs while the native context menu is up."""
        if on_before_open is not None:
            on_before_open()
        items = self.get_tray_menu_items()
        if on_menu_open is not None:
            on_menu_open()
        matches = [it for it in items if not it.get("Separator") and menu_item in (it.get("Text") or "")]
        if not matches:
            raise ScenarioFailure(f"Tray menu item '{menu_item}' not found in #32768 menu: {items}")
        menu_win = self._last_tray_menu_window
        menu_hwnd = _positive_int(menu_win.get("Hwnd")) if isinstance(menu_win, dict) else 0
        menu_pid = _positive_int(menu_win.get("Pid")) if isinstance(menu_win, dict) else 0
        menu_bounds = _hit_bounds(menu_win) if isinstance(menu_win, dict) else None
        if (
            menu_hwnd <= 0
            or menu_pid <= 0
            or menu_bounds is None
            or menu_bounds["width"] <= 0
            or menu_bounds["height"] <= 0
        ):
            raise ScenarioFailure(
                f"Cannot click tray menu item {menu_item!r}: #32768 menu window identity/bounds could not be "
                f"determined (menuWindow={menu_win!r}) | {self.describe_system_prompts()}"
            )
        t = matches[0]
        self.click_point_guarded(
            f"tray menu item {menu_item!r}",
            t["Cx"],
            t["Cy"],
            button="left",
            count=1,
            require_hit_hwnd=menu_hwnd,
            require_hit_pid=menu_pid,
            require_hit_classes=[self.TRAY_MENU_CLASS],
            require_hit_bounds=menu_bounds,
        )
        time.sleep(0.4)

    def wait_window_gone(self, title: str, timeout: float = 10) -> None:
        w = self.need(self.vm.request("wait", {"process": "CalDesk", "title": title, "gone": True, "timeoutSec": timeout}, timeout=timeout + 10))
        if not w.get("gone"):
            raise ScenarioFailure(f"Window '{title}' did not close within {timeout}s")

    def wait_window_open(self, title: str, timeout: float = 10) -> dict:
        w = self.need(self.vm.request("wait", {"process": "CalDesk", "title": title, "timeoutSec": timeout}, timeout=timeout + 10))
        if w.get("timedOut"):
            raise ScenarioFailure(f"Window '{title}' did not open within {timeout}s")
        return w["window"]

    def wait_exact_window_open(self, exact_title: str, timeout: float = 10) -> dict:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            wins = self.windows(title=exact_title, process="CalDesk", exact=True)
            if wins:
                return wins[0]
            time.sleep(0.2)
        raise ScenarioFailure(f"Exact window '{exact_title}' did not open within {timeout}s")

    def find_msgbox(self, title_substr: str, expected_text_substr: str | None = None, timeout: float = 8) -> tuple[dict, list[dict], str]:
        """Wait for a native MessageBoxW window and return (win, children, joined_static_text)."""
        deadline = time.monotonic() + timeout
        win = None
        while time.monotonic() < deadline:
            wins = self.windows(title=title_substr, process="CalDesk")
            if wins:
                win = wins[0]
                break
            time.sleep(0.2)
        if not win:
            raise ScenarioFailure(f"MessageBox '{title_substr}' did not appear")

        children = self.need(self.vm.request("children", {"hwnd": int(win["Hwnd"])})).get("items") or []
        texts = [c.get("Title", "") for c in children if c.get("Class") == "Static" and c.get("Title")]
        joined = "\n".join(texts)
        if expected_text_substr and expected_text_substr not in joined:
            raise ScenarioFailure(f"MessageBox '{title_substr}' text mismatch: expected {expected_text_substr!r} in {joined!r}")
        return win, children, joined

    def resolve_msgbox_button(self, title_substr: str, children: list[dict], button_names: list[str]) -> dict:
        for bname in button_names:
            btns = [
                c for c in children
                if c.get("Class") == "Button" and c.get("Width", 0) > 0
                and (c.get("Title", "").replace("&", "") == bname or bname in c.get("Title", "").replace("&", ""))
            ]
            if btns:
                return btns[0]
        raise ScenarioFailure(f"MessageBox '{title_substr}' missing buttons {button_names}; children={children}")

    def click_resolved_msgbox_button(self, button: dict) -> None:
        cx = int(button["Left"] + button["Width"] // 2)
        cy = int(button["Top"] + button["Height"] // 2)
        self.need(self.vm.request("click", {"x": cx, "y": cy, "button": "left", "count": 1, "modifiers": ""}))
        time.sleep(0.35)

    def assert_msgbox_and_click(self, title_substr: str, button_names: list[str], expected_text_substr: str | None = None) -> str:
        """Find native MessageBoxW window by title, optionally verify prompt text, click button."""
        _, children, joined = self.find_msgbox(title_substr, expected_text_substr=expected_text_substr)
        btn = self.resolve_msgbox_button(title_substr, children, button_names)
        self.click_resolved_msgbox_button(btn)
        return joined

    def wait_sync_idle(self, timeout: float = 20) -> str:
        deadline = time.monotonic() + timeout
        last_status = ""
        while time.monotonic() < deadline:
            children = self.uia(title="CalDesk", exact_title=True, automation_id="WorkspaceSyncStatus", control_type="Button")
            names = [str(c.get("name") or "") for c in children if c.get("rect") and not c.get("isOffscreen")]
            last_status = ""
            if len(names) == 1 and names[0].startswith("同步状态："):
                last_status = names[0].removeprefix("同步状态：").strip()
            if last_status and "同步中" not in last_status:
                return last_status
            time.sleep(0.4)
        return last_status

    def events_and_wer(self) -> dict:
        data = self.need(self.vm.request("events", {"hours": 1, "count": 20, "pattern": "CalDesk"}))
        errors = data.get("errors") or []
        if errors:
            raise ScenarioFailure(f"Event log / WER telemetry query failed on VM: {errors}")
        return data


def _visible_week_texts(drv: CalDeskVmDriver) -> list[str]:
    return [it.get("name", "") for it in drv.uia(title="CalDesk", exact_title=True) if it.get("name")]


def _batch2_month_roundtrip(drv, today: str):
    initial = drv.wait_exact_window_open("CalDesk")
    drv.click_uia("展开工作区", title="CalDesk", exact_title=True, automation_id="WorkspaceToggle", control_type="Button")
    drv.click_uia("切换至月视图", title="CalDesk", exact_title=True, automation_id="WorkspaceMonth", control_type="Button")
    time.sleep(0.5)
    shot = drv.shot("month-view", title="CalDesk", exact_title=True)
    drv.click_uia("选择今日", title="CalDesk", exact_title=True, automation_id=f"WorkspaceDay-{today}", control_type="Text")
    time.sleep(0.3)
    texts = _visible_week_texts(drv)
    if "CalTest AllDay Today" not in texts:
        raise ScenarioFailure(f"Month detail missing 'CalTest AllDay Today': {texts}")
    drv.click_uia("切换至周视图", title="CalDesk", exact_title=True, automation_id="WorkspaceWeek", control_type="Button")
    current = drv.wait_exact_window_open("CalDesk")
    if not initial.get("Hwnd") or current.get("Hwnd") != initial.get("Hwnd"):
        raise ScenarioFailure("Workspace window changed during month/week navigation")
    if not any("CalTest AllDay Today" in text for text in _visible_week_texts(drv)):
        raise ScenarioFailure("Week view missing today’s seeded event")
    drv.click_uia("收起工作区", title="CalDesk", exact_title=True, automation_id="WorkspaceToggle", control_type="Button")
    return shot


def _batch2_delete_event(drv, name: str, confirm: bool):
    drv.click_uia("打开事项编辑器", title="CalDesk", name=name, control_type="Button", scroll_in_view=True)
    drv.wait_window_open("编辑事项")
    drv.click_uia("删除事项", title="编辑事项", name="删除", control_type="Button")
    drv.assert_msgbox_and_click("删除事项", ["Yes", "是"] if confirm else ["No", "否"])
    if not confirm:
        drv.click_uia("关闭编辑器", title="编辑事项", name="取消", control_type="Button")
    drv.wait_window_gone("编辑事项")


def _redact(text: str, lan_host: str) -> str:
    return text.replace(lan_host, "<lan-host>") if lan_host else text


def infer_lan_host_for_target(target: str) -> str:
    """Resolve the local interface IP that routes to the SSH target host."""
    host = target.rsplit("@", 1)[-1].split(":", 1)[0]
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
        sock.connect((host, 22))
        return sock.getsockname()[0]


def run_batch2(vm, artifacts_dir: Path, need_fn, lan_host: str = "", port: int = 18440) -> int:
    resolved_host = lan_host or infer_lan_host_for_target(vm.target)
    srv = CalDavControl(lan_host=resolved_host, port=port)
    drv = CalDeskVmDriver(vm, artifacts_dir, need_fn)
    steps: list[StepResult] = []
    backup_info: dict | None = None
    overall_ok = False
    error_message: str | None = None

    def record(name: str, status: str, detail: str, **evidence) -> None:
        clean_detail = _redact(detail, resolved_host)
        steps.append(StepResult(name, status, clean_detail, evidence))
        mark = "PASS" if status == "PASS" else ("WARN" if status == "WARN" else "FAIL")
        print(f"  {mark:4s}  {name} — {clean_detail}")

    print(f"==> 开始第二批 Win11 实机端到端验收（端口 {port}）")
    restore_err: str | None = None
    pending_fatal: BaseException | None = None
    lock_stack = ExitStack()
    lock_acquired = False
    try:
        lock_stack.enter_context(drv.guest_run_lock("batch2"))
        lock_acquired = True
        # Prove backup/restore preserves disposable CredMan, hadAutostart=true, and sibling Run entry
        drv.kill_caldesk()
        drv.verify_cred_roundtrip()

        run_started_utc = drv.guest_utc_now() - timedelta(seconds=2)
        baseline_wer = {r["path"] for r in (drv.events_and_wer().get("werReports") or []) if r.get("path")}
        guest_offset = drv.guest_utc_offset_minutes()
        guest_win_tz_id = drv.guest_timezone_id()
        guest_today_dt = drv.guest_today()
        srv.start(log_path=artifacts_dir / "caldav-server.log")
        srv.reset(seed=True, tz_offset_minutes=guest_offset)
        now = datetime.now(timezone.utc)
        del_start = (now + timedelta(hours=3)).replace(minute=0, second=0, microsecond=0)
        srv.upsert_event(
            "work",
            "caltest-delete-target",
            summary="CalTest Delete Target",
            start_utc=del_start.strftime("%Y%m%dT%H%M%SZ"),
            end_utc=(del_start + timedelta(minutes=30)).strftime("%Y%m%dT%H%M%SZ"),
        )
        pdot_start = (now + timedelta(hours=2, minutes=30)).replace(minute=0, second=0, microsecond=0)
        srv.upsert_event(
            "personal",
            "caltest-personal-dot",
            summary="CalTest Personal Dot",
            start_utc=pdot_start.strftime("%Y%m%dT%H%M%SZ"),
            end_utc=(pdot_start + timedelta(minutes=30)).strftime("%Y%m%dT%H%M%SZ"),
        )
        wf_start = (now + timedelta(hours=3, minutes=30)).replace(minute=0, second=0, microsecond=0)
        srv.upsert_event(
            "work",
            "writefail-target",
            summary="CalTest WriteFail Target",
            start_utc=wf_start.strftime("%Y%m%dT%H%M%SZ"),
            end_utc=(wf_start + timedelta(minutes=30)).strftime("%Y%m%dT%H%M%SZ"),
        )

        # Back up & verify BEFORE clearing live state so even a partial clear still restores in finally
        backup_info = drv.create_verified_backup()
        drv.clear_live_app_state(backup_info)
        record(
            "隔离环境与测试服务器准备",
            "PASS",
            f"凭据备份还原自检通过；已备份（hadApp={backup_info.get('hadAppData')}, creds={backup_info.get('credCount')}, auto={backup_info.get('hadAutostart')}）并清零",
            hadAppData=backup_info.get("hadAppData"),
            credCount=backup_info.get("credCount"),
            hadAutostart=backup_info.get("hadAutostart"),
        )

        # 1. Discovery, colors, Holidays read-only row binding, save & password-free restart
        drv.launch_and_wait()
        drv.click_tray_menu("设置")
        drv.wait_window_open("设置")
        drv.paste_into_uia("服务器地址", srv.base_url, title="设置", name="服务器地址", control_type="Edit")
        drv.paste_into_uia("用户名", srv.user, title="设置", name="用户名", control_type="Edit")
        drv.paste_into_uia("密码", srv.password, title="设置", name="密码", control_type="Edit")
        drv.click_uia("测试连接并发现日历", title="设置", name="测试连接并发现日历", control_type="Button")

        deadline = time.monotonic() + 15
        settings_texts: list[str] = []
        while time.monotonic() < deadline:
            items = drv.uia(title="设置")
            settings_texts = [it.get("name", "") for it in items if it.get("name")]
            if any("发现 3 个日历" in t for t in settings_texts):
                break
            time.sleep(0.3)
        if not any("发现 3 个日历" in t for t in settings_texts):
            raise ScenarioFailure(f"Discovery did not report 3 calendars; texts={settings_texts}")

        drv.click_uia("保存", title="设置", name="保存", control_type="Button")
        drv.wait_window_gone("设置", timeout=15)
        time.sleep(1.5)
        status_after_save = drv.wait_sync_idle(timeout=20)

        # Reopen Settings to verify Work/Personal/Holidays, row-bound 只读 badge, color swatches, & password hint
        drv.click_tray_menu("设置")
        drv.wait_window_open("设置")
        reopen_items = drv.uia(title="设置")
        reopen_texts = [it.get("name", "") for it in reopen_items if it.get("name")]
        if not any("已保存密码" in t for t in reopen_texts):
            raise ScenarioFailure(f"Saved-password hint missing on Settings reopen: {reopen_texts}")
        row_boxes = {
            name: next((it["rect"] for it in reopen_items if it.get("controlType") == "CheckBox" and it.get("name") == name and it.get("rect")), None)
            for name in ("Work", "Personal", "Holidays")
        }
        if not all(row_boxes.values()):
            raise ScenarioFailure(f"Missing calendar CheckBox rows: {row_boxes}")
        ro_badges = [it["rect"] for it in reopen_items if it.get("name") == "只读" and it.get("rect")]
        if len(ro_badges) != 1:
            raise ScenarioFailure(f"Expected exactly 1 '只读' badge, got {len(ro_badges)}")
        ro_y = ro_badges[0]["cy"]
        hol_y = row_boxes["Holidays"]["cy"]
        if not (abs(ro_y - hol_y) <= 28 and abs(ro_y - row_boxes["Work"]["cy"]) > 30 and abs(ro_y - row_boxes["Personal"]["cy"]) > 30):
            raise ScenarioFailure(f"'只读' badge y={ro_y} not uniquely bound to Holidays row y={hol_y} ({row_boxes})")

        # Assert color swatches rendered for all 3 calendar rows (non-grey saturated swatch pixels on each row)
        shot_settings = drv.shot("settings-calendars", title="设置")
        set_win = drv.windows(title="设置")[0]
        for cal_name, r_box in row_boxes.items():
            # Swatches lie to the right of the checkbox in the same row
            rx0 = max(10, r_box["x"] - set_win["Left"] + 160)
            ry0 = max(10, r_box["y"] - set_win["Top"] - 4)
            rgb = sample_region_rgb(shot_settings, rx0, ry0, rx0 + 260, ry0 + r_box["height"] + 8)
            saturated = [p for p in rgb if max(p) - min(p) > 40]
            if len(saturated) < 20:
                raise ScenarioFailure(f"Calendar row '{cal_name}' missing rendered color swatches")

        drv.click_uia("默认日历下拉", title="设置", name="默认日历", control_type="ComboBox")
        time.sleep(0.35)
        try:
            drv.click_uia("选择默认日历Work", title="设置", name="Work", control_type="ListItem", exact=True)
        except ScenarioFailure:
            drv.click_uia("选择默认日历Work", title="设置", name="Work", exact=True, index=-1)
        time.sleep(0.2)
        drv.click_uia("保存设置", title="设置", name="保存", control_type="Button")
        drv.wait_window_gone("设置")
        record("首次发现、颜色与只读标识", "PASS", "发现 Work/Personal/Holidays，只读徽标精确绑定 Holidays，色板与已存密码提示已验", shot=str(shot_settings))

        # Check WeekWindow screen-Y ordering, scroll into viewport, and verify distinct dot & ongoing title pixels
        week_win = drv.wait_exact_window_open("CalDesk")
        dpi_scale = (week_win.get("Dpi") or 96) / 96.0
        week_items = drv.uia(title="CalDesk", exact_title=True)
        btn_y = {}
        for must_see in ("CalTest AllDay Today", "CalTest Past Hidden", "CalTest Ongoing Now", "CalTest Personal Dot", "CalTest Upcoming"):
            matches = [it for it in week_items if it.get("controlType") == "Button" and it.get("name") == must_see and it.get("rect")]
            if not matches:
                raise ScenarioFailure(f"WeekWindow missing seeded event button {must_see!r}")
            btn_y[must_see] = matches[0]["rect"]["y"]
        if not (btn_y["CalTest AllDay Today"] < btn_y["CalTest Past Hidden"] < btn_y["CalTest Ongoing Now"] < btn_y["CalTest Upcoming"]):
            raise ScenarioFailure(f"Unexpected vertical order in WeekWindow: {btn_y}")

        # Scroll CalTest Ongoing Now and CalTest Personal Dot strictly inside WeekScrollViewer viewport before screenshot
        drv.scroll_week_item_into_view("CalTest Ongoing Now", control_type="Button")
        drv.scroll_week_item_into_view("CalTest Personal Dot", control_type="Button")
        sv_rect = [s for s in drv.uia(title="CalDesk", exact_title=True, control_type="Pane") if s.get("className") == "ScrollViewer" and s.get("rect")][-1]["rect"]
        sv_top, sv_bot = sv_rect["y"] + 4, sv_rect["y"] + sv_rect["height"] - 4
        shot_week = drv.shot("week-seeded", title="CalDesk", exact_title=True)

        # Sample strictly inside the Text control for CalTest Ongoing Now AND its left-adjacent Work dot (#2563EB)
        work_target_rgb = (37, 99, 235)
        personal_target_rgb = (22, 163, 74)
        dot_x_left = max(1, round(64 * dpi_scale))
        dot_x_right = max(1, round(48 * dpi_scale))

        ongoing_txt = drv.uia(title="CalDesk", exact_title=True, name="CalTest Ongoing Now", control_type="Text", exact=True)[0]
        ot = ongoing_txt["rect"]
        if ongoing_txt.get("isOffscreen") or ot["y"] < sv_top or (ot["y"] + ot["height"]) > sv_bot:
            raise ScenarioFailure(f"CalTest Ongoing Now text not cleanly in viewport ({ot} vs {sv_rect})")
        title_rgb = sample_region_rgb(
            shot_week,
            ot["x"] - week_win["Left"],
            ot["y"] - week_win["Top"],
            ot["x"] - week_win["Left"] + ot["width"],
            ot["y"] - week_win["Top"] + ot["height"],
        )
        red_title_px = [p for p in title_rgb if p[0] > 155 and p[0] - p[1] > 55 and p[0] - p[2] > 55]
        work_dot_rgb = sample_region_rgb(
            shot_week,
            max(0, ot["x"] - week_win["Left"] - dot_x_left),
            ot["y"] - week_win["Top"],
            max(1, ot["x"] - week_win["Left"] - dot_x_right),
            ot["y"] - week_win["Top"] + ot["height"],
        )
        work_dot_px = [p for p in work_dot_rgb if _rgb_max_diff(p, work_target_rgb) <= 28]
        if len(red_title_px) < 8 or len(work_dot_px) < 8:
            raise ScenarioFailure(f"Ongoing title red px={len(red_title_px)} or Work #2563EB dot px={len(work_dot_px)} insufficient")

        # Sample Personal green dot (#16A34A) + verify its non-ongoing title is NOT red
        pdot_txt = drv.uia(title="CalDesk", exact_title=True, name="CalTest Personal Dot", control_type="Text", exact=True)[0]
        pt = pdot_txt["rect"]
        if pdot_txt.get("isOffscreen") or pt["y"] < sv_top or (pt["y"] + pt["height"]) > sv_bot:
            raise ScenarioFailure(f"CalTest Personal Dot text not cleanly in viewport ({pt} vs {sv_rect})")
        p_title_rgb = sample_region_rgb(
            shot_week,
            pt["x"] - week_win["Left"],
            pt["y"] - week_win["Top"],
            pt["x"] - week_win["Left"] + pt["width"],
            pt["y"] - week_win["Top"] + pt["height"],
        )
        p_red_px = [p for p in p_title_rgb if p[0] > 155 and p[0] - p[1] > 55 and p[0] - p[2] > 55]
        p_dot_rgb = sample_region_rgb(
            shot_week,
            max(0, pt["x"] - week_win["Left"] - dot_x_left),
            pt["y"] - week_win["Top"],
            max(1, pt["x"] - week_win["Left"] - dot_x_right),
            pt["y"] - week_win["Top"] + pt["height"],
        )
        p_dot_px = [p for p in p_dot_rgb if _rgb_max_diff(p, personal_target_rgb) <= 28]
        if p_red_px or len(p_dot_px) < 8:
            raise ScenarioFailure(f"Personal #16A34A dot px={len(p_dot_px)} or unexpected red title px={len(p_red_px)}")
        record(
            "保存配置并核对周视图全天/进行中/多日历色点",
            "PASS",
            f"状态='{status_after_save}'；进行中红字({len(red_title_px)}px)、Work #2563EB 蓝点({len(work_dot_px)}px)与 Personal #16A34A 绿点({len(p_dot_px)}px)均在视口实测通过",
            shot=str(shot_week),
        )

        # Relaunch -> verify NEW authenticated REPORT 207 requests (zero 401) + Week<->Month switch
        pre_restart_seq = int(srv.state()["latest_req_seq"])
        drv.kill_caldesk()
        drv.launch_and_wait()
        week_relaunch = _visible_week_texts(drv)
        if "CalTest AllDay Today" not in week_relaunch or "CalTest Ongoing Now" not in week_relaunch:
            raise ScenarioFailure("Events did not persist after restart")
        drv.focus_window("CalDesk")
        need_fn(vm.request("key", {"combos": ["f5"], "intervalMs": 50}))
        time.sleep(1.5)
        status_relaunch = drv.wait_sync_idle(timeout=15)
        new_reqs = [r for r in srv.state()["requests"] if int(r.get("seq", 0)) > pre_restart_seq]
        if not any(r["method"] == "REPORT" and r["status"] == 207 for r in new_reqs):
            raise ScenarioFailure(f"Expected new authenticated REPORT 207 after restart (seq>{pre_restart_seq}), got: {new_reqs}")
        if any(r["status"] == 401 for r in new_reqs):
            raise ScenarioFailure(f"Server returned 401 after restart: {new_reqs}")

        shot_month = _batch2_month_roundtrip(drv, guest_today_dt.date().isoformat())
        record("重启免输密码与周/月视图切换", "PASS", f"重启产生新认证 REPORT 207 且 0 个 401（{status_relaunch}）；同一主窗切换月、周并返回精简模式", shot=str(shot_month))

        # 2. QuickAdd via '+' & tray, TimeBox keys/paste/wheel, same-time reject, AllDay both times, overnight exact duration, double-click single-save, edit/delete by UID, real DB write failure stays open
        drv.click_uia("日历＋打开快速新增", title="CalDesk", automation_id="WorkspaceNewEvent", control_type="Button")
        drv.wait_window_open("新建事项")
        drv.click_uia("关闭快速新增", title="新建事项", name="关闭", control_type="Button")
        drv.wait_window_gone("新建事项")

        qa_today = drv.guest_today()
        drv.click_tray_menu("新建事项")
        drv.wait_window_open("新建事项")
        st_box = drv.uia_wait("开始时间", title="新建事项", name="开始时间", control_type="Edit")[0]
        ed_box = drv.uia_wait("结束时间", title="新建事项", name="结束时间", control_type="Edit")[0]
        default_st, default_ed = st_box.get("value"), ed_box.get("value")
        if not default_st or not default_ed or ":" not in default_st:
            raise ScenarioFailure(f"TimeBox defaults invalid: start={default_st!r}, end={default_ed!r}")

        r_st = st_box["rect"]
        need_fn(vm.request("click", {"x": r_st["x"] + 12, "y": r_st["cy"], "button": "left", "count": 1, "modifiers": ""}))
        time.sleep(0.1)
        need_fn(vm.request("key", {"combos": ["ctrl+backspace", "9", "tab", "tab"], "intervalMs": 80}))
        time.sleep(0.15)
        padded_val = drv.uia(title="新建事项", name="开始时间", control_type="Edit")[0].get("value")
        if padded_val != "09:00":
            raise ScenarioFailure(f"Expected TimeBox blur/tab zero-padding '09:00', got {padded_val!r}")

        drv.click_uia("开始时间", title="新建事项", name="开始时间", control_type="Edit")
        need_fn(vm.request("clipboard", {"text": "1430"}))
        need_fn(vm.request("key", {"combos": ["ctrl+v"], "intervalMs": 50}))
        time.sleep(0.15)
        if drv.uia(title="新建事项", name="开始时间", control_type="Edit")[0].get("value") != "14:30":
            raise ScenarioFailure("Expected TimeBox paste '14:30'")

        need_fn(vm.request("click", {"x": r_st["x"] + r_st["width"] - 14, "y": r_st["cy"], "button": "left", "count": 1, "modifiers": ""}))
        time.sleep(0.1)
        need_fn(vm.request("scroll", {"x": r_st["cx"], "y": r_st["cy"], "amount": 1, "horizontal": False}))
        time.sleep(0.15)
        if drv.uia(title="新建事项", name="开始时间", control_type="Edit")[0].get("value") != "14:35":
            raise ScenarioFailure("Expected TimeBox wheel scroll -> '14:35'")

        drv.click_uia("结束时间", title="新建事项", name="结束时间", control_type="Edit")
        need_fn(vm.request("clipboard", {"text": "1435"}))
        need_fn(vm.request("key", {"combos": ["ctrl+v"], "intervalMs": 50}))
        time.sleep(0.15)
        drv.click_uia("保存测试相同起止", title="新建事项", name="保存", control_type="Button")
        time.sleep(0.35)
        qa_texts = [it.get("name", "") for it in drv.uia(title="新建事项") if it.get("name")]
        if "结束时间必须晚于开始时间" not in qa_texts or not drv.windows(title="新建事项"):
            raise ScenarioFailure(f"Same Start==End did not reject or closed window! texts={qa_texts}")

        # All-day roundtrip must hide BOTH boxes when checked and restore BOTH StartTime and EndTime when unchecked
        pre_allday_end = drv.uia(title="新建事项", name="结束时间", control_type="Edit")[0].get("value")
        drv.click_uia("勾选全天", title="新建事项", name="全天", control_type="CheckBox")
        time.sleep(0.15)
        if [e for e in drv.uia(title="新建事项", name="开始时间", control_type="Edit") if not e.get("isOffscreen") and e.get("rect")]:
            raise ScenarioFailure("All-day should hide StartTimeBox")
        if [e for e in drv.uia(title="新建事项", name="结束时间", control_type="Edit") if not e.get("isOffscreen") and e.get("rect")]:
            raise ScenarioFailure("All-day should hide EndTimeBox")
        drv.click_uia("取消全天", title="新建事项", name="全天", control_type="CheckBox")
        time.sleep(0.15)
        restored_st = drv.uia(title="新建事项", name="开始时间", control_type="Edit")[0].get("value")
        restored_ed = drv.uia(title="新建事项", name="结束时间", control_type="Edit")[0].get("value")
        if restored_st != "14:35" or restored_ed != pre_allday_end:
            raise ScenarioFailure(f"All-day roundtrip mismatch: start={restored_st!r} end={restored_ed!r} (expected '14:35' / {pre_allday_end!r})")

        # Cross-midnight (14:35 -> next day 01:00 = 625 min) + validation failure + double-click single save
        drv.click_uia("结束时间", title="新建事项", name="结束时间", control_type="Edit")
        need_fn(vm.request("clipboard", {"text": "0100"}))
        need_fn(vm.request("key", {"combos": ["ctrl+v"], "intervalMs": 50}))
        drv.paste_into_uia("标题", "CalTest QA One", title="新建事项", name="标题", control_type="Edit")
        drv.paste_into_uia("错误提醒测试", "bad", title="新建事项", name="提前提醒分钟数", control_type="Edit")
        drv.click_uia("保存校准拦截", title="新建事项", name="保存", control_type="Button")
        time.sleep(0.3)
        if not drv.windows(title="新建事项"):
            raise ScenarioFailure("Invalid reminder validation closed QuickAddWindow!")

        drv.paste_into_uia("清空提醒", "", title="新建事项", name="提前提醒分钟数", control_type="Edit")
        drv.click_uia("双击保存防重", title="新建事项", name="保存", control_type="Button", count=2)
        drv.wait_window_gone("新建事项", timeout=10)
        time.sleep(0.8)
        drv.focus_window("CalDesk")
        need_fn(vm.request("key", {"combos": ["f5"], "intervalMs": 50}))
        time.sleep(1.0)
        drv.wait_sync_idle(timeout=15)
        all_srv_events = [e for evs in srv.state()["events_by_cal"].values() for e in evs]
        server_qa = [e for e in all_srv_events if e.get("summary") == "CalTest QA One"]
        if len(server_qa) != 1:
            raise ScenarioFailure(f"Expected 1 'CalTest QA One' on server, got {len(server_qa)}")
        qa_uid = server_qa[0]["uid"]
        guest_tz_fixed = timezone(timedelta(minutes=guest_offset))
        dt_s_utc = _parse_vevent_dt_to_utc(server_qa[0]["raw_ics"], "DTSTART", guest_win_tz_id, guest_offset)
        dt_e_utc = _parse_vevent_dt_to_utc(server_qa[0]["raw_ics"], "DTEND", guest_win_tz_id, guest_offset)
        dt_s = dt_s_utc.astimezone(guest_tz_fixed).replace(tzinfo=None)
        dt_e = dt_e_utc.astimezone(guest_tz_fixed).replace(tzinfo=None)
        exp_s = qa_today.replace(hour=14, minute=35, second=0)
        exp_e = (qa_today + timedelta(days=1)).replace(hour=1, minute=0, second=0)
        if dt_s != exp_s or dt_e != exp_e:
            raise ScenarioFailure(f"Cross-midnight guest-local timestamps mismatch ({guest_win_tz_id} offset={guest_offset}): expected {exp_s}..{exp_e}, got {dt_s}..{dt_e} from {server_qa[0]['raw_ics']!r}")

        # Edit + verify exact UID updated on server + Delete Cancel + Delete Confirm by UID
        drv.click_uia("打开编辑", title="CalDesk", name="CalTest QA One", control_type="Button", scroll_in_view=True)
        drv.wait_window_open("编辑事项")
        drv.paste_into_uia("改标题", "CalTest QA Edited", title="编辑事项", name="标题", control_type="Edit")
        drv.click_uia("保存编辑", title="编辑事项", name="保存", control_type="Button")
        drv.wait_window_gone("编辑事项")
        time.sleep(0.8)
        drv.wait_sync_idle(timeout=15)
        edited_srv = [e for evs in srv.state()["events_by_cal"].values() for e in evs if e.get("uid") == qa_uid]
        if len(edited_srv) != 1 or edited_srv[0].get("summary") != "CalTest QA Edited":
            raise ScenarioFailure(f"Expected UID {qa_uid} edited to 'CalTest QA Edited', got {edited_srv}")

        _batch2_delete_event(drv, "CalTest QA Edited", False)
        time.sleep(0.3)
        if "CalTest QA Edited" not in _visible_week_texts(drv):
            raise ScenarioFailure("Cancelling delete still removed event!")

        _batch2_delete_event(drv, "CalTest QA Edited", True)
        time.sleep(1.0)
        drv.wait_sync_idle(timeout=15)
        after_del = [e for evs in srv.state()["events_by_cal"].values() for e in evs if e.get("uid") == qa_uid]
        if after_del:
            raise ScenarioFailure(f"Confirmed deletion left UID {qa_uid} on server: {after_del}")

        # True repository write failure: open editor for CalTest WriteFail Target, delete it on server & sync via tray while editor open, then Save -> EventService.UpdateAsync throws & dialog stays open!
        drv.click_uia("打开待删写入失败测试项", title="CalDesk", name="CalTest WriteFail Target", control_type="Button", scroll_in_view=True)
        drv.wait_window_open("编辑事项")
        srv.delete_event("work", "writefail-target")
        drv.click_tray_menu("立即同步")
        time.sleep(1.2)
        drv.paste_into_uia("修改待失败标题", "Should Fail Save", title="编辑事项", name="标题", control_type="Edit")
        drv.click_uia("触发真实写入失败保存", title="编辑事项", name="保存", control_type="Button")
        time.sleep(0.4)
        if not drv.windows(title="编辑事项"):
            raise ScenarioFailure("Repository write failure closed QuickAddWindow instead of staying open!")
        wf_texts = [it.get("name", "") for it in drv.uia(title="编辑事项") if it.get("name")]
        if not any("保存事项失败：" in t for t in wf_texts):
            raise ScenarioFailure(f"Expected '保存事项失败：...' error on repository write failure, got {wf_texts}")
        drv.click_uia("关闭写入失败弹窗", title="编辑事项", name="关闭", control_type="Button")
        drv.wait_window_gone("编辑事项")
        record("快速新增/TimeBox键鼠/防重/编辑/删除与真实写入失败留窗", "PASS", f"默认({default_st}-{default_ed}), 补零/粘贴/滚轮/全天双框还原/跨日625min/按UID增改删/真实EventService写失败留窗通过")

        # 3. Offline create, modify, delete -> restart -> reconnect sync -> compare desktop & server convergence
        srv.set_offline(True, status=503)
        drv.click_tray_menu("新建事项")
        drv.wait_window_open("新建事项")
        drv.paste_into_uia("离线新建标题", "CalTest Offline Keep", title="新建事项", name="标题", control_type="Edit")
        drv.click_uia("保存离线新建", title="新建事项", name="保存", control_type="Button")
        drv.wait_window_gone("新建事项")

        drv.click_uia("离线编辑目标", title="CalDesk", name="CalTest Upcoming", control_type="Button", scroll_in_view=True)
        drv.wait_window_open("编辑事项")
        drv.paste_into_uia("离线修改标题", "CalTest Upcoming Edited", title="编辑事项", name="标题", control_type="Edit")
        drv.click_uia("保存离线修改", title="编辑事项", name="保存", control_type="Button")
        drv.wait_window_gone("编辑事项")

        _batch2_delete_event(drv, "CalTest Delete Target", True)
        time.sleep(1.0)
        shot_offline = drv.shot("week-offline-pending", title="CalDesk", exact_title=True)

        drv.kill_caldesk()
        drv.launch_and_wait()
        off_texts = _visible_week_texts(drv)
        if "CalTest Offline Keep" not in off_texts or "CalTest Upcoming Edited" not in off_texts or "CalTest Delete Target" in off_texts:
            raise ScenarioFailure(f"Offline edits lost across restart! texts={off_texts}")
        if not any("新增1/修改1/删除1" in t for t in off_texts):
            raise ScenarioFailure(f"Expected offline pending summary '新增1/修改1/删除1' after restart, got {off_texts}")

        srv.set_offline(False)
        drv.focus_window("CalDesk")
        need_fn(vm.request("key", {"combos": ["f5"], "intervalMs": 50}))
        time.sleep(1.5)
        status_reconnected = drv.wait_sync_idle(timeout=20)
        all_srv = [e for evs in srv.state()["events_by_cal"].values() for e in evs]
        summaries = [e.get("summary") for e in all_srv]
        if summaries.count("CalTest Offline Keep") != 1 or "CalTest Upcoming Edited" not in summaries or "CalTest Delete Target" in summaries:
            raise ScenarioFailure(f"Server state after offline recovery mismatch: {summaries}")
        # Also assert desktop UI converged (neither item badges nor status footer has '待上传'/'未同步'/'同步失败')
        reconn_texts = _visible_week_texts(drv)
        if any(("待上传" in t or "未同步" in t or "同步失败" in t) for t in reconn_texts):
            raise ScenarioFailure(f"Desktop UI still shows pending/unsynced/error after reconnect! texts={reconn_texts}")
        if not any(("同步于" in t or "刚刚" in t) for t in reconn_texts):
            raise ScenarioFailure(f"Expected clean sync timestamp footer after reconnect, got {reconn_texts}")
        if "CalTest Offline Keep" not in reconn_texts or "CalTest Upcoming Edited" not in reconn_texts or "CalTest Delete Target" in reconn_texts:
            raise ScenarioFailure(f"Desktop UI did not converge after reconnect! texts={reconn_texts}")
        record("断网增改删、重启保留与联网补传比对", "PASS", f"恢复={status_reconnected}；重启保留待上传(新增1/修改1/删除1)，联网后桌面与服务器双端收敛", shot=str(shot_offline))

        # 4. Real 412 push conflict + two-way conflict resolution (verify BOTH server AND desktop UI!)
        c1_start = (now + timedelta(hours=4)).replace(minute=0, second=0, microsecond=0)
        c2_start = (now + timedelta(hours=5)).replace(minute=0, second=0, microsecond=0)
        srv.upsert_event("work", "conflict-a", summary="CalTest Conflict A", start_utc=c1_start.strftime("%Y%m%dT%H%M%SZ"), end_utc=(c1_start + timedelta(minutes=30)).strftime("%Y%m%dT%H%M%SZ"))
        srv.upsert_event("work", "conflict-b", summary="CalTest Conflict B", start_utc=c2_start.strftime("%Y%m%dT%H%M%SZ"), end_utc=(c2_start + timedelta(minutes=30)).strftime("%Y%m%dT%H%M%SZ"))
        drv.focus_window("CalDesk")
        need_fn(vm.request("key", {"combos": ["f5"], "intervalMs": 50}))
        time.sleep(1.5)
        drv.wait_sync_idle(timeout=15)

        # Arm one-shot bump_on_put while ONLINE so local Save triggers PUT -> genuine 412 Precondition Failed!
        pre_conflict_seq = int(srv.state()["latest_req_seq"])
        srv.arm_bump_on_put("work", "conflict-a", summary="Conflict A Remote", start_utc=c1_start.strftime("%Y%m%dT%H%M%SZ"), end_utc=(c1_start + timedelta(minutes=30)).strftime("%Y%m%dT%H%M%SZ"))
        srv.arm_bump_on_put("work", "conflict-b", summary="Conflict B Remote", start_utc=c2_start.strftime("%Y%m%dT%H%M%SZ"), end_utc=(c2_start + timedelta(minutes=30)).strftime("%Y%m%dT%H%M%SZ"))

        drv.click_uia("编辑冲突A", title="CalDesk", name="CalTest Conflict A", control_type="Button", scroll_in_view=True)
        drv.wait_window_open("编辑事项")
        drv.paste_into_uia("冲突A本地", "Conflict A Local", title="编辑事项", name="标题", control_type="Edit")
        drv.click_uia("保存冲突A", title="编辑事项", name="保存", control_type="Button")
        drv.wait_window_gone("编辑事项")
        time.sleep(1.0)
        drv.wait_sync_idle(timeout=15)

        drv.click_uia("编辑冲突B", title="CalDesk", name="CalTest Conflict B", control_type="Button", scroll_in_view=True)
        drv.wait_window_open("编辑事项")
        drv.paste_into_uia("冲突B本地", "Conflict B Local", title="编辑事项", name="标题", control_type="Edit")
        drv.click_uia("保存冲突B", title="编辑事项", name="保存", control_type="Button")
        drv.wait_window_gone("编辑事项")
        time.sleep(1.2)
        conflict_status = drv.wait_sync_idle(timeout=20)
        conflict_reqs = [r for r in srv.state()["requests"] if int(r.get("seq", 0)) > pre_conflict_seq]
        put_412s = [r for r in conflict_reqs if r["method"] == "PUT" and r["status"] == 412]
        if len(put_412s) < 2:
            raise ScenarioFailure(f"Expected two wire 412 PUT conflicts, got {conflict_reqs}")
        if "冲突" not in conflict_status and not drv.uia(title="CalDesk", name="处理同步冲突", control_type="Button"):
            raise ScenarioFailure(f"Expected conflicts UI after 412, status={conflict_status!r}")

        drv.click_uia("打开同步状态与冲突", title="CalDesk", name="查看同步详情与冲突", control_type="Button")
        drv.wait_window_open("同步状态与冲突")
        shot_conflict = drv.shot("sync-conflicts", title="同步状态与冲突")
        sync_texts = [it.get("name", "") for it in drv.uia(title="同步状态与冲突") if it.get("name")]
        a_idx = 0
        pos_a = next((i for i, t in enumerate(sync_texts) if "Conflict A" in t), -1)
        pos_b = next((i for i, t in enumerate(sync_texts) if "Conflict B" in t), -1)
        if pos_a > pos_b >= 0:
            a_idx = 1
        drv.click_uia("A采用服务器版本", title="同步状态与冲突", name="采用服务器版本", control_type="Button", index=a_idx)
        time.sleep(1.2)
        drv.click_uia("B用本地版本覆盖", title="同步状态与冲突", name="用本地版本覆盖服务器", control_type="Button", index=0)
        time.sleep(1.5)
        drv.click_uia("关闭同步状态", title="同步状态与冲突", name="关闭", control_type="Button")
        drv.wait_window_gone("同步状态与冲突")
        drv.wait_sync_idle(timeout=15)

        by_uid = {e["uid"]: e.get("summary") for e in srv.state()["events_by_cal"]["work"]}
        desk_after_conflict = _visible_week_texts(drv)
        if by_uid.get("conflict-a") != "Conflict A Remote" or by_uid.get("conflict-b") != "Conflict B Local":
            raise ScenarioFailure(f"Server state after conflict resolution mismatch: {by_uid}")
        if "Conflict A Remote" not in desk_after_conflict or "Conflict A Local" in desk_after_conflict or "Conflict B Local" not in desk_after_conflict:
            raise ScenarioFailure(f"Desktop UI did not adopt conflict choices cleanly: {desk_after_conflict}")
        record("双端冲突二选一（真实 412）", "PASS", f"服务端返回 {len(put_412s)} 次 412；A采用远端、B覆盖远端，桌面与服务器双端收敛", shot=str(shot_conflict))

        # Missing calendar + Manual Retry + Full Resync Cancel preserves pending draft vs Confirm clears & repopulates
        srv.delete_calendar("personal")
        srv.set_offline(True, status=503)
        drv.click_tray_menu("新建事项")
        drv.wait_window_open("新建事项")
        drv.paste_into_uia("未上传草稿", "CalTest Unpushed Draft", title="新建事项", name="标题", control_type="Edit")
        drv.click_uia("保存草稿", title="新建事项", name="保存", control_type="Button")
        drv.wait_window_gone("新建事项")
        time.sleep(1.0)
        pre_cancel_texts = _visible_week_texts(drv)
        if "CalTest Unpushed Draft" not in pre_cancel_texts or "待上传" not in pre_cancel_texts:
            raise ScenarioFailure(f"Expected unpushed draft with 待上传 before FullResync cancel test: {pre_cancel_texts}")

        drv.click_tray_menu("设置")
        drv.wait_window_open("设置")
        drv.click_uia("点全量重同步(取消)", title="设置", name="全量重同步", control_type="Button")
        msg_warn = drv.assert_msgbox_and_click("全量重同步", ["No", "否"], expected_text_substr="未上传改动")
        drv.click_uia("关闭设置", title="设置", name="关闭", control_type="Button")
        drv.wait_window_gone("设置")
        post_cancel_texts = _visible_week_texts(drv)
        if "CalTest Unpushed Draft" not in post_cancel_texts or "待上传" not in post_cancel_texts:
            raise ScenarioFailure(f"Cancelling FullResync lost draft or pending state: {post_cancel_texts}")

        srv.set_offline(False)
        drv.click_tray_menu("同步状态与冲突")
        drv.wait_window_open("同步状态与冲突")
        drv.click_uia("手动重试上传", title="同步状态与冲突", name="重试上传", control_type="Button")
        retry_deadline = time.monotonic() + 10
        retry_texts: list[str] = []
        while time.monotonic() < retry_deadline:
            retry_texts = [it.get("name", "") for it in drv.uia(title="同步状态与冲突") if it.get("name")]
            if any("日历在服务器上不存在" in t for t in retry_texts) and any("Personal" in t for t in retry_texts):
                break
            time.sleep(0.3)
        shot_missing = drv.shot("sync-missing-calendar", title="同步状态与冲突")
        drv.click_uia("关闭同步状态", title="同步状态与冲突", name="关闭", control_type="Button")
        drv.wait_window_gone("同步状态与冲突")
        if not any("日历在服务器上不存在" in t for t in retry_texts) or not any("Personal" in t for t in retry_texts):
            raise ScenarioFailure(f"Missing calendar warning must name both cause and 'Personal': {retry_texts}")
        all_after_retry = [e for evs in srv.state()["events_by_cal"].values() for e in evs]
        if not any(e.get("summary") == "CalTest Unpushed Draft" for e in all_after_retry):
            raise ScenarioFailure(f"Manual retry did not push 'CalTest Unpushed Draft' to server! state={all_after_retry}")

        # Seed a fresh server event + create local draft offline, then confirm FullResync -> draft cleared, new server event repopulated
        srv.set_offline(True, status=503)
        drv.click_tray_menu("新建事项")
        drv.wait_window_open("新建事项")
        drv.paste_into_uia("将被清除草稿", "CalTest Draft Cleared", title="新建事项", name="标题", control_type="Edit")
        drv.click_uia("保存待清草稿", title="新建事项", name="保存", control_type="Button")
        drv.wait_window_gone("新建事项")
        time.sleep(0.8)
        pre_confirm_texts = _visible_week_texts(drv)
        if "CalTest Draft Cleared" not in pre_confirm_texts or "待上传" not in pre_confirm_texts:
            raise ScenarioFailure("Draft to be cleared by FullResync was not locally pending")
        rs_start = (now + timedelta(hours=5, minutes=30)).replace(minute=0, second=0, microsecond=0)
        srv.upsert_event("work", "resync-fresh", summary="CalTest Resync Pulled", start_utc=rs_start.strftime("%Y%m%dT%H%M%SZ"), end_utc=(rs_start + timedelta(minutes=30)).strftime("%Y%m%dT%H%M%SZ"))

        # Keep server offline until BOTH the confirmation dialog AND affirmative button coordinates are resolved!
        drv.click_tray_menu("设置")
        drv.wait_window_open("设置")
        drv.click_uia("点全量重同步(确认)", title="设置", name="全量重同步", control_type="Button")
        _, resync_children, _ = drv.find_msgbox("全量重同步", expected_text_substr="未上传改动")
        resync_yes_btn = drv.resolve_msgbox_button("全量重同步", resync_children, ["Yes", "是"])
        pre_resync_seq = int(srv.state()["latest_req_seq"])
        srv.set_offline(False)
        drv.click_resolved_msgbox_button(resync_yes_btn)
        drv.wait_window_gone("全量重同步", timeout=10)

        resync_deadline = time.monotonic() + 15
        matched_resync = None
        while time.monotonic() < resync_deadline:
            reqs = srv.state()["requests"]
            matched_resync = next(
                (
                    r for r in reqs
                    if int(r.get("seq", 0)) > pre_resync_seq
                    and r["method"] == "REPORT"
                    and r["path"].endswith("/work/")
                    and r.get("note") == "sync-collection(empty)"
                    and r["status"] == 207
                ),
                None,
            )
            if matched_resync is not None:
                break
            time.sleep(0.25)
        if matched_resync is None:
            post_reqs = [r for r in srv.state()["requests"] if int(r.get("seq", 0)) > pre_resync_seq]
            raise ScenarioFailure(f"Expected FullResync empty-token full pull REPORT on work/ (seq>{pre_resync_seq}), got {post_reqs}")

        drv.wait_sync_idle(timeout=15)
        drv.click_uia("关闭设置", title="设置", name="关闭", control_type="Button")
        drv.wait_window_gone("设置")
        after_resync_texts = _visible_week_texts(drv)
        all_after_resync = [e.get("summary") for evs in srv.state()["events_by_cal"].values() for e in evs]
        if "CalTest Draft Cleared" in after_resync_texts or "CalTest Draft Cleared" in all_after_resync:
            raise ScenarioFailure("Confirmed FullResync did not clear unpushed draft on desktop/server!")
        if "CalTest Resync Pulled" not in after_resync_texts:
            raise ScenarioFailure(f"Confirmed FullResync did not repopulate server event 'CalTest Resync Pulled': {after_resync_texts}")
        record(
            "缺失日历提示、手动重试与全量重同步",
            "PASS",
            f"取消保留待上传草稿（提示={msg_warn!r}），重试上传并精确点名 Personal 不存在，确认后触发空token全量拉取清草稿并拉回新日程",
            shot=str(shot_missing),
            preResyncSeq=pre_resync_seq,
            confirmDialogClosed=True,
            matchedResyncRequest={
                "seq": matched_resync["seq"],
                "method": matched_resync["method"],
                "path": matched_resync["path"],
                "note": matched_resync["note"],
                "status": matched_resync["status"],
            },
        )

        ev = drv.events_and_wer()
        recent_events = []
        for item in ev.get("events") or []:
            if "RADAR_PRE_LEAK" in (item.get("message") or ""):
                continue
            try:
                if item.get("time"):
                    ev_t = datetime.fromisoformat(item["time"]).astimezone(timezone.utc)
                    if ev_t < run_started_utc:
                        continue
            except ValueError:
                pass
            recent_events.append(item)
        new_wer = []
        for rep in ev.get("werReports") or []:
            p = rep.get("path")
            if p and p in baseline_wer:
                continue
            new_wer.append(rep)
        if recent_events or new_wer:
            raise ScenarioFailure(f"Found new application crashes/WER reports during Batch 2: events={recent_events}, wer={new_wer}")
        record("零崩溃与 WER 报告", "PASS", f"本轮起新增 Application Crash=0 / WER=0（基线WER={len(baseline_wer)}）")
        overall_ok = True
        return 0

    except KeyboardInterrupt as ki:
        pending_fatal = ki
        notes = getattr(ki, "__notes__", None) or []
        parts = [f"KeyboardInterrupt: {ki}" if str(ki) else "KeyboardInterrupt", *notes]
        error_message = _redact(" | ".join(parts), resolved_host)
    except SystemExit as se:
        pending_fatal = se
        notes = getattr(se, "__notes__", None) or []
        parts = [f"SystemExit: {se}" if str(se) else f"SystemExit({se.code})", *notes]
        error_message = _redact(" | ".join(parts), resolved_host)
    except Exception as exc:
        error_message = _redact(f"{type(exc).__name__}: {exc}", resolved_host)
        pending_fatal = ScenarioFailure(error_message)
        try:
            drv.desktop_shot("batch2-failure-diag")
        except (Exception, SystemExit):
            pass
    finally:
        def _record_teardown(label: str, err: BaseException) -> None:
            nonlocal overall_ok, error_message, pending_fatal, restore_err
            overall_ok = False
            notes = getattr(err, "__notes__", None) or []
            parts = [f"{label}: {err}" if str(err) else f"{label}: {type(err).__name__}", *notes]
            msg = _redact(" | ".join(parts), resolved_host)
            if label == "RestoreFailed":
                restore_err = msg
            error_message = f"{error_message} | {msg}" if error_message else msg
            if _exception_priority(err) > _exception_priority(pending_fatal):
                pending_fatal = err
            try:
                print(f"ERROR: {msg}", file=sys.stderr)
            except OSError:
                pass

        if lock_acquired:
            try:
                drv.kill_caldesk()
            except BaseException as ex:
                _record_teardown("KillCalDeskFailed", ex)

        if backup_info is not None:
            try:
                drv.restore_app_state(backup_info)
            except BaseException as ex:
                _record_teardown("RestoreFailed", ex)

        try:
            lock_stack.close()
        except BaseException as ex:
            _record_teardown("GuestLockReleaseFailed", ex)

        try:
            srv.stop()
        except BaseException as ex:
            _record_teardown("ServerStopFailed", ex)

        report_path = artifacts_dir / "batch2-report.json"
        report = {
            "batch": 2,
            "status": "PASS" if overall_ok else "FAIL",
            "error": error_message,
            "timestamp": datetime.now().isoformat(),
            "steps": [{"name": s.name, "status": s.status, "detail": s.detail, "evidence": s.evidence} for s in steps],
        }
        try:
            report_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
        except BaseException as ex:
            _record_teardown("ReportWriteFailed", ex)

        if isinstance(pending_fatal, SystemExit) and pending_fatal.code in (None, 0) and not overall_ok:
            raise ScenarioFailure(error_message or "Batch 2 failed during teardown") from None
        if isinstance(pending_fatal, (KeyboardInterrupt, SystemExit)):
            raise pending_fatal
        if pending_fatal is not None:
            raise pending_fatal from None
        if restore_err is not None or not overall_ok:
            raise ScenarioFailure(error_message or restore_err or "Batch 2 failed")
        print(f"\n第二批实机端到端验收完成（{len(steps)} 项全部 PASS），报告：{report_path}")
