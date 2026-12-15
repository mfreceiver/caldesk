"""``run_batch3`` as a whole, against a stand-in guest: what a run that was refused - and a run that failed after it took
the desktop over - may still do to the VM.

The guards themselves are unit-tested (``test_winvm_preflight.py``); these tests run the real scenario function from its
first line to its report and look at everything that reached the guest:

* a run refused before it took the desktop over (stale build, another run's lock, a CalDesk it did not start, a system
  prompt) sends no click and no key, asks the agent read-only, releases only its own lock and records no teardown;
* a run that took the desktop over closes the tray overflow flyout it may have left open - with one click on the chevron,
  never while a system prompt owns the desktop - and proves the guest's system theme against the preflight's record.

Run: ``python3 -m unittest discover -s tools/tests -p "test_*.py"`` (also step 3 of ``scripts/check.sh``).
"""
from __future__ import annotations

import base64
import contextlib
import io
import json
import re
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))  # tools/
sys.path.insert(0, str(Path(__file__).resolve().parent))  # tools/tests: the stand-in agent of the preflight tests

import winvm_batch3 as b3  # noqa: E402
import winvm_scenarios as wvm  # noqa: E402
from winvm import need  # noqa: E402
from winvm_scenarios import ScenarioFailure  # noqa: E402
import test_winvm_preflight as pre  # noqa: E402  (module import: its TestCase classes must not be collected twice)

BUILD = {  # what build_under_test() reports for the artifact on disk
    "artifact": "release/CalDesk.exe", "artifactMtime": 1765450000.0, "artifactSize": 73400320,
    "artifactSha256": "ab" * 32, "newestSource": "src/CalDesk.App/App.axaml", "newestSourceMtime": 1765440000.0,
}
INSTALLED = {  # the very same bytes, as the VM reports them
    "exe": r"C:\CalDesk\CalDesk.exe", "version": "0.5.1", "size": BUILD["artifactSize"],
    "sha256": BUILD["artifactSha256"], "lastWriteUtc": "2026-12-11T10:00:00.0000000Z",
}
LIGHT = {"keyExists": True, "valueExists": True, "value": "1"}  # the Personalize key with AppsUseLightTheme = 1
FOREIGN_CALDESK = {"id": 4120, "path": r"C:\CalDesk\CalDesk.exe", "startTimeUtc": "2026-12-11T09:41:02.0000000Z"}


class _Guest(pre._Vm):
    """The stand-in agent of ``test_winvm_preflight`` plus what ``run_batch3`` asks of the VM before its first step.

    ``processes`` is what ``ps`` lists for CalDesk; ``lock_held`` makes the lock script answer with its refusal;
    ``theme`` is the ``Personalize`` key as ``(key exists, value or None)``, kept current by the theme scripts. Every
    agent request is logged with the ``read_only`` flag the VM carried at that moment, every lock script in
    ``powershell``."""

    def __init__(self, windows=None, uia_items=None, foreground=None, *, processes=(), lock_held: bool = False,
                 theme: tuple = (True, "1")) -> None:
        super().__init__(windows, uia_items, foreground)
        self.processes = list(processes)
        self.lock_held = lock_held
        self.key_exists, self.value = theme
        self.read_only = False
        self.log: list[tuple[str, bool]] = []
        self.powershell: list[str] = []
        self.click_refusal: dict | None = None

    def request(self, cmd: str, args: dict | None = None, timeout=None, retry: bool = True) -> dict:
        self.log.append((cmd, self.read_only))
        args = dict(args or {})
        if cmd == "ps":
            rows = list(self.processes) if args.get("name") == "CalDesk" else []
            return {"ok": True, "data": {"processes": rows}}
        if cmd == "shot":
            return {"ok": True, "data": {"png": base64.b64encode(b"not-a-png").decode("ascii")}}
        if cmd == "click" and self.click_refusal is not None:
            self.requests.append((cmd, args))
            return {"ok": True, "data": dict(self.click_refusal)}
        if cmd == "repair-tray-overflow":
            self.requests.append((cmd, args))
            self.actions.append(f"repair({args.get('hwnd')})")
            for w in self._flyout():
                if int(w.get("Hwnd") or 0) == int(args.get("hwnd") or 0):
                    w["Minimized"] = False
                    w["Style"] &= ~wvm.WS_VISIBLE
            return {
                "ok": True,
                "data": {
                    "refused": False, "touched": True, "hwnd": args["hwnd"], "class": args["class"],
                    "pid": args["pid"], "process": args["process"], "wasMinimized": True, "wasVisible": False,
                    "restored": True, "how": "escape-sendinput", "closed": True,
                    "final": {"exists": True, "minimized": False, "visible": False},
                    "foreground": dict(pre.DESKTOP_FOREGROUND),
                },
            }
        if cmd == "eval":
            script = str(args.get("script") or "")
            reply = self._registry(script)
            if reply is not None:
                self.eval_scripts.append(script)
                return {"ok": True, "data": {"text": reply, "error": None}}
        return super().request(cmd, args, timeout, retry)

    def _registry(self, script: str) -> str | None:
        """The theme scripts' answers, or ``None`` for any other script."""
        if "GetValue('AppsUseLightTheme'" in script:
            if not self.key_exists:
                return "KEY=absent"
            return "KEY=present\r\n" + ("VALUE=absent" if self.value is None else f"VALUE={self.value}")
        if "Get-ItemProperty" in script:
            return "ABSENT" if not self.key_exists or self.value is None else self.value
        if "New-ItemProperty" in script:
            self.key_exists = True
            self.value = re.search(r"-Value (\d)", script).group(1)
            return "done\r\nsent"
        if "Remove-ItemProperty" in script:
            self.value = None
            return "done\r\nsent"
        return None

    def run_powershell(self, script: str, timeout=None) -> str:
        self.powershell.append(script)
        self.log.append(("run_powershell", self.read_only))
        marker = re.search(r"Write-Output '(LOCK_\w+):([0-9a-f]+)'", script)
        if self.lock_held and marker.group(1) == "LOCK_ACQUIRED":
            return f"Refusing to start batch3: another scenario run already holds guest lock ({marker.group(2)})"
        return f"{marker.group(1)}:{marker.group(2)}"

    def theme_writes(self) -> list[str]:
        return [s for s in self.eval_scripts if "New-ItemProperty" in s or "Remove-ItemProperty" in s]


class _Batch(unittest.TestCase):
    def run_until_it_fails(self, guest: _Guest, *, build_error: Exception | None = None, die=None):
        """``run_batch3`` against ``guest`` with the build checks and the test server replaced; the run must fail.

        ``die`` replaces ``CalDeskVmDriver.verify_cred_roundtrip`` - the first action after every guard passed and the
        theme was recorded - so a test can change the desktop and raise there. Returns the exception and the report."""
        with tempfile.TemporaryDirectory() as tmp, contextlib.ExitStack() as stack:
            artifacts = Path(tmp) / "artifacts"
            stack.enter_context(contextlib.redirect_stdout(io.StringIO()))
            stack.enter_context(contextlib.redirect_stderr(io.StringIO()))  # teardown failures are reported here too
            stack.enter_context(mock.patch("time.sleep"))
            stack.enter_context(mock.patch.object(
                b3, "build_under_test", return_value=dict(BUILD), side_effect=build_error))
            stack.enter_context(mock.patch.object(b3, "_installed_build", return_value=dict(INSTALLED)))
            stack.enter_context(mock.patch.object(b3, "CalDavControl"))
            if die is not None:
                stack.enter_context(mock.patch.object(wvm.CalDeskVmDriver, "verify_cred_roundtrip", die))
            with self.assertRaises(ScenarioFailure) as caught:
                b3.run_batch3(guest, artifacts, need, lan_host="127.0.0.1", port=18440)
            report = json.loads((artifacts / "batch3-report.json").read_text(encoding="utf-8"))
        return caught.exception, report

    @staticmethod
    def labels(report: dict) -> list[str]:
        return [entry.get("label") for entry in report["teardown"]]


class RefusedRunTest(_Batch):
    def test_a_stale_build_is_refused_before_the_vm_is_asked_anything(self) -> None:
        guest = _Guest()
        error, report = self.run_until_it_fails(
            guest, build_error=ScenarioFailure("stale build under test: release/CalDesk.exe was built before "
                                               "src/CalDesk.App/App.axaml; run ./scripts/publish.sh, then install"))
        self.assertEqual(str(error), "ScenarioFailure: stale build under test: release/CalDesk.exe was built before "
                                     "src/CalDesk.App/App.axaml; run ./scripts/publish.sh, then install")
        self.assertEqual((guest.log, guest.powershell, guest.actions), ([], [], []))  # not even the lock
        self.assertEqual((report["status"], report["teardown"], report["steps"]), ("FAIL", [], []))

    def test_another_runs_lock_is_left_alone_and_no_diagnostic_request_is_made(self) -> None:
        guest = _Guest(lock_held=True)
        error, report = self.run_until_it_fails(guest)
        self.assertIn("guest_run_lock did not confirm", str(error))
        self.assertIn("another scenario run already holds guest lock", str(error))
        self.assertEqual([cmd for cmd, _ in guest.log], ["run_powershell", "run_powershell"])  # the acquire, and the release that only acts on our own token
        self.assertEqual(guest.actions, [])
        self.assertEqual((report["status"], report["teardown"]), ("FAIL", []))

    def test_a_caldesk_the_batch_did_not_start_is_never_touched_and_the_diagnostics_are_read_only(self) -> None:
        guest = _Guest(processes=[FOREIGN_CALDESK], windows=[pre.USER_NOTEPAD], foreground=pre.DESKTOP_FOREGROUND)
        error, report = self.run_until_it_fails(guest)
        self.assertIn("a CalDesk process is already running (pids [4120]", str(error))
        self.assertIn("refuses to run next to a CalDesk it did not start", str(error))
        self.assertEqual(sorted(cmd for cmd, _ in guest.log),
                         ["fg", "ps", "run_powershell", "run_powershell", "shot", "windows"])
        # (the lock and the ``ps`` listing came before the refusal; everything asked after it is read-only)
        self.assertEqual([read_only for cmd, read_only in guest.log if cmd in ("shot", "fg", "windows")], [True, True, True])
        self.assertFalse(guest.read_only)  # and the flag is put back
        self.assertEqual(guest.actions, [])  # no click, no key: it is somebody's CalDesk
        self.assertEqual([re.search(r"Write-Output '(LOCK_\w+):", s).group(1) for s in guest.powershell],
                         ["LOCK_ACQUIRED", "LOCK_RELEASED"])
        self.assertEqual((report["status"], report["teardown"]), ("FAIL", []))

    def test_a_system_prompt_refuses_the_desktop_and_the_flyout_someone_left_open_stays(self) -> None:
        guest = _Guest(windows=[pre.PROMPT_PLACEHOLDER, pre.USER_NOTEPAD, pre.OVERFLOW_OPEN], uia_items=[pre.CHEVRON],
                       foreground=pre.FIREWALL_DIALOG)
        error, report = self.run_until_it_fails(guest)
        self.assertIn("VM desktop is not free", str(error))
        self.assertEqual(guest.actions, [])
        self.assertTrue(guest._flyout_visible())  # the flyout was open before the run and is still: not ours to close
        self.assertEqual((len(guest.powershell), report["status"], report["teardown"]), (2, "FAIL", []))


class FailedRunTest(_Batch):
    def setUp(self) -> None:
        self.guest = _Guest(windows=[pre.OVERFLOW_CLOSED], uia_items=[pre.CHEVRON], foreground=pre.DESKTOP_FOREGROUND)
        self.clicks_before = None

    def die_with(self, *, flyout: str = "closed", prompt: bool = False, theme: str | None = None):
        """The failure the run dies of, after it took the desktop over: leave the flyout open, put a system prompt up,
        or leave the guest's theme flipped."""
        def die(driver) -> None:
            self.clicks_before = len(self.guest.actions)
            for window in self.guest._flyout():
                window["Style"] |= wvm.WS_VISIBLE if flyout == "open" else 0
            if prompt:
                self.guest._foreground = dict(pre.FIREWALL_DIALOG)
            if theme is not None:
                self.guest.value = theme
            raise ScenarioFailure("credential round trip failed")
        return die

    def test_the_flyout_a_dead_step_left_open_is_closed_with_one_click(self) -> None:
        error, report = self.run_until_it_fails(self.guest, die=self.die_with(flyout="open"))
        self.assertEqual(str(error), "ScenarioFailure: credential round trip failed")  # the step's own failure
        self.assertFalse(self.guest._flyout_visible())
        self.assertEqual(self.guest.actions[self.clicks_before:], [pre.CHEVRON_CLICK])
        self.assertIn({"label": "CloseTrayOverflow", "closed": True}, report["teardown"])
        self.assertNotIn("CloseTrayOverflowFailed", self.labels(report))
        self.assertEqual(report["teardown"][-1], {"label": "SystemTheme", "state": LIGHT, "changed": False})
        self.assertEqual((len(self.guest.powershell), self.guest.read_only), (2, False))

    def test_a_flyout_nobody_left_open_is_not_clicked(self) -> None:
        error, report = self.run_until_it_fails(self.guest, die=self.die_with())
        self.assertEqual(str(error), "ScenarioFailure: credential round trip failed")
        self.assertEqual(self.guest.actions[self.clicks_before:], [])
        self.assertIn({"label": "CloseTrayOverflow", "open": False}, report["teardown"])

    def test_nothing_is_clicked_while_a_system_prompt_owns_the_desktop(self) -> None:
        error, report = self.run_until_it_fails(self.guest, die=self.die_with(flyout="open", prompt=True))
        failed = ("CloseTrayOverflowFailed: the tray overflow flyout is open and was left open: a system prompt owns "
                  "the desktop, so nothing was clicked | system prompt(s) on the desktop: 'Windows Security' (pid 9724, "
                  "PickerHost, foreground=True)")
        self.assertEqual(str(error), "ScenarioFailure: credential round trip failed")  # the run's own failure is raised
        self.assertEqual(report["error"], f"ScenarioFailure: credential round trip failed | {failed}")
        self.assertEqual(report["teardown"][0], {"label": "CloseTrayOverflowFailed", "error": failed})
        self.assertEqual(self.guest.actions[self.clicks_before:], [])
        self.assertTrue(self.guest._flyout_visible())  # recorded as a failed cleanup, never as "closed"

    def test_a_theme_left_flipped_by_a_dead_step_is_put_back_and_reported(self) -> None:
        error, report = self.run_until_it_fails(self.guest, die=self.die_with(theme="0"))
        self.assertEqual(str(error), "ScenarioFailure: credential round trip failed")  # put back silently: it is fixed
        self.assertEqual((self.guest.key_exists, self.guest.value), (True, "1"))
        self.assertEqual(len(self.guest.theme_writes()), 1)
        self.assertIn("-Value 1 ", self.guest.theme_writes()[0])
        self.assertEqual(report["teardown"][-1], {"label": "SystemTheme", "state": LIGHT, "changed": True})

    def test_the_theme_as_it_was_is_proven_with_a_reading_and_never_written(self) -> None:
        _, report = self.run_until_it_fails(self.guest, die=self.die_with())
        self.assertEqual(self.guest.theme_writes(), [])
        self.assertEqual(report["teardown"][-1]["changed"], False)

    def test_preflight_repairs_minimized_flyout_via_repair_command_and_guards_chevron_clicks(self) -> None:
        stuck_guest = _Guest(windows=[pre.OVERFLOW_STUCK], uia_items=[pre.CHEVRON], foreground=pre.DESKTOP_FOREGROUND)
        error, report = self.run_until_it_fails(stuck_guest, die=lambda drv: (_ for _ in ()).throw(ScenarioFailure("boom")))
        self.assertEqual(str(error), "ScenarioFailure: boom")
        repairs = [args for cmd, args in stuck_guest.requests if cmd == "repair-tray-overflow"]
        self.assertEqual(repairs, [{
            "hwnd": pre.FLYOUT_HWND,
            "pid": pre.OVERFLOW_STUCK["Pid"],
            "class": pre.OVERFLOW_CLASS,
            "process": "explorer",
        }])
        clicks = [args for cmd, args in stuck_guest.requests if cmd == "click"]
        self.assertEqual(len(clicks), 2)
        cr = pre.CHEVRON["rect"]
        expected_bounds = {"x": cr["x"], "y": cr["y"], "width": cr["width"], "height": cr["height"]}
        for c in clicks:
            self.assertEqual(c.get("requireHitClasses"), ["Shell_TrayWnd", "Shell_SecondaryTrayWnd"])
            self.assertEqual(c.get("requireHitProcess"), "explorer")
            self.assertEqual(c.get("requireHitBounds"), expected_bounds)
        self.assertIn({"label": "CloseTrayOverflow", "open": False}, report["teardown"])

    def test_teardown_flyout_close_sends_chevron_guards_and_records_refusal(self) -> None:
        def die_open_then_refuse(driver) -> None:
            for window in self.guest._flyout():
                window["Style"] |= wvm.WS_VISIBLE
            self.guest.click_refusal = {
                "refused": True, "reason": "hit-class-mismatch",
                "actualHit": {"root": pre.USER_NOTEPAD, "direct": pre.USER_NOTEPAD},
                "warnings": ["hit Notepad instead of taskbar"],
            }
            raise ScenarioFailure("step failed")

        error, report = self.run_until_it_fails(self.guest, die=die_open_then_refuse)
        self.assertEqual(str(error), "ScenarioFailure: step failed")
        self.assertEqual(report["teardown"][0]["label"], "CloseTrayOverflowFailed")
        self.assertIn("hit-class-mismatch", report["teardown"][0]["error"])
        self.assertIn("Notepad", report["teardown"][0]["error"])
        teardown_click = [args for cmd, args in self.guest.requests if cmd == "click"][-1]
        self.assertEqual(teardown_click.get("requireHitClasses"), ["Shell_TrayWnd", "Shell_SecondaryTrayWnd"])
        self.assertEqual(teardown_click.get("requireHitProcess"), "explorer")


class CloseTrayFlyoutTest(pre.DriverTestCase):
    def test_a_closed_flyout_costs_no_click(self) -> None:
        self.vm.set_windows(pre.OVERFLOW_CLOSED)
        self.assertEqual(b3._close_tray_flyout(self.driver), {"label": "CloseTrayOverflow", "open": False})
        self.assertEqual(self.vm.actions, [])

    def test_an_open_flyout_is_closed_with_one_click_on_the_chevron(self) -> None:
        self.vm.set_windows(pre.OVERFLOW_OPEN)
        self.vm._uia_items = [pre.CHEVRON]
        self.assertEqual(b3._close_tray_flyout(self.driver), {"label": "CloseTrayOverflow", "closed": True})
        self.assertEqual(self.vm.actions, [pre.CHEVRON_CLICK])
        self.assertFalse(self.driver.tray_overflow_open())

    def test_a_flyout_that_stays_open_is_a_failure_not_a_note(self) -> None:
        self.vm.set_windows(pre.OVERFLOW_OPEN)
        self.vm._uia_items = [pre.CHEVRON]
        self.vm.chevron_dead = True
        with mock.patch("time.sleep"), self.assertRaises(ScenarioFailure) as caught:
            b3._close_tray_flyout(self.driver)
        self.assertIn("is still open after a click on its chevron", str(caught.exception))

    def test_an_open_flyout_without_a_chevron_is_a_failure(self) -> None:
        self.vm.set_windows(pre.OVERFLOW_OPEN)
        with self.assertRaises(ScenarioFailure) as caught:
            b3._close_tray_flyout(self.driver)
        self.assertIn("Explorer lists no chevron to close it with", str(caught.exception))
        self.assertEqual(self.vm.actions, [])


if __name__ == "__main__":
    unittest.main()
