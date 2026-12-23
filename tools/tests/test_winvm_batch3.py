"""Regression tests for the guest-facing helpers of ``winvm_batch3`` (stdlib ``unittest``, no VM needed).

Every input here is something the Windows guest or the test server really reported (constructed cases say so), so a
test fails as soon as the Python side drifts from what really happens:

* ``setplacement`` / ``placement`` come back with the C# member names (``ShowCmd``, ``MinX`` ...). The Python side used to
  look for ``showCmd`` and friends, so every placement read raised "placement of window 0x... is unreadable"
  (full run batch3-083929 died on it).
* an impossible show state is refused by the agent with an exception; a read-back that disagrees with the request must
  not be reported as "restored".
* "立即同步" is stamped when the menu item is activated, not when the tool starts opening the flyout (seconds earlier);
  a timer tick is told from the click by the tick windows computed from the process start (full run batch3-022840 died
  on the pass its own click had caused). The request log of that run is kept verbatim below.

Run: ``python3 -m unittest discover -s tools/tests -p "test_*.py"`` (also step 3 of ``scripts/check.sh``).
"""
from __future__ import annotations

import base64
import inspect
import json
import os
import re
import runpy
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
from datetime import datetime, timedelta, timezone
from collections.abc import Sequence
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))  # tools/

import winvm  # noqa: E402
import winvm_batch3 as b3  # noqa: E402
import winvm_scenarios as wvm  # noqa: E402
from winvm import WvmError, need  # noqa: E402
from winvm_scenarios import CalDeskVmDriver, ScenarioFailure  # noqa: E402

# Verbatim reply of the agent's `placement` command for the pre-existing Notepad window 0x1301DA on the Win11 VM
# (2026-12-08). This is the exact dict that made the first full run fail.
RAW_PLACEMENT = {
    "Flags": 0, "ShowCmd": 1, "MinX": -32000, "MinY": -32000, "MaxX": -1, "MaxY": -1,
    "Left": 1189, "Top": 96, "Right": 1589, "Bottom": 363,
}
FIELDS = {
    "flags": 0, "showCmd": 1, "minX": -32000, "minY": -32000, "maxX": -1, "maxY": -1,
    "left": 1189, "top": 96, "right": 1589, "bottom": 363,
}
USER_NOTEPAD = 0x1301DA
IME_HELPER = 0x30486  # hidden "MSCTFIME UI" window of the same process: never snapshotted, never written
PASCAL = {"flags": "Flags", "showCmd": "ShowCmd", "minX": "MinX", "minY": "MinY", "maxX": "MaxX", "maxY": "MaxY",
          "left": "Left", "top": "Top", "right": "Right", "bottom": "Bottom"}


class _Driver:
    """Just enough of CalDeskVmDriver: the visible window list the helpers ask for."""

    def __init__(self, visible: list[dict], all_windows: list[dict] | None = None) -> None:
        self._visible = visible
        self._all = all_windows if all_windows is not None else visible
        self.windows_calls: list[tuple[str | None, bool]] = []

    def windows(self, title: str | None = None, process: str = "CalDesk", all_: bool = False, exact: bool = False) -> list[dict]:
        self.windows_calls.append((process, all_))
        return [dict(w) for w in (self._all if all_ else self._visible)]


class _Guest:
    """Stands in for the agent: records every request and answers ``placement`` / ``setplacement`` like the real one."""

    def __init__(self, *, placements: dict[int, dict] | None = None, error: Exception | None = None,
                 applied: dict | None = None) -> None:
        self.placements = placements or {}
        self.error = error
        self.applied = applied  # what `setplacement` claims to have applied; defaults to "exactly what was asked"
        self.calls: list[tuple[str, dict | None]] = []

    def __call__(self, drv, cmd: str, args: dict | None = None, timeout=None, *, retry=None) -> dict:
        self.calls.append((cmd, args))
        if self.error is not None:
            raise self.error
        args = args or {}
        if cmd == "placement":
            return {"hwnd": args["hwnd"], "placement": dict(self.placements[args["hwnd"]]), "window": {}}
        assert cmd == "setplacement", cmd
        wanted = args["placement"]
        return {"hwnd": args["hwnd"], "placement": dict(self.applied or {PASCAL[k]: v for k, v in wanted.items()}), "window": {}}


class WorkspaceSwitchTest(unittest.TestCase):
    class Driver:
        def __init__(self):
            self.label = "展开"
            self.hwnd = 123
            self.extra = []

        def windows(self, **kwargs):
            return [{"Title": "CalDesk", "Hwnd": self.hwnd}, *self.extra]

        def uia(self, **kwargs):
            return [{"name": self.label, "rect": {"x": 1}, "isOffscreen": False}]

        def click_uia(self, *args, **kwargs):
            self.label = "收起" if self.label == "展开" else "展开"

    def test_switch_preserves_single_window_handle_in_both_directions(self):
        drv = self.Driver()
        self.assertEqual(b3._switch_workspace(drv, compact=False)["Hwnd"], 123)
        self.assertEqual(b3._switch_workspace(drv, compact=True)["Hwnd"], 123)

    def test_switch_can_capture_raw_click_for_foreground_evidence(self):
        drv = self.Driver()
        evidence = []
        def click(label):
            evidence.append(label)
            drv.click_uia()
        self.assertEqual(b3._switch_workspace(drv, compact=False, click=click)["Hwnd"], 123)
        self.assertEqual(evidence, ["展开"])

    def test_rejects_replaced_or_duplicate_window(self):
        drv = self.Driver()
        original_click = drv.click_uia
        def replace(*args, **kwargs):
            original_click(*args, **kwargs)
            drv.hwnd = 124
        drv.click_uia = replace
        with self.assertRaises(ScenarioFailure):
            b3._switch_workspace(drv, compact=False, timeout=0.01)
        drv = self.Driver()
        drv.extra = [{"Title": "CalDesk 月视图", "Hwnd": 456}]
        with self.assertRaises(ScenarioFailure):
            b3._switch_workspace(drv, compact=False, timeout=0.01)

    def test_rejects_wrong_or_unchanged_toggle(self):
        drv = self.Driver()
        drv.label = "收起"
        with self.assertRaises(ScenarioFailure):
            b3._switch_workspace(drv, compact=False, timeout=0.01)
        drv.label = "展开"
        drv.click_uia = lambda *args, **kwargs: None
        with self.assertRaises(ScenarioFailure):
            b3._switch_workspace(drv, compact=False, timeout=0.01)

    def test_workspace_date_requires_one_visible_named_button(self):
        drv = self.Driver()
        drv.uia = lambda **kwargs: [{"name": "12月23日 周三", "rect": {"x": 1}}]
        self.assertEqual(b3._workspace_date_text(drv), "12月23日 周三")
        drv.uia = lambda **kwargs: [{"name": "", "rect": {"x": 1}}]
        with self.assertRaises(ScenarioFailure):
            b3._workspace_date_text(drv)

    def test_drag_area_points_use_actual_accessible_rectangle(self):
        drv = self.Driver()
        drv.uia = lambda **kwargs: [{"rect": {"x": 100, "y": 200, "width": 80, "height": 40}}]
        self.assertEqual(b3._workspace_drag_point(drv, 0.25), (120, 220))
        self.assertEqual(b3._workspace_drag_point(drv, 0.75), (160, 220))
        drv.uia = lambda **kwargs: []
        with self.assertRaises(ScenarioFailure):
            b3._workspace_drag_point(drv, 0.5)

    def test_workspace_day_state_checks_selected_and_today_independently(self):
        drv = self.Driver()
        def query(**kwargs):
            names = {"WorkspaceDate": "选中 2026-12-20", "WorkspaceToday": "回到今天 2026-12-23"}
            return [{"name": names[kwargs["automation_id"]], "rect": {"x": 1}}]
        drv.uia = query
        self.assertEqual(b3._workspace_day_state(drv), {"selected": "2026-12-20", "today": "2026-12-23", "following": False})
        def contradictory(**kwargs):
            names = {"WorkspaceDate": "今天 2026-12-20", "WorkspaceToday": "回到今天 2026-12-23"}
            return [{"name": names[kwargs["automation_id"]], "rect": {"x": 1}}]
        drv.uia = contradictory
        with self.assertRaises(ScenarioFailure):
            b3._workspace_day_state(drv)
        drv.uia = lambda **kwargs: [{"name": "今天 2026-12-20", "rect": {"x": 1}}]
        with self.assertRaises(ScenarioFailure):
            b3._workspace_day_state(drv)

    def test_today_highlight_score_uses_dominant_background(self):
        self.assertEqual(b3._today_highlight_score([(219, 234, 254)] * 30 + [(0, 0, 0)]), 35)
        self.assertEqual(b3._today_highlight_score([(240, 240, 240)] * 30), 0)
        with self.assertRaises(ScenarioFailure):
            b3._today_highlight_score([])

    def test_workspace_font_metrics_require_visible_seeded_text(self):
        drv = self.Driver()
        drv.windows = lambda **kwargs: [{"Title": "CalDesk", "Hwnd": 123, "Width": 1200, "Height": 800}]
        drv.uia = lambda **kwargs: [
            {"controlType": "Text", "name": "CalTest AllDay Today", "rect": {"height": 18}},
            {"controlType": "Text", "name": "今日", "rect": {"height": 16}},
            {"controlType": "Text", "name": "hidden", "rect": {"height": 40}, "isOffscreen": True},
        ]
        metrics = b3._workspace_font_metrics(drv)
        self.assertEqual(metrics["seedTextH"], 18)
        self.assertEqual(metrics["textHeightSum"], 34)
        drv.uia = lambda **kwargs: []
        with self.assertRaises(ScenarioFailure):
            b3._workspace_font_metrics(drv)

    def test_restart_waits_for_visible_toggle_and_rejects_wrong_or_duplicate_controls(self):
        drv = self.Driver()
        drv.uia_wait = b3.CalDeskVmDriver.uia_wait.__get__(drv)
        drv.label = "收起"
        visible = drv.uia()
        drv.uia = mock.Mock(side_effect=[[], visible])
        with mock.patch.object(b3.time, "sleep"):
            b3._verify_expanded_restart(drv)
        self.assertEqual(drv.uia.call_count, 2)
        for invalid in (visible * 2, [dict(visible[0], name="展开")]):
            drv.uia = mock.Mock(return_value=invalid)
            with self.assertRaises(ScenarioFailure):
                b3._verify_expanded_restart(drv)

    def test_maximize_evidence_requires_native_window_placement(self):
        drv = self.Driver()
        with mock.patch.object(b3, "_window_placement", return_value={"showCmd": 3}) as placement:
            self.assertEqual(b3._assert_workspace_maximized(drv, True), {"showCmd": 3})
            placement.assert_called_once_with(drv, 123)
        with mock.patch.object(b3, "_window_placement", return_value={"showCmd": 1}):
            with self.assertRaises(ScenarioFailure):
                b3._assert_workspace_maximized(drv, True)


class SyncStatusControlTest(unittest.TestCase):
    def test_reads_only_the_named_workspace_status_button(self):
        driver = mock.Mock()
        driver.uia.return_value = [{"name": "同步状态：同步于·12:34", "rect": {"x": 1}}]
        self.assertEqual(CalDeskVmDriver.wait_sync_idle(driver, timeout=0.1), "同步于·12:34")
        driver.uia.assert_called_with(title="CalDesk", exact_title=True, automation_id="WorkspaceSyncStatus", control_type="Button")

    def test_does_not_treat_unrelated_or_ambiguous_text_as_status(self):
        driver = mock.Mock()
        driver.uia.return_value = [{"name": "待办", "rect": {"x": 1}}]
        self.assertEqual(CalDeskVmDriver.wait_sync_idle(driver, timeout=0.001), "")
        driver.uia.return_value = [{"name": "同步状态：同步于·12:34", "rect": {"x": 1}}] * 2
        self.assertEqual(CalDeskVmDriver.wait_sync_idle(driver, timeout=0.001), "")

    def test_waits_for_sync_to_leave_in_progress(self):
        driver = mock.Mock()
        driver.uia.side_effect = [
            [{"name": "同步状态：同步中", "rect": {"x": 1}}],
            [{"name": "同步状态：同步于·12:34", "rect": {"x": 1}}],
        ]
        with mock.patch.object(wvm.time, "sleep"):
            self.assertEqual(CalDeskVmDriver.wait_sync_idle(driver, timeout=0.1), "同步于·12:34")
        self.assertEqual(driver.uia.call_count, 2)


class PlacementFieldsTest(unittest.TestCase):
    def test_reads_the_pascal_case_report_that_broke_the_full_run(self) -> None:
        self.assertEqual(b3._placement_fields(RAW_PLACEMENT), FIELDS)

    def test_key_case_does_not_matter_but_every_field_must_be_a_whole_number(self) -> None:
        lower = {k.lower(): v for k, v in RAW_PLACEMENT.items()}
        mixed = {("SHOWCMD" if k == "ShowCmd" else k.lower()): v for k, v in RAW_PLACEMENT.items()}
        self.assertEqual(b3._placement_fields(lower), FIELDS)
        self.assertEqual(b3._placement_fields(mixed), FIELDS)
        self.assertEqual(b3._placement_fields({**lower, "top": 96.0}), FIELDS)
        for broken in (
            {k: v for k, v in RAW_PLACEMENT.items() if k != "MaxX"},  # a field is missing
            {**RAW_PLACEMENT, "Flags": True},  # bool is not a number here
            {**RAW_PLACEMENT, "Top": 96.5},  # fractions cannot come from WINDOWPLACEMENT
            "normal",  # not a mapping at all
            None,
        ):
            self.assertIsNone(b3._placement_fields(broken), broken)

    def test_matches_compares_show_state_and_normal_rect_only(self) -> None:
        self.assertTrue(b3._placement_matches(FIELDS, dict(FIELDS)))
        self.assertTrue(b3._placement_matches(FIELDS, {**FIELDS, "minX": 0, "minY": 1004, "flags": 2}))  # the OS rewrites these
        self.assertTrue(b3._placement_matches(FIELDS, {**FIELDS, "left": 1189 + 2, "bottom": 363 - 2}))  # 2px tolerance
        self.assertFalse(b3._placement_matches(FIELDS, {**FIELDS, "showCmd": 2}))
        self.assertFalse(b3._placement_matches(FIELDS, {**FIELDS, "right": 1589 + 3}))
        self.assertFalse(b3._placement_matches(FIELDS, {**FIELDS, "top": 96 + 3}))


class WindowPlacementTest(unittest.TestCase):
    def test_window_placement_returns_normalised_fields(self) -> None:
        with mock.patch.object(b3, "_req", _Guest(placements={USER_NOTEPAD: RAW_PLACEMENT})) as guest:
            self.assertEqual(b3._window_placement(_Driver([]), USER_NOTEPAD), FIELDS)
        self.assertEqual(guest.calls, [("placement", {"hwnd": USER_NOTEPAD})])

    def test_window_placement_refuses_a_reply_it_cannot_read(self) -> None:
        with mock.patch.object(b3, "_req", _Guest(placements={USER_NOTEPAD: {"error": "denied"}})):
            with self.assertRaises(ScenarioFailure) as caught:
                b3._window_placement(_Driver([]), USER_NOTEPAD)
        self.assertIn("placement of window 0x1301DA is unreadable", str(caught.exception))


class NotepadPreStateTest(unittest.TestCase):
    def test_snapshots_visible_windows_only_before_anything_is_opened(self) -> None:
        driver = _Driver(visible=[{"Hwnd": USER_NOTEPAD, "Title": "Untitled - Notepad"}],
                         all_windows=[{"Hwnd": USER_NOTEPAD, "Title": "Untitled - Notepad"},
                                      {"Hwnd": IME_HELPER, "Title": "MSCTFIME UI"}])
        guest = _Guest(placements={USER_NOTEPAD: RAW_PLACEMENT})
        with mock.patch.object(b3, "_req", guest):
            state = b3._notepad_pre_state(driver, {USER_NOTEPAD, IME_HELPER})
        self.assertEqual(state, {USER_NOTEPAD: FIELDS})
        self.assertEqual([c for c in guest.calls], [("placement", {"hwnd": USER_NOTEPAD})])  # the IME window is never asked
        self.assertEqual(driver.windows_calls, [("notepad", False)])

    def test_a_window_this_batch_created_is_not_in_the_snapshot(self) -> None:
        driver = _Driver(visible=[{"Hwnd": USER_NOTEPAD, "Title": "Untitled - Notepad"}])
        with mock.patch.object(b3, "_req", _Guest(placements={USER_NOTEPAD: RAW_PLACEMENT})) as guest:
            self.assertEqual(b3._notepad_pre_state(driver, {0xABC}), {})
        self.assertEqual(guest.calls, [])


class ReleaseSharedNotepadTabTest(unittest.TestCase):
    """Teardown of a batch that borrowed a Notepad window the user already had open: the tab is already gone, what is
    left is putting the window back exactly as the user left it - without touching a process."""

    def setUp(self) -> None:
        self.driver = _Driver(visible=[], all_windows=[{"Hwnd": USER_NOTEPAD, "Title": "Untitled - Notepad"}])
        # The user had the window minimized: show state 2 with the normal rect preserved.
        self.as_left = {**FIELDS, "showCmd": 2}

    def release(self, guest: _Guest, info: dict) -> dict:
        with mock.patch.object(b3, "_req", guest):
            return b3._release_shared_notepad_tab(self.driver, USER_NOTEPAD, "victim-token", info, {10200})

    def test_restores_the_minimized_window_with_one_setplacement_and_nothing_else(self) -> None:
        guest = _Guest()
        info = {"sharedTabClosed": True, "savedPlacement": dict(self.as_left), "typedText": "abc"}
        out = self.release(guest, info)
        self.assertEqual(guest.calls, [("setplacement", {"hwnd": USER_NOTEPAD, "placement": self.as_left})])
        self.assertEqual((out["placementRestored"], out["alreadyClosed"], out["restoredPlacement"]), (True, True, self.as_left))
        self.assertIs(info["placementRestored"], True)

    def test_rerunning_teardown_sends_nothing_and_still_reports_restored(self) -> None:
        guest = _Guest()
        info = {"sharedTabClosed": True, "savedPlacement": dict(self.as_left), "placementRestored": True}
        out = self.release(guest, info)
        self.assertEqual(guest.calls, [])
        self.assertTrue(out["placementRestored"])

    def test_a_window_without_a_pre_batch_snapshot_is_left_alone_and_not_claimed(self) -> None:
        guest = _Guest()
        for info in ({"sharedTabClosed": True}, {"sharedTabClosed": True, "savedPlacement": None}):
            out = self.release(guest, info)
            self.assertFalse(out["placementRestored"])
        self.assertEqual(guest.calls, [])

    def test_a_guest_refusal_is_raised_not_swallowed(self) -> None:
        refused = RuntimeError("setplacement: showCmd must be 1 (normal), 2 (minimized) or 3 (maximized), got 0")
        info = {"sharedTabClosed": True, "savedPlacement": {**self.as_left, "showCmd": 0}}
        with self.assertRaises(RuntimeError) as caught:
            self.release(_Guest(error=refused), info)
        self.assertIs(caught.exception, refused)
        self.assertIn("shared Notepad placement restore failed", getattr(caught.exception, "__notes__", []))
        self.assertNotIn("placementRestored", info)  # a failed restore is never reported as done

    def test_a_read_back_that_disagrees_fails_the_run(self) -> None:
        for observed in ({**self.as_left, "showCmd": 1}, {**self.as_left, "left": self.as_left["left"] + 30}):
            info = {"sharedTabClosed": True, "savedPlacement": dict(self.as_left)}
            with self.subTest(observed=observed):
                with self.assertRaises(ScenarioFailure) as caught:
                    self.release(_Guest(applied={PASCAL[k]: v for k, v in observed.items()}), info)
                self.assertIn("was not restored to its original placement", str(caught.exception))
                self.assertNotIn("placementRestored", info)

    def test_a_window_that_vanished_fails_before_anything_is_written(self) -> None:
        guest = _Guest()
        self.driver._all = [{"Hwnd": IME_HELPER, "Title": "MSCTFIME UI"}]
        info = {"sharedTabClosed": True, "savedPlacement": dict(self.as_left)}
        with self.assertRaises(ScenarioFailure) as caught:
            self.release(guest, info)
        self.assertIn("window no longer exists", str(caught.exception))
        self.assertEqual(guest.calls, [])
        self.assertEqual(self.driver.windows_calls, [("notepad", True)])


# ---- "立即同步" attributed to the tray menu (full run batch3-022840, 2026-12-09 02:51) --------------------------
# How the server's request log is cut into synchronisation rounds and which round is the click's is tested against the
# verbatim log of that run in tools/tests/test_winvm_synclog.py. What stays here is the other half of the proof: the
# timer's tick windows, computed from the process start of that run and checked against the server's stamps.
RUN_022840_START_UTC = "2026-12-08T18:42:44Z"  # what PowerShell's ToString('yyyy-MM-ddTHH:mm:ssZ') gave for pid 4260
# The reminder step's click of that run (the activation of the menu item, reconstructed from the server's stamps).
ITEM_ACTIVATED_022840 = datetime(2026, 12, 8, 18, 51, 27, tzinfo=timezone.utc)


class _ClockDriver:
    """Just enough of CalDeskVmDriver for the timer helpers: the answer is chosen by what the PowerShell asks for.
    ``guest_ahead_s`` puts the guest clock that many seconds ahead of the host clock."""

    def __init__(self, *, started_local: str = "2026-12-09 02:42:44", now_local: str = "2026-12-09 02:47:00",
                 started_utc: str = RUN_022840_START_UTC, interval: str = "5", guest_ahead_s: float = 0.0) -> None:
        self.answers = {
            "ToUniversalTime()": started_utc,
            # The timer reading asks for the process start and "now" in one round trip (both on the guest clock).
            "'{0}|{1}'": f"{started_local}|{now_local}",
            "StartTime.ToString": started_local,
            "Get-Date": now_local,
            "settings.json": interval,
        }
        self.guest_ahead_s = guest_ahead_s
        self.scripts: list[str] = []

    def desktop_eval(self, script: str, **_) -> str:
        self.scripts.append(script)
        for needle, reply in self.answers.items():
            if needle in script:
                return reply
        raise AssertionError(f"unexpected PowerShell: {script}")

    def guest_utc_now(self) -> datetime:
        return datetime.now(timezone.utc) + timedelta(seconds=self.guest_ahead_s)


class _TrayMenuDriver:
    """``click_tray_menu`` as the real one behaves: seconds pass before the menu is up and ``on_menu_open`` runs."""

    def __init__(self, delay_s: float = 0.3, opens: bool = True) -> None:
        self.delay_s = delay_s
        self.opens = opens
        self.menu_open_at: datetime | None = None

    def click_tray_menu(self, menu_item: str, *, on_before_open=None, on_menu_open=None) -> None:
        assert menu_item == "立即同步", menu_item
        time.sleep(self.delay_s)
        if self.opens:
            self.menu_open_at = datetime.now(timezone.utc)
            if on_menu_open is not None:
                on_menu_open()


class ManualSyncAttributionTest(unittest.TestCase):
    def test_the_stamp_is_taken_while_the_menu_is_up_not_before_the_click_path(self) -> None:
        drv = _TrayMenuDriver(delay_s=0.3)
        before = datetime.now(timezone.utc)
        stamp = b3._click_tray_sync_now(drv)
        self.assertIsNotNone(drv.menu_open_at)
        self.assertGreaterEqual(stamp, before + timedelta(seconds=0.3))
        self.assertLessEqual(abs((stamp - drv.menu_open_at).total_seconds()), 0.05)

    def test_a_menu_that_never_opens_is_an_error_not_a_stamp(self) -> None:
        with self.assertRaises(ScenarioFailure) as caught:
            b3._click_tray_sync_now(_TrayMenuDriver(delay_s=0.0, opens=False))
        self.assertIn("the tray menu never opened", str(caught.exception))

    def test_the_timer_reading_stays_valid_for_the_whole_click_path(self) -> None:
        # Guest clock 02:47:00 (whole seconds, as PowerShell reports them): the next tick window opens at 02:47:47.87,
        # 47 s away. The plain reading calls that clear ...
        reading = b3._sync_timer_phase(_ClockDriver())
        self.assertTrue(reading["safe"], reading)
        self.assertEqual(reading["secondsToNextTickWindow"], 29.0)  # the 18 s a window may last, subtracted
        # ... but it is not clear once the reading has to cover the click path, the attribution window and its settle time.
        with_lead = b3._sync_timer_phase(_ClockDriver(), lead_s=b3._CLICK_PATH_LEAD_S)
        self.assertFalse(with_lead["safe"], with_lead)
        self.assertEqual((with_lead["leadSeconds"], with_lead["waitSeconds"]), (35.0, 85.0))  # the tick has to pass first
        # 02:47:52: a tick has just gone by, so its synchronisation has to finish first (15 s).
        just_after = b3._sync_timer_phase(_ClockDriver(now_local="2026-12-09 02:47:52"), lead_s=b3._CLICK_PATH_LEAD_S)
        self.assertFalse(just_after["safe"])
        self.assertEqual(just_after["waitSeconds"], 15.0)
        # 02:48:20 is clear again (the tray-menu step's own synchronisation reached the server at 02:48:28).
        clear = b3._sync_timer_phase(_ClockDriver(now_local="2026-12-09 02:48:20"), lead_s=b3._CLICK_PATH_LEAD_S)
        self.assertTrue(clear["safe"], clear)
        self.assertEqual(clear["waitSeconds"], 0.0)
        # 02:51:27, when the reminder step of batch3-022840 activated the item: the next tick window opens at 02:52:47.87,
        # 80.9 s later - 5.9 s more than the click path, the attribution window and its settle time need.
        real = b3._sync_timer_phase(_ClockDriver(now_local="2026-12-09 02:51:27"), lead_s=b3._CLICK_PATH_LEAD_S)
        self.assertTrue(real["safe"], real)
        self.assertEqual(real["secondsToNextTickWindow"], 62.0)

    def test_the_timer_windows_are_computed_from_the_process_start_of_that_run(self) -> None:
        drv = _ClockDriver()
        # The reminder pass (18:51:28Z) lies between the tick windows 18:47:47-18:48:02 and 18:52:47-18:53:02.
        free = b3._timer_free_evidence(drv, ITEM_ACTIVATED_022840 - timedelta(seconds=1), datetime(2026, 12, 8, 18, 51, 31, tzinfo=timezone.utc))
        self.assertEqual((free["known"], free["ticks"]), (True, []))
        self.assertEqual(free["processStartUtc"], RUN_022840_START_UTC)
        self.assertEqual((free["intervalMinutes"], free["guestClockOffsetS"]), (5, 0.0))
        # A click whose window contains 18:52:49Z cannot be told from the timer tick due at 18:52:47-18:53:02.
        late = b3._timer_free_evidence(drv, datetime(2026, 12, 8, 18, 52, 39, tzinfo=timezone.utc), datetime(2026, 12, 8, 18, 52, 52, tzinfo=timezone.utc))
        self.assertEqual(late["ticks"], [["2026-12-08T18:52:47+00:00", "2026-12-08T18:53:02+00:00"]])
        # The start-up window belongs to the timer as well; nothing lies before the process start.
        self.assertEqual(
            b3._sync_tick_windows(datetime(2026, 12, 8, 18, 42, 44, 870000, tzinfo=timezone.utc), 300.0,
                                  datetime(2026, 12, 8, 18, 42, 40, tzinfo=timezone.utc), datetime(2026, 12, 8, 18, 42, 47, 880000, tzinfo=timezone.utc)),
            [(datetime(2026, 12, 8, 18, 42, 47, 870000, tzinfo=timezone.utc), datetime(2026, 12, 8, 18, 43, 2, 870000, tzinfo=timezone.utc))],
        )
        self.assertEqual(
            b3._sync_tick_windows(datetime(2026, 12, 8, 18, 42, 44, 870000, tzinfo=timezone.utc), 300.0,
                                  datetime(2026, 12, 8, 18, 42, 30, tzinfo=timezone.utc), datetime(2026, 12, 8, 18, 42, 44, tzinfo=timezone.utc)),
            [],
        )

    def test_a_guest_clock_that_runs_ahead_moves_the_timer_windows_on_the_host_clock(self) -> None:
        # Guest 30 s ahead of the host: the tick window the guest calls 18:47:47-18:48:02 happened at 18:47:17-18:47:32 on
        # the host, i.e. where the test server stamps its requests.
        ahead = _ClockDriver(guest_ahead_s=30.0)
        host_lo = datetime(2026, 12, 8, 18, 47, 20, tzinfo=timezone.utc)
        host_hi = datetime(2026, 12, 8, 18, 47, 30, tzinfo=timezone.utc)
        got = b3._timer_free_evidence(ahead, host_lo, host_hi)
        self.assertEqual(got["guestClockOffsetS"], 30.0)
        self.assertEqual(got["ticks"], [["2026-12-08T18:47:47+00:00", "2026-12-08T18:48:02+00:00"]])
        # The same host window with the clocks in step lies before the window; 2 s of tolerance on either side.
        self.assertEqual(b3._timer_free_evidence(_ClockDriver(), host_lo, host_hi)["ticks"], [])
        self.assertEqual(b3._timer_free_evidence(_ClockDriver(), datetime(2026, 12, 8, 18, 47, 46, tzinfo=timezone.utc), datetime(2026, 12, 8, 18, 47, 46, 500000, tzinfo=timezone.utc))["ticks"],
                         [["2026-12-08T18:47:47+00:00", "2026-12-08T18:48:02+00:00"]])
        self.assertEqual(b3._timer_free_evidence(_ClockDriver(), datetime(2026, 12, 8, 18, 47, 43, tzinfo=timezone.utc), datetime(2026, 12, 8, 18, 47, 44, tzinfo=timezone.utc))["ticks"], [])

    def test_an_unreadable_time_base_is_not_a_proof(self) -> None:
        for broken in (_ClockDriver(started_utc=""), _ClockDriver(started_utc="02:42:44"), _ClockDriver(interval="CORRUPT")):
            with self.subTest(started_utc=broken.answers["ToUniversalTime()"], interval=broken.answers["settings.json"]):
                got = b3._timer_free_evidence(broken, ITEM_ACTIVATED_022840 - timedelta(seconds=1), ITEM_ACTIVATED_022840)
                self.assertFalse(got["known"], got)
        self.assertFalse(b3._sync_timer_phase(_ClockDriver(interval="CORRUPT"))["known"])
        self.assertFalse(b3._sync_timer_phase(_ClockDriver(started_local=""))["known"])

    def test_the_phase_reading_is_one_round_trip_on_the_guest_clock(self) -> None:
        # Process start and "now" decide the phase together, so they are read together: in separate round trips the
        # guest clock moves between them and the reading is off by as much as the agent takes to answer.
        drv = _ClockDriver()
        reading = b3._sync_timer_phase(drv)
        self.assertTrue(reading["known"], reading)
        probes = [s for s in drv.scripts if "StartTime.ToString" in s]
        self.assertEqual(len(probes), 1)
        self.assertIn("(Get-Date)", probes[0])
        self.assertIs(drv.scripts[0], probes[0])  # read first, so nothing delays it
        # No CalDesk process: unknown, hence not safe, and the report says why.
        gone = _ClockDriver()
        gone.answers["'{0}|{1}'"] = "NO-PROCESS"
        reading = b3._sync_timer_phase(gone)
        self.assertEqual((reading["known"], reading["safe"], reading["reason"]), (False, False, "no-cal-desk-process"))
        # A reply of another shape is unknown too, never a phase of zero.
        garbled = _ClockDriver()
        garbled.answers["'{0}|{1}'"] = "2026-12-09 02:42:44"
        self.assertFalse(b3._sync_timer_phase(garbled)["known"])


# ---- other programs' windows: record -> minimise -> restore, verified ------------------------------------------------
# Measured on the Win11 VM on 2026-12-11 (probe with two Notepads through the desktop agent's `eval`): ShowWindow(h, 6)
# minimises (showCmd 2, rect -32000,-32000 160x28); from there SW_SHOWNOACTIVATE (4) is the ONLY show command that
# brings the window back to its previous state - maximized included - without activating it, while SW_RESTORE (9) and
# SetWindowPlacement(show 1/3) both take the foreground and SW_SHOWNA (8) does not restore at all.
EDITOR = 0x30002  # a normal window of another program (the real Notepad placement of this file, see FIELDS)
TERMINAL = 0x30010  # a window that was maximized before it was minimised: comes back with showCmd 3 / flags 2
MAXIMIZED = {"flags": 2, "showCmd": 3, "minX": -32000, "minY": -32000, "maxX": -1, "maxY": -1, "left": -8, "top": -8, "right": 1928, "bottom": 1040}
MINIMIZED = {"flags": 0, "showCmd": 2, "minX": -32000, "minY": -32000, "maxX": -1, "maxY": -1, "left": -32000, "top": -32000, "right": -31840, "bottom": -31972}
CN_TITLE = "无标题 - 记事本 - 记事本"
IDENTITY = {"pid": 7416, "process": "notepad", "class": "Notepad"}
TEN_PLACEMENT_FIELDS = [int(FIELDS[k]) for k in ("flags", "showCmd", "minX", "minY", "maxX", "maxY", "left", "top", "right", "bottom")]


class _DesktopDriver(_Driver):
    """``_Driver`` plus ``desktop_eval``: every script is kept in ``scripts``; answers come from ``replies``, one per
    call - a list of report dicts (one JSON line each, as ``ConvertTo-Json -Compress`` prints them), an exception to
    raise, or raw text."""

    def __init__(self, visible: list[dict], replies: Sequence = ()) -> None:
        super().__init__(visible)
        self.scripts: list[str] = []
        self.replies: list = list(replies)

    def desktop_eval(self, script: str) -> str:
        self.scripts.append(script)
        reply = self.replies.pop(0) if self.replies else []
        if isinstance(reply, BaseException):
            raise reply
        if isinstance(reply, str):
            return reply
        return "\n".join(json.dumps(item, ensure_ascii=False) for item in reply)


def _win(hwnd: int, process: str = "notepad", *, cls: str = "Notepad", minimized: bool = False, width: int = 380) -> dict:
    """One row of ``drv.windows(process="", all_=False)`` as the agent lists the desktop windows."""
    return {"Hwnd": hwnd, "Pid": 7416, "Process": process, "Title": CN_TITLE, "Class": cls, "Left": 1500, "Top": 500,
            "Width": width, "Height": 300, "Minimized": minimized, "ZIndex": 0}


def _handles(script: str) -> list[int]:
    """The handle list a script built by ``_ps_handle_report`` loops over."""
    found = re.search(r"foreach \(\$h in @\(([^)]*)\)\)", script)
    assert found, script
    return [int(x) for x in found.group(1).split(",")]


def _record(hwnd: int, placement: dict = FIELDS, title: str = CN_TITLE) -> dict:
    """The Python-side record of one window (what ``_window_record`` builds from ``_PS_WINDOW_RECORD``'s report)."""
    return {"hwnd": hwnd, **IDENTITY, "title": title, "foreground": False, "placement": dict(placement)}


def _snapshot(hwnd: int, *, placement: dict = FIELDS, foreground: bool = False, title: str = CN_TITLE) -> dict:
    """What ``_PS_WINDOW_RECORD`` reports for a visible window."""
    return {"hwnd": hwnd, "error": None, **IDENTITY, "title": title, "foreground": foreground, "minimized": False, **placement}


def _minimised(hwnd: int) -> dict:
    """What ``_PS_WINDOW_MINIMIZE`` reports for a window it did minimise."""
    return {"hwnd": hwnd, "error": None, "minimized": True}


def _restored(hwnd: int, placement: dict, **overrides: object) -> dict:
    """What ``_PS_WINDOW_RESTORE`` reports for a window that is back exactly as recorded."""
    return {"hwnd": hwnd, "error": None, **IDENTITY, "title": CN_TITLE, "foreground": False, "minimized": False, "wasMinimized": True, **placement, **overrides}  # type: ignore[arg-type]


def _sent_script(handles: list[int], body: str, prelude: str = "") -> str:
    """The script ``_ps_handle_report`` sends for ``handles`` (the guest's answers do not matter for these tests)."""
    drv = _DesktopDriver([], replies=[[{"hwnd": h, "error": None} for h in handles]])
    b3._ps_handle_report(drv, handles, body, prelude)
    assert len(drv.scripts) == 1
    return drv.scripts[0]


# The reminder toast as run batch3-031316 (2026-12-09) scanned it: the real hit record of that run, minus the hwnd.
TOAST_031316 = {
    "process": "ShellExperienceHost",
    "class": "Windows.UI.Core.CoreWindow",
    "title": "New notification",
    "texts": ["New notification from CalDesk, CalTest Batch3 Reminder 473962eb, 03:36 开始.. 1 of 1", "CalDesk",
              "Settings for this notification", "Dismiss this notification", "CalTest Batch3 Reminder 473962eb", "03:36 开始"],
    "changed": True,
}


def _toast(hwnd: int = 4129576, **changes) -> dict:
    return {"hwnd": hwnd, **TOAST_031316, **changes}


class ToastOccurrencesTest(unittest.TestCase):
    """One reminder may be shown once: what counts is the number of showings, and a scan that misses the banner must not
    turn one showing into two, nor may a banner that comes back go unnoticed."""

    @staticmethod
    def _shown(sequence: list[list[dict]]) -> list[dict]:
        occurrences = b3._ToastOccurrences()
        for second, hits in enumerate(sequence):
            occurrences.observe(hits, 100.0 + second)
        return occurrences.events

    def test_one_showing_seen_in_every_scan_and_then_gone_is_one_event(self) -> None:
        self.assertEqual(len(self._shown([[], [_toast()], [_toast()], [], []])), 1)

    def test_one_scan_missing_the_banner_does_not_make_a_second_showing(self) -> None:
        # Visible, missed by one scan, visible again: still the same showing.
        self.assertEqual(len(self._shown([[_toast()], [], [_toast()], [_toast()]])), 1)

    def test_a_banner_that_comes_back_after_two_empty_scans_is_a_second_showing(self) -> None:
        events = self._shown([[_toast()], [], [], [_toast()]])
        self.assertEqual([(e["at"], e["title"]) for e in events], [(100.0, "New notification"), (103.0, "New notification")])

    def test_two_toasts_on_screen_at_once_are_two_events(self) -> None:
        events = self._shown([[_toast(), _toast(hwnd=4129580)]])
        self.assertEqual([e["hwnd"] for e in events], [4129576, 4129580])

    def test_the_same_window_showing_another_text_is_another_event(self) -> None:
        # Windows reuses the toast window; what identifies a showing is the window together with what it shows.
        events = self._shown([[_toast()], [], [], [_toast(texts=["New notification from CalDesk, CalTest Batch3 Reminder again, 03:36 开始"])]])
        self.assertEqual(len(events), 2)

    def test_the_count_of_scans_is_kept_for_the_report(self) -> None:
        occurrences = b3._ToastOccurrences()
        for hits in ([], [_toast()], []):
            occurrences.observe(hits, 0.0)
        self.assertEqual((occurrences.samples, len(occurrences.events)), (3, 1))


SHOW = "[WvmWinShow]::ShowWindow("  # the invocation (the helper's own text mentions ShowWindow too)


class MinimizedWindowProtocolTest(unittest.TestCase):
    def setUp(self) -> None:
        sleep = mock.patch.object(b3.time, "sleep")
        sleep.start()
        self.addCleanup(sleep.stop)

    def test_the_minimize_script_refuses_changed_foreground_and_moved_windows_before_it_shows_anything(self) -> None:
        # Everything is re-checked inside the same guest call that minimises: between the record and this call the user
        # may have focused or moved the window, or the handle may belong to another program by now.
        body = _sent_script([EDITOR], b3._PS_WINDOW_MINIMIZE, b3._ps_record_expectations([_record(EDITOR)]))
        show = body.index(SHOW)
        for guard in ("[WvmNative]::IsWindow(", "& $same $d $e", "[bool]$d.Foreground", "[bool]$d.Minimized",
                      "[int]$p.ShowCmd -ne [int]$e[4]", "[int]$p.Left -ne [int]$e[9]", "[int]$p.Top -ne [int]$e[10]",
                      "[int]$p.Right -ne [int]$e[11]", "[int]$p.Bottom -ne [int]$e[12]"):
            self.assertLess(body.index(guard), show, guard)
        self.assertEqual(body.count(SHOW), 1)
        self.assertIn(SHOW + "[IntPtr]::new($h), 6)", body)  # SW_MINIMIZE
        self.assertNotIn("SetWindowPlacement", body)
        # The identity compared in the guest is pid + process + class; the title is not part of it (a window is not
        # left minimised because its program retitled it), and the records are in place before the loop starts.
        self.assertLess(body.index("$exp = @{"), body.index("foreach ($h in"))
        for part_of_it in ("$d.Pid -eq [int]$e[0]", "$d.Process, [string]$e[1]", "$d.Class, [string]$e[2]"):
            self.assertIn(part_of_it, b3._PS_SAME)
        self.assertNotIn(".Title", body)
        self.assertNotIn(".Title", b3._PS_SAME)

    def test_the_restore_script_uses_the_only_show_command_that_does_not_activate(self) -> None:
        body = _sent_script([EDITOR], b3._PS_WINDOW_RESTORE, b3._ps_record_expectations([_record(EDITOR)]))
        show = body.index(SHOW)
        self.assertLess(body.index("[WvmNative]::IsWindow("), show)
        self.assertLess(body.index("& $same $d $e"), show)  # identity first: a recycled handle is never shown
        self.assertLess(body.index("if ([bool]$d.Minimized) {"), show)  # only a window that IS minimised is shown
        self.assertLess(show, body.index("$r['minimized'] = [bool]"))  # ... and the result is read back afterwards
        self.assertEqual(body.count(SHOW), 1)
        self.assertIn(SHOW + "[IntPtr]::new($h), 4)", body)  # SW_SHOWNOACTIVATE (measured, see above)
        for activating_or_useless in (", 9)", ", 8)", ", 1)", ", 3)", ", 5)", "SetWindowPlacement", "SetForegroundWindow", "BringWindowToTop"):
            self.assertNotIn(activating_or_useless, body)

    def test_process_and_class_names_reach_the_guest_as_base64_so_no_quote_or_command_can_break_out(self) -> None:
        nasty = "it's a \"quoted\" 名称'; Remove-Item -Recurse C:\\ $x 引号"
        record = _record(EDITOR, title="* " + CN_TITLE)
        record["process"], record["class"] = nasty, nasty + "!"
        body = _sent_script([EDITOR], b3._PS_WINDOW_RESTORE, b3._ps_record_expectations([record]))
        self.assertTrue(body.isascii())
        for must_not_appear in ("Remove-Item", "quoted"):
            self.assertNotIn(must_not_appear, body)
        decoded = [base64.b64decode(b64).decode("utf-8") for b64 in re.findall(r"FromBase64String\('([A-Za-z0-9+/=]+)'\)", body)]
        self.assertEqual(decoded, [nasty, nasty + "!"])  # process, class - and nothing else travels as text
        # The record array handed to the guest: pid, process, class, then the ten placement fields.
        start = body.index("'196610' = @(") + len("'196610' = @(")
        self.assertTrue(body[start:].startswith("[int]7416, ("))
        tail = body[: body.index(")}; $same = {")]
        self.assertTrue(tail.endswith(", ".join(f"[int]{v}" for v in TEN_PLACEMENT_FIELDS)), tail[-120:])
        # No title is sent: the restore must not depend on it.
        self.assertNotIn(base64.b64encode(("* " + CN_TITLE).encode("utf-8")).decode("ascii"), body)

    def test_a_window_is_tracked_before_anything_is_minimised_so_a_lost_reply_cannot_orphan_it(self) -> None:
        drv = _DesktopDriver([_win(EDITOR)], replies=[[_snapshot(EDITOR)], ConnectionError("reply lost")])
        tracked: list[dict] = []
        with self.assertRaises(ConnectionError):
            b3._minimize_desktop_blockers(drv, set(), tracked)
        self.assertEqual(tracked, [_record(EDITOR)])
        # The record is taken in a call of its own, which shows nothing; the next call carries the records and
        # compares before it shows anything.
        self.assertNotIn("ShowWindow", drv.scripts[0])
        self.assertIn("$r['title'] = [string]$d.Title", drv.scripts[0])  # ... and keeps the full title as evidence
        self.assertEqual(_handles(drv.scripts[1]), [EDITOR])
        self.assertLess(drv.scripts[1].index("$exp = @{"), drv.scripts[1].index(SHOW))
        # The record survived the lost reply: the teardown can still put the window back.
        drv.replies = [[_restored(EDITOR, FIELDS)]]
        self.assertEqual([r["hwnd"] for r in b3._restore_minimized_windows(drv, tracked)], [EDITOR])
        self.assertEqual(tracked, [])

    def test_shell_caldesk_minimised_tiny_and_kept_windows_are_never_candidates(self) -> None:
        visible = [
            _win(0x20001, "CalDesk"), _win(0x20002, "explorer", cls="Progman"), _win(0x20003, "explorer", cls="Shell_TrayWnd"),
            _win(0x20004, "SearchHost", cls="Windows.UI.Core.CoreWindow"), _win(0x20005, minimized=True),
            _win(0x20006, width=0), _win(0x20007), _win(EDITOR), dict(_win(0), cls=""), dict(_win(0x20008), Hwnd=None),
        ]
        drv = _DesktopDriver(visible, replies=[[_snapshot(EDITOR)], [_minimised(EDITOR)]])
        b3._minimize_desktop_blockers(drv, {0x20007}, [])
        self.assertEqual(drv.windows_calls, [("", False)])
        self.assertEqual(_handles(drv.scripts[0]), [EDITOR])
        self.assertEqual(_handles(drv.scripts[1]), [EDITOR])

    def test_a_window_the_guest_did_not_minimise_is_reported_and_not_tracked(self) -> None:
        # Foreground, moved since the record, gone, or an error inside the guest: nothing was shown, so nothing may be
        # claimed or tracked.
        focused, moved, gone, denied = 0x20011, 0x20012, 0x20013, 0x20014
        refusal = 'Exception calling "ShowWindow" with "2" argument(s): "Access is denied"'
        handles = [EDITOR, focused, moved, gone, denied]
        drv = _DesktopDriver([_win(h) for h in handles],
                             replies=[[_snapshot(h) for h in handles],
                                      [_minimised(EDITOR),
                                       {"hwnd": focused, "error": None, "skipped": "foreground"},
                                       {"hwnd": moved, "error": None, "skipped": "moved since it was recorded"},
                                       {"hwnd": gone, "error": None, "gone": True},
                                       {"hwnd": denied, "error": refusal}]])
        tracked: list[dict] = []
        reports = b3._minimize_desktop_blockers(drv, set(), tracked)
        self.assertEqual([r["hwnd"] for r in reports], handles)
        self.assertEqual([(r.get("skipped"), r.get("error"), r.get("gone"), r.get("minimized")) for r in reports],
                         [(None, None, None, True), ("foreground", None, None, False), ("moved since it was recorded", None, None, False),
                          (None, None, True, False), (None, refusal, None, False)])
        self.assertEqual(reports[0], {**IDENTITY, "hwnd": EDITOR, "title": CN_TITLE, "foreground": False, "minimized": True})
        self.assertEqual([r["hwnd"] for r in tracked], [EDITOR])
        self.assertEqual(tracked[0], _record(EDITOR))

    def test_a_window_already_tracked_is_neither_minimised_again_nor_dropped(self) -> None:
        old = _record(EDITOR)
        tracked = [old]
        drv = _DesktopDriver([_win(EDITOR), _win(TERMINAL)], replies=[[_snapshot(TERMINAL, placement=MAXIMIZED)], [_minimised(TERMINAL)]])
        reports = b3._minimize_desktop_blockers(drv, set(), tracked)
        self.assertEqual(reports[0], {"hwnd": EDITOR, "note": "already tracked"})
        self.assertEqual(reports[1]["hwnd"], TERMINAL)
        self.assertEqual(_handles(drv.scripts[0]), [TERMINAL])
        self.assertIs(tracked[0], old)
        self.assertEqual([r["hwnd"] for r in tracked], [EDITOR, TERMINAL])

    def test_the_restore_puts_a_normal_and_a_maximized_window_back_and_forgets_the_verified_records(self) -> None:
        records = [_record(EDITOR), _record(TERMINAL, MAXIMIZED)]
        drv = _DesktopDriver([], replies=[[_restored(TERMINAL, MAXIMIZED), _restored(EDITOR, FIELDS)]])
        reports = b3._restore_minimized_windows(drv, records)
        self.assertEqual(_handles(drv.scripts[0]), [TERMINAL, EDITOR])  # bottom-most first (see the note in b3)
        self.assertEqual([r["hwnd"] for r in reports], [TERMINAL, EDITOR])
        self.assertEqual([(r["wasMinimized"], r["minimized"], r["foreground"], r["title"]) for r in reports], [(True, False, False, CN_TITLE)] * 2)
        self.assertEqual((reports[0]["showCmd"], reports[0]["flags"]), (3, 2))  # was maximized, is maximized again
        self.assertEqual((reports[1]["showCmd"], reports[1]["left"], reports[1]["bottom"]), (1, 1189, 363))
        self.assertEqual({k: reports[1][k] for k in FIELDS}, FIELDS)
        self.assertNotIn("titleNow", reports[0])
        self.assertEqual(records, [])

    def test_every_script_is_a_well_formed_chain_of_blocks(self) -> None:
        # Offline stand-ins for what only PowerShell's parser would otherwise tell us on the VM (2026-12-11: the first
        # live run failed with "Missing statement block after 'else' keyword" - PowerShell has no ``else if``).
        record = _record(EDITOR)
        for script in (
            b3._ps_record_expectations([record, _record(TERMINAL, MAXIMIZED)]),
            _sent_script([EDITOR, TERMINAL], b3._PS_WINDOW_RECORD),
            _sent_script([EDITOR, TERMINAL], b3._PS_WINDOW_MINIMIZE, b3._ps_record_expectations([record, _record(TERMINAL, MAXIMIZED)])),
            _sent_script([EDITOR, TERMINAL], b3._PS_WINDOW_RESTORE, b3._ps_record_expectations([record, _record(TERMINAL, MAXIMIZED)])),
        ):
            with self.subTest(script=script[:60]):
                self.assertNotIn(" else if ", script)
                self.assertNotIn("} else if", script)
                self.assertEqual(script.count("{"), script.count("}"))
                self.assertEqual(script.count("("), script.count(")"))
        # Three plain ``if``: window still exists, identity, first placement field; six ``elseif``: foreground,
        # minimised, the other four placement fields.
        self.assertEqual(len(re.findall(r"(?<![A-Za-z])if \(", b3._PS_WINDOW_MINIMIZE)), 3)
        self.assertEqual(b3._PS_WINDOW_MINIMIZE.count("elseif ("), 6)

    def test_a_window_renamed_while_minimised_is_still_put_back_and_the_new_title_is_reported(self) -> None:
        # Programs retitle their windows while minimised (dirty markers, unread counters, a terminal's output). The
        # identity is pid + process + class, so the window goes back; the new title is reported, not fatal.
        records = [_record(EDITOR)]
        retitled = _restored(EDITOR, FIELDS, title="* " + CN_TITLE)
        reports = b3._restore_minimized_windows(_DesktopDriver([], replies=[[retitled]]), records)
        self.assertEqual((reports[0]["title"], reports[0]["titleNow"]), (CN_TITLE, "* " + CN_TITLE))
        self.assertEqual(records, [])

    def test_a_restore_that_leaves_the_window_minimised_on_the_foreground_or_moved_fails_and_keeps_the_record(self) -> None:
        cases = {
            "still minimized": ([_restored(EDITOR, MINIMIZED, flags=0, minimized=True)], "still minimized"),
            "took the foreground": ([_restored(EDITOR, FIELDS, foreground=True)], "the restore took the foreground"),
            "moved": ([_restored(EDITOR, {**FIELDS, "left": FIELDS["left"] + 40})], "show state / position differ from the record"),
            "another show state": ([_restored(EDITOR, MAXIMIZED)], "show state / position differ from the record"),
            "unreadable read-back": ([{"hwnd": EDITOR, "error": None, "wasMinimized": True}], "the read-back is unreadable"),
        }
        for label, (reply, reason) in cases.items():
            with self.subTest(label):
                records = [_record(EDITOR)]
                with self.assertRaises(ScenarioFailure) as caught:
                    b3._restore_minimized_windows(_DesktopDriver([], replies=[reply]), records)
                self.assertIn(f"0x30002 pid=7416 notepad: {reason}", str(caught.exception))
                if label == "still minimized":
                    self.assertEqual(
                        str(caught.exception),
                        "1 minimized window(s) were not restored to their recorded state: 0x30002 pid=7416 notepad: still minimized",
                    )
                self.assertEqual([r["hwnd"] for r in records], [EDITOR])
        # A window that is no longer minimised when the restore looks at it was put back by somebody else (its program,
        # the user) - nothing was shown, so where it is now and who owns the foreground are not this call's problem.
        records = [_record(EDITOR)]
        back_on_its_own = _restored(EDITOR, {**FIELDS, "left": 99}, foreground=True, wasMinimized=False)
        reports = b3._restore_minimized_windows(_DesktopDriver([], replies=[[back_on_its_own]]), records)
        self.assertEqual((reports[0]["wasMinimized"], reports[0]["foreground"]), (False, True))
        self.assertEqual(records, [])
        # One good and one bad: the good one is forgotten, exactly the bad one stays for the retry and the teardown.
        records = [_record(EDITOR), _record(TERMINAL, MAXIMIZED)]
        drv = _DesktopDriver([], replies=[[_restored(TERMINAL, MINIMIZED), _restored(EDITOR, FIELDS)]])
        with self.assertRaises(ScenarioFailure) as caught:
            b3._restore_minimized_windows(drv, records)
        self.assertIn("0x30010", str(caught.exception))
        self.assertNotIn("0x30002", str(caught.exception))
        self.assertEqual([r["hwnd"] for r in records], [TERMINAL])

    def test_a_recycled_handle_is_reported_by_the_guest_and_never_shown(self) -> None:
        records = [_record(EDITOR)]
        reply = [{"hwnd": EDITOR, "error": "handle now belongs to another window: pid=4242 chrome/Chrome_WidgetWin_1"}]
        drv = _DesktopDriver([], replies=[reply])
        with self.assertRaises(ScenarioFailure) as caught:
            b3._restore_minimized_windows(drv, records)
        self.assertIn("handle now belongs to another window: pid=4242 chrome/Chrome_WidgetWin_1", str(caught.exception))
        self.assertEqual([r["hwnd"] for r in records], [EDITOR])
        body = drv.scripts[0]
        self.assertLess(body.index("& $same $d $e"), body.index(SHOW))

    def test_a_window_its_own_program_closed_while_minimised_is_not_a_restore_failure(self) -> None:
        records = [_record(EDITOR)]
        reports = b3._restore_minimized_windows(_DesktopDriver([], replies=[[{"hwnd": EDITOR, "error": None, "gone": True}]]), records)
        self.assertEqual((reports[0]["hwnd"], reports[0]["gone"]), (EDITOR, True))
        self.assertEqual(records, [])

    def test_long_report_lines_come_back_whole(self) -> None:
        # Measured on the Win11 VM on 2026-12-11: `eval` pipes through `Out-String -Width 400` but does not wrap
        # strings - a 3029-character line came back intact. This report is reconstructed from a real 428-character
        # reply of that probe (same fields, same lengths: an access-denied error, a long class name, a CJK title).
        long_line = json.dumps(
            {"hwnd": EDITOR, "error": 'Exception calling "ShowWindow" with "2" argument(s): ' + "access is denied " * 12,
             "pid": 7416, "process": "WindowsTerminalPreviewHost", "class": "CASCADIA_HOSTING_WINDOW_CLASS",
             "title": CN_TITLE, "left": 1189, "bottom": 363},
            ensure_ascii=False, separators=(",", ":"),
        )
        self.assertGreater(len(long_line), 400)
        short = json.dumps({"hwnd": 5, "error": None})
        for newline in ("\n", "\r\n"):
            text = newline.join([short, long_line, short]) + newline
            self.assertEqual(b3._ps_json_lines(text), [{"hwnd": 5, "error": None}, json.loads(long_line), {"hwnd": 5, "error": None}])
        # Banner text and a line that does not parse are skipped ...
        self.assertEqual(b3._ps_json_lines("LEN=3029\r\n" + long_line + "\r\n{broken\r\n"), [json.loads(long_line)])
        # ... which is why an incomplete set is refused by the caller.
        drv = _DesktopDriver([], replies=[[json.loads(long_line)]])
        with self.assertRaises(ScenarioFailure) as caught:
            b3._ps_handle_report(drv, [EDITOR, TERMINAL], b3._PS_WINDOW_RECORD)
        self.assertIn("window handle report incomplete: asked for 2 handle(s) [196610, 196624], parsed 1 report(s) [196610]", str(caught.exception))

    def test_an_incomplete_handle_report_is_refused_and_shows_the_reply(self) -> None:
        # A reply that is not the line protocol at all (an error page of the agent, for example) must not pass as an
        # empty result, and the message carries what did come back.
        drv = _DesktopDriver([], replies=["<pre>Unauthorized</pre>"])
        with self.assertRaises(ScenarioFailure) as caught:
            b3._ps_handle_report(drv, [EDITOR], b3._PS_WINDOW_RECORD)
        self.assertEqual(
            str(caught.exception),
            "window handle report incomplete: asked for 1 handle(s) [196610], parsed 0 report(s) []; reply starts: '<pre>Unauthorized</pre>'",
        )

    def test_the_p_invoke_helper_is_sent_only_to_a_script_that_shows_a_window(self) -> None:
        drv = _DesktopDriver([], replies=[[{"hwnd": EDITOR, "error": None}]] * 3)
        prelude = b3._ps_record_expectations([_record(EDITOR)])
        for body in (b3._PS_WINDOW_RECORD, b3._PS_WINDOW_MINIMIZE, b3._PS_WINDOW_RESTORE):
            b3._ps_handle_report(drv, [EDITOR], body, prelude)
        self.assertNotIn("WvmWinShow", drv.scripts[0])
        for script in drv.scripts[1:]:
            self.assertLess(script.index("public static class WvmWinShow"), script.index("$exp = @{"))
            self.assertLess(script.index("$exp = @{"), script.index("foreach ($h in"))



class _ThemeGuest(_DesktopDriver):
    """Answers the theme scripts the way the guest does, from a small model of the ``Personalize`` key: ``key`` = the key
    exists, ``value`` = ``"1"`` / ``"0"`` / ``None`` (value absent). A script whose number (1-based) is in ``fails`` gets no
    answer (``TimeoutError``: the agent did not reply), one whose number is in ``ignored`` runs without changing
    anything (a write that did not take); with ``keeps_key`` the key survives its removal."""

    def __init__(self, *, key: bool = True, value: str | None = "1", fails: set = frozenset(),
                 ignored: set = frozenset(), other_values: int = 0, keeps_key: bool = False) -> None:
        super().__init__([])
        self.key = key
        self.value = value
        self.keeps_key = keeps_key
        self.fails = set(fails)
        self.ignored = set(ignored)
        self.other_values = other_values  # values in the key that are not ours: the key must survive their presence

    def desktop_eval(self, script: str) -> str:
        self.scripts.append(script)
        number = len(self.scripts)
        if number in self.fails:
            raise TimeoutError(f"agent did not answer script {number}")
        takes = number not in self.ignored
        if "GetValue('AppsUseLightTheme'" in script:
            if not self.key:
                return "KEY=absent"
            return "KEY=present\r\n" + ("VALUE=absent" if self.value is None else f"VALUE={self.value}")
        if "Get-ItemProperty" in script:
            return "ABSENT" if not self.key or self.value is None else self.value
        if "New-ItemProperty" in script:
            if takes:
                self.key = True
                self.value = re.search(r"-Value (\d)", script).group(1)
            return "done\r\nsent"
        assert "Remove-ItemProperty" in script, script
        if takes:
            self.value = None
            if self.other_values == 0 and not self.keeps_key and "$k.ValueCount -eq 0 -and $k.SubKeyCount -eq 0" in script:
                self.key = False  # what the guest does: the key goes only when the script asks for it and it is empty
        return "done\r\nsent"


def _write_scripts(guest: _ThemeGuest) -> list[str]:
    """The scripts the run sent that change the registry."""
    return [s for s in guest.scripts if "New-ItemProperty" in s or "Remove-ItemProperty" in s]


class SystemThemeTest(unittest.TestCase):
    """The guest's system theme is user state: what the preflight records, and what the restore brings back."""

    def test_an_absent_value_and_a_key_that_never_existed_are_two_different_states(self) -> None:
        for key, value, expected in (
            (True, "1", {"keyExists": True, "valueExists": True, "value": "1"}),
            (True, "0", {"keyExists": True, "valueExists": True, "value": "0"}),
            (True, None, {"keyExists": True, "valueExists": False, "value": ""}),
            (False, None, {"keyExists": False, "valueExists": False, "value": ""}),
        ):
            with self.subTest(key=key, value=value):
                self.assertEqual(b3._theme_value_state(_ThemeGuest(key=key, value=value)), expected)

    def test_a_reply_that_is_no_reading_at_all_is_refused(self) -> None:
        # "" read as "the key never existed" would let the restore delete a key the user does have.
        for reply in ("", "KEY=present", "KEY=present\r\nVALUE=light", "KEY=present\r\nVALUE=2", "KEY=maybe",
                      "KEY=absent\r\nKEY=present", "done\r\nsent"):
            with self.subTest(reply=reply), self.assertRaises(ScenarioFailure) as caught:
                b3._theme_value_state(_DesktopDriver([], replies=[reply]))
            self.assertIn("could not be read", str(caught.exception))

    def test_an_absent_value_comes_back_as_an_absent_value_and_the_key_stays(self) -> None:
        guest = _ThemeGuest(value=None, other_values=2)
        theme0 = b3._theme_value_state(guest)
        b3._set_system_theme(guest, False)  # what a theme step does to the guest
        entry = b3._restore_system_theme(guest, theme0)
        self.assertEqual((entry["changed"], guest.key, guest.value, entry["state"]), (True, True, None, theme0))
        self.assertEqual(len(_write_scripts(guest)), 2)  # the test's own flip and the restore's: nothing else
        restore_script = _write_scripts(guest)[1]
        self.assertRegex(restore_script, r"Remove-ItemProperty -Path '[^']+' -Name 'AppsUseLightTheme'")
        self.assertNotIn("Remove-Item -LiteralPath", restore_script)  # a key the user has is only emptied, never removed

    def test_a_key_that_was_to_go_and_stayed_is_a_failed_restore(self) -> None:
        guest = _ThemeGuest(key=False, keeps_key=True)
        theme0 = b3._theme_value_state(guest)
        b3._set_system_theme(guest, True)  # a theme step: the value's removal is verified, the key's is proved here
        with self.assertRaises(ScenarioFailure) as caught:
            b3._restore_system_theme(guest, theme0)
        self.assertIn(f"is not as the preflight found it: now {b3._theme_value_state(guest)}, was {theme0}", str(caught.exception))
        self.assertIn("Remove-Item -LiteralPath", _write_scripts(guest)[1])  # it was asked for, and its absence is proved

    def test_a_key_that_never_existed_is_taken_away_again_once_it_is_empty(self) -> None:
        guest = _ThemeGuest(key=False)
        theme0 = b3._theme_value_state(guest)
        b3._set_system_theme(guest, True)
        self.assertTrue(guest.key)
        entry = b3._restore_system_theme(guest, theme0)
        self.assertEqual((guest.key, guest.value, entry["changed"]), (False, None, True))
        self.assertEqual(len(_write_scripts(guest)), 2)
        restore_script = _write_scripts(guest)[1]
        self.assertIn("Remove-ItemProperty", restore_script)
        # Only an empty key goes: one that holds the user's other theme settings stays.
        self.assertIn("if ($k -and $k.ValueCount -eq 0 -and $k.SubKeyCount -eq 0) { Remove-Item -LiteralPath", restore_script)

    def test_the_state_as_it_was_needs_no_write(self) -> None:
        guest = _ThemeGuest(value="0")
        theme0 = b3._theme_value_state(guest)
        self.assertEqual(b3._restore_system_theme(guest, theme0), {"state": theme0, "changed": False})
        self.assertEqual((len(guest.scripts), _write_scripts(guest)), (2, []))  # the preflight's reading, the restore's

    def test_a_restore_that_did_not_take_is_a_failure_not_a_note(self) -> None:
        guest = _ThemeGuest(value="1", ignored={5})  # script 5 = the restore's write: it runs, nothing changes
        theme0 = b3._theme_value_state(guest)
        b3._set_system_theme(guest, False)
        with self.assertRaises(ScenarioFailure) as caught:
            b3._restore_system_theme(guest, theme0)
        self.assertIn("did not take", str(caught.exception))


class SystemThemeFlipTest(unittest.TestCase):
    """The theme step's ``with``: the first registry write is already inside the protection."""

    def test_a_switch_whose_read_back_was_lost_is_still_put_back(self) -> None:
        guest = _ThemeGuest(value="1", fails={3})  # the flip's write ran (the value is 0 now); its read-back was lost
        theme0 = b3._theme_value_state(guest)
        with self.assertRaises(TimeoutError):
            with b3._system_theme_flipped(guest, theme0, False):
                self.fail("the checks must not run after a switch that could not be proven")
        self.assertEqual((guest.key, guest.value), (True, "1"))
        # preflight reading, the flip's write, (read-back lost), the restore's reading, its write, its read-back, its proof
        self.assertEqual((len(guest.scripts), len(_write_scripts(guest))), (7, 2))

    def test_the_theme_is_put_back_when_the_checks_inside_die_and_their_failure_is_what_is_reported(self) -> None:
        guest = _ThemeGuest(value="1")
        theme0 = b3._theme_value_state(guest)
        session = None
        with self.assertRaises(ScenarioFailure) as caught:
            with b3._system_theme_flipped(guest, theme0, False) as session:
                self.assertEqual(guest.value, "0")  # flipped while the checks run
                raise ScenarioFailure("follow-system did not follow")
        self.assertEqual((str(caught.exception), guest.value, session["restore"]["changed"]),
                         ("follow-system did not follow", "1", True))
        self.assertEqual(getattr(caught.exception, "__notes__", None), None)  # nothing to add: the restore went well

    def test_a_healthy_block_hands_its_restore_evidence_to_the_caller(self) -> None:
        guest = _ThemeGuest(value="1")
        theme0 = b3._theme_value_state(guest)
        with b3._system_theme_flipped(guest, theme0, False) as session:
            self.assertEqual(session, {"restore": None})  # not yet: the block is still running
        self.assertEqual(session["restore"], {"state": theme0, "changed": True})

    def test_a_restore_that_fails_is_raised_when_the_block_did_not_and_annotated_otherwise(self) -> None:
        guest = _ThemeGuest(value="1", ignored={5})  # script 5 = the restore's write
        theme0 = b3._theme_value_state(guest)
        with self.assertRaises(ScenarioFailure) as caught:
            with b3._system_theme_flipped(guest, theme0, False):
                pass
        self.assertIn("did not take", str(caught.exception))
        guest = _ThemeGuest(value="1", ignored={5})
        theme0 = b3._theme_value_state(guest)
        with self.assertRaises(ScenarioFailure) as caught:
            with b3._system_theme_flipped(guest, theme0, False):
                raise ScenarioFailure("follow-system did not follow")
        self.assertEqual(str(caught.exception), "follow-system did not follow")
        self.assertIn("system theme restore failed: ", " | ".join(caught.exception.__notes__))


def _agent_listing(*, explorer_windows: Sequence = (), processes: Sequence = ()) -> mock.Mock:
    """``_req`` as the agent answers it for this batch: the explorer window listing (``windows``) and the ``ps`` rows."""
    def answer(drv, cmd, args=None, *more, **kw):
        if cmd == "windows":
            return {"windows": list(explorer_windows)}
        assert cmd == "ps", (cmd, args)
        return {"processes": list(processes)}

    return mock.patch.object(b3, "_req", side_effect=answer)


# CONSTRUCTED rows on the agent's real row shape (``windows`` listing: Hwnd, Pid, Process, Title, Class); the pids are
# the ones the full runs reported: 3944 the shell of the zh-CN VM, 6584 the shell batch3-213357 ended and 6590 the
# one Windows started again at once. The start times are constructed too (UTC ticks, as ``Get-Process`` StartTime
# hands them out): what matters is that a pid names the same process only when the start time is the same.
SHELL_ROWS = [
    {"Hwnd": 0x2, "Class": "Shell_TrayWnd", "Title": "", "Pid": 3944, "Process": "explorer"},
    {"Hwnd": 0x4, "Class": "Progman", "Title": "Program Manager", "Pid": 3944, "Process": "explorer"},
]
ENDED_SHELL_ROWS = [{**row, "Pid": 6584} for row in SHELL_ROWS]
NEW_SHELL_ROWS = [{**row, "Hwnd": row["Hwnd"] + 0x10, "Pid": 6590} for row in SHELL_ROWS]
# A folder window the user has open in a process of its own (Explorer's "separate process" setting): also named
# explorer.exe, and not the shell - the restart of the shell must leave it as it is.
FOLDER_PROCESS_ROW = {"Hwnd": 0x9, "Class": "CabinetWClass", "Title": "文档", "Pid": 5000, "Process": "explorer"}
T3944 = 638900000000000000
T6584 = T3944 + 1000
T6590 = T3944 + 2000
T_OTHER = T3944 + 3000
QUIET_BEFORE = "COUNT=0\r\nURLS="


def _reading(*instances: tuple[int, int], busy: int = 0) -> str:
    """The read-only call's reply (``_EXPLORER_OWNER_READ_PS``): these process instances own the shell's windows."""
    return "SHELL=" + ",".join(f"{pid}|{ticks}" for pid, ticks in instances) + f"\r\nBUSY={busy}\r\nERR=0\r\nWHY="


READ_NONE = "SHELL=\r\nBUSY=0\r\nERR=0\r\nWHY="
READ_FAILED = "SHELL=\r\nBUSY=-1\r\nERR=1\r\nWHY=window could not be read: GetWindowTextLength failed, Win32 error 5, hwnd 123"
QUIET_REPLY = f"COUNT=0\r\nURLS=\r\nBUSY=0\r\nWHY=\r\nSHELL=3944|{T3944}\r\nPIDS=3944\r\nLEFT=0\r\nNEW="


def _alive(*instances: tuple[int, int]) -> str:
    """The look-up call's reply (``_instances_alive_ps``): these of the asked-for instances are still running."""
    return "ALIVE=" + ",".join(f"{pid}|{ticks}" for pid, ticks in instances) + "\r\nERR=0\r\nWHY="


ALIVE_NONE = "ALIVE=\r\nERR=0\r\nWHY="


def _listing_then(windows: Sequence) -> mock.Mock:
    """``_req`` as the agent answers it while the desktop changes under the batch: the first ``windows`` listing
    (the check before the stop call) shows the shell and nothing busy, every later one shows ``windows``."""
    listings = []

    def answer(drv, cmd, args=None, *more, **kw):
        assert cmd == "windows", (cmd, args)
        listings.append(1)
        return {"windows": list(windows) if len(listings) > 1 else list(SHELL_ROWS)}

    return mock.patch.object(b3, "_req", side_effect=answer)


def _stop(replies: Sequence, windows: Sequence = (), listing: Sequence | None = None) -> tuple[_DesktopDriver, dict, mock.Mock]:
    """``_stop_explorer_if_quiet`` on a driver that answers ``replies`` in order, over an agent whose listing shows the
    shell first (or ``listing`` throughout) and ``windows`` afterwards."""
    driver = _DesktopDriver([], replies=list(replies))
    patch = _agent_listing(explorer_windows=listing) if listing is not None else _listing_then(windows)
    with patch as req:
        result = b3._stop_explorer_if_quiet(driver, None)
    return driver, result, req


def _one_stop_script(driver: _DesktopDriver) -> str:
    """The one script that ends processes; the reading and the stop-less looks end nothing."""
    stopping = [s for s in driver.scripts if "Stop-Process" in s]
    assert len(stopping) == 1, [s[:80] for s in driver.scripts]
    return stopping[0]


class ExplorerStopTest(unittest.TestCase):
    """``_stop_explorer_if_quiet`` on constructed replies. The call order: the activity check (a listing and a COUNT),
    a read-only reading of the shell's owners as process instances, the stop call, and - when nothing was stopped - a
    look afterwards, or after a lost reply the read-only reading again. The stop is sent once, never repeated."""

    def test_the_shell_is_ended_by_one_call_that_counts_the_users_windows_again_first(self) -> None:
        driver, result, req = _stop([QUIET_BEFORE, _reading((3944, T3944)), QUIET_REPLY])
        self.assertEqual(
            result,
            {
                "stopped": True, "pids": [3944], "newPids": [], "shellOwners": [3944], "shellInstances": [f"3944|{T3944}"],
                "folderWindows": 0, "folderWindowUrls": [], "busyWindows": 0, "busyUnreadable": "",
            },
        )
        self.assertEqual(len(driver.scripts), 3)  # the check, the reading before, the stop - nothing after
        self.assertEqual(
            req.call_args_list,
            [mock.call(driver, "windows", {"process": "explorer", "all": True})],  # the check before - nothing is looked at afterwards
        )
        self.assertEqual(driver.scripts[1], b3._EXPLORER_OWNER_READ_PS)
        self.assertNotIn("Stop-Process", driver.scripts[1])
        stop = driver.scripts[2]
        self.assertEqual(_one_stop_script(driver), stop)
        self.assertIn("'COUNT=' + $n; 'URLS=' + ($urls -join ';'); ", stop)
        self.assertLess(stop.index("'COUNT=' + $n"), stop.index("'BUSY=' + $busy"))
        self.assertLess(stop.index("'BUSY=' + $busy"), stop.index("if ($n -eq 0 -and $busy -eq 0) {"))
        self.assertLess(stop.index("if ($n -eq 0 -and $busy -eq 0) {"), stop.index("Stop-Process -Id $ids -Force"))
        self.assertLess(stop.index("Stop-Process -Id $ids -Force"), stop.index("'LEFT=' + $left.Count"))
        self.assertIn("$left = @($shellIds | Where-Object { $f = $_ -split '\\|'; $p = Get-Process -Id ([int]$f[0]) -ErrorAction SilentlyContinue; $null -ne $p -and $p.StartTime.ToUniversalTime().Ticks -eq [long]$f[1] }); ", stop)
        self.assertIn("'NEW=' + ($new -join ','); 'NEWWHY=' + $newWhy }", stop)

    def test_the_shell_windows_starts_again_at_once_is_not_a_survivor(self) -> None:
        # Constructed: the stop call names 6584 as the shell and ends it; the reading right after names 6590, the shell
        # Windows started again at once (what full run batch3-213357 reported).
        reply = f"COUNT=0\r\nURLS=\r\nBUSY=0\r\nWHY=\r\nSHELL=6584|{T6584}\r\nPIDS=6584\r\nLEFT=0\r\nNEW=6590|{T6590}"
        _, result, _ = _stop([QUIET_BEFORE, _reading((6584, T6584)), reply, "COUNT=2\r\nURLS="])
        self.assertEqual(
            (result["stopped"], result["pids"], result["newPids"], result["shellOwners"], result["shellInstances"]),
            (True, [6584], [6590], [6584], [f"6584|{T6584}"]),
        )

    def test_a_folder_window_opened_after_the_first_check_ends_nothing(self) -> None:
        driver, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), f"COUNT=1\r\nURLS=file:///C:/Users/Public\r\nBUSY=0\r\nWHY=\r\nSHELL=3944|{T3944}"], windows=SHELL_ROWS + [FOLDER_PROCESS_ROW])
        self.assertEqual(
            (result["stopped"], result["folderWindows"], result["folderWindowUrls"], result["busyWindows"]),
            (False, 1, ["file:///C:/Users/Public"], 0),
        )
        self.assertEqual(result["observedAfterwards"], {"running": [3944, 5000], "windowCount": 3})
        self.assertEqual(_one_stop_script(driver), driver.scripts[2])

    def test_a_desktop_in_use_before_the_call_ends_nothing(self) -> None:
        # Constructed: the check before the stop call finds the user's folder window (count 1, and a CabinetWClass
        # window in a process of its own). Nothing is sent that could end a process - neither the reading before the
        # stop nor the stop call itself.
        driver, result, req = _stop(
            [f"COUNT=1\r\nURLS=file:///C:/Users/Public", _reading((3944, T3944)), QUIET_REPLY],
            windows=SHELL_ROWS + [FOLDER_PROCESS_ROW], listing=SHELL_ROWS + [FOLDER_PROCESS_ROW],
        )
        self.assertEqual(
            (result["stopped"], result["conflict"], result["folderWindows"], result["fileOperationWindows"], result["shellOwners"]),
            (False, True, 1, [{"hwnd": 0x9, "class": "CabinetWClass", "title": "文档"}], [3944]),
        )
        self.assertEqual(len(driver.scripts), 1)  # the check alone
        self.assertNotIn("Stop-Process", driver.scripts[0])
        self.assertEqual(req.call_args_list, [mock.call(driver, "windows", {"process": "explorer", "all": True})])

    def test_an_unreadable_folder_count_is_treated_like_a_desktop_in_use(self) -> None:
        driver, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), f"COUNT=-1\r\nURLS=\r\nBUSY=0\r\nWHY=\r\nSHELL=3944|{T3944}"])
        self.assertEqual((result["stopped"], result["folderWindows"]), (False, -1))
        self.assertEqual(_one_stop_script(driver), driver.scripts[2])

    def test_a_reply_that_reports_no_shell_owner_together_with_ended_processes_or_named_owners_is_refused(self) -> None:
        # Constructed: the stop call says it found no window that names the shell (NOSHELL) and, in the same breath,
        # names an owner or a process it ended - the reply contradicts itself, and nothing of it is believed.
        for lines in ("SHELL=\r\nPIDS=3944\r\nLEFT=0\r\nNEW=", f"SHELL=3944|{T3944}\r\nPIDS=\r\nLEFT=0\r\nNEW="):
            with self.subTest(lines=lines):
                with self.assertRaises(b3.ScenarioFailure) as raised:
                    _stop([QUIET_BEFORE, _reading((3944, T3944)), f"COUNT=0\r\nURLS=\r\nBUSY=0\r\nWHY=\r\n{lines}\r\nNOSHELL=1"])
                self.assertIn("reports no shell owner window but ended processes or named owners", str(raised.exception))

    def test_a_lost_reply_is_answered_by_a_reading_and_a_look_at_the_original_instance_not_by_a_second_stop(self) -> None:
        # Constructed: the stop call's reply never arrives; the read-only reading afterwards names no shell owner,
        # and the look at the original instance by pid and start time finds it gone. That is the proof of the stop.
        driver, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), TimeoutError("agent did not answer"), READ_NONE, ALIVE_NONE])
        self.assertEqual(
            result,
            {
                "stopped": True, "pids": [], "newPids": [], "shellOwners": [3944], "shellOwnersBefore": [3944],
                "shellBefore": {3944: T3944}, "shellOwnersAfter": [], "shellAfter": {},
                "confirmedAfterLostResponse": True, "lostResponse": "TimeoutError: agent did not answer",
            },
        )
        self.assertEqual(len(driver.scripts), 5)
        self.assertEqual(driver.scripts[3], b3._EXPLORER_OWNER_READ_PS)
        self.assertNotIn("Stop-Process", driver.scripts[3])
        self.assertEqual(driver.scripts[4], b3._instances_alive_ps({3944: T3944}))
        _one_stop_script(driver)

    def test_a_shell_that_came_back_under_a_new_process_id_after_a_lost_reply_counts_as_stopped(self) -> None:
        _, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), SystemExit("ssh timed out"), _reading((6590, T6590)), ALIVE_NONE])
        self.assertEqual(
            (result["stopped"], result["newPids"], result["shellAfter"], result["lostResponse"]),
            (True, [6590], {6590: T6590}, "SystemExit: ssh timed out"),
        )

    def test_a_shell_that_survived_a_lost_reply_is_reported_and_the_stop_is_not_repeated(self) -> None:
        driver, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), TimeoutError("agent did not answer"), _reading((3944, T3944)), _alive((3944, T3944))])
        self.assertEqual(
            (result["stopped"], result["stillRunning"], result["survivingInstances"], result["shellAfter"]),
            (False, True, [f"3944|{T3944}"], {3944: T3944}),
        )
        self.assertNotIn("pids", result)
        self.assertNotIn("confirmedAfterLostResponse", result)
        self.assertEqual(len(driver.scripts), 5)
        self.assertEqual(driver.scripts[3], b3._EXPLORER_OWNER_READ_PS)
        _one_stop_script(driver)

    def test_a_pid_handed_to_a_new_process_after_a_lost_reply_is_not_the_original_instance(self) -> None:
        # Windows hands a pid to a new process once the old one is gone. The reading names pid 3944 again, with
        # another start time: the original instance is gone, and what runs under the pid is a new process (here: the
        # shell Windows started again) - not a survivor. By pid alone it read as "the shell survived".
        _, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), TimeoutError("agent did not answer"), _reading((3944, T_OTHER)), ALIVE_NONE])
        self.assertEqual(
            (result["stopped"], result["newPids"], result["shellAfter"], result["shellBefore"]),
            (True, [3944], {3944: T_OTHER}, {3944: T3944}),
        )
        self.assertNotIn("stillRunning", result)
        self.assertTrue(result["confirmedAfterLostResponse"])

    def test_another_explorer_kept_alive_does_not_pass_for_a_shell_that_survived_a_lost_reply(self) -> None:
        # The folder window's process (5000) is named explorer.exe too and was rightly left alone. The reading after
        # the lost reply names no shell owner at all: the original instance is gone (2026-12-15: a read-back by
        # process name took the one that was kept for a shell that survived).
        _, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), TimeoutError("agent did not answer"), READ_NONE, ALIVE_NONE], windows=SHELL_ROWS + [FOLDER_PROCESS_ROW])
        self.assertEqual((result["stopped"], result["newPids"]), (True, []))

    def test_a_lost_reply_whose_read_back_failed_is_an_unknown_outcome_never_a_stopped_shell(self) -> None:
        # The agent's answer to the read-only call is missing, cut, without its ERR= line, or says ERR=1: none of them
        # is a reading of the shell. Each is "not known" - stopped stays False - and the reason is kept for the report.
        unreadable = {
            "empty reply": "",
            "no ERR= line": "SHELL=\r\nBUSY=0\r\nWHY=",
            "no SHELL= line": "BUSY=0\r\nERR=0\r\nWHY=",
            "ERR=1": READ_FAILED,
            "malformed instance": f"SHELL=3944\r\nBUSY=0\r\nERR=0\r\nWHY=",
        }
        for case, reply in unreadable.items():
            with self.subTest(case):
                driver, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), TimeoutError("agent did not answer"), reply])
                self.assertFalse(result["stopped"])
                self.assertTrue(result["outcomeUnknown"])
                self.assertTrue(result["readBackError"], "the reason must be reported")
                self.assertIsNone(result["shellAfter"])
                self.assertEqual(result["shellBefore"], {3944: T3944})
                self.assertNotIn("pids", result)
                self.assertNotIn("newPids", result)
                self.assertNotIn("confirmedAfterLostResponse", result)
                self.assertEqual(len(driver.scripts), 4)
                _one_stop_script(driver)

    def test_a_lost_reply_and_a_read_back_that_gets_no_answer_ends_the_check_as_unknown(self) -> None:
        # Nobody answers the read-only call either (the agent is gone): the check cannot conclude, says so with both
        # errors, and the stop is still not repeated.
        driver = _DesktopDriver([], replies=[QUIET_BEFORE, _reading((3944, T3944)), TimeoutError("agent did not answer"), WvmError("AGENT_UNREACHABLE", "ssh: connect timed out")])
        with _listing_then(SHELL_ROWS):
            with self.assertRaises(ScenarioFailure) as caught:
                b3._stop_explorer_if_quiet(driver, None)
        message = str(caught.exception)
        self.assertIn("did not answer (TimeoutError: agent did not answer)", message)
        self.assertIn("WvmError(AGENT_UNREACHABLE): ssh: connect timed out", message)
        self.assertIn("outcome is unknown", message)
        self.assertEqual(len(driver.scripts), 4)
        _one_stop_script(driver)

    def test_a_script_that_failed_is_never_reported_as_stopped_whatever_the_shell_reads(self) -> None:
        # The agent's own failure record for the command (COMMAND_FAILED: an exception escaped the eval). The reply
        # that would have named what was ended is missing: stopped stays False - also when the reading afterwards
        # shows the original instance gone (the script ended the shell before it failed).
        for case, reply, still, after in (
            ("original gone", READ_NONE, [], []),
            ("original still running", _reading((3944, T3944)), [f"3944|{T3944}"], [3944]),
            ("pid handed to a new process", _reading((3944, T_OTHER)), [], [3944]),
            ("reading failed", READ_FAILED, None, None),
        ):
            with self.subTest(case):
                driver, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), wvm.ScriptFailedError("Stop-Process : 拒绝访问", code="COMMAND_FAILED"), reply])
                self.assertEqual(
                    (result["stopped"], result["scriptFailed"], result["agentCode"], result["originalsStillRunning"]),
                    (False, True, "COMMAND_FAILED", still),
                )
                self.assertIn("Stop-Process : 拒绝访问", result["error"])
                self.assertEqual(result["shellBefore"], {3944: T3944})
                self.assertEqual(result["shellOwnersAfter"], after)
                self.assertNotIn("pids", result)
                self.assertNotIn("confirmedAfterLostResponse", result)
                self.assertEqual(len(driver.scripts), 4)
                self.assertEqual(driver.scripts[3], b3._EXPLORER_OWNER_READ_PS)
                _one_stop_script(driver)
                # And the step reports it as FAIL. Only the reading that shows the original instance alive may say
                # that this is not counted as "the shell was kept"; a reading that shows it gone says no such thing.
                verdict = b3._explorer_step_verdict(result)[1]
                self.assertEqual(b3._explorer_step_verdict(result)[0], "FAIL")
                self.assertEqual("不按「保持原样」记" in verdict, case == "original still running")

    def test_a_powershell_error_record_is_a_script_that_ran_and_failed(self) -> None:
        # The other failure path: the agent's ok reply with PowerShell's error record (a refused Add-Type names the
        # type in its text - the kind is not judged by that text).
        reply = "Add-Type : Cannot add type. The type name 'WvmShellWindows' already exists."
        _, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), wvm.ScriptFailedError(reply), _reading((3944, T3944))])
        self.assertEqual((result["stopped"], result["scriptFailed"], result["agentCode"]), (False, True, "SCRIPT_FAILED"))
        self.assertIn("Add-Type", result["error"])
        self.assertEqual(result["originalsStillRunning"], [f"3944|{T3944}"])
        self.assertEqual(b3._explorer_step_verdict(result)[0], "FAIL")
        self.assertIn("仍在运行", b3._explorer_step_verdict(result)[1])

    def test_a_reply_that_lost_its_tail_to_a_refused_stop_process_is_not_stopped(self) -> None:
        # Constructed: Stop-Process refused, the script stopped on its throw, and the reply is cut after the line it
        # printed last. None of these says "ended, and nothing left" - each is refused.
        head = f"COUNT=0\r\nURLS=\r\nBUSY=0\r\nWHY=\r\nSHELL=3944|{T3944}\r\n"
        refused = {
            "nothing": ("", "did not report the folder windows"),
            "no PIDS= line": (head + "LEFT=0\r\nNEW=", "names no shell owner"),
            "no SHELL= line": ("COUNT=0\r\nURLS=\r\nBUSY=0\r\nWHY=\r\nPIDS=3944\r\nLEFT=0\r\nNEW=", "names no shell owner"),
            "no NEW= line": (head + "PIDS=3944\r\nLEFT=0\r\n", "did not report the shell owners it saw after the stop"),
            "no LEFT= line": (head + "PIDS=3944\r\nNEW=", "did not report what was left"),
            "SHELL= not an instance": ("COUNT=0\r\nURLS=\r\nBUSY=0\r\nWHY=\r\nSHELL=3944\r\nPIDS=3944\r\nLEFT=0\r\nNEW=", "did not report a process instance"),
            "NEW= not an instance": (head + "PIDS=3944\r\nLEFT=0\r\nNEW=6590", "did not report a process instance"),
        }
        for case, (reply, expected) in refused.items():
            with self.subTest(case):
                with self.assertRaises(ScenarioFailure) as caught:
                    _stop([QUIET_BEFORE, _reading((3944, T3944)), reply])
                self.assertIn(expected, str(caught.exception))

    def test_a_shell_that_is_still_running_after_the_stop_is_a_failure(self) -> None:
        with self.assertRaisesRegex(ScenarioFailure, "still running after Stop-Process"):
            _stop([QUIET_BEFORE, _reading((3944, T3944)), QUIET_REPLY.replace("LEFT=0", "LEFT=1")])

    def test_processes_ended_that_are_not_exactly_the_shell_owners_are_a_failure(self) -> None:
        # The call ends what it verified, all of it and nothing else: a pid more than the owners (a process that is
        # not the shell) or one less (an owner left running) is not a reply that can be read as "the shell was
        # stopped" - formerly the extra pid was dropped and the missing one passed.
        head = f"COUNT=0\r\nURLS=\r\nBUSY=0\r\nWHY=\r\nSHELL=3944|{T3944},{5000}|{T_OTHER}\r\n"
        for case, reply in (
            ("one ended more", f"COUNT=0\r\nURLS=\r\nBUSY=0\r\nWHY=\r\nSHELL=3944|{T3944}\r\nPIDS=3944,5000\r\nLEFT=0\r\nNEW="),
            ("one ended less", head + "PIDS=3944\r\nLEFT=0\r\nNEW="),
        ):
            with self.subTest(case):
                with self.assertRaisesRegex(ScenarioFailure, "not exactly the shell's owners"):
                    _stop([QUIET_BEFORE, _reading((3944, T3944), (5000, T_OTHER)), reply])

    def test_a_process_ended_that_is_reported_as_the_new_shell_is_a_failure(self) -> None:
        # The reading after the stop names the very instance the call just ended as the shell it sees now: the two
        # lines contradict each other, and "stopped" is not read off that. (A pid handed to a new process does not
        # show up here - see the test after it: the reading names instances, start time included.)
        with self.assertRaisesRegex(ScenarioFailure, "reports a process instance it ended as the shell"):
            _stop([QUIET_BEFORE, _reading((3944, T3944)), QUIET_REPLY.replace("NEW=", f"NEW=3944|{T3944}")])

    def test_a_new_shell_that_cannot_be_read_after_the_stop_is_reported_not_guessed(self) -> None:
        _, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), QUIET_REPLY + "\r\nNEWWHY=owner of a Shell_TrayWnd window cannot be verified (pid 6590)"])
        self.assertTrue(result["stopped"])
        self.assertEqual(result["newPids"], [])
        self.assertEqual(result["newShellUnreadable"], "owner of a Shell_TrayWnd window cannot be verified (pid 6590)")

    def test_nothing_is_sent_when_no_window_names_the_shell_before_the_stop(self) -> None:
        driver, result, _ = _stop([QUIET_BEFORE], listing=[])
        self.assertEqual((result["stopped"], result["shellOwnerNotFound"]), (False, True))
        self.assertEqual(len(driver.scripts), 1)
        self.assertNotIn("Stop-Process", driver.scripts[0])

    def test_nothing_is_sent_when_the_owners_cannot_be_read_before_the_stop(self) -> None:
        # Without the reading of the owners as instances a lost reply could not be judged: the stop is not sent.
        for case, reply in (("ERR=1", READ_FAILED), ("empty", ""), ("no ERR= line", "SHELL=3944|3944\r\nBUSY=0\r\nWHY=")):
            with self.subTest(case):
                driver, result, _ = _stop([QUIET_BEFORE, reply])
                self.assertFalse(result["stopped"])
                self.assertTrue(result["shellUnreadable"])
                self.assertNotIn("Stop-Process", "".join(driver.scripts))
                self.assertEqual(len(driver.scripts), 2)
                self.assertEqual(b3._explorer_step_verdict(result)[0], "WARN")
                self.assertIn("外壳属主读取失败", b3._explorer_step_verdict(result)[1])
        driver, result, _ = _stop([QUIET_BEFORE, wvm.ScriptFailedError("Add-Type : Cannot add type.", code="SCRIPT_FAILED")])
        self.assertEqual((result["stopped"], bool(result["shellUnreadable"])), (False, True))
        self.assertIn("the reading script failed [SCRIPT_FAILED]: Add-Type : Cannot add type.", result["shellUnreadable"])
        self.assertNotIn("Stop-Process", "".join(driver.scripts))

    def test_nothing_is_sent_when_the_reading_before_the_stop_names_no_owner_at_all(self) -> None:
        # Constructed: the listing named the shell (3944), and the reading right before the stop names no owner - the
        # taskbar went in between, or the enumeration missed it. A stop sent now would end processes that nothing
        # verified to be the shell's owners, and a lost reply could not be judged: it is not sent (2026-12-15, review
        # P1-2). The owners the listing named stay in the report.
        for case, reply in (("SHELL= empty", _reading()), ("no owner window", READ_NONE)):
            with self.subTest(case):
                # The third reply is the stop's own, for a run that sends it: then the stop stands - the failure.
                driver, result, _ = _stop([QUIET_BEFORE, reply, QUIET_REPLY])
                self.assertEqual((result["stopped"], result["shellOwnerNotFound"]), (False, True))
                self.assertEqual(result["shellOwners"], [3944])
                for not_in in ("scriptFailed", "pids", "confirmedAfterLostResponse", "outcomeUnknown"):
                    self.assertNotIn(not_in, result)
                self.assertEqual(len(driver.scripts), 2)
                self.assertEqual(driver.scripts[1], b3._EXPLORER_OWNER_READ_PS)
                self.assertNotIn("Stop-Process", "".join(driver.scripts))
                self.assertEqual(b3._explorer_step_verdict(result)[0], "WARN")
                self.assertIn("没有窗口指明外壳进程", b3._explorer_step_verdict(result)[1])
        # The script's own re-read in the middle of the stop call, naming no owner to end: the same verdict.
        driver, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), "COUNT=0\r\nURLS=\r\nBUSY=0\r\nWHY=\r\nSHELL=\r\nNOSHELL=1\r\nPIDS=\r\nNEW="])
        self.assertEqual((result["stopped"], result["shellOwnerNotFound"]), (False, True))

    def test_a_lost_reply_is_not_confirmed_by_an_enumeration_that_misses_the_shell(self) -> None:
        # Constructed: the stop call's reply never arrives; the window enumeration afterwards names no owner - the
        # taskbar went (the shell is going down, or the enumeration missed it) - and the direct look at the original
        # instance, by pid and start time, says it is still running. The enumeration alone passed for that proof
        # (2026-12-15, review P1-2): only the direct look can say "gone", and here it says the opposite.
        driver, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), TimeoutError("agent did not answer"), READ_NONE, _alive((3944, T3944))])
        self.assertEqual(
            (result["stopped"], result["stillRunning"], result["survivingInstances"], result["lostResponse"]),
            (False, True, [f"3944|{T3944}"], "TimeoutError: agent did not answer"),
        )
        self.assertEqual(result["shellAfter"], {})
        self.assertNotIn("confirmedAfterLostResponse", result)
        self.assertNotIn("pids", result)
        self.assertEqual(len(driver.scripts), 5)
        self.assertEqual(driver.scripts[3], b3._EXPLORER_OWNER_READ_PS)
        self.assertEqual(driver.scripts[4], b3._instances_alive_ps({3944: T3944}))
        _one_stop_script(driver)
        self.assertEqual(b3._explorer_step_verdict(result)[0], "FAIL")
        # Either reading that still shows an original instance wins: the enumeration names it, the look does not.
        _, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), TimeoutError("agent did not answer"), _reading((3944, T3944)), ALIVE_NONE])
        self.assertEqual((result["stopped"], result["stillRunning"], result["survivingInstances"]), (False, True, [f"3944|{T3944}"]))

    def test_a_lost_reply_is_confirmed_only_after_every_original_instance_was_looked_up_and_found_gone(self) -> None:
        # The enumeration names nothing; the look is asked for every original instance by pid AND start time and
        # finds none of them: that - and only that - is the proof of the stop after a lost reply. The look ends
        # nothing, needs no window and no process name, and leaves nothing behind in the agent's runspace.
        driver, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944), (6584, T6584)), TimeoutError("agent did not answer"), READ_NONE, ALIVE_NONE])
        self.assertEqual(
            (result["stopped"], result["confirmedAfterLostResponse"], result["newPids"], result["shellOwners"]),
            (True, True, [], [3944, 6584]),
        )
        look = driver.scripts[4]
        self.assertEqual(look, b3._instances_alive_ps({3944: T3944, 6584: T6584}))
        self.assertTrue(look.startswith("$ErrorActionPreference = 'Stop'; "))
        self.assertIn(f"$want = @('3944|{T3944}', '6584|{T6584}'); ", look)
        self.assertIn("foreach ($w in $want) { $f = $w -split '\\|'; $p = Get-Process -Id ([int]$f[0]) -ErrorAction SilentlyContinue; ", look)
        self.assertIn("if ($null -eq $p) { continue }; if ($p.StartTime.ToUniversalTime().Ticks -eq [long]$f[1]) { $alive += $w } } ", look)
        self.assertIn("'ALIVE=' + ($alive -join ','); if ($why -eq '') { 'ERR=0' } else { 'ERR=1' }; 'WHY=' + $why", look)
        for not_in in ("Stop-Process", "[WvmShellWindows]", "EnumWindows", "Get-Process -Name", "function "):
            self.assertNotIn(not_in, look)
        self.assertTrue(look.isascii())
        self.assertEqual(len(driver.scripts), 5)
        _one_stop_script(driver)
        # The look is asked for exactly the instances the stop was aimed at, in the reading's stamp (UTC ticks).
        self.assertIn(f"$want = @('3944|{T3944}', '6584|{T6584}'); ", b3._instances_alive_ps({6584: T6584, 3944: T3944}))
        self.assertEqual(b3._instances_alive_ps({}).count("Get-Process"), 1)

    def test_a_lost_reply_whose_look_at_the_original_instance_cannot_be_taken_is_an_unknown_outcome(self) -> None:
        # The enumeration named nothing, but the look at the original instance did not answer, is cut, has no ERR=
        # line, says ERR=1, or names something that is not a process instance: "not known", never "gone". The stop is
        # not repeated, and the enumeration's reading and the reason are kept for the report.
        unreadable = {
            "empty reply": "",
            "no ERR= line": "ALIVE=\r\nWHY=",
            "no ALIVE= line": "ERR=0\r\nWHY=",
            "ERR=1": "ALIVE=\r\nERR=1\r\nWHY=Get-Process : Access is denied\r\n",
            "malformed instance": "ALIVE=3944\r\nERR=0\r\nWHY=",
        }
        for case, reply in unreadable.items():
            with self.subTest(case):
                driver, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), TimeoutError("agent did not answer"), READ_NONE, reply])
                self.assertEqual((result["stopped"], result["outcomeUnknown"], result["lostResponse"]), (False, True, "TimeoutError: agent did not answer"))
                self.assertTrue(result["readBackError"], "the reason must be reported")
                self.assertEqual(result["shellAfter"], {})
                for not_in in ("stillRunning", "pids", "newPids", "confirmedAfterLostResponse"):
                    self.assertNotIn(not_in, result)
                self.assertEqual(len(driver.scripts), 5)
                _one_stop_script(driver)
                verdict = b3._explorer_step_verdict(result)
                self.assertEqual((verdict[0], "结果未知" in verdict[1]), ("FAIL", True))
        # And when the look's call itself fails: nobody answers, or the script does not run.
        for case, failure, code in (
            ("nobody answers", WvmError("AGENT_UNREACHABLE", "ssh: connect timed out"), "AGENT_UNREACHABLE"),
            ("script failed", wvm.ScriptFailedError("Add-Type : Cannot add type.", code="SCRIPT_FAILED"), "SCRIPT_FAILED"),
        ):
            with self.subTest(case):
                driver, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), TimeoutError("agent did not answer"), READ_NONE, failure])
                self.assertEqual((result["stopped"], result["outcomeUnknown"]), (False, True))
                self.assertIn(code, result["readBackError"])
                self.assertEqual(result["shellAfter"], {})
                self.assertEqual(len(driver.scripts), 5)
                self.assertEqual(b3._explorer_step_verdict(result)[0], "FAIL")

    def test_a_pid_handed_to_a_new_process_after_the_stop_is_the_new_shell_not_a_process_that_was_ended(self) -> None:
        # Constructed: the reading after the stop names pid 3944 with another start time - Windows handed the pid to
        # the shell it started again (or to any other process). By pid alone it read as "a process the call ended is
        # the shell it sees now" (2026-12-15, review P2 G5); by instance it is the new shell, and the stop stands.
        _, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), QUIET_REPLY.replace("NEW=", f"NEW=3944|{T_OTHER}")])
        self.assertEqual(
            (result["stopped"], result["pids"], result["newPids"], result["shellInstances"]),
            (True, [3944], [3944], [f"3944|{T3944}"]),
        )

    def test_a_reply_that_says_the_desktop_was_not_quiet_and_ends_processes_is_refused(self) -> None:
        # Constructed: the stop call's own count or reading says the desktop is in use (a folder window, a copy in
        # progress, a reading that failed: BUSY=-1) or gives no count at all, and the same reply names processes it
        # ended. The script ends something only when COUNT is 0 and BUSY is 0, so the reply contradicts itself and
        # none of it is believed (docs/WIN11-VM.md step 13 (4)). BUSY=-1 with a PIDS= line passed for "ended
        # nothing" before (2026-12-15, review P2 G4).
        head = "COUNT=0\r\nURLS=\r\n"
        tail = f"SHELL=3944|{T3944}\r\nPIDS=3944\r\nLEFT=0\r\nNEW="
        for case, reply in (
            ("BUSY=-1", f"{head}BUSY=-1\r\nWHY=window could not be read: GetWindowText failed, Win32 error 5, hwnd 123\r\n{tail}"),
            ("BUSY=1", f"{head}BUSY=1\r\nWHY=\r\n{tail}"),
            ("COUNT=1", f"COUNT=1\r\nURLS=file:///C:/Users/Public\r\nBUSY=0\r\nWHY=\r\n{tail}"),
            ("COUNT=-1", f"COUNT=-1\r\nURLS=\r\nBUSY=0\r\nWHY=\r\n{tail}"),
            ("no BUSY= line", f"{head}WHY=\r\n{tail}"),
        ):
            with self.subTest(case):
                with self.assertRaisesRegex(b3.ScenarioFailure, "was not quiet") as raised:
                    _stop([QUIET_BEFORE, _reading((3944, T3944)), reply])
                self.assertIn("PIDS=3944", str(raised.exception))

    def test_a_quiet_desktop_without_a_shell_owner_window_ends_nothing(self) -> None:
        # Constructed: between the reading and the stop call the taskbar went (a shell that is restarting itself).
        reply = f"COUNT=0\r\nURLS=\r\nBUSY=0\r\nWHY=\r\nSHELL=\r\nNOSHELL=1\r\nPIDS=\r\nNEW=3944|{T3944}"
        driver, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), reply])
        self.assertEqual((result["stopped"], result["shellOwnerNotFound"], result["newPids"]), (False, True, [3944]))
        stop = driver.scripts[2]
        # What was printed is the else branch's; Stop-Process sits in the branch for owners, which saw none.
        self.assertLess(stop.index("if ($ids.Count -gt 0) { "), stop.index("Stop-Process -Id $ids -Force"))
        self.assertLess(stop.index("Stop-Process -Id $ids -Force"), stop.index("} else { 'NOSHELL=1'; 'PIDS=' }"))
        self.assertEqual(stop.count("Stop-Process"), 1)
        self.assertNotIn("newShellUnreadable", result)

    def test_a_copy_progress_window_seen_by_the_stop_call_ends_nothing(self) -> None:
        # Constructed: a copy the user starts after the first check; the call's own reading sees it.
        driver, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), f"COUNT=0\r\nURLS=\r\nBUSY=1\r\nWHY=\r\nSHELL=3944|{T3944}"], windows=SHELL_ROWS)
        self.assertEqual((result["stopped"], result["busyWindows"], result["folderWindows"]), (False, 1, 0))
        self.assertEqual(_one_stop_script(driver), driver.scripts[2])
        self.assertEqual(result["observedAfterwards"]["windowCount"], 2)

    def test_the_reading_that_decided_is_the_evidence_the_report_gets(self) -> None:
        # A busy desktop: the script ended nothing, so its reply names no process (a reply that is busy and names
        # processes anyway is refused - see the test above).
        _, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), "COUNT=1\r\nURLS=file:///C:/Users/x;file:///D:/y\r\nBUSY=2\r\nWHY=\r\nSHELL=3944|3944\r\nNEW="])
        self.assertEqual((result["folderWindows"], result["folderWindowUrls"], result["busyWindows"]), (1, ["file:///C:/Users/x", "file:///D:/y"], 2))
        self.assertEqual(b3._explorer_step_verdict(result), (
            "WARN", "未执行：终止前复查检测到 1 个资源管理器文件夹窗口、2 个文件操作窗口；为不销毁用户现场，explorer.exe 保持原样",
        ))

    def test_a_missing_or_unreadable_busy_count_ends_nothing(self) -> None:
        # Constructed: the reading inside the stop call failed (GetWindowTextLength failed on a window that closed
        # meanwhile on a desktop that is not this one): BUSY=-1 with the reason, and no process is ended.
        failed = f"COUNT=0\r\nURLS=\r\nBUSY=-1\r\nWHY=window could not be read: GetWindowTextLength failed, Win32 error 5, hwnd 123\r\nSHELL="
        for reply in (failed, f"COUNT=0\r\nURLS=\r\nSHELL=3944|{T3944}\r\nWHY="):
            with self.subTest(reply[:40]):
                driver, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), reply])
                self.assertFalse(result["stopped"])
                self.assertEqual(_one_stop_script(driver), driver.scripts[2])
                self.assertEqual(b3._explorer_step_verdict(result)[0], "WARN")
                self.assertIn("文件操作窗口无法读取", b3._explorer_step_verdict(result)[1])
        _, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), failed])
        self.assertEqual(result["busyWindows"], -1)
        self.assertEqual(result["busyUnreadable"], "window could not be read: GetWindowTextLength failed, Win32 error 5, hwnd 123")

    def test_an_enumeration_that_could_not_read_a_window_ends_nothing(self) -> None:
        # Constructed: ``List()`` threw on a window it could not read; the reading says so and counts nothing.
        reply = "COUNT=0\r\nURLS=\r\nBUSY=-1\r\nWHY=window could not be read: EnumWindows failed, Win32 error 87\r\nSHELL="
        driver, result, _ = _stop([QUIET_BEFORE, _reading((3944, T3944)), reply])
        self.assertEqual((result["stopped"], result["busyWindows"], result["busyUnreadable"]), (False, -1, "window could not be read: EnumWindows failed, Win32 error 87"))
        self.assertEqual(_one_stop_script(driver), driver.scripts[2])

    def test_the_stop_call_ends_only_the_verified_shell_owners(self) -> None:
        stop = b3._EXPLORER_STOP_IF_QUIET_PS
        self.assertIn("Add-Type -TypeDefinition '", stop)
        self.assertIn("[WvmShellWindows]::List()", stop)
        self.assertIn("$taskbars = @('Shell_TrayWnd', 'Shell_SecondaryTrayWnd'); ", stop)
        self.assertIn("$ids = @($shellIds | ForEach-Object { [int](($_ -split '\\|')[0]) }); ", stop)
        self.assertIn("'SHELL=' + ($shellIds -join ','); ", stop)
        self.assertIn("'PIDS=' + ($ids -join ','); ", stop)
        self.assertIn("if ($taskbars -contains $cls) { $owners += $inst }; ", stop)
        self.assertIn("if ($p.ProcessName -ieq 'explorer') { $owners += ([string]$desktopOwner + '|' + $p.StartTime.ToUniversalTime().Ticks) } ", stop)
        self.assertIn("$inst = [string]$wpid + '|' + $p.StartTime.ToUniversalTime().Ticks; ", stop)
        self.assertIn("$new = @($r.owners | Where-Object { $shellIds -notcontains $_ }) } ", stop)

    def test_the_stop_call_checks_every_native_read_and_verifies_each_owner_live(self) -> None:
        helper = b3._PS_SHELL_WINDOWS_HELPER
        self.assertIn('if (rc <= 0) { Exception e = Unread(h, "GetClassName", Marshal.GetLastWin32Error()); if (e != null) throw e; return null; } ', helper)
        # A length of 0 is an empty title only when the last error is 0 too: cleared by hand before the call (.NET
        # Framework does not clear it), read right after, and the title read must come back whole - no error, nothing
        # truncated. The announced length is an estimate (GetWindowTextLength): the buffer is one character larger
        # than announced, and a title up to that size is read complete; only one that does not fit is a failed read.
        self.assertIn('[DllImport("kernel32.dll", SetLastError = true)] public static extern void SetLastError(uint e); ', helper)
        self.assertIn('StringBuilder t = new StringBuilder(512); SetLastError(0); int n = GetWindowTextLength(h); int te = Marshal.GetLastWin32Error(); ', helper)
        self.assertIn('if (n < 0 || (n == 0 && te != 0)) { Exception e = Unread(h, "GetWindowTextLength", te); if (e != null) throw e; return null; } ', helper)
        self.assertIn('if (n > 0) { t = new StringBuilder(n + 2); SetLastError(0); int rt = GetWindowText(h, t, t.Capacity); int we = Marshal.GetLastWin32Error(); ', helper)
        self.assertIn('if (rt < 0 || rt > n || we != 0) { Exception e = Unread(h, "GetWindowText", we); if (e != null) throw e; return null; } } ', helper)
        self.assertNotIn("rt != n", helper)
        self.assertIn('if (!ok) throw new Exception("EnumWindows failed, Win32 error " + Marshal.GetLastWin32Error()); ', helper)
        self.assertIn('if (tid == 0 || p == 0) { Exception e = Unread(h, "GetWindowThreadProcessId", Marshal.GetLastWin32Error()); if (e != null) throw e; return null; } ', helper)
        self.assertIn('if (tid == 0 || p == 0) { Exception e = Unread(h, "GetWindowThreadProcessId", Marshal.GetLastWin32Error()); if (e != null) throw e; return 0; } ', helper)
        self.assertIn('if (error != null) throw new Exception("window could not be read: " + error); ', helper)
        self.assertIn('return err == 1400 ? null : new Exception(what + " failed, Win32 error " + err + ", hwnd " + h.ToInt64()); } ', helper)
        self.assertIn('CharSet = CharSet.Unicode, SetLastError = true)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n); ', helper)
        # Each owner is looked up where it is named, and one that cannot be looked up fails the reading.
        stop = b3._PS_SHELL_READING
        self.assertIn("$p = Get-Process -Id $wpid -ErrorAction SilentlyContinue; ", stop)
        self.assertIn("if ($null -eq $p) { throw ('owner of a ' + $cls + ' window cannot be verified (pid ' + $wpid + ')') }; ", stop)
        self.assertIn("if ($p.ProcessName -ine 'explorer') { continue }; ", stop)
        self.assertIn("if ($null -eq $p) { throw ('owner of the desktop window cannot be verified (pid ' + $desktopOwner + ')') }; ", stop)
        self.assertIn("if ($p.ProcessName -ieq 'explorer') { ", stop)
        self.assertIn("$desktopOwner = [WvmShellWindows]::DesktopOwner(); ", stop)
        self.assertIn("if ($desktopOwner -gt 0) { ", stop)
        self.assertIn("$busy = -1; $owners = @(); $why = ''; ", stop)
        self.assertIn("catch { $busy = -1; $owners = @(); $why = ([string]$_.Exception.Message) -replace '[\\r\\n]+', ' ' }; ", stop)
        for not_in in ("Get-Process -Name explorer", "$ex", "$vis", "$shellClasses"):
            self.assertNotIn(not_in, stop)
        self.assertIn('$text = $f[2..($f.Count - 2)] -join "`t"; ', stop)
        self.assertIn("'WHY=' + $why; ", b3._EXPLORER_STOP_IF_QUIET_PS)

    def test_the_read_only_call_is_the_stop_call_s_reading_and_ends_nothing(self) -> None:
        # Both calls share one reading: what decides the stop is what reads the shell back.
        read = b3._EXPLORER_OWNER_READ_PS
        self.assertTrue(read.startswith("$ErrorActionPreference = 'Stop'; "))
        self.assertIn(b3._PS_SHELL_READING, read)
        self.assertIn(b3._PS_SHELL_READING, b3._EXPLORER_STOP_IF_QUIET_PS)
        self.assertIn("'SHELL=' + (@($owners | Sort-Object -Unique) -join ','); 'BUSY=' + $busy; ", read)
        self.assertIn("if ($busy -lt 0) { 'ERR=1' } else { 'ERR=0' }; 'WHY=' + $why", read)
        for not_in in ("Stop-Process", "Shell.Application", "Start-Sleep"):
            self.assertNotIn(not_in, read)
        self.assertEqual(read.count("ERR="), 2)
        # The reading is a scriptblock invoked once per call, not a function left in the agent's runspace.
        self.assertNotIn("function ", read)

    def test_the_script_decides_by_the_same_busy_windows_as_the_python_check(self) -> None:
        stop = b3._EXPLORER_STOP_IF_QUIET_PS
        classes = re.search(r"\$classes = @\((.*?)\); \$title = ", stop).group(1)
        self.assertEqual(
            {c.strip(" '") for c in classes.split(",")},
            {b3._psq(c).strip(" '") for c in b3._FILE_OPERATION_CLASSES},
        )
        title = re.search(r"\$title = \[regex\]::new\((.*?), \[System\.Text\.RegularExpressions\.RegexOptions\]::IgnoreCase\); ", stop).group(1)
        self.assertEqual(title, b3._psq(b3._EXPLORER_BUSY_TITLE_PS))
        self.assertTrue(stop.isascii())
        self.assertIn("if (($classes -contains $cls) -or $title.IsMatch($text)) { $busy++ } ", stop)


class ExplorerStepVerdictTest(unittest.TestCase):
    """What step 13 records for a shell it did not restart (``_explorer_step_verdict``)."""

    def test_a_stopped_shell_goes_on_to_the_restart_check(self) -> None:
        self.assertIsNone(b3._explorer_step_verdict({"stopped": True, "pids": [3944]}))
        self.assertIsNone(b3._explorer_step_verdict({"stopped": True, "confirmedAfterLostResponse": True}))

    def test_a_stop_that_was_sent_and_not_confirmed_is_a_failure(self) -> None:
        lost = {"stopped": False, "lostResponse": "TimeoutError: agent did not answer"}
        self.assertEqual(
            b3._explorer_step_verdict({**lost, "stillRunning": True, "survivingInstances": [f"3944|{T3944}"]}),
            ("FAIL", f"终止回复丢失（TimeoutError: agent did not answer）；回读：外壳原实例 ['3944|{T3944}'] 仍在运行。未重复终止，按失败处理"),
        )
        self.assertEqual(
            b3._explorer_step_verdict({**lost, "outcomeUnknown": True, "readBackError": "x"}),
            ("FAIL", "终止回复丢失（TimeoutError: agent did not answer）；回读失败（x），结果未知。未重复终止，按失败处理"),
        )
        failed = {"stopped": False, "scriptFailed": True, "agentCode": "COMMAND_FAILED", "error": "Stop-Process : 拒绝访问", "readBackError": ""}
        self.assertEqual(
            b3._explorer_step_verdict({**failed, "originalsStillRunning": [f"3944|{T3944}"], "shellOwnersAfter": [3944]}),
            ("FAIL", f"终止脚本执行失败（COMMAND_FAILED：Stop-Process : 拒绝访问）；回读：外壳原实例 ['3944|{T3944}'] 仍在运行。终止未确认完成，按失败处理，不按「保持原样」记"),
        )
        self.assertEqual(
            b3._explorer_step_verdict({**failed, "originalsStillRunning": [], "shellOwnersAfter": []}),
            ("FAIL", "终止脚本执行失败（COMMAND_FAILED：Stop-Process : 拒绝访问）；回读：外壳原实例已不在（终止脚本可能已结束外壳；现在的外壳属主 []）。终止未确认完成，按失败处理"),
        )
        # A reading that shows the original gone, or none at all, says nothing about a shell that was kept.
        self.assertEqual(
            b3._explorer_step_verdict({**failed, "originalsStillRunning": None, "readBackError": "ERR=1"}),
            ("FAIL", "终止脚本执行失败（COMMAND_FAILED：Stop-Process : 拒绝访问）；回读失败，外壳状态未知（ERR=1）。终止未确认完成，按失败处理"),
        )
        for stop in ({**lost, "stillRunning": True}, {**lost, "outcomeUnknown": True}, failed):
            self.assertNotIn("保持原样", b3._explorer_step_verdict(stop)[1])

    def test_a_desktop_in_use_no_shell_owner_or_an_unreadable_owner_is_a_skip(self) -> None:
        self.assertEqual(
            b3._explorer_step_verdict({"stopped": False, "folderWindows": 2, "folderWindowUrls": [], "busyWindows": 0, "busyUnreadable": "", "observedAfterwards": {}}),
            ("WARN", "未执行：终止前复查检测到 2 个资源管理器文件夹窗口、0 个文件操作窗口；为不销毁用户现场，explorer.exe 保持原样"),
        )
        self.assertEqual(
            b3._explorer_step_verdict({"conflict": True, "folderWindows": 1, "fileOperationWindows": [{"hwnd": 1}], "shellOwners": [3944]}),
            ("WARN", "未执行：检测到 1 个资源管理器文件夹窗口、1 个文件操作窗口；为不销毁用户现场，explorer.exe 保持原样"),
        )
        self.assertIn("但没有窗口指明外壳进程", b3._explorer_step_verdict({"stopped": False, "shellOwnerNotFound": True, "folderWindows": 0, "busyWindows": 0})[1])
        self.assertIn(
            "外壳属主读取失败：ERR=1",
            b3._explorer_step_verdict({"stopped": False, "shellUnreadable": "ERR=1", "folderWindows": 0, "fileOperationWindows": [], "shellOwners": [3944]})[1],
        )


class _EvalVm:
    """A VM whose agent answers one ``eval`` with ``reply`` (the agent's JSON reply, as ``winvm.need`` sees it)."""

    def __init__(self, reply: dict) -> None:
        self.reply = reply
        self.requests: list[tuple] = []

    def request(self, cmd: str, args: dict | None = None, **kw) -> dict:
        self.requests.append((cmd, args))
        assert cmd == "eval", cmd
        return self.reply


class DesktopEvalFailureKindTest(unittest.TestCase):
    """``CalDeskVmDriver.desktop_eval`` tells "the script ran and failed" from "nobody answered" by the agent's
    structured reply, with the real ``winvm.need`` - never by the text of the error (which may quote the script, and a
    script with an ``Add-Type`` helper in it used to be read as failed on that word alone)."""

    def _eval(self, reply: dict) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            CalDeskVmDriver(_EvalVm(reply), Path(tmp), need).desktop_eval("Add-Type -TypeDefinition 'x'; 'ok'")

    def test_a_command_failed_reply_is_a_script_that_ran_and_failed(self) -> None:
        # The agent's own handler for a command that threw (winvm-agent.ps1): {ok: false, error: COMMAND_FAILED}.
        with self.assertRaises(wvm.ScriptFailedError) as caught:
            self._eval({"ok": False, "error": "COMMAND_FAILED", "detail": "Stop-Process : 拒绝访问\nat <ScriptBlock>..."})
        self.assertEqual((caught.exception.code, caught.exception.detail), ("COMMAND_FAILED", "Stop-Process : 拒绝访问\nat <ScriptBlock>..."))
        self.assertIsInstance(caught.exception, ScenarioFailure)
        self.assertEqual(str(caught.exception), "Desktop eval failed: Stop-Process : 拒绝访问\nat <ScriptBlock>...")

    def test_a_powershell_error_record_in_an_ok_reply_is_script_failed(self) -> None:
        with self.assertRaises(wvm.ScriptFailedError) as caught:
            self._eval({"ok": True, "data": {"text": "", "error": "Add-Type : Cannot add type. The type name 'WvmShellWindows' already exists."}})
        self.assertEqual((caught.exception.code, caught.exception.detail), ("SCRIPT_FAILED", "Add-Type : Cannot add type. The type name 'WvmShellWindows' already exists."))

    def test_the_ok_reply_s_text_is_returned(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            out = CalDeskVmDriver(_EvalVm({"ok": True, "data": {"text": "  COUNT=0\r\nURLS=\r\n", "error": None}}), Path(tmp), need).desktop_eval("'x'")
        self.assertEqual(out, "COUNT=0\r\nURLS=")

    def test_no_answer_is_not_a_script_that_ran(self) -> None:
        for code in ("AGENT_NOT_RUNNING", "AGENT_UNREACHABLE", "UNKNOWN_COMMAND", "TIMEOUT"):
            with self.subTest(code):
                with self.assertRaises(WvmError) as caught:
                    self._eval({"ok": False, "error": code, "detail": "ssh: connect to host timed out"})
                self.assertEqual(caught.exception.code, code)
                self.assertNotIsInstance(caught.exception, wvm.ScriptFailedError)

    def test_the_kind_is_judged_by_the_code_not_by_the_error_text(self) -> None:
        # An unreachable agent whose detail happens to name Add-Type / "Desktop eval failed" is still no answer; a
        # command that failed is still a script that ran when its detail says nothing recognizable.
        for text in ("Add-Type : Cannot add type.", "Desktop eval failed: something", "FullyQualifiedErrorId : CommandNotFoundException"):
            with self.subTest(text):
                with self.assertRaises(WvmError):
                    self._eval({"ok": False, "error": "AGENT_UNREACHABLE", "detail": text})
                with self.assertRaises(wvm.ScriptFailedError) as caught:
                    self._eval({"ok": False, "error": "COMMAND_FAILED", "detail": text})
                self.assertEqual(caught.exception.code, "COMMAND_FAILED")
                with self.assertRaises(wvm.ScriptFailedError) as caught:
                    self._eval({"ok": False, "error": "COMMAND_FAILED", "detail": "毫无特征的错误"})
                self.assertEqual(caught.exception.code, "COMMAND_FAILED")


class _ReplyVm:
    """A VM whose agent answers each ``eval`` with the next of ``replies`` - the agent's JSON replies, as they reach
    ``need`` through ``Vm.request`` - or raises it when the item is an exception; every other command (the window
    enumeration) with ``listing``."""

    def __init__(self, replies: Sequence, listing: Sequence = ()) -> None:
        self.replies = list(replies)
        self.listing = list(listing)
        self.scripts: list[str] = []

    def request(self, cmd: str, args: dict | None = None, **kw) -> dict:
        if cmd != "eval":
            return {"ok": True, "data": {"windows": self.listing}}
        self.scripts.append(str((args or {}).get("script")))
        reply = self.replies.pop(0)
        if isinstance(reply, BaseException):
            raise reply
        return reply


class EntryPointErrorClassTest(unittest.TestCase):
    """``tools/winvm.py`` is both imported as the module ``winvm`` (by ``winvm_scenarios``, by ``winvm_batch3``) and
    run as the script (``python3 tools/winvm.py scenario batch3``: ``__main__``). Loaded as a script it is a second
    copy of everything it defines - ``need`` included - and ``run_batch3`` is given that copy. ``need`` raises
    ``WvmError`` for an agent reply that says ``ok: false``, and ``CalDeskVmDriver.desktop_eval`` maps
    ``COMMAND_FAILED`` to ``ScriptFailedError`` by catching that error. With a ``WvmError`` class of its own in the
    script's copy the catch missed: a script that ran and failed passed for a lost reply, and a lost reply after
    Stop-Process is "confirmed" by whatever the shell looks like afterwards (2026-12-15, review P1-1)."""

    @classmethod
    def setUpClass(cls) -> None:
        # As the interpreter loads the script: a fresh namespace, a fresh copy of every class defined in it
        # (``__name__`` is ``<run_path>``, so the script's ``main`` is not run).
        cls.entry = runpy.run_path(str(Path(b3.__file__).resolve().parent / "winvm.py"))

    def test_the_error_class_is_one_object_in_the_scripts_copy_and_in_the_imported_module(self) -> None:
        self.assertIsNot(self.entry["need"], need, "two copies of the entry file, as when it is run")
        self.assertIs(self.entry["WvmError"], winvm.WvmError)
        self.assertIs(winvm.WvmError, WvmError)

    def test_a_command_failed_reply_through_the_scripts_need_is_a_script_that_ran_and_failed(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            driver = CalDeskVmDriver(_ReplyVm([{"ok": False, "error": "COMMAND_FAILED", "detail": "Stop-Process : 拒绝访问"}]), Path(tmp), self.entry["need"])
            with self.assertRaises(wvm.ScriptFailedError) as caught:
                driver.desktop_eval("'x'")
        self.assertEqual((caught.exception.code, caught.exception.detail), ("COMMAND_FAILED", "Stop-Process : 拒绝访问"))
        # Every other code is still nobody's answer to the question whether the script ran: re-raised as it was.
        for code in ("AGENT_UNREACHABLE", "AGENT_TIMEOUT", "UNKNOWN_COMMAND"):
            with self.subTest(code), tempfile.TemporaryDirectory() as tmp:
                driver = CalDeskVmDriver(_ReplyVm([{"ok": False, "error": code, "detail": "ssh: connect timed out"}]), Path(tmp), self.entry["need"])
                with self.assertRaises(self.entry["WvmError"]) as caught:
                    driver.desktop_eval("'x'")
                self.assertEqual((caught.exception.code, type(caught.exception) is WvmError), (code, True))

    def test_a_stop_script_that_failed_is_a_failed_stop_however_need_was_loaded(self) -> None:
        replies = [
            {"ok": True, "data": {"text": QUIET_BEFORE}},
            {"ok": True, "data": {"text": _reading((3944, T3944))}},
            {"ok": False, "error": "COMMAND_FAILED", "detail": "Stop-Process : 拒绝访问"},  # the stop call
            {"ok": True, "data": {"text": READ_NONE}},  # the reading afterwards
        ]
        for case, need_fn in (("imported", need), ("script's copy", self.entry["need"])):
            with self.subTest(case), tempfile.TemporaryDirectory() as tmp:
                vm = _ReplyVm(list(replies), listing=SHELL_ROWS)
                driver = CalDeskVmDriver(vm, Path(tmp), need_fn)
                result = b3._stop_explorer_if_quiet(driver, None)
                self.assertEqual((result["stopped"], result["scriptFailed"], result["agentCode"]), (False, True, "COMMAND_FAILED"))
                self.assertIn("Stop-Process : 拒绝访问", result["error"])
                self.assertEqual(result["originalsStillRunning"], [])
                self.assertNotIn("confirmedAfterLostResponse", result)
                self.assertEqual(b3._explorer_step_verdict(result)[0], "FAIL")
                self.assertEqual([s for s in vm.scripts if "Stop-Process" in s], [b3._EXPLORER_STOP_IF_QUIET_PS])


class ShellHelperCompileTest(unittest.TestCase):
    """The helper's C# as Windows PowerShell 5.1 compiles it: its C# 5 compiler, warnings as errors - a construct or an
    API newer than that, or a warning the agent's Add-Type shows as an error, is caught here and not on the VM."""

    def test_the_helpers_csharp_compiles_as_csharp_5_without_a_warning(self) -> None:
        if os.environ.get("WVM_SKIP_CSHARP_COMPILE"):
            self.skipTest("WVM_SKIP_CSHARP_COMPILE=1 (the mutation runs start the whole suite once per mutant)")
        dotnet = next((d for d in (shutil.which("dotnet"), str(Path.home() / ".dotnet" / "dotnet")) if d and Path(d).is_file()), None)
        if dotnet is None:
            self.skipTest("dotnet SDK not found")
        helper = b3._PS_SHELL_WINDOWS_HELPER
        cs = helper.split("Add-Type -TypeDefinition '", 1)[1].rsplit("'", 1)[0]
        self.assertTrue(cs.startswith("using System; using System.Collections.Generic;"), cs[:80])
        self.assertTrue(cs.rstrip().endswith("return (int)p; } }"), cs[-40:])
        root = Path(__file__).resolve().parents[2] / ".build" / "csharp5-helper"
        shutil.rmtree(root, ignore_errors=True)
        root.mkdir(parents=True)
        (root / "Check.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk">\n'
            '  <PropertyGroup>\n'
            '    <TargetFramework>net11.0</TargetFramework>\n'
            '    <LangVersion>5</LangVersion>\n'
            '    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n'
            '    <Nullable>disable</Nullable>\n'
            '    <ImplicitUsings>disable</ImplicitUsings>\n'
            '    <EnableNETAnalyzers>false</EnableNETAnalyzers>\n'
            '    <ImportDirectoryBuildProps>false</ImportDirectoryBuildProps>\n'
            '    <ImportDirectoryBuildTargets>false</ImportDirectoryBuildTargets>\n'
            '    <NoWarn>$(NoWarn);NU1507</NoWarn>\n'
            "  </PropertyGroup>\n"
            "</Project>\n",
            encoding="utf-8",
        )
        (root / "Check.cs").write_text(cs, encoding="utf-8")
        proc = subprocess.run(
            [dotnet, "build", "-nologo", "-v", "q", "-clp:NoSummary", str(root / "Check.csproj")],
            capture_output=True, text=True, timeout=900, cwd=str(root),
        )
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        # ``TreatWarningsAsErrors`` above turns any warning into a non-zero exit, which is the check; the text is
        # not: MSBuild's own summary line ("0 Warning(s)" in an English locale, "0 个警告" in a Chinese one) is not
        # a warning, and matching the word made the gate fail under ``LC_ALL=C.UTF-8`` alone (2026-12-15, review 4).
        shutil.rmtree(root, ignore_errors=True)


class ExplorerActivityTest(unittest.TestCase):
    def test_open_folder_windows_count_even_when_nothing_is_on_screen(self) -> None:
        driver = _DesktopDriver([], replies=["COUNT=2\r\nURLS=file:///C:/Users;file:///D:/"])
        with _agent_listing():
            activity = b3._explorer_user_activity(driver)
        self.assertEqual((activity["folderWindows"], activity["conflict"]), (2, True))

    def test_a_copy_progress_window_of_the_shell_is_user_activity(self) -> None:
        # Constructed rows; the class names are the ones Explorer really uses (Shell_TrayWnd / Progman are its shell).
        rows = [
            {"Hwnd": 0x1, "Class": "OperationStatusWindow", "Title": "正在将 3 个项目复制到 文档"},
            {"Hwnd": 0x2, "Class": "Shell_TrayWnd", "Title": ""},
            {"Hwnd": 0x3, "Class": "CabinetWClass", "Title": "文档"},
        ]
        driver = _DesktopDriver([], replies=["COUNT=0\r\nURLS="])
        with _agent_listing(explorer_windows=rows):
            activity = b3._explorer_user_activity(driver)
        self.assertEqual([w["hwnd"] for w in activity["fileOperationWindows"]], [0x1, 0x3])
        self.assertTrue(activity["conflict"])

    def test_a_folder_window_in_a_process_of_its_own_does_not_name_the_shell(self) -> None:
        # The owner of a shell window (the taskbar, the desktop), and only that, is the shell - read from the
        # listing before the stop call. A folder window in a process of its own is named explorer.exe too and is
        # not the shell (2026-12-15: a read-back by process name took the one the stop had rightly left alone for a
        # shell that survived).
        driver = _DesktopDriver([], replies=["COUNT=0\r\nURLS="])
        with _agent_listing(explorer_windows=SHELL_ROWS + [FOLDER_PROCESS_ROW]):
            activity = b3._explorer_user_activity(driver)
        self.assertEqual((activity["shellOwners"], activity["conflict"]), ([3944], True))

    def test_the_shell_windows_alone_are_not_user_activity(self) -> None:
        rows = [{"Hwnd": 0x2, "Class": "Shell_TrayWnd", "Title": ""}, {"Hwnd": 0x4, "Class": "Progman", "Title": "Program Manager"}]
        driver = _DesktopDriver([], replies=["COUNT=0\r\nURLS="])
        with _agent_listing(explorer_windows=rows):
            activity = b3._explorer_user_activity(driver)
        self.assertEqual((activity["fileOperationWindows"], activity["conflict"]), ([], False))


# ---- Guarded tray clicks, menu close and overflow repair (review item #4) -----------------------------------------
# Measured on the zh-CN Win11 VM (1920x1080 @ 96 dpi, sendinput mode).
EXPLORER_PID = 3944
CALDESK_PID = 4260
OVERFLOW_CLASS = "TopLevelWindowForOverflowXamlIsland"
TASKBAR_CLASSES = ["Shell_TrayWnd", "Shell_SecondaryTrayWnd"]
TRAY_CHEVRON = {
    "automationId": "SystemTrayIcon", "controlType": "Button", "name": "显示隐藏的图标",
    "rect": {"x": 1663, "y": 1032, "width": 32, "height": 48, "cx": 1679, "cy": 1056}, "isOffscreen": False,
}
TRAY_CHEVRON_BOUNDS = {"x": 1663, "y": 1032, "width": 32, "height": 48}
TRAY_ICON_FLYOUT = {
    "automationId": "CalDesk", "controlType": "Button", "name": "CalDesk",
    "rect": {"x": 1639, "y": 975, "width": 40, "height": 40, "cx": 1659, "cy": 995}, "isOffscreen": False,
}
TRAY_ICON_FLYOUT_BOUNDS = {"x": 1639, "y": 975, "width": 40, "height": 40}
TRAY_ICON_TASKBAR = {
    "automationId": "CalDesk", "controlType": "Button", "name": "CalDesk",
    "rect": {"x": 1620, "y": 1032, "width": 32, "height": 48, "cx": 1636, "cy": 1056}, "isOffscreen": False,
}
TRAY_ICON_TASKBAR_BOUNDS = {"x": 1620, "y": 1032, "width": 32, "height": 48}
TRAY_FLYOUT_CLOSED = {
    "Hwnd": 0x5400EC, "Pid": EXPLORER_PID, "Process": "explorer", "Title": "系统托盘溢出窗口。",
    "Class": OVERFLOW_CLASS, "Left": 1622, "Top": 958, "Width": 114, "Height": 74,
    "Minimized": False, "Foreground": False, "Style": 0x84000000, "ExStyle": 0x200088,
}
TRAY_FLYOUT_OPEN = {**TRAY_FLYOUT_CLOSED, "Style": 0x94000000, "Foreground": True}
TRAY_FLYOUT_STUCK = {
    **TRAY_FLYOUT_CLOSED, "Left": 0, "Top": 1004, "Width": 160, "Height": 28,
    "Minimized": True, "Style": 0xA4000000,
}
TRAY_FLYOUT_STUCK_2 = {**TRAY_FLYOUT_STUCK, "Hwnd": 0x5401F0}
TRAY_TASKBAR_ROOT = {
    "Hwnd": 0x1005A, "Pid": EXPLORER_PID, "Process": "explorer", "Title": "",
    "Class": "Shell_TrayWnd", "Left": 0, "Top": 1032, "Width": 1920, "Height": 48, "Minimized": False,
}
TRAY_NOTIFY_DIRECT = {
    "Hwnd": 0x1005C, "Pid": EXPLORER_PID, "Process": "explorer", "Title": "",
    "Class": "TrayNotifyWnd", "Left": 1663, "Top": 1032, "Width": 257, "Height": 48, "Minimized": False,
}
WALLPAPER_ROOT = {
    "Hwnd": 0x10010, "Pid": EXPLORER_PID, "Process": "explorer", "Title": "Program Manager",
    "Class": "Progman", "Left": 0, "Top": 0, "Width": 1920, "Height": 1080, "Minimized": False,
}
WALLPAPER_DIRECT = {
    "Hwnd": 0x10012, "Pid": EXPLORER_PID, "Process": "explorer", "Title": "FolderView",
    "Class": "SysListView32", "Left": 0, "Top": 0, "Width": 1920, "Height": 1080, "Minimized": False,
}
TRAY_MENU_WIN = {
    "Hwnd": 1245898, "Pid": CALDESK_PID, "Process": "CalDesk", "Title": "",
    "Class": "#32768", "Left": 1658, "Top": 816, "Width": 182, "Height": 178, "Minimized": False,
}
TRAY_MENU_BOUNDS = {"x": 1658, "y": 816, "width": 182, "height": 178}
TRAY_MENU_ITEMS_RAW = [
    {"Index": 0, "Text": "显示／隐藏日历", "Separator": False, "X": 1661, "Y": 819, "Width": 176, "Height": 24, "Cx": 1749, "Cy": 831},
    {"Index": 1, "Text": "立即同步", "Separator": False, "X": 1661, "Y": 843, "Width": 176, "Height": 24, "Cx": 1749, "Cy": 855},
    {"Index": 2, "Text": "", "Separator": True, "X": 1661, "Y": 867, "Width": 176, "Height": 6, "Cx": 1749, "Cy": 870},
    {"Index": 3, "Text": "退出", "Separator": False, "X": 1661, "Y": 873, "Width": 176, "Height": 24, "Cx": 1749, "Cy": 885},
]
NOTIFY_OWNER_FG = {
    "Hwnd": 0x90200, "Pid": CALDESK_PID, "Process": "CalDesk", "Title": "",
    "Class": "H.NotifyIcon_12345", "Left": 0, "Top": 0, "Width": 0, "Height": 0, "Minimized": False, "Foreground": True,
}
OTHER_APP_FG = {
    "Hwnd": 0x1301DA, "Pid": 10200, "Process": "Notepad", "Title": "Untitled - Notepad",
    "Class": "Notepad", "Left": 1189, "Top": 96, "Width": 400, "Height": 267, "Minimized": False, "Foreground": True,
}
FIREWALL_FG = {
    "Hwnd": 0x4EE0EC, "Pid": 9724, "Process": "PickerHost", "Title": "Windows Security",
    "Class": "Shell_SystemDialog", "Left": 731, "Top": 307, "Width": 458, "Height": 417, "Minimized": False, "Foreground": True,
}


class SyncStatusTextTest(unittest.TestCase):
    """The 立即同步 step's status readings: an empty reading is a missing status line and never passes for a status."""

    def _driver(self, status: str | None) -> mock.Mock:
        drv = mock.Mock(spec=CalDeskVmDriver)
        drv.wait_sync_idle.return_value = status
        drv.describe_system_prompts.return_value = "no system prompt on the desktop"
        return drv

    def test_a_read_status_is_returned_as_read(self):
        # Failure texts are returned as read as well: the step decides which texts it accepts.
        for status in ("同步于 21:36", "同步失败: 401", "尚未同步"):
            with self.subTest(status=status):
                drv = self._driver(status)
                self.assertEqual(b3._sync_status_text(drv, "after the 立即同步 click"), status)
                drv.wait_sync_idle.assert_called_once_with(timeout=30)

    def test_an_empty_reading_fails_naming_the_moment_and_the_desktop(self):
        for status in ("", "   ", None):
            with self.subTest(status=status):
                drv = self._driver(status)
                with self.assertRaises(ScenarioFailure) as caught:
                    b3._sync_status_text(drv, "before the 立即同步 click")
                msg = str(caught.exception)
                self.assertIn("sync status text was not read before the 立即同步 click", msg)
                self.assertIn("the status line is missing, not idle", msg)
                self.assertIn("no system prompt on the desktop", msg)

    def test_both_status_readings_of_the_immediate_sync_step_go_through_the_checked_helper(self):
        # run_batch3 cannot be driven up to the 立即同步 click, so the wiring is read off its source.
        source = inspect.getsource(b3.run_batch3)
        self.assertIn('idle_status = _sync_status_text(drv, "before the 立即同步 click")', source)
        self.assertIn('"status": _sync_status_text(drv, "after the 立即同步 click")', source)


class _TrayVm:
    """Fake desktop agent answering the real tray/click/menu/key/repair contracts."""

    def __init__(
        self,
        *,
        windows: Sequence[dict] = (),
        uia_items: Sequence[dict] = (),
        foreground: dict | None = None,
        menu_replies: Sequence[dict] = (),
        click_replies: Sequence[dict] = (),
        key_replies: Sequence[dict] = (),
        repair_replies: Sequence[dict] = (),
        apply_repair: bool = True,
    ) -> None:
        self._windows = [dict(w) for w in windows]
        self._uia_items = [dict(it) for it in uia_items]
        self._foreground = dict(foreground) if isinstance(foreground, dict) else foreground
        self._menu_replies = list(menu_replies)
        self._click_replies = list(click_replies)
        self._key_replies = list(key_replies)
        self._repair_replies = list(repair_replies)
        self._apply_repair = apply_repair  # False: the agent's reply is delivered, the desktop does not follow it
        self.requests: list[tuple[str, dict]] = []
        self.request_kwargs: list[dict] = []
        self.clicks: list[dict] = []
        self.keys: list[dict] = []
        self.repairs: list[dict] = []

    def _flyout_visible(self) -> bool:
        return any(
            str(w.get("Class")) == OVERFLOW_CLASS and not w.get("Minimized") and (int(w.get("Style") or 0) & wvm.WS_VISIBLE)
            for w in self._windows
        )

    def request(self, cmd: str, args: dict | None = None, timeout=None, retry: bool = True) -> dict:
        args = dict(args or {})
        self.requests.append((cmd, args))
        self.request_kwargs.append({"timeout": timeout, "retry": retry})
        if cmd == "windows":
            return {"ok": True, "data": {"windows": [dict(w) for w in self._windows]}}
        if cmd == "uia":
            fields = {"name": "name", "automationId": "automationId", "controlType": "controlType"}
            items = [
                dict(it) for it in self._uia_items
                if all(it.get(f) == args[k] for k, f in fields.items() if args.get(k) is not None)
            ]
            chevron = next((it for it in self._uia_items if it.get("automationId") == "SystemTrayIcon"), None)
            if chevron is not None:
                items = [
                    it for it in items
                    if it.get("name") != "CalDesk" or self._flyout_visible() or wvm._in_taskbar_row(it, chevron)
                ]
            return {"ok": True, "data": {"items": items}}
        if cmd == "fg":
            fg = dict(self._foreground) if isinstance(self._foreground, dict) else self._foreground
            return {"ok": True, "data": {"foreground": fg}}
        if cmd == "click":
            self.clicks.append(args)
            if self._click_replies:
                reply = self._click_replies.pop(0)
                return {"ok": True, "data": reply}
            at_chevron = (args.get("x"), args.get("y")) == (TRAY_CHEVRON["rect"]["cx"], TRAY_CHEVRON["rect"]["cy"])
            if at_chevron:
                for w in self._windows:
                    if str(w.get("Class")) == OVERFLOW_CLASS and not w.get("Minimized"):
                        w["Style"] = int(w.get("Style") or 0) ^ wvm.WS_VISIBLE
                root, direct = TRAY_TASKBAR_ROOT, TRAY_NOTIFY_DIRECT
            elif args.get("requireHitClasses") == ["#32768"]:
                root, direct = TRAY_MENU_WIN, TRAY_MENU_WIN
            elif self._flyout_visible():
                root, direct = TRAY_FLYOUT_OPEN, TRAY_FLYOUT_OPEN
            else:
                root, direct = TRAY_TASKBAR_ROOT, TRAY_NOTIFY_DIRECT
            return {
                "ok": True,
                "data": {
                    "mode": "sendinput",
                    "cursor": [args.get("x"), args.get("y")],
                    "actualHit": {"point": {"x": args.get("x"), "y": args.get("y")}, "root": dict(root), "direct": dict(direct)},
                    "foreground": dict(self._foreground) if isinstance(self._foreground, dict) else None,
                },
            }
        if cmd == "menu":
            if self._menu_replies:
                data = self._menu_replies.pop(0) if len(self._menu_replies) > 1 else self._menu_replies[0]
                return {"ok": True, "data": dict(data)}
            return {"ok": True, "data": {"count": 0, "items": [], "menuWindow": None, "menuWindows": []}}
        if cmd == "key":
            self.keys.append(args)
            if self._key_replies:
                return {"ok": True, "data": dict(self._key_replies.pop(0))}
            return {"ok": True, "data": {"sent": args.get("combos") or [], "mode": "sendinput", "refused": False}}
        if cmd == "repair-tray-overflow":
            self.repairs.append(args)
            if self._repair_replies:
                reply = dict(self._repair_replies.pop(0))
                if self._apply_repair and not reply.get("refused") and reply.get("closed") is True and not (reply.get("final") or {}).get("minimized"):
                    for w in self._windows:
                        if int(w.get("Hwnd") or 0) == int(args.get("hwnd") or 0):
                            w["Minimized"] = False
                            w["Style"] = int(w.get("Style") or 0) & ~wvm.WS_VISIBLE
                return {"ok": True, "data": reply}
            for w in self._windows:
                if int(w.get("Hwnd") or 0) == int(args.get("hwnd") or 0):
                    w["Minimized"] = False
                    w["Style"] = int(w.get("Style") or 0) & ~wvm.WS_VISIBLE
            return {
                "ok": True,
                "data": {
                    "refused": False, "touched": True, "hwnd": args["hwnd"], "class": args["class"],
                    "pid": args["pid"], "process": args["process"], "wasMinimized": True, "wasVisible": False,
                    "restored": True, "how": "escape-sendinput", "closed": True,
                    "final": {"exists": True, "minimized": False, "visible": False},
                    "foreground": dict(WALLPAPER_ROOT),
                },
            }
        raise AssertionError(f"unexpected agent request {cmd!r}: {args!r}")


class _TrayDriverCase(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        for mod in (wvm, b3):
            p = mock.patch.object(mod.time, "sleep")
            p.start()
            self.addCleanup(p.stop)

    def make_driver(self, vm: _TrayVm) -> CalDeskVmDriver:
        return CalDeskVmDriver(vm, Path(self._tmp.name), need)


class GuardedPointClickTest(_TrayDriverCase):
    def test_sends_all_require_hit_guards_and_returns_reply(self) -> None:
        vm = _TrayVm(foreground=WALLPAPER_ROOT)
        drv = self.make_driver(vm)
        reply = drv.click_point_guarded(
            "tray menu item",
            1749,
            855,
            button="left",
            count=1,
            require_hit_hwnd=1245898,
            require_hit_hwnds=[1245898, 1245900],
            require_hit_pid=CALDESK_PID,
            require_hit_process="CalDesk",
            require_hit_classes=["#32768"],
            require_hit_bounds=TRAY_MENU_WIN,  # PascalCase Left/Top/Width/Height normalized to x/y/width/height
        )
        self.assertEqual(reply["mode"], "sendinput")
        self.assertEqual(
            vm.clicks,
            [{
                "x": 1749, "y": 855, "button": "left", "count": 1, "modifiers": "",
                "requireHitHwnd": 1245898, "requireHitHwnds": [1245898, 1245900],
                "requireHitPid": CALDESK_PID, "requireHitProcess": "CalDesk",
                "requireHitClasses": ["#32768"], "requireHitBounds": TRAY_MENU_BOUNDS,
            }],
        )

    def test_rejects_missing_or_invalid_guards_before_sending_click(self) -> None:
        vm = _TrayVm()
        drv = self.make_driver(vm)
        bad_kwargs = [
            {},
            {"require_hit_hwnd": 0},
            {"require_hit_hwnd": True},
            {"require_hit_hwnds": []},
            {"require_hit_hwnds": [0]},
            {"require_hit_pid": -1},
            {"require_hit_process": "   "},
            {"require_hit_classes": []},
            {"require_hit_bounds": {"x": 1}},
        ]
        for kw in bad_kwargs:
            with self.subTest(kw=kw), self.assertRaises(ScenarioFailure):
                drv.click_point_guarded("bad target", 10, 20, **kw)
        self.assertEqual(vm.clicks, [])

    def test_refused_click_raises_with_expected_actual_warnings_and_system_prompts(self) -> None:
        refusal = {
            "mode": "sendinput",
            "refused": True,
            "reason": "hit-class-mismatch",
            "expectedTarget": {"classes": [OVERFLOW_CLASS], "process": "explorer", "bounds": TRAY_ICON_FLYOUT_BOUNDS},
            "actualHit": {"point": {"x": 1659, "y": 995}, "root": WALLPAPER_ROOT, "direct": WALLPAPER_DIRECT},
            "warnings": ["point (1659,995) hit class 'Progman' instead of expected (TopLevelWindowForOverflowXamlIsland)"],
            "foreground": FIREWALL_FG,
        }
        for fg, prompt_snippet in (
            (WALLPAPER_ROOT, "no system prompt on the desktop"),
            (FIREWALL_FG, "system prompt(s) on the desktop: 'Windows Security' (pid 9724, PickerHost, foreground=True)"),
        ):
            with self.subTest(prompt=prompt_snippet):
                vm = _TrayVm(foreground=fg, click_replies=[refusal])
                drv = self.make_driver(vm)
                with self.assertRaises(ScenarioFailure) as caught:
                    drv.click_point_guarded(
                        "CalDesk tray icon",
                        1659,
                        995,
                        button="right",
                        require_hit_classes=[OVERFLOW_CLASS],
                        require_hit_process="explorer",
                        require_hit_pid=EXPLORER_PID,
                        require_hit_hwnd=TRAY_FLYOUT_OPEN["Hwnd"],
                        require_hit_bounds=TRAY_ICON_FLYOUT["rect"],
                    )
                msg = str(caught.exception)
                for needle in (
                    "CalDesk tray icon",
                    "(1659,995)",
                    "hit-class-mismatch",
                    f"classes={[OVERFLOW_CLASS]!r}",
                    "process='explorer'",
                    f"pid={EXPLORER_PID}",
                    f"hwnd=0x{TRAY_FLYOUT_OPEN['Hwnd']:X}({TRAY_FLYOUT_OPEN['Hwnd']})",
                    "bounds=(1639,975 40x40)",
                    "actual root=",
                    "class='Progman'",
                    "title='Program Manager'",
                    "rect=(0,0 1920x1080)",
                    "actual direct=",
                    "class='SysListView32'",
                    "title='FolderView'",
                    "hit class 'Progman' instead of expected",
                    prompt_snippet,
                ):
                    self.assertIn(needle, msg)

    def test_malformed_or_unverified_non_refused_reply_raises(self) -> None:
        for bad_reply in (
            None, "ok", {"mode": "sendinput"}, {"mode": "sendinput", "actualHit": None},
            {"mode": "sendinput", "actualHit": {"root": None}}, {"mode": "sendinput", "actualHit": "ok"},
        ):
            with self.subTest(bad_reply=bad_reply):
                vm = _TrayVm(foreground=WALLPAPER_ROOT, click_replies=[bad_reply])
                drv = self.make_driver(vm)
                with self.assertRaises(ScenarioFailure):
                    drv.click_point_guarded("chevron", 1679, 1056, require_hit_process="explorer")


class TrayDispatchGuardsTest(_TrayDriverCase):
    def test_open_tray_overflow_icon_guards_chevron_click(self) -> None:
        vm = _TrayVm(windows=[TRAY_FLYOUT_CLOSED], uia_items=[TRAY_CHEVRON, TRAY_ICON_FLYOUT], foreground=WALLPAPER_ROOT)
        drv = self.make_driver(vm)
        icon = drv.open_tray_overflow_icon()
        self.assertEqual(icon, TRAY_ICON_FLYOUT)
        self.assertEqual(len(vm.clicks), 1)
        self.assertEqual(vm.clicks[0], {
            "x": 1679, "y": 1056, "button": "left", "count": 1, "modifiers": "",
            "requireHitClasses": TASKBAR_CLASSES,
            "requireHitProcess": "explorer",
            "requireHitBounds": TRAY_CHEVRON_BOUNDS,
        })

    def test_open_tray_overflow_icon_repairs_minimized_flyout_before_chevron_click(self) -> None:
        vm = _TrayVm(windows=[TRAY_FLYOUT_STUCK], uia_items=[TRAY_CHEVRON, TRAY_ICON_FLYOUT], foreground=WALLPAPER_ROOT)
        drv = self.make_driver(vm)
        icon = drv.open_tray_overflow_icon()
        self.assertEqual(icon, TRAY_ICON_FLYOUT)
        self.assertEqual(vm.repairs, [{
            "hwnd": TRAY_FLYOUT_STUCK["Hwnd"], "pid": EXPLORER_PID, "class": OVERFLOW_CLASS, "process": "explorer",
        }])
        cmds = [cmd for cmd, _ in vm.requests]
        self.assertLess(cmds.index("repair-tray-overflow"), cmds.index("click"))
        self.assertTrue(drv.tray_overflow_open())

    def test_icon_click_classes_follow_flyout_open_taskbar_and_unknown(self) -> None:
        # 1. Flyout open (icon above taskbar, chevron present) -> flyout class only
        vm_fly = _TrayVm(windows=[TRAY_FLYOUT_OPEN], uia_items=[TRAY_CHEVRON, TRAY_ICON_FLYOUT], foreground=TRAY_FLYOUT_OPEN)
        drv_fly = self.make_driver(vm_fly)
        icon = drv_fly.open_tray_overflow_icon()
        drv_fly.click_tray_icon(icon, button="left", count=1)
        self.assertEqual(vm_fly.clicks[-1]["requireHitClasses"], [OVERFLOW_CLASS])
        self.assertEqual(vm_fly.clicks[-1]["requireHitProcess"], "explorer")
        self.assertEqual(vm_fly.clicks[-1]["requireHitBounds"], TRAY_ICON_FLYOUT_BOUNDS)

        # 2. Promoted onto taskbar (chevron present, icon in taskbar row) -> taskbar classes only (even if flyout is open)
        for flyout_row in (TRAY_FLYOUT_CLOSED, TRAY_FLYOUT_OPEN):
            with self.subTest(flyout_open=(flyout_row is TRAY_FLYOUT_OPEN)):
                vm_bar = _TrayVm(windows=[flyout_row], uia_items=[TRAY_CHEVRON, TRAY_ICON_TASKBAR], foreground=WALLPAPER_ROOT)
                drv_bar = self.make_driver(vm_bar)
                icon = drv_bar.open_tray_overflow_icon()
                drv_bar.click_tray_icon(icon, button="left", count=2)
                self.assertEqual(vm_bar.clicks[-1]["requireHitClasses"], TASKBAR_CLASSES)
                self.assertEqual(vm_bar.clicks[-1]["requireHitBounds"], TRAY_ICON_TASKBAR_BOUNDS)

        # 3. Unknown (no chevron found) -> allow both flyout and taskbar classes so Explorer tray hit is still proven
        vm_unk = _TrayVm(windows=[TRAY_FLYOUT_CLOSED], uia_items=[TRAY_ICON_FLYOUT], foreground=WALLPAPER_ROOT)
        drv_unk = self.make_driver(vm_unk)
        icon = drv_unk.open_tray_overflow_icon()
        drv_unk.click_tray_icon(icon, button="right", count=1)
        self.assertEqual(vm_unk.clicks[-1]["requireHitClasses"], [OVERFLOW_CLASS, *TASKBAR_CLASSES])
        self.assertEqual(vm_unk.clicks[-1]["requireHitProcess"], "explorer")
        self.assertEqual(vm_unk.clicks[-1]["requireHitBounds"], TRAY_ICON_FLYOUT_BOUNDS)

        # 4. Direct click_tray_icon without prior open_tray_overflow_icon falls back to tray_overflow_open()
        vm_fb_open = _TrayVm(windows=[TRAY_FLYOUT_OPEN], foreground=TRAY_FLYOUT_OPEN)
        self.make_driver(vm_fb_open).click_tray_icon(TRAY_ICON_FLYOUT)
        self.assertEqual(vm_fb_open.clicks[-1]["requireHitClasses"], [OVERFLOW_CLASS])

        vm_fb_closed = _TrayVm(windows=[TRAY_FLYOUT_CLOSED], foreground=WALLPAPER_ROOT)
        self.make_driver(vm_fb_closed).click_tray_icon(TRAY_ICON_TASKBAR)
        self.assertEqual(vm_fb_closed.clicks[-1]["requireHitClasses"], TASKBAR_CLASSES)

    def test_get_tray_menu_items_returns_items_records_menu_window_and_clears_stale(self) -> None:
        menu_via_list = {"count": len(TRAY_MENU_ITEMS_RAW), "items": TRAY_MENU_ITEMS_RAW, "menuWindow": None, "menuWindows": [TRAY_MENU_WIN]}
        vm = _TrayVm(
            windows=[TRAY_FLYOUT_OPEN],
            uia_items=[TRAY_CHEVRON, TRAY_ICON_FLYOUT],
            foreground=TRAY_FLYOUT_OPEN,
            menu_replies=[menu_via_list],
        )
        drv = self.make_driver(vm)
        items = drv.get_tray_menu_items()
        self.assertEqual(items, TRAY_MENU_ITEMS_RAW)
        self.assertEqual(drv._last_tray_menu_window, TRAY_MENU_WIN)
        self.assertEqual(vm.clicks, [{
            "x": 1659, "y": 995, "button": "right", "count": 1, "modifiers": "",
            "requireHitClasses": [OVERFLOW_CLASS], "requireHitProcess": "explorer",
            "requireHitBounds": TRAY_ICON_FLYOUT_BOUNDS,
        }])

        # A later get_tray_menu_items() that fails before reading a menu must still clear the stale menuWindow.
        vm2 = _TrayVm(
            windows=[TRAY_FLYOUT_OPEN],
            uia_items=[TRAY_CHEVRON, TRAY_ICON_FLYOUT],
            foreground=TRAY_FLYOUT_OPEN,
            click_replies=[{"refused": True, "reason": "hit-class-mismatch", "actualHit": {"root": WALLPAPER_ROOT, "direct": WALLPAPER_DIRECT}, "warnings": ["wrong class"]}],
        )
        drv.vm = vm2
        with self.assertRaises(ScenarioFailure):
            drv.get_tray_menu_items()
        self.assertIsNone(drv._last_tray_menu_window)

    def test_click_tray_menu_guards_both_icon_right_click_and_menu_item_click(self) -> None:
        menu_ok = {"count": len(TRAY_MENU_ITEMS_RAW), "items": TRAY_MENU_ITEMS_RAW, "menuWindow": TRAY_MENU_WIN, "menuWindows": [TRAY_MENU_WIN]}
        vm = _TrayVm(
            windows=[TRAY_FLYOUT_OPEN],
            uia_items=[TRAY_CHEVRON, TRAY_ICON_FLYOUT],
            foreground=NOTIFY_OWNER_FG,
            menu_replies=[menu_ok],
        )
        drv = self.make_driver(vm)
        drv.click_tray_menu("立即同步")
        self.assertEqual(len(vm.clicks), 2)
        self.assertEqual(vm.clicks[0], {
            "x": 1659, "y": 995, "button": "right", "count": 1, "modifiers": "",
            "requireHitClasses": [OVERFLOW_CLASS], "requireHitProcess": "explorer",
            "requireHitBounds": TRAY_ICON_FLYOUT_BOUNDS,
        })
        self.assertEqual(vm.clicks[1], {
            "x": 1749, "y": 855, "button": "left", "count": 1, "modifiers": "",
            "requireHitHwnd": TRAY_MENU_WIN["Hwnd"],
            "requireHitPid": CALDESK_PID,
            "requireHitClasses": ["#32768"],
            "requireHitBounds": TRAY_MENU_BOUNDS,
        })

    def test_click_tray_menu_refuses_blind_click_when_menu_window_missing_or_incomplete(self) -> None:
        bad_windows = [
            None,
            {**TRAY_MENU_WIN, "Hwnd": 0},
            {**TRAY_MENU_WIN, "Pid": 0},
            {**TRAY_MENU_WIN, "Width": 0},
        ]
        for bad_win in bad_windows:
            with self.subTest(menuWindow=bad_win):
                vm = _TrayVm(
                    windows=[TRAY_FLYOUT_OPEN],
                    uia_items=[TRAY_CHEVRON, TRAY_ICON_FLYOUT],
                    foreground=WALLPAPER_ROOT,
                    menu_replies=[{"count": len(TRAY_MENU_ITEMS_RAW), "items": TRAY_MENU_ITEMS_RAW, "menuWindow": bad_win, "menuWindows": []}],
                )
                drv = self.make_driver(vm)
                with self.assertRaises(ScenarioFailure) as caught:
                    drv.click_tray_menu("立即同步")
                self.assertIn("menu window identity/bounds could not be determined", str(caught.exception))
                self.assertEqual(len(vm.clicks), 1)  # only the icon right-click; never clicked the item blind

    def test_tray_icons_now_guards_both_probe_open_and_probe_close_chevron_clicks(self) -> None:
        vm = _TrayVm(windows=[TRAY_FLYOUT_CLOSED], uia_items=[TRAY_CHEVRON], foreground=WALLPAPER_ROOT)
        drv = self.make_driver(vm)
        self.assertEqual(b3._tray_icons_now(drv), [])
        expected_chevron_click = {
            "x": 1679, "y": 1056, "button": "left", "count": 1, "modifiers": "",
            "requireHitClasses": TASKBAR_CLASSES,
            "requireHitProcess": "explorer",
            "requireHitBounds": TRAY_CHEVRON_BOUNDS,
        }
        self.assertEqual(vm.clicks, [expected_chevron_click, expected_chevron_click])

        # Refused open click raises instead of blindly probing.
        vm_ref = _TrayVm(
            windows=[TRAY_FLYOUT_CLOSED],
            uia_items=[TRAY_CHEVRON],
            foreground=WALLPAPER_ROOT,
            click_replies=[{"refused": True, "reason": "hit-class-mismatch", "actualHit": {"root": WALLPAPER_ROOT, "direct": WALLPAPER_DIRECT}, "warnings": ["wrong class"]}],
        )
        with self.assertRaises(ScenarioFailure):
            b3._tray_icons_now(self.make_driver(vm_ref))

    def test_check_and_close_tray_flyout_send_guarded_chevron_clicks(self) -> None:
        expected_click = {
            "x": 1679, "y": 1056, "button": "left", "count": 1, "modifiers": "",
            "requireHitClasses": TASKBAR_CLASSES,
            "requireHitProcess": "explorer",
            "requireHitBounds": TRAY_CHEVRON_BOUNDS,
        }
        vm = _TrayVm(windows=[TRAY_FLYOUT_CLOSED], uia_items=[TRAY_CHEVRON], foreground=WALLPAPER_ROOT)
        out = b3._check_tray_flyout(self.make_driver(vm))
        self.assertEqual(out, {"repaired": [], "chevron": {"x": 1679, "y": 1056}})
        self.assertEqual(vm.clicks, [expected_click, expected_click])

        vm2 = _TrayVm(windows=[TRAY_FLYOUT_OPEN], uia_items=[TRAY_CHEVRON], foreground=WALLPAPER_ROOT)
        self.assertEqual(b3._close_tray_flyout(self.make_driver(vm2)), {"label": "CloseTrayOverflow", "closed": True})
        self.assertEqual(vm2.clicks, [expected_click])

    def test_tray_visibility_click_helper_sends_guarded_icon_clicks(self) -> None:
        vm = _TrayVm(windows=[TRAY_FLYOUT_OPEN], uia_items=[TRAY_CHEVRON, TRAY_ICON_FLYOUT], foreground=TRAY_FLYOUT_OPEN)
        drv = self.make_driver(vm)
        icon = drv.open_tray_overflow_icon()
        self.assertEqual(b3._click_tray_icon_mode(drv, icon, count=1, what="single"), "sendinput")
        self.assertEqual(b3._click_tray_icon_mode(drv, icon, count=2, what="double"), "sendinput")
        self.assertEqual(vm.clicks, [
            {
                "x": 1659, "y": 995, "button": "left", "count": 1, "modifiers": "",
                "requireHitClasses": [OVERFLOW_CLASS], "requireHitProcess": "explorer",
                "requireHitBounds": TRAY_ICON_FLYOUT_BOUNDS,
            },
            {
                "x": 1659, "y": 995, "button": "left", "count": 2, "modifiers": "",
                "requireHitClasses": [OVERFLOW_CLASS], "requireHitProcess": "explorer",
                "requireHitBounds": TRAY_ICON_FLYOUT_BOUNDS,
            },
        ])


class CloseTrayMenuTest(_TrayDriverCase):
    def test_no_menu_open_returns_without_sending_fg_or_key(self) -> None:
        vm = _TrayVm(menu_replies=[{"count": 0, "items": [], "menuWindow": None, "menuWindows": []}])
        drv = self.make_driver(vm)
        out = b3._close_tray_menu(drv)
        self.assertEqual(out, {"alreadyClosed": True, "closed": False, "sentEscape": False})
        self.assertEqual(vm.requests, [("menu", {"process": "CalDesk"})])
        self.assertEqual(vm.keys, [])

    def test_items_without_menu_window_refuses_blind_escape(self) -> None:
        vm = _TrayVm(
            foreground=WALLPAPER_ROOT,
            menu_replies=[{"count": 3, "items": TRAY_MENU_ITEMS_RAW[:3], "menuWindow": None, "menuWindows": []}],
        )
        with self.assertRaises(ScenarioFailure) as caught:
            b3._close_tray_menu(self.make_driver(vm))
        self.assertIn("without menuWindow metadata", str(caught.exception))
        self.assertEqual(vm.keys, [])

    def test_menu_window_without_valid_pid_refuses_escape(self) -> None:
        vm = _TrayVm(
            foreground=WALLPAPER_ROOT,
            menu_replies=[{"count": 1, "items": TRAY_MENU_ITEMS_RAW[:1], "menuWindow": {**TRAY_MENU_WIN, "Pid": 0}, "menuWindows": []}],
        )
        with self.assertRaises(ScenarioFailure) as caught:
            b3._close_tray_menu(self.make_driver(vm))
        self.assertIn("lacks valid owner pid", str(caught.exception))
        self.assertEqual(vm.keys, [])

    def test_matching_foreground_pid_sends_one_guarded_escape_and_polls_until_gone(self) -> None:
        menu_open = {"count": 4, "items": TRAY_MENU_ITEMS_RAW, "menuWindow": TRAY_MENU_WIN, "menuWindows": [TRAY_MENU_WIN]}
        menu_still_win = {"count": 0, "items": [], "menuWindow": TRAY_MENU_WIN, "menuWindows": [TRAY_MENU_WIN]}
        menu_gone = {"count": 0, "items": [], "menuWindow": None, "menuWindows": []}
        vm = _TrayVm(
            foreground=NOTIFY_OWNER_FG,
            menu_replies=[menu_open, menu_still_win, menu_gone],
        )
        out = b3._close_tray_menu(self.make_driver(vm))
        self.assertEqual(out, {
            "alreadyClosed": False, "closed": True, "sentEscape": True,
            "menuHwnd": TRAY_MENU_WIN["Hwnd"], "menuPid": CALDESK_PID,
            "foregroundHwnd": NOTIFY_OWNER_FG["Hwnd"], "foregroundPid": CALDESK_PID,
            "mode": "sendinput",
        })
        self.assertEqual([cmd for cmd, _ in vm.requests], ["menu", "fg", "key", "menu", "menu"])
        self.assertEqual(vm.keys, [{
            "combos": ["escape"], "intervalMs": 50,
            "requireMenuPid": CALDESK_PID, "requireForegroundPid": CALDESK_PID,
        }])
        key_idx = [cmd for cmd, _ in vm.requests].index("key")
        self.assertFalse(vm.request_kwargs[key_idx]["retry"])

    def test_matching_foreground_hwnd_also_permits_guarded_escape(self) -> None:
        menu_open = {"count": 1, "items": TRAY_MENU_ITEMS_RAW[:1], "menuWindow": TRAY_MENU_WIN, "menuWindows": [TRAY_MENU_WIN]}
        menu_gone = {"count": 0, "items": [], "menuWindow": None, "menuWindows": []}
        fg_same_hwnd = {**TRAY_MENU_WIN, "Pid": 0}
        vm = _TrayVm(foreground=fg_same_hwnd, menu_replies=[menu_open, menu_gone])
        out = b3._close_tray_menu(self.make_driver(vm))
        self.assertTrue(out["closed"] and out["sentEscape"])
        self.assertEqual(vm.keys, [{
            "combos": ["escape"], "intervalMs": 50,
            "requireMenuPid": CALDESK_PID, "requireForegroundPid": CALDESK_PID,
        }])

    def test_foreign_foreground_sends_nothing_and_names_menu_and_foreground(self) -> None:
        menu_open = {"count": 4, "items": TRAY_MENU_ITEMS_RAW, "menuWindow": TRAY_MENU_WIN, "menuWindows": [TRAY_MENU_WIN]}
        vm = _TrayVm(foreground=OTHER_APP_FG, menu_replies=[menu_open])
        with self.assertRaises(ScenarioFailure) as caught:
            b3._close_tray_menu(self.make_driver(vm))
        msg = str(caught.exception)
        self.assertEqual(vm.keys, [])
        for needle in (
            "foreground belongs to another process",
            f"pid={CALDESK_PID}",
            "class='#32768'",
            "pid=10200",
            "process='Notepad'",
            "title='Untitled - Notepad'",
        ):
            self.assertIn(needle, msg)

    def test_missing_foreground_sends_nothing_and_raises(self) -> None:
        menu_open = {"count": 4, "items": TRAY_MENU_ITEMS_RAW, "menuWindow": TRAY_MENU_WIN, "menuWindows": [TRAY_MENU_WIN]}
        vm = _TrayVm(foreground=None, menu_replies=[menu_open])
        with self.assertRaises(ScenarioFailure) as caught:
            b3._close_tray_menu(self.make_driver(vm))
        self.assertEqual(vm.keys, [])
        self.assertIn("foreground window is missing", str(caught.exception))

    def test_refused_escape_raises_with_reason_and_diagnostics(self) -> None:
        menu_open = {"count": 4, "items": TRAY_MENU_ITEMS_RAW, "menuWindow": TRAY_MENU_WIN, "menuWindows": [TRAY_MENU_WIN]}
        for reason in ("menu-mismatch", "foreground-mismatch"):
            with self.subTest(reason=reason):
                vm = _TrayVm(
                    foreground=NOTIFY_OWNER_FG,
                    menu_replies=[menu_open],
                    key_replies=[{
                        "refused": True, "reason": reason,
                        "expectedTarget": {"menuPid": CALDESK_PID, "foregroundPid": CALDESK_PID},
                        "actualHit": {"foreground": OTHER_APP_FG},
                        "foreground": OTHER_APP_FG,
                        "warnings": [f"refused due to {reason}"],
                    }],
                )
                with self.assertRaises(ScenarioFailure) as caught:
                    b3._close_tray_menu(self.make_driver(vm))
                msg = str(caught.exception)
                self.assertIn(reason, msg)
                self.assertIn("Notepad", msg)

    def test_timeout_keeps_existing_failure_message(self) -> None:
        menu_open = {"count": 4, "items": TRAY_MENU_ITEMS_RAW, "menuWindow": TRAY_MENU_WIN, "menuWindows": [TRAY_MENU_WIN]}
        vm = _TrayVm(foreground=NOTIFY_OWNER_FG, menu_replies=[menu_open])
        ticks = iter([0.0, 0.5, 5.0])
        with mock.patch.object(b3.time, "monotonic", side_effect=lambda: next(ticks)):
            with self.assertRaises(ScenarioFailure) as caught:
                b3._close_tray_menu(self.make_driver(vm))
        self.assertEqual(str(caught.exception), "tray context menu did not close after Esc")


class RepairTrayOverflowContractTest(_TrayDriverCase):
    def test_healthy_flyout_sends_no_repair_request(self) -> None:
        vm = _TrayVm(windows=[TRAY_FLYOUT_CLOSED], foreground=WALLPAPER_ROOT)
        self.assertEqual(self.make_driver(vm).repair_tray_overflow(), [])
        self.assertEqual(vm.repairs, [])

    def test_sends_exactly_one_repair_request_per_stuck_window_with_contract_args(self) -> None:
        vm = _TrayVm(windows=[TRAY_FLYOUT_STUCK, TRAY_FLYOUT_STUCK_2], foreground=WALLPAPER_ROOT)
        drv = self.make_driver(vm)
        repaired = drv.repair_tray_overflow()
        self.assertEqual(repaired, [TRAY_FLYOUT_STUCK["Hwnd"], TRAY_FLYOUT_STUCK_2["Hwnd"]])
        self.assertEqual(vm.repairs, [
            {"hwnd": TRAY_FLYOUT_STUCK["Hwnd"], "pid": EXPLORER_PID, "class": OVERFLOW_CLASS, "process": "explorer"},
            {"hwnd": TRAY_FLYOUT_STUCK_2["Hwnd"], "pid": EXPLORER_PID, "class": OVERFLOW_CLASS, "process": "explorer"},
        ])
        self.assertEqual([cmd for cmd, _ in vm.requests], ["windows", "repair-tray-overflow", "repair-tray-overflow", "windows"])
        self.assertFalse(drv.tray_overflow_open())

    def test_missing_identity_fields_fails_before_sending_repair(self) -> None:
        for bad_row in ({**TRAY_FLYOUT_STUCK, "Pid": 0}, {**TRAY_FLYOUT_STUCK, "Process": ""}):
            with self.subTest(bad_row=bad_row):
                vm = _TrayVm(windows=[bad_row], foreground=WALLPAPER_ROOT)
                with self.assertRaises(ScenarioFailure) as caught:
                    self.make_driver(vm).repair_tray_overflow()
                self.assertIn("lacks identity fields", str(caught.exception))
                self.assertEqual(vm.repairs, [])

    def test_refused_repair_raises_with_expected_actual_and_prompts(self) -> None:
        vm = _TrayVm(
            windows=[TRAY_FLYOUT_STUCK],
            foreground=WALLPAPER_ROOT,
            repair_replies=[{
                "refused": True, "reason": "identity-changed", "touched": False,
                "expected": {"hwnd": TRAY_FLYOUT_STUCK["Hwnd"], "pid": EXPLORER_PID, "class": OVERFLOW_CLASS, "process": "explorer"},
                "actual": OTHER_APP_FG,
            }],
        )
        with self.assertRaises(ScenarioFailure) as caught:
            self.make_driver(vm).repair_tray_overflow()
        msg = str(caught.exception)
        for needle in ("identity-changed", OVERFLOW_CLASS, "process='Notepad'", "no system prompt on the desktop"):
            self.assertIn(needle, msg)

    def test_unclosed_repair_raises_with_expected_and_actual_final(self) -> None:
        vm = _TrayVm(
            windows=[TRAY_FLYOUT_STUCK],
            foreground=WALLPAPER_ROOT,
            repair_replies=[{
                "refused": False, "touched": True, "hwnd": TRAY_FLYOUT_STUCK["Hwnd"], "class": OVERFLOW_CLASS,
                "pid": EXPLORER_PID, "process": "explorer", "wasMinimized": True, "wasVisible": False,
                "restored": True, "how": "escape-sendinput", "closed": False,
                "final": {"exists": True, "minimized": False, "visible": True},
                "foreground": TRAY_FLYOUT_OPEN,
            }],
        )
        with self.assertRaises(ScenarioFailure) as caught:
            self.make_driver(vm).repair_tray_overflow()
        msg = str(caught.exception)
        for needle in ("did not close flyout", "'visible': True", OVERFLOW_CLASS, "no system prompt on the desktop"):
            self.assertIn(needle, msg)

    def test_a_reply_that_calls_a_still_minimized_flyout_closed_is_not_believed(self) -> None:
        # An agent that counts "not on screen" as closed must not pass: minimized is the state the repair exists for.
        vm = _TrayVm(
            windows=[TRAY_FLYOUT_STUCK],
            foreground=WALLPAPER_ROOT,
            repair_replies=[{
                "refused": False, "touched": True, "hwnd": TRAY_FLYOUT_STUCK["Hwnd"], "class": OVERFLOW_CLASS,
                "pid": EXPLORER_PID, "process": "explorer", "wasMinimized": True, "wasVisible": False,
                "restored": False, "how": "sw-hide", "closed": True,
                "final": {"exists": True, "minimized": True, "visible": False},
                "foreground": WALLPAPER_ROOT,
            }],
        )
        with self.assertRaises(ScenarioFailure) as caught:
            self.make_driver(vm).repair_tray_overflow()
        msg = str(caught.exception)
        for needle in ("did not close flyout", "'minimized': True", OVERFLOW_CLASS, "restart explorer.exe",
                       "no system prompt on the desktop"):
            self.assertIn(needle, msg)

    def test_a_flyout_still_minimized_in_the_listing_after_the_repair_is_a_failure(self) -> None:
        # The reply says closed; the desktop - read again after the repair - still shows the flyout minimized.
        vm = _TrayVm(
            windows=[TRAY_FLYOUT_STUCK],
            foreground=WALLPAPER_ROOT,
            apply_repair=False,
            repair_replies=[{
                "refused": False, "touched": True, "hwnd": TRAY_FLYOUT_STUCK["Hwnd"], "class": OVERFLOW_CLASS,
                "pid": EXPLORER_PID, "process": "explorer", "wasMinimized": True, "wasVisible": False,
                "restored": True, "how": "escape-sendinput", "closed": True,
                "final": {"exists": True, "minimized": False, "visible": False},
                "foreground": WALLPAPER_ROOT,
            }],
        )
        with self.assertRaises(ScenarioFailure) as caught:
            self.make_driver(vm).repair_tray_overflow()
        msg = str(caught.exception)
        self.assertIn(f"tray overflow flyout window(s) [{TRAY_FLYOUT_STUCK['Hwnd']}] are still minimized after "
                      "repair-tray-overflow reported them closed", msg)
        self.assertIn("restart explorer.exe", msg)
        self.assertIn("no system prompt on the desktop", msg)

    def test_the_listing_is_read_again_only_when_something_was_repaired(self) -> None:
        reply = {
            "refused": False, "touched": True, "hwnd": TRAY_FLYOUT_STUCK["Hwnd"], "class": OVERFLOW_CLASS,
            "pid": EXPLORER_PID, "process": "explorer", "wasMinimized": True, "wasVisible": False,
            "restored": True, "how": "escape-sendinput", "closed": True,
            "final": {"exists": True, "minimized": False, "visible": False},
            "foreground": WALLPAPER_ROOT,
        }
        vm = _TrayVm(windows=[TRAY_FLYOUT_STUCK], foreground=WALLPAPER_ROOT, repair_replies=[reply])
        self.assertEqual(self.make_driver(vm).repair_tray_overflow(), [TRAY_FLYOUT_STUCK["Hwnd"]])
        self.assertEqual([cmd for cmd, _ in vm.requests], ["windows", "repair-tray-overflow", "windows"])
        vm = _TrayVm(windows=[TRAY_FLYOUT_CLOSED], foreground=WALLPAPER_ROOT)
        self.assertEqual(self.make_driver(vm).repair_tray_overflow(), [])
        self.assertEqual([cmd for cmd, _ in vm.requests], ["windows"])  # a healthy flyout costs one listing


if __name__ == "__main__":
    unittest.main()

class TrayQuickAddRegressionTest(unittest.TestCase):
    def test_exact_menu_and_reject_missing_or_reordered_todo(self) -> None:
        names = ["显示／隐藏日历", "新建事项", "新建待办", "立即同步", "同步状态与冲突", "设置", "关于", "退出"]
        drv = mock.Mock()
        for items, succeeds in ((names, True), (names[:2] + names[3:], False), (names[:1] + names[2:3] + names[1:2] + names[3:], False)):
            drv.get_tray_menu_items.return_value = [{"Text": name} for name in items]
            if succeeds:
                self.assertEqual(b3._assert_tray_menu(drv), names)
            else:
                with self.assertRaises(ScenarioFailure):
                    b3._assert_tray_menu(drv)

    def test_scenario_checks_both_quick_add_modes(self) -> None:
        source = Path(b3.__file__).read_text(encoding="utf-8")
        self.assertIn('for item, field in (("新建事项", "开始日期"), ("新建待办", "截止日期")):', source)
        self.assertIn('menu_check[item] = _verify_tray_quick_add(drv, item, field)', source)

    def test_quick_add_click_verifies_mode_and_closes(self) -> None:
        for item, field in (("新建事项", "开始日期"), ("新建待办", "截止日期")):
            with self.subTest(item=item):
                drv = mock.Mock()
                drv.wait_exact_window_open.return_value = {"Hwnd": 123}
                drv.uia.return_value = [{"rect": {"x": 1}, "isOffscreen": False}]
                with mock.patch.object(b3, "_close_dialog") as close:
                    result = b3._verify_tray_quick_add(drv, item, field)
                drv.click_tray_menu.assert_called_once_with(item)
                drv.wait_exact_window_open.assert_called_once_with("新建事项", timeout=12)
                drv.uia.assert_called_once_with(title="新建事项", exact_title=True, hwnd=123, name=field, exact=True)
                close.assert_called_once_with(drv, "新建事项")
                self.assertTrue(result["closed"])
                drv.uia.return_value = []
                with self.assertRaises(ScenarioFailure):
                    b3._verify_tray_quick_add(drv, item, field)
