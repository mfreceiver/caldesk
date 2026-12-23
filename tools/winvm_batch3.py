#!/usr/bin/env python3
"""Batch 3 — Win11 实机端到端验收：docs/AVALONIA-MIGRATION.md §12 桌面体验清单的自动化部分。

入口：``run_batch3(vm, artifacts_dir, need_fn, lan_host="", port=18440) -> int``，由 ``tools/winvm.py scenario --suite batch3``
调用（Developer A 负责接线，本文件不改动 ``winvm.py`` / ``winvm-agent.ps1`` / ``winvm_scenarios.py``）。

覆盖项（每项写 ``batch3-report.json`` 的 steps，失败即抛 ``ScenarioFailure``，teardown 保证还原）：
  1. 隔离备份与预检（verify_cred_roundtrip → create_verified_backup → clear_live_app_state，finally 必还原 + tzutil/Explorer 还原）
  2. 含空格路径启动 + 关于窗口版本/CJK/图标（临时副本在步骤内删除，teardown 兜底）
  3. 窗口模式（正常窗口 / 固定到桌面底层 / 始终置顶 + 置顶→桌面）、ToolWindow（不进任务栏/Alt+Tab）、``zorder`` 相对 Notepad 的
     Z 序、桌面模式不抢焦点（``fg`` + Notepad 实时输入 abc/xyz == abcxyz，含桌面模式下的启动/显示/点击）、对话框正常抢焦点、重启后模式保持
  4. 拖拽区域（TitleStrip / HeaderBand 可拖，``今天`` 按钮不可拖）、锁定位置（TitleStrip 与灰带拖均不动 + 两处悬停提示 ``位置已锁定``，缩放/导航仍可用）、
     周窗与月窗各自独立的缩放尺寸/位置跨 周↔月 与重启持久
  5. 主题（浅色 / 深色 / 跟随系统）像素亮度验证、字号（小（S） / 中（M） / 大（L））月视图布局度量（含底部详情高度）
  6. 托盘单图标、单击不翻转/双击翻转一次、右键 8 项菜单逐项验证、隐藏窗口下的提醒（周/月均隐藏时只触发一次）、
     Explorer 重启恢复（单图标 + 菜单可用）、干净退出（托盘退出 / 启动后快速退出，零孤儿进程）
  7. 开机启动 Run 键引号、运行期 ``tzutil`` 切换 Tokyo + F5 刷新不崩溃、日期变化（切换到日期不同的时区模拟跨午夜/改时间）后
     ``今天`` 更新且历史周浏览位置保持、时区还原
  8. 性能基线：≥5 次冷启动（elapsedMs min/median/max）+ 5 分钟空闲采样（ps：workingSetMB/privateMB/cpuMs/handles/threads，每 30s）
     + 零崩溃/WER（基线对比，``events.errors`` 查询自检）

依赖 Developer A 在 agent 中新增的能力：
  * ``windows`` / ``zorder`` / ``fg`` 项带 ``Style`` / ``ExStyle`` 与 ``Topmost`` / ``NoActivate`` / ``ToolWindow`` 布尔值，``zorder`` 带 ``ZIndex``；
  * ``zorder`` 命令 → ``{"windows": [...]}``（Win32 EnumWindows 顺序，``ZIndex=0`` 为最顶层，含空标题窗口，按 hwnd 过滤）；
  * ``ps`` 项带 ``workingSetMB`` / ``privateMB`` / ``cpuMs`` / ``threads`` / ``handles`` / ``responding`` / ``startTime`` / ``path``；
  * ``kill`` 带 ``pids`` 时只结束这些 pid（本批只结束自己启动的 Notepad，绝不碰用户预先打开的 Notepad）。
本文件只读复用 ``winvm_scenarios``：CalDavControl、CalDeskVmDriver、StepResult、ScenarioFailure、sample_region_rgb、
infer_lan_host_for_target、_redact、_exception_priority。

提醒触发说明：App 没有为成功的提醒写日志（TrayController 仅在失败时记录 "Showing calendar reminder"），因此提醒是否触发
通过 Toast 气泡探测（新出现的 ``Windows.UI.Core.CoreWindow`` / ``tooltips_class32`` 窗口且 UIA 文本含事项标题），
日志同时扫描作为补充证据；触发后继续观察 ≥70s 以证明同一事项不会二次触发。

Notepad 安全说明：本批从不假定"新出现的 notepad pid / 窗口"属于自己。每次运行在来宾机 ``%TEMP%`` 下新建唯一目录
``caldesk-b3-np-<run_id>``，在其中新建一个
唯一的空文件 ``batch3-victim-<token>.txt``（``victim_token``）并用 ``notepad.exe <该文件>`` 打开：
  * 只有标题严格包含 ``victim_token`` 的 Notepad 窗口才是"我们的"窗口（优先取新出现的 HWND；落进用户已打开窗口的标签页 ``shared``
    只在该 HWND 标题含 token 时才接受，否则抛 ``ScenarioFailure``）；
  * 只有"启动前不存在、且 CIM ``Win32_Process.CommandLine`` 含 token"的 pid 才进入 ``tracked``，结束前再核对一次；预先存在的 pid、
    CommandLine 不含 token 的新 pid 一律不结束；
  * 移动 / 激活 / 键入 / 关闭之前都重新核对该 HWND 仍存在且标题仍含 token（键入前还要求它就是前台窗口），核对失败即抛
    ``ScenarioFailure``；``shared`` 模式绝不结束任何进程，只删掉本批键入的字符，再在 token 仍是活动标签页标题时发 ``Ctrl+W``
    并验证标题已不含 token、用户预先打开的 Notepad 仍在运行；
  * teardown 释放 Notepad 后删除本次运行唯一的 victim 目录。

日期变化说明：真实的跨午夜无法在测试内等待，用 ``tzutil`` 切到本地日期不同的时区（UTC+14 / UTC-11 之一必然与原时区日期不同）
模拟"日期变了"；App 的 DayChangeWatcher（≤30s 轮询 + TimeChanged）应据此更新 ``今天``，历史周浏览位置保持。
"""
from __future__ import annotations

import base64
import hashlib
import json
import re
import statistics
import struct
import sys
import time
import uuid
from contextlib import ExitStack, contextmanager
from datetime import date, datetime, timedelta, timezone
from pathlib import Path
from typing import Any
from urllib.parse import urlsplit

from winvm_scenarios import (
    CalDavControl,
    CalDeskVmDriver,
    ScenarioFailure,
    ScriptFailedError,
    StepResult,
    _exception_priority,
    _format_window_brief,
    _positive_int,
    _redact,
    decode_png_rgba,
    infer_lan_host_for_target,
    sample_region_rgb,
)
from winvm_synclog import SYNC_FAILED_LOG, rounds_evidence, sync_rounds, verdict_text, wait_sync_round

# ---- Win32 extended styles (fallback when the agent omits the derived booleans) ----
WS_EX_TOPMOST = 0x00000008
WS_EX_TOOLWINDOW = 0x00000080
WS_EX_APPWINDOW = 0x00040000
WS_EX_NOACTIVATE = 0x08000000

WEEK_TITLE = "CalDesk"
MONTH_TITLE = "CalDesk 月视图"
SETTINGS_TITLE = "设置"
ABOUT_TITLE = "关于 CalDesk"
QUICKADD_TITLE = "新建事项"
SYNCSTATUS_TITLE = "同步状态与冲突"
LOCKED_HINT = "位置已锁定，可在设置中取消"
MODE_NORMAL, MODE_DESKTOP, MODE_TOPMOST = "正常窗口", "固定到桌面底层", "始终置顶"
THEME_FOLLOW, THEME_LIGHT, THEME_DARK = "跟随系统", "浅色", "深色"
FONT_SMALL, FONT_MEDIUM, FONT_LARGE = "小（S）", "中（M）", "大（L）"
TRAY_MENU_ITEMS = ["显示／隐藏日历", "新建事项", "新建待办", "立即同步", "同步状态与冲突", "设置", "关于", "退出"]
RUN_KEY_QUERY = (
    "(Get-ItemProperty -Path 'HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Run' "
    "-Name 'CalDesk' -ErrorAction SilentlyContinue).'CalDesk'"
)
TOAST_CLASSES = {"Windows.UI.Core.CoreWindow", "tooltips_class32"}
REMINDER_SUMMARY = "CalTest Batch3 Reminder"
REMINDER_UID = "caltest-batch3-reminder"
REMINDER_WAIT_S = 110  # event starts 25s after seeding; ReminderService ticks every 30s
REMINDER_REOBSERVE_S = 70  # ≥ two 30s ticks inside the PT0M dedup window (start + 2 min)
SPACE_DIR_NAME = "CalDesk Batch3 Space"
IDLE_SETTLE_S = 10
IDLE_INTERVAL_S = 30
IDLE_SAMPLES_AFTER_SETTLE = 10  # 10 × 30s = 300s observation window
COLD_STARTS = 5
COLD_START_TARGET_MS = 2000
COLD_START_SETTLE_S = 1.5
COLD_START_WAIT_S = 40  # guest-side wait for the first visible window (agent ``launch`` ``timeoutSec``)
COLD_START_REQUEST_S = COLD_START_WAIT_S + 15  # host-side request timeout: >= timeoutSec + margin
TOKYO_TZ = "Tokyo Standard Time"
# UTC+14 and UTC-11 are 25h apart: whatever the guest's local date, at least one of them is on a different date.
DAY_CHANGE_TZ_CANDIDATES = ["Line Islands Standard Time", "UTC-11", "Dateline Standard Time", "Samoa Standard Time"]
DAY_CHANGE_WAIT_S = 45  # DayChangeWatcher polls at most every 30s
TODAY_CARD_STRICT_S = 8  # retry window for the strict "week really shows this today" check
_WEEKDAYS = ["周一", "周二", "周三", "周四", "周五", "周六", "周日"]  # CalendarViewService.WeekdayNames (Monday first)
_WEEK_DAY_RE = re.compile(r"^(周一|周二|周三|周四|周五|周六|周日)\s+(\d{1,2})$")
# Today card = AccentSoftBrush (light #DBEAFE / dark #2A3A55: blue tint, B-R 35 / 43); ordinary cards are neutral
# (DayCardBrush / WeekendOverlayBrush, B-R 0). A card counts as blue-tinted from this B-R distance on, and the today card
# must lead the runner-up by at least TODAY_CARD_MIN_LEAD so an all-neutral or two-tinted-cards shot is "undetermined".
TODAY_CARD_MIN_BLUE = 12
TODAY_CARD_MIN_LEAD = 8
VICTIM_STEM = "batch3-victim"  # per-run token: f"{VICTIM_STEM}-{uuid8}" — the only proof a Notepad window/tab is ours
VICTIM_DIR_STEM = "caldesk-b3-np"  # per-run guest directory: %TEMP%\caldesk-b3-np-<run_id>\


# =====================================================================================================
# Small generic helpers (all desktop/host traffic goes through the agent; nothing targets the VM directly)
# =====================================================================================================


def _req(drv: CalDeskVmDriver, cmd: str, args: dict | None = None, timeout: float | None = None, *, retry: bool | None = None) -> dict:
    """``need(vm.request(cmd, args))`` — raises WvmError on ``ok: false``."""
    resp = (
        drv.vm.request(cmd, args, timeout=timeout)
        if retry is None
        else drv.vm.request(cmd, args, timeout=timeout, retry=retry)
    )
    return drv.need(resp)


def _psq(text: str) -> str:
    """PowerShell single-quoted literal."""
    return "'" + str(text).replace("'", "''") + "'"


def _check(cond: Any, message: str) -> None:
    if not cond:
        raise ScenarioFailure(message)


def _annotate_note(exc: BaseException, note: str) -> None:
    """Attach context to an exception without changing its type (mirrors _annotate_exception's note handling)."""
    try:
        exc.add_note(note)  # type: ignore[attr-defined]
    except (AttributeError, TypeError):
        pass


def _resolve_finally_errors(in_flight: BaseException | None, cleanup_errors: list[BaseException], label: str) -> None:
    """Resolve ``cleanup_errors`` caught in a ``finally:`` block against any ``in_flight`` body exception.

    Must be called OUTSIDE ``except:`` (so ``in_flight`` came from ``sys.exc_info()[1]`` at ``finally:`` level).
    Preserves strict ``_exception_priority`` (so a ``KeyboardInterrupt`` or non-zero ``SystemExit`` raised during
    cleanup wins over a regular exception, while a normal body exception wins over a cleanup failure), and raises
    the highest-priority cleanup error whenever the ``try:`` body did not already raise."""
    if not cleanup_errors:
        return
    best = max(cleanup_errors, key=_exception_priority)
    others = [e for e in cleanup_errors if e is not best]
    if in_flight is not None:
        if _exception_priority(best) > _exception_priority(in_flight):
            _annotate_note(best, f"{label} interrupted in-flight {type(in_flight).__name__}: {in_flight}")
            for extra in others:
                _annotate_note(best, f"additional {label} failure: {type(extra).__name__}: {extra}")
            raise best
        for err in cleanup_errors:
            _annotate_note(in_flight, f"{label} failed: {type(err).__name__}: {err}")
        return
    for extra in others:
        _annotate_note(best, f"additional {label} failure: {type(extra).__name__}: {extra}")
    raise best


def _scrub(value: Any, host: str) -> Any:
    """Recursively apply ``_redact`` to every string (detail/evidence must never carry the LAN host) and normalise the
    value to plain JSON types (datetime → ISO text, Path → text, sets → sorted lists, anything else → ``str``), so the
    report can always be written — a non-serialisable evidence value must never turn into ``ReportWriteFailed``."""
    if isinstance(value, str):
        return _redact(value, host)
    if isinstance(value, bool) or value is None or isinstance(value, (int, float)):
        return value
    if isinstance(value, dict):
        return {_redact(str(k), host): _scrub(v, host) for k, v in value.items()}
    if isinstance(value, (set, frozenset)):
        return sorted((_scrub(v, host) for v in value), key=lambda v: (str(type(v)), str(v)))
    if isinstance(value, (list, tuple)):
        return [_scrub(v, host) for v in value]
    if isinstance(value, (datetime, date)):
        return value.isoformat()
    if isinstance(value, Path):
        return _redact(str(value), host)
    return _redact(str(value), host)


def _last_line(text: str) -> str:
    lines = [l.strip() for l in str(text or "").splitlines() if l.strip()]
    return lines[-1] if lines else ""


def _flag(win: dict, name: str, bit: int) -> bool:
    """Derived style boolean from the agent, falling back to the raw ExStyle bit."""
    value = win.get(name)
    if isinstance(value, bool):
        return value
    return (int(win.get("ExStyle") or 0) & bit) != 0


def _ps_list(drv: CalDeskVmDriver, name: str = "CalDesk") -> list[dict]:
    return list(_req(drv, "ps", {"name": name}).get("processes") or [])


def _wait_ps_gone(drv: CalDeskVmDriver, name: str, timeout: float = 15) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if not _ps_list(drv, name):
            return
        time.sleep(0.4)
    raise ScenarioFailure(f"process '{name}' still running after {timeout}s: {_ps_list(drv, name)[:3]}")


def _fg(drv: CalDeskVmDriver) -> dict | None:
    fg = _req(drv, "fg").get("foreground")
    return fg if isinstance(fg, dict) else None


def _fg_process(drv: CalDeskVmDriver) -> str:
    fg = _fg(drv)
    return str(fg.get("Process") or "") if fg else ""


def _assert_foreground(drv: CalDeskVmDriver, expected: str, label: str) -> dict:
    """Foreground check twice: immediately and after the focus has had time to settle."""
    fg = _fg(drv)
    first = str(fg.get("Process") or "") if fg else ""
    time.sleep(0.5)
    second = _fg_process(drv)
    _check(
        first.lower() == expected.lower() and second.lower() == expected.lower(),
        f"{label}: foreground process is '{first}' then '{second}', expected '{expected}'",
    )
    return {"immediate": first, "settled": second, "hwnd": (fg or {}).get("Hwnd"), "title": (fg or {}).get("Title")}


_UNSET = object()

# HWNDs of batch-owned z-order marker windows (agent command ``zref``) that still have to be destroyed.
_ZREF_HWNDS: set[int] = set()


def _create_zref(drv: CalDeskVmDriver) -> int:
    """Create the batch-owned z-order marker and return its HWND (see WvmNative.CreateZOrderMarker).

    The marker is a visible window of the NORMAL (non-topmost) band that nothing can activate or raise. So
    "window X is below the marker" is proof that X itself sank in the z-order - unlike a comparison with an
    activated reference window, which rises above everything regardless of what X did."""
    data = _req(drv, "zref", {"action": "create"})
    hwnd = int(data.get("hwnd") or 0)
    _check(hwnd > 0, f"z-order marker was not created: {data}")
    _ZREF_HWNDS.add(hwnd)
    return hwnd


def _destroy_zref(drv: CalDeskVmDriver, hwnd: int) -> dict:
    data = _req(drv, "zref", {"action": "destroy", "hwnd": int(hwnd)})
    _ZREF_HWNDS.discard(int(hwnd))
    _check(not data.get("stillExists"), f"z-order marker {hwnd} still exists after destroy: {data}")
    return data


def _destroy_all_zrefs(drv: CalDeskVmDriver) -> list[dict]:
    """Final-teardown safety net: destroy every marker the steps did not remove themselves."""
    out: list[dict] = []
    for hwnd in sorted(_ZREF_HWNDS):
        try:
            out.append(_destroy_zref(drv, hwnd))
        except BaseException as ex:  # reported by the caller; keep removing the rest
            out.append({"hwnd": hwnd, "error": str(ex)})
    return out


def _fg_brief(s: dict | None) -> dict:
    s = s or {}
    return {
        "process": str(s.get("Process") or ""),
        "hwnd": s.get("Hwnd"),
        "title": str(s.get("Title") or ""),
        "class": str(s.get("Class") or ""),
    }


def _foreground_report(drv: CalDeskVmDriver, label: str, *, expected_hwnd: int, initial_fg: Any = _UNSET,
                       settle: float = 0.4) -> dict:
    """Foreground evidence for ONE operation, without any whitelist. Up to three samples: the 0-ms ``initial_fg``
    taken by the action itself when supplied (an explicit ``None`` counts as a sample meaning "no foreground"), an
    immediate poll, and a poll after ``settle`` seconds. Every sample is classified, because the classes mean
    different things for the user:

    * ``user``        - ``expected_hwnd`` (the window the user was typing in) has the keyboard.
    * ``calendar``    - a visible CalDesk window (calendar or dialog) has the keyboard: CalDesk stole it.
    * ``menuOwner``   - CalDesk's hidden tray menu-owner window has the keyboard: the user types into nothing.
    * ``other``/``none`` - another program (taskbar, flyout, ...) or no foreground window at all.

    No verdict is raised here. ``kept`` is True only when EVERY sample is ``user``; the caller decides which
    samples its verdict needs (``expect_notepad``)."""
    fg = _fg(drv)
    time.sleep(settle)
    fg2 = _fg(drv)
    has_initial = initial_fg is not _UNSET
    samples: list[dict] = []
    if has_initial:
        samples.append(initial_fg if isinstance(initial_fg, dict) else {})
    samples.append(fg or {})
    samples.append(fg2 or {})

    def _kind(s: dict) -> str:
        p = str(s.get("Process") or "").lower()
        if not p:
            return "none"
        if int(s.get("Hwnd") or 0) == int(expected_hwnd):
            return "user"
        if p == "caldesk":
            return "menuOwner" if str(s.get("Title") or "").startswith("H.NotifyIcon_") else "calendar"
        return "other"

    kinds = [_kind(s) for s in samples]
    immediate_index = 1 if has_initial else 0
    return {
        "label": label,
        "samples": [{"kind": k, **_fg_brief(s)} for k, s in zip(kinds, samples)],
        "process": str((fg2 or {}).get("Process") or ""),
        "hwnd": (fg2 or {}).get("Hwnd"),
        "immediateProcess": str((fg or {}).get("Process") or ""),
        "immediateHwnd": (fg or {}).get("Hwnd"),
        "actionForeground": _fg_brief(initial_fg) if has_initial else None,
        "title": str((fg2 or {}).get("Title") or ""),
        "kept": all(k == "user" for k in kinds),
        "keptAction": kinds[0] if has_initial else None,
        "keptImmediate": kinds[immediate_index],
        "keptSettled": kinds[-1],
        "userWindowForeground": all(k == "user" for k in kinds),
        "calendarTookForeground": "calendar" in kinds,
        "menuOwnerForeground": "menuOwner" in kinds,
        "otherForeground": any(k in ("other", "none") for k in kinds),
    }


def _assert_dialog_foreground(drv: CalDeskVmDriver, dialog: dict, label: str) -> dict:
    """An explicitly opened dialog must itself own the keyboard: the foreground HWND equals the dialog's HWND in an
    immediate sample and again 0.5 s later (comparing only the process name would also accept a wrong CalDesk
    window, e.g. the calendar behind the dialog)."""
    expected = int(dialog["Hwnd"])
    fg = _fg(drv) or {}
    time.sleep(0.5)
    fg2 = _fg(drv) or {}
    first, second = int(fg.get("Hwnd") or 0), int(fg2.get("Hwnd") or 0)
    _check(
        first == expected and second == expected,
        f"{label}: foreground HWND is 0x{first:X} then 0x{second:X}, expected the dialog 0x{expected:X} "
        f"({_fg_brief(fg)} / {_fg_brief(fg2)})",
    )
    return {"immediate": _fg_brief(fg), "settled": _fg_brief(fg2), "dialogHwnd": expected, "dialogTitle": dialog.get("Title")}


def _cal_windows(drv: CalDeskVmDriver) -> list[dict]:
    return [w for w in drv.windows() if (w.get("Title") or "") in (WEEK_TITLE, MONTH_TITLE)]


def _switch_workspace(drv: CalDeskVmDriver, *, compact: bool, timeout: float = 10, click: Any = None) -> dict:
    """Switch forms only after checking the toggle, and prove the same sole HWND survived."""
    windows = _cal_windows(drv)
    _check(len(windows) == 1 and windows[0].get("Title") == WEEK_TITLE,
           f"expected one CalDesk workspace before switching, got {windows}")
    hwnd = int(windows[0]["Hwnd"])
    before, after = ("收起", "展开") if compact else ("展开", "收起")
    query = {"title": WEEK_TITLE, "exact_title": True, "automation_id": "WorkspaceToggle", "control_type": "Button"}
    toggles = [item for item in drv.uia(**query) if item.get("rect") and not item.get("isOffscreen")]
    _check(len(toggles) == 1 and toggles[0].get("name") == before,
           f"workspace toggle must say {before!r} before switching: {toggles}")
    if click is None:
        drv.click_uia(f"切换工作区：{before}", **query)
    else:
        click(before)
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        windows = _cal_windows(drv)
        _check(len(windows) == 1 and windows[0].get("Title") == WEEK_TITLE and int(windows[0]["Hwnd"]) == hwnd,
               f"workspace switching replaced or duplicated the main window: {windows}")
        toggles = [item for item in drv.uia(**query) if item.get("rect") and not item.get("isOffscreen")]
        if len(toggles) == 1 and toggles[0].get("name") == after:
            return windows[0]
        time.sleep(0.1)
    raise ScenarioFailure(f"workspace toggle did not change to {after!r}: {toggles}")


def _cal_visible(drv: CalDeskVmDriver) -> dict:
    titles = {(w.get("Title") or "") for w in _cal_windows(drv)}
    return {"week": WEEK_TITLE in titles, "month": MONTH_TITLE in titles}


def _workspace_date_text(drv: CalDeskVmDriver) -> str:
    items = [item for item in drv.uia(title=WEEK_TITLE, exact_title=True, automation_id="WorkspaceDate", control_type="Button")
             if item.get("rect") and not item.get("isOffscreen") and (item.get("name") or "").strip()]
    _check(len(items) == 1, f"expected one visible workspace date button: {items}")
    return items[0]["name"].strip()


def _workspace_day_state(drv: CalDeskVmDriver) -> dict:
    selected = re.fullmatch(r"(今天|选中) (\d{4}-\d{2}-\d{2})", _workspace_date_text(drv))
    today_items = [item for item in drv.uia(title=WEEK_TITLE, exact_title=True, automation_id="WorkspaceToday", control_type="Button")
                   if item.get("rect") and not item.get("isOffscreen")]
    _check(selected is not None and len(today_items) == 1, f"invalid workspace date controls: selected={selected}, today={today_items}")
    today = re.fullmatch(r"回到今天 (\d{4}-\d{2}-\d{2})", (today_items[0].get("name") or "").strip())
    _check(today is not None, f"invalid workspace today control: {today_items}")
    selected_date = date.fromisoformat(selected.group(2))
    today_date = date.fromisoformat(today.group(1))
    _check((selected.group(1) == "今天") == (selected_date == today_date), "workspace selected date and today label disagree")
    return {"selected": selected_date.isoformat(), "today": today_date.isoformat(), "following": selected_date == today_date}


def _today_highlight_score(pixels: list[tuple[int, int, int]]) -> int:
    _check(len(pixels) >= 16, f"not enough today-filter background pixels: {len(pixels)}")
    buckets: dict[tuple[int, int, int], list[tuple[int, int, int]]] = {}
    for pixel in pixels:
        buckets.setdefault(tuple(c // 4 for c in pixel), []).append(pixel)
    dominant = max(buckets.values(), key=len)
    return round(sum(pixel[2] - pixel[0] for pixel in dominant) / len(dominant))


def _workspace_today_highlight(drv: CalDeskVmDriver) -> dict:
    items = [item for item in drv.uia(title=WEEK_TITLE, exact_title=True, automation_id="WorkspaceQuickToday", control_type="Button")
             if item.get("rect") and not item.get("isOffscreen")]
    _check(len(items) == 1, f"expected one visible today filter: {items}")
    win, r = _week(drv), items[0]["rect"]
    png = drv.shot("batch3-today-filter", title=WEEK_TITLE, exact_title=True)
    x0 = int(r["x"] - win["Left"] + 5)
    y0 = int(r["y"] - win["Top"] + r["height"] - 7)
    x1 = int(r["x"] - win["Left"] + r["width"] - 5)
    pixels = sample_region_rgb(png, x0, y0, x1, y0 + 3)
    score = _today_highlight_score(pixels)
    return {"blueScore": score, "active": score >= TODAY_CARD_MIN_BLUE}


def _assert_workspace_today(drv: CalDeskVmDriver, expected: Any, *, wait_s: float = TODAY_CARD_STRICT_S, label: str = "") -> dict:
    day = expected.date() if isinstance(expected, datetime) else expected
    deadline = time.monotonic() + wait_s
    while True:
        state = _workspace_day_state(drv)
        highlight = _workspace_today_highlight(drv)
        evidence = {"state": state, "todayFilter": highlight}
        if state["selected"] == day.isoformat() and state["today"] == day.isoformat() and state["following"] and highlight["active"]:
            return evidence
        if time.monotonic() >= deadline:
            raise ScenarioFailure(f"workspace did not show and highlight today {day} ({label}): {evidence}")
        time.sleep(0.5)


def _wait_workspace_today(drv: CalDeskVmDriver, expected: Any, label: str) -> tuple[float | None, bool, dict]:
    start = time.monotonic()
    day = expected.date() if isinstance(expected, datetime) else expected
    while time.monotonic() - start < DAY_CHANGE_WAIT_S:
        state = _workspace_day_state(drv)
        if state["selected"] == day.isoformat() and state["today"] == day.isoformat() and _workspace_today_highlight(drv)["active"]:
            return round(time.monotonic() - start, 1), False, _assert_workspace_today(drv, expected, label=label)
        time.sleep(2.0)
    win = _week(drv)
    _activate(drv, win["Hwnd"])
    _req(drv, "key", {"combos": ["f5"], "hwnd": win["Hwnd"], "intervalMs": 50})
    time.sleep(1.5)
    return None, True, _assert_workspace_today(drv, expected, label=label)


def _week(drv: CalDeskVmDriver) -> dict:
    wins = [w for w in drv.windows(exact=True) if (w.get("Title") or "") == WEEK_TITLE]
    _check(bool(wins), f"Week window '{WEEK_TITLE}' is not visible; windows={drv.windows(all_=True)[:5]}")
    return wins[0]


def _month(drv: CalDeskVmDriver) -> dict:
    wins = [w for w in drv.windows(exact=True) if (w.get("Title") or "") == MONTH_TITLE]
    _check(bool(wins), f"Month window '{MONTH_TITLE}' is not visible; windows={drv.windows(all_=True)[:5]}")
    return wins[0]


def _window_brief(w: dict) -> dict:
    return {
        "hwnd": w.get("Hwnd"),
        "title": w.get("Title"),
        "left": w.get("Left"),
        "top": w.get("Top"),
        "width": w.get("Width"),
        "height": w.get("Height"),
        "topmost": _flag(w, "Topmost", WS_EX_TOPMOST),
        "noActivate": _flag(w, "NoActivate", WS_EX_NOACTIVATE),
        "toolWindow": _flag(w, "ToolWindow", WS_EX_TOOLWINDOW),
        "appWindow": _flag(w, "AppWindow", WS_EX_APPWINDOW),
        "style": w.get("Style"),
        "exStyle": w.get("ExStyle"),
        "dpi": w.get("Dpi"),
    }


def _zorder(drv: CalDeskVmDriver) -> list[dict]:
    """All visible top-level windows in z-order (index 0 = top-most). No process filter so ranks are comparable."""
    return list(_req(drv, "zorder", {"process": "", "all": False}).get("windows") or [])


def _zrank(wins: list[dict], hwnd: Any) -> int:
    for idx, w in enumerate(wins):
        if w.get("Hwnd") == hwnd:
            return int(w.get("ZIndex", idx))
    raise ScenarioFailure(f"hwnd {hwnd} not present in z-order list ({len(wins)} windows)")


_PS_WINSHOW_HELPER = (
    "if (-not ('WvmWinShow' -as [type])) { "
    "Add-Type 'using System; using System.Runtime.InteropServices; "
    "public static class WvmWinShow { "
    "[DllImport(\"user32.dll\")] public static extern bool ShowWindow(IntPtr h, int cmd); }' }"
)


def _ps_json_lines(text: str) -> list[dict]:
    """Every compact JSON object in ``text``, one per line, in order. Lines that are not one (banner text, an error
    record) are skipped here; ``_ps_handle_report`` refuses an incomplete set. Measured on the Win11 VM (2026-12-11):
    ``eval``'s ``Out-String -Width 400`` does not wrap strings - a 3029-character line came back intact."""
    out: list[dict] = []
    for line in text.splitlines():
        line = line.strip()
        if not line.startswith("{"):
            continue
        try:
            item = json.loads(line)
        except ValueError:
            continue
        if isinstance(item, dict):
            out.append(item)
    return out


def _ps_handle_report(drv: CalDeskVmDriver, hwnds: list[int], body: str, prelude: str = "") -> list[dict]:
    """Run ``body`` (a PowerShell snippet) once per window handle and parse its line protocol: the snippet must emit one
    compact JSON object per handle on its own line. The snippet sees ``$h`` (the handle) and ``$r`` (an ordered dict
    pre-filled with ``hwnd``); ``$r.error`` may be set. ``prelude`` runs once before the loop. A ``body`` that calls
    ``WvmWinShow`` gets the P/Invoke helper defined first (once per agent: the runspace keeps the type). Raises
    ``ScenarioFailure`` unless exactly one well-formed report came back for every requested handle."""
    if not hwnds:
        return []
    hwnd_list = ",".join(str(int(h)) for h in hwnds)
    script = (
        f"{_PS_WINSHOW_HELPER if 'WvmWinShow' in body else ''}{prelude}foreach ($h in @({hwnd_list})) {{ "
        "$r = [ordered]@{ hwnd = [long]$h; error = $null }; "
        "try { "
        f"{body} "
        "} catch { $msg = [string]$_.Exception.Message; $r['error'] = $msg.Substring(0, [Math]::Min(160, $msg.Length)) }; "
        "$r | ConvertTo-Json -Compress }"
    )
    text = drv.desktop_eval(script)
    results = _ps_json_lines(text)
    wanted = sorted(int(h) for h in hwnds)
    got = sorted(int(r.get("hwnd") or 0) for r in results)
    if got != wanted:
        raise ScenarioFailure(
            f"window handle report incomplete: asked for {len(hwnds)} handle(s) {wanted[:8]}, "
            f"parsed {len(results)} report(s) {got[:8]}; reply starts: {text[:160]!r}"
        )
    return results


# ---- other programs' windows: minimise for the duration of a step, then put back exactly as recorded ---------------
# A window of another program (an editor, a terminal, a second Notepad) is only ever touched through this protocol:
#
# 1. record   identity (pid / process / class), the title, the foreground flag and WINDOWPLACEMENT (show state +
#             normal rect) in one guest call, and put the record into the caller-owned tracking list BEFORE anything
#             is minimised (a lost reply can then never orphan a window);
# 2. minimise in a second guest call that re-reads the window and compares it with the record inside the same call:
#             a window that changed, is the foreground window, is already minimized or was moved is skipped, not touched;
# 3. restore  with ``SW_SHOWNOACTIVATE`` (4): the only show command that brings a minimized window back to its previous
#             state (maximized included) without activating it - measured on the Win11 VM 2026-12-11: SW_RESTORE (9)
#             and SetWindowPlacement(show 1/3) take the foreground, SW_SHOWNA (8) does not restore at all. The identity
#             is compared inside the same call BEFORE anything is shown (a recycled handle is never touched), and the
#             read-back is verified field by field: not minimized, did not take the foreground, same show state and
#             normal rect as recorded (``_placement_matches``). Anything else fails the step and keeps the record in
#             the tracking list for the final teardown - a failed restore is never dropped.
#
# Z-order, measured on the Win11 VM 2026-12-11 with two minimised windows and a third one left on top: the two come
# back in their recorded relative order whatever order the restore calls are made in (both orders tried, normal and
# maximized windows), below the windows that stayed visible (the shell's input host). They are put back bottom-most
# first anyway - the order that is also right should Windows ever insert a restored window at the bottom of the
# z-order - and where they land relative to windows that were never minimised is not part of the record.
#
# Identity is pid + process + class. The title is recorded as evidence but deliberately not part of it: programs
# retitle their windows while minimized (dirty markers, unread counters, whatever a terminal prints), and refusing to
# put a window back because its title changed would strand it - a worse outcome for the user than restoring a window
# that is, by pid and class, the same program's window of the same kind. A changed title is reported, not fatal.
_PLACEMENT_KEYS = ("flags", "showCmd", "minX", "minY", "maxX", "maxY", "left", "top", "right", "bottom")

_SW_MINIMIZE = 6
_SW_SHOWNOACTIVATE = 4

# Reads one window - identity, title, foreground flag and placement - as flat keys of the report dict ``$r``.
_PS_WINDOW_RECORD = (
    "$d = [WvmNative]::Describe([long]$h); $p = [WvmNative]::GetPlacement([long]$h); "
    "$r['pid'] = [int]$d.Pid; $r['process'] = [string]$d.Process; $r['class'] = [string]$d.Class; $r['title'] = [string]$d.Title; "
    "$r['foreground'] = [bool]$d.Foreground; $r['minimized'] = [bool]$d.Minimized; "
    + "".join(f"$r['{k}'] = [int]$p.{k[0].upper()}{k[1:]}; " for k in _PLACEMENT_KEYS)
).rstrip("; ")

# The record handed back to the guest as an array: pid, process, class, then the ten placement fields - so
# ``$e[_REC_PLACEMENT + i]`` is ``_PLACEMENT_KEYS[i]`` (showCmd 4, left / top / right / bottom 9 .. 12).
_REC_PLACEMENT = 3

# ``$exp``: handle (as text) -> record; ``& $same $d $e``: is window ``$d`` the window of record ``$e``?
# Every string arrives base64-encoded (``_ps_text``): the script stays ASCII whatever the process and class are.
_PS_SAME = (
    "$same = { param($d, $e) ([int]$d.Pid -eq [int]$e[0] -and "
    "[string]::Equals([string]$d.Process, [string]$e[1], [StringComparison]::Ordinal) -and "
    "[string]::Equals([string]$d.Class, [string]$e[2], [StringComparison]::Ordinal)) }; "
)


def _ps_text(value: str) -> str:
    """A PowerShell expression for ``value`` made of ASCII only (base64 of UTF-8): a name in any script survives
    every layer of the request transport, and a quote in it cannot end the string."""
    return "[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + base64.b64encode(value.encode("utf-8")).decode("ascii") + "'))"


def _ps_record_expectations(records: list[dict]) -> str:
    """Prelude that hands the records to the guest: ``$exp['<hwnd>']`` is the record of that window."""
    items = "; ".join(
        "'%d' = @(%s)" % (
            int(rec["hwnd"]),
            ", ".join(
                [f"[int]{int(rec['pid'])}"]
                + ["(" + _ps_text(str(rec[k])) + ")" for k in ("process", "class")]
                + [f"[int]{int(rec['placement'][k])}" for k in _PLACEMENT_KEYS]
            ),
        )
        for rec in records
    )
    return "$exp = @{" + items + "}; " + _PS_SAME


def _ps_show_window(cmd: int) -> str:
    return f"[void][WvmWinShow]::ShowWindow([IntPtr]::new($h), {int(cmd)}); "


_PS_TAKE_RECORD = "$d = [WvmNative]::Describe([long]$h); $e = $exp[[string][long]$h]; "
_PS_GONE = "if (-not [WvmNative]::IsWindow([IntPtr]::new($h))) { $r['gone'] = $true } else { "

# Minimize, guarded inside the same guest call: the window must still be the recorded one, in its recorded place, not
# the foreground window and not minimized already - anything else is reported as ``skipped`` and left alone.
def _placement_guards() -> list[str]:
    """``if (...) { }`` / ``elseif (...) { }`` links: show state and normal rect must equal the record. One ``if`` /
    ``elseif`` chain each - PowerShell has no ``else if`` (found by the live check on the VM agent)."""
    moved = "$r['skipped'] = 'moved since it was recorded' "
    guards: list[str] = []
    for i, key in enumerate(_PLACEMENT_KEYS):
        if key in ("showCmd", "left", "top", "right", "bottom"):
            lead = "if" if not guards else "elseif"
            guards.append(f"{lead} ([int]$p.{key[0].upper()}{key[1:]} -ne [int]$e[{_REC_PLACEMENT + i}]) {{ {moved}}}")
    return guards


_PS_WINDOW_MINIMIZE = (
    _PS_GONE + _PS_TAKE_RECORD
    + "if (-not (& $same $d $e)) { $r['skipped'] = 'changed: now pid=' + $d.Pid + ' ' + $d.Process + '/' + $d.Class } "
    "elseif ([bool]$d.Foreground) { $r['skipped'] = 'foreground' } "
    "elseif ([bool]$d.Minimized) { $r['skipped'] = 'already minimized' } "
    "else { $p = [WvmNative]::GetPlacement([long]$h); "
    + " ".join(_placement_guards())
    + " else { " + _ps_show_window(_SW_MINIMIZE) + "Start-Sleep -Milliseconds 60; $r['minimized'] = [bool][WvmNative]::Describe([long]$h).Minimized } } }"
)

# Restore: identity is compared BEFORE anything is shown (a recycled handle is never touched); a minimized window is
# shown with SW_SHOWNOACTIVATE; the window is then read back for the Python-side verification.
_PS_WINDOW_RESTORE = (
    _PS_GONE + _PS_TAKE_RECORD
    + "if (-not (& $same $d $e)) { $r['error'] = 'handle now belongs to another window: pid=' + $d.Pid + ' ' + $d.Process + '/' + $d.Class } "
    "else { $r['wasMinimized'] = [bool]$d.Minimized; "
    "if ([bool]$d.Minimized) { " + _ps_show_window(_SW_SHOWNOACTIVATE) + "Start-Sleep -Milliseconds 150 } "
    + _PS_WINDOW_RECORD + " } }"
)

_REPORT_KEYS = ("gone", "wasMinimized", "minimized", "foreground", "skipped", "error")


def _window_record(hwnd: int, rep: dict) -> dict:
    """The Python-side record of one window from its guest report (see ``_PS_WINDOW_RECORD``)."""
    placement = _placement_fields(rep)
    if placement is None:
        raise ScenarioFailure(f"window 0x{int(hwnd):X} could not be recorded (placement unreadable): {rep}")
    return {
        "hwnd": int(hwnd), "pid": int(rep.get("pid") or 0), "process": str(rep.get("process") or ""),
        "class": str(rep.get("class") or ""), "title": str(rep.get("title") or ""),
        "foreground": bool(rep.get("foreground")), "placement": placement,
    }


def _report(rec: dict, res: dict) -> dict:
    """Evidence for one window: what was recorded, plus what the guest reported about the call."""
    out = {k: rec[k] for k in ("hwnd", "pid", "process", "class", "title")}
    out.update({k: res[k] for k in _REPORT_KEYS if res.get(k) is not None})
    return out


def _minimize_desktop_blockers(drv: CalDeskVmDriver, keep_hwnds: set[int], minimized_out: list[dict] | None = None) -> list[dict]:
    """Minimize unrelated non-CalDesk desktop windows (e.g. a leftover PowerShell terminal) so Desktop-mode clicks on
    CalDesk do not land on overlapping background windows.

    ``minimized_out`` is the caller-owned tracking list of records (kept alive until the final teardown; see the
    protocol note above). Windows already tracked there - including ones an earlier step failed to restore - are left
    as they are, so nothing tracked is ever dropped. One report per candidate window is returned for evidence:
    ``minimized`` (this call minimized it) or ``skipped`` / ``error`` / ``gone`` (it was not touched)."""
    shell_procs = {"caldesk", "explorer", "shellexperiencehost", "searchhost", "startmenuexperiencehost", "textinputhost", "applicationframehost"}
    shell_classes = {"Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow"}
    candidates: list[int] = []  # enumeration order: the top-most window of the z-order first
    for w in drv.windows(process="", all_=False):
        hwnd = int(w.get("Hwnd") or 0)
        if not hwnd or hwnd in keep_hwnds or hwnd in _ZREF_HWNDS or w.get("Minimized"):
            continue
        if str(w.get("Process") or "").lower() in shell_procs:
            continue
        if str(w.get("Class") or "") in shell_classes:
            continue
        if int(w.get("Width") or 0) <= 0 or int(w.get("Height") or 0) <= 0:
            continue
        candidates.append(hwnd)
    out = minimized_out if minimized_out is not None else []
    tracked = {int(rec["hwnd"]) for rec in out}
    reports: list[dict] = [{"hwnd": h, "note": "already tracked"} for h in candidates if h in tracked]
    fresh = [h for h in candidates if h not in tracked]
    if not fresh:
        return reports
    records = [_window_record(h, rep) for h, rep in zip(fresh, _ps_handle_report(drv, fresh, _PS_WINDOW_RECORD))]
    out.extend(records)  # tracked before the first SW_MINIMIZE: a lost reply below leaves them here for the teardown
    by_hwnd = {int(rec["hwnd"]): rec for rec in records}
    results = _ps_handle_report(drv, fresh, _PS_WINDOW_MINIMIZE, _ps_record_expectations(records))
    for res in results:
        rec = by_hwnd[int(res.get("hwnd") or 0)]
        report = _report(rec, res)
        report["foreground"] = rec["foreground"]
        report["minimized"] = bool(res.get("minimized"))
        if not report["minimized"]:
            out.remove(rec)  # proven untouched by this call
        reports.append(report)
    time.sleep(0.2)
    return reports


def _restore_problem(record: dict, rep: dict) -> str | None:
    """Why the window of ``record`` is NOT back in its recorded state after a restore attempt (``None``: it is)."""
    if rep.get("error"):
        return str(rep["error"])
    if rep.get("gone"):
        return None  # the program closed the window itself while it was minimized: nothing is left to put back
    if rep.get("minimized"):
        return "still minimized"
    if not rep.get("wasMinimized"):
        return None  # not minimized any more when the restore looked: somebody else (its program, the user) put it back
    if rep.get("foreground"):
        return "the restore took the foreground"
    observed = _placement_fields(rep)
    if observed is None:
        return "the read-back is unreadable"
    if not _placement_matches(record["placement"], observed):
        return f"show state / position differ from the record (recorded {record['placement']}, observed {observed})"
    return None


def _restore_minimized_windows(drv: CalDeskVmDriver, records: list[dict]) -> list[dict]:
    """Put the tracked windows back exactly as recorded (protocol note above). Windows verified back in their recorded
    state (or gone) are removed from the caller-owned ``records`` list in place; the call raises ``ScenarioFailure``
    when anything is not, so a failed attempt keeps exactly the unverified records for the retry and for the final
    teardown. Returns one report per window."""
    if not records:
        return []
    order = list(reversed(records))  # bottom-most first; see the z-order note above
    results = _ps_handle_report(drv, [int(rec["hwnd"]) for rec in order], _PS_WINDOW_RESTORE, _ps_record_expectations(order))
    by_hwnd = {int(rec["hwnd"]): rec for rec in order}
    reports: list[dict] = []
    problems: dict[int, str] = {}
    for res in results:
        rec = by_hwnd[int(res.get("hwnd") or 0)]
        report = _report(rec, res)
        if str(res.get("title") or "") != rec["title"]:
            report["titleNow"] = str(res.get("title") or "")  # reported, not fatal (see the identity note above)
        observed = _placement_fields(res)
        if observed is not None:
            report.update(observed)  # the read-back placement, flat, as the record was taken
        problem = _restore_problem(rec, res)
        if problem is not None:
            problems[rec["hwnd"]] = problem
            report["problem"] = problem
        reports.append(report)
    records[:] = [rec for rec in records if int(rec["hwnd"]) in problems]
    if problems:
        raise ScenarioFailure(
            f"{len(problems)} minimized window(s) were not restored to their recorded state: "
            + "; ".join(f"0x{h:X} pid={by_hwnd[h]['pid']} {by_hwnd[h]['process']}: {why}" for h, why in problems.items())
        )
    return reports


def _move_window_clear_of_blockers(drv: CalDeskVmDriver, title: str, keep_hwnds: set[int], *, persist_via_drag: bool = True) -> None:
    """Move a CalDesk window away from any un-minimizable (e.g. elevated) background window so
    subsequent Desktop-mode clicks are never occluded. When ``persist_via_drag`` is True, also
    nudge the now-exposed TitleStrip so UserMoved persists the new origin in settings.json."""
    shell_procs = {"caldesk", "explorer", "shellexperiencehost", "searchhost", "startmenuexperiencehost", "textinputhost", "applicationframehost"}
    shell_classes = {"Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow"}
    blockers = []
    for w in drv.windows(process="", all_=False):
        hwnd = int(w.get("Hwnd") or 0)
        if not hwnd or hwnd in keep_hwnds or hwnd in _ZREF_HWNDS or w.get("Minimized"):
            continue
        if str(w.get("Process") or "").lower() in shell_procs or str(w.get("Class") or "") in shell_classes:
            continue
        l, t, r, b = int(w.get("Left") or 0), int(w.get("Top") or 0), int(w.get("Left") or 0) + int(w.get("Width") or 0), int(w.get("Top") or 0) + int(w.get("Height") or 0)
        if r > l and b > t:
            blockers.append((l, t, r, b))
    if not blockers:
        return
    wins = [w for w in drv.windows(exact=True) if (w.get("Title") or "") == title]
    _check(bool(wins), f"Window '{title}' is not visible")
    wk = wins[0]
    wl, wt, wr, wb = int(wk["Left"]), int(wk["Top"]), int(wk["Left"]) + int(wk["Width"]), int(wk["Top"]) + int(wk["Height"])
    if not any(wl < br and wr > bl and wt < bt and wb > btop for bl, btop, br, bt in blockers):
        return
    max_right = max(br for _, _, br, _ in blockers)
    target_left = min(max(max_right + 30, 1060), 1920 - int(wk["Width"]) - 40)
    # Move via Win32 SetWindowPos first (works even when covered by an elevated console).
    _req(drv, "setrect", {"hwnd": wk["Hwnd"], "x": target_left, "y": 40, "width": int(wk["Width"]), "height": int(wk["Height"])})
    time.sleep(0.3)
    if persist_via_drag:
        wins = [w for w in drv.windows(exact=True) if (w.get("Title") or "") == title]
        if wins:
            sx, sy = _workspace_drag_point(drv, 0.5)
            _drag(drv, sx, sy, sx + 20, sy + 10)


def _activate(drv: CalDeskVmDriver, hwnd: Any) -> str:
    data = _req(drv, "activate", {"hwnd": hwnd})
    time.sleep(0.3)
    return str(data.get("how") or "")


def _click_tray_icon_mode(drv: CalDeskVmDriver, icon: dict, *, count: int = 1, what: str = "CalDesk tray icon") -> str:
    data = drv.click_tray_icon(icon, button="left", count=count, what=what)
    return str(data.get("mode") or "")


def _click_button(drv: CalDeskVmDriver, title: str, name: str, timeout: float = 5.0) -> dict:
    """Left-click the centre of an exact-name Button on an exact-title CalDesk window (raw click, no focus request)."""
    deadline = time.monotonic() + timeout
    btn: list[dict] = []
    while True:
        btn = [it for it in drv.uia(title=title, exact_title=True, name=name, control_type="Button", exact=True) if it.get("rect")]
        if btn or time.monotonic() >= deadline:
            break
        time.sleep(0.25)
    _check(bool(btn) and btn[0].get("rect"), f"'{name}' button not found on '{title}'")
    r = btn[0]["rect"]
    data = _req(drv, "click", {"x": int(r["cx"]), "y": int(r["cy"]), "count": 1})
    time.sleep(0.5)
    return {"rect": r, "mode": str(data.get("mode") or ""), "foreground": data.get("foreground")}


def _click_workspace_control(drv: CalDeskVmDriver, automation_id: str) -> dict:
    buttons = [item for item in drv.uia(title=WEEK_TITLE, exact_title=True, automation_id=automation_id, control_type="Button")
               if item.get("rect") and not item.get("isOffscreen")]
    _check(len(buttons) == 1, f"expected one visible {automation_id} button: {buttons}")
    r = buttons[0]["rect"]
    data = _req(drv, "click", {"x": int(r["cx"]), "y": int(r["cy"]), "count": 1})
    time.sleep(0.5)
    return {"rect": r, "mode": str(data.get("mode") or ""), "foreground": data.get("foreground")}


def _logs_text(drv: CalDeskVmDriver, lines: int = 200) -> str:
    return str(_req(drv, "logs", {"lines": lines}).get("text") or "")


def _wait_log(drv: CalDeskVmDriver, needle: str, before: str, timeout: float) -> str:
    """Wait until ``needle`` appears in the log text that was appended after ``before``; returns the new text."""
    deadline = time.monotonic() + timeout
    new_text = ""
    while time.monotonic() < deadline:
        text = _logs_text(drv, 400)
        new_text = text[len(before):] if before and text.startswith(before) else text
        if needle in new_text:
            return new_text
        time.sleep(1.0)
    raise ScenarioFailure(f"log line containing {needle!r} not seen within {timeout}s; new log tail={new_text[-600:]!r}")


def _system_exe(drv: CalDeskVmDriver, relative: str) -> str:
    """Absolute path of a Windows binary. The desktop agent runs with its own working directory, so ``launch``
    needs the full path (a bare ``notepad.exe`` / ``explorer.exe`` fails ``Test-Path``)."""
    path = _last_line(drv.desktop_eval(f"(Join-Path $env:WINDIR {_psq(relative)})"))
    _check(path and "\\" in path, f"could not resolve %WINDIR%\\{relative}: {path!r}")
    return path


def _launch_explorer(drv: CalDeskVmDriver) -> str:
    return str(_req(drv, "launch", {"exe": _system_exe(drv, "explorer.exe")}).get("pid") or "")


def _explorer_ready(drv: CalDeskVmDriver) -> bool:
    if not _ps_list(drv, "explorer"):
        return False
    wins = _req(drv, "windows", {"process": "explorer", "all": True}).get("windows") or []
    return any((w.get("Class") or "") == "Shell_TrayWnd" for w in wins)


# Explorer.exe windows that are a user's folder window (CabinetWClass / ExploreWClass) or a file operation in
# progress: copy/move/delete progress and their conflict dialogs, matched by class and by title (Chinese + English).
_FILE_OPERATION_CLASSES = {"cabinetwclass", "explorewclass", "operationstatuswindow", "operatestatuswindow", "progressdialog"}
_FILE_OPERATION_TITLE = re.compile(r"复制|移动|删除|正在|替换|跳过|冲突|copy|move|delet|progress|replace|skip|conflict", re.I)


def _explorer_user_activity(drv: CalDeskVmDriver) -> dict:
    """User state that ending explorer.exe would destroy.

    ``folderWindows`` is the number of open File Explorer windows, read from the shell's own COM collection
    (``Shell.Application.Windows()``), which also counts minimised windows and extra tabs; the desktop is not part of
    it. ``-1`` means the count could not be read. ``fileOperationWindows`` lists explorer.exe windows that look like a
    copy/move/delete progress or conflict dialog. ``conflict`` is True when either is present or the count is unknown -
    an unreadable desktop is treated like a busy one."""
    script = (
        "$sh = New-Object -ComObject Shell.Application; "
        "$urls = @(); $n = -1; "
        "try { foreach ($w in $sh.Windows()) { $urls += [string]$w.LocationURL }; $n = $urls.Count } catch { $n = -1 }; "
        "[void][Runtime.InteropServices.Marshal]::ReleaseComObject($sh); "
        "'COUNT=' + $n; 'URLS=' + ($urls -join ';')"
    )
    out = drv.desktop_eval(script)
    m = re.search(r"^COUNT=(-?\d+)\s*$", out, re.M)
    folder_windows = int(m.group(1)) if m else -1
    urls = next((ln[5:] for ln in out.splitlines() if ln.startswith("URLS=")), "")
    wins = _req(drv, "windows", {"process": "explorer", "all": True}).get("windows") or []
    busy = [
        {"hwnd": w.get("Hwnd"), "class": w.get("Class"), "title": w.get("Title")}
        for w in wins
        if str(w.get("Class") or "").lower() in _FILE_OPERATION_CLASSES
        or _FILE_OPERATION_TITLE.search(str(w.get("Title") or ""))
    ]
    return {
        "folderWindows": folder_windows,
        "folderWindowUrls": [u for u in urls.split(";") if u],
        "fileOperationWindows": busy,
        "conflict": folder_windows != 0 or bool(busy),
        "shellOwners": _shell_owners_of(wins),
    }


# ---- Guest PowerShell (timezone changes belong to the interactive session so WM_SETTINGCHANGE reaches the apps) ----


def _guest_ps(drv: CalDeskVmDriver, vm: Any, script: str) -> str:
    """Run PowerShell in the guest through the desktop agent (interactive session; broadcasts reach Explorer/CalDesk),
    falling back to the SSH session (fresh process) when the agent cannot run it."""
    try:
        return drv.desktop_eval(script)
    except (Exception, SystemExit) as exc:
        try:
            out = vm.run_powershell(script, timeout=90)
        except (Exception, SystemExit) as exc2:
            _annotate_note(exc2, f"desktop agent attempt failed first: {type(exc).__name__}: {exc}")
            raise
        _annotate_note(exc, "desktop agent route failed; SSH session used instead")
        return str(out or "")


# The windows that identify the shell: the process that owns one of them is the session's explorer.exe (the desktop
# and the taskbars), whatever else may be called explorer.exe in other sessions or in a separate folder process.
_SHELL_WINDOW_CLASSES = ("Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman")
# The taskbar windows, by which the stop call names the shell (the desktop window it takes from GetShellWindow()).
_TASKBAR_WINDOW_CLASSES = ("Shell_TrayWnd", "Shell_SecondaryTrayWnd")


def _shell_owners_of(wins: list[dict]) -> list[int]:
    """The pids that own a shell window (the taskbar, the desktop) in an agent ``windows`` listing - and only those:
    a folder window in a process of its own is named explorer.exe too and is not the shell."""
    return sorted({int(w["Pid"]) for w in wins if (w.get("Class") or "") in _SHELL_WINDOW_CLASSES and w.get("Pid")})

# The busy title pattern for the guest's .NET regex, character for character the Python one above with every
# non-ASCII character written as a \uXXXX escape (which Python's `re` reads the same way): the script crosses to
# the guest as text, and pure ASCII cannot be recoded on the way. .NET's IgnoreCase replaces `re.I`.
_EXPLORER_BUSY_TITLE_PS = "".join(ch if ord(ch) < 128 else f"\\u{ord(ch):04X}" for ch in _FILE_OPERATION_TITLE.pattern)
assert re.sub(r"\\u([0-9A-F]{4})", lambda m: chr(int(m.group(1), 16)), _EXPLORER_BUSY_TITLE_PS) == _FILE_OPERATION_TITLE.pattern

# One desktop-agent call that lists the top-level windows of the agent's own session (EnumWindows sees that
# session's desktop only), one row per window: the owning pid, the class, the title and the visibility, separated
# by tabs - a title may hold tabs, so it is everything from the third field to the one before the last.
#
# Every native call's return value is checked. A call that fails returns 0 and raises nothing, so a window that
# cannot be read, or whose owner cannot, fails the whole listing (``List()`` throws): it may be the user's copy
# dialog. A window that vanished while it was read (ERROR_INVALID_WINDOW_HANDLE, 1400) is skipped - it is gone.
# A length of 0 is an empty title only when the last error is 0 too: Windows reports a failed call the same way, and
# the .NET Framework Windows PowerShell 5.1 runs on does not clear the last error before a call, so it is cleared
# by hand (``SetLastError(0)``) and read right after (``Marshal.GetLastWin32Error()``). The title read afterwards
# gets a buffer two longer than the length that was announced and must come back without an error and with at most
# that many characters (``GetWindowTextLength`` is an estimate the window's own procedure answers: the title may
# have changed in between, and a shorter title is read as what it is now); more means truncated, a failed call
# returns -1 with an error, and both fail the window. The visibility is reported and never required: whether the
# shell shows its taskbar is the shell's own doing (auto-hide, a full-screen window), and a hidden taskbar still
# names the shell. Compiled once per agent runspace; Windows PowerShell 5.1 compiles it with its C# 5 compiler, so
# nothing newer (checked: tools/tests/test_winvm_batch3.py compiles the same text with LangVersion 5).
_PS_SHELL_WINDOWS_HELPER = (
    "if (-not ('WvmShellWindows' -as [type])) { Add-Type -TypeDefinition '"
    "using System; using System.Collections.Generic; using System.Runtime.InteropServices; using System.Text; "
    "public static class WvmShellWindows { "
    "public delegate bool EnumProc(IntPtr h, IntPtr l); "
    "[DllImport(\"user32.dll\", SetLastError = true)] public static extern bool EnumWindows(EnumProc cb, IntPtr l); "
    "[DllImport(\"user32.dll\")] public static extern IntPtr GetShellWindow(); "
    "[DllImport(\"user32.dll\", CharSet = CharSet.Unicode, SetLastError = true)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n); "
    "[DllImport(\"user32.dll\", CharSet = CharSet.Unicode, SetLastError = true)] public static extern int GetWindowTextLength(IntPtr h); "
    "[DllImport(\"user32.dll\", CharSet = CharSet.Unicode, SetLastError = true)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n); "
    "[DllImport(\"user32.dll\", SetLastError = true)] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid); "
    "[DllImport(\"user32.dll\")] public static extern bool IsWindowVisible(IntPtr h); "
    "[DllImport(\"kernel32.dll\", SetLastError = true)] public static extern void SetLastError(uint e); "
    "static Exception Unread(IntPtr h, string what, int err) { "
    "return err == 1400 ? null : new Exception(what + \" failed, Win32 error \" + err + \", hwnd \" + h.ToInt64()); } "
    "static string Row(IntPtr h) { "
    "StringBuilder c = new StringBuilder(256); int rc = GetClassName(h, c, c.Capacity); "
    "if (rc <= 0) { Exception e = Unread(h, \"GetClassName\", Marshal.GetLastWin32Error()); if (e != null) throw e; return null; } "
    "StringBuilder t = new StringBuilder(512); SetLastError(0); int n = GetWindowTextLength(h); int te = Marshal.GetLastWin32Error(); "
    "if (n < 0 || (n == 0 && te != 0)) { Exception e = Unread(h, \"GetWindowTextLength\", te); if (e != null) throw e; return null; } "
    "if (n > 0) { t = new StringBuilder(n + 2); SetLastError(0); int rt = GetWindowText(h, t, t.Capacity); int we = Marshal.GetLastWin32Error(); "
    "if (rt < 0 || rt > n || we != 0) { Exception e = Unread(h, \"GetWindowText\", we); if (e != null) throw e; return null; } } "
    "uint p; uint tid = GetWindowThreadProcessId(h, out p); "
    "if (tid == 0 || p == 0) { Exception e = Unread(h, \"GetWindowThreadProcessId\", Marshal.GetLastWin32Error()); if (e != null) throw e; return null; } "
    "return p + \"\\t\" + c + \"\\t\" + t + \"\\t\" + (IsWindowVisible(h) ? \"1\" : \"0\"); } "
    "public static string[] List() { "
    "List<string> rows = new List<string>(); string error = null; "
    "bool ok = EnumWindows(delegate(IntPtr h, IntPtr l) { "
    "try { string row = Row(h); if (row != null) rows.Add(row); return true; } "
    "catch (Exception e) { error = e.Message; return false; } }, IntPtr.Zero); "
    "if (error != null) throw new Exception(\"window could not be read: \" + error); "
    "if (!ok) throw new Exception(\"EnumWindows failed, Win32 error \" + Marshal.GetLastWin32Error()); "
    "return rows.ToArray(); } "
    "public static int DesktopOwner() { "
    "IntPtr h = GetShellWindow(); if (h == IntPtr.Zero) return 0; "
    "uint p; uint tid = GetWindowThreadProcessId(h, out p); "
    "if (tid == 0 || p == 0) { Exception e = Unread(h, \"GetWindowThreadProcessId\", Marshal.GetLastWin32Error()); if (e != null) throw e; return 0; } "
    "return (int)p; } }' }"
)

# One reading of the shell's windows, shared by the stop call and by the read-only call that reads the shell back
# after a lost reply: the helper, the classes and the title pattern of a file-operation window (the Python constants
# above) and the taskbar classes, and a scriptblock that takes the reading - not a function: a function would stay
# defined in the agent's runspace after the call. It returns the file-operation windows of every explorer.exe
# (``busy``, -1 when the reading could not be taken, with the reason on ``why``) and the owners of the shell's
# windows (``owners``). The owners are named in that same reading, window by window: the pid of each row is looked
# up right there (``Get-Process -Id``) and must be explorer.exe - an owner that cannot be looked up fails the
# reading, it is never skipped, and no list of explorer pids taken before the enumeration is consulted (a shell
# that came up meanwhile would have been skipped as "not explorer" and the desktop read quiet). The shell is the
# owner of a taskbar window (``Shell_TrayWnd`` / ``Shell_SecondaryTrayWnd``, shown or hidden) and of the desktop
# window GetShellWindow() hands out.
#
# An owner is named as a process INSTANCE - ``pid|startTime``, the pid and the start time of the process
# (``Get-Process`` StartTime, UTC ticks) - not by its pid alone: Windows hands a pid to a new process once the old
# one is gone, so "the pid is still there" says nothing about the process that was there. A reading after a stop
# counts the original instance as running only when both are the same.
_PS_SHELL_READING = (
    _PS_SHELL_WINDOWS_HELPER
    + "; "
    f"$classes = @({', '.join(_psq(c) for c in sorted(_FILE_OPERATION_CLASSES))}); "
    f"$title = [regex]::new({_psq(_EXPLORER_BUSY_TITLE_PS)}, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase); "
    f"$taskbars = @({', '.join(_psq(c) for c in _TASKBAR_WINDOW_CLASSES)}); "
    "$read = { param($classes, $title, $taskbars) "
    "$busy = 0; $owners = @(); "
    "$desktopOwner = [WvmShellWindows]::DesktopOwner(); "
    "foreach ($row in [WvmShellWindows]::List()) { "
    "$f = $row -split \"`t\"; $wpid = [int]$f[0]; $cls = [string]$f[1]; "
    "$text = $f[2..($f.Count - 2)] -join \"`t\"; "
    "$p = Get-Process -Id $wpid -ErrorAction SilentlyContinue; "
    "if ($null -eq $p) { throw ('owner of a ' + $cls + ' window cannot be verified (pid ' + $wpid + ')') }; "
    "if ($p.ProcessName -ine 'explorer') { continue }; "
    "$inst = [string]$wpid + '|' + $p.StartTime.ToUniversalTime().Ticks; "
    "if ($taskbars -contains $cls) { $owners += $inst }; "
    "if (($classes -contains $cls) -or $title.IsMatch($text)) { $busy++ } "
    "}; "
    "if ($desktopOwner -gt 0) { "
    "$p = Get-Process -Id $desktopOwner -ErrorAction SilentlyContinue; "
    "if ($null -eq $p) { throw ('owner of the desktop window cannot be verified (pid ' + $desktopOwner + ')') }; "
    "if ($p.ProcessName -ieq 'explorer') { "
    "$owners += ([string]$desktopOwner + '|' + $p.StartTime.ToUniversalTime().Ticks) } "
    "}; "
    "return @{ busy = $busy; owners = @($owners | Sort-Object -Unique) } }; "
    "$busy = -1; $owners = @(); $why = ''; "
    "try { $r = & $read $classes $title $taskbars; $busy = [int]$r.busy; $owners = @($r.owners) } "
    "catch { $busy = -1; $owners = @(); $why = ([string]$_.Exception.Message) -replace '[\\r\\n]+', ' ' }; "
)

# The read-only call that reads the shell back: the same reading, nothing ended. ``SHELL=`` names the shell's owners
# as instances (``pid|startTime``) or nothing, ``BUSY=`` the file-operation windows, and ``ERR=`` says whether the
# reading could be taken at all: ``ERR=1`` - the enumeration failed or an owner could not be verified, the reason
# on ``WHY=`` - means the shell is NOT known to be gone, whatever ``SHELL=`` says. Never the agent's ``windows``
# listing for this: its native side (``WvmNative.Windows`` in winvm-agent.ps1) checks none of its Win32 calls and
# reads no process start time, so a failed enumeration and an owner it cannot name both come back as a shorter or
# empty list - and an empty list read as "no shell owner left" is how a lost reply passed for a stopped shell.
_EXPLORER_OWNER_READ_PS = (
    "$ErrorActionPreference = 'Stop'; "
    + _PS_SHELL_READING
    + "'SHELL=' + (@($owners | Sort-Object -Unique) -join ','); 'BUSY=' + $busy; "
    "if ($busy -lt 0) { 'ERR=1' } else { 'ERR=0' }; 'WHY=' + $why"
)


def _instances_alive_ps(instances: dict[int, int]) -> str:
    """The script that looks each of ``instances`` (``{pid: start time}``, the shell's owners as they were read
    before the stop) up directly - ``Get-Process -Id`` and ``StartTime`` in UTC ticks, the same stamp the reading
    names - and prints the ones still running as ``pid|ticks`` on ``ALIVE=``, ``ERR=0`` when every lookup was taken
    and ``ERR=1`` with the reason on ``WHY=`` otherwise. No window and no process name is consulted: a shell whose
    taskbar went (it is going down, or the enumeration missed it) still runs, and the enumeration alone read that
    as gone (2026-12-15, review P1-2). It ends nothing and defines nothing in the agent's runspace."""
    want = ", ".join(f"'{pid}|{ticks}'" for pid, ticks in sorted(instances.items()))
    return (
        "$ErrorActionPreference = 'Stop'; "
        f"$want = @({want}); "
        "$alive = @(); $why = ''; "
        "try { "
        "foreach ($w in $want) { $f = $w -split '\\|'; $p = Get-Process -Id ([int]$f[0]) -ErrorAction SilentlyContinue; "
        "if ($null -eq $p) { continue }; if ($p.StartTime.ToUniversalTime().Ticks -eq [long]$f[1]) { $alive += $w } } "
        "} catch { $why = ([string]$_.Exception.Message) -replace '[\\r\\n]+', ' ' }; "
        "'ALIVE=' + ($alive -join ','); if ($why -eq '') { 'ERR=0' } else { 'ERR=1' }; 'WHY=' + $why"
    )

# The stop call. It counts the user's folder windows again (COUNT=, as the check before it did), takes its own
# reading of the file-operation windows of the shell and of every process named explorer.exe (BUSY=, the same
# classes and titles as ``_explorer_user_activity``; -1 with the reason on WHY= when the reading failed) and names
# the shell's owners (SHELL=, as instances) - and ends nothing unless COUNT is 0 and BUSY is 0: the check and the
# stop are one call, so a copy the user starts in between is still seen. What it ends is only those owners, by
# id (PIDS=); when the desktop is quiet but no window names the shell, nothing is ended (NOSHELL=1). What is left
# of them afterwards (LEFT=) is counted by instance - the same pid with the same start time - so that a pid Windows
# handed to a new process in the meantime is not the shell that survived (2026-12-15, review P2 G4). After the
# stop the same reading names the shell again (NEW=): the owners that are not the ones just ended - the shell
# Windows started again at once - or, when that reading fails, NEWWHY= says why.
_EXPLORER_STOP_IF_QUIET_PS = (
    "$ErrorActionPreference = 'Stop'; "
    "$sh = New-Object -ComObject Shell.Application; $urls = @(); $n = -1; "
    "try { foreach ($w in $sh.Windows()) { $urls += [string]$w.LocationURL }; $n = $urls.Count } catch { $n = -1 }; "
    "[void][Runtime.InteropServices.Marshal]::ReleaseComObject($sh); "
    "'COUNT=' + $n; 'URLS=' + ($urls -join ';'); "
    + _PS_SHELL_READING
    + "; "
    "'BUSY=' + $busy; "
    "$shellIds = @($owners | Sort-Object -Unique); "
    "'SHELL=' + ($shellIds -join ','); "
    "'WHY=' + $why; "
    "if ($n -eq 0 -and $busy -eq 0) { "
    "$ids = @($shellIds | ForEach-Object { [int](($_ -split '\\|')[0]) }); "
    "if ($ids.Count -gt 0) { "
    "'PIDS=' + ($ids -join ','); "
    "Stop-Process -Id $ids -Force -ErrorAction Stop; "
    "Start-Sleep -Milliseconds 400; "
    "$left = @($shellIds | Where-Object { $f = $_ -split '\\|'; $p = Get-Process -Id ([int]$f[0]) -ErrorAction SilentlyContinue; $null -ne $p -and $p.StartTime.ToUniversalTime().Ticks -eq [long]$f[1] }); "
    "'LEFT=' + $left.Count "
    "} else { 'NOSHELL=1'; 'PIDS=' }; "
    "$new = @(); $newWhy = ''; "
    "try { $r = & $read $classes $title $taskbars; $new = @($r.owners | Where-Object { $shellIds -notcontains $_ }) } "
    "catch { $newWhy = ([string]$_.Exception.Message) -replace '[\\r\\n]+', ' ' }; "
    "'NEW=' + ($new -join ','); 'NEWWHY=' + $newWhy }"
)


def _line_of(out: str, prefix: str) -> str:
    """The value of the first line of ``out`` that starts with ``prefix``, or "" when there is none."""
    return next((ln[len(prefix):] for ln in out.splitlines() if ln.startswith(prefix)), "")


def _error_text(exc: BaseException) -> str:
    """An exception for the report: its type, the agent's error code when it has one (``WvmError``), its message."""
    code = None if isinstance(exc, SystemExit) else getattr(exc, "code", None)
    return f"{type(exc).__name__}({code}): {exc}"[:300] if code else f"{type(exc).__name__}: {exc}"[:300]


def _instances_of(out: str, prefix: str) -> dict[int, int]:
    """``{pid: start time}`` of the process instances a reply names on its ``prefix`` line (``pid|ticks`` each), {}
    for an empty line. A malformed item is refused: a reply that does not name its owners as instances is not
    understood, and what is not understood is not evidence."""
    instances: dict[int, int] = {}
    for item in _line_of(out, prefix).split(","):
        if not item.strip():
            continue
        found = re.fullmatch(r"([0-9]+)\|([0-9]+)", item.strip())
        _check(
            found is not None,
            f"explorer stop script did not report a process instance as pid|startTime ({prefix}{item!r}): {out!r}",
        )
        instances[int(found.group(1))] = int(found.group(2))
    return instances


def _pids_of(out: str, prefix: str) -> list[int]:
    return [int(x) for x in _line_of(out, prefix).split(",") if x.strip()]


def _shell_instances_now(drv: CalDeskVmDriver) -> tuple[dict[int, int] | None, str]:
    """The shell's owners right now, by the read-only call (:data:`_EXPLORER_OWNER_READ_PS`): ``{pid: start time}``
    of every process instance that owns one of the shell's windows - or ``(None, reason)`` when the reading could
    not be taken (``ERR=1``: the enumeration failed or an owner could not be verified; a reply without ``ERR=0``;
    the read script itself failing). Never an empty dict in those cases: a reading that failed does not say the
    shell is gone. Only the agent not answering at all raises."""
    try:
        out = drv.desktop_eval(_EXPLORER_OWNER_READ_PS)
    except ScriptFailedError as exc:
        return None, f"the reading script failed [{exc.code}]: {exc.detail}"[:300]
    if _line_of(out, "ERR=") != "0":
        return None, _line_of(out, "WHY=") or f"the reply does not say the reading was taken: {out[:300]!r}"
    if not any(ln.startswith("SHELL=") for ln in out.splitlines()):
        return None, f"the reply does not name the shell's owners (no SHELL= line): {out[:300]!r}"
    try:
        return _instances_of(out, "SHELL="), ""
    except ScenarioFailure as exc:
        return None, str(exc)[:300]


def _shell_readback_evidence(drv: CalDeskVmDriver) -> dict:
    """What a read-only reading of the shell says for the report, when the stop call's reply is missing or is a
    failure: ``shellAfter`` is ``{pid: start time}`` of the shell's owners, or None with ``readBackError`` saying
    why - read as "not known", never as "gone"."""
    try:
        seen, read_error = _shell_instances_now(drv)
    except (Exception, SystemExit) as exc:  # noqa: BLE001 - evidence only, never repeated
        return {"shellAfter": None, "readBackError": _error_text(exc)}
    return {"shellAfter": seen, "readBackError": read_error}


def _original_instances_alive(drv: CalDeskVmDriver, originals: dict[int, int]) -> tuple[set[str], str]:
    """Which of ``originals`` (``{pid: start time}``) are still running, looked up directly by
    :func:`_instances_alive_ps`: ``({"pid|ticks", ...}, "")`` when the look was taken, ``(set(), reason)`` when it was
    not - the call failed, the reply is cut, says ``ERR=1``, or names something that is not a process instance. An
    empty set is a reading of "gone" only when the reason is empty."""
    try:
        out = drv.desktop_eval(_instances_alive_ps(originals))
    except (Exception, SystemExit) as exc:  # noqa: BLE001 - evidence only, never repeated
        return set(), _error_text(exc)
    if not any(ln.startswith("ALIVE=") for ln in out.splitlines()):
        return set(), f"the reply does not name the instances it looked up (no ALIVE= line): {out[:300]!r}"
    if _line_of(out, "ERR=") != "0":
        return set(), _line_of(out, "WHY=") or f"the reply does not say the look was taken: {out[:300]!r}"
    try:
        alive = _instances_of(out, "ALIVE=")
    except ScenarioFailure as exc:
        return set(), str(exc)[:300]
    return {f"{pid}|{ticks}" for pid, ticks in alive.items() if originals.get(pid) == ticks}, ""


def _observe_explorer(drv: CalDeskVmDriver) -> dict:
    """What runs under the name explorer.exe right now, for the report."""
    wins = _req(drv, "windows", {"process": "explorer", "all": True}).get("windows") or []
    return {"running": sorted({w["Pid"] for w in wins}), "windowCount": len(wins)}


def _stop_explorer_if_quiet(drv: CalDeskVmDriver, vm: Any) -> dict:
    """End explorer.exe and report what happened, for the restart check. One call: it counts the user's folder
    windows again, reads the file-operation windows of the shell and ends only the processes that call verified
    as the owners of the shell's windows - unless the desktop is in use, then it ends nothing (``busy``,
    ``observedAfterwards``). ``stopped`` is True only when the reply says the processes it ended were exactly the
    shell's owners and nothing of them is left; a reply that cannot be read as that raises.

    Who the shell's owners are is read once more before the stop is sent, down to the process instance (pid and
    start time): it is what a lost reply is judged by, and the stop is not sent unless that reading names at least
    one instance. The stop is never repeated. When the reply is lost the shell is read back by the read-only call
    AND every original instance is looked up directly (``Get-Process -Id`` and its start time): the original
    instances gone and anything running under the name a new instance - ``stopped`` (``confirmedAfterLostResponse``);
    an original instance still running by either reading - ``stillRunning``; a reading or a look that cannot be
    taken - ``outcomeUnknown``. When the script ran and failed (``scriptFailed``) the reply says what the agent
    reported and a read-only reading says whether the original instances are still running
    (``originalsStillRunning``, None when that could not be read either)."""
    activity = _explorer_user_activity(drv)
    if activity["conflict"]:
        return {"stopped": False, **activity}
    before = activity["shellOwners"]
    if not before:
        return {"stopped": False, **activity, "shellOwnerNotFound": True}
    # Without a reading of the owners as instances the stop is not sent: a stop that could not be read back must
    # not be lost. Nor with an empty one: the listing named the shell a moment ago, and the reading right before
    # the stop names no owner - the taskbar went in between, or the enumeration missed it - so nothing is verified
    # to be the shell's owner right now, and a lost reply would be judged by nothing (2026-12-15, review P1-2).
    originals, unreadable = _shell_instances_now(drv)
    if originals is None:
        return {"stopped": False, **activity, "shellUnreadable": unreadable}
    if not originals:
        return {"stopped": False, **activity, "shellOwnerNotFound": True}
    try:
        out = drv.desktop_eval(_EXPLORER_STOP_IF_QUIET_PS)
    except ScriptFailedError as exc:
        # The script ran and failed - the agent said so with a code (COMMAND_FAILED: an exception escaped the eval;
        # SCRIPT_FAILED: the agent's error record). The report gets that, and whether the original instances are
        # still running; stopped stays False whatever the reading says, because the reply that would have named
        # what was ended is missing.
        evidence = _shell_readback_evidence(drv)
        seen = evidence["shellAfter"]
        return {
            "stopped": False,
            "scriptFailed": True,
            "agentCode": exc.code,
            "error": exc.detail[:300],
            "shellOwnersBefore": before,
            "shellBefore": originals,
            "shellOwnersAfter": sorted(seen) if seen is not None else None,
            "originalsStillRunning": (
                None if seen is None else [f"{pid}|{ticks}" for pid, ticks in sorted(originals.items()) if seen.get(pid) == ticks]
            ),
            "readBackError": evidence["readBackError"],
            "folderWindows": -1,
            "folderWindowUrls": [],
            "busyWindows": None,
        }
    except (Exception, SystemExit) as exc:  # noqa: BLE001 - judged below, never repeated
        lost = _error_text(exc)
        try:
            seen, read_error = _shell_instances_now(drv)
        except (Exception, SystemExit) as exc2:  # noqa: BLE001 - the message below is the evidence
            raise ScenarioFailure(
                f"explorer stop: the agent did not answer ({lost}) and the shell cannot be read back either "
                f"({_error_text(exc2)}); the stop was not repeated and the outcome is unknown"
            ) from exc
        if read_error:
            return {
                "stopped": False,
                "outcomeUnknown": True,
                "lostResponse": lost,
                "readBackError": read_error,
                "shellOwnersBefore": before,
                "shellBefore": originals,
                "shellAfter": None,
                "folderWindows": -1,
                "folderWindowUrls": [],
                "busyWindows": None,
            }
        # The enumeration is not the proof. A shell whose taskbar went - it is going down, or the enumeration
        # missed it - names no owner while its process still runs, and "no owner left" read as "the original
        # instances are gone" (2026-12-15, review P1-2). Every original instance is looked up directly, by pid and
        # start time; the stop is confirmed only when the look was taken and found none of them. Either reading
        # that still shows an original instance wins.
        alive, look_error = _original_instances_alive(drv, originals)
        if look_error:
            return {
                "stopped": False,
                "outcomeUnknown": True,
                "lostResponse": lost,
                "readBackError": look_error,
                "shellOwnersBefore": before,
                "shellBefore": originals,
                "shellOwnersAfter": sorted(seen),
                "shellAfter": seen,
                "folderWindows": -1,
                "folderWindowUrls": [],
                "busyWindows": None,
            }
        survivors = sorted({f"{pid}|{ticks}" for pid, ticks in sorted(originals.items()) if seen.get(pid) == ticks} | alive)
        if survivors:
            return {
                "stopped": False,
                "stillRunning": True,
                "lostResponse": lost,
                "survivingInstances": survivors,
                "shellOwnersBefore": before,
                "shellBefore": originals,
                "shellOwnersAfter": sorted(seen),
                "shellAfter": seen,
                "folderWindows": -1,
                "folderWindowUrls": [],
                "busyWindows": None,
            }
        return {
            "stopped": True,
            "pids": [],
            "newPids": sorted(seen),
            "shellOwners": sorted(originals),
            "shellOwnersBefore": before,
            "shellBefore": originals,
            "shellOwnersAfter": sorted(seen),
            "shellAfter": seen,
            "confirmedAfterLostResponse": True,
            "lostResponse": lost,
        }
    count = re.search(r"^COUNT=(-?\d+)\s*$", out, re.M)
    _check(count is not None, f"explorer stop script did not report the folder windows it counted: {out!r}")
    busy = re.search(r"^BUSY=(-?\d+)\s*$", out, re.M)
    why = _line_of(out, "WHY=")
    reading = {
        "folderWindows": int(count.group(1)),
        "folderWindowUrls": [u for u in _line_of(out, "URLS=").split(";") if u],
        "busyWindows": int(busy.group(1)) if busy else None,
        "busyUnreadable": why,
    }
    # The script ends something only when COUNT is 0 and BUSY is 0 (docs/WIN11-VM.md step 13 (4)): a reply that
    # says the desktop was not in use - or could not say, BUSY=-1 / no BUSY= line - and names processes it ended
    # contradicts itself, and none of it is believed. Read as "ended nothing" before (2026-12-15, review P2 G4):
    # BUSY=-1 with a PIDS= line passed for a quiet desktop where nothing was stopped.
    ended = _pids_of(out, "PIDS=")
    _check(
        not ended or (int(count.group(1)) == 0 and busy is not None and int(busy.group(1)) == 0),
        f"explorer stop script says the desktop was not quiet (COUNT={count.group(1)}, BUSY={busy.group(1) if busy else None}) "
        f"but ended processes: {ended}: {out!r}",
    )
    if int(count.group(1)) != 0 or busy is None or int(busy.group(1)) != 0:
        return {"stopped": False, **reading, "observedAfterwards": _observe_explorer(drv)}
    shell = _instances_of(out, "SHELL=")
    shell_ids = sorted(shell)
    ids = _pids_of(out, "PIDS=")
    new_instances = _instances_of(out, "NEW=")
    new_pids = sorted(new_instances)
    if _line_of(out, "NOSHELL=") != "":
        _check(
            not ids and not shell,
            f"explorer stop script reports no shell owner window but ended processes or named owners: {out!r}",
        )
        return {"stopped": False, **reading, "shellOwnerNotFound": True, "newPids": new_pids, "observedAfterwards": _observe_explorer(drv)}
    _check(
        bool(shell) and bool(ids),
        f"explorer stop script names no shell owner (SHELL=) or no ended process (PIDS=): {out!r}",
    )
    left = re.search(r"^LEFT=(\d+)\s*$", out, re.M)
    _check(left is not None, f"explorer stop script did not report what was left of the processes it ended: {out!r}")
    _check(
        int(left.group(1)) == 0,
        f"explorer is still running after Stop-Process (script ended {ids}, {left.group(1)} left): {out!r}",
    )
    _check(
        set(ids) == set(shell),
        f"explorer stop script ended processes that are not exactly the shell's owners: ended {ids}, owners {shell_ids}: {out!r}",
    )
    _check(
        any(ln.startswith("NEW=") for ln in out.splitlines()),
        f"explorer stop script did not report the shell owners it saw after the stop: {out!r}",
    )
    _check(
        not set(new_instances.items()) & set(shell.items()),
        f"explorer stop script reports a process instance it ended as the shell it sees after the stop: "
        f"ended {shell_ids}, after {sorted(f'{pid}|{ticks}' for pid, ticks in new_instances.items())}: {out!r}",
    )
    # By instance, not by pid: a pid Windows handed to a new process in the meantime is the new shell (or any other
    # process), not one the call ended - read as the ended shell by pid alone (2026-12-15, review P2 G5).
    result = {"stopped": True, "pids": ids, "newPids": new_pids, "shellOwners": shell_ids, **reading}
    result["shellInstances"] = [f"{pid}|{shell[pid]}" for pid in shell_ids]
    if _line_of(out, "NEWWHY="):
        # The shell could not be read again after the stop: what runs under the name now is not known here - the
        # restart check that follows is, and it does not start from a guess.
        result["newShellUnreadable"] = _line_of(out, "NEWWHY=")
    return result


def _explorer_step_verdict(stop: dict) -> tuple[str, str] | None:
    """What step 13 records for a shell it did not restart - ``(status, detail)`` - or None when ``stop`` says the
    shell was stopped (``stopped`` True) and the step goes on to the restart check. Three outcomes cannot stand
    behind "the shell is as it was", and each is FAIL with what is known - and only that: the stop script ran and
    failed (``scriptFailed``), its reply was lost and an original instance is still running (``stillRunning``), its
    reply was lost and the shell could not be read back (``outcomeUnknown``). The handbook lists a failed stop as
    FAIL (docs/WIN11-VM.md step 13); a WARN here would claim the shell was kept on a reading that cannot show it.
    Everything else is a skip - WARN: the desktop in use (before the stop call, or as the call itself counted), no
    window naming the shell, the owners unreadable before the stop was sent. ``stop`` without ``stopped`` is the
    activity check's own result (``conflict``): WARN as well.

    The numbers are the reading the decision was made on: the stop call's own count (``busyWindows``, -1 with
    ``busyUnreadable`` when its reading failed) or, when the check before the call already found the desktop in use,
    that check's listing. A later look (``observedAfterwards``) is only context."""
    if stop.get("stopped"):
        return None
    if stop.get("scriptFailed"):
        seen = stop.get("originalsStillRunning")
        if seen is None:
            state = f"回读失败，外壳状态未知（{stop.get('readBackError')}）"
        elif seen:
            state = f"回读：外壳原实例 {seen} 仍在运行"
        else:
            state = f"回读：外壳原实例已不在（终止脚本可能已结束外壳；现在的外壳属主 {stop.get('shellOwnersAfter')}）"
        # Only the reading that shows the original instance alive can say that this is not "the shell was kept".
        kept = "，不按「保持原样」记" if seen else ""
        return "FAIL", f"终止脚本执行失败（{stop.get('agentCode')}：{stop.get('error')}）；{state}。终止未确认完成，按失败处理{kept}"
    if stop.get("stillRunning"):
        return "FAIL", (
            f"终止回复丢失（{stop.get('lostResponse')}）；回读：外壳原实例 {stop.get('survivingInstances')} 仍在运行。"
            f"未重复终止，按失败处理"
        )
    if stop.get("outcomeUnknown"):
        return "FAIL", (
            f"终止回复丢失（{stop.get('lostResponse')}）；回读失败（{stop.get('readBackError')}），结果未知。"
            f"未重复终止，按失败处理"
        )
    folders = stop.get("folderWindows")
    folder_text = "无法读取" if folders is None or folders < 0 else str(folders)
    if "busyWindows" in stop:
        busy = stop["busyWindows"]
        busy_text = "文件操作窗口无法读取" if busy is None or busy < 0 else f"{busy} 个文件操作窗口"
    else:
        busy_text = f"{len(stop.get('fileOperationWindows') or [])} 个文件操作窗口"
    if stop.get("shellOwnerNotFound"):
        extra = "（桌面静止，但没有窗口指明外壳进程，不按名字终止）"
    elif stop.get("shellUnreadable"):
        extra = f"（外壳属主读取失败：{stop.get('shellUnreadable')}，未发终止）"
    else:
        extra = ""
    when = "终止前复查" if "stopped" in stop else ""
    return "WARN", (
        f"未执行：{when}检测到 {folder_text} 个资源管理器文件夹窗口、{busy_text}{extra}；"
        f"为不销毁用户现场，explorer.exe 保持原样"
    )


def _guest_tz_id(drv: CalDeskVmDriver, vm: Any) -> str:
    """Current guest timezone id. ``tzutil /g`` reads the registry, so it never sees a process-cached local timezone."""
    return _last_line(_guest_ps(drv, vm, "tzutil /g")) or drv.guest_timezone_id()


def _set_guest_tz(drv: CalDeskVmDriver, vm: Any, tz_id: str) -> None:
    _guest_ps(drv, vm, f"tzutil /s {_psq(tz_id)}; tzutil /g")
    time.sleep(1.0)
    _check(_guest_tz_id(drv, vm) == tz_id, f"tzutil did not switch the guest timezone: {_guest_tz_id(drv, vm)!r} != {tz_id!r}")


def _week_monday(day: datetime) -> date:
    """Monday of the (Monday-based) week that contains ``day``."""
    return (day - timedelta(days=day.weekday())).date()


def _pick_day_change_tz(drv: CalDeskVmDriver, vm: Any, current_date: datetime) -> dict:
    """A Windows timezone whose local date differs from ``current_date`` (what the guest — and therefore the app —
    considers today right now). Simulates a date change / cross-midnight without waiting for one. Every conversion uses
    explicit TimeZoneInfo ids: the long-lived agent process must never be asked for its cached local timezone.

    Among the candidates, one whose date lies in a different Monday-based week is preferred (``crossesWeek`` True): then
    the week header itself must change, which makes a stale UI recognisable. A same-week date change (``crossesWeek``
    False) leaves the header untouched and is therefore additionally proven by the today card's pixel colour."""
    ids = ",".join(_psq(t) for t in DAY_CHANGE_TZ_CANDIDATES)
    script = (
        "$now = [DateTime]::UtcNow; $out = @(); "
        "foreach ($id in @(" + ids + ")) { try { $t = [TimeZoneInfo]::FindSystemTimeZoneById($id); "
        "$out += ($id + '|' + [TimeZoneInfo]::ConvertTimeFromUtc($now, $t).ToString('yyyy-MM-dd HH:mm')) } catch { } }; "
        "$out -join \"`n\""
    )
    today_iso = current_date.strftime("%Y-%m-%d")
    current_week = _week_monday(current_date)
    pick = ""
    pick_crosses = False
    fallback = ""
    for line in _guest_ps(drv, vm, script).splitlines():
        if line.count("|") != 1:
            continue
        local_now = line.split("|", 1)[1].strip()
        if local_now[:10] == today_iso:
            continue
        try:
            candidate = datetime.strptime(local_now[:10], "%Y-%m-%d")
        except ValueError:
            continue
        crosses = _week_monday(candidate) != current_week
        if crosses and not pick_crosses:
            pick, pick_crosses = line.strip(), True
        elif not fallback:
            fallback = line.strip()
    if not pick:
        pick, pick_crosses = fallback, False
    _check(bool(pick), f"no candidate timezone is on a different local date than {today_iso}: {_guest_ps(drv, vm, script)!r}")
    tz_id, local_now = pick.split("|", 1)
    date_iso = local_now.strip()[:10]
    new_date = datetime.strptime(date_iso, "%Y-%m-%d")  # validate (evidence stays JSON-serialisable: strings only)
    return {
        "id": tz_id.strip(),
        "localNow": local_now.strip(),
        "date": date_iso,
        "fromDate": today_iso,
        "newDate": new_date,
        "crossesWeek": _week_monday(new_date) != current_week,
    }


# ---- Notepad (foreground victim for the non-stealing-focus proof) ----
#
# Ownership is proven by ONE thing only — the per-run victim token (``batch3-victim-<uuid8>``, the name of the empty
# file handed to notepad.exe): a Notepad window/tab is ours while its title strictly contains the token, a Notepad pid is
# ours while it is not pre-existing AND its Win32_Process.CommandLine contains the token. Nothing else is ever assumed:
# no "new pid", no "new window" belongs to this batch by itself, so a pre-existing Notepad — or an unrelated Notepad
# started by somebody else during the run — is never moved, typed into or closed.


def _notepad_pids(drv: CalDeskVmDriver) -> set:
    return {int(p.get("id")) for p in _ps_list(drv, "notepad") if p.get("id") is not None}


def _notepad_procs(drv: CalDeskVmDriver, victim_token: str) -> dict[int, dict]:
    """``{pid: {"hasToken": bool, "cmd": str}}`` for every notepad.exe, straight from CIM ``Win32_Process`` (the ``ps``
    command carries no command line). ``hasToken`` is computed on the guest with an ordinal (case-sensitive) search so
    a long command line never has to survive the agent's 400-column ``Out-String`` wrapping; only a 160-character excerpt
    is reported, for evidence. A CIM failure raises instead of silently returning "no processes"."""
    script = (
        "$ErrorActionPreference = 'Stop'; $tok = " + _psq(victim_token) + "; $out = @(); "
        "foreach ($p in @(Get-CimInstance Win32_Process -Filter \"Name='notepad.exe'\")) { "
        "$cl = [string]$p.CommandLine; "
        "$out += ('{0}|{1}|{2}' -f [int]$p.ProcessId, "
        "($cl.IndexOf($tok, [System.StringComparison]::Ordinal) -ge 0), "
        "$cl.Substring(0, [Math]::Min(160, $cl.Length))) }; "
        "$out -join \"`n\""
    )
    procs: dict[int, dict] = {}
    for line in drv.desktop_eval(script).splitlines():
        parts = line.strip().split("|", 2)
        if len(parts) != 3 or not parts[0].isdigit() or parts[1] not in ("True", "False"):
            continue
        procs[int(parts[0])] = {"hasToken": parts[1] == "True", "cmd": parts[2]}
    return procs


def _create_victim_file(drv: CalDeskVmDriver, dir_name: str, victim_token: str) -> tuple[str, str]:
    """Create this run's private guest directory ``%TEMP%\\<dir_name>`` (must not exist yet) holding one empty
    ``<victim_token>.txt``. Returns ``(dir, file)``; both are validated against the guest's ``%TEMP%`` so a later
    recursive delete can only ever hit this exact directory."""
    script = (
        "$ErrorActionPreference = 'Stop'; "
        f"$dir = Join-Path $env:TEMP {_psq(dir_name)}; "
        "if (Test-Path -LiteralPath $dir) { throw \"victim directory already exists: $dir\" }; "
        "New-Item -ItemType Directory -Path $dir | Out-Null; "
        f"$file = Join-Path $dir ({_psq(victim_token)} + '.txt'); "
        "if (Test-Path -LiteralPath $file) { throw \"victim file already exists: $file\" }; "
        "New-Item -ItemType File -Path $file | Out-Null; "
        "$out = @($env:TEMP, $dir, $file); $out -join \"`n\""
    )
    lines = [ln.strip() for ln in drv.desktop_eval(script).splitlines() if ln.strip()]
    _check(len(lines) == 3, f"victim directory creation returned {len(lines)} line(s) instead of 3: {lines[:5]}")
    temp_root, victim_dir, victim_file = lines
    _check(
        temp_root.lower().rstrip("\\") != "" and victim_dir.lower() == (temp_root.rstrip("\\") + "\\" + dir_name).lower(),
        f"victim directory {victim_dir!r} is not %TEMP%\\{dir_name} (TEMP={temp_root!r})",
    )
    _check(
        victim_file.lower() == (victim_dir + "\\" + victim_token + ".txt").lower(),
        f"victim file {victim_file!r} is not {victim_dir}\\{victim_token}.txt",
    )
    return victim_dir, victim_file


def _victim_window(drv: CalDeskVmDriver, hwnd: Any, victim_token: str, action: str) -> dict:
    """Fresh description of this batch's Notepad window ``hwnd`` — only if it still exists AND its title still strictly
    contains ``victim_token``. Every move / activation / keystroke / close aimed at "our" Notepad goes through here
    first: a handle that vanished, or that now shows another file or somebody else's tab, is never touched."""
    want = int(hwnd)
    for w in drv.windows(process="notepad", all_=True):
        if int(w.get("Hwnd") or 0) == want:
            title = str(w.get("Title") or "")
            _check(
                victim_token in title,
                f"refusing {action}: Notepad window 0x{want:X} is now titled {title!r}, which does not contain "
                f"{victim_token!r} — it is no longer this batch's window/tab",
            )
            return w
    raise ScenarioFailure(f"refusing {action}: this batch's Notepad window 0x{want:X} ({victim_token!r}) no longer exists")


def _victim_window_or_none(drv: CalDeskVmDriver, hwnd: Any, victim_token: str) -> dict | None:
    """Like ``_victim_window`` but ``None`` (instead of raising) when the window is gone or no longer titled with the
    token — i.e. when there is nothing left that belongs to this batch."""
    want = int(hwnd)
    for w in drv.windows(process="notepad", all_=True):
        if int(w.get("Hwnd") or 0) == want:
            return w if victim_token in str(w.get("Title") or "") else None
    return None


def _victim_foreground(drv: CalDeskVmDriver, hwnd: Any, victim_token: str, action: str) -> None:
    """Before any keystroke: in the agent's real input mode keys go to whatever window is in front, so our verified
    window must be the foreground window itself — "some Notepad is in front" is not enough (it could be the user's)."""
    _victim_window(drv, hwnd, victim_token, action)
    fg = _fg(drv)
    seen = {k: fg.get(k) for k in ("Hwnd", "Pid", "Process", "Title")} if fg else None
    _check(
        fg is not None and int(fg.get("Hwnd") or 0) == int(hwnd),
        f"refusing {action}: the foreground window is {seen}, not this batch's Notepad 0x{int(hwnd):X}",
    )


def _has_foreign_notepad_tabs(drv: CalDeskVmDriver, hwnd: Any, victim_token: str) -> bool:
    """Return True unless an untruncated UIA TabItem scan proves ``hwnd`` has no tab other than ``victim_token``.

    Classic Win32 Notepad has zero TabItems (returns False). Tabbed Notepad with 0..1 matching tabs returns
    False only when UIA succeeded with explicit scan metadata (``rootErrors == 0``, ``skipped == 0``,
    ``truncated is False``) and no unrelated TabItem exists."""
    want = int(hwnd)
    try:
        res = _uia_query(drv, process="notepad", hwnd=want, control_type="TabItem", limit=_UIA_TAB_LIMIT)
    except (Exception, SystemExit, TypeError):
        return True
    root_errors = res.get("rootErrors")
    skipped = res.get("skipped")
    if (
        type(root_errors) is not int
        or root_errors != 0
        or type(skipped) is not int
        or skipped != 0
        or res.get("truncated") is not False
    ):
        return True
    items = res.get("items") or []
    tabs = [it for it in items if str(it.get("controlType") or "") == "TabItem"]
    if len(tabs) != len(items):
        return True
    if not tabs:
        return False
    if len(tabs) > 1 or len(tabs) >= _UIA_TAB_LIMIT:
        return True
    name = str(tabs[0].get("name") or "")
    return not name.strip() or victim_token not in name


def _notepad_pid_has_other_windows(drv: CalDeskVmDriver, pid: int, victim_token: str) -> bool:
    """Return True if ``pid`` owns any Notepad window that does not strictly belong to ``victim_token`` alone.

    Prevents process-wide ``kill`` whenever a tracked PID has a second window (e.g. an unsaved document) OR
    when the active tab in a window was switched away from ``victim_token`` (so the title no longer matches)."""
    vis_wins = drv.windows(process="notepad")
    all_wins = drv.windows(process="notepad", all_=True)
    vis_hwnds = {int(w.get("Hwnd") or 0) for w in vis_wins}
    for w in (*vis_wins, *all_wins):
        if int(w.get("Pid") or 0) != int(pid):
            continue
        wh = int(w.get("Hwnd") or 0)
        title = str(w.get("Title") or "")
        cls = w.get("Class")
        if cls in ("MSCTFIME UI", "IME"):
            continue
        has_area = int(w.get("Width") or 0) > 0 and int(w.get("Height") or 0) > 0
        is_doc_window = (
            (wh in vis_hwnds)
            or (cls == "Notepad")
            or (bool(title.strip()) and (cls is None or has_area))
        )
        if not is_doc_window:
            continue
        if not victim_token or victim_token not in title:
            return True
        if wh and _has_foreign_notepad_tabs(drv, wh, victim_token):
            return True
    return False


def _find_victim_tab_anywhere(drv: CalDeskVmDriver, victim_token: str) -> dict | None:
    """Return a shared-window descriptor if ANY Notepad window still holds a UIA TabItem matching ``victim_token``
    (including unselected background tabs whose window title currently shows a different tab)."""
    if not victim_token:
        return None
    vis_wins = drv.windows(process="notepad")
    all_wins = drv.windows(process="notepad", all_=True)
    seen_hwnds: set[int] = set()
    for w in (*vis_wins, *all_wins):
        wh = int(w.get("Hwnd") or 0)
        if not wh or wh in seen_hwnds:
            continue
        seen_hwnds.add(wh)
        if w.get("Class") in ("MSCTFIME UI", "IME"):
            continue
        try:
            res = _uia_query(drv, process="notepad", hwnd=wh, control_type="TabItem", limit=_UIA_TAB_LIMIT)
        except (Exception, SystemExit, TypeError):
            continue
        for it in (res.get("items") or []):
            name = str(it.get("name") or "")
            wtitle = str(it.get("windowTitle") or "")
            if victim_token in name or victim_token in wtitle:
                return {**w, "Hwnd": wh, "shared": True, "tabName": name or wtitle}
    return None


def _victim_file_still_referenced(
    drv: CalDeskVmDriver,
    victim_token: str,
    preexisting_hwnds: set[int],
    preexisting_pids: set[int] | None = None,
) -> bool:
    """Return True if any Notepad window title or UIA TabItem still references ``victim_token``, or if a live
    document window's tabs could not be completely scanned (fail-closed before deleting the backing directory)."""
    if not victim_token:
        return False
    vis_wins = drv.windows(process="notepad")
    all_wins = drv.windows(process="notepad", all_=True)
    vis_hwnds = {int(w.get("Hwnd") or 0) for w in vis_wins}
    doc_hwnds: set[int] = set()
    for w in (*vis_wins, *all_wins):
        wh = int(w.get("Hwnd") or 0)
        cls = w.get("Class")
        if cls in ("MSCTFIME UI", "IME"):
            continue
        title = str(w.get("Title") or "")
        has_area = int(w.get("Width") or 0) > 0 and int(w.get("Height") or 0) > 0
        is_doc_window = (wh in vis_hwnds) or (cls == "Notepad") or (bool(title.strip()) and (cls is None or has_area))
        if not is_doc_window:
            continue
        if victim_token in title:
            return True
        if wh:
            doc_hwnds.add(wh)
    for wh in sorted(doc_hwnds):
        try:
            res = _uia_query(drv, process="notepad", hwnd=wh, control_type="TabItem", limit=_UIA_TAB_LIMIT)
        except (Exception, SystemExit, TypeError):
            return True
        root_errors = res.get("rootErrors")
        skipped = res.get("skipped")
        if (
            type(root_errors) is not int
            or root_errors != 0
            or type(skipped) is not int
            or skipped != 0
            or res.get("truncated") is not False
        ):
            return True
        for it in (res.get("items") or []):
            name = str(it.get("name") or "")
            wtitle = str(it.get("windowTitle") or "")
            if victim_token in name or victim_token in wtitle:
                return True
    return False


def _find_victim_window(
    drv: CalDeskVmDriver,
    victim_token: str,
    preexisting_hwnds: set[int],
    preexisting_pids: set[int] | None = None,
) -> dict | None:
    """The Notepad window showing this batch's victim file — its title must strictly contain ``victim_token``.

    A newly appeared HWND is marked ``shared=False`` ONLY when its PID is known and NOT in ``preexisting_pids``,
    AND an untruncated UIA TabItem scan shows no unrelated tabs in that window; any other matching HWND (including
    a new HWND opened by a pre-existing Notepad process alongside user tabs) is marked ``shared=True``."""
    keep_pids = {int(p) for p in (preexisting_pids or set())}
    fresh = [w for w in drv.windows(process="notepad") if victim_token in str(w.get("Title") or "")]
    owned_candidates: list[dict] = []
    shared_candidates: list[dict] = []
    for w in fresh:
        w_hwnd = int(w.get("Hwnd") or 0)
        w_pid = int(w.get("Pid") or 0)
        is_shared = (
            w_hwnd in preexisting_hwnds
            or w_pid <= 0
            or w_pid in keep_pids
            or _has_foreign_notepad_tabs(drv, w_hwnd, victim_token)
        )
        if is_shared:
            shared_candidates.append({**w, "shared": True})
        else:
            owned_candidates.append({**w, "shared": False})
    if owned_candidates:
        return owned_candidates[0]
    if shared_candidates:
        return shared_candidates[0]
    return None


def _placement_fields(raw: Any) -> dict | None:
    """The ten placement fields of a placement as the agent reports it, keyed like ``_PLACEMENT_KEYS``.

    The agent serializes the native WINDOWPLACEMENT with its C# member names (``ShowCmd``, ``MinX`` ...), so names are
    matched case-insensitively. ``None`` when any field is missing or not a whole number."""
    if not isinstance(raw, dict):
        return None
    flat = {str(k).lower(): v for k, v in raw.items()}
    fields: dict[str, int] = {}
    for key in _PLACEMENT_KEYS:
        value = flat.get(key.lower())
        if isinstance(value, bool) or not isinstance(value, (int, float)) or int(value) != value:
            return None
        fields[key] = int(value)
    return fields


def _window_placement(drv: CalDeskVmDriver, hwnd: Any) -> dict:
    """OS placement (show state + normal rect) of one window, as the agent reports it. Raises when unreadable."""
    res = _req(drv, "placement", {"hwnd": int(hwnd)})
    raw = (res or {}).get("placement")
    fields = _placement_fields(raw)
    _check(fields is not None, f"placement of window 0x{int(hwnd):X} is unreadable: {raw!r}")
    return fields


def _verify_expanded_restart(drv: CalDeskVmDriver) -> None:
    toggles = drv.uia_wait("重启后的工作区切换按钮", title=WEEK_TITLE, exact_title=True,
                           automation_id="WorkspaceToggle", control_type="Button")
    _check(len(toggles) == 1 and toggles[0].get("name") == "收起", f"expanded workspace not restored after restart: {toggles}")


def _assert_workspace_maximized(drv: CalDeskVmDriver, expected: bool) -> dict:
    placement = _window_placement(drv, _week(drv)["Hwnd"])
    _check(placement["showCmd"] == (3 if expected else 1), f"workspace maximize state should be {expected}: {placement}")
    return placement


def _placement_matches(expected: dict, observed: dict, *, tol: int = 2) -> bool:
    """Same show state and a normal rect within ``tol`` pixels on every edge."""

    def box(p: dict) -> tuple[int, int, int, int]:
        return p["left"], p["top"], p["right"] - p["left"], p["bottom"] - p["top"]

    e, o = box(expected), box(observed)
    return (
        expected["showCmd"] == observed["showCmd"]
        and all(abs(a - b) <= tol for a, b in zip(e, o))
    )


def _notepad_pre_state(drv: CalDeskVmDriver, hwnds: set) -> dict[int, dict]:
    """Placements of windows that existed BEFORE this batch touched Notepad: hwnd -> placement.

    Taken before the victim file is opened, so a window this batch merely borrows (and later restores, moves and
    activates) can be put back exactly as the user left it - including "was minimized" / "was maximized".
    Only visible, titled Notepad windows are snapshotted (what ``windows(process="notepad")`` reports); the hidden
    per-thread helper windows that ``all_=True`` also lists are never touched, so they need no restoration."""
    visible = {int(w.get("Hwnd") or 0) for w in drv.windows(process="notepad")}
    return {int(h): _window_placement(drv, int(h)) for h in sorted(int(x) for x in (hwnds & visible)) if int(h) > 0}


def _preexisting_notepad_check(drv: CalDeskVmDriver, preexisting_pids: set, preexisting_state: dict[int, dict]) -> dict:
    """The user's own Notepad as it is now, compared with what the preflight found (pids, windows, show state, position).

    Returns the evidence entry when nothing differs; raises ``ScenarioFailure`` naming what does. An entry that merely
    lists what is still there proved nothing: a user window closed, minimised or moved by this run looked the same as
    an untouched one."""
    alive = _notepad_pids(drv)
    gone = sorted(int(p) for p in set(preexisting_pids) - set(alive))
    listed_now = {int(w.get("Hwnd") or 0) for w in drv.windows(process="notepad")}
    missing = sorted(h for h in preexisting_state if h not in listed_now)
    now_state = _notepad_pre_state(drv, listed_now) if preexisting_state else {}
    moved = {
        f"0x{h:X}": {"before": preexisting_state[h], "now": now_state[h]}
        for h in sorted(preexisting_state)
        if h in now_state and not _placement_matches(preexisting_state[h], now_state[h])
    }
    problems = []
    if gone:
        problems.append(f"pre-existing Notepad pid(s) no longer running: {gone}")
    if missing:
        problems.append(f"pre-existing Notepad window(s) gone: {[f'0x{h:X}' for h in missing]}")
    if moved:
        problems.append(f"pre-existing Notepad window(s) shown or placed differently: {moved}")
    _check(not problems, "the user's own Notepad is not as the preflight found it: " + "; ".join(problems))
    return {
        "label": "NotepadCheck",
        "preexisting": sorted(int(p) for p in preexisting_pids),
        "preexistingUntouched": True,
        "preexistingWindows": sorted(f"0x{h:X}" for h in preexisting_state),
    }


def _launch_notepad(
    drv: CalDeskVmDriver,
    preexisting: set,
    tracked: set,
    victim_token: str,
    victim_file: str,
    *,
    info_out: dict | None = None,
) -> dict:
    """Open the per-run victim file in Notepad and return the verified window (``hwnd`` / ``shared`` / …).

    Populates ``info_out`` immediately upon discovering the token-bearing HWND (before ``_notepad_procs`` CIM
    inspection) so cleanup still knows about an opened shared tab or window if CIM fails afterwards.
    Only pids that are not pre-existing AND carry the token in their command line enter ``tracked``."""
    _check(bool(victim_token) and bool(victim_file), "_launch_notepad needs this run's victim token and victim file")
    exe = _system_exe(drv, r"System32\notepad.exe")
    preexisting_hwnds = {int(w.get("Hwnd") or 0) for w in drv.windows(process="notepad", all_=True)}
    # Before anything is opened: the placement every pre-existing Notepad window had when the user left it.
    preexisting_state = _notepad_pre_state(drv, preexisting_hwnds)
    keep_off = {int(p) for p in preexisting}
    if info_out is not None:
        info_out.setdefault("victimToken", victim_token)
        info_out.setdefault("victimFile", victim_file)
        info_out.setdefault("typedText", "")
        info_out["preexistingHwnds"] = sorted(preexisting_hwnds)
        info_out["preexistingPids"] = sorted(keep_off)
        info_out["preexistingState"] = {str(h): dict(v) for h, v in preexisting_state.items()}
    try:
        launched = int(_req(drv, "launch", {"exe": exe, "args": [victim_file]}).get("pid") or 0)
    except (Exception, SystemExit):
        # The guest may have already opened the victim tab or spawned a token-bearing Notepad process
        # before the SSH/JSON reply was dropped. Best-effort discover both before re-raising so teardown tracks them.
        recovered_win: dict | None = None
        harvest_deadline = time.monotonic() + 3.0
        while True:
            try:
                recovered_win = _find_victim_window(drv, victim_token, preexisting_hwnds, keep_off)
                if recovered_win is None:
                    recovered_win = _find_victim_tab_anywhere(drv, victim_token)
            except (Exception, SystemExit):
                recovered_win = None
            if recovered_win is not None or time.monotonic() >= harvest_deadline:
                break
            time.sleep(0.3)
        if recovered_win is not None and info_out is not None:
            info_out.update(
                {
                    "pid": int(info_out.get("pid") or 0),
                    "pids": sorted(tracked),
                    "hwnd": recovered_win["Hwnd"],
                    "title": recovered_win.get("Title"),
                    "windowPid": recovered_win.get("Pid"),
                    "shared": bool(recovered_win.get("shared")),
                    "exe": exe,
                    "typedText": str(info_out.get("typedText") or ""),
                    "victimToken": victim_token,
                    "victimFile": victim_file,
                    "textBefore": info_out.get("textBefore"),
                    "preexistingHwnds": sorted(preexisting_hwnds),
                    "preexistingPids": sorted(keep_off),
                    "preexistingState": {str(h): dict(v) for h, v in preexisting_state.items()},
                    "savedPlacement": preexisting_state.get(int(recovered_win["Hwnd"])),
                }
            )
        try:
            procs_on_err = _notepad_procs(drv, victim_token)
            tracked |= {pid for pid, meta in procs_on_err.items() if meta["hasToken"] and pid not in keep_off}
            if info_out is not None:
                w_pid = int((recovered_win or {}).get("Pid") or 0)
                if recovered_win is not None and not info_out.get("shared") and keep_off and (w_pid <= 0 or w_pid not in tracked):
                    info_out["shared"] = True
                info_out["pids"] = sorted(tracked)
        except (Exception, SystemExit):
            if info_out is not None:
                info_out["pids"] = sorted(tracked)
        raise
    win: dict | None = None
    deadline = time.monotonic() + 20
    while True:
        win = _find_victim_window(drv, victim_token, preexisting_hwnds, keep_off)
        if win is not None:
            break
        if time.monotonic() >= deadline:
            try:
                procs_on_timeout = _notepad_procs(drv, victim_token)
                tracked |= {pid for pid, meta in procs_on_timeout.items() if meta["hasToken"] and pid not in keep_off}
            except (Exception, SystemExit):
                pass
            titles = [str(w.get("Title") or "") for w in drv.windows(process="notepad")]
            raise ScenarioFailure(
                f"notepad was launched (pid {launched}) but no Notepad window titled with {victim_token!r} appeared "
                f"within 20s (notepad titles now: {titles}); refusing to use an unverified Notepad window"
            )
        time.sleep(0.3)
    out: dict[str, Any] = info_out if info_out is not None else {}
    out.update(
        {
            "pid": launched,
            "pids": sorted(tracked),
            "hwnd": win["Hwnd"],
            "title": win.get("Title"),
            "windowPid": win.get("Pid"),
            "shared": bool(win.get("shared")),
            "exe": exe,
            "typedText": str(out.get("typedText") or ""),
            "victimToken": victim_token,
            "victimFile": victim_file,
            "textBefore": out.get("textBefore"),
            "preexistingHwnds": sorted(preexisting_hwnds),
            "preexistingPids": sorted(keep_off),
            "preexistingState": {str(h): dict(v) for h, v in preexisting_state.items()},
            "savedPlacement": preexisting_state.get(int(win["Hwnd"])),
        }
    )
    procs = _notepad_procs(drv, victim_token)
    tracked |= {pid for pid, meta in procs.items() if meta["hasToken"] and pid not in keep_off}
    w_pid = int(win.get("Pid") or 0)
    if not out["shared"] and keep_off and (w_pid <= 0 or w_pid not in tracked):
        # When pre-existing Notepad instances exist and Store activation opened a window whose PID is not
        # proven to belong exclusively to our token invocation, stay conservative and treat it as shared.
        out["shared"] = True
    out["pids"] = sorted(tracked)
    out["notepadProcs"] = [
        {"pid": pid, "hasToken": meta["hasToken"], "preexisting": pid in keep_off, "cmd": meta["cmd"]}
        for pid, meta in sorted(procs.items())
    ]
    return out


def _kill_notepad(
    drv: CalDeskVmDriver,
    pids: set,
    victim_token: str = "",
    preexisting: set | None = None,
    *,
    expected_editor_text: str | None = None,
) -> list[int]:
    """Kill only those ``pids`` that are STILL verifiably ours right now: a notepad.exe that is not pre-existing,
    whose command line contains ``victim_token`` (re-read from CIM immediately before the kill), AND that does not
    own any unrelated or unverified Notepad windows/tabs (and matches ``expected_editor_text`` on all doc windows).
    Everything else is dropped from ``pids`` and left alone."""
    if not pids:
        return []
    keep_off = {int(p) for p in (preexisting or set())}
    procs = _notepad_procs(drv, victim_token) if victim_token else {}
    targets = sorted(
        int(p)
        for p in pids
        if int(p) not in keep_off
        and procs.get(int(p), {}).get("hasToken")
        and not _notepad_pid_has_other_windows(drv, int(p), victim_token)
    )
    pids.clear()
    pids.update(targets)
    if not targets:
        return []
    kill_args: dict[str, Any] = {"pids": targets, "requireVictimToken": victim_token}
    if expected_editor_text is not None:
        kill_args["requireEditorText"] = expected_editor_text
    kill_res = _req(drv, "kill", kill_args, retry=False)
    if isinstance(kill_res, dict) and kill_res.get("refused"):
        pids.clear()
        raise ScenarioFailure(
            f"agent refused kill for Notepad pids {targets}: reason={kill_res.get('reason')!r}"
        )
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline:
        if not (set(targets) & _notepad_pids(drv)):
            pids.clear()
            return targets
        time.sleep(0.4)
    raise ScenarioFailure(f"notepad pids {targets} still running after kill")


_UIA_DEFAULT_LIMIT = 250
_UIA_TAB_LIMIT = 1000
_UIA_TEXT_CAP = 4096


def _normalize_newlines(text: str) -> str:
    return text.replace("\r\n", "\n").replace("\r", "\n")


def _utf16_code_units(text: str) -> int:
    return len(text.encode("utf-16-le", errors="surrogatepass")) // 2


def _uia_untruncated_value(item: dict | None) -> str | None:
    """Extract normalized UIA/Edit text ONLY when provably complete (not capped at UIA's UTF-16 GetText limit)."""
    if not isinstance(item, dict):
        return None
    val = item.get("value")
    if not isinstance(val, str):
        return None
    if item.get("valueTruncated") is True:
        return None
    units = _utf16_code_units(val)
    if item.get("valueTruncated") is False:
        return _normalize_newlines(val) if units <= _UIA_TEXT_CAP else None
    # Legacy mock/agent without explicit valueTruncated: guard both 4096 and 4095 surrogate-boundary cutoffs.
    if units >= _UIA_TEXT_CAP - 1:
        return None
    return _normalize_newlines(val)


def _uia_query(drv: CalDeskVmDriver, **kwargs: Any) -> dict:
    uia_query_fn = getattr(drv, "uia_query", None)
    if callable(uia_query_fn):
        res = uia_query_fn(**kwargs)
        if isinstance(res, dict):
            return res
    items = drv.uia(**kwargs)
    return {
        "items": items,
        "count": len(items),
        "truncated": None,
        "skipped": None,
        "rootErrors": None,
    }


def _verify_victim_tab_closed(drv: CalDeskVmDriver, hwnd: int, victim_token: str) -> tuple[bool, str]:
    """Positively confirm that our tab is closed, NOT merely unselected behind another tab in a shared window.

    * If the window ``hwnd`` itself disappeared, our tab cannot still be open inside it -> ``(True, "window-gone")``.
    * If the window still exists, its title must not contain ``victim_token`` AND a complete, untruncated
      ``TabItem``-only UIA scan inside ``hwnd`` (with zero ``rootErrors`` / ``skipped`` and at least one
      remaining ``TabItem``) must contain no ``TabItem`` matching ``victim_token``."""
    want = int(hwnd)
    win = next((w for w in drv.windows(process="notepad", all_=True) if int(w.get("Hwnd") or 0) == want), None)
    if win is None:
        return True, "window-gone"
    title = str(win.get("Title") or "")
    if victim_token in title:
        return False, f"window title still contains {victim_token!r}: {title!r}"
    try:
        res = _uia_query(drv, process="notepad", hwnd=want, control_type="TabItem", limit=_UIA_TAB_LIMIT)
    except TypeError:
        return False, f"filtered TabItem query unsupported for Notepad 0x{want:X}; cannot prove tab {victim_token!r} closed"
    root_errors = res.get("rootErrors")
    if root_errors != 0:
        return False, f"UIA reported rootErrors={root_errors!r} for Notepad 0x{want:X}; scan metadata required"
    skipped = res.get("skipped")
    if skipped != 0:
        return False, f"UIA skipped {skipped!r} controls for Notepad 0x{want:X}; partial UIA cannot prove closure"
    if res.get("truncated") is not False:
        return False, f"TabItem UIA query truncated={res.get('truncated')!r} for Notepad 0x{want:X}"
    tab_items = res.get("items") or []
    if not tab_items:
        return False, f"UIA returned no TabItem controls for Notepad 0x{want:X}; cannot distinguish closed tab from partial UIA"
    if len(tab_items) >= _UIA_TAB_LIMIT:
        return False, f"TabItem UIA query truncated at {len(tab_items)} items for Notepad 0x{want:X}"
    if any(str(it.get("controlType") or "") != "TabItem" for it in tab_items):
        return False, f"filtered TabItem query returned non-TabItem controls for Notepad 0x{want:X}"
    for it in tab_items:
        name = str(it.get("name") or "")
        wtitle = str(it.get("windowTitle") or "")
        if not name.strip():
            return False, f"TabItem has empty name in Notepad 0x{want:X}; cannot verify identity"
        if victim_token in name or victim_token in wtitle:
            return False, f"tab/control {victim_token!r} still present in Notepad 0x{want:X} UIA ({it.get('controlType')!r}: {name or wtitle!r})"
    return True, "tabitems-absent"


def _wait_victim_tab_closed(drv: CalDeskVmDriver, hwnd: Any, victim_token: str, timeout: float) -> tuple[bool, str]:
    deadline = time.monotonic() + timeout
    want = int(hwnd)
    while True:
        closed, reason = _verify_victim_tab_closed(drv, want, victim_token)
        if closed:
            return True, reason
        if time.monotonic() >= deadline:
            return False, reason
        time.sleep(0.3)


def _wait_victim_window_gone(drv: CalDeskVmDriver, hwnd: Any, victim_token: str, timeout: float) -> bool:
    deadline = time.monotonic() + timeout
    while True:
        if _victim_window_or_none(drv, hwnd, victim_token) is None:
            return True
        if time.monotonic() >= deadline:
            return False
        time.sleep(0.3)


def _release_shared_notepad_tab(drv: CalDeskVmDriver, hwnd: int, token: str, info: dict, preexisting: set | None) -> dict:
    """Our tab lives in a Notepad window the user already had open: no pid is ever touched.

    Tab closure (``info["sharedTabClosed"]``) and window placement restoration (``info["placementRestored"]``) are tracked
    separately so a retry in final teardown never re-runs the tab ownership check after the tab is already closed, and
    only retries unfinished work."""
    out: dict[str, Any] = {
        "sharedCleared": bool(info.get("sharedCleared")),
        "sharedTabClosed": bool(info.get("sharedTabClosed")),
        "placementRestored": bool(info.get("placementRestored")),
    }
    saved = info.get("savedPlacement")

    def _restore_shared_placement() -> None:
        """Put the borrowed window back to the placement it had BEFORE this batch opened its tab (show state included).

        ``setplacement`` never activates, so a window the user had minimized is re-minimized without stealing the
        foreground. A window with no pre-batch snapshot (``savedPlacement is None``) did not exist before this batch
        and needs no restoration."""
        if not isinstance(saved, dict) or info.get("placementRestored"):
            return
        cur = next((w for w in drv.windows(process="notepad", all_=True) if int(w.get("Hwnd") or 0) == int(hwnd)), None)
        _check(cur is not None, f"cannot restore shared Notepad 0x{int(hwnd):X}: window no longer exists")
        res = _req(drv, "setplacement", {"hwnd": int(hwnd), "placement": {k: int(saved[k]) for k in _PLACEMENT_KEYS}})
        raw = (res or {}).get("placement")
        observed = _placement_fields(raw) or raw
        _check(
            isinstance(observed, dict) and _placement_matches(saved, observed),
            f"shared Notepad 0x{int(hwnd):X} was not restored to its original placement {saved}: observed {observed}",
        )
        info["placementRestored"] = True
        out["placementRestored"] = True
        out["restoredPlacement"] = observed

    def _read_shared_buffer() -> tuple[str | None, str]:
        """Read the shared tab's buffer only via positive, untruncated read-back.

        Truncated UIA strings (``valueTruncated=True`` or legacy length >= 4095 UTF-16 code units) are never trusted:
        fall through to a full sentinel-guarded clipboard readback (preserving trailing newlines) instead."""
        ed = _notepad_edit(drv, hwnd)
        ui_val = _uia_untruncated_value(ed)
        if ui_val is not None:
            return ui_val, "value"
        if mode == "post":
            return None, ("unreadable-truncated-post" if isinstance((ed or {}).get("value"), str) else "unreadable-post")
        clip_val, clip_how = _notepad_text(drv, hwnd, token)
        if clip_how == "clipboard":
            return clip_val, "clipboard"
        return None, clip_how

    try:
        if not info.get("sharedTabClosed"):
            if _victim_window_or_none(drv, hwnd, token) is None:
                if info.get("sharedCloseAttempted"):
                    tab_closed, tab_reason = _verify_victim_tab_closed(drv, int(hwnd), token)
                    _check(
                        tab_closed,
                        f"shared Notepad tab {token!r} cannot be verified closed ({tab_reason})",
                    )
                    alive_before_close = set(info.get("aliveBeforeClose") or preexisting or [])
                    still = _notepad_pids(drv)
                    lost = sorted(alive_before_close - still)
                    _check(
                        not lost,
                        f"a Notepad process alive before this batch's tab was closed is gone now (pids {lost}; pre-existing {sorted(preexisting or [])})",
                    )
                    info["sharedTabClosed"] = True
                    out["sharedTabClosed"] = True
                    out["alreadyClosed"] = True
                    out["undoVerified"] = bool(info.get("undoVerified"))
                else:
                    _victim_window(drv, hwnd, token, "shared tab release")  # raises ScenarioFailure for unexpected disappearance
            else:
                typed = str(info.get("typedText") or "")
                want_raw = info.get("textBefore")
                want = _normalize_newlines(want_raw) if isinstance(want_raw, str) else want_raw
                _check(
                    not info.get("sharedAmbiguousWrite"),
                    f"shared Notepad tab {token!r}: prior write was ambiguous or failed verification "
                    f"(typed={typed!r}, want={want!r}); leaving tab untouched and open without sending input",
                )
                _victim_window(drv, hwnd, token, "shared tab release")
                _activate(drv, hwnd)
                _victim_foreground(drv, hwnd, token, "shared tab release")
                probe = _req(
                    drv,
                    "key",
                    {
                        "combos": ["ctrl+end"],
                        "hwnd": hwnd,
                        "intervalMs": 40,
                        "requireForegroundHwnd": int(hwnd),
                        "requireTitleContains": token,
                    },
                    retry=False,
                )  # harmless document-end caret move: learns the input mode cleanly while FG-guarded
                _check(
                    not probe.get("refused"),
                    f"shared Notepad tab {token!r}: caret probe refused (reason={probe.get('reason')!r}, fg={probe.get('foreground')!r})",
                )
                mode = str(probe.get("mode") or "")
                cur_text, cur_how = _read_shared_buffer()
                if typed and not info.get("sharedCleared"):
                    need_bs: int | None = None
                    suffix: str | None = None
                    if isinstance(cur_text, str):
                        if isinstance(want, str):
                            if cur_text == want:
                                need_bs = 0
                            elif cur_text == want + typed:
                                suffix = typed
                                need_bs = len(typed)
                        else:
                            if typed not in cur_text:
                                need_bs = 0
                    _check(
                        need_bs is not None,
                        f"shared Notepad tab {token!r}: buffer state cannot be positively reconciled to undo {typed!r} "
                        f"(read={cur_how}, want={want!r}, current={cur_text!r}); refusing to send speculative Backspaces",
                    )
                    if need_bs > 0:
                        assert isinstance(cur_text, str) and isinstance(suffix, str)
                        _check(
                            all(ord(ch) < 0x10000 and ch not in "\r\n" for ch in suffix),
                            f"shared Notepad tab {token!r}: suffix {suffix!r} contains newline or non-BMP char; refusing Backspace undo",
                        )
                        _victim_foreground(drv, hwnd, token, "undoing this batch's keystrokes")
                        info["sharedUndoDispatched"] = True
                        bs_res = _req(
                            drv,
                            "key",
                            {
                                "combos": ["ctrl+end"] + ["backspace"] * need_bs,
                                "hwnd": hwnd,
                                "intervalMs": 0,
                                "atomic": True,
                                "requireSendInput": True,
                                "requireForegroundHwnd": int(hwnd),
                                "requireTitleContains": token,
                                "requireEditorText": cur_text,
                            },
                            retry=False,
                        )
                        _check(
                            not bs_res.get("refused")
                            and str(bs_res.get("mode") or "") == "sendinput"
                            and bs_res.get("atomic") is True
                            and bs_res.get("editorTextVerified") is True,
                            f"agent refused or failed atomic guarded backspace undo on shared Notepad tab {token!r} "
                            f"(reason={bs_res.get('reason')!r}, mode={bs_res.get('mode')!r}, "
                            f"atomic={bs_res.get('atomic')!r}, editorTextVerified={bs_res.get('editorTextVerified')!r})",
                        )
                        time.sleep(0.3)
                        cur_text, cur_how = _read_shared_buffer()
                out["undoVerified"] = False
                _check(
                    isinstance(cur_text, str),
                    f"shared Notepad tab: editor buffer could not be positively read back ({cur_how}); "
                    "the tab is left open and nothing is closed",
                )
                out["textAfterUndo"] = cur_text
                if isinstance(want, str):
                    _check(
                        cur_text == want,
                        f"the shared Notepad tab still holds {cur_text!r} after undoing this batch's keystrokes (expected {want!r}); "
                        "the tab is left open and nothing is closed",
                    )
                else:
                    _check(not typed or typed not in cur_text, f"the shared Notepad tab still holds this batch's text {typed!r}: {cur_text!r}; the tab is left open")
                out["undoVerified"] = True
                info["undoVerified"] = True
                info["sharedCleared"] = True
                out["sharedCleared"] = True
                if (isinstance(want, str) and want != "") or (want is None and "textBefore" in info):
                    # Victim files start empty (""); never close a tab carrying an unexpected nonempty baseline.
                    out["leftOpenNonEmptyBaseline"] = True
                    info["sharedLeftOpenNonEmptyBaseline"] = True
                    return out
                # Ctrl+W only with the token still being the active tab's title, our window in front, sendinput required,
                # agent-side foreground+title+editorText check right before SendInput, and NO transport replay on dropped reply.
                _check(mode == "sendinput", f"shared Notepad tab {token!r} cannot be closed in the agent's {mode or 'unknown'!r} input mode (a posted Ctrl+W types 'w')")
                _victim_foreground(drv, hwnd, token, "closing the shared Notepad tab")
                alive_before = _notepad_pids(drv)
                info["aliveBeforeClose"] = sorted(alive_before)
                info["sharedCloseAttempted"] = True
                close_res = _req(
                    drv,
                    "key",
                    {
                        "combos": ["ctrl+w"],
                        "hwnd": hwnd,
                        "intervalMs": 0,
                        "atomic": True,
                        "requireSendInput": True,
                        "requireForegroundHwnd": int(hwnd),
                        "requireTitleContains": token,
                        "requireEditorText": cur_text,
                    },
                    retry=False,
                )
                _check(
                    not close_res.get("refused")
                    and str(close_res.get("mode") or "") == "sendinput"
                    and close_res.get("atomic") is True
                    and close_res.get("editorTextVerified") is True,
                    f"agent refused Ctrl+W on shared Notepad tab {token!r} "
                    f"(reason={close_res.get('reason')!r}, mode={close_res.get('mode')!r}, "
                    f"atomic={close_res.get('atomic')!r}, editorTextVerified={close_res.get('editorTextVerified')!r})",
                )
                tab_closed, tab_reason = _wait_victim_tab_closed(drv, hwnd, token, 6)
                _check(tab_closed, f"Ctrl+W did not verify closing this batch's tab {token!r}: {tab_reason}")
                still = _notepad_pids(drv)
                lost = sorted(alive_before - still)
                _check(not lost, f"a Notepad process alive before this batch's tab was closed is gone now (pids {lost}; pre-existing {sorted(preexisting or [])})")
                info["sharedTabClosed"] = True
                out["sharedTabClosed"] = True
        else:
            out["alreadyClosed"] = True
    finally:
        cleanup_errs: list[BaseException] = []
        try:
            _restore_shared_placement()
        except BaseException as ex:
            _annotate_note(ex, "shared Notepad placement restore failed")
            cleanup_errs.append(ex)
        _resolve_finally_errors(sys.exc_info()[1], cleanup_errs, "shared Notepad placement restore")
    return out


def _release_notepad(
    drv: CalDeskVmDriver,
    tracked: set,
    info: dict | None,
    preexisting: set | None = None,
    *,
    victim_token: str = "",
) -> dict:
    """Give up everything this batch verifiably owns in Notepad — and nothing else.

    * shared (our tab inside the user's window): see ``_release_shared_notepad_tab``; no pid is killed.
    * owned window: undo the typed text (best effort), kill the pids that are still verified ours, and — when a window
      of this batch outlives that (e.g. the Store activation dropped the argument, so its pid is not provably ours) —
      close exactly that window with WM_CLOSE and verify it is gone.
    * launch timeout (``info is None`` while ``tracked`` holds CIM-matched token PIDs): ``victim_token`` allows
      ``_kill_notepad`` to verify and terminate those leaked PIDs cleanly.
    """
    result: dict[str, Any] = {
        "killedPids": [],
        "closedHwnds": [],
        "sharedCleared": False,
        "sharedTabClosed": False,
        "preexistingUntouched": True,
    }
    hwnd = int((info or {}).get("hwnd") or 0)
    token = str((info or {}).get("victimToken") or victim_token or "")
    typed = str((info or {}).get("typedText") or "")
    keep_off = {int(p) for p in (preexisting or set())}
    if not hwnd and token:
        try:
            procs_now = _notepad_procs(drv, token)
            tracked |= {pid for pid, meta in procs_now.items() if meta["hasToken"] and pid not in keep_off}
        except (Exception, SystemExit):
            pass
        pre_hwnds = {int(h) for h in ((info or {}).get("preexistingHwnds") or ())}
        found_win = _find_victim_window(drv, token, pre_hwnds, keep_off)
        if found_win is None:
            found_win = _find_victim_tab_anywhere(drv, token)
        if found_win is not None:
            hwnd = int(found_win["Hwnd"])
            if info is not None:
                info["hwnd"] = hwnd
                info["shared"] = bool(info.get("shared") or found_win.get("shared"))
                info.setdefault("title", found_win.get("Title"))
                info.setdefault("windowPid", found_win.get("Pid"))
            else:
                info = {
                    "hwnd": hwnd,
                    "victimToken": token,
                    "typedText": typed,
                    "shared": bool(found_win.get("shared")),
                }
    if not hwnd or not token:
        result["killedPids"] = _kill_notepad(drv, tracked, token, preexisting)
        return result
    raw_win = next((w for w in drv.windows(process="notepad", all_=True) if int(w.get("Hwnd") or 0) == hwnd), None)
    if raw_win is None:
        raw_win = next((w for w in drv.windows(process="notepad") if int(w.get("Hwnd") or 0) == hwnd), None)
    if not (info and info.get("shared")) and raw_win is not None:
        win_pid = int(raw_win.get("Pid") or 0)
        raw_title = str(raw_win.get("Title") or "")
        if token not in raw_title or win_pid <= 0 or win_pid in keep_off or _has_foreign_notepad_tabs(drv, hwnd, token):
            if info is not None:
                info["shared"] = True
            else:
                info = {"hwnd": hwnd, "victimToken": token, "typedText": typed, "shared": True}
    win = _victim_window_or_none(drv, hwnd, token)
    if info and info.get("shared"):
        result.update(_release_shared_notepad_tab(drv, hwnd, token, info, preexisting))
        return result
    want_raw = (info or {}).get("textBefore")
    want = _normalize_newlines(want_raw) if isinstance(want_raw, str) else None
    if win is not None and typed:
        # Verify the buffer matches exactly our expected pre-edit + typed text before clearing, so user edits are never erased.
        try:
            cur_text, cur_how = _notepad_text(drv, hwnd, token)
        except (Exception, SystemExit):
            cur_text, cur_how = "", "unreadable"
        expected_typed = (want if isinstance(want, str) else "") + typed
        already_undone = isinstance(want, str) and cur_how in ("value", "clipboard") and cur_text == want
        if not already_undone:
            if cur_how not in ("value", "clipboard") or cur_text != expected_typed:
                raise ScenarioFailure(
                    f"owned Notepad window 0x{hwnd:X} buffer ({cur_how}, {cur_text!r}) does not match expected "
                    f"{expected_typed!r}; refusing to erase user edits"
                )
            _activate(drv, hwnd)
            _victim_foreground(drv, hwnd, token, "undoing this batch's keystrokes")
            if want == "":
                undo_combos: list[str] = ["ctrl+a", "backspace"]
            else:
                _check(
                    all(ord(ch) < 0x10000 and ch not in "\r\n" for ch in typed),
                    f"owned Notepad 0x{hwnd:X}: typed suffix {typed!r} contains newline or non-BMP char; refusing to clear non-empty baseline",
                )
                undo_combos = ["ctrl+end"] + ["backspace"] * len(typed)
            undo_res = _req(
                drv,
                "key",
                {
                    "combos": undo_combos,
                    "hwnd": hwnd,
                    "intervalMs": 0,
                    "atomic": True,
                    "requireSendInput": True,
                    "requireForegroundHwnd": int(hwnd),
                    "requireTitleContains": token,
                    "requireEditorText": cur_text,
                },
                retry=False,
            )
            _check(
                not undo_res.get("refused"),
                f"refused undoing owned Notepad 0x{hwnd:X} keystrokes: reason={undo_res.get('reason')!r}",
            )
            time.sleep(0.2)
    # Victim files are always created empty (""). If a nonempty (or unknown, when info is present) baseline
    # remains in the buffer, we cannot prove those remaining edits are saved — leave Notepad open instead of killing/closing.
    if (isinstance(want, str) and want != "") or (want is None and info is not None and "textBefore" in info):
        result["leftOpenNonEmptyBaseline"] = True
        return result
    expected_clean = ""
    if tracked:
        result["killedPids"] = _kill_notepad(drv, tracked, token, preexisting, expected_editor_text=expected_clean)
    win_before_close = _victim_window_or_none(drv, hwnd, token)
    if win_before_close is not None:
        win_close = _victim_window(drv, hwnd, token, "close")
        close_pid = int(win_close.get("Pid") or 0)
        if close_pid <= 0 or close_pid in keep_off or _has_foreign_notepad_tabs(drv, hwnd, token):
            shared_info = info if isinstance(info, dict) else {"hwnd": hwnd, "victimToken": token, "typedText": ""}
            shared_info["shared"] = True
            result.update(_release_shared_notepad_tab(drv, hwnd, token, shared_info, preexisting))
            return result
        close_args: dict[str, Any] = {"hwnd": hwnd, "requireVictimToken": token, "requireEditorText": expected_clean}
        try:
            cur_before_close, cur_close_how = _notepad_text(drv, hwnd, token)
        except (Exception, SystemExit):
            cur_before_close, cur_close_how = "", "unreadable"
        if cur_close_how not in ("value", "clipboard") or cur_before_close != expected_clean:
            raise ScenarioFailure(
                f"owned Notepad window 0x{hwnd:X} holds unexpected text ({cur_close_how}, {cur_before_close!r} != {expected_clean!r}); refusing WM_CLOSE"
            )
        close_res = _req(drv, "close", close_args, retry=False)
        _check(
            not (isinstance(close_res, dict) and close_res.get("refused")),
            f"agent refused WM_CLOSE on Notepad window 0x{hwnd:X}: reason={(close_res or {}).get('reason')!r}",
        )
        _check(
            _wait_victim_window_gone(drv, hwnd, token, 8),
            f"this batch's Notepad window 0x{hwnd:X} did not close after WM_CLOSE (title {str((_victim_window_or_none(drv, hwnd, token) or {}).get('Title') or '')!r})",
        )
        result["closedHwnds"].append(hwnd)
    return result


def _notepad_edit(drv: CalDeskVmDriver, hwnd: Any = None) -> dict | None:
    """The editor control of the Notepad window ``hwnd`` (falls back to every Notepad window when no hwnd is given)."""
    items = drv.uia(process="notepad", hwnd=hwnd) if hwnd else drv.uia(process="notepad")
    cands = [
        it for it in items
        if it.get("rect") and (it.get("controlType") in ("Edit", "Document") or it.get("className") == "Edit")
    ]
    if not cands:
        cands = [it for it in items if it.get("rect") and it.get("value") is not None]
    if not cands:
        return None
    return max(cands, key=lambda it: it["rect"]["width"] * it["rect"]["height"])


def _save_clipboard(drv: CalDeskVmDriver) -> dict:
    """Save the guest clipboard losslessly via agent snapshot (preserving images/HTML/files), falling back to
    text snapshot only on older/mock drivers that do not support ``action='save'``."""
    resp = _req(drv, "clipboard", {"action": "save"})
    if isinstance(resp, dict) and resp.get("snapshotId"):
        out: dict[str, Any] = {"snapshotId": str(resp["snapshotId"])}
        if resp.get("seq") is not None:
            out["seq"] = int(resp["seq"])
        return out
    return {"text": str((resp or {}).get("text") or "") if isinstance(resp, dict) else ""}


def _restore_clipboard(
    drv: CalDeskVmDriver,
    saved_clip: Any,
    sentinel: str = "",
    *,
    expected_seq: int | None = None,
    expected_text: str | None = None,
    preserve_if_seq: int | None = None,
    op_id: str | None = None,
    expected_owner_pid: int | None = None,
    expected_owner_title: str | None = None,
) -> dict:
    """Restore a saved clipboard snapshot (or previous text when non-empty and not a transient sentinel)."""
    if isinstance(saved_clip, dict) and "snapshotId" in saved_clip:
        args: dict[str, Any] = {"action": "restore", "snapshotId": saved_clip["snapshotId"]}
    else:
        raw_text = str(saved_clip.get("text") or "") if isinstance(saved_clip, dict) else str(saved_clip or "")
        restore_val = raw_text if (raw_text and raw_text != sentinel) else ""
        if (
            expected_seq is not None
            or expected_text is not None
            or preserve_if_seq is not None
            or op_id is not None
            or expected_owner_pid is not None
        ):
            args = {"action": "restore_text", "text": restore_val}
        else:
            args = {"text": restore_val}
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
    res = _req(drv, "clipboard", args)
    if isinstance(res, dict) and res.get("refused"):
        raise ScenarioFailure(
            f"clipboard was concurrently modified before restore (reason={res.get('reason')!r}); preserving concurrent content"
        )
    return res if isinstance(res, dict) else {}


def _notepad_text(drv: CalDeskVmDriver, hwnd: Any, victim_token: str = "") -> tuple[str, str]:
    """``(text, how)``: 'value' via untruncated UIA/Win32 read; otherwise via a sentinel-guarded clipboard copy
    with Notepad in front (``requireSendInput=True`` guarantees Ctrl+A/C are never sent in ``post`` mode as
    plain 'a'/'c'). Preserves trailing newlines and pre-existing clipboard contents on both refusal and completion."""
    value = _uia_untruncated_value(_notepad_edit(drv, hwnd))
    if value is not None:
        return value, "value"
    if victim_token:
        _victim_foreground(drv, hwnd, victim_token, "reading the Notepad text via clipboard")
    # Probe SendInput capability before writing to the clipboard so not-sendinput leaves clipboard untouched.
    probe_args: dict[str, Any] = {
        "combos": ["ctrl+end"],
        "hwnd": hwnd,
        "intervalMs": 0,
        "requireSendInput": True,
    }
    if victim_token:
        probe_args["requireForegroundHwnd"] = int(hwnd)
        probe_args["requireTitleContains"] = victim_token
    probe_res = _req(drv, "key", probe_args, retry=False)
    probe_mode = str(probe_res.get("mode") or "")
    if probe_res.get("refused"):
        if probe_mode != "sendinput" or probe_res.get("reason") == "not-sendinput":
            return "", "unreadable-post"
        raise ScenarioFailure(
            f"_notepad_text refused key dispatch: reason={probe_res.get('reason')!r}, "
            f"mode={probe_mode!r}, foreground={probe_res.get('foreground')!r}"
        )
    if probe_mode != "sendinput":
        return "", "unreadable-post"
    saved_clip = _save_clipboard(drv)
    win_target = (
        _victim_window_or_none(drv, hwnd, victim_token)
        if victim_token
        else next((w for w in drv.windows(process="notepad", all_=True) if int(w.get("Hwnd") or 0) == int(hwnd)), None)
    )
    target_pid = int((win_target or {}).get("Pid") or 0)
    sentinel = f"__caldesk_clip_sentinel_{uuid.uuid4().hex}__"
    op_id = uuid.uuid4().hex
    raw = sentinel
    refused_or_post = False
    clipboard_written = False
    ctrl_c_attempted = False
    tab_left_victim = False
    clip_read_done = False
    sentinel_seq: int | None = None
    exp_seq: int | None = None
    exp_text: str = sentinel
    concurrent_foreign_copy = False
    try:
        write_args: dict[str, Any] = {"text": sentinel, "opId": op_id}
        if saved_clip.get("seq") is not None:
            write_args["expectedSeq"] = int(saved_clip["seq"])
        clipboard_written = True
        write_resp = _req(drv, "clipboard", write_args)
        if isinstance(write_resp, dict) and write_resp.get("refused"):
            clipboard_written = False
            if "snapshotId" in saved_clip:
                try:
                    _req(drv, "clipboard", {"action": "discard", "snapshotId": saved_clip["snapshotId"]})
                except BaseException:
                    pass
            raise ScenarioFailure(
                f"clipboard was concurrently modified before _notepad_text sentinel write (reason={write_resp.get('reason')!r}); preserving newer copy"
            )
        if isinstance(write_resp, dict) and write_resp.get("seq") is not None:
            sentinel_seq = int(write_resp["seq"])
            exp_seq = sentinel_seq
        key_args: dict[str, Any] = {
            "combos": ["ctrl+a", "ctrl+c"],
            "hwnd": hwnd,
            "intervalMs": 0,
            "atomic": True,
            "requireSendInput": True,
            "requireClipboardText": sentinel,
            "captureClipboardAfter": True,
        }
        if sentinel_seq is not None:
            key_args["requireClipboardSeq"] = sentinel_seq
        if victim_token:
            key_args["requireForegroundHwnd"] = int(hwnd)
            key_args["requireTitleContains"] = victim_token
        ctrl_c_attempted = True
        res = _req(drv, "key", key_args, retry=False)
        key_mode = str(res.get("mode") or "") if isinstance(res, dict) else ""
        if isinstance(res, dict) and (res.get("refused") or key_mode != "sendinput"):
            # Explicit agent refusal / non-sendinput guarantees Ctrl+C was never injected.
            ctrl_c_attempted = False
        if isinstance(res, dict) and res.get("refused"):
            if key_mode != "sendinput" or res.get("reason") == "not-sendinput":
                refused_or_post = True
            else:
                reason_l = str(res.get("reason") or "").lower()
                # Only positive clipboard modification reasons discard the snapshot; transient read errors
                # like 'clipboard-unreadable' leave the sentinel untouched so restore can proceed safely.
                if reason_l in ("clipboard-mismatch", "clipboard-concurrent-modification"):
                    concurrent_foreign_copy = True
                raise ScenarioFailure(
                    f"_notepad_text refused key dispatch: reason={res.get('reason')!r}, "
                    f"mode={key_mode!r}, foreground={res.get('foreground')!r}"
                )
        elif key_mode != "sendinput":
            refused_or_post = True
        elif isinstance(res, dict) and res.get("tabOrFocusLeftVictim"):
            tab_left_victim = True
            clip_chk = res.get("clipboard") if isinstance(res.get("clipboard"), dict) else None
            if clip_chk is None:
                try:
                    clip_chk = _req(drv, "clipboard")
                except BaseException:
                    clip_chk = None
            chk_text = str(clip_chk.get("text") or "") if (isinstance(clip_chk, dict) and clip_chk.get("text") is not None) else None
            chk_seq = clip_chk.get("seq") if isinstance(clip_chk, dict) else None
            if (
                isinstance(clip_chk, dict)
                and chk_seq is not None
                and chk_text == sentinel
                and (sentinel_seq is None or int(chk_seq) == sentinel_seq)
            ):
                exp_seq = int(chk_seq)
                exp_text = sentinel
            elif chk_text is not None and (
                chk_text != sentinel or (sentinel_seq is not None and chk_seq is not None and int(chk_seq) != sentinel_seq)
            ):
                concurrent_foreign_copy = True
            raise ScenarioFailure(
                f"_notepad_text detected active tab or foreground switched away from {victim_token!r} during Ctrl+C capture; "
                f"{'preserving concurrent clipboard content' if concurrent_foreign_copy else 'restoring original clipboard if sentinel intact'}"
            )
        else:
            clip_now = res.get("clipboard") if isinstance(res, dict) else None
            if not isinstance(clip_now, dict):
                time.sleep(0.3)
                clip_now = _req(drv, "clipboard")
            raw = str((clip_now or {}).get("text") or "") if isinstance(clip_now, dict) else ""
            seq_now = clip_now.get("seq") if isinstance(clip_now, dict) else None
            owner_pid = clip_now.get("ownerPid") if isinstance(clip_now, dict) else None
            owner_proc = str(clip_now.get("ownerProcess") or "") if isinstance(clip_now, dict) else ""
            if raw == sentinel:
                if sentinel_seq is not None and seq_now is not None and int(seq_now) != sentinel_seq:
                    concurrent_foreign_copy = True
                    raise ScenarioFailure(
                        f"concurrent clipboard update matched sentinel sequence mismatch ({seq_now} != {sentinel_seq}); preserving concurrent content"
                    )
            else:
                owner_ok = (
                    owner_pid is not None
                    and int(owner_pid) > 0
                    and "notepad" in owner_proc.lower()
                    and (target_pid <= 0 or int(owner_pid) == target_pid)
                )
                if not owner_ok:
                    concurrent_foreign_copy = True
                    raise ScenarioFailure(
                        f"_notepad_text detected non-target clipboard update after Ctrl+C "
                        f"(ownerPid={owner_pid}, ownerProcess={owner_proc!r}, targetPid={target_pid}); preserving concurrent clipboard content"
                    )
                if victim_token:
                    fg_hwnd_now = clip_now.get("fgHwnd") if isinstance(clip_now, dict) else None
                    fg_title_now = clip_now.get("fgTitle") if isinstance(clip_now, dict) else None
                    if fg_hwnd_now is None or fg_title_now is None:
                        fg_now = _fg(drv)
                        fg_hwnd_now = fg_now.get("Hwnd") if isinstance(fg_now, dict) else None
                        fg_title_now = fg_now.get("Title") if isinstance(fg_now, dict) else ""
                    if (
                        int(fg_hwnd_now or 0) != int(hwnd)
                        or victim_token not in str(fg_title_now or "")
                        or _victim_window_or_none(drv, hwnd, victim_token) is None
                    ):
                        concurrent_foreign_copy = True
                        raise ScenarioFailure(
                            f"_notepad_text detected active tab / foreground left victim {victim_token!r} before clipboard readback "
                            f"(fgHwnd={fg_hwnd_now}, fgTitle={fg_title_now!r}); preserving concurrent clipboard content"
                        )
                if seq_now is not None:
                    exp_seq = int(seq_now)
                exp_text = raw
            clip_read_done = True
            end_args: dict[str, Any] = {"combos": ["ctrl+end"], "hwnd": hwnd, "intervalMs": 0, "requireSendInput": True}
            if victim_token:
                end_args["requireForegroundHwnd"] = int(hwnd)
                end_args["requireTitleContains"] = victim_token
            _req(drv, "key", end_args, retry=False)
    finally:
        clear_errs: list[BaseException] = []
        if concurrent_foreign_copy:
            if "snapshotId" in saved_clip:
                try:
                    _req(drv, "clipboard", {"action": "discard", "snapshotId": saved_clip["snapshotId"]})
                except BaseException:
                    pass
        elif clipboard_written:
            try:
                # Never enable owner_guard fallback after a tab/focus switch away from the victim: even if the
                # victim tab later regains focus and receives a newer user copy, restore must only proceed on exact
                # sentinel (seq, text) match.
                owner_guard = (
                    target_pid
                    if (ctrl_c_attempted and not clip_read_done and not tab_left_victim and target_pid > 0)
                    else None
                )
                owner_title = victim_token if (owner_guard is not None and victim_token) else None
                if exp_seq is None:
                    _restore_clipboard(
                        drv,
                        saved_clip,
                        sentinel,
                        preserve_if_seq=saved_clip.get("seq"),
                        op_id=op_id,
                        expected_owner_pid=owner_guard,
                        expected_owner_title=owner_title,
                    )
                else:
                    _restore_clipboard(
                        drv,
                        saved_clip,
                        sentinel,
                        expected_seq=exp_seq,
                        expected_text=exp_text,
                        op_id=op_id,
                        expected_owner_pid=owner_guard,
                        expected_owner_title=owner_title,
                    )
            except BaseException as ex:
                clear_errs.append(ex)
        _resolve_finally_errors(sys.exc_info()[1], clear_errs, "clipboard restore")
    if refused_or_post:
        return "", "unreadable-post"
    if raw == sentinel:
        return "", "clipboard-empty"
    return _normalize_newlines(raw), "clipboard"


def _type_into_notepad(
    drv: CalDeskVmDriver,
    text: str,
    hwnd: Any,
    victim_token: str = "",
    *,
    info: dict | None = None,
) -> dict:
    """Type into the foreground Notepad atomically with caret normalization (never replaces a selection) and
    agent-side buffer equality verification when readable; fall back to clipboard paste only when safe.

    Updates ``info["typedText"]`` right before dispatch ONLY for writes that were not explicitly refused by the
    agent, so a refused write (e.g. ``editor-text-mismatch``) never leaves phantom typed characters for teardown."""
    if victim_token:
        _victim_foreground(drv, hwnd, victim_token, "typing into Notepad")
    prev_typed = str((info or {}).get("typedText") or "")
    prev_ambiguous = bool((info or {}).get("sharedAmbiguousWrite"))

    def _sync_shared_status() -> bool:
        if info is None:
            return False
        if info.get("shared"):
            return True
        win_now = _victim_window_or_none(drv, hwnd, victim_token) if victim_token else None
        w_pid = int((win_now or {}).get("Pid") or 0)
        keep_pids = {int(p) for p in (info.get("preexistingPids") or ())}
        if (
            (victim_token and win_now is None)
            or w_pid <= 0
            or w_pid in keep_pids
            or _has_foreign_notepad_tabs(drv, hwnd, victim_token)
        ):
            info["shared"] = True
            return True
        return False

    is_shared = _sync_shared_status()
    before, how = _notepad_text(drv, hwnd, victim_token)
    if how not in ("value", "clipboard", "unreadable-post"):
        raise ScenarioFailure(
            f"_type_into_notepad baseline readback failed ({how}); refusing to assume empty baseline before typing {text!r}"
        )
    if is_shared and how == "unreadable-post":
        raise ScenarioFailure(
            f"_type_into_notepad refuses typing {text!r} into shared tab {victim_token!r} with unreadable baseline ({how})"
        )
    target = before + text
    text_args: dict[str, Any] = {
        "text": text,
        "hwnd": hwnd,
        "preCombos": ["ctrl+end"],
        "collapseSelection": True,
    }
    if victim_token:
        text_args["requireForegroundHwnd"] = int(hwnd)
        text_args["requireTitleContains"] = victim_token
    if how in ("value", "clipboard"):
        text_args["requireEditorText"] = before
    if info is not None:
        # Quarantine unverified writes unconditionally so a window that becomes shared mid-write stays protected.
        info["sharedAmbiguousWrite"] = True
        if not is_shared:
            info["typedText"] = prev_typed + text
    res = _req(drv, "text", text_args, retry=False)
    if res.get("refused"):
        if info is not None:
            sent_n = int(res.get("sentCount") or 0)
            info["sharedAmbiguousWrite"] = prev_ambiguous or (sent_n > 0)
            if not _sync_shared_status():
                info["typedText"] = prev_typed + (text[:sent_n] if sent_n > 0 else "")
        raise ScenarioFailure(
            f"_type_into_notepad refused typing {text!r}: reason={res.get('reason')!r}, fg={res.get('foreground')!r}"
        )
    mode = str(res.get("mode") or "")
    _check(
        res.get("selectionCleared") is True,
        f"_type_into_notepad did not confirm selectionCleared for {text!r} (mode={mode!r}, got {res.get('selectionCleared')!r})",
    )
    if mode == "sendinput":
        _check(
            res.get("atomic") is True,
            f"_type_into_notepad did not confirm atomic SendInput for {text!r} (got {res.get('atomic')!r})",
        )
    if how in ("value", "clipboard"):
        _check(
            res.get("editorTextVerified") is True,
            f"_type_into_notepad did not confirm editorTextVerified for {text!r} (got {res.get('editorTextVerified')!r})",
        )
    time.sleep(0.4)
    if how == "unreadable-post" or (mode == "post" and how != "value"):
        return {"mode": mode, "readVia": how, "before": "", "after": "", "verified": False, "how": "agent-text"}
    after, how_after = _notepad_text(drv, hwnd, victim_token)
    out = {"mode": mode, "readVia": how, "before": before, "after": after, "verified": False}
    if how_after == "unreadable-post":
        return {**out, "how": "agent-text"}
    if how_after not in ("value", "clipboard"):
        raise ScenarioFailure(f"_type_into_notepad readback failed ({how_after}) after typing {text!r}; leaving quarantine active")
    if after == target:
        if info is not None:
            info["sharedAmbiguousWrite"] = prev_ambiguous
            info["typedText"] = prev_typed + text
        return {**out, "how": "agent-text", "verified": True}
    # Zero verified commit so far: clear provisional typedText, but KEEP
    # sharedAmbiguousWrite active across the Esc step until Esc+readback (or fallback) succeeds.
    if info is not None:
        info["typedText"] = prev_typed
    # An IME may be holding a composition: cancel it, then re-check.
    if victim_token:
        _victim_foreground(drv, hwnd, victim_token, "cancelling an IME composition in Notepad")
    esc_args: dict[str, Any] = {"combos": ["esc"], "hwnd": hwnd, "intervalMs": 50}
    if victim_token:
        esc_args["requireForegroundHwnd"] = int(hwnd)
        esc_args["requireTitleContains"] = victim_token
    esc_res = _req(drv, "key", esc_args, retry=False)
    _check(
        not esc_res.get("refused"),
        f"cancelling IME composition refused: reason={esc_res.get('reason')!r}, fg={esc_res.get('foreground')!r}",
    )
    time.sleep(0.2)
    current, how_cur = _notepad_text(drv, hwnd, victim_token)
    if how_cur == "unreadable-post":
        return {**out, "how": "agent-text"}
    if how_cur not in ("value", "clipboard"):
        raise ScenarioFailure(f"_type_into_notepad readback failed after Esc ({how_cur}); leaving quarantine active")
    if current == target:
        if info is not None:
            info["sharedAmbiguousWrite"] = prev_ambiguous
            info["typedText"] = prev_typed + text
        return {**out, "how": "agent-text-after-esc", "verified": True}
    if victim_token:
        _victim_foreground(drv, hwnd, victim_token, "the clipboard paste fallback in Notepad")
    if current != before:
        raise ScenarioFailure(
            f"Notepad buffer diverged while typing {text!r}: baseline={before!r}, current={current!r}; refusing to assume suffix ownership or overwrite buffer"
        )
    guard_extra: dict[str, Any] = {
        "requireSendInput": True,
        "requireEditorText": current,
        "atomic": True,
    }
    if victim_token:
        guard_extra["requireForegroundHwnd"] = int(hwnd)
        guard_extra["requireTitleContains"] = victim_token
    saved_clip = _save_clipboard(drv)
    clipboard_written = False
    written_seq: int | None = None
    op_id = uuid.uuid4().hex
    try:
        write_args: dict[str, Any] = {"text": text, "opId": op_id}
        if saved_clip.get("seq") is not None:
            write_args["expectedSeq"] = int(saved_clip["seq"])
        clipboard_written = True
        write_resp = _req(drv, "clipboard", write_args)
        if isinstance(write_resp, dict) and write_resp.get("refused"):
            clipboard_written = False
            if "snapshotId" in saved_clip:
                try:
                    _req(drv, "clipboard", {"action": "discard", "snapshotId": saved_clip["snapshotId"]})
                except BaseException:
                    pass
            raise ScenarioFailure(
                f"clipboard was concurrently modified before Notepad fallback write (reason={write_resp.get('reason')!r}); preserving newer copy"
            )
        if isinstance(write_resp, dict) and write_resp.get("seq") is not None:
            written_seq = int(write_resp["seq"])
        if info is not None:
            info["sharedAmbiguousWrite"] = True
            if not _sync_shared_status():
                info["typedText"] = prev_typed + text
        paste_guard: dict[str, Any] = {**guard_extra, "requireClipboardText": text}
        if written_seq is not None:
            paste_guard["requireClipboardSeq"] = written_seq
        paste_res = _req(
            drv,
            "key",
            {"combos": ["ctrl+end", "ctrl+v"], "hwnd": hwnd, "intervalMs": 0, **paste_guard},
            retry=False,
        )
        if paste_res.get("refused"):
            if info is not None and not _sync_shared_status():
                info["typedText"] = prev_typed
            raise ScenarioFailure(
                f"Notepad clipboard fallback paste refused: reason={paste_res.get('reason')!r}, mode={paste_res.get('mode')!r}"
            )
        _check(
            str(paste_res.get("mode") or "") == "sendinput"
            and paste_res.get("atomic") is True
            and paste_res.get("editorTextVerified") is True,
            f"Notepad clipboard fallback paste did not confirm atomic sendinput: {paste_res!r}",
        )
        time.sleep(0.4)
    finally:
        paste_clear_errs: list[BaseException] = []
        if clipboard_written:
            try:
                if written_seq is not None:
                    _restore_clipboard(
                        drv,
                        saved_clip,
                        expected_seq=written_seq,
                        expected_text=text,
                        op_id=op_id,
                    )
                else:
                    _restore_clipboard(
                        drv,
                        saved_clip,
                        preserve_if_seq=saved_clip.get("seq"),
                        op_id=op_id,
                    )
            except BaseException as ex:
                paste_clear_errs.append(ex)
        _resolve_finally_errors(sys.exc_info()[1], paste_clear_errs, "clipboard restore")
    after, how_final = _notepad_text(drv, hwnd, victim_token)
    _check(how_final in ("value", "clipboard") and after == target, f"Notepad did not receive {text!r}: how={how_final!r}, value={after!r} (before={before!r})")
    if info is not None:
        info["sharedAmbiguousWrite"] = prev_ambiguous
        info["typedText"] = prev_typed + text
    return {**out, "how": "clipboard-fallback", "after": after, "verified": True}


# ---- Settings dialog ----


def _open_settings(drv: CalDeskVmDriver) -> dict:
    drv.click_tray_menu(SETTINGS_TITLE)
    drv.wait_window_open(SETTINGS_TITLE, timeout=12)
    # The exact-titled top-level dialog window (its HWND is what the foreground verdicts compare against).
    wins = [w for w in drv.windows(exact=True) if (w.get("Title") or "") == SETTINGS_TITLE]
    _check(bool(wins), f"Settings window '{SETTINGS_TITLE}' is not visible")
    return wins[0]


def _settings_texts(drv: CalDeskVmDriver) -> list[str]:
    return [it.get("name") for it in drv.uia(title=SETTINGS_TITLE) if it.get("name")]


def _settings_scroll_rect(drv: CalDeskVmDriver) -> dict | None:
    panes = [s for s in drv.uia(title=SETTINGS_TITLE, control_type="Pane") if s.get("className") == "ScrollViewer" and s.get("rect")]
    return panes[-1]["rect"] if panes else None


def _scroll_settings(drv: CalDeskVmDriver, down: bool) -> bool:
    r = _settings_scroll_rect(drv)
    if not r:
        return False
    _req(drv, "scroll", {"x": r["cx"], "y": r["cy"], "amount": -5 if down else 5, "horizontal": False})
    time.sleep(0.3)
    return True


def _settings_click(drv: CalDeskVmDriver, name: str, control_type: str) -> dict:
    """Click a Settings control by exact name, scrolling the dialog's ScrollViewer until its
    center lies strictly inside the ScrollViewer viewport (never clipped behind the footer)."""
    for attempt in range(10):
        sv = _settings_scroll_rect(drv)
        items = drv.uia(title=SETTINGS_TITLE, name=name, control_type=control_type, exact=True)
        with_rect = [it for it in items if it.get("rect")]
        visible = []
        for it in with_rect:
            r = it["rect"]
            if it.get("isOffscreen"):
                continue
            if sv and not (sv["y"] + 6 <= r["cy"] <= sv["y"] + sv["height"] - 6):
                continue
            visible.append(it)
        if visible:
            clicked = drv.click_uia(name, title=SETTINGS_TITLE, name=name, control_type=control_type, exact=True, timeout=6)
            if control_type != "RadioButton":
                return clicked
            after = drv.uia(title=SETTINGS_TITLE, name=name, control_type=control_type, exact=True)
            if after and _toggle_state(after[0]) is True:
                return clicked
            # Fall through and retry/scroll if a clipped hit didn't toggle the RadioButton.
        down = attempt < 5
        if with_rect and sv:
            cy = with_rect[0]["rect"]["cy"]
            if cy > sv["y"] + sv["height"] - 6 or with_rect[0].get("isOffscreen"):
                down = True
            elif cy < sv["y"] + 6:
                down = False
        if not _scroll_settings(drv, down=down):
            break
        time.sleep(0.2)
    raise ScenarioFailure(f"Settings control '{name}' ({control_type}) not found/toggled; texts={_settings_texts(drv)[:30]}")


def _toggle_state(item: dict | None) -> bool | None:
    value = (item or {}).get("toggleState")
    if value is None:
        return None
    text = str(value).strip().lower()
    if text in ("on", "1", "true"):
        return True
    if text in ("off", "0", "false"):
        return False
    return None


def _set_checkbox(drv: CalDeskVmDriver, name: str, want: bool) -> bool:
    """Ensure a Settings CheckBox is in the wanted state (Settings must be open). Returns the previous state (or False)."""
    items = drv.uia(title=SETTINGS_TITLE, name=name, control_type="CheckBox", exact=True)
    current = _toggle_state(items[0] if items else None)
    if current is None or current != want:
        _settings_click(drv, name, "CheckBox")
        items = drv.uia(title=SETTINGS_TITLE, name=name, control_type="CheckBox", exact=True)
        after = _toggle_state(items[0] if items else None)
        if after is not None and after != want:
            raise ScenarioFailure(f"CheckBox '{name}' did not switch to {want}: toggleState={after!r}")
        return bool(current)
    return bool(current)


def _settings_save(drv: CalDeskVmDriver) -> None:
    try:
        drv.click_uia("保存", title=SETTINGS_TITLE, name="保存", control_type="Button", timeout=8)
        drv.wait_window_gone(SETTINGS_TITLE, timeout=15)
    except ScenarioFailure as exc:
        raise ScenarioFailure(
            f"Settings 保存 did not close the dialog (validation error?): texts={_settings_texts(drv)[:30]}"
        ) from exc
    time.sleep(1.0)


def _close_dialog(drv: CalDeskVmDriver, title: str) -> None:
    wins = drv.windows(title=title)
    if not wins:
        return
    hwnd = wins[0]["Hwnd"]
    try:
        drv.click_uia("关闭", title=title, name="关闭", control_type="Button", exact=True, timeout=4)
        drv.wait_window_gone(title, timeout=6)
    except ScenarioFailure:
        _req(drv, "key", {"combos": ["esc"], "hwnd": hwnd, "intervalMs": 50})
        drv.wait_window_gone(title, timeout=6)


def _set_window_mode(drv: CalDeskVmDriver, mode_label: str) -> None:
    _open_settings(drv)
    _settings_click(drv, mode_label, "RadioButton")
    _settings_save(drv)


# ---- Window geometry / drag helpers ----


def _workspace_drag_point(drv: CalDeskVmDriver, fraction: float) -> tuple[int, int]:
    items = [item for item in drv.uia(title=WEEK_TITLE, exact_title=True, automation_id="WorkspaceDragArea")
             if item.get("rect") and not item.get("isOffscreen")]
    _check(len(items) == 1, f"expected one visible workspace drag area: {items}")
    r = items[0]["rect"]
    _check(r.get("width", 0) >= 8 and r.get("height", 0) >= 8 and 0 < fraction < 1,
           f"invalid workspace drag rectangle or fraction: {r}, {fraction}")
    return int(r["x"] + r["width"] * fraction), int(r["y"] + r["height"] / 2)


def _frame(w: dict) -> tuple[int, int, int, int]:
    left = int(w.get("FrameLeft") or w["Left"])
    top = int(w.get("FrameTop") or w["Top"])
    width = int(w.get("FrameWidth") or w["Width"])
    height = int(w.get("FrameHeight") or w["Height"])
    return left, top, width, height


def _title_strip_point(w: dict) -> tuple[int, int]:
    """Hit-testable lower band of the top TitleStrip (below the ~8px Win32 HTTOP resize margin, inside the 15px TitleStrip)."""
    left, top, width, _ = _frame(w)
    return left + width // 2, top + 11


def _header_band_point(drv: CalDeskVmDriver, w: dict) -> tuple[int, int]:
    """Centre of the widest header text below the TitleStrip (plain TextBlocks do not consume the drag press)."""
    _, top, width, _ = _frame(w)
    texts = [it for it in drv.uia(title=WEEK_TITLE, exact_title=True, control_type="Text") if it.get("rect")]
    band = [it for it in texts if top + 10 <= it["rect"]["y"] <= top + 70 and it["rect"]["width"] >= 30]
    if band:
        r = max(band, key=lambda it: it["rect"]["width"])["rect"]
        return r["cx"], r["cy"]
    left, _, w_width, _ = _frame(w)
    return left + w_width // 2, top + 15 + 16


def _resize_candidates(w: dict) -> list[tuple[str, int, int]]:
    """Screen points that can own a South-East resize, most faithful first:
    1. the invisible native resize border just outside the visible DWM frame (GetWindowRect corner - 4px),
    2. the custom ResizeGrip (14×14, bottom-right of the status row inside the ~15px content padding),
    3. the visible frame corner."""
    left, top, width, height = int(w["Left"]), int(w["Top"]), int(w["Width"]), int(w["Height"])
    fl, ft, fw, fh = _frame(w)
    out: list[tuple[str, int, int]] = []
    if (left + width) - (fl + fw) >= 2 or (top + height) - (ft + fh) >= 2:
        out.append(("nc-resize-border", left + width - 4, top + height - 4))
    out.append(("resize-grip", fl + fw - 21, ft + fh - 21))
    out.append(("frame-corner", fl + fw - 3, ft + fh - 3))
    return out


def _resize_window(drv: CalDeskVmDriver, win: dict, dx: int, dy: int, label: str, read: Any = None) -> dict:
    """Grow the Week window (or any calendar window: ``read`` returns its current rect, default ``_week``) by a native
    resize drag, trying each candidate point until the size follows."""
    tried: list[dict] = []
    after: dict = win
    for name, x, y in _resize_candidates(win):
        mode = _drag(drv, x, y, x + dx, y + dy)["mode"]
        after = read(drv) if read else _week(drv)
        tried.append({"candidate": name, "point": [x, y], "mode": mode, "size": [after["Width"], after["Height"]]})
        if after["Width"] >= win["Width"] + dx // 2 and after["Height"] >= win["Height"] + dy // 2:
            return {"candidate": name, "mode": mode, "from": [win["Width"], win["Height"]], "to": [after["Width"], after["Height"]], "tried": tried}
    raise ScenarioFailure(
        f"{label}: window did not resize from any candidate point (mode={tried[-1]['mode'] if tried else '?'}): "
        f"{win['Width']}x{win['Height']} -> {after['Width']}x{after['Height']}; tried={tried}"
    )


def _drag(drv: CalDeskVmDriver, x0: int, y0: int, x1: int, y1: int) -> dict:
    data = _req(drv, "drag", {"points": [int(x0), int(y0), int(x1), int(y1)], "steps": 16})
    time.sleep(0.7)
    return {"mode": data.get("mode")}


def _assert_moved(before: dict, after: dict, min_dx: int, min_dy: int, label: str) -> dict:
    dx, dy = after["Left"] - before["Left"], after["Top"] - before["Top"]
    _check(abs(dx) >= min_dx and abs(dy) >= min_dy, f"{label}: window did not move (dx={dx}, dy={dy})")
    return {"dx": dx, "dy": dy, "left": after["Left"], "top": after["Top"]}


def _assert_same_rect(before: dict, after: dict, label: str, tol: int = 0, *, size_only: bool = False) -> dict:
    dw, dh = after["Width"] - before["Width"], after["Height"] - before["Height"]
    _check(abs(dw) <= tol and abs(dh) <= tol, f"{label}: size changed {before['Width']}x{before['Height']} -> {after['Width']}x{after['Height']}")
    if not size_only:
        dx, dy = after["Left"] - before["Left"], after["Top"] - before["Top"]
        _check(abs(dx) <= tol and abs(dy) <= tol, f"{label}: position moved (dx={dx}, dy={dy})")
    return {"dw": dw, "dh": dh, "width": after["Width"], "height": after["Height"]}


def _week_header_texts(drv: CalDeskVmDriver, w: dict | None = None) -> list[str]:
    win = w or _week(drv)
    _, top, _, _ = _frame(win)
    out = []
    for it in drv.uia(title=WEEK_TITLE, exact_title=True, control_type="Text"):
        r = it.get("rect")
        if r and top <= r["y"] <= top + 70 and (it.get("name") or "").strip():
            out.append(it["name"].strip())
    return out


def _visible_week_texts(drv: CalDeskVmDriver) -> list[str]:
    """Non-empty, on-screen names of the Week window's UIA elements — the synced event titles are Text elements of the
    day list, so a title that exists only in the server seed proves the data reached the UI."""
    win = _week(drv)
    out: list[str] = []
    for it in drv.uia(title=WEEK_TITLE, exact_title=True, hwnd=int(win["Hwnd"]), limit=500):
        name = (it.get("name") or "").strip()
        if name and not it.get("isOffscreen"):
            out.append(name)
    return out


_WEEK_HEADER_RE = re.compile(r"^(\d{4})年(\d{1,2})月第(\d{1,2})周$")
_WEEK_RANGE_RE = re.compile(r"^(\d{1,2})/(\d{1,2})–(\d{1,2})/(\d{1,2})$")


def _parse_week_header(texts: list[str]) -> dict:
    """``{"year", "month", "week", "range": (m0, d0, m1, d1) | None, "raw": [...]}`` from the Week header texts."""
    parsed: dict[str, Any] = {"year": None, "month": None, "week": None, "range": None, "raw": list(texts)}
    for t in texts:
        m = _WEEK_HEADER_RE.match(t)
        if m:
            parsed.update(year=int(m.group(1)), month=int(m.group(2)), week=int(m.group(3)))
            continue
        r = _WEEK_RANGE_RE.match(t)
        if r:
            parsed["range"] = tuple(int(g) for g in r.groups())
    return parsed


def _week_shows(day: datetime, texts: list[str]) -> bool:
    """True when the Week window's header covers ``day`` (WeekRangeLabel ``M/D–M/D``; the ISO year in the header
    can differ from the calendar year of the range start near New Year, so both are tried)."""
    rng = _parse_week_header(texts).get("range")
    if not rng:
        return False
    m0, d0 = rng[0], rng[1]
    years = []
    for y in (_parse_week_header(texts).get("year"), (_parse_week_header(texts).get("year") or 0) - 1):
        if y and y not in years:
            years.append(y)
    for year in years:
        try:
            start = datetime(year, m0, d0)
        except ValueError:
            continue
        if start <= day <= start + timedelta(days=6):
            return True
    return False


def _week_start(texts: list[str]) -> date | None:
    """Monday of the week the Week header texts describe (``None`` when the header cannot be parsed)."""
    parsed = _parse_week_header(texts)
    rng = parsed.get("range")
    if not rng:
        return None
    for y in (parsed.get("year"), (parsed.get("year") or 0) - 1):
        try:
            return datetime(y, rng[0], rng[1]).date()
        except (TypeError, ValueError):
            continue
    return None


def _week_header_follows(day: datetime, texts: list[str], previous: list[str] | None = None) -> bool:
    """The Week header covers ``day`` — and, when ``day`` lies in a DIFFERENT Monday-based week than the one shown
    before (``previous``), the header text actually changed. Inside one week the header is identical for every day, so
    a same-week day change cannot be proven by the header at all: that is what ``_assert_week_shows_today`` (today-card
    highlight) is for."""
    if not _week_shows(day, texts):
        return False
    if previous is None:
        return True
    start = _week_start(list(previous))
    if start is None or start == _week_monday(day):
        return True  # same week as before: the header cannot change, nothing to compare
    return [t.strip() for t in texts] != [t.strip() for t in previous]


def _week_today_card_sample(drv: CalDeskVmDriver) -> dict:
    """Find the today-highlighted day card in the Week window — from pixels, not from stale UIA text.

    ``WeekWindow.axaml``: the card of today is the only ``Border.daycard.today`` with ``AccentSoftBrush`` as background
    (blue tint: light ``#DBEAFE`` → B−R = 35, dark ``#2A3A55`` → B−R = 43); every other card uses the neutral
    ``DayCardBrush`` / ``WeekendOverlayBrush`` (grey, B−R ≈ 0). A screenshot of the Week window is decoded once; for
    each of the seven day-header texts (``周一 7`` … ``周日 13``) the flat left padding strip of ITS card is sampled
    (``[x−11, x−3] × [y+2, y+h−2]`` — background only, never text, pills or the card border) and scored by B−R of its
    modal colour. Today = the unique card whose score reaches ``TODAY_CARD_MIN_BLUE`` and leads the runner-up by
    ``TODAY_CARD_MIN_LEAD``. Returns ``{"day": int | None, "reason": str, "cards": [...]}`` — ``day`` is ``None``
    (never a guess) when the headers cannot be located/ordered or the highlight is ambiguous."""
    none: dict[str, Any] = {"day": None, "reason": "", "cards": []}
    win = _week(drv)
    left, top = int(win["Left"]), int(win["Top"])
    png = drv.shot("batch3-week-today-card", title=WEEK_TITLE, exact_title=True)
    width, height, pixels = decode_png_rgba(png)
    heads: list[dict] = []
    for it in drv.uia(title=WEEK_TITLE, exact_title=True, control_type="Text"):
        m = _WEEK_DAY_RE.match((it.get("name") or "").strip())
        r = it.get("rect")
        if m and r and r.get("width", 0) > 0 and r.get("height", 0) > 0 and not it.get("isOffscreen"):
            heads.append({"weekday": m.group(1), "day": int(m.group(2)), "rect": r})
    if len(heads) != 7:
        return {**none, "reason": f"expected 7 visible day headers, found {len(heads)}: {[h['weekday'] + ' ' + str(h['day']) for h in heads]}"}
    heads.sort(key=lambda h: (h["rect"]["y"], h["rect"]["x"]))
    order = [h["weekday"] for h in heads]
    if order != _WEEKDAYS:
        return {**none, "reason": f"day headers are not in Monday..Sunday order: {order}"}
    for a, b in zip(heads, heads[1:]):
        if b["day"] != a["day"] + 1 and not (a["day"] >= 28 and 1 <= b["day"] <= 7):
            return {**none, "reason": f"day numbers are not consecutive: {[h['day'] for h in heads]}"}
    rng = _parse_week_header(_week_header_texts(drv)).get("range")
    if rng and (heads[0]["day"] != rng[1] or heads[-1]["day"] != rng[3]):
        return {**none, "reason": f"day headers {[h['day'] for h in heads]} disagree with the week range label {rng}"}
    cards: list[dict] = []
    for h in heads:
        r = h["rect"]
        # UIA rects are physical screen pixels; the shot's (0,0) is the window's (Left,Top) in physical pixels.
        x0, x1 = r["x"] - 11 - left, r["x"] - 3 - left
        y0, y1 = r["y"] + 2 - top, r["y"] + int(r["height"]) - 2 - top
        buckets: dict[tuple[int, int, int], list[tuple[int, int, int]]] = {}
        count = 0
        for py in range(max(0, y0), min(height, y1)):
            for px in range(max(0, x0), min(width, x1)):
                pr, pg, pb = pixels[py * width + px][:3]
                buckets.setdefault((pr // 4, pg // 4, pb // 4), []).append((pr, pg, pb))
                count += 1
        card = {"weekday": h["weekday"], "day": h["day"], "samples": count, "score": None, "rgb": None}
        if count >= 16:
            best = max(buckets.values(), key=len)
            mean = [round(sum(c[i] for c in best) / len(best)) for i in range(3)]
            card.update(rgb=mean, score=mean[2] - mean[0])
        cards.append(card)
    if any(c["score"] is None for c in cards):
        return {"day": None, "reason": "a day card's padding strip is outside the screenshot", "cards": cards}
    ranked = sorted(cards, key=lambda c: c["score"], reverse=True)
    top_score, runner_up = ranked[0]["score"], ranked[1]["score"]
    if top_score < TODAY_CARD_MIN_BLUE:
        return {"day": None, "reason": f"no card carries the blue today tint (best B−R = {top_score})", "cards": cards}
    if top_score - runner_up < TODAY_CARD_MIN_LEAD:
        return {"day": None, "reason": f"today tint is ambiguous (B−R = {[c['score'] for c in ranked]})", "cards": cards}
    return {"day": ranked[0]["day"], "reason": "ok", "cards": cards}


def _assert_week_shows_today(drv: CalDeskVmDriver, expected_date: Any, previous_header: list[str] | None = None,
                             wait_s: float = TODAY_CARD_STRICT_S, label: str = "") -> dict:
    """Hard assertion that the Week window really shows ``expected_date`` as today: the header covers that day AND
    (when the change crossed into another week) the header text moved away from ``previous_header`` AND the blue
    today card is that day's card — so even a same-week day change cannot pass on stale UI."""
    expected = expected_date if isinstance(expected_date, datetime) else datetime(expected_date.year, expected_date.month, expected_date.day)
    where = f" ({label})" if label else ""
    deadline = time.monotonic() + wait_s
    seen: dict = {}
    while True:
        texts = _week_header_texts(drv)
        sample = _week_today_card_sample(drv)
        seen = {
            "header": texts,
            "headerFollows": _week_header_follows(expected, texts, previous_header),
            "todayCardDay": sample.get("day"),
            "cardReason": sample.get("reason"),
            "cardScores": [(c.get("day"), c.get("score")) for c in sample.get("cards") or []],
        }
        if seen["headerFollows"] and sample.get("day") == expected.day:
            return seen
        if time.monotonic() >= deadline:
            break
        time.sleep(0.5)
    raise ScenarioFailure(
        f"the Week window does not show {expected.date().isoformat()} as today{where}: the header must cover that day "
        f"and the today-highlighted card must be its day card; observed {seen}"
    )


def _wait_today_follows(drv: CalDeskVmDriver, day: Any, previous_header: list[str], label: str) -> tuple[float | None, bool, dict]:
    """Wait, **without any input**, for 今天 to follow ``day`` after the guest's date changed.

    Returns ``(seconds until the Week window showed ``day`` as today | None, needed F5, strict evidence)``. The F5 is only
    a recovery so the batch can go on: a direction that needed it reports ``None`` for the automatic update, and the
    caller must not call that direction "automatic"."""
    t0 = time.monotonic()
    auto_s: float | None = None
    while time.monotonic() - t0 < DAY_CHANGE_WAIT_S:
        texts = _week_header_texts(drv)
        if _week_header_follows(day, texts, previous_header) and _week_today_card_sample(drv).get("day") == day.day:
            auto_s = round(time.monotonic() - t0, 1)
            break
        time.sleep(2.0)
    via_f5 = False
    if auto_s is None:
        week = _week(drv)
        _activate(drv, week["Hwnd"])
        _req(drv, "key", {"combos": ["f5"], "hwnd": week["Hwnd"], "intervalMs": 50})
        time.sleep(1.5)
        via_f5 = True
    return auto_s, via_f5, _assert_week_shows_today(drv, day, previous_header=previous_header, wait_s=TODAY_CARD_STRICT_S, label=label)


def _locked_tooltip_hits(drv: CalDeskVmDriver) -> list[str]:
    hits = []
    for it in drv.uia(process="CalDesk", name=LOCKED_HINT):
        if it.get("rect") and not it.get("isOffscreen"):
            hits.append(f"uia:{it.get('controlType')}:{it.get('className')}")
    for w in drv.windows(all_=True):
        if (w.get("Title") or "") == LOCKED_HINT:
            hits.append(f"window:0x{int(w.get('Hwnd') or 0):X}:{w.get('Class')}")
    return sorted(set(hits))


def _wait_locked_tooltip(drv: CalDeskVmDriver, point: tuple[int, int], wait_s: float = 2.5) -> dict:
    """Hover the locked drag band until the lock hint tooltip is visible (Avalonia shows it after its hover delay, so
    the cursor rests; it is only re-positioned once — a continuously moving cursor can keep re-arming the delay).
    Returns ``{"hits": [...], "mode": <agent input mode>}``."""
    x, y = point
    mode = ""
    hits: list[str] = []
    for attempt in range(2):
        mode = str(_req(drv, "move", {"x": x + 3 * attempt, "y": y + 2 * attempt}).get("mode") or "")
        deadline = time.monotonic() + wait_s
        while time.monotonic() < deadline:
            hits = _locked_tooltip_hits(drv)
            if hits:
                return {"hits": hits, "mode": mode}
            time.sleep(0.5)
    return {"hits": hits, "mode": mode}


def _wait_tooltip_gone(drv: CalDeskVmDriver, point: tuple[int, int], wait_s: float = 4.0) -> bool:
    """Park the cursor on a neutral point and wait until no lock-hint tooltip is visible, so that a later hover can be
    attributed to the band under the cursor instead of to the tooltip of the band hovered before."""
    _req(drv, "move", {"x": point[0], "y": point[1]})
    deadline = time.monotonic() + wait_s
    while time.monotonic() < deadline:
        if not _locked_tooltip_hits(drv):
            return True
        time.sleep(0.4)
    return False


# ---- Pixel sampling ----


def _png_size(png: Path) -> tuple[int, int]:
    with png.open("rb") as fh:
        head = fh.read(24)
    _check(head[:8] == b"\x89PNG\r\n\x1a\n", f"{png} is not a PNG")
    return struct.unpack(">II", head[16:24])


def _luma_stats(png: Path, x0: float, y0: float, x1: float, y1: float) -> dict:
    """Luminance distribution of a window-relative region given as fractions of the capture size."""
    width, height = _png_size(png)
    ix0, ix1 = int(x0 * width), max(int(x0 * width) + 1, int(x1 * width))
    iy0, iy1 = int(y0 * height), max(int(y0 * height) + 1, int(y1 * height))
    pixels = sample_region_rgb(png, ix0, iy0, ix1, iy1)
    lum = sorted(0.2126 * r + 0.7152 * g + 0.0722 * b for r, g, b in pixels)
    n = len(lum)
    _check(n > 0, f"empty sample region in {png}")

    def pick(q: float) -> float:
        return round(lum[min(n - 1, int(q * (n - 1)))], 1)

    return {"n": n, "min": round(lum[0], 1), "p10": pick(0.10), "median": pick(0.50), "p90": pick(0.90), "max": round(lum[-1], 1)}


def _region_pixels(png: Path, x0: int, y0: int, x1: int, y1: int) -> list[tuple[int, int, int]]:
    return sample_region_rgb(png, x0, y0, x1, y1)


WEEK_INTERIOR = (0.15, 0.50, 0.85, 0.92)  # day-card area: surface-dominated, away from header/strip
DIALOG_BODY = (0.05, 0.15, 0.95, 0.90)


# ---- Tray ----


def _tray_icons(drv: CalDeskVmDriver) -> list[dict]:
    return [
        it for it in drv.uia(process="explorer", name=WEEK_TITLE, control_type="Button", exact=True)
        if it.get("rect") and not it.get("isOffscreen")
    ]


def _tray_menu_texts(drv: CalDeskVmDriver) -> list[str]:
    items = drv.get_tray_menu_items()
    return [str(i.get("Text") or "").strip() for i in items if not i.get("Separator") and str(i.get("Text") or "").strip()]


def _close_tray_menu(drv: CalDeskVmDriver) -> dict:
    menu_data = _req(drv, "menu", {"process": "CalDesk"})
    menu_win = menu_data.get("menuWindow")
    if not isinstance(menu_win, dict):
        menu_wins = menu_data.get("menuWindows") or []
        menu_win = menu_wins[0] if menu_wins and isinstance(menu_wins[0], dict) else None
    if menu_win is None:
        if int(menu_data.get("count") or 0) > 0:
            raise ScenarioFailure(
                f"tray context menu reported {menu_data.get('count')} item(s) without menuWindow metadata; "
                f"refusing to send Esc blind | {drv.describe_system_prompts()}"
            )
        return {"alreadyClosed": True, "closed": False, "sentEscape": False}
    menu_hwnd = _positive_int(menu_win.get("Hwnd"))
    menu_pid = _positive_int(menu_win.get("Pid"))
    if menu_pid <= 0:
        raise ScenarioFailure(
            f"cannot close tray context menu: menu window lacks valid owner pid "
            f"(menu={_format_window_brief(menu_win)}) | {drv.describe_system_prompts()}"
        )
    fg = (_req(drv, "fg", {}) or {}).get("foreground")
    if not isinstance(fg, dict):
        raise ScenarioFailure(
            f"refusing to send Esc to close tray context menu: foreground window is missing | "
            f"menu={_format_window_brief(menu_win)} | foreground=none | {drv.describe_system_prompts()}"
        )
    fg_hwnd = _positive_int(fg.get("Hwnd"))
    fg_pid = _positive_int(fg.get("Pid"))
    if fg_pid != menu_pid and not (menu_hwnd > 0 and fg_hwnd == menu_hwnd):
        raise ScenarioFailure(
            f"refusing to send Esc to close tray context menu: foreground belongs to another process | "
            f"menu={_format_window_brief(menu_win)} | foreground={_format_window_brief(fg)} | "
            f"{drv.describe_system_prompts()}"
        )
    key_res = _req(
        drv,
        "key",
        {
            "combos": ["escape"],
            "intervalMs": 50,
            "requireMenuPid": menu_pid,
            "requireForegroundPid": menu_pid,
        },
        retry=False,
    )
    if not isinstance(key_res, dict) or key_res.get("refused"):
        reason = key_res.get("reason") if isinstance(key_res, dict) else "malformed-reply"
        warnings = key_res.get("warnings") if isinstance(key_res, dict) else None
        actual_fg = key_res.get("foreground") if isinstance(key_res, dict) else None
        expected = (
            key_res.get("expectedTarget")
            if isinstance(key_res, dict) and key_res.get("expectedTarget") is not None
            else {"menuPid": menu_pid, "foregroundPid": menu_pid}
        )
        actual_hit = key_res.get("actualHit") if isinstance(key_res, dict) else None
        raise ScenarioFailure(
            f"Esc to close tray context menu was refused: reason={reason!r} | "
            f"expected={expected!r} | menu={_format_window_brief(menu_win)} | "
            f"foreground={_format_window_brief(actual_fg)} | actualHit={actual_hit!r} | "
            f"warnings={warnings!r} | {drv.describe_system_prompts()}"
        )
    deadline = time.monotonic() + 4
    while time.monotonic() < deadline:
        poll = _req(drv, "menu", {"process": "CalDesk"})
        poll_win = poll.get("menuWindow")
        poll_wins = poll.get("menuWindows") or []
        if int(poll.get("count") or 0) == 0 and not isinstance(poll_win, dict) and not poll_wins:
            return {
                "alreadyClosed": False,
                "closed": True,
                "sentEscape": True,
                "menuHwnd": menu_hwnd,
                "menuPid": menu_pid,
                "foregroundHwnd": fg_hwnd,
                "foregroundPid": fg_pid,
                "mode": str(key_res.get("mode") or ""),
            }
        time.sleep(0.3)
    raise ScenarioFailure("tray context menu did not close after Esc")


def _verify_tray_quick_add(drv: CalDeskVmDriver, item: str, field: str) -> dict:
    drv.click_tray_menu(item)
    win = drv.wait_exact_window_open(QUICKADD_TITLE, timeout=12)
    matches = drv.uia(title=QUICKADD_TITLE, exact_title=True, hwnd=int(win["Hwnd"]), name=field, exact=True)
    _check(any(it.get("rect") and not it.get("isOffscreen") for it in matches),
           f"{item} opened without visible {field} field")
    _close_dialog(drv, QUICKADD_TITLE)
    return {"opened": True, "hwnd": win.get("Hwnd"), "modeField": field, "closed": True}


def _assert_tray_menu(drv: CalDeskVmDriver) -> list[str]:
    texts = _tray_menu_texts(drv)
    normalized = [t.replace("/", "／").replace(" ", "") for t in texts]
    expected = [t.replace("/", "／").replace(" ", "") for t in TRAY_MENU_ITEMS]
    _check(normalized == expected, f"tray menu mismatch: got {texts}, expected {TRAY_MENU_ITEMS}")
    return texts


def _tray_chevron(drv: CalDeskVmDriver) -> dict | None:
    btns = [
        it
        for it in drv.uia(process="explorer", automation_id="SystemTrayIcon", control_type="Button")
        if it.get("rect") and not it.get("isOffscreen")
    ]
    return min(btns, key=lambda it: it["rect"]["x"]) if btns else None


def _tray_icons_now(drv: CalDeskVmDriver) -> list[dict]:
    """Every CalDesk icon Explorer's tray lists right now; ``[]`` when there is none (never raises, never waits).

    An open overflow flyout is read as is. Only when nothing is on screen is the chevron toggled - and toggled back
    when the opened flyout holds no CalDesk icon - so the desktop is left the way it was found. Unlike
    ``open_tray_overflow_icon`` this answers "is an icon listed NOW", which is what an exit check needs: an icon that
    is still listed after its process is gone is a leftover, not something to wait for."""
    icons = _tray_icons(drv)
    if icons:
        return icons
    chevron = _tray_chevron(drv)
    if not chevron:
        return []
    drv.click_tray_chevron(chevron, what="tray overflow chevron (icon probe open)")
    time.sleep(0.5)
    icons = _tray_icons(drv)
    if icons:
        return icons
    drv.click_tray_chevron(chevron, what="tray overflow chevron (icon probe close)")  # close the flyout this probe opened
    time.sleep(0.3)
    return []


# Guest-side visibility recorder. Start() launches a thread that appends "<ms>:V" / "<ms>:H" whenever IsWindowVisible
# flips for one HWND (sampled every ~1 ms); Stop() joins it and returns the list, ending in "<ms>:end" plus
# ":alive" when the HWND still exists. The agent's eval runs in one long-lived runspace, so the static state survives
# between the Start and Stop calls.
_PS_VIS_TRACE = r"""
if (-not ('WvmVisTrace' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Threading;
using System.Runtime.InteropServices;
public static class WvmVisTrace {
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint p);
    [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint p);
    static Thread t; static StringBuilder sb; static bool run; static long hwnd;
    public static void Start(long h) {
        hwnd = h; sb = new StringBuilder(); run = true;
        t = new Thread(() => {
            timeBeginPeriod(1);
            var sw = System.Diagnostics.Stopwatch.StartNew(); int last = -1;
            while (run) {
                int v = IsWindowVisible(new IntPtr(hwnd)) ? 1 : 0;
                if (v != last) { sb.Append(sw.ElapsedMilliseconds).Append(':').Append(v == 1 ? 'V' : 'H').Append(' '); last = v; }
                Thread.Sleep(1);
            }
            sb.Append(sw.ElapsedMilliseconds).Append(":end:").Append(IsWindow(new IntPtr(hwnd)) ? "alive" : "destroyed");
            timeEndPeriod(1);
        });
        t.IsBackground = true; t.Start();
    }
    public static string Stop() { run = false; t.Join(); return sb.ToString(); }
}
'@
}
"""


def _trace_visibility(drv: CalDeskVmDriver, hwnd: int, action: Any, *, settle: float = 1.5) -> tuple[Any, dict]:
    """Run ``action`` while the guest records every visibility flip of window ``hwnd``.

    A state read before and after an action cannot tell one toggle from three; the recorded flips can. Returns
    ``(action result, {"initial", "final", "changes", "alive", "trace"})`` where ``changes`` counts V<->H flips."""
    drv.desktop_eval(_PS_VIS_TRACE + f"[WvmVisTrace]::Start({int(hwnd)}); 'started'")
    try:
        result = action()
        time.sleep(settle)
    finally:
        raw = drv.desktop_eval("[WvmVisTrace]::Stop()")
    tokens = [t for t in raw.split() if t]
    states = [t.split(":")[1] for t in tokens if not t.endswith(":end") and ":end:" not in t]
    alive = tokens[-1].endswith(":alive") if tokens else False
    return result, {
        "initial": states[0] == "V" if states else None,
        "final": states[-1] == "V" if states else None,
        "changes": sum(1 for a, b in zip(states, states[1:]) if a != b),
        "alive": alive,
        "trace": raw,
    }


# Upper bound for how long after process start SyncRunner.Start() may run; the predicted timer ticks are widened by it.
_SYNC_START_SLACK_S = 15.0

# How long the pre-click timer reading must stay valid beyond its own margin: a tray-menu click is slow (two UIA scans of
# Explorer, the flyout, the menu poll - 8.1 s measured on the VM, more while it is busy), and the reading is taken before
# the click path begins. Covers the click path, the attribution window and its settle time.
_CLICK_PATH_LEAD_S = 35.0
# Tolerance of the guest/host clock comparison (the guest clock arrives through one agent round trip).
_CLOCK_TOLERANCE_S = 2.0


def _sync_interval_minutes(drv: CalDeskVmDriver) -> str:
    """The app's synchronisation interval in minutes, as text; ``CORRUPT`` when the settings file cannot be parsed.

    The interval comes from the app's own settings file. A missing file or property means the app is running on the
    default (AppSettings.SyncIntervalMinutes = 5); a file that exists but cannot be parsed makes the phase unknown."""
    return _last_line(
        drv.desktop_eval(
            "$p = Join-Path $env:APPDATA 'CalDesk\\settings.json'; $v = $null; "
            "if (Test-Path -LiteralPath $p) { try { $v = (Get-Content -LiteralPath $p -Raw | ConvertFrom-Json).SyncIntervalMinutes } catch { $v = 'CORRUPT' } }; "
            "if ($null -eq $v) { $v = 5 }; [string]$v"
        )
    )


def _sync_timer_phase(drv: CalDeskVmDriver, *, margin_s: float = 20.0, lead_s: float = 0.0) -> dict:
    """Where "now" sits between two timer-driven synchronisations (all times from the guest clock).

    ``SyncRunner.Start()`` arms one ``System.Threading.Timer``: first tick 3 s after ``Start()``, then every
    ``SyncIntervalMinutes`` on a fixed period that a manual synchronisation does NOT reset. ``Start()`` itself runs
    some time after the process starts, so tick k falls into ``[process start + 3 s + k*interval, process start +
    (3 + _SYNC_START_SLACK_S) s + k*interval]``. ``safe`` is True when now is at least ``margin_s`` clear of that
    window on both sides AND at least ``lead_s`` more will remain clear before the next window - only then can a
    request burst be attributed to a menu click rather than to the timer. ``known`` is False when the inputs could not
    be read; callers must not treat that as safe."""
    fmt = "%Y-%m-%d %H:%M:%S"
    # One round trip for the whole reading: the reading is taken on the guest clock and the guest clock is what the
    # app's timer runs on, so the two must be read together (two round trips cost up to a second each).
    probe = _last_line(
        drv.desktop_eval(
            "$p = Get-Process CalDesk -ErrorAction SilentlyContinue | Sort-Object StartTime | Select-Object -First 1; "
            "if ($null -eq $p) { 'NO-PROCESS' } else { '{0}|{1}' -f $p.StartTime.ToString('yyyy-MM-dd HH:mm:ss'), (Get-Date).ToString('yyyy-MM-dd HH:mm:ss') }"
        )
    )
    if probe == "NO-PROCESS":
        return {"known": False, "safe": False, "processStart": "", "now": "", "intervalMinutes": "", "reason": "no-cal-desk-process"}
    started, _, now = probe.partition("|")
    interval = _sync_interval_minutes(drv)
    try:
        start_dt = datetime.strptime(started, fmt)
        now_dt = datetime.strptime(now, fmt)
        interval_s = max(1, int(float(interval))) * 60
    except ValueError:
        return {"known": False, "safe": False, "processStart": started, "now": now, "intervalMinutes": interval}
    phase = (now_dt - start_dt - timedelta(seconds=3)).total_seconds() % interval_s
    free_s = interval_s - 3.0 - _SYNC_START_SLACK_S - phase  # conservative: 18 s (a window's length) less than the time until the next window opens
    safe = margin_s <= phase <= interval_s - 3.0 - _SYNC_START_SLACK_S - margin_s - lead_s
    if safe:
        wait = 0.0
    elif phase < margin_s:
        wait = margin_s - phase  # a tick has just gone by: let its synchronisation finish
    else:
        wait = (interval_s - phase) + 3.0 + _SYNC_START_SLACK_S + margin_s  # a tick is imminent: wait until it has gone by
    return {
        "known": True,
        "safe": safe,
        "processStart": started,
        "now": now,
        "intervalMinutes": interval_s // 60,
        "secondsSinceLastTickWindow": round(phase, 1),
        "secondsToNextTickWindow": round(free_s, 1),
        "leadSeconds": lead_s,
        "waitSeconds": round(wait, 1),
    }


def _wait_clear_of_sync_timer(drv: CalDeskVmDriver, *, timeout: float = 90.0, lead_s: float = 0.0) -> dict:
    """Wait until no timer-driven synchronisation can start or be running for the next ~20 s plus ``lead_s`` (see
    ``_sync_timer_phase``). Returns the last phase reading; ``safe`` may still be False when inputs are unreadable."""
    deadline = time.monotonic() + timeout
    while True:
        info = _sync_timer_phase(drv, lead_s=lead_s)
        if not info["known"] or info["safe"] or time.monotonic() >= deadline:
            return info
        time.sleep(min(info["waitSeconds"] + 1.0, max(0.5, deadline - time.monotonic())))


def _sync_status_text(drv: CalDeskVmDriver, what: str) -> str:
    """The calendar window's sync status once it no longer says 同步中 - and it must have been read.

    ``wait_sync_idle`` returns ``""`` when no status text was ever found; that is a missing status line, not an idle
    calendar, so it fails the step instead of being recorded as some default text. Failure texts are returned as read:
    the caller decides which texts it accepts."""
    status = drv.wait_sync_idle(timeout=30)
    _check(
        bool((status or "").strip()),
        f"sync status text was not read {what} (empty reading: the status line is missing, not idle) | "
        f"{drv.describe_system_prompts()}",
    )
    return status


def _calendar_paths(calendars: dict) -> list[str]:
    """The paths the app synchronises for the server's live calendars: each entry's ``href``, cut the way the server
    cuts a request's target (``urlsplit(...).path``, ``caldav_test_server.py`` ``log_request``).

    The server's calendar table is keyed by slug - "work", "home" - and each entry carries its own ``href``. A key is
    no path: read from the keys, every real round was judged a stranger's (2026-12-15, before this reading: a full
    round came out attributable=False with all of its reports left over)."""
    paths = []
    for entry in calendars.values():
        if entry.get("deleted"):
            continue
        paths.append(urlsplit(str(entry["href"])).path or "/")
    return paths


def _sync_round_evidence(srv: Any, seq0: int, click_utc: datetime, *, settle_s: float = 3.0) -> dict:
    """Server-side proof that the 立即同步 click caused exactly one synchronisation round (see ``winvm_synclog``).

    One round costs one successful sync report per calendar the server holds, so that count is the round's size - and
    a run only is a round when it reports every one of these paths exactly once (``expectedPaths`` in the evidence,
    reused by the reminder step's own reading). The verdict is the same for every step that starts a synchronisation
    from the tray menu."""
    live = _calendar_paths(srv.state()["calendars"])
    return wait_sync_round(lambda: srv.state()["requests"], seq0, len(live), click_utc.timestamp(), live, settle_s=settle_s)


def _click_tray_sync_now(drv: CalDeskVmDriver) -> datetime:
    """Click 立即同步 in the tray menu and return when the menu item was activated (host clock, aware UTC).

    The stamp is taken while the native menu is up, right before the item is clicked - NOT when the tool starts opening
    the flyout, which takes seconds. Observed on the Win11 VM (2026-12-09 02:51, full run batch3-022840): the window
    was stamped at the beginning of the click path, the synchronisation reached the server more than 10 s later and the
    attribution excluded the very pass the click had caused."""
    stamp: dict[str, datetime] = {}

    def note() -> None:
        stamp.setdefault("at", datetime.now(timezone.utc))

    drv.click_tray_menu("立即同步", on_menu_open=note)
    if "at" not in stamp:
        raise ScenarioFailure("the tray menu never opened, so 立即同步 was not clicked")
    return stamp["at"]


def _sync_timer_clock(drv: CalDeskVmDriver) -> dict:
    """The timer's time base on the UTC clock: when the running CalDesk process started and its interval.

    ``_sync_timer_phase`` works on the guest's local clock alone; attributing server-stamped requests needs the same
    facts as aware UTC datetimes. ``known`` is False when they could not be read."""
    started = _last_line(
        drv.desktop_eval(
            "(Get-Process CalDesk | Sort-Object StartTime | Select-Object -First 1).StartTime.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')"
        )
    )
    interval = _sync_interval_minutes(drv)
    try:
        start = datetime.strptime(started, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=timezone.utc)
        interval_s = max(1, int(float(interval))) * 60
    except ValueError:
        return {"known": False, "processStartUtc": started, "intervalMinutes": interval}
    return {"known": True, "start": start, "intervalS": interval_s, "processStartUtc": started, "intervalMinutes": interval_s // 60}


def _sync_tick_windows(start_utc: datetime, interval_s: float, lo: datetime, hi: datetime) -> list[tuple[datetime, datetime]]:
    """The timer tick windows (see ``_sync_timer_phase``) that overlap ``[lo, hi]``; all times aware and on one clock."""
    out: list[tuple[datetime, datetime]] = []
    k_lo = max(0, int((lo - start_utc).total_seconds() // interval_s) - 1)
    k_hi = int((hi - start_utc).total_seconds() // interval_s) + 1
    for k in range(k_lo, k_hi + 1):
        w0 = start_utc + timedelta(seconds=3.0 + k * interval_s)
        w1 = w0 + timedelta(seconds=_SYNC_START_SLACK_S)
        if w0 <= hi and w1 >= lo:
            out.append((w0, w1))
    return out


def _guest_clock_offset(drv: CalDeskVmDriver) -> tuple[datetime, float]:
    """``(host time, guest clock minus host clock in seconds)``; the host time brackets the guest reading, so the
    difference is good to half a round trip."""
    before = datetime.now(timezone.utc)
    guest = drv.guest_utc_now()
    after = datetime.now(timezone.utc)
    return after, (guest - (before + (after - before) / 2)).total_seconds()


def _timer_free_evidence(drv: CalDeskVmDriver, lo_utc: datetime, hi_utc: datetime) -> dict:
    """Proof that no timer-driven synchronisation can have produced requests stamped in ``[lo_utc, hi_utc]``.

    The window is given on the host clock (the test server's stamps, the click time); the timer's time base comes from
    the guest clock, so the guest clock is read once and the difference reported. This is the check that counts: the
    pre-click reading only chose the moment. ``known`` is False when the time base could not be read - that is not a
    proof."""
    clock = _sync_timer_clock(drv)
    if not clock["known"]:
        return {**clock, "ticks": []}  # carries known=False; callers must not read the empty list as a proof
    _, offset = _guest_clock_offset(drv)
    shift = timedelta(seconds=offset)
    tol = timedelta(seconds=_CLOCK_TOLERANCE_S)
    ticks = _sync_tick_windows(clock["start"], clock["intervalS"], lo_utc + shift - tol, hi_utc + shift + tol)
    return {
        "known": True,
        "processStartUtc": clock["processStartUtc"],
        "intervalMinutes": clock["intervalMinutes"],
        "guestClockOffsetS": round(offset, 1),
        "ticks": [[a.isoformat(timespec="seconds"), b.isoformat(timespec="seconds")] for a, b in ticks],
    }


# ---- Toast / reminder detection ----


_PS_TOAST_HELPER = """
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
if (-not ('WvmToastScan' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class WvmToastScan {
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string cls, string title);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int val, int size);
    public static long[] UncloakedCoreWindows() {
        var list = new List<long>();
        IntPtr h = IntPtr.Zero;
        while ((h = FindWindowEx(IntPtr.Zero, h, "Windows.UI.Core.CoreWindow", null)) != IntPtr.Zero) {
            if (!IsWindowVisible(h)) continue;
            int cloaked = 0;
            if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) continue;
            list.Add((long)h);
        }
        return list.ToArray();
    }
}
'@
}
"""


def _scan_toast_candidates(drv: CalDeskVmDriver, include_uia: bool = False) -> list[dict]:
    """Enumerate uncloaked Win11 notification CoreWindows (FindWindowEx reaches ZBID_NOTIFICATION
    bands that EnumWindows/UIA RootElement skip) plus normal visible tooltip/toast windows."""
    want_uia = "$true" if include_uia else "$false"
    script = _PS_TOAST_HELPER + f"""
$ErrorActionPreference = 'SilentlyContinue'
$wantUia = {want_uia}
$seen = New-Object 'System.Collections.Generic.HashSet[long]'
$out = @()
$candidates = @()
foreach ($h in [WvmToastScan]::UncloakedCoreWindows()) {{
    if ($seen.Add([long]$h)) {{ $candidates += [WvmNative]::Describe([long]$h) }}
}}
foreach ($w in [WvmNative]::Windows(0, $null, "", $false)) {{
    if ($seen.Add([long]$w.Hwnd)) {{ $candidates += $w }}
}}
foreach ($d in $candidates) {{
    $cls = [string]$d.Class
    $title = [string]$d.Title
    $proc = [string]$d.Process
    $isHost = ($proc -eq 'ShellExperienceHost') -or ($cls -eq 'tooltips_class32') -or ($title -match 'notification|通知')
    if (-not $isHost -or $d.Width -le 10 -or $d.Height -le 10) {{ continue }}
    $texts = @()
    if ($wantUia) {{
        $el = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr][long]$d.Hwnd)
        if ($el) {{
            $all = $el.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
            for ($i = 0; $i -lt [Math]::Min($all.Count, 40); $i++) {{
                $nm = [string]$all[$i].Current.Name
                if ($nm) {{ $texts += $nm }}
            }}
        }}
    }}
    $out += [ordered]@{{ hwnd = $d.Hwnd; process = $proc; class = $cls; title = $title; texts = $texts }}
}}
$json = ConvertTo-Json -InputObject @($out) -Depth 4 -Compress
$b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($json))
Write-Output '===TOAST_B64_START==='
Write-Output $b64
Write-Output '===TOAST_B64_END==='
"""
    lines = drv.desktop_eval(script).splitlines()
    start_idx = next((i for i, ln in enumerate(lines) if ln.strip() == "===TOAST_B64_START==="), None)
    end_idx = next((i for i, ln in enumerate(lines) if start_idx is not None and i > start_idx and ln.strip() == "===TOAST_B64_END==="), None)
    if start_idx is None or end_idx is None:
        return []
    b64_payload = "".join(ln.strip() for ln in lines[start_idx + 1 : end_idx])
    if not b64_payload:
        return []
    return list(json.loads(base64.b64decode(b64_payload).decode("utf-8")))


def _toast_windows(drv: CalDeskVmDriver) -> dict[Any, tuple]:
    """hwnd → ``(title, texts)`` of every uncloaked visible toast-capable window (excluding notification hosts with no
    banner). The UIA texts are included so a baseline entry captures the window's whole observed content."""
    out: dict[Any, tuple] = {}
    for w in _scan_toast_candidates(drv, include_uia=True):
        cls = w.get("class") or ""
        title = w.get("title") or ""
        if cls in TOAST_CLASSES or "通知" in title or "notification" in title.lower():
            out[w.get("hwnd")] = (title, tuple(str(t) for t in (w.get("texts") or []) if t))
    return out


def _toast_hits(drv: CalDeskVmDriver, needle: str, baseline: dict[Any, tuple]) -> list[dict]:
    """Visible uncloaked toasts whose title/UIA text contains ``needle`` — and whose ``(title, texts)`` differs from what
    the same hwnd showed in the ``baseline`` taken before the reminder was scheduled, so a toast banner that was already
    on screen (and still holds an older text) is never counted as this run's reminder."""
    hits = []
    for w in _scan_toast_candidates(drv, include_uia=True):
        hwnd = w.get("hwnd")
        title = w.get("title") or ""
        texts = [str(t) for t in (w.get("texts") or []) if t]
        seen = (title, tuple(texts))
        if (needle in title or any(needle in t for t in texts)) and seen != baseline.get(hwnd):
            hits.append({
                "hwnd": hwnd,
                "process": w.get("process"),
                "class": w.get("class"),
                "title": title,
                "texts": texts[:6],
                "changed": seen != baseline.get(hwnd),
            })
    return hits


class _ToastOccurrences:
    """Counts distinct showings of the reminder toast.

    An event is every transition from confirmed absence to presence of a toast signature ``(hwnd, title, texts)``: the
    first sighting counts, and a signature seen again counts again only after ``ABSENCE_SAMPLES`` consecutive samples
    without it. One scan that misses a toast (it is animating, the scan hiccupped) therefore never turns a single
    showing into two, and two signatures on screen at once are two events. ``samples`` is how often was looked."""

    ABSENCE_SAMPLES = 2

    def __init__(self) -> None:
        self.events: list[dict] = []
        self.samples = 0
        self._absent_for: dict[tuple, int] = {}  # consecutive samples without the signature

    def observe(self, hits: list[dict], now: float) -> int:
        self.samples += 1
        seen_now = {(h.get("hwnd"), h.get("title"), tuple(h.get("texts") or ())) for h in hits}
        new = 0
        for h in hits:
            sig = (h.get("hwnd"), h.get("title"), tuple(h.get("texts") or ()))
            if self._absent_for.get(sig, self.ABSENCE_SAMPLES) >= self.ABSENCE_SAMPLES:
                self.events.append({"at": round(now, 1), **h})
                new += 1
            self._absent_for[sig] = 0
        for sig in self._absent_for:
            if sig not in seen_now:
                self._absent_for[sig] += 1
        return new


# ---- Crash / WER check (same rules as Batch 2) ----


def _check_crashes(drv: CalDeskVmDriver, run_started_utc: datetime, baseline_wer: set) -> dict:
    ev = drv.events_and_wer()  # raises ScenarioFailure when the query itself failed (errors non-empty)
    _check(not ev.get("errors"), f"event log / WER query reported errors: {ev.get('errors')}")
    recent = []
    for item in ev.get("events") or []:
        if "RADAR_PRE_LEAK" in (item.get("message") or ""):
            continue
        try:
            if item.get("time"):
                if datetime.fromisoformat(item["time"]).astimezone(timezone.utc) < run_started_utc:
                    continue
        except ValueError:
            pass
        recent.append(item)
    new_wer = [rep for rep in (ev.get("werReports") or []) if rep.get("path") and rep["path"] not in baseline_wer]
    _check(not recent and not new_wer, f"new application crashes/WER reports: events={recent}, wer={new_wer}")
    return {"newEvents": 0, "newWer": 0, "baselineWer": len(baseline_wer)}


# ---- Performance ----


def _cold_start(
    drv: CalDeskVmDriver,
    exe: str,
    owned_procs: dict[int, dict[str, str]] | None = None,
    stop_fn: Any = None,
    on_pending: Any = None,
    on_launch: Any = None,
) -> dict:
    """One cold start, timed by ONE guest-side stopwatch: the agent's ``launch`` with ``waitVisible`` starts its clock
    before ``Process.Start`` and stops it only when the target calendar window — the Week window, exact title
    ``WEEK_TITLE`` — is visible (``waitTitle``; also matched by exe name once the stub exited). Any other titled window
    of the process (tray, popup, helper) does not stop it. One measurement covering start → calendar visible, with no
    host round-trip in between."""
    if stop_fn is not None:
        _check(stop_fn(), "unexpected external CalDesk process still running before cold start")
    else:
        drv.kill_caldesk()
        _wait_ps_gone(drv, "CalDesk", 15)
    time.sleep(COLD_START_SETTLE_S)
    op_id = uuid.uuid4().hex
    if on_pending is not None:
        on_pending(exe, op_id)
    t0 = time.monotonic()
    data = _req(
        drv,
        "launch",
        {"exe": exe, "opId": op_id, "waitVisible": True, "waitTitle": WEEK_TITLE, "waitTitleExact": True, "timeoutSec": COLD_START_WAIT_S},
        timeout=COLD_START_REQUEST_S,
    )
    if on_launch is not None and isinstance(data, dict) and data.get("pid"):
        on_launch({"pid": int(data["pid"]), "path": exe, "startUtc": str(data.get("processStartUtc") or "")})
    elif owned_procs is not None and data.get("pid") and data.get("processStartUtc"):
        lp = int(data["pid"])
        owned_procs[lp] = {
            "path": exe.lower(),
            "startUtc": str(data["processStartUtc"]),
        }
    host_ms = int((time.monotonic() - t0) * 1000)
    _check(not data.get("timedOut"), f"cold start: CalDesk window did not appear within {COLD_START_WAIT_S}s")
    _check(not data.get("exited"), f"cold start: CalDesk exited before showing a window (pid {data.get('pid')})")
    _check(data.get("waitVisible") is True, f"cold start: the launch response was not produced by the guest-side visible-wait: {data}")
    stopped_on = (data.get("window") or {}) if isinstance(data.get("window"), dict) else {}
    _check(
        data.get("waitTitle") == WEEK_TITLE and stopped_on.get("Title") == WEEK_TITLE,
        f"cold start: the guest stopwatch must stop on the visible Week window titled {WEEK_TITLE!r}, got waitTitle={data.get('waitTitle')!r} window={stopped_on}",
    )
    _check(bool(data.get("processStartUtc")), f"cold start launch missing processStartUtc: {data}")
    agent_ms = data.get("elapsedMs")
    _check(
        isinstance(agent_ms, (int, float)) and not isinstance(agent_ms, bool) and agent_ms >= 0,
        f"cold start: the launch response carries no numeric guest stopwatch value: {data}",
    )
    procs = _ps_list(drv)
    _check(len(procs) == 1, f"cold start: expected exactly 1 CalDesk process, got {len(procs)}")
    _check(
        str(procs[0].get("path") or "").lower() == exe.lower()
        and (not data.get("pid") or int(procs[0].get("id") or 0) == int(data["pid"])),
        f"cold start: observed process {procs[0]} does not match launched exe={exe!r} pid={data.get('pid')}",
    )
    return {"elapsedMs": int(agent_ms), "hostElapsedMs": host_ms, "pid": procs[0].get("id"), "launchPid": data.get("pid")}


def _idle_sample(drv: CalDeskVmDriver) -> dict:
    procs = _ps_list(drv)
    _check(len(procs) == 1, f"idle sampling: expected exactly 1 CalDesk process, got {len(procs)}")
    p = procs[0]
    for key in ("cpuMs", "privateMB", "workingSetMB", "threads", "handles"):
        _check(p.get(key) is not None, f"ps item lacks '{key}' (agent must report performance counters): {p}")
    return {
        "t": round(time.monotonic(), 3),
        "guestTime": p.get("startTime"),
        "workingSetMB": p.get("workingSetMB"),
        "privateMB": p.get("privateMB"),
        "cpuMs": p.get("cpuMs"),
        "threads": p.get("threads"),
        "handles": p.get("handles"),
        "responding": bool(p.get("responding")),
    }


def _slope_per_minute(values: list[float], times: list[float]) -> float:
    """Least-squares slope of ``values`` against ``times`` (seconds), returned per second."""
    xs = [t - times[0] for t in times]
    ys = values
    n = len(xs)
    if n < 2:
        return 0.0
    mx, my = sum(xs) / n, sum(ys) / n
    denom = sum((x - mx) ** 2 for x in xs)
    if denom == 0:
        return 0.0
    return sum((x - mx) * (y - my) for x, y in zip(xs, ys)) / denom


def _idle_metrics(samples: list[dict]) -> dict:
    first, last = samples[0], samples[-1]
    wall_s = last["t"] - first["t"]
    cpu_pct = (last["cpuMs"] - first["cpuMs"]) / 1000.0 / wall_s * 100.0 if wall_s > 0 else 0.0
    interval_cpu = []
    for a, b in zip(samples, samples[1:]):
        dt = b["t"] - a["t"]
        if dt > 0:
            interval_cpu.append(round((b["cpuMs"] - a["cpuMs"]) / 1000.0 / dt * 100.0, 2))
    return {
        "windowSeconds": round(wall_s, 1),
        "cpuPercentAvg": round(cpu_pct, 2),
        "cpuPercentPerInterval": interval_cpu,
        "cpuPercentMaxInterval": max(interval_cpu) if interval_cpu else 0.0,
        "privateMBDelta": round(last["privateMB"] - first["privateMB"], 1),
        "workingSetMBDelta": round(last["workingSetMB"] - first["workingSetMB"], 1),
        "privateSlopeMBPerMin": round(_slope_per_minute([s["privateMB"] for s in samples], [s["t"] for s in samples]) * 60, 3),
        "handlesDelta": last["handles"] - first["handles"],
        "threadsDelta": last["threads"] - first["threads"],
        "allResponding": all(s["responding"] for s in samples),
    }


# =====================================================================================================
# Pre-flight: what is being tested, and is the VM free to be tested
# =====================================================================================================

# Everything a publish of release/CalDesk.exe compiles in (sources, project and build props).
_BUILD_INPUT_SUFFIXES = {".cs", ".axaml", ".xaml", ".csproj", ".props", ".targets", ".json", ".resx", ".ico", ".png"}
_BUILD_INPUT_SKIP_DIRS = {"bin", "obj"}
_BUILD_INPUT_FILES = ("Directory.Build.props", "Directory.Version.props", "global.json", "CalDesk.slnx")


def build_under_test(repo_root: Path | None = None) -> dict:
    """Identify the build this batch is about to judge, and refuse one that predates the sources.

    The report attributes every PASS to the working tree, but ``scenario`` neither builds nor installs: it runs whatever
    ``install`` left at C:\\CalDesk\\CalDesk.exe, and ``install`` pushes release/CalDesk.exe as-is whenever that file
    already exists. An artifact older than the newest source would turn the whole batch into a verdict on code that is
    no longer on disk, with nothing in the report to show for it.
    """
    root = (repo_root or Path(__file__).resolve().parent.parent).resolve()
    artifact = root / "release" / "CalDesk.exe"
    if not artifact.is_file():
        raise ScenarioFailure(
            f"build artifact {artifact.relative_to(root)} is missing: run ./scripts/publish.sh, then python3 tools/winvm.py install"
        )
    inputs: list[Path] = [root / rel for rel in _BUILD_INPUT_FILES if (root / rel).is_file()]
    inputs += [
        p
        for p in (root / "src").rglob("*")
        if p.is_file()
        and p.suffix.lower() in _BUILD_INPUT_SUFFIXES
        and not any(part in _BUILD_INPUT_SKIP_DIRS for part in p.relative_to(root / "src").parts[:-1])
    ]
    newest_path, newest_mtime = "", 0.0
    for p in inputs:
        mtime = p.stat().st_mtime
        if mtime > newest_mtime:
            newest_path, newest_mtime = str(p.relative_to(root)), mtime
    stat = artifact.stat()
    info = {
        "artifact": str(artifact.relative_to(root)),
        "artifactMtime": datetime.fromtimestamp(stat.st_mtime).isoformat(timespec="seconds"),
        "artifactSize": stat.st_size,
        "artifactSha256": hashlib.sha256(artifact.read_bytes()).hexdigest(),
        "newestSource": newest_path,
        "newestSourceMtime": datetime.fromtimestamp(newest_mtime).isoformat(timespec="seconds"),
    }
    if newest_mtime > stat.st_mtime:
        raise ScenarioFailure(
            f"stale build under test: {info['artifact']} was built {info['artifactMtime']}, before the newest source "
            f"{newest_path} ({info['newestSourceMtime']}); the run would judge code that is not on disk - run "
            "./scripts/publish.sh, then python3 tools/winvm.py install"
        )
    return info


def _installed_build(drv: CalDeskVmDriver) -> dict:
    """Size and SHA-256 of the installed CalDesk.exe on the VM (read-only), to compare with the artifact under test."""
    app_info = _req(drv, "app")
    exe = str(app_info.get("exe") or "")
    _check(exe.lower().endswith("\\caldesk.exe"), f"installed CalDesk.exe not found via 'app': {app_info}")
    lines = [ln.strip() for ln in drv.desktop_eval(
        f"$f = Get-Item -LiteralPath {_psq(exe)}; "
        f"'SIZE=' + $f.Length; 'SHA=' + (Get-FileHash -LiteralPath {_psq(exe)} -Algorithm SHA256).Hash.ToLowerInvariant(); "
        "'MT=' + $f.LastWriteTimeUtc.ToString('o')"
    ).splitlines() if ln.strip()]
    values = dict(ln.split("=", 1) for ln in lines if "=" in ln)
    size, sha = values.get("SIZE", ""), values.get("SHA", "")
    if not size.isdigit() or not re.fullmatch(r"[0-9a-f]{64}", sha):
        raise ScenarioFailure(f"could not read size/sha256 of the installed {exe!r}: {lines[:5]}")
    return {"exe": exe, "version": app_info.get("version"), "size": int(size), "sha256": sha, "lastWriteUtc": values.get("MT", "")}


def _check_installed_build(installed: dict, build: dict) -> None:
    """The installed exe must be the artifact under test, by size and SHA-256.

    A version string cannot show it: two builds with different code both say ``0.5.1-6-g26a2a57-dirty``."""
    _check(
        installed["size"] == build["artifactSize"] and installed["sha256"] == build["artifactSha256"],
        f"the CalDesk.exe installed on the VM ({installed}) is not the build under test ({build['artifact']}, "
        f"sha256 {build['artifactSha256'][:12]}…): run python3 tools/winvm.py install",
    )


def _check_desktop_free(drv: CalDeskVmDriver) -> list[dict]:
    """Refuse a desktop that a system prompt owns (see ``CalDeskVmDriver.SYSTEM_DIALOG_CLASS``).

    Seen on 2026-12-08: another session was launching a network app on the same VM, Windows put its firewall question
    in the middle of the desktop, the taskbar tray overflow flyout stopped opening, and the batch died three steps of
    evidence later with "Timed out waiting for UIA element"."""
    prompts = drv.system_prompts()
    if prompts:
        raise ScenarioFailure(
            f"VM desktop is not free: {drv.describe_system_prompts(prompts)} - answer or close that prompt, make "
            "sure no other session is driving this VM, then re-run"
        )
    return prompts


def _check_tray_flyout(drv: CalDeskVmDriver) -> dict:
    """Make sure the taskbar tray overflow flyout opens and closes; returns what had to be repaired.

    Seen on 2026-12-08/09: the flyout window was minimized (see ``CalDeskVmDriver.repair_tray_overflow``), the chevron
    painted nothing while UIA still listed the tray icons with their rectangles, and the batch died in step 2 with
    "Timed out waiting for UIA element: CalDesk tray icon" - or worse, right-clicked the wallpaper. Every tray step
    goes through this flyout, so it is proven before anything is launched; the desktop is left with the flyout closed."""
    repaired = drv.repair_tray_overflow()
    chevron = _tray_chevron(drv)
    if chevron is None:
        return {"repaired": repaired, "chevron": None}  # no overflow at all: every icon is on the taskbar
    cr = chevron["rect"]

    def toggle() -> None:
        drv.click_tray_chevron(chevron, what="tray overflow chevron (preflight)")
        time.sleep(0.6)

    def windows_now() -> list[dict]:
        return [{k: w.get(k) for k in ("Hwnd", "Minimized", "Style")} for w in drv.tray_overflow_windows()]

    if drv.tray_overflow_open():
        toggle()
        if drv.tray_overflow_open():
            raise ScenarioFailure(
                f"the taskbar tray overflow flyout is open and does not close on a click on its chevron "
                f"({windows_now()}) | {drv.describe_system_prompts()}"
            )
    toggle()
    if not drv.tray_overflow_open():
        raise ScenarioFailure(
            "the taskbar tray overflow flyout does not open: a click on the chevron left its window "
            f"{windows_now()}{' (a minimized flyout was just repaired)' if repaired else ''} - every tray step of this "
            "batch would click the desktop instead of the CalDesk icon; restart explorer.exe, then re-run | "
            f"{drv.describe_system_prompts()}"
        )
    toggle()
    if drv.tray_overflow_open():
        raise ScenarioFailure(
            f"the taskbar tray overflow flyout does not close on a second click on its chevron ({windows_now()}) | "
            f"{drv.describe_system_prompts()}"
        )
    return {"repaired": repaired, "chevron": {"x": cr["cx"], "y": cr["cy"]}}


def _close_tray_flyout(drv: CalDeskVmDriver) -> dict:
    """Close the tray overflow flyout a finished run may have left open; returns the teardown entry.

    Called only for a flyout this run had a hand in (the preflight toggles it, the tray steps open it). Nothing is clicked
    while a system prompt owns the desktop - somebody else is working there, and a click "on the chevron" would land on
    their dialog - and a flyout that is still open after the click is a failed cleanup, not a ``closed: false`` note."""
    if not drv.tray_overflow_open():
        return {"label": "CloseTrayOverflow", "open": False}
    prompts = drv.system_prompts()
    _check(
        not prompts,
        f"the tray overflow flyout is open and was left open: a system prompt owns the desktop, so nothing was clicked | "
        f"{drv.describe_system_prompts(prompts)}",
    )
    chevron = _tray_chevron(drv)
    _check(chevron is not None, "the tray overflow flyout is open but Explorer lists no chevron to close it with")
    drv.click_tray_chevron(chevron, what="tray overflow chevron (teardown)")
    time.sleep(0.5)
    still = drv.tray_overflow_open()
    _check(
        not still,
        "the tray overflow flyout is still open after a click on its chevron "
        f"{[{k: w.get(k) for k in ('Hwnd', 'Minimized', 'Style')} for w in drv.tray_overflow_windows()]}",
    )
    return {"label": "CloseTrayOverflow", "closed": True}


@contextmanager
def _agent_maintenance_paused(vm: Any, *, unless_: bool = False):
    """While active, desktop-agent requests neither update nor (re)start the agent.

    Diagnostics of a run that was refused - a stale build, a desktop somebody else is using - are read-only by
    contract: the lock is ours, but the only guest-side effect a request may have (uploading a changed agent script and
    restarting the agent, or starting it when it is not running) is not ours to make. With ``unless_`` true the
    requests are ordinary ones (the run took the desktop over, so the agent is this run's to keep current)."""
    if unless_:
        yield
        return
    vm.read_only = True
    try:
        yield
    finally:
        vm.read_only = False


def _save_caldesk_log_tail(drv: CalDeskVmDriver, artifacts_dir: Path, lines: int = 200) -> dict:
    """Best-effort copy of the last lines of %APPDATA%\\CalDesk\\caldesk.log before teardown wipes the run's app data.

    Without it a failure leaves one screenshot and no word from the app itself."""
    try:
        text = drv.desktop_eval(
            f"$p = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'CalDesk\\caldesk.log'; "
            f"if (Test-Path -LiteralPath $p) {{ Get-Content -LiteralPath $p -Tail {int(lines)} }}"
        )
    except (Exception, SystemExit) as ex:
        return {"error": f"{type(ex).__name__}: {ex}"}
    if not str(text or "").strip():
        return {"lines": 0}
    path = artifacts_dir / "caldesk.log.tail.txt"
    path.write_text(str(text), encoding="utf-8")
    return {"file": path.name, "lines": len(str(text).splitlines())}


def _visible_desktop(drv: CalDeskVmDriver, limit: int = 25) -> list[dict]:
    """Visible, titled top-level windows - what a failure screenshot would show, in text the report can carry."""
    try:
        wins = drv.windows(process=None)
    except (Exception, SystemExit):
        return []
    return [
        {"title": str(w.get("Title") or "")[:80], "class": w.get("Class"), "process": w.get("Process"), "pid": w.get("Pid"),
         "foreground": bool(w.get("Foreground")), "topmost": _flag(w, "Topmost", 0x8)}
        for w in wins[:limit]
    ]


# =====================================================================================================
# The scenario
# =====================================================================================================


def run_batch3(vm, artifacts_dir: Path, need_fn, lan_host: str = "", port: int = 18440) -> int:
    resolved_host = lan_host or infer_lan_host_for_target(vm.target)
    srv = CalDavControl(lan_host=resolved_host, port=port)
    drv = CalDeskVmDriver(vm, artifacts_dir, need_fn)
    artifacts_dir.mkdir(parents=True, exist_ok=True)
    steps: list[StepResult] = []
    backup_info: dict | None = None
    overall_ok = False
    error_message: str | None = None
    restore_err: str | None = None
    pending_fatal: BaseException | None = None
    warn_count = 0
    # Per-run unique names: nothing created by an earlier (possibly aborted) run is ever reused or cleaned up by name.
    run_id = uuid.uuid4().hex[:8]
    reminder_uid = f"{REMINDER_UID}-{run_id}"
    reminder_summary = f"{REMINDER_SUMMARY} {run_id}"
    victim_token = f"{VICTIM_STEM}-{uuid.uuid4().hex[:8]}"  # = the victim file's stem → proof of Notepad ownership
    victim_dir_name = f"{VICTIM_DIR_STEM}-{run_id}"
    space_dir_name = f"{SPACE_DIR_NAME} {run_id}"
    # State the teardown must undo even when a step dies half-way.
    notepad_pids: set = set()  # ONLY Notepad processes verifiably launched by this batch (never the user's pre-existing ones)
    notepad_info: dict | None = None
    preexisting_notepad: set = set()
    preexisting_notepad_state: dict[int, dict] = {}  # hwnd -> placement of every Notepad window the user had open
    theme0: dict | None = None  # the guest's system theme as the preflight found it (key/value existence + value)
    victim_dir: str | None = None
    victim_file: str | None = None
    space_dir: str | None = None
    # Windows of other programs this batch minimized - one record per window (identity + placement; see the protocol
    # note above ``_minimize_desktop_blockers``). Caller-owned and cumulative for the whole batch: a step restores what
    # it can and verifies it, whatever it could not verify stays here for the next step and the final teardown.
    minimized_blockers: list[dict] = []
    orig_tz: str | None = None
    explorer_restarted = False
    explorer_was_ready = False
    run_started_utc: datetime | None = None
    baseline_wer: set = set()
    perf: dict = {}
    owned_caldesk: dict[int, dict[str, str]] = {}
    disqualified_caldesk: set[tuple[int, str]] = set()
    pending_launch: dict[str, Any] | None = None
    teardown_log: list[dict] = []

    def _on_pending_caldesk(path: str, op_id: str = "") -> None:
        nonlocal pending_launch
        _check(not _ps_list(drv), f"unexpected CalDesk process already running before batch launch of {path!r}")
        pending_launch = {"path": (path or "").lower(), "opId": op_id or "", "pid": None} if path else None

    def _track_caldesk(pid_val: Any, path: str = "", start_utc: str = "") -> None:
        nonlocal pending_launch
        if pid_val is not None and not isinstance(pid_val, bool):
            p = int(pid_val)
            clean_path = (path or "").lower()
            clean_start = str(start_utc or "")
            if p > 0 and clean_path and clean_start:
                owned_caldesk[p] = {"path": clean_path, "startUtc": clean_start}
                pending_launch = None
            elif p > 0 and clean_path:
                cur_op = (pending_launch or {}).get("opId") or ""
                pending_launch = {"path": clean_path, "opId": cur_op, "pid": p}

    def _on_caldesk_launch(meta: dict) -> None:
        _track_caldesk(meta.get("pid"), str(meta.get("path") or ""), str(meta.get("startUtc") or ""))

    def _resolve_pending_launch() -> None:
        nonlocal pending_launch
        if pending_launch is None or pending_launch.get("pid") is not None:
            return
        op_id_q = str(pending_launch.get("opId") or "")
        if not op_id_q:
            return
        qres = _req(drv, "launch", {"action": "queryOp", "opId": op_id_q})
        if isinstance(qres, dict) and qres.get("found"):
            qpid = int(qres.get("pid") or 0)
            qpath = str(qres.get("path") or pending_launch.get("path") or "")
            qstart = str(qres.get("processStartUtc") or "")
            if qpid > 0:
                _track_caldesk(qpid, qpath, qstart)
            else:
                pending_launch = None
        else:
            # Launch never started any process on the agent -> never claim independent same-path processes.
            pending_launch = None

    def _stop_owned_caldesk() -> bool:
        """Stop only CalDesk processes started by this batch (requiring complete `(pid, path, startTimeUtc)` from
        `launch` or persisted `launch-ops.json` `queryOp`; never adopting `ps` `startTimeUtc` when launch gave none,
        never dropping verified `owned_caldesk` entries on a single incomplete `ps` row, and disqualifying any
        positive `(path, startTimeUtc)` mismatch permanently across retries)."""
        nonlocal pending_launch
        _resolve_pending_launch()
        procs = _ps_list(drv)
        live_ids = {int(p["id"]) for p in procs if p.get("id")}
        for gone_pid in [k for k in owned_caldesk if k not in live_ids]:
            owned_caldesk.pop(gone_pid, None)
        if pending_launch is not None:
            # Never adopt startTimeUtc from ps after the fact when launch/queryOp returned a blank startTimeUtc:
            # if the launch PID is gone, clear pending_launch; if it is still live without a launch startTimeUtc,
            # keep remaining non-empty so teardown refuses to kill a possibly reused PID or overwrite state.
            p_pid = pending_launch.get("pid")
            if p_pid is not None and int(p_pid) not in live_ids:
                pending_launch = None
        if not procs:
            return True
        # Re-poll briefly if any verified owned_caldesk PID temporarily has blank path or startTimeUtc in ps.
        for poll_i in range(6):
            incomplete_owned = any(
                int(p.get("id") or 0) in owned_caldesk and (not p.get("path") or not p.get("startTimeUtc"))
                for p in procs
            )
            if not incomplete_owned:
                break
            if poll_i < 5:
                time.sleep(0.25)
                procs = _ps_list(drv)
                live_ids = {int(p["id"]) for p in procs if p.get("id")}
                for gone_pid in [k for k in owned_caldesk if k not in live_ids]:
                    owned_caldesk.pop(gone_pid, None)
        mine: list[tuple[int, str, str]] = []
        for p in procs:
            pid = int(p.get("id") or 0)
            if pid <= 0:
                continue
            p_path = str(p.get("path") or "")
            p_start = str(p.get("startTimeUtc") or "")
            if (pid, p_start) in disqualified_caldesk:
                continue
            rec = owned_caldesk.get(pid)
            if rec is not None:
                if not rec.get("path") or not rec.get("startUtc"):
                    owned_caldesk.pop(pid, None)
                    disqualified_caldesk.add((pid, p_start))
                    continue
                if not p_path or not p_start:
                    # Telemetry temporarily incomplete after polling; preserve verified record without disqualifying.
                    continue
                if p_path.lower() != rec["path"] or p_start != rec["startUtc"]:
                    # Positive mismatch: external/replacement process reused this PID -> disqualify permanently.
                    owned_caldesk.pop(pid, None)
                    disqualified_caldesk.add((pid, p_start))
                    continue
                mine.append((pid, rec["path"], rec["startUtc"]))
        if mine:
            mine_pids = [pid for pid, _, _ in mine]
            exp_starts = {str(pid): st for pid, _, st in mine}
            exp_paths = {str(pid): path for pid, path, _ in mine}
            kres = _req(
                drv,
                "kill",
                {"name": "CalDesk", "pids": mine_pids, "expectedStartUtcByPid": exp_starts, "expectedPathsByPid": exp_paths},
                retry=False,
            )
            if isinstance(kres, dict) and (kres.get("refused") or kres.get("skipped")):
                raise ScenarioFailure(
                    f"refused or skipped killing batch-owned CalDesk PIDs {mine_pids}: reason={kres.get('reason')!r}, skipped={kres.get('skipped')!r}"
                )
            mine_map = {pid: (path.lower(), st) for pid, path, st in mine}
            saw_mismatch: dict[int, set[str]] = {}
            deadline = time.monotonic() + 10
            while time.monotonic() < deadline:
                still_mine = False
                for p2 in _ps_list(drv):
                    pid2 = int(p2.get("id") or 0)
                    if pid2 not in mine_map:
                        continue
                    want_p, want_s = mine_map[pid2]
                    cur_p = str(p2.get("path") or "").lower()
                    cur_s = str(p2.get("startTimeUtc") or "")
                    if (not want_p or not cur_p or cur_p == want_p) and (not want_s or not cur_s or cur_s == want_s):
                        if pid2 not in saw_mismatch:
                            still_mine = True
                    else:
                        saw_mismatch.setdefault(pid2, set()).add(cur_s)
                        disqualified_caldesk.add((pid2, cur_s))
                if not still_mine:
                    break
                time.sleep(0.3)
            alive_mine: set[int] = set()
            final_procs = _ps_list(drv)
            for p2 in final_procs:
                pid2 = int(p2.get("id") or 0)
                if pid2 not in mine_map:
                    continue
                want_p, want_s = mine_map[pid2]
                cur_p = str(p2.get("path") or "").lower()
                cur_s = str(p2.get("startTimeUtc") or "")
                if pid2 in saw_mismatch:
                    disqualified_caldesk.add((pid2, cur_s))
                    continue
                if (not want_p or not cur_p or cur_p == want_p) and (not want_s or not cur_s or cur_s == want_s):
                    alive_mine.add(pid2)
                else:
                    # Positive path/start mismatch -> PID was reused; disqualify permanently.
                    disqualified_caldesk.add((pid2, cur_s))
            for pid, _, _ in mine:
                if pid not in alive_mine:
                    owned_caldesk.pop(pid, None)
            return len(final_procs) == 0
        remaining = _ps_list(drv)
        return len(remaining) == 0

    def record(name: str, status: str, detail: str, **evidence) -> None:
        nonlocal warn_count
        clean = _redact(detail, resolved_host)
        steps.append(StepResult(name, status, clean, _scrub(evidence, resolved_host)))
        if status == "WARN":
            warn_count += 1
        mark = "PASS" if status == "PASS" else ("WARN" if status == "WARN" else "FAIL")
        try:
            print(f"  {mark:4s}  {name} — {clean}")
        except OSError:
            pass

    print(f"==> 开始第三批 Win11 实机端到端验收（§12 桌面体验，端口 {port}）")
    build: dict = {}
    failure_context: dict = {}
    lock_stack = ExitStack()
    # What this run is responsible for at teardown. Both stay False when a guard refuses to start: a run that never
    # got past the preflight changed nothing on the VM, so its teardown must change nothing either (no click on a
    # desktop somebody else is using, no "repair", no agent request that is not the lock release).
    lock_acquired = False  # the guest lock is ours: VM requests may be made (and must be released)
    flyout_touched = False  # the tray overflow flyout was toggled: its state may be ours to close
    desktop_taken_over = False  # every guard passed: from here on the VM state is this run's to restore
    try:
        # Local, read-only: nothing below may judge a build that predates the sources (see build_under_test).
        build = build_under_test()
        lock_stack.enter_context(drv.guest_run_lock("batch3"))
        lock_acquired = True
        # ---------------------------------------------------------------- 1. 隔离备份与预检
        # Read-only guard, before ANY destructive action: a CalDesk that is already running belongs to whoever
        # started it (it may hold the user's open editor). This batch never ends a process it did not launch.
        foreign_caldesk = _ps_list(drv, "CalDesk")
        if foreign_caldesk:
            raise ScenarioFailure(
                f"a CalDesk process is already running (pids {[p.get('id') for p in foreign_caldesk]}, "
                f"paths {[p.get('path') for p in foreign_caldesk]}); this batch refuses to run next to a CalDesk "
                "it did not start - close it first, then re-run"
            )
        # The exe on the VM must be byte-for-byte the artifact under test; an older install silently re-tests old code.
        installed = _installed_build(drv)
        _check_installed_build(installed, build)
        # A system prompt (Windows Firewall, ...) owns the desktop: the tray overflow flyout does not open and no
        # foreground verdict means anything while it is up. In practice another session is driving this VM.
        prompts = _check_desktop_free(drv)
        # The tray overflow flyout every tray step clicks through must open and close (a minimized flyout is repaired).
        flyout_touched = True
        tray_flyout = _check_tray_flyout(drv)
        desktop_taken_over = True
        # The guest's system theme is user state too: record exactly how it was before any step flips it.
        theme0 = _theme_value_state(drv)
        drv.verify_cred_roundtrip()
        run_started_utc = drv.guest_utc_now() - timedelta(seconds=2)
        baseline_wer = {r["path"] for r in (drv.events_and_wer().get("werReports") or []) if r.get("path")}
        orig_tz = drv.guest_timezone_id()
        preexisting_notepad = _notepad_pids(drv)  # never touched by this batch
        # ... and how the user left their Notepad windows: the final check compares against this, not against nothing.
        preexisting_notepad_state = _notepad_pre_state(drv, {int(w.get("Hwnd") or 0) for w in drv.windows(process="notepad")})
        explorer_was_ready = _explorer_ready(drv)
        _check(explorer_was_ready, "Explorer shell (explorer.exe + Shell_TrayWnd) is not running before the batch")

        srv.start(log_path=artifacts_dir / "caldav-server.log")
        srv.reset(seed=True, tz_offset_minutes=drv.guest_utc_offset_minutes())
        backup_info = drv.create_verified_backup()
        try:
            drv.clear_live_app_state(backup_info)
        except BaseException as clear_ex:
            low_msg = str(clear_ex).lower()
            if (
                "refusing to clear" in low_msg
                or "caldesk is running" in low_msg
                or "caldesk running" in low_msg
                or "concurrent caldesk launch" in low_msg
            ):
                # clear_live_app_state refused or aborted due to concurrent CalDesk: never kill or overwrite it in teardown.
                backup_info = None
            raise
        app_info = _req(drv, "app")
        exe = str(app_info.get("exe") or "")
        _check(exe.lower().endswith("\\caldesk.exe"), f"installed CalDesk.exe not found via 'app': {app_info}")
        record(
            "隔离环境与预检",
            "PASS",
            f"凭据备份还原自检通过；已备份并清零（hadApp={backup_info.get('hadAppData')}, creds={backup_info.get('credCount')}, "
            f"auto={backup_info.get('hadAutostart')}）；原始时区 {orig_tz}；基线 WER={len(baseline_wer)}",
            hadAppData=backup_info.get("hadAppData"),
            credCount=backup_info.get("credCount"),
            hadAutostart=backup_info.get("hadAutostart"),
            originalTimezone=orig_tz,
            baselineWer=len(baseline_wer),
            runStartedUtc=run_started_utc.isoformat(),
            installedExe=exe,
            appVersion=app_info.get("version"),
            build=build,
            installedSha256=installed["sha256"],
            installedLastWriteUtc=installed["lastWriteUtc"],
            systemPrompts=prompts,
            trayFlyout=tray_flyout,
            preexistingNotepad=sorted(preexisting_notepad),
            preexistingCalDesk=[p.get("id") for p in foreign_caldesk],
        )

        # ---------------------------------------------------------------- 2. 含空格路径启动 + 关于/版本
        try:
            space_script = (
                "$ErrorActionPreference = 'Stop'; "
                "$root = [Environment]::GetFolderPath('LocalApplicationData'); "
                f"$dst = Join-Path $root {_psq(space_dir_name)}; "
                "if (Test-Path -LiteralPath $dst) { throw \"space-path test directory already exists: $dst\" }; "
                "New-Item -ItemType Directory -Path $dst | Out-Null; "
                "@($root, $dst) -join \"`n\""
            )
            space_lines = [ln.strip() for ln in drv.desktop_eval(space_script).splitlines() if ln.strip()]
            _check(len(space_lines) == 2, f"space-path setup returned {len(space_lines)} line(s) instead of 2: {space_lines[:5]}")
            local_app_root, created_space_dir = space_lines
            _check(
                local_app_root.lower().rstrip("\\") != ""
                and created_space_dir.lower() == (local_app_root.rstrip("\\") + "\\" + space_dir_name).lower(),
                f"space directory {created_space_dir!r} is not %LOCALAPPDATA%\\{space_dir_name} (LocalAppData={local_app_root!r})",
            )
            space_dir = created_space_dir
            _check(" " in space_dir and "\\" in space_dir, f"space-containing directory path unexpected: {space_dir!r}")
            space_exe = space_dir + "\\CalDesk.exe"
            copied = _last_line(
                drv.desktop_eval(f"Copy-Item -LiteralPath {_psq(exe)} -Destination {_psq(space_exe)} -Force; Test-Path -LiteralPath {_psq(space_exe)}")
            ).lower()
            _check(copied == "true", f"could not copy {exe!r} to {space_exe!r}")
            product_ver = _last_line(drv.desktop_eval(f"(Get-Item -LiteralPath {_psq(space_exe)}).VersionInfo.ProductVersion"))
            file_ver = _last_line(drv.desktop_eval(f"(Get-Item -LiteralPath {_psq(space_exe)}).VersionInfo.FileVersion"))

            space_op_id = uuid.uuid4().hex
            _on_pending_caldesk(space_exe, space_op_id)
            lresp = _req(drv, "launch", {"exe": space_exe, "opId": space_op_id})
            launch_pid = int(lresp.get("pid") or 0) if isinstance(lresp, dict) and lresp.get("pid") else 0
            launch_start = str(lresp.get("processStartUtc") or "") if isinstance(lresp, dict) else ""
            if launch_pid > 0:
                _track_caldesk(launch_pid, space_exe, launch_start)
            _check(launch_pid > 0 and bool(launch_start), f"Step 2 launch missing pid/processStartUtc: {lresp!r}")
            wait_args: dict[str, Any] = {"pid": launch_pid, "process": "CalDesk", "timeoutSec": 40}
            wait = _req(drv, "wait", wait_args)
            _check(not wait.get("timedOut"), "space-path copy: CalDesk window did not appear within 40s")
            wwin = wait.get("window") if isinstance(wait, dict) else None
            if isinstance(wwin, dict) and wwin.get("Pid"):
                _check(
                    int(wwin["Pid"]) == launch_pid,
                    f"space-path wait matched external window pid {wwin['Pid']} instead of launched pid {launch_pid}",
                )
            procs = _ps_list(drv)
            _check(len(procs) == 1, f"space-path copy: expected 1 CalDesk process, got {len(procs)}")
            running_path = str(procs[0].get("path") or "")
            _check(running_path.lower() == space_exe.lower(), f"running exe path {running_path!r} is not the space-path copy {space_exe!r}")
            time.sleep(1.0)
            drv.click_tray_menu("关于")
            drv.wait_window_open(ABOUT_TITLE, timeout=12)
            about_win = drv.windows(title=ABOUT_TITLE)[0]
            about_items = drv.uia(title=ABOUT_TITLE)
            names = [str(it.get("name") or "") for it in about_items]
            versions = [n[len("版本 "):].strip() for n in names if n.startswith("版本 ")]
            _check(bool(versions), f"About window shows no '版本 …' text: {names[:20]}")
            shown = versions[0]
            # The full informational version (tag-distance + commit) must equal the build artifact's ProductVersion.
            # Ignoring the part after "+" would let a stale or foreign build pass as the one under test.
            _check(
                shown == str(product_ver),
                f"About version {shown!r} does not exactly match the build's ProductVersion {product_ver!r}",
            )
            numeric = re.match(r"^(\d+\.\d+\.\d+)", shown)
            if numeric and re.match(r"^\d", file_ver):
                # FileVersion is the numeric four-part assembly version: its first three parts must match.
                _check(str(file_ver).startswith(numeric.group(1) + "."), f"FileVersion {file_ver!r} does not start with {numeric.group(1)}")
            joined = " ".join(names)
            _check(re.search(r"[\u4e00-\u9fff]", joined) is not None, f"About window renders no CJK text: {names[:20]}")
            for expected_text in ("使用的组件", "轻量 CalDAV", "Avalonia"):
                _check(expected_text in joined, f"About window is missing text {expected_text!r}")
            about_shot = drv.shot("batch3-space-about", title=ABOUT_TITLE)
            left, top = int(about_win["Left"]), int(about_win["Top"])
            images = [it["rect"] for it in about_items if it.get("controlType") == "Image" and it.get("rect")]
            if images:
                r = images[0]
                region = _region_pixels(about_shot, r["x"] - left, r["y"] - top, r["x"] - left + r["width"], r["y"] - top + r["height"])
                colored = [p for p in region if max(p) - min(p) > 40 or (255 - p[0]) > 60]
                _check(len(colored) >= 40, f"About icon region has only {len(colored)} non-surface pixels")
                icon_evidence = {"rect": r, "nonSurfacePixels": len(colored)}
            else:
                pw, ph = _png_size(about_shot)
                region = _region_pixels(about_shot, 0, 0, pw // 2, ph // 3)
                colored = [p for p in region if max(p) - min(p) > 60]
                _check(len(colored) >= 40, f"About window: no saturated icon pixels found in the top-left quadrant ({len(colored)})")
                icon_evidence = {"fallbackQuadrant": True, "saturatedPixels": len(colored)}
            desc = [it for it in about_items if "轻量 CalDAV" in str(it.get("name") or "") and it.get("rect")]
            glyph_pixels = 0
            if desc:
                r = desc[0]["rect"]
                region = _region_pixels(about_shot, r["x"] - left, r["y"] - top, r["x"] - left + r["width"], r["y"] - top + r["height"])
                glyph_pixels = sum(1 for p in region if (0.2126 * p[0] + 0.7152 * p[1] + 0.0722 * p[2]) < 160)
            _check(glyph_pixels >= 20, f"About description text block has only {glyph_pixels} glyph pixels (CJK not rendered?)")
            _close_dialog(drv, ABOUT_TITLE)
            drv.click_tray_menu("退出")
            exited = _req(drv, "wait", {"process": "CalDesk", "gone": True, "timeoutSec": 15})
            _check(not exited.get("timedOut"), "space-path copy did not exit via tray 退出")
            _wait_ps_gone(drv, "CalDesk", 15)
            record(
                "含空格路径启动与关于/版本",
                "PASS",
                f"从 {space_dir} 启动正常；关于窗口版本 {shown} == ProductVersion {product_ver}；关于窗口文本为中文（UIA 读回）；"
                "字形与图标外观需目检截图；干净退出",
                spaceExe=space_exe,
                runningPath=running_path,
                shownVersion=shown,
                productVersion=product_ver,
                fileVersion=file_ver,
                icon=icon_evidence,
                descriptionGlyphPixels=glyph_pixels,
                needsVisualCheck="关于窗口中文字形与图标外观（截图 batch3-space-about）",
            )
        finally:
            step2_stopped = False
            try:
                if space_dir is not None:
                    space_cleanup_errors: list[BaseException] = []
                    try:
                        step2_stopped = _stop_owned_caldesk()
                        gone = _last_line(drv.desktop_eval(f"Remove-Item -LiteralPath {_psq(space_dir)} -Recurse -Force -ErrorAction SilentlyContinue; Test-Path -LiteralPath {_psq(space_dir)}")).lower()
                        _check(gone == "false", f"temp copy directory still exists: {space_dir!r}")
                        space_dir = None
                    except BaseException as ex:
                        _annotate_note(ex, f"space-dir cleanup failed for {space_dir}")
                        space_cleanup_errors.append(ex)
                    _resolve_finally_errors(sys.exc_info()[1], space_cleanup_errors, "space-dir cleanup")
                else:
                    step2_stopped = True
            finally:
                if step2_stopped and space_dir is None:
                    pending_launch = None

        # ---------------------------------------------------------------- account for sync-dependent checks
        drv.launch_and_wait(on_launch=_on_caldesk_launch, on_pending_launch=_on_pending_caldesk)
        _workspace_drag_point(drv, 0.25)  # Validate the title bar before configuring the test account.
        drv.click_tray_menu(SETTINGS_TITLE)
        drv.wait_window_open(SETTINGS_TITLE, timeout=12)
        drv.paste_into_uia("服务器地址", srv.base_url, title=SETTINGS_TITLE, name="服务器地址", control_type="Edit")
        drv.paste_into_uia("用户名", srv.user, title=SETTINGS_TITLE, name="用户名", control_type="Edit")
        drv.paste_into_uia("密码", srv.password, title=SETTINGS_TITLE, name="密码", control_type="Edit")
        drv.click_uia("测试连接并发现日历", title=SETTINGS_TITLE, name="测试连接并发现日历", control_type="Button")
        deadline = time.monotonic() + 15
        settings_texts: list[str] = []
        while time.monotonic() < deadline:
            settings_texts = _settings_texts(drv)
            if any("发现 3 个日历" in t for t in settings_texts):
                break
            time.sleep(0.3)
        _check(any("发现 3 个日历" in t for t in settings_texts), f"discovery did not report 3 calendars: {settings_texts[:20]}")
        # Everything the app does with the SAVED account happens after this mark; the discovery clicks above are not proof.
        srv_seq_mark = int(srv.state()["latest_req_seq"])
        _settings_save(drv)
        time.sleep(1.0)
        sync_status = drv.wait_sync_idle(timeout=30)

        # Proof 1 - UI: the only "healthy" status is an exact "同步于·HH:mm" with no pending/error/conflict suffix.
        # wait_sync_idle also returns failure texts (and "" on timeout), so its return value alone proves nothing.
        _check(
            re.fullmatch(r"同步于·\d{2}:\d{2}", sync_status or "") is not None,
            f"sync did not finish cleanly after saving the account: status text {sync_status!r}",
        )
        # Proof 2 - server side: the app authenticated with the saved account and pulled EVERY discovered calendar.
        # The test server requires the account credentials for these requests (401 otherwise), so a 207 REPORT per
        # calendar proves the stored credentials work end to end.
        srv_after = srv.state()
        pulled_paths = {
            str(r.get("path")).rstrip("/")
            for r in srv_after["requests"]
            if int(r["seq"]) > srv_seq_mark and str(r.get("method")) == "REPORT" and int(r.get("status") or 0) == 207
        }
        expected_paths = {"/" + str(c["href"]).strip("/") for c in srv_after["calendars"].values() if not c.get("deleted")}
        _check(
            expected_paths <= pulled_paths,
            f"server saw no successful sync for {sorted(expected_paths - pulled_paths)} after saving the account "
            f"(requests after seq {srv_seq_mark}: {[r for r in srv_after['requests'] if int(r['seq']) > srv_seq_mark]})",
        )
        sync_requests = [r for r in srv_after["requests"] if int(r["seq"]) > srv_seq_mark]
        _check(
            not [r for r in sync_requests if int(r.get("status") or 0) in (401, 403, 407)],
            f"server rejected the saved credentials: {[r for r in sync_requests if int(r.get('status') or 0) >= 400]}",
        )
        # Proof 3 - data reached the UI: a title that exists only in the server seed is displayed by the Week window.
        seeded_titles = sorted({ev["summary"] for evs in srv_after["events_by_cal"].values() for ev in evs if ev.get("summary")})
        _check("CalTest AllDay Today" in seeded_titles, f"server seed no longer contains 'CalTest AllDay Today': {seeded_titles}")
        deadline = time.monotonic() + 15
        week_texts: list[str] = []
        while time.monotonic() < deadline:
            week_texts = _visible_week_texts(drv)
            if any("CalTest AllDay Today" in t for t in week_texts):
                break
            time.sleep(0.5)
        _check(
            any("CalTest AllDay Today" in t for t in week_texts),
            f"the synced event 'CalTest AllDay Today' is not shown in the Week window: {week_texts[:40]}",
        )
        record(
            "CalDAV 账户配置",
            "PASS",
            f"已配置 {srv.base_url}：保存后服务器收到 3 个日历的成功同步请求，状态栏「{sync_status}」，"
            "周视图已显示服务器上的测试事件",
            syncStatus=sync_status,
            calendars=len(expected_paths),
            serverRequestsAfterSave=sync_requests,
            seededTitles=seeded_titles,
            weekShowsEvent=True,
        )

        # ---------------------------------------------------------------- 3. 窗口模式 / ToolWindow / 焦点
        week = _week(drv)
        week_brief = _window_brief(week)
        _check(week_brief["toolWindow"], f"Week window lacks WS_EX_TOOLWINDOW (taskbar/Alt+Tab exclusion): {week_brief}")
        _check(not week_brief["appWindow"], f"Week window has WS_EX_APPWINDOW: {week_brief}")
        _check(not week_brief["topmost"] and not week_brief["noActivate"], f"default mode should be 正常窗口: {week_brief}")

        blocker_minimize_report: list[dict] = []
        step3_restore_report: list[dict] = []
        step3_release_report: dict | None = None
        try:
            victim_dir, victim_file = _create_victim_file(drv, victim_dir_name, victim_token)
            notepad_info = {"victimToken": victim_token, "victimFile": victim_file, "typedText": ""}
            pad = _launch_notepad(
                drv, preexisting_notepad, notepad_pids, victim_token, victim_file, info_out=notepad_info
            )
            blocker_minimize_report = _minimize_desktop_blockers(drv, {int(pad["hwnd"])}, minimized_blockers)
            # A borrowed (shared) Notepad window is put back to the placement captured BEFORE this batch opened
            # its tab (``pad["savedPlacement"]`` - show state included), not to whatever the window looked like now.
            _req(drv, "setrect", {"hwnd": pad["hwnd"], "x": 1500, "y": 500, "width": 380, "height": 300})
            _move_window_clear_of_blockers(drv, WEEK_TITLE, {int(pad["hwnd"])}, persist_via_drag=True)
            _victim_window(drv, pad["hwnd"], victim_token, "activating Notepad")
            _activate(drv, pad["hwnd"])
            pad_fg = _assert_foreground(drv, "notepad", "notepad activation")
            _victim_foreground(drv, pad["hwnd"], victim_token, "initial victim verification")
            before_txt, before_how = _notepad_text(drv, pad["hwnd"], victim_token)
            _check(not pad.get("shared") or before_how in ("value", "clipboard"), f"shared Notepad baseline unreadable ({before_how})")
            pad["textBefore"] = before_txt if before_how in ("value", "clipboard") else None
            input_lang = _last_line(drv.desktop_eval("(Get-WinUserLanguageList | ForEach-Object { $_.LanguageTag + ':' + ($_.InputMethodTips -join ',') }) -join ' | '"))
            typed = _type_into_notepad(drv, "abc", pad["hwnd"], victim_token, info=pad)
            pad_fg_typed = _assert_foreground(drv, "notepad", "typing into notepad")
            _victim_foreground(drv, pad["hwnd"], victim_token, "post-typing verification")
            # Batch-owned z-order marker: a visible window of the normal (non-topmost) band that nothing can activate
            # or raise. Every z-order verdict below is read against it, so a verdict can never be satisfied merely
            # because the tool (or the app's own foreground yield) raised the reference window above CalDesk.
            zref = _create_zref(drv)
            zdesk = _zorder(drv)
            rank_normal = {
                "week": _zrank(zdesk, week_brief["hwnd"]),
                "notepad": _zrank(zdesk, pad["hwnd"]),
                "marker": _zrank(zdesk, zref),
            }
            _check(rank_normal["week"] > rank_normal["notepad"], f"正常窗口: CalDesk should sit below the activated Notepad: {rank_normal}")

            # 始终置顶
            _set_window_mode(drv, MODE_TOPMOST)
            top_win = _window_brief(_week(drv))
            _check(top_win["topmost"] and not top_win["noActivate"] and top_win["toolWindow"], f"始终置顶 flags wrong: {top_win}")
            # Raising the reference windows BEFORE this verdict only makes it harder: a topmost CalDesk must still be
            # above both of them.
            _victim_window(drv, pad["hwnd"], victim_token, "re-activating Notepad (topmost)")
            _activate(drv, pad["hwnd"])
            _assert_foreground(drv, "notepad", "notepad re-activation (topmost)")
            _victim_foreground(drv, pad["hwnd"], victim_token, "re-activation verification (topmost)")
            ztop = _zorder(drv)
            rank_top = {
                "week": _zrank(ztop, top_win["hwnd"]),
                "notepad": _zrank(ztop, pad["hwnd"]),
                "marker": _zrank(ztop, zref),
            }
            _check(rank_top["week"] < rank_top["notepad"], f"始终置顶: CalDesk must rank ABOVE Notepad: {rank_top}")
            _check(rank_top["week"] < rank_top["marker"], f"始终置顶: CalDesk must rank ABOVE the z-order marker: {rank_top}")
            drv.desktop_shot("batch3-mode-topmost")

            # 固定到桌面底层（置顶 → 桌面 切换）
            _set_window_mode(drv, MODE_DESKTOP)
            desk_win = _window_brief(_week(drv))
            _check(desk_win["noActivate"] and not desk_win["topmost"], f"固定到桌面底层 flags wrong: {desk_win}")
            _check(desk_win["toolWindow"] and not desk_win["appWindow"], f"ToolWindow lost in desktop mode: {desk_win}")
            # Z-order verdict with NO activation by the tool in between. Applying the mode closed the Settings dialog,
            # which re-activated its owner CalDesk, so a build that only cleared TOPMOST and set NOACTIVATE but skipped
            # HWND_BOTTOM would now sit ABOVE the marker (which nobody can raise) - and possibly above Notepad too.
            # The app's own foreground yield may raise Notepad; it cannot raise the marker.
            fg_after_switch = _fg_brief(_fg(drv))
            zdesk2 = _zorder(drv)
            rank_desk = {
                "week": _zrank(zdesk2, desk_win["hwnd"]),
                "notepad": _zrank(zdesk2, pad["hwnd"]),
                "marker": _zrank(zdesk2, zref),
            }
            _check(
                rank_desk["week"] > rank_desk["marker"],
                f"固定到桌面底层: CalDesk must rank BELOW the z-order marker (HWND_BOTTOM proof, no activation by the tool): {rank_desk}",
            )
            _check(rank_desk["week"] > rank_desk["notepad"], f"固定到桌面底层: CalDesk must rank BELOW Notepad: {rank_desk}")
            _check(
                int(fg_after_switch.get("hwnd") or 0) != int(desk_win["hwnd"]),
                f"固定到桌面底层: CalDesk still holds the foreground right after the mode switch: {fg_after_switch}",
            )
            drv.desktop_shot("batch3-mode-desktop")

            focus_checks: list[dict] = []
            focus_failures: list[str] = []
            # Setup for the operations under test (recorded as such, never as evidence): the user's window is in front.
            _victim_window(drv, pad["hwnd"], victim_token, "re-activating Notepad (desktop)")
            _activate(drv, pad["hwnd"])
            setup_fg = _assert_foreground(drv, "notepad", "notepad re-activation before the desktop-mode focus operations")

            # 不抢焦点：按钮、滚动、月视图、托盘显示/隐藏、桌面模式启动都不得夺走 Notepad 的前台。
            # Every operation gets its OWN verdict from foreground samples taken BEFORE any re-activation; the tool's
            # re-activation of Notepad is a diagnostic that only ever follows a recorded verdict.
            today_click = _click_workspace_control(drv, "WorkspaceToday")
            focus_proof: dict[str, Any] = {
                "inputLanguage": input_lang,
                "typedAbc": typed,
                "notepadActivation": pad_fg,
                "afterTypingAbc": pad_fg_typed,
                "foregroundAfterModeSwitch": fg_after_switch,
                "setupActivation": setup_fg,
                "clickToday": today_click,
                "inputMode": today_click.get("mode"),
                "checks": focus_checks,
            }

            def expect_notepad(label: str, *, initial_fg: Any = _UNSET, settle: float = 0.4, tray: bool = False,
                               trace: dict | None = None) -> dict:
                # 1) The VERDICT comes first and from samples only - nothing is re-activated before it is recorded.
                rep = _foreground_report(drv, label, expected_hwnd=int(pad["hwnd"]), initial_fg=initial_fg, settle=settle)
                if trace is not None:
                    rep["trayTrace"] = trace
                if tray:
                    # A tray command runs after the menu closes, so the immediate sample is evidence only. The verdict:
                    # once things settle the keyboard is BACK with the user's window - no window class is excused, a
                    # hidden menu-owner or the taskbar means the user types into nothing - and it is still there a
                    # second later.
                    time.sleep(1.0)
                    still = _fg_brief(_fg(drv))
                    rep["stillLater"] = still
                    rep["keptStillLater"] = int(still.get("hwnd") or 0) == int(pad["hwnd"])
                    rep["kept"] = bool(rep["keptSettled"]) and bool(rep["keptStillLater"])
                    rep["verdictPolicy"] = "settled + still-later samples == user window; immediate sample is evidence only"
                else:
                    rep["verdictPolicy"] = "every sample (action, immediate, settled) == user window"
                focus_checks.append(rep)
                if not rep["kept"]:
                    focus_failures.append(
                        f"{label}: keyboard went to {rep['samples']} (calendarTookForeground={rep['calendarTookForeground']}, "
                        f"menuOwnerForeground={rep['menuOwnerForeground']}, otherForeground={rep['otherForeground']})"
                    )
                    # 2) Diagnostic ONLY, after the verdict has been recorded: put the victim back in front so the
                    #    remaining operations are still tested from a meaningful starting state.
                    rep["diagnosticReactivation"] = True
                    _victim_window(drv, pad["hwnd"], victim_token, f"{label} -> notepad re-activation")
                    _activate(drv, pad["hwnd"])
                    _assert_foreground(drv, "notepad", f"{label} → notepad re-activation")
                return rep

            def tray_foreground_trace() -> tuple[dict, dict]:
                """Foreground before the overflow flyout is opened and while the native menu is up. Informational: it
                shows which windows the tray interaction takes the keyboard through, so the settled verdict after the
                command can be read against it."""
                trace: dict[str, Any] = {"beforeOverflow": None, "menuOpen": None}

                def before_open() -> None:
                    trace["beforeOverflow"] = _fg_brief(_fg(drv))

                def menu_open() -> None:
                    time.sleep(0.3)
                    trace["menuOpen"] = _fg_brief(_fg(drv))

                return trace, {"on_before_open": before_open, "on_menu_open": menu_open}

            focus_proof["clickToday"] = expect_notepad("click 今天 (desktop mode)", initial_fg=today_click.get("foreground"))
            focus_proof["clickToday"]["mode"] = today_click.get("mode")

            header_before = _workspace_date_text(drv)
            hide_trace, hide_hooks = tray_foreground_trace()
            drv.click_tray_menu("显示／隐藏日历", **hide_hooks)
            vis_hidden = _cal_visible(drv)
            _check(not vis_hidden["week"], f"tray 显示／隐藏日历 did not hide the Week window: {vis_hidden}")
            focus_proof["afterHide"] = expect_notepad("tray hide (desktop mode)", tray=True, trace=hide_trace)
            show_trace, show_hooks = tray_foreground_trace()
            drv.click_tray_menu("显示／隐藏日历", **show_hooks)
            _check(_cal_visible(drv)["week"], "tray 显示／隐藏日历 did not re-show the Week window")
            focus_proof["afterShow"] = expect_notepad("tray show (desktop mode)", tray=True, trace=show_trace)
            for label, control in (("下一期", "WorkspaceNext"), ("回到今天", "WorkspaceToday")):
                click = _click_workspace_control(drv, control)
                focus_proof[f"click{label}"] = expect_notepad(f"click {label} (desktop mode)", initial_fg=click.get("foreground"))
                focus_proof[f"click{label}"]["mode"] = click.get("mode")
            header_after = _workspace_date_text(drv)
            _check(header_after == header_before, f"workspace date should return to today after 今天: {header_before} -> {header_after}")
            scroll_pt = _header_band_point(drv, _week(drv))
            scroll_res = _req(drv, "scroll", {"x": scroll_pt[0], "y": scroll_pt[1] + 200, "amount": -2})
            scroll_mode = str(scroll_res.get("mode") or "")
            focus_proof["afterScroll"] = expect_notepad("scroll Week window (desktop mode)", initial_fg=scroll_res.get("foreground"))
            focus_proof["afterScroll"]["mode"] = scroll_mode
            switch_clicks: list[dict] = []
            expanded = _switch_workspace(drv, compact=False, click=lambda name: switch_clicks.append(_click_button(drv, WEEK_TITLE, name)))
            expanded_brief = _window_brief(expanded)
            _check(not expanded_brief["noActivate"], f"expanded workspace must be activatable: {expanded_brief}")
            focus_proof["expandedForeground"] = _assert_foreground(drv, "CalDesk", "expand workspace in desktop mode")
            _check(int(focus_proof["expandedForeground"]["hwnd"] or 0) == int(expanded["Hwnd"]), "expanded workspace did not own foreground")
            _switch_workspace(drv, compact=True, click=lambda name: switch_clicks.append(_click_button(drv, WEEK_TITLE, name)))
            compact_brief = _window_brief(_week(drv))
            _check(compact_brief["noActivate"] and compact_brief["toolWindow"], f"compact desktop flags not restored: {compact_brief}")
            focus_proof["workspaceSwitchClicks"] = switch_clicks
            focus_proof["afterCompact"] = expect_notepad("collapse workspace (desktop mode)", settle=0.5)

            # 桌面模式下的启动也不得抢前台
            _check(_stop_owned_caldesk(), "unexpected external CalDesk process still running before desktop-mode restart")
            fast_pid = drv.launch_and_wait(on_launch=_on_caldesk_launch, on_pending_launch=_on_pending_caldesk)
            restarted = _window_brief(_week(drv))
            _check(restarted["noActivate"] and not restarted["topmost"] and restarted["toolWindow"], f"Desktop mode not persisted across restart: {restarted}")
            focus_proof["afterDesktopLaunch"] = expect_notepad("CalDesk launch in desktop mode")

            pad_before = str(typed.get("before") or "")
            pad_text, read_via = _notepad_text(drv, pad["hwnd"], victim_token)
            _check(pad_text.startswith(pad_before + "abc") or not typed["verified"], f"Notepad text lost during CalDesk interaction: {pad_text!r}")
            # The second text is sent WITHOUT any activation by the tool (the agent refuses unless the victim Notepad is
            # itself the foreground window), so "the user keeps typing" is proven by where the keyboard is, not by the
            # tool putting it there. If a diagnostic re-activation happened above, the step fails anyway - say so here.
            typed2 = _type_into_notepad(drv, "xyz", pad["hwnd"], victim_token, info=pad)
            typed2["afterDiagnosticReactivation"] = any(c.get("diagnosticReactivation") for c in focus_checks)
            focus_proof["typedXyz"] = typed2
            focus_proof["afterTypingXyz"] = _assert_foreground(drv, "notepad", "typing xyz after CalDesk interaction")
            _victim_foreground(drv, pad["hwnd"], victim_token, "post-xyz verification")
            final_text, read_via2 = _notepad_text(drv, pad["hwnd"], victim_token)
            focus_proof["notepadValue"] = final_text
            focus_proof["readVia"] = [read_via, read_via2]
            verified_typing = bool(typed["verified"] and typed2["verified"])
            _check(final_text == (pad_before + "abcxyz") or not verified_typing, f"Notepad value should be {pad_before + 'abcxyz'!r}, got {final_text!r}")
            drv.desktop_shot("batch3-focus-notepad-kept")

            # 反向证明：显式交互对话框应当取得前台（两次采样都比对话框自身的 HWND，而不是只比进程名）
            dialog_focus: dict[str, Any] = {}
            drv.click_tray_menu(QUICKADD_TITLE)
            quick_win = drv.wait_exact_window_open(QUICKADD_TITLE, timeout=12)
            dialog_focus["quickAdd"] = _assert_dialog_foreground(drv, quick_win, "新建事项 dialog must take foreground")
            _close_dialog(drv, QUICKADD_TITLE)
            settings_win = _open_settings(drv)
            dialog_focus["settings"] = _assert_dialog_foreground(drv, settings_win, "设置 dialog must take foreground")
            _close_dialog(drv, SETTINGS_TITLE)
            # 关闭对话框后桌面模式窗口仍不得留在前台
            expect_notepad("dialogs closed (desktop mode)", settle=1.0)
            _check(
                not focus_failures,
                f"{len(focus_failures)} desktop-mode focus verdict(s) failed: " + " | ".join(focus_failures),
            )
            _destroy_zref(drv, zref)

            focus_verdicts = {
                "total": len(focus_checks),
                "failed": focus_failures,
                "calendarTookForeground": [c["label"] for c in focus_checks if c["calendarTookForeground"]],
                "menuOwnerForeground": [c["label"] for c in focus_checks if c["menuOwnerForeground"]],
                "diagnosticReactivations": [c["label"] for c in focus_checks if c.get("diagnosticReactivation")],
            }
            typing_status = "PASS" if verified_typing else "WARN"
            record(
                "窗口模式 / ToolWindow / 不抢焦点",
                typing_status,
                f"ToolWindow=True（不进任务栏/Alt+Tab）；置顶 Z 序 {rank_top}；桌面底层 Z 序 {rank_desk}"
                f"（标记窗未被任何一方激活，CalDesk 沉到它下面才算置底）；桌面模式下 {len(focus_checks)} 个操作逐个判定，"
                f"{len(focus_checks) - len(focus_failures)} 个操作后键盘仍在记事本（日历抢前台 "
                f"{len(focus_verdicts['calendarTookForeground'])} 次，托盘隐藏窗占前台 "
                f"{len(focus_verdicts['menuOwnerForeground'])} 次）"
                f"{'' if verified_typing else '（post 模式无法回读文本，以 fg 证明为准）'}；记事本内容 {final_text!r}；"
                f"显式对话框按 HWND 取得前台；桌面模式重启后保持",
                toolWindow=week_brief["toolWindow"],
                ranks={"normal": rank_normal, "topmost": rank_top, "desktop": rank_desk},
                focus=focus_proof,
                focusVerdicts=focus_verdicts,
                dialogFocus=dialog_focus,
                restarted=restarted,
                desktopLaunchPid=fast_pid,
                typingVerified=verified_typing,
                blockedMinimized=blocker_minimize_report,
                notepadVictimToken=victim_token,
                notepadShared=pad.get("shared"),
            )
        finally:
            # Restore minimized blockers and release ONLY what this batch verifiably owns in Notepad.
            # If the step body succeeded, a cleanup failure MUST fail the step (never swallow and report PASS);
            # final teardown also retries any leftovers.
            cleanup_errors: list[BaseException] = []
            zref_cleanup: list[dict] = []
            try:
                zref_cleanup = _destroy_all_zrefs(drv)
            except BaseException as ex:
                _annotate_note(ex, "z-order marker cleanup failed in step 3")
                cleanup_errors.append(ex)
            cleanup_errors.extend(ScenarioFailure(f"z-order marker cleanup failed: {item}") for item in zref_cleanup if item.get("error"))
            try:
                step3_restore_report = _restore_minimized_windows(drv, minimized_blockers)
            except BaseException as ex:
                _annotate_note(ex, "window restore failed in step 3")
                cleanup_errors.append(ex)
            release_failed = False
            try:
                if notepad_pids or (
                    notepad_info and (notepad_info.get("shared") or notepad_info.get("hwnd") or notepad_info.get("victimToken"))
                ):
                    step3_release_report = _release_notepad(
                        drv, notepad_pids, notepad_info, preexisting_notepad, victim_token=victim_token
                    )
            except BaseException as ex:
                release_failed = True
                _annotate_note(ex, "notepad cleanup failed in step 3 (final teardown retries)")
                cleanup_errors.append(ex)
            if (
                victim_dir is not None
                and not release_failed
                and not notepad_pids
                and (not notepad_info or not notepad_info.get("shared") or notepad_info.get("sharedTabClosed"))
                and not _victim_file_still_referenced(
                    drv,
                    victim_token,
                    set((notepad_info or {}).get("preexistingHwnds") or ()),
                    preexisting_notepad,
                )
            ):
                try:
                    gone = _last_line(
                        drv.desktop_eval(
                            f"Remove-Item -LiteralPath {_psq(victim_dir)} -Recurse -Force -ErrorAction SilentlyContinue; "
                            f"Test-Path -LiteralPath {_psq(victim_dir)}"
                        )
                    ).lower()
                    _check(gone == "false", f"victim directory still exists after step 3: {victim_dir}")
                    victim_dir = None
                    victim_file = None
                except BaseException as ex:
                    _annotate_note(ex, f"victim directory cleanup failed in step 3: {victim_dir}")
                    cleanup_errors.append(ex)
            _resolve_finally_errors(sys.exc_info()[1], cleanup_errors, "step 3 cleanup")
            if (step3_restore_report or step3_release_report is not None) and steps and steps[-1].name.startswith("窗口模式"):
                steps[-1].evidence["step3Cleanup"] = {
                    "restoredBlockers": step3_restore_report,
                    "notepadRelease": step3_release_report,
                }

        # 回到正常窗口模式做拖拽/缩放
        _set_window_mode(drv, MODE_NORMAL)
        normal_win = _window_brief(_week(drv))
        _check(not normal_win["topmost"] and not normal_win["noActivate"], f"正常窗口 flags wrong: {normal_win}")

        # ---------------------------------------------------------------- 4. 拖拽区域 / 锁定位置 / 缩放持久化
        drag_ev: dict[str, Any] = {}
        w0 = _week(drv)
        x0, y0 = _workspace_drag_point(drv, 0.25)
        drag_ev["titleStrip"] = {"mode": _drag(drv, x0, y0, x0 + 80, y0 + 50)["mode"], **_assert_moved(w0, _week(drv), 60, 30, "TitleStrip drag")}
        w1 = _week(drv)
        hx, hy = _workspace_drag_point(drv, 0.75)
        header_drag = _drag(drv, hx, hy, hx + 70, hy + 40)
        drag_ev["headerBand"] = {"point": [hx, hy], "mode": header_drag["mode"], **_assert_moved(w1, _week(drv), 40, 20, "HeaderBand drag")}
        w2 = _week(drv)
        today_btn = drv.uia(title=WEEK_TITLE, exact_title=True, automation_id="WorkspaceToday", control_type="Button")
        _check(bool(today_btn) and today_btn[0].get("rect"), "'今天' button not found")
        tr = today_btn[0]["rect"]
        btn_drag = _drag(drv, tr["cx"], tr["cy"], tr["cx"] + 70, tr["cy"] + 40)
        drag_ev["todayButton"] = {"mode": btn_drag["mode"], **_assert_same_rect(w2, _week(drv), "drag on 今天 button must not move the window")}
        drv.shot("batch3-drag-normal", title=WEEK_TITLE, exact_title=True)
        record(
            "拖拽区域（标题栏两点 / 按钮）",
            "PASS",
            f"标题栏左侧拖动移动 ({drag_ev['titleStrip']['dx']},{drag_ev['titleStrip']['dy']})；右侧拖动移动 "
            f"({drag_ev['headerBand']['dx']},{drag_ev['headerBand']['dy']})；在「今天」按钮上拖动窗口不动",
            **drag_ev,
        )

        # 锁定位置
        _open_settings(drv)
        prev_lock = _set_checkbox(drv, "锁定位置", True)
        _settings_save(drv)
        locked = _week(drv)
        lx, ly = _workspace_drag_point(drv, 0.25)
        lock_drag = _drag(drv, lx, ly, lx + 90, ly + 60)
        lock_ev: dict[str, Any] = {"previousState": prev_lock, "dragMode": lock_drag["mode"], "dragWhileLocked": _assert_same_rect(locked, _week(drv), "locked window must not move")}
        # Exercise a second point of the new single drag area while locked.
        bhx0, bhy0 = _workspace_drag_point(drv, 0.75)
        band_drag = _drag(drv, bhx0, bhy0, bhx0 + 70, bhy0 + 40)
        lock_ev["headerBandDragMode"] = band_drag["mode"]
        lock_ev["headerBandDragWhileLocked"] = _assert_same_rect(locked, _week(drv), "locked window must not move when the HeaderBand (grey band) is dragged")
        header_locked0 = _workspace_date_text(drv)
        drv.click_uia("下一期", title=WEEK_TITLE, exact_title=True, automation_id="WorkspaceNext", control_type="Button")
        _check(_workspace_date_text(drv) != header_locked0, "navigation button unusable while position is locked")
        drv.click_uia("今天", title=WEEK_TITLE, exact_title=True, automation_id="WorkspaceToday", control_type="Button")
        _check(_workspace_date_text(drv) == header_locked0, "今天 did not restore the current date while locked")
        lock_ev["resizeWhileLocked"] = _resize_window(drv, _week(drv), 60, 80, "resize while position is locked")
        # After the resize the TitleStrip moved with the window: hover its current position.
        lx, ly = _workspace_drag_point(drv, 0.25)
        hover = _wait_locked_tooltip(drv, (lx, ly))
        hits = hover["hits"]
        lock_ev["tooltipHits"] = hits
        lock_ev["hoverMode"] = hover["mode"]
        title_status = "PASS" if hits else ("WARN" if hover["mode"] == "post" else "FAIL")
        _check(title_status != "FAIL", f"'{LOCKED_HINT}' tooltip not observed after hovering the locked TitleStrip (mode={lock_ev['hoverMode']!r})")
        # The second point carries the same hint. Let the first tooltip disappear before hovering it:
        # a hit recorded now can only come from the band under the cursor.
        locked_now = _week(drv)
        fl, ft, fw, fh = _frame(locked_now)
        lock_ev["titleTooltipGone"] = _wait_tooltip_gone(drv, (fl - 30 if fl >= 30 else fl + fw + 30, ft + fh // 2))
        bhx, bhy = _workspace_drag_point(drv, 0.75)
        band_hover = _wait_locked_tooltip(drv, (bhx, bhy))
        band_hits = band_hover["hits"]
        band_status = "PASS" if band_hits else ("WARN" if band_hover["mode"] == "post" else "FAIL")
        _check(band_status != "FAIL", f"'{LOCKED_HINT}' tooltip not observed after hovering the locked HeaderBand (mode={band_hover['mode']!r})")
        tooltip_status = "FAIL" if "FAIL" in (title_status, band_status) else ("WARN" if "WARN" in (title_status, band_status) else "PASS")
        lock_ev["headerBandTooltipHits"] = band_hits
        lock_ev["headerBandHoverMode"] = band_hover["mode"]
        both = hits and band_hits
        drv.shot("batch3-locked-tooltip", title=WEEK_TITLE, exact_title=True)
        record(
            "锁定位置",
            tooltip_status,
            (f"锁定后标题栏两点拖动均不动、导航/缩放仍可用；提示 {LOCKED_HINT!r} 在两处都已出现 "
             f"({hits[0] if hits else ''}; {band_hits[0] if band_hits else ''})" if both
             else "锁定后标题栏两点拖动均不动、导航/缩放仍可用；post 模式无真实光标，无法悬停验证提示"),
            **lock_ev,
        )
        _open_settings(drv)
        _set_checkbox(drv, "锁定位置", False)
        _settings_save(drv)
        unlocked = _week(drv)
        ux, uy = _workspace_drag_point(drv, 0.25)
        _drag(drv, ux, uy, ux - 50, uy - 30)
        unlocked_ev = _assert_moved(unlocked, _week(drv), 30, 15, "unlocked TitleStrip drag")

        # 同一窗口的两种形态各持独立几何，综合形态先改尺寸以区分前后态。
        size0 = _week(drv)
        _switch_workspace(drv, compact=False)
        month_resize = _resize_window(drv, _week(drv), 60, 50, "resize expanded workspace")
        month0 = _week(drv)
        _switch_workspace(drv, compact=True)
        week_again = _week(drv)
        persist_roundtrip = _assert_same_rect(size0, week_again, "compact geometry must survive switching", tol=3)
        _switch_workspace(drv, compact=False)
        month_again = _week(drv)
        month_roundtrip = _assert_same_rect(month0, month_again, "expanded geometry must survive switching", tol=3)
        _switch_workspace(drv, compact=True)
        week_after_month0 = _assert_same_rect(size0, _week(drv), "compact geometry must not inherit expanded geometry", tol=3)
        time.sleep(1.0)
        _check(_stop_owned_caldesk(), "unexpected external CalDesk process still running before geometry restart")
        drv.launch_and_wait(on_launch=_on_caldesk_launch, on_pending_launch=_on_pending_caldesk)
        week_restart = _week(drv)
        persist_restart = _assert_same_rect(size0, week_restart, "compact geometry must persist across restart", tol=4)
        _switch_workspace(drv, compact=False)
        month_restart = _week(drv)
        month_persist_restart = _assert_same_rect(month0, month_restart, "expanded geometry must persist across restart", tol=4)
        _switch_workspace(drv, compact=True)
        week_after_month = _week(drv)
        _assert_same_rect(size0, week_after_month, "compact geometry must not change after expanded workspace was shown", tol=3)
        record(
            "解锁与尺寸/位置持久化",
            "PASS",
            f"解锁后可再次拖动 ({unlocked_ev['dx']},{unlocked_ev['dy']})；精简 {size0['Width']}x{size0['Height']}@({size0['Left']},{size0['Top']}) 与综合 "
            f"{month0['Width']}x{month0['Height']}@({month0['Left']},{month0['Top']}) 各自跨形态切换与重启后保持",
            unlockedDrag=unlocked_ev,
            before={"left": size0["Left"], "top": size0["Top"], "width": size0["Width"], "height": size0["Height"]},
            afterWeekMonth=persist_roundtrip,
            weekAfterMonth=week_after_month0,
            afterRestart=persist_restart,
            monthResize=month_resize,
            monthBefore={"left": month0["Left"], "top": month0["Top"], "width": month0["Width"], "height": month0["Height"]},
            monthAfterWeekMonth=month_roundtrip,
            monthAfterRestart=month_persist_restart,
            restarted={"left": week_restart["Left"], "top": week_restart["Top"], "width": week_restart["Width"], "height": week_restart["Height"]},
            monthRestarted={"left": month_restart["Left"], "top": month_restart["Top"], "width": month_restart["Width"], "height": month_restart["Height"]},
            restartedMode=_window_brief(week_restart),
        )

        # Maximize the expanded form only after the ordinary-geometry checks have finished.
        # Leave it maximized during restart, then restore its normal rectangle before proceeding.
        _switch_workspace(drv, compact=False)
        normal_placement = _assert_workspace_maximized(drv, False)
        _click_workspace_control(drv, "WorkspaceMaximize")
        maximized = _assert_workspace_maximized(drv, True)
        _switch_workspace(drv, compact=True)
        compact_after_maximize = _assert_same_rect(size0, _week(drv), "maximizing expanded workspace must not alter compact geometry", tol=4)
        _switch_workspace(drv, compact=False)
        maximized_after_switch = _assert_workspace_maximized(drv, True)
        _check(_stop_owned_caldesk(), "unexpected external CalDesk process still running before maximize restart")
        drv.launch_and_wait(on_launch=_on_caldesk_launch, on_pending_launch=_on_pending_caldesk)
        _verify_expanded_restart(drv)
        maximized_after_restart = _assert_workspace_maximized(drv, True)
        _click_workspace_control(drv, "WorkspaceMaximize")
        restored_placement = _assert_workspace_maximized(drv, False)
        restored_geometry = _assert_same_rect(month0, _week(drv), "expanded normal geometry must survive maximize and restart", tol=4)
        _switch_workspace(drv, compact=True)
        compact_after_restore = _assert_same_rect(size0, _week(drv), "compact geometry must survive expanded maximize and restart", tol=4)
        steps[-1].evidence["maximize"] = {
            "normalPlacement": normal_placement, "maximized": maximized, "maximizedAfterSwitch": maximized_after_switch,
            "maximizedAfterRestart": maximized_after_restart, "restoredPlacement": restored_placement,
            "restoredGeometry": restored_geometry, "compactAfterMaximize": compact_after_maximize, "compactAfterRestore": compact_after_restore,
        }

        # ---------------------------------------------------------------- 5. 主题与字号
        theme_ev: dict[str, Any] = {}
        _open_settings(drv)
        _settings_click(drv, THEME_LIGHT, "RadioButton")
        time.sleep(1.0)
        light_shot = drv.shot("batch3-theme-light", title=WEEK_TITLE, exact_title=True)
        light_settings = drv.shot("batch3-theme-light-settings", title=SETTINGS_TITLE)
        theme_ev["light"] = {"week": _luma_stats(light_shot, *WEEK_INTERIOR), "settings": _luma_stats(light_settings, *DIALOG_BODY)}
        _settings_click(drv, THEME_DARK, "RadioButton")
        time.sleep(1.0)
        dark_shot = drv.shot("batch3-theme-dark", title=WEEK_TITLE, exact_title=True)
        dark_settings = drv.shot("batch3-theme-dark-settings", title=SETTINGS_TITLE)
        theme_ev["dark"] = {"week": _luma_stats(dark_shot, *WEEK_INTERIOR), "settings": _luma_stats(dark_settings, *DIALOG_BODY)}
        _settings_click(drv, THEME_LIGHT, "RadioButton")
        time.sleep(1.0)
        light2 = _luma_stats(drv.shot("batch3-theme-light-again", title=WEEK_TITLE, exact_title=True), *WEEK_INTERIOR)
        theme_ev["lightAgain"] = {"week": light2}
        # C4.1 跟随系统需要三个方向的证据：
        #   (a) 先选与系统相反的显式主题 —— 证明像素度量能区分两种主题，且应用此刻并没有在跟随系统；
        #   (b) 选跟随系统 —— 呈现必须等于系统当前主题（无论系统此刻是深还是浅）；
        #   (c) 同一次验证内把系统主题翻转再还原 —— 两个方向都必须在运行期跟上，不需要重启应用。
        apps_light0 = _apps_use_light_theme(drv)
        system_is_light0 = apps_light0 != "0"
        opposite = THEME_DARK if system_is_light0 else THEME_LIGHT
        _settings_click(drv, opposite, "RadioButton")
        time.sleep(1.0)
        opp = _luma_stats(drv.shot("batch3-theme-opposite-of-system", title=WEEK_TITLE, exact_title=True), *WEEK_INTERIOR)
        _settings_click(drv, THEME_FOLLOW, "RadioButton")
        time.sleep(1.0)
        follow = _luma_stats(drv.shot("batch3-theme-follow-system", title=WEEK_TITLE, exact_title=True), *WEEK_INTERIOR)
        flipped = not system_is_light0
        # Both system-theme writes are inside the protection (see ``_system_theme_flipped``).
        with _system_theme_flipped(drv, theme0, flipped) as theme_session:
            time.sleep(2.5)
            apps_flipped = _apps_use_light_theme(drv)
            follow_flipped = _luma_stats(drv.shot("batch3-theme-follow-system-flipped", title=WEEK_TITLE, exact_title=True), *WEEK_INTERIOR)
        time.sleep(2.5)
        apps_light = _apps_use_light_theme(drv)
        follow_back = _luma_stats(drv.shot("batch3-theme-follow-system-restored", title=WEEK_TITLE, exact_title=True), *WEEK_INTERIOR)
        theme_ev["explicitOppositeOfSystem"] = {"mode": opposite, "week": opp}
        theme_ev["followSystem"] = {"week": follow, "appsUseLightTheme": apps_light0 or "(absent=light)"}
        theme_ev["systemFlipped"] = {"appsUseLightTheme": apps_flipped, "week": follow_flipped}
        theme_ev["systemRestored"] = {"appsUseLightTheme": apps_light or "(absent=light)", "week": follow_back, **theme_session["restore"]}
        _settings_click(drv, THEME_LIGHT, "RadioButton")
        time.sleep(0.8)
        _close_dialog(drv, SETTINGS_TITLE)

        lw, dw = theme_ev["light"]["week"]["median"], theme_ev["dark"]["week"]["median"]
        _check(lw - dw >= 80, f"dark theme is not darker than light on the Week window: light median={lw}, dark median={dw}")
        ls, ds = theme_ev["light"]["settings"]["median"], theme_ev["dark"]["settings"]["median"]
        _check(ls - ds >= 80, f"dark theme is not darker than light on the Settings dialog: light median={ls}, dark median={ds}")
        _check(theme_ev["light"]["settings"]["min"] <= 100 and theme_ev["dark"]["settings"]["max"] >= 150, "dialog text/surface contrast not observable in pixel samples")
        _check(abs(light2["median"] - lw) <= 12, f"switching back to 浅色 did not restore luminance: {lw} -> {light2['median']}")
        mid = (lw + dw) / 2

        def _is_light(stats: dict) -> bool:
            return stats["median"] >= mid

        def _is_light_desc(light: bool) -> str:
            return "浅色" if light else "深色"
        opp_is_light = _is_light(opp)
        _check(
            opp_is_light == (opposite == THEME_LIGHT),
            f"explicit {opposite} rendered {_is_light_desc(opp_is_light)} on a {_is_light_desc(system_is_light0)} system: "
            f"median={opp['median']} (light={lw}, dark={dw}) - the pixel measure cannot tell the themes apart here",
        )
        follow_is_light = _is_light(follow)
        _check(follow_is_light == system_is_light0, f"跟随系统 rendered {_is_light_desc(follow_is_light)} but the system theme is {_is_light_desc(system_is_light0)} (AppsUseLightTheme={apps_light0!r})")
        _check(apps_flipped == ("1" if flipped else "0"), f"the system theme flip did not take effect: AppsUseLightTheme={apps_flipped!r}")
        _check(apps_light == apps_light0, f"the guest's system theme was not restored: AppsUseLightTheme={apps_light!r}, was {apps_light0!r}")
        flipped_is_light = _is_light(follow_flipped)
        _check(
            flipped_is_light == flipped,
            f"跟随系统 did not follow the system theme change to {_is_light_desc(flipped)} while running: "
            f"median={follow_flipped['median']} (light={lw}, dark={dw})",
        )
        back_is_light = _is_light(follow_back)
        _check(
            back_is_light == system_is_light0,
            f"跟随系统 did not follow the system theme back to {_is_light_desc(system_is_light0)}: median={follow_back['median']} (light={lw}, dark={dw})",
        )
        record(
            "主题（浅色 / 深色 / 跟随系统）",
            "PASS",
            f"周窗口中位亮度 浅色 {lw} / 深色 {dw}（设置对话框 {ls} / {ds}）；"
            f"系统为{_is_light_desc(system_is_light0)}时：显式{opposite}呈现{_is_light_desc(opp_is_light)}，跟随系统呈现{_is_light_desc(follow_is_light)}；"
            f"运行中把系统主题翻转为{_is_light_desc(flipped)} → 跟随系统 {_is_light_desc(flipped_is_light)}；还原为{_is_light_desc(system_is_light0)} → {_is_light_desc(back_is_light)}（两个方向均在 2.5s 内跟随，未重启）",
            **theme_ev,
        )

        # Measure the same seeded event in the compact workspace at each tier.
        # The former month-window bottom detail panel no longer exists.
        _open_settings(drv)
        font_ev: dict[str, Any] = {}
        keys = {FONT_SMALL: "small", FONT_MEDIUM: "medium", FONT_LARGE: "large"}
        for label in (FONT_SMALL, FONT_MEDIUM, FONT_LARGE, FONT_SMALL):
            _settings_click(drv, label, "RadioButton")
            time.sleep(1.2)
            key = keys[label] if keys[label] not in font_ev else "smallAgain"
            font_ev[key] = _workspace_font_metrics(drv)
            drv.shot(f"batch3-font-{key}", title=WEEK_TITLE, exact_title=True)
        _close_dialog(drv, SETTINGS_TITLE)
        small, medium, large, small_again = (font_ev[key] for key in ("small", "medium", "large", "smallAgain"))
        _check(small["seedTextH"] < medium["seedTextH"] < large["seedTextH"], f"seed event text did not grow S<M<L: {font_ev}")
        _check(small["textHeightSum"] < medium["textHeightSum"] < large["textHeightSum"], f"visible text height sum did not grow S<M<L: {font_ev}")
        _check(abs(small_again["seedTextH"] - small["seedTextH"]) <= 1, f"seed event text did not return to S: {font_ev}")
        _check(abs(small_again["textHeightSum"] - small["textHeightSum"]) <= 2, f"visible text heights did not return to S: {font_ev}")
        record(
            "字号（小（S） / 中（M） / 大（L））", "PASS",
            f"同一日程文本高度 {small['seedTextH']} → {medium['seedTextH']} → {large['seedTextH']}，回到 S 为 {small_again['seedTextH']}；"
            f"可见文本高度总和 {small['textHeightSum']} → {medium['textHeightSum']} → {large['textHeightSum']}，回到 S 为 {small_again['textHeightSum']}",
            scope="visible workspace text", **font_ev,
        )

        # ---------------------------------------------------------------- 6. 托盘
        # Visibility is recorded as a timeline (every V<->H flip of the Week window) while each click lands: a state read
        # before and after cannot tell "toggled once" from "toggled three times".
        week_hwnd = int(_week(drv)["Hwnd"])
        icon = drv.open_tray_overflow_icon()
        icons = _tray_icons(drv)
        _check(len(icons) == 1, f"expected exactly 1 CalDesk tray icon, found {len(icons)}")
        tray_before = _cal_visible(drv)
        _check(tray_before["week"], "Week window should be visible before the tray click tests")
        icon = drv.open_tray_overflow_icon()
        single_mode, single_trace = _trace_visibility(
            drv, week_hwnd, lambda: _click_tray_icon_mode(drv, icon, count=1, what="CalDesk tray icon (single-click)")
        )
        after_single = _cal_visible(drv)
        _check(single_trace["changes"] == 0 and single_trace["final"], f"single left-click changed Week window visibility: {single_trace}")
        _check(after_single == tray_before, f"single left-click changed window visibility: {tray_before} -> {after_single}")
        icon = drv.open_tray_overflow_icon()
        dbl_mode, dbl_trace = _trace_visibility(
            drv, week_hwnd, lambda: _click_tray_icon_mode(drv, icon, count=2, what="CalDesk tray icon (double-click hide)")
        )
        after_double = _cal_visible(drv)
        _check(
            dbl_trace["initial"] and dbl_trace["changes"] == 1 and not dbl_trace["final"] and dbl_trace["alive"],
            f"double-click must toggle the Week window exactly once (visible -> hidden): {dbl_trace}",
        )
        _check(after_double["week"] != tray_before["week"], f"double-click did not toggle Week window visibility: {tray_before} -> {after_double}")
        _check(after_double["month"] == tray_before["month"], "double-click unexpectedly changed the Month window")
        icon = drv.open_tray_overflow_icon()
        _, dbl_trace2 = _trace_visibility(
            drv, week_hwnd, lambda: _click_tray_icon_mode(drv, icon, count=2, what="CalDesk tray icon (double-click show)")
        )
        after_double2 = _cal_visible(drv)
        _check(
            dbl_trace2["changes"] == 1 and dbl_trace2["final"] and dbl_trace2["alive"],
            f"second double-click must toggle the Week window exactly once (hidden -> visible): {dbl_trace2}",
        )
        _check(after_double2 == tray_before, f"second double-click did not toggle back: {after_double2}")
        record(
            "托盘图标与单击/双击",
            "PASS",
            f"Explorer 托盘中恰好 1 个 CalDesk 图标；单击翻转 {single_trace['changes']} 次 {tray_before}；双击翻转 {dbl_trace['changes']} 次 {after_double} 再翻转 {dbl_trace2['changes']} 次 {after_double2}",
            icons=len(icons),
            before=tray_before,
            afterSingleClick=after_single,
            afterDoubleClick=after_double,
            afterSecondDoubleClick=after_double2,
            singleClickFlips=single_trace["changes"],
            doubleClickFlips=dbl_trace["changes"],
            secondDoubleClickFlips=dbl_trace2["changes"],
            traces={"single": single_trace["trace"], "double": dbl_trace["trace"], "doubleAgain": dbl_trace2["trace"]},
            inputMode=[single_mode, dbl_mode],
        )

        menu_texts = _assert_tray_menu(drv)
        menu_close = _close_tray_menu(drv)
        menu_check: dict[str, Any] = {"items": menu_texts, "menuClose": menu_close}
        # 立即同步 must be the cause of the next server traffic. The 5-minute timer (SyncRunner.Start: first tick 3 s
        # after start, fixed period, not reset by manual syncs) would otherwise be able to produce the same requests,
        # so wait for a moment at which no timer tick can be pending, then require exactly ONE round that begins at or
        # after the click.
        timer_phase: dict = {}
        for _attempt in range(3):
            _wait_clear_of_sync_timer(drv, lead_s=_CLICK_PATH_LEAD_S)
            idle_status = _sync_status_text(drv, "before the 立即同步 click")
            _check("同步中" not in idle_status, f"sync still running before the 立即同步 click: {idle_status!r}")
            # Re-read at the moment of the click: waiting for idle may have moved the clock.
            timer_phase = _sync_timer_phase(drv, lead_s=_CLICK_PATH_LEAD_S)
            if timer_phase["known"] and timer_phase["safe"]:
                break
        _check(timer_phase["known"], f"could not read the sync timer phase: {timer_phase}")
        seq0 = int(srv.state().get("latest_req_seq") or 0)
        log_before_sync = _logs_text(drv, 400)
        t_click = _click_tray_sync_now(drv)
        rounds = _sync_round_evidence(srv, seq0, t_click)
        _check(rounds["attributable"], "exactly one synchronisation round must be the 立即同步 click's: " + verdict_text(rounds))
        _check(timer_phase["safe"], f"sync timer tick was pending at the click, so the round cannot be attributed to the menu: {timer_phase}")
        # The pre-click reading only chose the moment. Prove it on the server's own stamps: a slow click path would
        # otherwise let a timer round pass for the menu's.
        last_end = rounds["attributed"][0]["end"] if rounds["attributed"] else t_click
        timer_free = _timer_free_evidence(drv, t_click - timedelta(seconds=1.0), last_end + timedelta(seconds=3.0))
        _check(
            timer_free["known"] and not timer_free["ticks"],
            f"a sync timer tick window overlaps the 立即同步 round, so the round cannot be attributed to the menu: {timer_free}",
        )
        menu_check["立即同步"] = {
            "status": _sync_status_text(drv, "after the 立即同步 click"),
            "serverRequestsBefore": seq0,
            "serverRequestsAfter": int(srv.state().get("latest_req_seq") or 0),
            "itemClickUtc": t_click.isoformat(timespec="milliseconds"),
            "syncTimerPhase": timer_phase,
            "timerTickWindowsInRound": timer_free["ticks"],
            "guestClockOffsetS": timer_free.get("guestClockOffsetS"),
            **rounds_evidence(rounds),
        }
        new_sync_log = _logs_text(drv, 400)
        new_sync_log = new_sync_log[len(log_before_sync):] if new_sync_log.startswith(log_before_sync) else new_sync_log
        sync_errors = [l for l in new_sync_log.splitlines() if SYNC_FAILED_LOG.search(l)]
        _check(not sync_errors, f"立即同步 logged errors: {sync_errors[:3]}")
        for item, title in (("同步状态与冲突", SYNCSTATUS_TITLE), ("设置", SETTINGS_TITLE), ("关于", ABOUT_TITLE)):
            drv.click_tray_menu(item)
            win = drv.wait_window_open(title, timeout=12)
            _close_dialog(drv, title)
            menu_check[item] = {"opened": True, "hwnd": win.get("Hwnd"), "closed": True}
        for item, field in (("新建事项", "开始日期"), ("新建待办", "截止日期")):
            menu_check[item] = _verify_tray_quick_add(drv, item, field)
        vis0 = _cal_visible(drv)
        drv.click_tray_menu("显示／隐藏日历")
        time.sleep(0.8)
        vis1 = _cal_visible(drv)
        _check(vis1["week"] != vis0["week"], f"显示／隐藏日历 menu item did not toggle: {vis0} -> {vis1}")
        if not vis1["week"]:
            drv.click_tray_menu("显示／隐藏日历")
            time.sleep(0.8)
        _check(_cal_visible(drv)["week"], "Week window not visible after restoring via 显示／隐藏日历")
        menu_check["显示／隐藏日历"] = {"from": vis0, "to": vis1}
        menu_check["退出"] = {"note": "verified in the clean-exit step"}
        record("托盘右键菜单 8 项逐项验证", "PASS", f"菜单项 {menu_texts}；显示/新建事项/新建待办/同步/状态/设置/关于 已验证，退出见干净退出步骤", **menu_check)

        # 隐藏窗口下的提醒（只触发一次）
        for _ in range(3):
            vis = _cal_visible(drv)
            if not vis["week"] and not vis["month"]:
                break
            drv.click_tray_menu("显示／隐藏日历")
            time.sleep(0.8)
        hidden = _cal_visible(drv)
        _check(not hidden["week"] and not hidden["month"], f"both calendar windows should be hidden: {hidden}")
        state = srv.state()
        if any(e.get("uid") == reminder_uid for e in (state.get("events_by_cal") or {}).get("work") or []):
            srv.delete_event("work", reminder_uid)
        # Same separation as for the menu check: a timer pass must not be the one that delivers the reminder event.
        timer_phase_rem = _wait_clear_of_sync_timer(drv, lead_s=_CLICK_PATH_LEAD_S)
        _check(timer_phase_rem["known"] and timer_phase_rem["safe"], f"cannot clear the sync timer for the reminder test: {timer_phase_rem}")
        start_utc = drv.guest_utc_now() + timedelta(seconds=25)
        end_utc = start_utc + timedelta(minutes=30)
        srv.upsert_event(
            "work",
            reminder_uid,
            summary=reminder_summary,
            start_utc=start_utc.isoformat(),
            end_utc=end_utc.isoformat(),
            valarm_minutes=0,  # BEGIN:VALARM / ACTION:DISPLAY / TRIGGER:-PT0M → fires at start time
        )
        raw_ics = next((e.get("raw_ics") or "" for e in (srv.state().get("events_by_cal") or {}).get("work") or [] if e.get("uid") == reminder_uid), "")
        _check("BEGIN:VALARM" in raw_ics and "TRIGGER:-PT0M" in raw_ics, f"seeded event lacks the PT0M VALARM: {raw_ics[:200]!r}")
        toast_baseline = _toast_windows(drv)
        log_before_reminder = _logs_text(drv, 400)
        seq0 = int(srv.state().get("latest_req_seq") or 0)
        t_click_rem = _click_tray_sync_now(drv)
        # Both calendar windows are hidden here, so wait_sync_idle (which polls WeekWindow UIA) would burn 30s and
        # risk missing the 5s Windows Toast banner: wait for the click's synchronisation round on the server instead.
        round_seen = _sync_round_evidence(srv, seq0, t_click_rem, settle_s=0.0)
        _check(
            round_seen["attributable"],
            "the reminder event must be delivered by the 立即同步 click's own synchronisation round: " + verdict_text(round_seen),
        )
        t_sync = time.monotonic()
        occurrences = _ToastOccurrences()
        first_at: float | None = None
        poll_until = t_sync + REMINDER_WAIT_S
        while time.monotonic() < poll_until:
            if occurrences.observe(_toast_hits(drv, reminder_summary, toast_baseline), time.monotonic()) and first_at is None:
                first_at = time.monotonic()
                break
            time.sleep(0.5)
        new_log = _logs_text(drv, 600)
        new_log = new_log[len(log_before_reminder):] if new_log.startswith(log_before_reminder) else new_log
        marker_lines = [l for l in new_log.splitlines() if re.search(r"reminder|提醒|notification|balloon|toast", l, re.I)]
        failure_lines = [l for l in marker_lines if "Showing calendar reminder" in l]
        _check(
            first_at is not None,
            f"reminder toast for {reminder_summary!r} not observed within {REMINDER_WAIT_S}s of the sync "
            f"(event start {start_utc.isoformat()}); log markers={marker_lines[:5]}; log tail={new_log.splitlines()[-8:]}",
        )
        drv.desktop_shot("batch3-reminder-toast")
        _check(not failure_lines, f"tray reminder reported failures: {failure_lines[:3]}")
        # 同一事项不得二次触发：再观察 ≥70s（至少覆盖两个 30s tick，事项仍处于去重窗口内）
        while time.monotonic() < first_at + REMINDER_REOBSERVE_S:
            occurrences.observe(_toast_hits(drv, reminder_summary, toast_baseline), time.monotonic())
            time.sleep(0.8)
        _check(
            len(occurrences.events) == 1,
            f"reminder fired {len(occurrences.events)} times for a single occurrence: {occurrences.events}",
        )
        # What the app says it sent is independent of what was on screen: one "Calendar reminder sent" log line, written
        # right after the notification was handed to Windows. Two lines mean a second reminder even if the toast was never
        # seen twice; none means the toast came from somewhere else.
        new_log = _logs_text(drv, 600)
        new_log = new_log[len(log_before_reminder):] if new_log.startswith(log_before_reminder) else new_log
        sent_lines = [l for l in new_log.splitlines() if f"Calendar reminder sent: uid={reminder_uid} " in l]
        _check(
            len(sent_lines) == 1,
            f"the app logged {len(sent_lines)} 'Calendar reminder sent' lines for {reminder_uid} (expected exactly 1): {sent_lines}",
        )
        # The event was delivered by ONE round that began when the menu item was activated. Which requests belong to the
        # click is decided by that moment (not by the start of the click path), and the pre-click timer reading is
        # proven on the server's own stamps. A timer round during the re-observation is reported, never counted.
        rounds = sync_rounds(srv.state()["requests"], seq0, round_seen["perRound"], t_click_rem.timestamp(), round_seen["expectedPaths"])
        _check(rounds["attributable"], "the reminder sync must be exactly one round started by the 立即同步 click: " + verdict_text(rounds))
        last_end = rounds["attributed"][0]["end"] if rounds["attributed"] else t_click_rem
        timer_free = _timer_free_evidence(drv, t_click_rem - timedelta(seconds=1.0), last_end + timedelta(seconds=3.0))
        _check(
            timer_free["known"] and not timer_free["ticks"],
            f"a sync timer tick window overlaps the reminder sync round, so the round cannot be attributed to the menu: {timer_free}",
        )
        record(
            "隐藏窗口下的提醒（单次触发）",
            "PASS",
            f"周/月窗口均隐藏；PT0M 提醒在同步后 {round(first_at - t_sync, 1)}s 以 Toast 出现（{occurrences.events[0]['process']}），"
            f"继续观察 {REMINDER_REOBSERVE_S}s 未重复，App 日志记了 1 条 Calendar reminder sent",
            hidden=hidden,
            reminderUid=reminder_uid,
            reminderSummary=reminder_summary,
            eventStartUtc=start_utc.isoformat(),
            trigger="TRIGGER:-PT0M",
            toastDetectedAfterS=round(first_at - t_sync, 1),
            syncTimerPhase=timer_phase_rem,
            itemClickUtc=t_click_rem.isoformat(timespec="milliseconds"),
            **rounds_evidence(rounds),
            timerTickWindowsInRound=timer_free["ticks"],
            guestClockOffsetS=timer_free.get("guestClockOffsetS"),
            occurrences=len(occurrences.events),
            toastSamples=occurrences.samples,
            toast=occurrences.events[0],
            reminderSentLogLines=sent_lines,
            logMarkerLines=marker_lines[:10],
        )
        # 删除提醒事项并重新显示周窗口，避免后续步骤被 Toast/提醒干扰
        srv.delete_event("work", reminder_uid)
        if not _cal_visible(drv)["week"]:
            drv.click_tray_menu("显示／隐藏日历")
            time.sleep(1.0)
        _check(_cal_visible(drv)["week"], "Week window not visible after re-showing following the reminder test")
        drv.wait_sync_idle(timeout=30)

        # Explorer 重启恢复 —— 只在没有用户文件夹窗口 / 文件操作的会话里执行
        # Killing explorer.exe by name destroys every folder window and any copy/move/delete dialog the desktop's user
        # has open. So the restart runs only when the session is provably free of them; otherwise the shell is left
        # exactly as it is and the step is reported as not executed (WARN, never PASS). A stop that was sent and not
        # confirmed is reported as FAIL and ends the run - the report never claims the shell was kept on a reading
        # that cannot show it.
        explorer_activity = _explorer_user_activity(drv)
        stop: dict[str, Any] | None = None
        if explorer_activity["conflict"]:
            # No ``stopped`` key in the activity's own result: the verdict is the WARN of a desktop in use.
            verdict = _explorer_step_verdict(explorer_activity) or ("WARN", "桌面在用")
            record("Explorer 重启后的托盘恢复", verdict[0], verdict[1], **explorer_activity)
        else:
            log_before_explorer = _logs_text(drv, 400)
            # The decision and the kill are one guest call: the desktop is counted again right before the shell ends,
            # and only the explorer.exe processes verified in that same call are ended.
            stop = _stop_explorer_if_quiet(drv, vm)
            verdict = _explorer_step_verdict(stop)
            if verdict is not None:
                # WARN: the shell was kept (desktop in use, no window naming the shell, owners unreadable before the
                # stop was sent). FAIL: the stop was sent and not confirmed - recorded with what is known, and the
                # run ends here.
                record("Explorer 重启后的托盘恢复", verdict[0], verdict[1], **stop)
                _check(verdict[0] != "FAIL", f"Explorer 重启后的托盘恢复: {verdict[1]}")
        if stop is not None and stop["stopped"]:
            explorer_restarted = True
            auto_restarted = False
            manual_launch = False
            deadline = time.monotonic() + 15
            while time.monotonic() < deadline:
                if _explorer_ready(drv):
                    auto_restarted = True
                    break
                time.sleep(1.0)
            if not auto_restarted:
                manual_launch = True
                _launch_explorer(drv)  # AutoRestartShell did not bring the shell back → start it inside the interactive session
                deadline = time.monotonic() + 30
                while time.monotonic() < deadline:
                    if _explorer_ready(drv):
                        break
                    time.sleep(1.0)
            _check(_explorer_ready(drv), "explorer.exe did not come back (no Shell_TrayWnd) after Stop-Process")
            tray_log = _wait_log(drv, "Tray: Created (TaskbarCreated", log_before_explorer, timeout=45)
            time.sleep(1.5)
            drv.open_tray_overflow_icon()
            icons_after = _tray_icons(drv)
            _check(len(icons_after) == 1, f"Explorer tray holds {len(icons_after)} CalDesk icons after Explorer restart (expected exactly 1)")
            menu_after = _assert_tray_menu(drv)
            close_after = _close_tray_menu(drv)
            drv.desktop_shot("batch3-tray-after-explorer-restart")
            record(
                "Explorer 重启后的托盘恢复",
                "PASS",
                f"explorer.exe 已重启（{'AutoRestartShell 自动' if auto_restarted else '手动启动'}；重启前确认无文件夹窗口、无文件操作）；"
                f"日志记录 Tray: Created (TaskbarCreated…)；托盘恰好 1 个图标，菜单 {len(menu_after)} 项可用",
                autoRestart=auto_restarted,
                manualLaunch=manual_launch,
                icons=len(icons_after),
                menuItems=menu_after,
                menuClose=close_after,
                trayLogLines=[l for l in tray_log.splitlines() if "Tray:" in l][:6],
                userActivityBeforeRestart=explorer_activity,
                explorerStop=stop,
            )

        # 干净退出（托盘退出 + 启动后快速退出）。两次退出之后都核对：进程为零 **且** 托盘图标为零 ——
        # 残留的图标会被下一轮点击到，表面上看是"退出成功"。
        drv.click_tray_menu("退出")
        exited = _req(drv, "wait", {"process": "CalDesk", "gone": True, "timeoutSec": 15})
        _check(not exited.get("timedOut"), "tray 退出: windows still present after 15s")
        _wait_ps_gone(drv, "CalDesk", 15)
        orphans_after_exit = _ps_list(drv)
        _check(not orphans_after_exit, f"orphan CalDesk processes after tray 退出: {orphans_after_exit}")
        time.sleep(1.0)  # let Explorer drop the icon of the exited process
        icons_after_exit = _tray_icons_now(drv)
        _check(not icons_after_exit, f"tray still shows {len(icons_after_exit)} CalDesk icon(s) after tray 退出: {icons_after_exit}")
        # 快速退出：图标一出现（首次可操作）就退出，而不是在日志出现 "Tray: Created" 之后固定等 1s。
        t_launch = time.monotonic()
        fast_pid = drv.launch_and_wait(wait_tray=False, timeout=20, on_launch=_on_caldesk_launch, on_pending_launch=_on_pending_caldesk)
        fast_icons: list[dict] = []
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            fast_icons = _tray_icons_now(drv)
            if fast_icons:
                break
            time.sleep(0.2)
        _check(bool(fast_icons), "tray icon did not become operable within 30s of launch (fast quit)")
        exit_click_at = time.monotonic() - t_launch
        drv.click_tray_menu("退出")
        exited2 = _req(drv, "wait", {"process": "CalDesk", "gone": True, "timeoutSec": 15})
        _check(not exited2.get("timedOut"), "fast quit: windows still present after 15s")
        _wait_ps_gone(drv, "CalDesk", 15)
        orphans_after_fast = _ps_list(drv)
        _check(not orphans_after_fast, f"orphan CalDesk processes after fast quit: {orphans_after_fast}")
        time.sleep(1.0)
        icons_after_fast = _tray_icons_now(drv)
        _check(not icons_after_fast, f"tray still shows {len(icons_after_fast)} CalDesk icon(s) after fast quit: {icons_after_fast}")
        record(
            "干净退出（托盘退出 / 启动后快速退出）",
            "PASS",
            f"托盘「退出」与启动后 {exit_click_at:.1f}s 的快速退出均使 CalDesk 进程数与托盘图标数归零，无孤儿进程",
            afterTrayExit=len(orphans_after_exit),
            trayIconsAfterExit=len(icons_after_exit),
            afterFastExit=len(orphans_after_fast),
            trayIconsAfterFastExit=len(icons_after_fast),
            fastQuitPid=fast_pid,
            secondsFromLaunchToExitClick=round(exit_click_at, 1),
        )

        # ---------------------------------------------------------------- 7. 开机启动引号 + 时区切换 + 日期变化
        drv.launch_and_wait(on_launch=_on_caldesk_launch, on_pending_launch=_on_pending_caldesk)
        _open_settings(drv)
        prev_autostart = _set_checkbox(drv, "开机启动", True)
        _settings_save(drv)
        run_value = _last_line(drv.desktop_eval(RUN_KEY_QUERY))
        _check(run_value.startswith('"') and run_value.endswith('"') and run_value.count('"') == 2, f"Run\\CalDesk must be a double-quoted path, got {run_value!r}")
        inner = run_value[1:-1]
        _check(inner.lower() == exe.lower(), f"Run\\CalDesk points to {inner!r}, expected the running exe {exe!r}")
        exists = _last_line(drv.desktop_eval(f"Test-Path -LiteralPath {_psq(inner)}")).lower()
        _check(exists == "true", f"Run\\CalDesk target does not exist: {inner!r}")
        _open_settings(drv)
        _set_checkbox(drv, "开机启动", False)
        _settings_save(drv)
        run_value_off = _last_line(drv.desktop_eval(RUN_KEY_QUERY))
        _check(run_value_off == "", f"Run\\CalDesk should be removed after disabling 开机启动, got {run_value_off!r}")
        record(
            "开机启动 Run 键引号",
            "PASS",
            f"HKCU\\…\\Run\\CalDesk = {run_value}（路径含引号、指向 {exe}），关闭后已移除",
            previousState=prev_autostart,
            value=run_value,
            valueAfterDisable=run_value_off,
        )

        # 7a. 运行期 tzutil 切换（Tokyo）+ F5 刷新：进程存活、不崩溃
        # ``minimized_blockers`` is cumulative for the whole batch: it is never cleared here, so a window Step 3 could
        # not restore is retried by this step's restore and by the final teardown instead of being dropped.
        step7_restore_report: list[dict] = []
        try:
            _minimize_desktop_blockers(drv, {int(_week(drv)["Hwnd"])}, minimized_blockers)
            _move_window_clear_of_blockers(drv, WEEK_TITLE, set(), persist_via_drag=False)
            _click_workspace_control(drv, "WorkspaceQuickToday")
            # Hover styling must not be mistaken for the selected filter's background.
            pointer_x, pointer_y = _workspace_drag_point(drv, 0.5)
            _req(drv, "move", {"x": pointer_x, "y": pointer_y})
            header_tz0 = _workspace_day_state(drv)
            ps_before_tz = _ps_list(drv)
            _check(len(ps_before_tz) == 1 and ps_before_tz[0].get("responding"), f"expected exactly one responding CalDesk before the timezone switch: {ps_before_tz}")
            ps_tz0 = ps_before_tz[0]
            _set_guest_tz(drv, vm, TOKYO_TZ)
            time.sleep(2.0)
            week = _week(drv)
            _activate(drv, week["Hwnd"])
            _req(drv, "key", {"combos": ["f5"], "hwnd": week["Hwnd"], "intervalMs": 50})
            time.sleep(2.0)
            ps_tz1 = _ps_list(drv)
            _check(len(ps_tz1) == 1 and ps_tz1[0].get("responding"), f"CalDesk not responding after timezone switch: {ps_tz1}")
            _check(ps_tz1[0].get("id") == ps_tz0.get("id"), "CalDesk process restarted itself after the timezone switch")
            header_tz1 = _workspace_day_state(drv)
            _check(bool(header_tz1), "Week window shows no header text after the timezone switch")
            tokyo_today = drv.guest_today()
            shows_today = header_tz1["selected"] == tokyo_today.date().isoformat() and header_tz1["today"] == tokyo_today.date().isoformat() and _workspace_today_highlight(drv)["active"]
            # F5 之后必须就是 Tokyo 的今天：后面 7b 从这一周出发进入历史周，这里不能用一个"带 WARN 的通过"蒙过去
            if not shows_today:
                _assert_workspace_today(drv, tokyo_today, label="7a Tokyo F5")
            drv.shot("batch3-timezone-tokyo", title=WEEK_TITLE, exact_title=True)
            tz_crash_mid = _check_crashes(drv, run_started_utc, baseline_wer)

            # 7b. 日期变化（切到日期不同的时区，模拟跨午夜 / 手动改时区）。**先**进入历史周，再发生真实日期切换：
            # 之后的每一次采样都必须还是那一周 —— "日期变化把浏览位置拉回今天"必须在这里被抓到，而不是等脚本导航到
            # 历史周之后才比标题。DayChangeWatcher 最长 30s 才轮询一次，所以采满整个等待窗口，不只看切换后的第一眼。
            app_today = drv.guest_today()  # what a fresh process sees now — the app should agree after 7a
            day_tz = _pick_day_change_tz(drv, vm, app_today)
            new_today = day_tz["newDate"]
            _activate(drv, _week(drv)["Hwnd"])
            _click_workspace_control(drv, "WorkspacePrev")
            browsed_before = _workspace_day_state(drv)
            _check(browsed_before["selected"] != app_today.date().isoformat() and not _workspace_today_highlight(drv)["active"], f"previous date remained today: {browsed_before}")
            _set_guest_tz(drv, vm, day_tz["id"])
            t_switch = time.monotonic()
            browsed_samples: list[dict] = []
            while True:
                browsed_samples.append(_workspace_day_state(drv))
                if time.monotonic() - t_switch >= DAY_CHANGE_WAIT_S:
                    break
                time.sleep(2.0)
            moved = [s for s in browsed_samples if s["selected"] != browsed_before["selected"]]
            _check(not moved, f"the date change (-> {day_tz['id']}) moved the browsed historical week {browsed_before} -> {moved[:3]}")
            _check(browsed_samples[-1]["today"] == new_today.date().isoformat(), f"today did not update while browsing: {browsed_samples[-1]}")
            drv.shot("batch3-day-change-browsed", title=WEEK_TITLE, exact_title=True)
            # 「今天」：自切换以来没有发过 F5；按钮应直达新日期所在周
            _activate(drv, _week(drv)["Hwnd"])
            _click_workspace_control(drv, "WorkspaceToday")
            today_btn_evidence = _assert_workspace_today(drv, new_today, label="7b 今天 button")

            # 7c. 还原时区：停在今天所在周、不发任何输入，「今天」必须自行跟上（需求：手动改时区后"今天"更新）。
            # 需要 F5 才更新的方向不记"自动"，而是失败。
            _set_guest_tz(drv, vm, orig_tz)
            restored_today = drv.guest_today()
            restored_is_date_change = restored_today.date() != new_today.date()
            restored_auto_s, restore_via_f5, restored_evidence = _wait_workspace_today(drv, restored_today, "7c restored timezone")
            ps_tz2 = _ps_list(drv)
            _check(len(ps_tz2) == 1 and ps_tz2[0].get("responding") and ps_tz2[0].get("id") == ps_tz0.get("id"), f"CalDesk not healthy after the timezone restore: {ps_tz2}")
            _check(not restore_via_f5, f"今天 did not follow the timezone restore ({day_tz['id']} -> {orig_tz}) within {DAY_CHANGE_WAIT_S}s without F5")

            # 7d. 来程方向同样要有"无输入自动跟随"的直接证据：从今天所在周切到另一个日期不同的时区（保证日期变化）
            day_tz2 = _pick_day_change_tz(drv, vm, restored_today)
            _set_guest_tz(drv, vm, day_tz2["id"])
            auto_after_s, via_f5, day_change_evidence = _wait_workspace_today(drv, day_tz2["newDate"], "7d day change")
            _check(not via_f5, f"今天 did not follow the date change (-> {day_tz2['id']}) within {DAY_CHANGE_WAIT_S}s without F5")
            drv.shot("batch3-day-change", title=WEEK_TITLE, exact_title=True)

            # 7e. 还原到原时区：同样必须自动跟随；之后窗口停在真实的今天
            _set_guest_tz(drv, vm, orig_tz)
            final_today = drv.guest_today()
            final_auto_s, final_via_f5, final_evidence = _wait_workspace_today(drv, final_today, "7e final restore")
            _check(not final_via_f5, f"今天 did not follow the final timezone restore (-> {orig_tz}) within {DAY_CHANGE_WAIT_S}s without F5")
            # 历史周保持浏览位置：停在历史周时刷新（F5）不得跳回今天
            _activate(drv, _week(drv)["Hwnd"])
            _click_workspace_control(drv, "WorkspacePrev")
            browsed = _workspace_day_state(drv)
            _check(browsed["selected"] != final_today.date().isoformat(), f"previous date did not leave today: {browsed}")
            week = _week(drv)
            _activate(drv, week["Hwnd"])
            _req(drv, "key", {"combos": ["f5"], "hwnd": week["Hwnd"], "intervalMs": 50})
            time.sleep(1.5)
            _check(_workspace_day_state(drv) == browsed, f"historical date lost its browse position on refresh: {browsed} -> {_workspace_day_state(drv)}")
            _activate(drv, _week(drv)["Hwnd"])
            _click_workspace_control(drv, "WorkspaceToday")
            today_btn_after_f5_evidence = _assert_workspace_today(drv, final_today, label="7e 今天 button")
            ps_day = _ps_list(drv)
            _check(len(ps_day) == 1 and ps_day[0].get("responding") and ps_day[0].get("id") == ps_tz0.get("id"), f"CalDesk not healthy after the date changes: {ps_day}")
            day_crash = _check_crashes(drv, run_started_utc, baseline_wer)
            day_status = "PASS"
            record(
                "时区切换 / 日期变化（Tokyo + 跨日期时区 + 还原）",
                day_status,
                f"tzutil → {TOKYO_TZ}：F5 后即 Tokyo 当日、进程存活；→ {day_tz['id']}（本地 {day_tz['localNow']}，日期变化）发生在历史日期上：{DAY_CHANGE_WAIT_S}s 内 "
                f"{len(browsed_samples)} 次采样选中日期未变，随后「今天」（期间无 F5）直达新日期；"
                f"→ {day_tz2['id']}（本地 {day_tz2['localNow']}）从今天切换：今天 {auto_after_s}s 内无输入自动更新；"
                f"→ {orig_tz} 还原：{restored_auto_s}s 内自动跟随{'' if restored_is_date_change else '（这一次日期没变，不计作日期变化证据）'}；"
                f"最终还原 {orig_tz}：{final_auto_s}s 内自动跟随；停在历史日期时 F5 不跳回今天",
                headerBefore=header_tz0,
                headerTokyo=header_tz1,
                guestTodayTokyo=tokyo_today.isoformat(),
                tokyoShowsToday=shows_today,
                browsedBeforeDateChange=browsed_before,
                browsedSamples=len(browsed_samples),
                browsedKeptDuringDateChange=not moved,
                dayChangeTimezone=day_tz,
                todayButtonAfterDateChange=today_btn_evidence,
                restoredTimezone=orig_tz,
                restoredIsDateChange=restored_is_date_change,
                restoreAutoAfterS=restored_auto_s,
                restoreViaF5=restore_via_f5,
                restoredEvidence=restored_evidence,
                secondDayChangeTimezone=day_tz2,
                dayChangeAutoAfterS=auto_after_s,
                dayChangeViaF5=via_f5,
                dayChangeEvidence=day_change_evidence,
                finalRestoreAutoAfterS=final_auto_s,
                finalRestoreViaF5=final_via_f5,
                finalRestoreEvidence=final_evidence,
                browsedHeader=browsed,
                todayButtonAfterF5Evidence=today_btn_after_f5_evidence,
                crashChecks=[tz_crash_mid, day_crash],
                note="真实跨午夜无法等待，用日期不同的时区模拟日期变化（DayChangeWatcher 最长 30s 轮询一次）；需要 F5 的方向直接失败，不记自动",
            )
        finally:
            step7_restore_errors: list[BaseException] = []
            try:
                step7_restore_report = _restore_minimized_windows(drv, minimized_blockers)
            except BaseException as ex:
                _annotate_note(ex, "window restore failed in step 7")
                step7_restore_errors.append(ex)
            _resolve_finally_errors(sys.exc_info()[1], step7_restore_errors, "step 7 window restore")
            if step7_restore_report and steps and steps[-1].name.startswith("时区切换"):
                steps[-1].evidence["restoredBlockers"] = step7_restore_report

        # ---------------------------------------------------------------- 8. 性能基线
        runs = []
        for i in range(COLD_STARTS):
            runs.append({"run": i + 1, **_cold_start(drv, exe, owned_caldesk, stop_fn=_stop_owned_caldesk, on_pending=_on_pending_caldesk, on_launch=_on_caldesk_launch)})
        values = [r["elapsedMs"] for r in runs]
        median_ms = statistics.median(values)
        perf["coldStart"] = {
            "runsMs": values,
            "hostRunsMs": [r["hostElapsedMs"] for r in runs],
            "minMs": min(values),
            "medianMs": median_ms,
            "maxMs": max(values),
            "targetMs": COLD_START_TARGET_MS,
        }
        cold_status = "PASS" if median_ms <= COLD_START_TARGET_MS else "WARN"
        record(
            f"性能基线：{COLD_STARTS} 次冷启动",
            cold_status,
            f"launch→可见窗口 min/median/max = {min(values)}/{median_ms}/{max(values)} ms（{values}；目标 ≤{COLD_START_TARGET_MS} ms；超标由 Batch 5 处理）",
            **perf["coldStart"],
        )
        drv.wait_sync_idle(timeout=30)
        time.sleep(IDLE_SETTLE_S)
        samples = [_idle_sample(drv)]
        for _ in range(IDLE_SAMPLES_AFTER_SETTLE):
            time.sleep(IDLE_INTERVAL_S)
            samples.append(_idle_sample(drv))
        idle = _idle_metrics(samples)
        perf["idle"] = {"samples": samples, **idle}
        idle_problems = []
        if idle["cpuPercentAvg"] >= 5.0:
            idle_problems.append(f"idle CPU {idle['cpuPercentAvg']}% ≥ 5%")
        if idle["privateMBDelta"] > 48:
            idle_problems.append(f"private memory grew {idle['privateMBDelta']} MB")
        if idle["workingSetMBDelta"] > 96:
            idle_problems.append(f"working set grew {idle['workingSetMBDelta']} MB")
        if idle["privateSlopeMBPerMin"] >= 1.0:
            idle_problems.append(f"private memory slope {idle['privateSlopeMBPerMin']} MB/min looks unbounded")
        if abs(idle["handlesDelta"]) > 500:
            idle_problems.append(f"handles changed by {idle['handlesDelta']}")
        if abs(idle["threadsDelta"]) > 20:
            idle_problems.append(f"threads changed by {idle['threadsDelta']}")
        if not idle["allResponding"]:
            idle_problems.append("process stopped responding during idle")
        _check(not idle_problems, "5-minute idle monitoring failed: " + "; ".join(idle_problems))
        idle_crash = _check_crashes(drv, run_started_utc, baseline_wer)  # zero new Event Log crashes / WER during the window
        record(
            "性能基线：5 分钟空闲监测",
            "PASS",
            f"{idle['windowSeconds']}s 内 CPU 均值 {idle['cpuPercentAvg']}%（峰值区间 {idle['cpuPercentMaxInterval']}%），私有内存 Δ{idle['privateMBDelta']} MB，"
            f"工作集 Δ{idle['workingSetMBDelta']} MB，句柄 Δ{idle['handlesDelta']}，线程 Δ{idle['threadsDelta']}，始终响应；期间崩溃/WER=0",
            **perf["idle"],
            crashCheck=idle_crash,
        )

        crash = _check_crashes(drv, run_started_utc, baseline_wer)
        record("零崩溃与 WER 报告", "PASS", f"本轮起新增 Application Crash=0 / WER=0（基线 WER={len(baseline_wer)}）", **crash)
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
        notes = getattr(exc, "__notes__", None) or []
        parts = [f"{type(exc).__name__}: {exc}", *notes]
        error_message = _redact(" | ".join(parts), resolved_host)
        pending_fatal = ScenarioFailure(error_message)
        for note in notes:
            _annotate_note(pending_fatal, note)
        if lock_acquired:
            # Only a VM this run already holds the lock on is asked for a screenshot, and a run that was refused before
            # it took the desktop over asks read-only: its requests must neither update nor start the agent.
            with _agent_maintenance_paused(vm, unless_=desktop_taken_over):
                try:
                    drv.desktop_shot("batch3-failure-diag")
                except (Exception, SystemExit):
                    pass
    finally:
        if error_message is not None and lock_acquired:
            # The desktop as the batch left it, before any teardown restores or hides anything. The screenshot taken
            # above shows it; this is the same state as text, so the report can carry and diff it.
            with _agent_maintenance_paused(vm, unless_=desktop_taken_over):
                try:
                    prompts_at_failure = drv.system_prompts()
                except (Exception, SystemExit):
                    prompts_at_failure = None
                failure_context = {"systemPrompts": prompts_at_failure, "visibleWindows": _visible_desktop(drv)}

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
            teardown_log.append({"label": label, "error": msg})
            try:
                print(f"ERROR: {msg}", file=sys.stderr)
            except OSError:
                pass

        # 0a. Batch-owned z-order marker windows (Step 3 normally destroys its own; retry leftovers here).
        if desktop_taken_over:
            try:
                leftover_markers = _destroy_all_zrefs(drv)
                if leftover_markers:
                    teardown_log.append({"label": "DestroyZOrderMarkers", "markers": leftover_markers})
                bad_markers = [m for m in leftover_markers if m.get("error")]
                if bad_markers:
                    raise ScenarioFailure(f"z-order marker cleanup failed: {bad_markers}")
            except BaseException as ex:
                _record_teardown("ZOrderMarkerCleanupFailed", ex)

        # 0b. Tray overflow flyout: only the one this run may have left open (the preflight toggles it, the tray steps
        #     leave it open). It is closed and verified - and nothing is clicked while a system prompt owns the desktop.
        if flyout_touched:
            try:
                teardown_log.append(_close_tray_flyout(drv))
            except BaseException as ex:  # noqa: BLE001 - a tidy-up must not hide the real outcome of the batch
                _record_teardown("CloseTrayOverflowFailed", ex)

        # 0. Minimized desktop windows (Step 3 normally restores them; retry leftovers here).
        try:
            if desktop_taken_over and minimized_blockers:
                restored_wins = _restore_minimized_windows(drv, minimized_blockers)
                teardown_log.append({"label": "RestoreWindows", "count": len(restored_wins)})
        except BaseException as ex:
            _record_teardown("WindowRestoreFailed", ex)

        # 1. Notepad: ONLY what this batch verifiably owns (tracked pids or a shared tab still titled with our token);
        #    pre-existing user Notepads are never touched - and the run only counts as clean when they are exactly as
        #    they were (same pids alive, same windows, same show state and position). Also remove our private %TEMP%
        #    victim directory.
        try:
            if desktop_taken_over:
                if notepad_pids or (
                    notepad_info and (notepad_info.get("shared") or notepad_info.get("hwnd") or notepad_info.get("victimToken"))
                ):
                    rel = _release_notepad(drv, notepad_pids, notepad_info, preexisting_notepad, victim_token=victim_token)
                    teardown_log.append({"label": "ReleaseNotepad", **rel})
                if (
                    victim_dir is not None
                    and not notepad_pids
                    and (not notepad_info or not notepad_info.get("shared") or not notepad_info.get("sharedTabClosed"))
                    and not _victim_file_still_referenced(
                        drv,
                        victim_token,
                        set((notepad_info or {}).get("preexistingHwnds") or ()),
                        preexisting_notepad,
                    )
                ):
                    gone = _last_line(
                        drv.desktop_eval(
                            f"Remove-Item -LiteralPath {_psq(victim_dir)} -Recurse -Force -ErrorAction SilentlyContinue; "
                            f"Test-Path -LiteralPath {_psq(victim_dir)}"
                        )
                    ).lower()
                    _check(gone == "false", f"victim directory still exists: {victim_dir}")
                    victim_dir = None
                    victim_file = None
                teardown_log.append(
                    _preexisting_notepad_check(drv, preexisting_notepad, preexisting_notepad_state)
                )
        except BaseException as ex:
            _record_teardown("KillNotepadFailed", ex)

        # 1b. The guest's system theme. The theme step puts it back in its own finally; this proves it against the
        #     preflight's record on every exit (including one between the registry write and that finally).
        try:
            if theme0 is not None:
                teardown_log.append({"label": "SystemTheme", **_restore_system_theme(drv, theme0)})
        except BaseException as ex:
            _record_teardown("ThemeRestoreFailed", ex)

        # 2. Guest timezone (always restore, even when the switch step died half-way through a switch).
        try:
            if orig_tz and _guest_tz_id(drv, vm) != orig_tz:
                _set_guest_tz(drv, vm, orig_tz)
        except BaseException as ex:
            _record_teardown("TimezoneRestoreFailed", ex)

        # 3. Explorer shell (the batch restarted it, or it was healthy at the start and is gone now — restore either way).
        try:
            if (explorer_restarted or explorer_was_ready) and not _explorer_ready(drv):
                _launch_explorer(drv)
                deadline = time.monotonic() + 30
                while time.monotonic() < deadline and not _explorer_ready(drv):
                    time.sleep(1.0)
                _check(_explorer_ready(drv), "explorer.exe / Shell_TrayWnd not back after restart attempt")
        except BaseException as ex:
            _record_teardown("ExplorerRestoreFailed", ex)

        # 4. Temp copy with the space-containing path (normally removed by the step's own finally).
        try:
            if space_dir is not None:
                _stop_owned_caldesk()
                drv.desktop_eval(f"Remove-Item -LiteralPath {_psq(space_dir)} -Recurse -Force -ErrorAction SilentlyContinue")
                left = _last_line(drv.desktop_eval(f"Test-Path -LiteralPath {_psq(space_dir)}")).lower()
                _check(left == "false", f"temp copy directory still exists: {space_dir}")
                space_dir = None
        except BaseException as ex:
            _record_teardown("SpaceDirCleanupFailed", ex)

        # 5. Stop only batch-owned CalDesk PIDs/paths (verified remaining == 0), then restore the user's AppData /
        #    Credential Manager / Run key — before the server goes away. Any external CalDesk instance is never killed
        #    or overwritten, and the verified backup stays preserved on disk.
        if backup_info is not None:
            caldesk_stopped = False
            try:
                caldesk_stopped = _stop_owned_caldesk()
                if not caldesk_stopped:
                    _record_teardown(
                        "RestoreSkippedExternalCalDeskRunning",
                        RuntimeError(
                            "refusing to stop or overwrite an external CalDesk instance not started by this batch"
                        ),
                    )
            except BaseException as ex:
                _record_teardown("KillCalDeskFailed", ex)

            if not caldesk_stopped:
                _record_teardown(
                    "RestoreSkippedCalDeskRunning",
                    RuntimeError("refusing to restore AppData / Credential Manager while CalDesk is still running"),
                )
            else:
                if error_message is not None:
                    # CalDesk is stopped and its log is still the one this run wrote: keep the tail before the restore
                    # below puts the user's app data back.
                    teardown_log.append({"label": "CalDeskLogTail", **_save_caldesk_log_tail(drv, artifacts_dir)})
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

        try:
            final_tz = _guest_tz_id(drv, vm) if orig_tz else None  # evidence only: a mismatch was already recorded above
        except BaseException:
            final_tz = None
        report_path = artifacts_dir / "batch3-report.json"
        report = _scrub(
            {
                "batch": 3,
                "status": "PASS" if overall_ok else "FAIL",
                "error": error_message,
                "timestamp": datetime.now().isoformat(),
                "run_started_utc": run_started_utc.isoformat() if run_started_utc else None,
                "baseline_wer": sorted(baseline_wer),
                "original_timezone": orig_tz,
                "final_timezone": final_tz,
                "perf": perf,
                "warn_count": warn_count,
                "build": build,
                "failure_context": failure_context,
                "teardown": teardown_log,
                "steps": [{"name": s.name, "status": s.status, "detail": s.detail, "evidence": s.evidence} for s in steps],
            },
            resolved_host,
        )
        try:
            report_path.write_text(json.dumps(report, ensure_ascii=False, indent=2, default=str), encoding="utf-8")
        except BaseException as ex:
            _record_teardown("ReportWriteFailed", ex)

        if isinstance(pending_fatal, SystemExit) and pending_fatal.code in (None, 0) and not overall_ok:
            raise ScenarioFailure(error_message or "Batch 3 failed during teardown") from None
        if isinstance(pending_fatal, (KeyboardInterrupt, SystemExit)):
            raise pending_fatal
        if pending_fatal is not None:
            raise pending_fatal from None
        if restore_err is not None or not overall_ok:
            raise ScenarioFailure(error_message or restore_err or "Batch 3 failed")
        try:
            print(f"\n第三批实机端到端验收完成（{len(steps)} 项，PASS {len(steps) - warn_count} / WARN {warn_count}），报告：{report_path}")
        except OSError:
            pass


_SYSTEM_THEME_KEY = r"HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"
# What Windows itself broadcasts when the user switches the app theme in Settings: every top-level window gets
# WM_SETTINGCHANGE with lParam "ImmersiveColorSet". Avalonia's windows re-read the system colours on that message.
_THEME_BROADCAST_PS = (
    "if (-not ('WvmThemeBroadcast' -as [type])) { Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; "
    "public static class WvmThemeBroadcast { [DllImport(\"user32.dll\", CharSet = CharSet.Unicode)] "
    "public static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, string l, uint f, uint t, out IntPtr r); }' }; "
    "$r = [IntPtr]::Zero; "
    "[void][WvmThemeBroadcast]::SendMessageTimeout([IntPtr]0xffff, 0x001A, [IntPtr]::Zero, 'ImmersiveColorSet', 2, 2000, [ref]$r); 'sent'"
)


def _apps_use_light_theme(drv: CalDeskVmDriver) -> str:
    """``"1"``/``"0"`` = the guest's app theme (HKCU ...\\Personalize\\AppsUseLightTheme); ``""`` = value absent (Windows default: light).

    The path is a provider path (``HKCU:\\``). Without the colon PowerShell reads it relative to the current directory
    and every lookup silently comes back empty."""
    return _last_line(
        drv.desktop_eval(
            "$ErrorActionPreference = 'Stop'; "
            f"if (-not (Test-Path -Path '{_SYSTEM_THEME_KEY}')) {{ 'ABSENT' }} else {{ "
            f"$v = (Get-ItemProperty -Path '{_SYSTEM_THEME_KEY}' -Name 'AppsUseLightTheme' -ErrorAction SilentlyContinue).AppsUseLightTheme; "
            "if ($null -eq $v) { 'ABSENT' } else { [string]$v } }"
        )
    ).strip().replace("ABSENT", "")


def _theme_value_state(drv: CalDeskVmDriver) -> dict:
    """The guest's app theme exactly as it is right now: whether the ``Personalize`` key and its ``AppsUseLightTheme``
    value exist, and the value (``"1"``/``"0"``).

    A restore has to bring all three back, and a write is only proven by reading them again. "The value is absent" and
    "the key never existed" are different states: removing the key of a profile that had it would delete the user's
    other theme settings."""
    out = drv.desktop_eval(
        "$ErrorActionPreference = 'Stop'; "
        f"$k = Get-Item -Path '{_SYSTEM_THEME_KEY}' -ErrorAction SilentlyContinue; "
        "if (-not $k) { 'KEY=absent' } else { 'KEY=present'; $v = $k.GetValue('AppsUseLightTheme', $null); "
        "if ($null -eq $v) { 'VALUE=absent' } else { 'VALUE=' + $v } }"
    )
    key_present = "KEY=present" in out
    m = re.search(r"^VALUE=(\S+)\s*$", out, re.M)
    value_exists = key_present and m is not None and m.group(1) != "absent"
    value = m.group(1) if value_exists else ""
    # The script always says whether the key exists; a reply without exactly one of the two lines is no reading at all
    # (an empty reply read as "the key never existed" would let the restore delete a key the user does have).
    _check(
        ("KEY=absent" in out) != key_present and (not key_present or m is not None) and value in ("", "0", "1"),
        f"the guest's system theme state could not be read: {out!r}",
    )
    return {"keyExists": key_present, "valueExists": value_exists, "value": value}


def _theme_state_matches(observed: dict, wanted: dict) -> bool:
    """The same value (or the same absence) in a key that is exactly as it was: one that existed must still exist, one
    that this run created must have gone again - a leftover key is reported, not tolerated."""
    return observed == wanted


def _set_system_theme(drv: CalDeskVmDriver, light: bool | None, *, remove_key_if_empty: bool = False) -> None:
    """Switch the guest's app theme the way the Settings app does (registry value + WM_SETTINGCHANGE broadcast).

    ``light=None`` removes the value again, which restores the "absent = light" state a fresh profile has. The key is
    removed as well - only with ``remove_key_if_empty``, i.e. when it did not exist before this run created it - and
    only once it is empty. Raises when the read-back differs: a write that did not take must not look like a switch."""
    if light is None:
        change = (
            f"Remove-ItemProperty -Path '{_SYSTEM_THEME_KEY}' -Name 'AppsUseLightTheme' -ErrorAction SilentlyContinue; "
            + (
                f"$k = Get-Item -Path '{_SYSTEM_THEME_KEY}' -ErrorAction SilentlyContinue; "
                "if ($k -and $k.ValueCount -eq 0 -and $k.SubKeyCount -eq 0) { Remove-Item -LiteralPath $k.PSPath -Force -ErrorAction SilentlyContinue }; "
                if remove_key_if_empty
                else ""
            )
            + "'done'"
        )
    else:
        change = (
            f"$ErrorActionPreference = 'Stop'; if (-not (Test-Path -Path '{_SYSTEM_THEME_KEY}')) "
            f"{{ New-Item -Path '{_SYSTEM_THEME_KEY}' -Force | Out-Null }}; "
            f"New-ItemProperty -Path '{_SYSTEM_THEME_KEY}' -Name 'AppsUseLightTheme' -Value {1 if light else 0} "
            "-PropertyType DWord -Force | Out-Null; 'done'"
        )
    drv.desktop_eval(change + "; " + _THEME_BROADCAST_PS)
    got = _theme_value_state(drv)
    want = {"keyExists": True, "valueExists": light is not None, "value": "" if light is None else ("1" if light else "0")}
    _check(got["valueExists"] == want["valueExists"] and got["value"] == want["value"], f"system theme switch did not take: AppsUseLightTheme state read back {got}, wanted {want}")


def _restore_system_theme(drv: CalDeskVmDriver, theme0: dict) -> dict:
    """Put the guest's theme back exactly as ``theme0`` (read by :func:`_theme_value_state`) found it, and prove it.

    Returns the evidence entry. Raises ``ScenarioFailure`` when the state after the restore still differs - a theme
    left flipped is user-visible on every window of the desktop, so "best effort" is not enough."""
    now = _theme_value_state(drv)
    if _theme_state_matches(now, theme0):
        return {"state": now, "changed": False}
    _set_system_theme(drv, None if not theme0["valueExists"] else theme0["value"] == "1", remove_key_if_empty=not theme0["keyExists"])
    now = _theme_value_state(drv)
    _check(_theme_state_matches(now, theme0), f"the guest's system theme is not as the preflight found it: now {now}, was {theme0}")
    return {"state": now, "changed": True}


@contextmanager
def _system_theme_flipped(drv: CalDeskVmDriver, theme0: dict, light: bool):
    """Flip the guest's app theme for the checks inside the ``with`` and put it back on every exit.

    The first registry write is inside this protection: a switch whose write succeeded but whose read-back failed (lost
    agent reply, timeout) has still flipped the user's desktop and is still put back. ``theme0`` is the preflight's
    record (:func:`_theme_value_state`). Yields a dict that receives the restore's evidence entry under ``"restore"``.
    A failed restore never hides what the checks inside the block died of - it is attached to that exception as a note
    (and the final teardown proves the theme again) - and is raised when the block itself did not fail."""
    session: dict = {"restore": None}
    errors: list[BaseException] = []
    try:
        _set_system_theme(drv, light)
        yield session
    finally:
        # The guest's theme is user state: put it back exactly as it was (absent key/value included) even on failure.
        try:
            session["restore"] = _restore_system_theme(drv, theme0)
        except Exception as ex:  # resolved against an in-flight failure right below; the teardown proves the theme again
            errors.append(ex)
        _resolve_finally_errors(sys.exc_info()[1], errors, "system theme restore")


def _workspace_font_metrics(drv: CalDeskVmDriver) -> dict:
    win = _week(drv)
    items = drv.uia(title=WEEK_TITLE, exact_title=True, limit=500)
    texts = [item for item in items if item.get("controlType") == "Text" and item.get("rect")
             and not item.get("isOffscreen") and (item.get("name") or "").strip()]
    seed = [int(item["rect"]["height"]) for item in texts if "CalTest AllDay Today" in item["name"]]
    _check(bool(seed), f"seeded event text not visible for font measurement: {[item.get('name') for item in texts]}")
    return {"windowSize": [win["Width"], win["Height"]], "seedTextH": round(statistics.median(seed), 1),
            "textHeightSum": sum(int(item["rect"]["height"]) for item in texts), "visibleTexts": len(texts)}


def _month_metrics(drv: CalDeskVmDriver) -> dict:
    """Layout metrics of the Month window that scale with the font tier: day-cell heights, the large date text, the
    bottom day-detail panel (its min/max height is recomputed from FontBody on every S/M/L change) and the text inside it."""
    win = _month(drv)
    items = drv.uia(title=MONTH_TITLE, exact_title=True, limit=400)
    day_re = re.compile(r"^\d{4}年\d{1,2}月\d{1,2}日$")
    cells = [int(it["rect"]["height"]) for it in items if it.get("controlType") == "Button" and day_re.match((it.get("name") or "").strip()) and it.get("rect")]
    text_rects = [int(it["rect"]["height"]) for it in items if it.get("controlType") == "Text" and it.get("rect")]
    big = [h for h in text_rects if h >= 22]
    panes = [
        it["rect"] for it in items
        if it.get("controlType") == "Pane" and it.get("rect") and it["rect"]["width"] >= 200 and it["rect"]["height"] >= 40
    ]
    detail = max(panes, key=lambda r: r["y"]) if panes else None
    detail_texts = [
        int(it["rect"]["height"]) for it in items
        if it.get("controlType") == "Text" and it.get("rect") and detail
        and detail["y"] <= it["rect"]["y"] < detail["y"] + detail["height"]
    ]
    return {
        "items": len(items),
        "windowSize": [win["Width"], win["Height"]],
        "dayCells": len(cells),
        "dayCellH": round(statistics.median(cells), 1) if cells else 0,
        "bigTextH": round(statistics.median(big), 1) if big else 0,
        "textHeightSum": sum(text_rects),
        "textHeights": sorted(set(text_rects))[-8:],
        "detailPanelH": detail["height"] if detail else 0,
        "detailTextH": round(statistics.median(detail_texts), 1) if detail_texts else 0,
        "detailTexts": len(detail_texts),
    }


if __name__ == "__main__":  # pragma: no cover - manual smoke: python3 tools/winvm_batch3.py
    print(__doc__)
