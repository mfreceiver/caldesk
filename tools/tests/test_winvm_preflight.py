"""Regression tests for the pre-flight guards of ``winvm_batch3`` (stdlib ``unittest``, no VM needed).

All of them exist because of one morning on the Win11 VM (2026-12-08):

* five passing full runs had judged a ``CalDesk.exe`` built two days earlier. ``scenario`` runs whatever is installed,
  ``install`` pushes ``release/CalDesk.exe`` as-is whenever that file exists, and nothing compared the two.
* the next run died in step 2 with "Timed out waiting for UIA element: CalDesk tray icon" while another session was launching a
  network app on the same VM and Windows had put its firewall question in the middle of the desktop. The first version of the
  guard that should have refused to start looked for that question among the top-level windows and, re-tested on the real
  desktop at 22:01 with the question visibly up, reported "no system prompt": the dialog is not a top-level window.
* the next night the taskbar tray overflow flyout window was minimized. The chevron then painted nothing, UIA still listed
  the CalDesk icon with its rectangle, ``tray_overflow_open`` said "open" for every hidden flyout, and the tool right-clicked
  the wallpaper - leaving a desktop context menu standing - or timed out three steps of evidence away from the cause.

The rows below are what the agent reported for that desktop (class, title, size, window style and the reply shape are the
real ones).

Run: ``python3 -m unittest discover -s tools/tests -p "test_*.py"`` (also step 3 of ``scripts/check.sh``).
"""
from __future__ import annotations

import hashlib
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))  # tools/

import winvm_batch3 as b3  # noqa: E402
import winvm_scenarios as wvm  # noqa: E402
from winvm import WvmError, need  # noqa: E402
from winvm_scenarios import CalDeskVmDriver, ScenarioFailure  # noqa: E402

# 2026-12-08 22:01, firewall question visibly standing in the middle of the desktop (screenshot taken the same second).
PROMPT_PLACEHOLDER = {  # the only thing window enumeration shows for it - with the question up AND after it is answered
    "Hwnd": 0x30128, "Pid": 9724, "Process": "PickerHost", "Title": "Windows Security",
    "Class": "Shell_SystemDialogProxy", "Left": 0, "Top": 0, "Width": 0, "Height": 0,
    "Minimized": False, "Foreground": False, "Topmost": False,
}
FIREWALL_DIALOG = {  # the agent's ``fg`` reply in that second: the question itself owns the foreground
    "Hwnd": 0x4EE0EC, "Pid": 9724, "Process": "PickerHost", "Title": "Windows Security",
    "Class": "Shell_SystemDialog", "Left": 731, "Top": 307, "Width": 458, "Height": 417,
    "Minimized": False, "Foreground": True, "Topmost": True,
}
DESKTOP_FOREGROUND = {  # the plain desktop: what ``fg`` reports when nothing else has the keyboard
    "Hwnd": 0x10010, "Pid": 3944, "Process": "explorer", "Title": "Program Manager", "Class": "Progman",
    "Left": 0, "Top": 0, "Width": 1920, "Height": 1080, "Minimized": False, "Foreground": True,
}
USER_NOTEPAD = {
    "Hwnd": 0x1301DA, "Pid": 10200, "Process": "Notepad", "Title": "Untitled - Notepad",
    "Class": "Notepad", "Minimized": False, "Foreground": False,
}
OVERFLOW_CLASS = "TopLevelWindowForOverflowXamlIsland"
# Explorer's tray overflow flyout window as the agent listed it on the Win11 VM (2026-12-09 02:21), in its three states.
OVERFLOW_CLOSED = {  # flyout closed: the window stays alive, hidden and NOT minimized (0x84000000 has no WS_VISIBLE)
    "Hwnd": 0x5400EC, "Pid": 3944, "Process": "explorer", "Title": "System tray overflow window.",
    "Class": OVERFLOW_CLASS, "Left": 1661, "Top": 958, "Width": 114, "Height": 74,
    "Minimized": False, "Foreground": False, "Style": 0x84000000, "ExStyle": 0x200088,
}
OVERFLOW_OPEN = {**OVERFLOW_CLOSED, "Style": 0x94000000, "Foreground": True}  # WS_VISIBLE set: painted on screen
OVERFLOW_STUCK = {  # minimized while shown (SW_MINIMIZE reproduces it): WS_MINIMIZE set, the 160x28 iconic placeholder
    **OVERFLOW_CLOSED, "Left": 0, "Top": 1004, "Width": 160, "Height": 28, "Minimized": True, "Style": 0xA4000000,
}
FLYOUT_HWND = OVERFLOW_CLOSED["Hwnd"]
REPAIR = f"repair-tray-overflow({FLYOUT_HWND})"  # how the fake below labels the single repair-tray-overflow command
# Real Win11 VM measurements (2026-12-11) for the ``repair-tray-overflow`` contract.
MEASURED_OVERFLOW_STUCK = {  # real ``windows`` row when minimized while shown: 3019898880 = 0xB4000000 (WS_VISIBLE | WS_MINIMIZE)
    "Hwnd": 852596, "Class": OVERFLOW_CLASS, "Pid": 6584, "Process": "explorer",
    "Minimized": True, "Style": 3019898880,
}
MEASURED_REPAIR_OK = {  # real success reply from ``repair-tray-overflow``
    "ok": True,
    "data": {
        "refused": False, "touched": True, "hwnd": 852596, "class": OVERFLOW_CLASS,
        "pid": 6584, "process": "explorer", "wasMinimized": True, "wasVisible": True,
        "restored": True, "how": "escape-sendinput", "closed": True,
        "final": {"exists": True, "minimized": False, "visible": False},
        "foreground": {"Hwnd": 65746, "Pid": 6584, "Process": "explorer", "Title": "", "Class": "Shell_TrayWnd"},
    },
}
MEASURED_REPAIR_REFUSED = {  # real refusal reply when window identity changed; nothing was touched (``actual`` is None if gone)
    "ok": True,
    "data": {
        "refused": True, "reason": "identity-changed",
        "expected": {"hwnd": 65746, "pid": 12345, "class": "Shell_TrayWnd", "process": "explorer"},
        "actual": {"Hwnd": 65746, "Pid": 6584, "Process": "explorer", "Class": "Shell_TrayWnd"},
        "touched": False,
    },
}
MEASURED_REPAIR_BAD_ARGS = {  # real error envelope when ``repair-tray-overflow`` rejects bad arguments
    "ok": False,
    "error": "COMMAND_FAILED",
    "detail": "repair-tray-overflow: invalid hwnd 'abc'",
}
TASKBAR_ROOT = {  # hit windows of the tray area (explorer.exe, as the 2026-12-11 measurements list it)
    "Hwnd": 0x1005A, "Pid": OVERFLOW_CLOSED["Pid"], "Process": "explorer", "Title": "", "Class": "Shell_TrayWnd",
    "Left": 0, "Top": 1032, "Width": 1920, "Height": 48, "Minimized": False,
}
TRAY_NOTIFY = {
    "Hwnd": 0x1005C, "Pid": OVERFLOW_CLOSED["Pid"], "Process": "explorer", "Title": "", "Class": "TrayNotifyWnd",
    "Left": 1663, "Top": 1032, "Width": 257, "Height": 48, "Minimized": False,
}
FLYOUT_HIT = {
    "Hwnd": OVERFLOW_CLOSED["Hwnd"], "Pid": OVERFLOW_CLOSED["Pid"], "Process": "explorer",
    "Title": OVERFLOW_CLOSED["Title"], "Class": OVERFLOW_CLASS,
    "Left": 1661, "Top": 958, "Width": 114, "Height": 74, "Minimized": False,
}
CHEVRON = {  # leftmost SystemTrayIcon button: the tray overflow chevron
    "automationId": "SystemTrayIcon", "controlType": "Button",
    "rect": {"x": 1702, "y": 1032, "width": 32, "height": 48, "cx": 1718, "cy": 1056}, "isOffscreen": False,
}
CHEVRON_CLICK = f"click({CHEVRON['rect']['cx']},{CHEVRON['rect']['cy']})"
CALDESK_ICON = {  # in the overflow flyout, above the taskbar
    "automationId": "CalDesk", "controlType": "Button", "name": "CalDesk",
    "rect": {"x": 1678, "y": 975, "width": 40, "height": 40, "cx": 1698, "cy": 995}, "isOffscreen": False,
}
PROMOTED_ICON = {  # dragged onto the taskbar's own icon row: on screen without any flyout
    **CALDESK_ICON, "rect": {"x": 1650, "y": 1032, "width": 32, "height": 48, "cx": 1666, "cy": 1056},
}
INSTALLED_EXE = r"C:\CalDesk\CalDesk.exe"
OLD_SHA = "7ddedcaaebaa9b17" * 4  # 64 hex characters; stands for the 2026-12-06 build that was still installed


class _Vm:
    """Stands in for the agent: answers ``windows`` / ``uia`` / ``fg`` / ``repair-tray-overflow`` from canned rows - in
    the agent's real reply shape ``{"ok": True, "data": ...}`` - and moves the tray overflow flyout the way the real
    desktop did:

    * a click on the chevron toggles the flyout's visible flag - unless a system prompt owns the foreground (the real
      desktop then shows nothing at all) or the flyout is minimized (it never shows);
    * ``repair-tray-overflow`` checks ``hwnd`` / ``pid`` / ``class`` / ``process`` against the desktop window and, when
      they match and ``ignore_restore`` is false, clears ``Minimized`` and ``WS_VISIBLE`` in one call (unless overridden
      by queued raw envelopes in ``repair_replies``);
    * ``escape`` closes the flyout only while the flyout window is the foreground one.

    Unless ``phantom_icon`` is set, UIA lists a CalDesk icon that sits above the taskbar only while the flyout is
    visible (what really happened with the phantom icon is the point of the tests that set it). Every click, key and
    ``repair-tray-overflow`` call is recorded in ``actions``, every eval script in ``eval_scripts``; ``chevron_dead``
    models a chevron whose clicks change nothing, ``ignore_restore`` a window that stays minimized."""

    def __init__(self, windows: list[dict] | None = None, uia_items: list[dict] | None = None,
                 foreground: dict | None = None, *, phantom_icon: bool = False) -> None:
        self._windows = [dict(w) for w in (windows or [])]
        self._uia_items = uia_items or []
        self._foreground = foreground
        self.phantom_icon = phantom_icon
        self.chevron_dead = False
        self.ignore_restore = False
        self.repair_replies: list[dict] = []
        self.requests: list[tuple[str, dict]] = []
        self.actions: list[str] = []
        self.eval_scripts: list[str] = []

    def _flyout(self) -> list[dict]:
        return [w for w in self._windows if w.get("Class") == OVERFLOW_CLASS]

    def set_windows(self, *rows: dict) -> None:
        """Replace the desktop's windows with copies of ``rows``: the fake edits window rows in place, and a test that
        handed in the module-level rows themselves would corrupt them for every test that runs after it."""
        self._windows = [dict(w) for w in rows]

    def _flyout_visible(self) -> bool:
        return any(not w.get("Minimized") and (int(w.get("Style") or 0) & wvm.WS_VISIBLE) for w in self._flyout())

    def request(self, cmd: str, args: dict | None = None, timeout=None, retry: bool = True) -> dict:
        args = dict(args or {})
        self.requests.append((cmd, args))
        if cmd == "windows":
            return {"ok": True, "data": {"windows": [dict(w) for w in self._windows]}}
        if cmd == "uia":
            fields = {"name": "name", "automationId": "automationId", "controlType": "controlType"}
            items = [dict(it) for it in self._uia_items
                     if all(it.get(f) == args[k] for k, f in fields.items() if args.get(k) is not None)]
            if not self.phantom_icon:
                in_taskbar_row = wvm._in_taskbar_row  # an icon on the taskbar's own row needs no flyout
                items = [it for it in items if it.get("automationId") != "CalDesk" or self._flyout_visible()
                         or in_taskbar_row(it, CHEVRON)]
            return {"ok": True, "data": {"items": items}}
        if cmd == "click":
            self.actions.append(f"click({args.get('x')},{args.get('y')})")
            at_chevron = (args.get("x"), args.get("y")) == (CHEVRON["rect"]["cx"], CHEVRON["rect"]["cy"])
            prompt_up = (self._foreground or {}).get("Class") == FIREWALL_DIALOG["Class"]
            if at_chevron and not self.chevron_dead and not prompt_up:
                for w in self._flyout():
                    w["Style"] ^= wvm.WS_VISIBLE
            # The agent's reply to a guarded click names the hit window it verified (measured 2026-12-11); a bare
            # ``{"ok": True}`` is what an agent that ignored the guards answers, and the driver refuses that.
            root, direct = (TASKBAR_ROOT, TRAY_NOTIFY) if at_chevron else (FLYOUT_HIT, FLYOUT_HIT)
            return {
                "ok": True,
                "data": {
                    "mode": "sendinput",
                    "cursor": [args.get("x"), args.get("y")],
                    "actualHit": {
                        "point": {"x": args.get("x"), "y": args.get("y")},
                        "root": dict(root),
                        "direct": dict(direct),
                    },
                    "foreground": dict(self._foreground) if self._foreground else None,
                },
            }
        if cmd == "repair-tray-overflow":
            self.actions.append(f"repair-tray-overflow({args.get('hwnd')})")
            if self.repair_replies:
                reply = dict(self.repair_replies.pop(0))
                data = reply.get("data") if reply.get("ok") and isinstance(reply.get("data"), dict) else None
                if data is not None and not data.get("refused") and data.get("closed") is True:
                    final = data.get("final") if isinstance(data.get("final"), dict) else {}
                    if not final.get("minimized") and not self.ignore_restore:
                        for w in self._windows:
                            if int(w.get("Hwnd") or 0) == int(args.get("hwnd") or 0):
                                w["Minimized"] = False
                                if final.get("visible") is True:
                                    w["Style"] = int(w.get("Style") or 0) | wvm.WS_VISIBLE
                                else:
                                    w["Style"] = int(w.get("Style") or 0) & ~wvm.WS_VISIBLE
                    if isinstance(data.get("foreground"), dict):
                        self._foreground = dict(data["foreground"])
                return reply
            for key in ("hwnd", "pid"):
                val = args.get(key)
                if isinstance(val, bool) or not isinstance(val, int) or val <= 0:
                    return {
                        "ok": False,
                        "error": "COMMAND_FAILED",
                        "detail": f"repair-tray-overflow requires a positive integer {key}",
                    }
            for key in ("class", "process"):
                val = args.get(key)
                if not isinstance(val, str) or not val.strip():
                    return {
                        "ok": False,
                        "error": "COMMAND_FAILED",
                        "detail": f"repair-tray-overflow requires a non-empty string {key}",
                    }
            target = next((w for w in self._windows if int(w.get("Hwnd") or 0) == args["hwnd"]), None)
            matched = (
                target is not None
                and str(target.get("Class") or "") == args["class"]
                and int(target.get("Pid") or 0) == args["pid"]
                and str(target.get("Process") or "").lower() == args["process"].lower()
            )
            if not matched:
                return {
                    "ok": True,
                    "data": {
                        "refused": True,
                        "reason": "identity-changed",
                        "expected": dict(args),
                        "actual": dict(target) if target is not None else None,
                        "touched": False,
                    },
                }
            was_minimized = bool(target.get("Minimized"))
            was_visible = bool(int(target.get("Style") or 0) & wvm.WS_VISIBLE)
            if self.ignore_restore:
                target["Style"] = int(target.get("Style") or 0) & ~wvm.WS_VISIBLE
                return {
                    "ok": True,
                    "data": {
                        "refused": False, "touched": True, "hwnd": args["hwnd"], "class": args["class"],
                        "pid": args["pid"], "process": args["process"],
                        "wasMinimized": was_minimized, "wasVisible": was_visible,
                        "restored": False, "how": "sw-hide", "closed": False,  # still minimized: not closed
                        "final": {"exists": True, "minimized": True, "visible": False},
                        "foreground": dict(self._foreground) if self._foreground else None,
                    },
                }
            target["Minimized"] = False
            target["Style"] = int(target.get("Style") or 0) & ~wvm.WS_VISIBLE
            took_fg = (self._foreground or {}).get("Class") == OVERFLOW_CLASS
            how = "escape-sendinput" if took_fg else "sw-hide"
            if took_fg:
                self._foreground = dict(DESKTOP_FOREGROUND)
            return {
                "ok": True,
                "data": {
                    "refused": False, "touched": True, "hwnd": args["hwnd"], "class": args["class"],
                    "pid": args["pid"], "process": args["process"],
                    "wasMinimized": was_minimized, "wasVisible": was_visible,
                    "restored": True, "how": how, "closed": True,
                    "final": {"exists": True, "minimized": False, "visible": False},
                    "foreground": dict(self._foreground) if self._foreground else None,
                },
            }
        if cmd == "eval":
            script = str(args.get("script") or "")
            self.eval_scripts.append(script)
            return {"ok": True, "data": {"text": "", "error": None}}
        if cmd == "key":
            self.actions.append("key(" + "+".join(args.get("combos") or []) + ")")
            if "escape" in (args.get("combos") or []) and (self._foreground or {}).get("Class") == OVERFLOW_CLASS:
                for w in self._flyout():
                    w["Style"] &= ~wvm.WS_VISIBLE
                self._foreground = dict(DESKTOP_FOREGROUND)
            return {"ok": True, "data": {"ok": True}}
        if cmd == "fg":
            return {"ok": True, "data": {"foreground": dict(self._foreground) if self._foreground else None, "cursor": [1717, 1055]}}
        raise AssertionError(f"unexpected agent request {cmd!r}")


class _EvalDriver:
    """Just enough driver for the helpers that run one read-only PowerShell snippet."""

    def __init__(self, reply: str = "", error: Exception | None = None) -> None:
        self.reply = reply
        self.error = error
        self.scripts: list[str] = []

    def desktop_eval(self, script: str) -> str:
        self.scripts.append(script)
        if self.error is not None:
            raise self.error
        return self.reply


class DriverTestCase(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.vm = _Vm()
        self.driver = CalDeskVmDriver(self.vm, Path(self._tmp.name), need)  # the real reply check, as in a run

    def tearDown(self) -> None:
        self._tmp.cleanup()


class SystemPromptTest(DriverTestCase):
    def test_a_standing_prompt_is_found_through_the_foreground_window(self) -> None:
        # What the real desktop looked like at 22:01: the window listing holds nothing but the 0x0 placeholder.
        self.vm.set_windows(PROMPT_PLACEHOLDER, USER_NOTEPAD, OVERFLOW_CLOSED)
        self.vm._foreground = FIREWALL_DIALOG
        self.assertEqual(
            self.driver.system_prompts(),
            [{"hwnd": 0x4EE0EC, "pid": 9724, "process": "PickerHost", "title": "Windows Security", "foreground": True}],
        )
        self.assertEqual(self.vm.requests, [("fg", {})])  # read once; the window listing is no evidence either way

    def test_the_placeholder_left_by_an_answered_prompt_does_not_block(self) -> None:
        self.vm.set_windows(PROMPT_PLACEHOLDER, OVERFLOW_CLOSED)
        for foreground in (DESKTOP_FOREGROUND, USER_NOTEPAD, None):  # keyboard back with the desktop / a user window / nothing
            with self.subTest(foreground=foreground):
                self.vm._foreground = foreground
                self.assertEqual(self.driver.system_prompts(), [])
        self.assertEqual(self.driver.describe_system_prompts(), "no system prompt on the desktop")

    def test_describe_names_the_prompt_or_says_there_is_none(self) -> None:
        self.assertEqual(self.driver.describe_system_prompts([]), "no system prompt on the desktop")
        self.assertEqual(self.vm.requests, [])  # describing given rows needs no second query
        self.vm._foreground = FIREWALL_DIALOG
        self.assertEqual(
            self.driver.describe_system_prompts(),
            "system prompt(s) on the desktop: 'Windows Security' (pid 9724, PickerHost, foreground=True)",
        )

    def test_a_broken_fg_reply_is_an_error_not_a_free_desktop(self) -> None:
        with mock.patch.object(self.vm, "request", return_value={"ok": False, "error": "TIMEOUT", "detail": "agent gone"}):
            with self.assertRaises(WvmError) as caught:
                self.driver.system_prompts()
        self.assertEqual((caught.exception.code, caught.exception.detail), ("TIMEOUT", "agent gone"))


class TrayFlyoutStateTest(DriverTestCase):
    def test_the_flyout_is_open_exactly_while_its_window_is_visible_and_not_minimized(self) -> None:
        # 2026-12-09 on the real desktop: closed = hidden and NOT minimized (the first version said "open" all day),
        # open = WS_VISIBLE, stuck = WS_MINIMIZE.
        for row, expected in ((OVERFLOW_CLOSED, False), (OVERFLOW_OPEN, True), (OVERFLOW_STUCK, False)):
            with self.subTest(style=hex(row["Style"]), minimized=row["Minimized"]):
                self.vm.set_windows(USER_NOTEPAD, row)
                self.assertEqual(self.driver.tray_overflow_open(), expected)
        self.assertEqual(self.vm.requests, [("windows", {"process": "explorer", "title": None, "all": True})] * 3)

    def test_an_icon_on_the_taskbar_row_is_told_from_one_in_the_flyout(self) -> None:
        self.assertTrue(wvm._in_taskbar_row(PROMOTED_ICON, CHEVRON))
        self.assertFalse(wvm._in_taskbar_row(CALDESK_ICON, CHEVRON))  # above the taskbar: inside the flyout
        self.assertFalse(wvm._in_taskbar_row({"rect": None}, CHEVRON))
        self.assertFalse(wvm._in_taskbar_row({"rect": {"cy": "n/a"}}, CHEVRON))


class RepairTrayOverflowTest(DriverTestCase):
    def test_a_healthy_flyout_is_left_alone(self) -> None:
        self.vm.set_windows(OVERFLOW_CLOSED)
        with mock.patch.object(wvm.time, "sleep"):
            self.assertEqual(self.driver.repair_tray_overflow(), [])
        self.assertEqual(self.vm.actions, [])
        self.assertEqual([cmd for cmd, _ in self.vm.requests if cmd != "windows"], [])

    def test_a_minimized_flyout_is_repaired_with_one_agent_command(self) -> None:
        # Each minimized flyout window gets exactly one identity-checked ``repair-tray-overflow`` call (no client-side
        # ``eval`` / ``fg`` / ``key`` sequence); non-minimized flyouts and other windows are ignored.
        healthy_other = {**OVERFLOW_CLOSED, "Hwnd": 0x5400ED}
        second_stuck = {**OVERFLOW_STUCK, "Hwnd": 0x5400EE, "Pid": 4012}
        self.vm.set_windows(USER_NOTEPAD, healthy_other, OVERFLOW_STUCK, second_stuck)
        self.vm._foreground = dict(OVERFLOW_OPEN)
        with mock.patch.object(wvm.time, "sleep"):
            repaired = self.driver.repair_tray_overflow()
        self.assertEqual(repaired, [FLYOUT_HWND, 0x5400EE])
        self.assertEqual(
            [cmd for cmd, _ in self.vm.requests],
            ["windows", "repair-tray-overflow", "repair-tray-overflow", "windows"],
        )
        self.assertEqual(
            [args for cmd, args in self.vm.requests if cmd == "repair-tray-overflow"],
            [
                {"hwnd": FLYOUT_HWND, "pid": OVERFLOW_STUCK["Pid"], "class": OVERFLOW_CLASS, "process": "explorer"},
                {"hwnd": 0x5400EE, "pid": 4012, "class": OVERFLOW_CLASS, "process": "explorer"},
            ],
        )
        self.assertEqual(self.vm.actions, [REPAIR, f"repair-tray-overflow({0x5400EE})"])
        self.assertEqual(self.vm.eval_scripts, [])
        self.assertFalse(self.driver.tray_overflow_open())
        self.assertFalse(any(w["Minimized"] for w in self.vm._flyout()))

    def test_the_repair_contract_is_verified_on_the_real_desktop(self) -> None:
        # Driven against the exact ``windows`` row and ``repair-tray-overflow`` replies recorded on the Win11 VM on
        # 2026-12-11 (success, identity-changed refusal with and without an ``actual`` window, and bad-argument error).
        with self.subTest("success"):
            vm = _Vm([MEASURED_OVERFLOW_STUCK], foreground=DESKTOP_FOREGROUND)
            vm.repair_replies = [MEASURED_REPAIR_OK]
            driver = CalDeskVmDriver(vm, Path(self._tmp.name), need)
            self.assertFalse(driver.tray_overflow_open())  # Style 3019898880 has WS_VISIBLE, but Minimized=True
            with mock.patch.object(wvm.time, "sleep"):
                self.assertEqual(driver.repair_tray_overflow(), [MEASURED_OVERFLOW_STUCK["Hwnd"]])
            self.assertEqual(
                [args for cmd, args in vm.requests if cmd == "repair-tray-overflow"],
                [{"hwnd": 852596, "pid": 6584, "class": OVERFLOW_CLASS, "process": "explorer"}],
            )
            self.assertEqual([cmd for cmd, _ in vm.requests if cmd in ("eval", "key", "click")], [])
            self.assertFalse(driver.tray_overflow_open())
            self.assertFalse(vm._flyout()[0]["Minimized"])

        for label, actual_win, actual_needle in (
            ("refused_identity_changed", MEASURED_REPAIR_REFUSED["data"]["actual"], "class='Shell_TrayWnd'"),
            ("refused_window_gone", None, "actual=none"),
        ):
            with self.subTest(label):
                vm = _Vm([MEASURED_OVERFLOW_STUCK], foreground=DESKTOP_FOREGROUND)
                vm.repair_replies = [{"ok": True, "data": {**MEASURED_REPAIR_REFUSED["data"], "actual": actual_win}}]
                driver = CalDeskVmDriver(vm, Path(self._tmp.name), need)
                with mock.patch.object(wvm.time, "sleep"), self.assertRaises(ScenarioFailure) as caught:
                    driver.repair_tray_overflow()
                message = str(caught.exception)
                self.assertIn("repair-tray-overflow refused", message)
                self.assertIn("identity-changed", message)
                self.assertIn("'pid': 12345", message)
                self.assertIn(actual_needle, message)
                self.assertIn("no system prompt on the desktop", message)
                self.assertNotIn("click", [cmd for cmd, _ in vm.requests])

        with self.subTest("bad_arguments"):
            vm = _Vm([MEASURED_OVERFLOW_STUCK], foreground=DESKTOP_FOREGROUND)
            vm.repair_replies = [MEASURED_REPAIR_BAD_ARGS]
            driver = CalDeskVmDriver(vm, Path(self._tmp.name), need)
            with mock.patch.object(wvm.time, "sleep"), self.assertRaises(WvmError) as caught:
                driver.repair_tray_overflow()
            self.assertEqual(caught.exception.code, "COMMAND_FAILED")
            self.assertIn("invalid hwnd 'abc'", caught.exception.detail)

    def test_a_refused_unclosed_or_malformed_repair_fails_without_clicking(self) -> None:
        base_ok = {
            "refused": False, "touched": True, "hwnd": FLYOUT_HWND, "class": OVERFLOW_CLASS,
            "pid": OVERFLOW_STUCK["Pid"], "process": "explorer", "wasMinimized": True, "wasVisible": False,
            "restored": True, "how": "sw-hide", "closed": True,
            "final": {"exists": True, "minimized": False, "visible": False},
            "foreground": dict(DESKTOP_FOREGROUND),
        }
        cases = (
            (
                "refused_with_prompt",
                {"ok": True, "data": {
                    "refused": True, "reason": "identity-changed", "touched": False,
                    "expected": {"hwnd": FLYOUT_HWND, "pid": OVERFLOW_STUCK["Pid"], "class": OVERFLOW_CLASS, "process": "explorer"},
                    "actual": None,
                }},
                FIREWALL_DIALOG,
                ("repair-tray-overflow refused", "identity-changed", "actual=none", "system prompt(s) on the desktop: 'Windows Security'"),
            ),
            (
                "closed_false",
                {"ok": True, "data": {**base_ok, "closed": False, "final": {"exists": True, "minimized": False, "visible": True}}},
                DESKTOP_FOREGROUND,
                ("did not close flyout", "'visible': True", "how='sw-hide'", "no system prompt on the desktop"),
            ),
            (
                "closed_non_bool",
                {"ok": True, "data": {**base_ok, "closed": 1}},
                DESKTOP_FOREGROUND,
                ("did not close flyout", "no system prompt on the desktop"),
            ),
            (
                "malformed_none",
                {"ok": True, "data": None},
                DESKTOP_FOREGROUND,
                ("malformed reply None", "no system prompt on the desktop"),
            ),
            (
                "malformed_string",
                {"ok": True, "data": "ok"},
                DESKTOP_FOREGROUND,
                ("malformed reply 'ok'", "no system prompt on the desktop"),
            ),
        )
        for label, reply, foreground, needles in cases:
            with self.subTest(label):
                vm = _Vm([OVERFLOW_STUCK], [CHEVRON, CALDESK_ICON], foreground, phantom_icon=True)
                vm.repair_replies = [reply]
                driver = CalDeskVmDriver(vm, Path(self._tmp.name), need)
                with mock.patch.object(wvm.time, "sleep"), self.assertRaises(ScenarioFailure) as caught:
                    driver.open_tray_overflow_icon()
                message = str(caught.exception)
                for needle in needles:
                    self.assertIn(needle, message)
                self.assertEqual(vm.actions, [REPAIR])  # repair failed before any chevron or icon click

    def test_a_flyout_that_stays_minimized_is_reported_not_clicked_through(self) -> None:
        self.vm.set_windows(OVERFLOW_STUCK, USER_NOTEPAD)
        self.vm.ignore_restore = True
        with mock.patch.object(wvm.time, "sleep"):
            with self.assertRaises(ScenarioFailure) as caught:
                self.driver.repair_tray_overflow()
        message = str(caught.exception)
        self.assertIn("did not close flyout", message)
        self.assertIn("'minimized': True", message)
        self.assertIn("restart explorer.exe", message)
        self.assertIn("no system prompt on the desktop", message)
        self.assertEqual(self.vm.actions, [REPAIR])
        self.assertEqual(
            [args for cmd, args in self.vm.requests if cmd == "repair-tray-overflow"],
            [{"hwnd": FLYOUT_HWND, "pid": OVERFLOW_STUCK["Pid"], "class": OVERFLOW_CLASS, "process": "explorer"}],
        )

    def test_a_closed_reply_that_the_desktop_contradicts_is_a_failure_too(self) -> None:
        # The agent answers "closed", yet the listing read after the repair still shows the flyout minimized: the
        # chevron click that follows would toggle the visible flag of a minimized window and hit the wallpaper.
        self.vm.set_windows(OVERFLOW_STUCK, USER_NOTEPAD)
        self.vm._uia_items = [CHEVRON, CALDESK_ICON]
        self.vm.ignore_restore = True
        self.vm.repair_replies = [{
            "ok": True,
            "data": {
                "refused": False, "touched": True, "hwnd": FLYOUT_HWND, "class": OVERFLOW_CLASS,
                "pid": OVERFLOW_STUCK["Pid"], "process": "explorer", "wasMinimized": True, "wasVisible": True,
                "restored": True, "how": "escape-sendinput", "closed": True,
                "final": {"exists": True, "minimized": False, "visible": False},
                "foreground": dict(DESKTOP_FOREGROUND),
            },
        }]
        with mock.patch.object(wvm.time, "sleep"), self.assertRaises(ScenarioFailure) as caught:
            self.driver.open_tray_overflow_icon()
        message = str(caught.exception)
        self.assertIn(f"tray overflow flyout window(s) [{FLYOUT_HWND}] are still minimized after repair-tray-overflow "
                      "reported them closed", message)
        self.assertIn("restart explorer.exe", message)
        self.assertIn("no system prompt on the desktop", message)
        self.assertEqual(self.vm.actions, [REPAIR])  # no chevron click through a minimized flyout


class OpenTrayOverflowIconTest(DriverTestCase):
    def test_opens_the_flyout_once_and_returns_the_icon(self) -> None:
        self.vm.set_windows(OVERFLOW_CLOSED)
        self.vm._uia_items = [CHEVRON, CALDESK_ICON]
        with mock.patch.object(wvm.time, "sleep"):
            self.assertEqual(self.driver.open_tray_overflow_icon(), CALDESK_ICON)
        self.assertEqual(self.vm.actions, [CHEVRON_CLICK])
        self.assertTrue(self.driver.tray_overflow_open())  # the icon is returned with the flyout really on screen

    def test_an_open_flyout_is_not_toggled(self) -> None:
        self.vm.set_windows(OVERFLOW_OPEN)
        self.vm._uia_items = [CHEVRON, CALDESK_ICON]
        with mock.patch.object(wvm.time, "sleep"):
            self.assertEqual(self.driver.open_tray_overflow_icon(), CALDESK_ICON)
        self.assertEqual(self.vm.actions, [])  # the first version closed it and opened it again on every call

    def test_the_icon_rectangle_is_not_trusted_while_the_flyout_is_not_painted(self) -> None:
        # 2026-12-09 01:50: UIA listed the icon with a rectangle over the wallpaper while the flyout was not shown;
        # the tool right-clicked there and left a desktop context menu standing.
        self.vm = _Vm([OVERFLOW_CLOSED], [CHEVRON, CALDESK_ICON], phantom_icon=True)
        self.driver = CalDeskVmDriver(self.vm, Path(self._tmp.name), need)
        with mock.patch.object(wvm.time, "sleep"):
            self.assertEqual(self.driver.open_tray_overflow_icon(), CALDESK_ICON)
        self.assertEqual(self.vm.actions, [CHEVRON_CLICK])
        self.assertTrue(self.driver.tray_overflow_open())

    def test_a_minimized_flyout_is_repaired_before_the_icon_is_used(self) -> None:
        self.vm = _Vm([OVERFLOW_STUCK], [CHEVRON, CALDESK_ICON], dict(OVERFLOW_OPEN), phantom_icon=True)
        self.driver = CalDeskVmDriver(self.vm, Path(self._tmp.name), need)
        with mock.patch.object(wvm.time, "sleep"):
            self.assertEqual(self.driver.open_tray_overflow_icon(), CALDESK_ICON)
        self.assertEqual(self.vm.actions, [REPAIR, CHEVRON_CLICK])
        self.assertEqual(
            [args for cmd, args in self.vm.requests if cmd == "repair-tray-overflow"],
            [{"hwnd": FLYOUT_HWND, "pid": OVERFLOW_STUCK["Pid"], "class": OVERFLOW_CLASS, "process": "explorer"}],
        )
        self.assertEqual([cmd for cmd, _ in self.vm.requests if cmd in ("eval", "key")], [])
        self.assertTrue(self.driver.tray_overflow_open())

    def test_an_icon_promoted_to_the_taskbar_is_returned_without_any_flyout(self) -> None:
        self.vm.set_windows(OVERFLOW_CLOSED)
        self.vm._uia_items = [CHEVRON, PROMOTED_ICON]
        with mock.patch.object(wvm.time, "sleep"):
            self.assertEqual(self.driver.open_tray_overflow_icon(), PROMOTED_ICON)
        self.assertEqual(self.vm.actions, [])

    def test_a_chevron_that_shows_nothing_is_an_error_naming_the_desktop(self) -> None:
        self.vm = _Vm([OVERFLOW_CLOSED], [CHEVRON, CALDESK_ICON], phantom_icon=True)
        self.vm.chevron_dead = True
        self.driver = CalDeskVmDriver(self.vm, Path(self._tmp.name), need)
        with mock.patch.object(wvm.time, "sleep"):
            with self.assertRaises(ScenarioFailure) as caught:
                self.driver.open_tray_overflow_icon()
        message = str(caught.exception)
        self.assertIn("CalDesk tray icon is listed by UIA", message)
        self.assertIn("tray overflow flyout is not on screen", message)
        self.assertIn("tray overflow flyout open=False", message)
        self.assertIn("no system prompt on the desktop", message)
        self.assertEqual(self.vm.actions, [CHEVRON_CLICK] * 3)

    def test_names_the_desktop_state_when_the_icon_is_never_found(self) -> None:
        self.vm.set_windows(PROMPT_PLACEHOLDER, OVERFLOW_CLOSED)  # the listing alone would say "nothing here"
        self.vm._foreground = FIREWALL_DIALOG
        self.vm._uia_items = [CHEVRON]
        timeout = ScenarioFailure(
            "Timed out waiting for UIA element: CalDesk tray icon ({'process': 'explorer', 'name': 'CalDesk', "
            "'control_type': 'Button'})"
        )
        with mock.patch.object(wvm.time, "sleep"), mock.patch.object(CalDeskVmDriver, "uia_wait", side_effect=timeout):
            with self.assertRaises(ScenarioFailure) as caught:
                self.driver.open_tray_overflow_icon()
        message = str(caught.exception)
        self.assertIn("Timed out waiting for UIA element: CalDesk tray icon", message)  # the original cause is kept
        self.assertIn("tray overflow flyout open=False", message)
        self.assertIn("system prompt(s) on the desktop: 'Windows Security'", message)
        # After the failure the tool only looks (flyout state, then the foreground window); it clicks nothing more.
        self.assertEqual(self.vm.requests[-2:], [("windows", {"process": "explorer", "title": None, "all": True}), ("fg", {})])
        self.assertEqual([c for c, _ in self.vm.requests].count("click"), 3)


class CheckTrayFlyoutTest(DriverTestCase):
    def test_a_healthy_desktop_passes_with_the_flyout_closed_again(self) -> None:
        self.vm.set_windows(OVERFLOW_CLOSED)
        self.vm._uia_items = [CHEVRON]
        with mock.patch.object(wvm.time, "sleep"):
            self.assertEqual(b3._check_tray_flyout(self.driver), {"repaired": [], "chevron": {"x": 1718, "y": 1056}})
        self.assertEqual(self.vm.actions, [CHEVRON_CLICK, CHEVRON_CLICK])  # opened, then closed
        self.assertFalse(self.driver.tray_overflow_open())

    def test_a_flyout_left_open_by_an_earlier_run_is_closed_before_it_is_proved(self) -> None:
        self.vm.set_windows(OVERFLOW_OPEN)
        self.vm._uia_items = [CHEVRON]
        with mock.patch.object(wvm.time, "sleep"):
            b3._check_tray_flyout(self.driver)
        self.assertEqual(self.vm.actions, [CHEVRON_CLICK] * 3)
        self.assertFalse(self.driver.tray_overflow_open())

    def test_a_minimized_flyout_is_repaired_first_and_reported(self) -> None:
        self.vm.set_windows(OVERFLOW_STUCK)
        self.vm._foreground = dict(OVERFLOW_OPEN)
        self.vm._uia_items = [CHEVRON]
        with mock.patch.object(wvm.time, "sleep"):
            out = b3._check_tray_flyout(self.driver)
        self.assertEqual(out, {"repaired": [FLYOUT_HWND], "chevron": {"x": 1718, "y": 1056}})
        self.assertEqual(self.vm.actions, [REPAIR, CHEVRON_CLICK, CHEVRON_CLICK])
        self.assertEqual(
            [args for cmd, args in self.vm.requests if cmd == "repair-tray-overflow"],
            [{"hwnd": FLYOUT_HWND, "pid": OVERFLOW_STUCK["Pid"], "class": OVERFLOW_CLASS, "process": "explorer"}],
        )
        self.assertEqual([cmd for cmd, _ in self.vm.requests if cmd in ("eval", "key")], [])
        self.assertFalse(self.driver.tray_overflow_open())

    def test_a_chevron_that_shows_nothing_stops_the_batch(self) -> None:
        self.vm.set_windows(OVERFLOW_CLOSED)
        self.vm._uia_items = [CHEVRON]
        self.vm.chevron_dead = True
        with mock.patch.object(wvm.time, "sleep"):
            with self.assertRaises(ScenarioFailure) as caught:
                b3._check_tray_flyout(self.driver)
        message = str(caught.exception)
        self.assertIn("the taskbar tray overflow flyout does not open", message)
        self.assertIn("restart explorer.exe", message)
        self.assertIn("no system prompt on the desktop", message)
        self.assertEqual(self.vm.actions, [CHEVRON_CLICK])

    def test_without_a_chevron_there_is_nothing_to_prove(self) -> None:
        with mock.patch.object(wvm.time, "sleep"):
            self.assertEqual(b3._check_tray_flyout(self.driver), {"repaired": [], "chevron": None})
        self.assertEqual(self.vm.actions, [])


class InstalledBuildTest(unittest.TestCase):
    def installed(self, reply: str, app: dict | None = None) -> dict:
        driver = _EvalDriver(reply)
        with mock.patch.object(b3, "_req", return_value=app if app is not None else {"exe": INSTALLED_EXE, "version": "0.5.1-6"}):
            return b3._installed_build(driver)

    def test_reads_size_hash_and_timestamp_of_the_installed_exe(self) -> None:
        info = self.installed("SIZE=34926443\r\nSHA=" + OLD_SHA + "\r\nMT=2026-12-06T15:21:37.0000000Z\r\n")
        self.assertEqual(info, {"exe": INSTALLED_EXE, "version": "0.5.1-6", "size": 34926443, "sha256": OLD_SHA,
                                "lastWriteUtc": "2026-12-06T15:21:37.0000000Z"})

    def test_the_hash_is_taken_from_the_installed_path_with_sha256(self) -> None:
        driver = _EvalDriver("SIZE=1\nSHA=" + OLD_SHA)
        with mock.patch.object(b3, "_req", return_value={"exe": INSTALLED_EXE}):
            b3._installed_build(driver)
        self.assertEqual(len(driver.scripts), 1)
        self.assertIn("'C:\\CalDesk\\CalDesk.exe'", driver.scripts[0])
        self.assertIn("Get-FileHash -LiteralPath 'C:\\CalDesk\\CalDesk.exe' -Algorithm SHA256", driver.scripts[0])

    def test_refuses_a_reply_it_cannot_read(self) -> None:
        for reply in ("", "Get-FileHash : Access is denied", "SIZE=abc\nSHA=" + OLD_SHA, "SIZE=1\nSHA=7ddedcaaebaa9b17",
                      "SIZE=1\nSHA=" + OLD_SHA.upper()):
            with self.subTest(reply=reply):
                with self.assertRaises(ScenarioFailure) as caught:
                    self.installed(reply)
                self.assertIn("could not read size/sha256", str(caught.exception))

    def test_refuses_when_no_calDesk_exe_is_installed(self) -> None:
        with self.assertRaises(ScenarioFailure) as caught:
            self.installed("SIZE=1\nSHA=" + OLD_SHA, app={"exe": "", "version": None})
        self.assertIn("installed CalDesk.exe not found", str(caught.exception))


class CheckInstalledBuildTest(unittest.TestCase):
    BUILD = {"artifact": "release/CalDesk.exe", "artifactSize": 34926443, "artifactSha256": hashlib.sha256(b"new").hexdigest()}
    INSTALLED = {"exe": INSTALLED_EXE, "version": "0.5.1-6-g26a2a57-dirty", "size": 34926443,
                 "sha256": hashlib.sha256(b"new").hexdigest()}

    def test_the_same_bytes_pass(self) -> None:
        b3._check_installed_build(dict(self.INSTALLED), dict(self.BUILD))

    def test_another_build_with_the_same_version_and_size_fails(self) -> None:
        old = {**self.INSTALLED, "sha256": OLD_SHA}  # the 2026-12-06 build: same version string, different code
        with self.assertRaises(ScenarioFailure) as caught:
            b3._check_installed_build(old, dict(self.BUILD))
        message = str(caught.exception)
        self.assertIn("is not the build under test", message)
        self.assertIn("python3 tools/winvm.py install", message)

    def test_a_size_mismatch_fails_even_with_an_equal_hash(self) -> None:
        with self.assertRaises(ScenarioFailure):
            b3._check_installed_build({**self.INSTALLED, "size": 1}, dict(self.BUILD))


class CheckDesktopFreeTest(unittest.TestCase):
    def test_a_free_desktop_passes_and_reports_no_prompt(self) -> None:
        driver = mock.Mock(spec=CalDeskVmDriver)
        driver.system_prompts.return_value = []
        self.assertEqual(b3._check_desktop_free(driver), [])
        driver.describe_system_prompts.assert_not_called()

    def test_a_system_prompt_fails_before_anything_is_touched(self) -> None:
        driver = mock.Mock(spec=CalDeskVmDriver)
        prompt = {"hwnd": 0x4EE0EC, "pid": 9724, "process": "PickerHost", "title": "Windows Security", "foreground": True}
        driver.system_prompts.return_value = [prompt]
        driver.describe_system_prompts.side_effect = lambda prompts=None: f"system prompt(s) on the desktop: 'Windows Security'"
        with self.assertRaises(ScenarioFailure) as caught:
            b3._check_desktop_free(driver)
        message = str(caught.exception)
        self.assertIn("VM desktop is not free: system prompt(s) on the desktop: 'Windows Security'", message)
        self.assertIn("no other session is driving this VM", message)
        driver.describe_system_prompts.assert_called_once_with([prompt])  # the rows already read, not a second query


class BuildUnderTestTest(unittest.TestCase):
    """A throw-away repository whose file times are set explicitly: the artifact is fresh, stale or missing."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.root = Path(self._tmp.name)
        self.touch("src/CalDesk.App/Program.cs", "a", 1_000)
        self.touch("src/CalDesk.App/Services/TrayController.cs", "b", 1_050)
        self.touch("src/CalDesk.App/Themes/App.axaml", "c", 1_020)
        self.touch("Directory.Version.props", "d", 900)
        self.artifact = self.root / "release" / "CalDesk.exe"

    def tearDown(self) -> None:
        self._tmp.cleanup()

    def touch(self, rel: str, content: str, mtime: float) -> Path:
        path = self.root / rel
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding="utf-8")
        os.utime(path, (mtime, mtime))
        return path

    def build(self, content: str = "exe", mtime: float = 2_000) -> Path:
        return self.touch("release/CalDesk.exe", content, mtime)

    def test_a_build_newer_than_every_source_is_the_one_under_test(self) -> None:
        self.build()
        info = b3.build_under_test(self.root)
        self.assertEqual(info["artifact"], "release/CalDesk.exe")
        self.assertEqual(info["artifactSha256"], hashlib.sha256(b"exe").hexdigest())
        self.assertEqual(info["artifactSize"], 3)
        self.assertEqual(info["newestSource"], "src/CalDesk.App/Services/TrayController.cs")

    def test_a_source_newer_than_the_artifact_makes_the_build_stale(self) -> None:
        self.build(mtime=1_040)
        with self.assertRaises(ScenarioFailure) as caught:
            b3.build_under_test(self.root)
        message = str(caught.exception)
        self.assertIn("stale build under test", message)
        self.assertIn("before the newest source src/CalDesk.App/Services/TrayController.cs", message)
        self.assertIn("./scripts/publish.sh, then python3 tools/winvm.py install", message)

    def test_build_inputs_outside_src_count_too(self) -> None:
        self.build(mtime=1_500)
        self.touch("Directory.Version.props", "d2", 1_600)
        with self.assertRaises(ScenarioFailure) as caught:
            b3.build_under_test(self.root)
        self.assertIn("newest source Directory.Version.props", str(caught.exception))

    def test_build_outputs_and_non_build_files_do_not_make_the_build_stale(self) -> None:
        # scripts/check.sh builds Debug after a publish: generated sources and copied content under obj/ and bin/ are
        # then newer than release/CalDesk.exe although no input changed.
        self.build(mtime=1_060)
        for rel in ("src/CalDesk.App/obj/Debug/net11.0/CalDesk.App.AssemblyInfo.cs", "src/CalDesk.App/obj/project.assets.json",
                    "src/CalDesk.App/bin/Release/net11.0/app.ico", "src/CalDesk.App/bin/Release/net11.0/CalDesk.deps.json"):
            self.touch(rel, "x", 5_000)
        self.touch("src/CalDesk.App/README.md", "x", 5_000)
        self.touch("tests/CalDesk.App.Tests/TrayMenuDispatchTests.cs", "x", 5_000)  # tests are not compiled into the exe
        info = b3.build_under_test(self.root)
        self.assertEqual(info["newestSource"], "src/CalDesk.App/Services/TrayController.cs")

    def test_no_artifact_is_refused_rather_than_tested(self) -> None:
        with self.assertRaises(ScenarioFailure) as caught:
            b3.build_under_test(self.root)
        self.assertIn("build artifact release/CalDesk.exe is missing", str(caught.exception))


class FailureContextTest(unittest.TestCase):
    def test_the_calDesk_log_tail_is_saved_next_to_the_report(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            out = b3._save_caldesk_log_tail(_EvalDriver("2026-12-08 09:08:45 [INFO] starting\n2026-12-08 09:08:46 [ERROR] boom\n"), Path(tmp))
            text = (Path(tmp) / "caldesk.log.tail.txt").read_text(encoding="utf-8")
        self.assertEqual(out, {"file": "caldesk.log.tail.txt", "lines": 2})
        self.assertTrue(text.endswith("boom\n"))

    def test_the_log_is_read_from_roaming_app_data_with_a_tail_only(self) -> None:
        driver = _EvalDriver("x")
        with tempfile.TemporaryDirectory() as tmp:
            b3._save_caldesk_log_tail(driver, Path(tmp), lines=25)
        self.assertIn("'CalDesk\\caldesk.log'", driver.scripts[0])
        self.assertIn("GetFolderPath('ApplicationData')", driver.scripts[0])
        self.assertIn("-Tail 25", driver.scripts[0])

    def test_no_log_and_a_failing_read_are_reported_not_raised(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            out_dir = Path(tmp)
            self.assertEqual(b3._save_caldesk_log_tail(_EvalDriver("  \n"), out_dir), {"lines": 0})
            self.assertEqual(list(out_dir.iterdir()), [])  # nothing is written for an empty log
            failed = b3._save_caldesk_log_tail(_EvalDriver(error=RuntimeError("agent gone")), out_dir)
        self.assertEqual(failed, {"error": "RuntimeError: agent gone"})

    def test_the_visible_desktop_is_described_as_text(self) -> None:
        driver = mock.Mock(spec=CalDeskVmDriver)
        driver.windows.return_value = [{**USER_NOTEPAD, "Title": "x" * 100}, {"Title": "", "Class": "Empty"}]
        rows = b3._visible_desktop(driver)
        driver.windows.assert_called_once_with(process=None)  # visible, titled windows: what a screenshot would show
        self.assertEqual([r["title"] for r in rows], ["x" * 80, ""])
        self.assertEqual((rows[0]["process"], rows[0]["foreground"], rows[1]["foreground"]), ("Notepad", False, False))

    def test_a_desktop_that_cannot_be_listed_is_not_a_second_failure(self) -> None:
        driver = mock.Mock(spec=CalDeskVmDriver)
        driver.windows.side_effect = ScenarioFailure("agent gone")
        self.assertEqual(b3._visible_desktop(driver), [])


class PreflightOrderTest(unittest.TestCase):
    """Where the scenario calls the guards matters as much as what they check: every one of them stands before the first
    write to the VM, so a refused run leaves the guest exactly as it found it."""

    def test_every_guard_runs_before_the_first_write_to_the_vm(self) -> None:
        body = Path(b3.__file__).read_text(encoding="utf-8").split("def run_batch3(", 1)[1]
        positions = [body.index(needle) for needle in (
            "build = build_under_test()",
            'lock_stack.enter_context(drv.guest_run_lock("batch3"))',
            'foreign_caldesk = _ps_list(drv, "CalDesk")',
            "installed = _installed_build(drv)",
            "_check_installed_build(installed, build)",
            "prompts = _check_desktop_free(drv)",
            "tray_flyout = _check_tray_flyout(drv)",
            "drv.verify_cred_roundtrip()",
            "drv.create_verified_backup()",
            "drv.clear_live_app_state(backup_info)",
        )]
        self.assertEqual(positions, sorted(positions))


if __name__ == "__main__":
    unittest.main()
