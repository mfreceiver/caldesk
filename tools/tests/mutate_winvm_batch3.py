"""Mutation check for ``tools/tests/`` (manual tool, NOT part of ``scripts/check.sh``).

Each mutation re-introduces one known bug in a COPY of the tools modules under ``.build/mutation/``; the regression suite
must fail for every one of them. The copy is made so the working tree is never touched.

Every anchor is an exact source line of the module it names (``tools/winvm_batch3.py``, ``tools/winvm_scenarios.py`` or
``tools/winvm_synclog.py``). After a refactor the script stops with "anchor found 0 times" - update the anchor, do not
delete the mutation.

Run: ``python3 tools/tests/mutate_winvm_batch3.py``
"""
from __future__ import annotations

import pathlib
import shutil
import subprocess
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[2]
SRC = ROOT / "tools"
MODULES = ("winvm_batch3.py", "winvm_scenarios.py", "winvm_synclog.py")

# name: (module, original source, mutated source)
MUTATIONS = {
    "A exact-key extraction (the bug that killed batch3-083929)": (
        "winvm_batch3.py",
        '    flat = {str(k).lower(): v for k, v in raw.items()}\n    fields: dict[str, int] = {}\n    for key in _PLACEMENT_KEYS:\n        value = flat.get(key.lower())\n',
        '    fields: dict[str, int] = {}\n    for key in _PLACEMENT_KEYS:\n        value = raw.get(key)\n'),
    "B lower-cased report but case-sensitive lookup": (
        "winvm_batch3.py", "value = flat.get(key.lower())", "value = flat.get(key)"),
    "C bool accepted as a number": (
        "winvm_batch3.py",
        "if isinstance(value, bool) or not isinstance(value, (int, float))", "if not isinstance(value, (int, float))"),
    "D tolerance widened to 30px": (
        "winvm_batch3.py",
        "def _placement_matches(expected: dict, observed: dict, *, tol: int = 2)", "def _placement_matches(expected: dict, observed: dict, *, tol: int = 30)"),
    "E read-back no longer verified": (
        "winvm_batch3.py",
        "isinstance(observed, dict) and _placement_matches(saved, observed),", "True,"),
    "F guest refusal swallowed": (
        "winvm_batch3.py",
        '            _annotate_note(ex, "shared Notepad placement restore failed")\n            cleanup_errs.append(ex)\n',
        '            _annotate_note(ex, "shared Notepad placement restore failed")\n'),
    "G restore claimed before the guest confirmed": (
        "winvm_batch3.py",
        '        res = _req(drv, "setplacement", {"hwnd": int(hwnd), "placement": {k: int(saved[k]) for k in _PLACEMENT_KEYS}})\n',
        '        info["placementRestored"] = True\n        res = _req(drv, "setplacement", {"hwnd": int(hwnd), "placement": {k: int(saved[k]) for k in _PLACEMENT_KEYS}})\n'),
    "H snapshot also asks hidden helper windows": (
        "winvm_batch3.py",
        '    visible = {int(w.get("Hwnd") or 0) for w in drv.windows(process="notepad")}\n',
        '    visible = {int(w.get("Hwnd") or 0) for w in drv.windows(process="notepad", all_=True)}\n'),
    # Pre-flight guards (2026-12-08: five PASS runs had judged a two-day-old exe; the next one died on a firewall prompt)
    "I stale build accepted": (
        "winvm_batch3.py", "    if newest_mtime > stat.st_mtime:\n", "    if False:\n"),
    "J build outputs under bin/obj counted as sources": (
        "winvm_batch3.py",
        "        and not any(part in _BUILD_INPUT_SKIP_DIRS for part in p.relative_to(root / \"src\").parts[:-1])\n",
        "        and True\n"),
    "K installed exe compared by nothing": (
        "winvm_batch3.py",
        '        installed["size"] == build["artifactSize"] and installed["sha256"] == build["artifactSha256"],\n',
        "        True,\n"),
    "L hash format no longer validated": (
        "winvm_batch3.py",
        '    if not size.isdigit() or not re.fullmatch(r"[0-9a-f]{64}", sha):\n',
        "    if not size.isdigit():\n"),
    "M installed exe hashed with MD5": (
        "winvm_batch3.py",
        "Get-FileHash -LiteralPath {_psq(exe)} -Algorithm SHA256",
        "Get-FileHash -LiteralPath {_psq(exe)} -Algorithm MD5"),
    "N desktop-free guard accepts a system prompt": (
        "winvm_batch3.py", "    prompts = drv.system_prompts()\n    if prompts:\n", "    prompts = drv.system_prompts()\n    if False:\n"),
    "O installed-build check not wired into the scenario": (
        "winvm_batch3.py", "        _check_installed_build(installed, build)\n", ""),
    "P desktop-free check not wired into the scenario": (
        "winvm_batch3.py", "        prompts = _check_desktop_free(drv)\n", "        prompts = []\n"),
    "Q prompt looked up in the window listing again (the 12:50 blind version)": (
        "winvm_scenarios.py",
        '        foreground = (self.need(self.vm.request("fg", {})) or {}).get("foreground")\n',
        '        foreground = next((w for w in self.windows(process=None)\n'
        '                          if str(w.get("Class") or "").startswith("Shell_SystemDialog") and int(w.get("Width") or 0) > 0), None)\n'),
    "Q2 dialog class no longer recognised": (
        "winvm_scenarios.py",
        '        if not isinstance(foreground, dict) or str(foreground.get("Class") or "") != self.SYSTEM_DIALOG_CLASS:\n            return []\n',
        '        if not isinstance(foreground, dict):\n            return []\n        if str(foreground.get("Class") or "") != self.SYSTEM_DIALOG_CLASS:\n            return [{"foreground": True}]\n'),
    "Q3 fg reply read without unwrapping (said 'no prompt' on the real desktop)": (
        "winvm_scenarios.py",
        '        foreground = (self.need(self.vm.request("fg", {})) or {}).get("foreground")\n',
        '        foreground = (self.vm.request("fg", {}) or {}).get("foreground")\n'),
    "Q4 standing prompt ignored": (
        "winvm_scenarios.py",
        '        if not isinstance(foreground, dict) or str(foreground.get("Class") or "") != self.SYSTEM_DIALOG_CLASS:\n            return []\n',
        '        if True:\n            return []\n'),
    "R tray flyout judged by the minimized flag alone (said 'open' for every hidden flyout)": (
        "winvm_scenarios.py",
        '        return any(not w.get("Minimized") and _has_style(w, WS_VISIBLE) for w in self.tray_overflow_windows())\n',
        '        return any(not w.get("Minimized") for w in self.tray_overflow_windows())\n'),
    "S tray icon timeout loses the desktop state": (
        "winvm_scenarios.py",
        '                f"{ex} | tray overflow flyout open={self.tray_overflow_open()} | {self.describe_system_prompts()}"\n',
        '                f"{ex}"\n'),
    "T prompt row reported without its window identity": (
        "winvm_scenarios.py",
        '        return [{"hwnd": foreground.get("Hwnd"), "pid": foreground.get("Pid"), "process": foreground.get("Process"),\n',
        '        return [{"hwnd": None, "pid": foreground.get("Pid"), "process": foreground.get("Process"),\n',
    ),
    # Tray overflow flyout (2026-12-09: minimized flyout, phantom icon rectangle, right-click on the wallpaper)
    "U icon rectangle trusted while the flyout is not painted": (
        "winvm_scenarios.py",
        '            if icons and (chevron is None or self.tray_overflow_open() or _in_taskbar_row(icons[0], chevron)):\n',
        '            if icons:\n',
    ),
    "V minimized flyout not repaired before the chevron is clicked": (
        "winvm_scenarios.py",
        "            self.repair_tray_overflow()\n            self.click_tray_chevron(chevron)\n",
        "            self.click_tray_chevron(chevron)\n",
    ),
    "W repair-tray-overflow refused reply swallowed": (
        "winvm_scenarios.py",
        '            if res.get("refused"):\n',
        "            if False:\n",
    ),
    "X icon returned although the flyout never showed": (
        "winvm_scenarios.py",
        '        if chevron is not None and not (self.tray_overflow_open() or _in_taskbar_row(icons[0], chevron)):\n',
        '        if False:\n',
    ),
    "Y repair-tray-overflow closed=False reply swallowed": (
        "winvm_scenarios.py",
        '            if res.get("closed") is not True or final.get("minimized") is True:\n',
        "            if False:\n",
    ),
    "Z pre-flight flyout check not wired into the scenario": (
        "winvm_batch3.py", '        tray_flyout = _check_tray_flyout(drv)\n', '        tray_flyout = {"repaired": []}\n'),
    "AA pre-flight accepts a chevron that shows nothing": (
        "winvm_batch3.py", "    if not drv.tray_overflow_open():\n        raise ScenarioFailure", "    if False:\n        raise ScenarioFailure"),
    # "立即同步" attribution (2026-12-09: full run batch3-022840 died on the very pass its click had caused)
    "AB attribution window closed (the failure of batch3-022840)": (
        "winvm_synclog.py", "ATTRIBUTION_WINDOW_S = 10.0\n", "ATTRIBUTION_WINDOW_S = 0.0\n"),
    "AC stamp taken before the click path instead of while the menu is up": (
        "winvm_batch3.py",
        '    drv.click_tray_menu("立即同步", on_menu_open=note)\n',
        '    note()\n    drv.click_tray_menu("立即同步")\n'),
    "AD a menu that never opened still yields a stamp": (
        "winvm_batch3.py", '    if "at" not in stamp:\n        raise ScenarioFailure', '    if False:\n        raise ScenarioFailure'),
    "AE later rounds counted as the click's": (
        "winvm_synclog.py",
        '        else:\n            later.append(rnd)\n',
        '        else:\n            attributed.append(rnd)\n',
    ),
    "AF a round that began before the item was activated is accepted": (
        "winvm_synclog.py",
        '        if start < click_epoch:\n            before.append(rnd)\n',
        '        if start < click_epoch - 1.0:\n            before.append(rnd)\n',
    ),
    "AN reports before the anchor not cut backwards": (
        "winvm_synclog.py",
        "            leading = next(j for j, r in enumerate(stretch) if r is anchor_report) % per_round\n",
        "            leading = 0\n"),
    "AO leftover ignored in the verdict": (
        "winvm_synclog.py",
        '        "attributable": len(attributed) == 1 and not before and leftover == 0,\n',
        '        "attributable": len(attributed) == 1 and not before,\n',
    ),
    "AP two rounds in the window pass as one": (
        "winvm_synclog.py",
        '        "attributable": len(attributed) == 1 and not before and leftover == 0,\n',
        '        "attributable": len(attributed) >= 1 and not before and leftover == 0,\n',
    ),
    "AQ a round before the click ignored": (
        "winvm_synclog.py",
        '        "attributable": len(attributed) == 1 and not before and leftover == 0,\n',
        '        "attributable": len(attributed) == 1 and leftover == 0,\n',
    ),
    "AR a REPORT with status 207 passes for a sync report whatever its note": (
        "winvm_synclog.py",
        '    return str(r.get("note") or "").startswith(SYNC_REPORT_NOTE)\n',
        '    return True\n',
    ),
    "AS no round at all passes for the click's": (
        "winvm_synclog.py",
        '        "attributable": len(attributed) == 1 and not before and leftover == 0,\n',
        '        "attributable": len(attributed) >= 0 and not before and leftover == 0,\n',
    ),
    "AG timer reading ignores the click path's lead": (
        "winvm_batch3.py",
        "    safe = margin_s <= phase <= interval_s - 3.0 - _SYNC_START_SLACK_S - margin_s - lead_s\n",
        "    safe = margin_s <= phase <= interval_s - 3.0 - _SYNC_START_SLACK_S - margin_s\n"),
    "AH unreadable time base passes for a proof": (
        "winvm_batch3.py", '        return {**clock, "ticks": []}', '        return {**clock, "known": True, "ticks": []}'),
    "AI tick windows skip the one the observed window starts in": (
        "winvm_batch3.py",
        "    k_lo = max(0, int((lo - start_utc).total_seconds() // interval_s) - 1)\n",
        "    k_lo = max(0, int((lo - start_utc).total_seconds() // interval_s) + 1)\n"),
    "AJ guest clock offset applied with the wrong sign": (
        "winvm_batch3.py",
        '    ticks = _sync_tick_windows(clock["start"], clock["intervalS"], lo_utc + shift - tol, hi_utc + shift + tol)\n',
        '    ticks = _sync_tick_windows(clock["start"], clock["intervalS"], lo_utc - shift - tol, hi_utc - shift + tol)\n'),
    "AK tick windows not widened by the clock tolerance": (
        "winvm_batch3.py", "lo_utc + shift - tol, hi_utc + shift + tol)", "lo_utc + shift, hi_utc + shift)"),
    "AL a missing CalDesk process reported without a reason": (
        "winvm_batch3.py", '    if probe == "NO-PROCESS":\n', "    if False:\n"),
    "AM process start and now swapped in the phase reading": (
        "winvm_batch3.py",
        '    started, _, now = probe.partition("|")\n',
        '    now, _, started = probe.partition("|")\n'),
    # Rounds by request count, one rule for both steps (2026-12-11: Sol review 1)
    "AT the tray step passes without a verdict": (
        "winvm_batch3.py",
        '        _check(rounds["attributable"], "exactly one synchronisation round must be the 立即同步 click\'s: " + verdict_text(rounds))\n',
        '        _check(True, verdict_text(rounds))\n'),
    "AU the reminder step judges the delivery by the attributed list": (
        "winvm_batch3.py", '            round_seen["attributable"],\n', '            round_seen["attributed"],\n'),
    "AV the reminder step does not read the server at all": (
        "winvm_batch3.py",
        '        round_seen = _sync_round_evidence(srv, seq0, t_click_rem, settle_s=0.0)\n',
        '        round_seen = {"attributable": True, "perRound": 3}\n'),
    "AW a second reminder accepted (two 'Calendar reminder sent' lines)": (
        "winvm_batch3.py", '            len(sent_lines) == 1,\n', '            len(sent_lines) >= 1,\n'),
    "AX a toast shown twice counted once": (
        "winvm_batch3.py", '            len(occurrences.events) == 1,\n', '            len(occurrences.events) >= 1,\n'),
    "AY a banner back after one missed scan counted twice": (
        "winvm_batch3.py", "    ABSENCE_SAMPLES = 2\n", "    ABSENCE_SAMPLES = 1\n"),
    "AZ the first sighting of a toast not counted": (
        "winvm_batch3.py",
        '            if self._absent_for.get(sig, self.ABSENCE_SAMPLES) >= self.ABSENCE_SAMPLES:\n',
        '            if self._absent_for.get(sig, 0) >= self.ABSENCE_SAMPLES:\n'),
    "BA two toasts on screen at once counted once": (
        "winvm_batch3.py",
        '                self.events.append({"at": round(now, 1), **h})\n                new += 1\n',
        '                if not new:\n                    self.events.append({"at": round(now, 1), **h})\n                new += 1\n'),
    # What a run leaves behind on the user's desktop (2026-12-11: Sol review 2)
    "BB explorer ended although the user has a File Explorer window": (
        "winvm_batch3.py",
        '    activity = _explorer_user_activity(drv)\n    if activity["conflict"]:\n',
        '    activity = _explorer_user_activity(drv)\n    if False:\n'),
    "BC the folder windows counted before the stop are not counted again inside it": (
        "winvm_batch3.py",
        '    if int(count.group(1)) != 0 or busy is None or int(busy.group(1)) != 0:\n',
        '    if False or busy is None or int(busy.group(1)) != 0:\n',
    ),
    "BD the stop is sent again when the guest did not answer the first one": (
        "winvm_batch3.py",
        "        out = drv.desktop_eval(_EXPLORER_STOP_IF_QUIET_PS)\n",
        "        drv.desktop_eval(_EXPLORER_STOP_IF_QUIET_PS)\n        out = drv.desktop_eval(_EXPLORER_STOP_IF_QUIET_PS)\n"),
    "BE an explorer that survived a lost reply passes for stopped": (
        "winvm_batch3.py",
        '        survivors = sorted({f"{pid}|{ticks}" for pid, ticks in sorted(originals.items()) if seen.get(pid) == ticks} | alive)\n',
        '        survivors = []\n',
    ),
    "BF explorer processes still running after the stop pass for stopped": (
        "winvm_batch3.py",
        '        int(left.group(1)) == 0,\n',
        '        True,\n',
    ),
    "BG a key that never existed is deleted together with the value this run wrote": (
        "winvm_batch3.py", 'remove_key_if_empty=not theme0["keyExists"])', "remove_key_if_empty=True)"),
    "BH a key that never existed is left behind": (
        "winvm_batch3.py", 'remove_key_if_empty=not theme0["keyExists"])', "remove_key_if_empty=False)"),
    "BI a reply with no KEY line reads as 'the key never existed'": (
        "winvm_batch3.py",
        '        ("KEY=absent" in out) != key_present and (not key_present or m is not None) and value in ("", "0", "1"),\n',
        '        (not key_present or m is not None) and value in ("", "0", "1"),\n'),
    "BJ a restore that did not take passes for restored": (
        "winvm_batch3.py",
        '    _check(_theme_state_matches(now, theme0), f"the guest\'s system theme is not as the preflight found it: now {now}, was {theme0}")\n',
        '    _check(True, f"the guest\'s system theme is not as the preflight found it: now {now}, was {theme0}")\n'),
    "BK the theme is not put back when the checks inside the block fail": (
        "winvm_batch3.py", '            session["restore"] = _restore_system_theme(drv, theme0)\n', '            session["restore"] = None\n'),
    "BL the flip is written before the restore protection starts (a lost read-back leaves it flipped)": (
        "winvm_batch3.py",
        '    errors: list[BaseException] = []\n    try:\n        _set_system_theme(drv, light)\n',
        '    errors: list[BaseException] = []\n    _set_system_theme(drv, light)\n    try:\n'),
    "BM the flyout a run toggled is left open": (
        "winvm_batch3.py", "        flyout_touched = True\n", "        flyout_touched = False\n"),
    "BN the chevron is clicked while a system prompt owns the desktop": (
        "winvm_batch3.py",
        '    prompts = drv.system_prompts()\n    _check(\n        not prompts,\n        f"the tray overflow flyout is open and was left open: a system prompt owns the desktop',
        '    prompts = drv.system_prompts()\n    _check(\n        True,\n        f"the tray overflow flyout is open and was left open: a system prompt owns the desktop'),
    "BO a flyout still open after the click is reported as closed": (
        "winvm_batch3.py", '        not still,\n        "the tray overflow flyout is still open after a click on its chevron ', '        True,\n        "the tray overflow flyout is still open after a click on its chevron '),
    "BP the diagnostics of a refused run may update the agent": (
        "winvm_batch3.py", "    vm.read_only = True\n    try:\n        yield\n", "    vm.read_only = False\n    try:\n        yield\n"),
    "BQ the read-only flag is left set after a refused run": (
        "winvm_batch3.py", "    finally:\n        vm.read_only = False\n", "    finally:\n        pass\n"),
    "BR a key that was to go and stayed passes for restored": (
        "winvm_batch3.py", "    return observed == wanted\n",
        '    return observed["valueExists"] == wanted["valueExists"] and observed["value"] == wanted["value"] and (\n'
        '        wanted["keyExists"] is False or observed["keyExists"] is True\n    )\n'),
    # Guarded tray dispatch, menu close, and repair-tray-overflow (review item #4)
    "BS click_point_guarded allows clicking with zero hit guards": (
        "winvm_scenarios.py",
        '        if not expected:\n            raise ScenarioFailure(f"click_point_guarded({what!r}) at ({px},{py}) requires at least one hit guard")\n',
        "        if False:\n            pass\n",
    ),
    "BT click_point_guarded ignores refused click reply": (
        "winvm_scenarios.py",
        '        if data.get("refused"):\n',
        "        if False:\n",
    ),
    "BU refused click diagnostic drops expected target and actual hit windows": (
        "winvm_scenarios.py",
        '                f"expected={_format_expected_target(merged_expected)} | "\n'
        '                f"actual root={_format_window_brief(root_win)} | "\n'
        '                f"actual direct={_format_window_brief(direct_win)} | "\n',
        '                ""\n',
    ),
    "BV refused click diagnostic drops desktop system prompt check": (
        "winvm_scenarios.py",
        '                f"warnings={warnings!r} | {self.describe_system_prompts()}"\n',
        '                f"warnings={warnings!r}"\n',
    ),
    "BW click_point_guarded skips non-refused actualHit verification": (
        "winvm_scenarios.py",
        '        actual_hit = data.get("actualHit")\n',
        '        actual_hit = {"root": {}}\n',
    ),
    "BX click_point_guarded accepts non-dict click reply": (
        "winvm_scenarios.py",
        "        if not isinstance(data, dict):\n",
        "        if False:\n",
    ),
    "BY chevron click drops taskbar requireHitClasses": (
        "winvm_scenarios.py",
        "            require_hit_classes=self.TRAY_TASKBAR_CLASSES,\n",
        "            require_hit_classes=None,\n",
    ),
    "BZ chevron click drops requireHitProcess": (
        "winvm_scenarios.py",
        '            require_hit_classes=self.TRAY_TASKBAR_CLASSES,\n            require_hit_process="explorer",\n',
        "            require_hit_classes=self.TRAY_TASKBAR_CLASSES,\n            require_hit_process=None,\n",
    ),
    "CA chevron click drops requireHitBounds": (
        "winvm_scenarios.py",
        '            require_hit_process="explorer",\n            require_hit_bounds=cr,\n',
        '            require_hit_process="explorer",\n            require_hit_bounds=None,\n',
    ),
    "CB missing chevron misclassified as flyout instead of unknown": (
        "winvm_scenarios.py",
        '            if chevron is None:\n                self._last_tray_icon_location = "unknown"\n',
        '            if chevron is None:\n                self._last_tray_icon_location = "flyout"\n',
    ),
    "CC promoted taskbar icon misclassified as flyout": (
        "winvm_scenarios.py",
        '            elif _in_taskbar_row(icon, chevron):\n                self._last_tray_icon_location = "taskbar"\n',
        '            elif _in_taskbar_row(icon, chevron):\n                self._last_tray_icon_location = "flyout"\n',
    ),
    "CD flyout-open icon click weakens classes to also allow taskbar": (
        "winvm_scenarios.py",
        '        if location == "flyout":\n            return [self.TRAY_OVERFLOW_CLASS]\n',
        '        if location == "flyout":\n            return [self.TRAY_OVERFLOW_CLASS, *self.TRAY_TASKBAR_CLASSES]\n',
    ),
    "CE taskbar icon click weakens classes to also allow flyout": (
        "winvm_scenarios.py",
        '        if location == "taskbar":\n            return list(self.TRAY_TASKBAR_CLASSES)\n',
        '        if location == "taskbar":\n            return [self.TRAY_OVERFLOW_CLASS, *self.TRAY_TASKBAR_CLASSES]\n',
    ),
    "CF unknown icon click omits flyout class": (
        "winvm_scenarios.py",
        '        if location == "unknown":\n            return [self.TRAY_OVERFLOW_CLASS, *self.TRAY_TASKBAR_CLASSES]\n',
        '        if location == "unknown":\n            return list(self.TRAY_TASKBAR_CLASSES)\n',
    ),
    "CG direct click_tray_icon fallback ignores tray_overflow_open": (
        "winvm_scenarios.py",
        "        if self.tray_overflow_open():\n            return [self.TRAY_OVERFLOW_CLASS]\n",
        "        if False:\n            return [self.TRAY_OVERFLOW_CLASS]\n",
    ),
    "CH get_tray_menu_items keeps stale menuWindow across calls": (
        "winvm_scenarios.py",
        "    def get_tray_menu_items(self) -> list[dict]:\n        self._last_tray_menu_window = None\n",
        "    def get_tray_menu_items(self) -> list[dict]:\n",
    ),
    "CI get_tray_menu_items right-clicks icon without guards": (
        "winvm_scenarios.py",
        '        self.click_tray_icon(icon, button="right", count=1, what="CalDesk tray icon (context menu)")\n',
        '        self.need(self.vm.request("click", {"x": icon["rect"]["cx"], "y": icon["rect"]["cy"], "button": "right", "count": 1, "modifiers": ""}))\n',
    ),
    "CJ get_tray_menu_items ignores menuWindows fallback list": (
        "winvm_scenarios.py",
        '                if not isinstance(menu_win, dict):\n                    menu_wins = data.get("menuWindows") or []\n                    menu_win = menu_wins[0] if menu_wins and isinstance(menu_wins[0], dict) else None\n',
        "                if False:\n                    pass\n",
    ),
    "CK click_tray_menu clicks blind when menuWindow cannot be determined": (
        "winvm_scenarios.py",
        '        if (\n            menu_hwnd <= 0\n            or menu_pid <= 0\n            or menu_bounds is None\n            or menu_bounds["width"] <= 0\n            or menu_bounds["height"] <= 0\n        ):\n',
        "        if False:\n",
    ),
    "CL click_tray_menu drops requireHitHwnd guard": (
        "winvm_scenarios.py",
        "            require_hit_hwnd=menu_hwnd,\n",
        "            require_hit_hwnd=None,\n",
    ),
    "CM click_tray_menu drops requireHitPid guard": (
        "winvm_scenarios.py",
        "            require_hit_pid=menu_pid,\n",
        "            require_hit_pid=None,\n",
    ),
    "CN click_tray_menu drops requireHitBounds guard": (
        "winvm_scenarios.py",
        "            require_hit_bounds=menu_bounds,\n",
        "            require_hit_bounds=None,\n",
    ),
    "CO click_tray_menu drops #32768 requireHitClasses guard": (
        "winvm_scenarios.py",
        "            require_hit_classes=[self.TRAY_MENU_CLASS],\n",
        "            require_hit_classes=None,\n",
    ),
    "CP repair_tray_overflow skips missing-identity guard": (
        "winvm_scenarios.py",
        "            if hwnd <= 0 or pid <= 0 or not win_class or not win_proc:\n",
        "            if False:\n",
    ),
    "CQ repair_tray_overflow omits pid from request payload": (
        "winvm_scenarios.py",
        '            expected = {"hwnd": hwnd, "pid": pid, "class": win_class, "process": win_proc}\n',
        '            expected = {"hwnd": hwnd, "class": win_class, "process": win_proc}\n',
    ),
    "CR repair_tray_overflow skips post-repair minimized re-check": (
        "winvm_scenarios.py",
        "        if still:\n",
        "        if False:\n",
    ),
    "CS _close_tray_menu sends Esc even when no menu window exists": (
        "winvm_batch3.py",
        '        return {"alreadyClosed": True, "closed": False, "sentEscape": False}\n',
        '        menu_win = {"Hwnd": 1, "Pid": 1}\n',
    ),
    "CT _close_tray_menu returns alreadyClosed when count>0 without menuWindow": (
        "winvm_batch3.py",
        '        if int(menu_data.get("count") or 0) > 0:\n',
        "        if False:\n",
    ),
    "CU _close_tray_menu skips invalid menu_pid guard": (
        "winvm_batch3.py",
        "    if menu_pid <= 0:\n",
        "    if False:\n",
    ),
    "CV _close_tray_menu skips missing foreground guard": (
        "winvm_batch3.py",
        "    if not isinstance(fg, dict):\n",
        "    if False:\n",
    ),
    "CW _close_tray_menu sends Esc when foreground belongs to another process": (
        "winvm_batch3.py",
        "    if fg_pid != menu_pid and not (menu_hwnd > 0 and fg_hwnd == menu_hwnd):\n",
        "    if False:\n",
    ),
    "CX _close_tray_menu rejects foreground matching menu hwnd": (
        "winvm_batch3.py",
        "    if fg_pid != menu_pid and not (menu_hwnd > 0 and fg_hwnd == menu_hwnd):\n",
        "    if fg_pid != menu_pid:\n",
    ),
    "CY _close_tray_menu drops requireMenuPid guard": (
        "winvm_batch3.py",
        '            "requireMenuPid": menu_pid,\n',
        "",
    ),
    "CZ _close_tray_menu drops requireForegroundPid guard": (
        "winvm_batch3.py",
        '            "requireForegroundPid": menu_pid,\n',
        "",
    ),
    "DA _close_tray_menu ignores refused Esc reply": (
        "winvm_batch3.py",
        '    if not isinstance(key_res, dict) or key_res.get("refused"):\n',
        "    if False:\n",
    ),
    "DB _close_tray_menu stops polling while menuWindow is still visible": (
        "winvm_batch3.py",
        '        if int(poll.get("count") or 0) == 0 and not isinstance(poll_win, dict) and not poll_wins:\n',
        '        if int(poll.get("count") or 0) == 0:\n',
    ),
    "DC _tray_icons_now probe-open chevron click unguarded": (
        "winvm_batch3.py",
        '    drv.click_tray_chevron(chevron, what="tray overflow chevron (icon probe open)")\n',
        '    _req(drv, "click", {"x": chevron["rect"]["cx"], "y": chevron["rect"]["cy"], "count": 1})\n',
    ),
    "DD _tray_icons_now probe-close chevron click unguarded": (
        "winvm_batch3.py",
        '    drv.click_tray_chevron(chevron, what="tray overflow chevron (icon probe close)")  # close the flyout this probe opened\n',
        '    _req(drv, "click", {"x": chevron["rect"]["cx"], "y": chevron["rect"]["cy"], "count": 1})\n',
    ),
    "DE _check_tray_flyout chevron click unguarded": (
        "winvm_batch3.py",
        '        drv.click_tray_chevron(chevron, what="tray overflow chevron (preflight)")\n',
        '        _req(drv, "click", {"x": cr["cx"], "y": cr["cy"], "count": 1})\n',
    ),
    "DF _close_tray_flyout chevron click unguarded": (
        "winvm_batch3.py",
        '    drv.click_tray_chevron(chevron, what="tray overflow chevron (teardown)")\n',
        '    _req(drv, "click", {"x": chevron["rect"]["cx"], "y": chevron["rect"]["cy"], "count": 1})\n',
    ),
    "DG _click_tray_icon_mode clicks icon unguarded": (
        "winvm_batch3.py",
        '    data = drv.click_tray_icon(icon, button="left", count=count, what=what)\n',
        '    data = _req(drv, "click", {"x": icon["rect"]["cx"], "y": icon["rect"]["cy"], "count": count})\n',
    ),
    # The shell Windows starts again is not a survivor (2026-12-11: full run batch3-213357)
    "DH survivors counted by name again (the restarted shell passes for a survivor)": (
        "winvm_batch3.py",
        '    "$left = @($shellIds | Where-Object { $f = $_ -split \'\\\\|\'; $p = Get-Process -Id ([int]$f[0]) -ErrorAction SilentlyContinue; $null -ne $p -and $p.StartTime.ToUniversalTime().Ticks -eq [long]$f[1] }); "\n',
        '    "$left = @(Get-Process -Name explorer -ErrorAction SilentlyContinue); "\n',
    ),
    "DI the restarted shell is not reported on its own line": (
        "winvm_batch3.py",
        '    "\'NEW=\' + ($new -join \',\'); \'NEWWHY=\' + $newWhy }"\n',
        '    "}"\n',
    ),
    "DJ the processes read before a lost reply are forgotten": (
        "winvm_batch3.py",
        '    before = activity["shellOwners"]\n',
        '    before = []\n',
    ),
    "DK a shell restarted after a lost reply is not reported": (
        "winvm_batch3.py",
        '            "newPids": sorted(seen),\n',
        '            "newPids": [],\n',
    ),
    "DL the ended and the restarted processes swap places": (
        "winvm_batch3.py",
        '    result = {"stopped": True, "pids": ids, "newPids": new_pids, "shellOwners": shell_ids, **reading}\n',
        '    result = {"stopped": True, "pids": new_pids, "newPids": ids, "shellOwners": shell_ids, **reading}\n',
    ),
    "DM a folder window opened meanwhile is counted in the first pass only": (
        "winvm_batch3.py",
        '    "if ($n -eq 0 -and $busy -eq 0) { "\n',
        '    "if ($busy -eq 0) { "\n',
    ),
    # A reply is believed only as far as the desktop agrees (2026-12-11: Sol review 2)
    "DN a reply that calls a still-minimized flyout closed is believed": (
        "winvm_scenarios.py",
        '            if res.get("closed") is not True or final.get("minimized") is True:\n',
        '            if res.get("closed") is not True:\n',
    ),
    "DO the flyout is not listed again after a repair": (
        "winvm_scenarios.py", '        if repaired:\n', '        if False:\n'),
    "DP a point-mode reply without a verified hit is accepted": (
        "winvm_scenarios.py",
        '        if not isinstance(actual_hit, dict) or not isinstance(actual_hit.get("root"), dict):\n',
        '        if False:\n',
    ),
    # An empty sync status reading is a missing status line (2026-12-11: Sol review 2)
    "DQ an empty sync status reading passes for a status": (
        "winvm_batch3.py", '        bool((status or "").strip()),\n', '        True,\n'),
    "DR the status before the 立即同步 click read without the check": (
        "winvm_batch3.py",
        '            idle_status = _sync_status_text(drv, "before the 立即同步 click")\n',
        '            idle_status = drv.wait_sync_idle(timeout=30)\n',
    ),
    "DS the status after the 立即同步 click read without the check": (
        "winvm_batch3.py",
        '            "status": _sync_status_text(drv, "after the 立即同步 click"),\n',
        '            "status": drv.wait_sync_idle(timeout=30),\n',
    ),
    # A run is a round only when it reports every calendar of the server's table exactly once (2026-12-15: TODO 1.3)
    "DT a run of the right count is a round whatever calendars it reported": (
        "winvm_synclog.py",
        '        if len(run) != per_round or sorted(str(r.get("path")) for r in run) != expected:\n',
        '        if len(run) != per_round:\n',
    ),
    # A pure "compare sets, ignore multiplicity" mutant is not listed: runs are cut by count (reports[i:i + per_round]),
    # so a full run has per_round = len(expected) reports and its path set equals the expected set only when no path
    # repeats - such a mutant behaves exactly like the original and no test could kill it. The one below drops the
    # "exactly once" the same way a set comparison would, for the runs where it shows.
    "DU a run is a round when every path it reports is one of the expected calendars": (
        "winvm_synclog.py",
        '        if len(run) != per_round or sorted(str(r.get("path")) for r in run) != expected:\n',
        '        if len(run) != per_round or not set(str(r.get("path")) for r in run) <= set(expected):\n',
    ),
    "DV the reminder step judges its round against every calendar of the table, deleted ones too": (
        "winvm_batch3.py",
        '        if entry.get("deleted"):\n            continue\n',
        '        pass\n',
    ),
    "DW the reminder step judges its round against the paths it happens to see": (
        "winvm_batch3.py",
        'round_seen["perRound"], t_click_rem.timestamp(), round_seen["expectedPaths"])',
        'round_seen["perRound"], t_click_rem.timestamp(), sorted({str(r.get("path")) for r in srv.state()["requests"] if r.get("path")}))',
    ),
    "DX the evidence does not say which calendars were expected": (
        "winvm_synclog.py", '        "expectedPaths": result["expectedPaths"],\n', '        "expectedPaths": [],\n',
    ),
    "DY the waiting reading drops the expected calendars": (
        "winvm_synclog.py",
        '    time.sleep(settle_s)\n    result = sync_rounds(get_requests(), seq0, per_round, click_epoch, expected_paths)\n',
        '    time.sleep(settle_s)\n    result = sync_rounds(get_requests(), seq0, per_round, click_epoch, sorted({str(r.get("path")) for r in get_requests()}))\n',
    ),
    # The shell is ended by one call that proves the desktop quiet and names the shell's own processes (2026-12-15: TODO 1.3)
    "DZ the shell is ended although the stop call itself sees a file-operation window": (
        "winvm_batch3.py",
        '    if int(count.group(1)) != 0 or busy is None or int(busy.group(1)) != 0:\n',
        '    if int(count.group(1)) != 0 or busy is None:\n',
    ),
    "EA the stop call looks for no file-operation window": (
        "winvm_batch3.py",
        '    "if (($classes -contains $cls) -or $title.IsMatch($text)) { $busy++ } "\n',
        '    "if ($false) { $busy++ } "\n',
    ),
    "EB the stop call looks for no file-operation class": (
        "winvm_batch3.py",
        '    f"$classes = @({\', \'.join(_psq(c) for c in sorted(_FILE_OPERATION_CLASSES))}); "\n',
        '    "$classes = @(); "\n',
    ),
    "EC the stop call matches no busy title": (
        "winvm_batch3.py",
        '    f"$title = [regex]::new({_psq(_EXPLORER_BUSY_TITLE_PS)}, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase); "\n',
        '    "$title = [regex]::new(\'(?!)\', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase); "\n',
    ),
    "ED every process named explorer is ended": (
        "winvm_batch3.py",
        '    "Stop-Process -Id $ids -Force -ErrorAction Stop; "\n',
        '    "Stop-Process -Name explorer -Force -ErrorAction Stop; "\n',
    ),
    "EE the processes to end are taken by name, not from the shell windows": (
        "winvm_batch3.py",
        '    "$ids = @($shellIds | ForEach-Object { [int](($_ -split \'\\\\|\')[0]) }); "\n',
        '    "$ids = @(Get-Process -Name explorer -ErrorAction SilentlyContinue | ForEach-Object { $_.Id }); "\n',
    ),
    "EF a quiet desktop without a shell window is not marked": (
        "winvm_batch3.py", '    "} else { \'NOSHELL=1\'; \'PIDS=\' }; "\n', '    "} else { \'PIDS=\' }; "\n'),
    "EG any window class names the shell, the folder window's too": (
        "winvm_batch3.py",
        '    "if ($taskbars -contains $cls) { $owners += $inst }; "\n',
        '    "if ($cls) { $owners += $inst }; "\n',
    ),
    "EH a missing or unreadable busy count passes for quiet": (
        "winvm_batch3.py",
        '    if int(count.group(1)) != 0 or busy is None or int(busy.group(1)) != 0:\n',
        '    if int(count.group(1)) != 0 or (busy is not None and int(busy.group(1)) != 0):\n',
    ),
    "EI processes ended that are not exactly the shell's owners pass for stopped": (
        "winvm_batch3.py",
        '        set(ids) == set(shell),\n',
        '        True,\n',
    ),
    "EJ a quiet desktop whose shell no window names is 'stopped'": (
        "winvm_batch3.py",
        '    if _line_of(out, "NOSHELL=") != "":\n',
        '    if False:\n',
    ),
    "EK the reminder step takes the table's keys - the slugs - for the calendars' paths": (
        "winvm_batch3.py",
        '    for entry in calendars.values():\n',
        '    for entry in calendars:\n',
    ),

    # Review round 2 (2026-12-15): the stop call reads every native return value and verifies each owner where it
    # reads it; a reply is a success only when it is complete; the reading that decided is the evidence.
    "EL the stop call ends the shell although it counted a file-operation window of its own": (
        "winvm_batch3.py", '    "if ($n -eq 0 -and $busy -eq 0) { "\n', '    "if ($n -eq 0) { "\n'),
    "EM a script that ran and failed is taken for a lost reply (no shell owner left passes for stopped)": (
        "winvm_batch3.py",
        '        out = drv.desktop_eval(_EXPLORER_STOP_IF_QUIET_PS)\n    except ScriptFailedError as exc:\n',
        '        out = drv.desktop_eval(_EXPLORER_STOP_IF_QUIET_PS)\n    except ZeroDivisionError as exc:\n',
    ),
    "EN the reading that decided is replaced by the look taken afterwards": (
        "winvm_batch3.py",
        '        return {"stopped": False, **reading, "observedAfterwards": _observe_explorer(drv)}\n',
        '        return {"stopped": False, **_observe_explorer(drv)}\n',
    ),
    "EO a success reply without NEW= passes": (
        "winvm_batch3.py",
        '        any(ln.startswith("NEW=") for ln in out.splitlines()),\n',
        '        True,\n',
    ),
    "EP a success reply without PIDS= passes": (
        "winvm_batch3.py", '        bool(shell) and bool(ids),\n', '        bool(shell),\n'),
    "EQ a success reply without LEFT= passes": (
        "winvm_batch3.py",
        '    _check(left is not None, f"explorer stop script did not report what was left of the processes it ended: {out!r}")\n',
        '    _check(True, "")\n',
    ),
    "ER the title slice starts at the class again": (
        "winvm_batch3.py", '    "$text = $f[2..($f.Count - 2)] -join \\"`t\\"; "\n', '    "$text = $f[1..($f.Count - 2)] -join \\"`t\\"; "\n'),
    "ES an owner that cannot be verified is skipped": (
        "winvm_batch3.py",
        '    "if ($null -eq $p) { throw (\'owner of a \' + $cls + \' window cannot be verified (pid \' + $wpid + \')\') }; "\n',
        '    "if ($null -eq $p) { continue }; "\n',
    ),
    "ET GetClassName's return value is not checked": (
        "winvm_batch3.py", 'if (rc <= 0)', 'if (false)'),
    "EU GetWindowThreadProcessId's return value is not checked for a window's owner": (
        "winvm_batch3.py",
        '    "if (tid == 0 || p == 0) { Exception e = Unread(h, \\"GetWindowThreadProcessId\\", Marshal.GetLastWin32Error()); if (e != null) throw e; return 0; } "\n',
        '    " "\n',
    ),
    "EV a failed enumeration is reported as a quiet desktop": (
        "winvm_batch3.py", '    "$busy = -1; $owners = @(); $why = \'\'; "\n', '    "$busy = 0; $owners = @(); $why = \'\'; "\n'),
    "EW NOSHELL with ended processes passes": (
        "winvm_batch3.py", '            not ids and not shell,\n', '            True,\n'),
    "EX the window owner is not verified to be explorer.exe": (
        "winvm_batch3.py", '    "if ($p.ProcessName -ine \'explorer\') { continue }; "\n', ''),
    "EY the desktop window's owner does not name the shell": (
        "winvm_batch3.py",
        '    "if ($p.ProcessName -ieq \'explorer\') { "\n',
        '    "if ($true) { "\n',
    ),
    "FA the owners are filtered through the explorer pids taken before the enumeration": (
        "winvm_batch3.py", '    "if ($p.ProcessName -ine \'explorer\') { continue }; "\n', '    "if ($ex -notcontains $wpid) { continue }; "\n'),
    "FB every window's owner names the shell, the folder window's too": (
        "winvm_batch3.py",
        '    return sorted({int(w["Pid"]) for w in wins if (w.get("Class") or "") in _SHELL_WINDOW_CLASSES and w.get("Pid")})\n',
        '    return sorted({int(w["Pid"]) for w in wins if w.get("Pid")})\n',
    ),
    "FC the shell owners read before the call are every process named explorer": (
        "winvm_batch3.py", '    before = activity["shellOwners"]\n', '    before = sorted({int(p.get("id") or 0) for p in _ps_list(drv, "explorer")})\n'),
    "FD GetShellWindow is not consulted": (
        "winvm_batch3.py", '    "$desktopOwner = [WvmShellWindows]::DesktopOwner(); "\n', ''),
    "FE EnumWindows' own return value is not checked": (
        "winvm_batch3.py",
        '    "if (!ok) throw new Exception(\\"EnumWindows failed, Win32 error \\" + Marshal.GetLastWin32Error()); "\n',
        '',
    ),
    "FF a window that could not be read is skipped, not failed": (
        "winvm_batch3.py", '    "if (error != null) throw new Exception(\\"window could not be read: \\" + error); "\n', ''),
    "FG GetWindowText's return value is not checked against the announced length": (
        "winvm_batch3.py",
        'if (rt < 0 || rt > n || we != 0)',
        'if (rt < 0 || we != 0)',
    ),
    "FH the shell is named by any window class, the folder window's too": (
        "winvm_batch3.py", '    f"$taskbars = @({\', \'.join(_psq(c) for c in _TASKBAR_WINDOW_CLASSES)}); "\n', '    "$taskbars = @(\'CabinetWClass\'); "\n'),
    # ---- round 3 (2026-12-15): the reading that is not a reading (G1), a lost reply read back (G2), contradictory
    # replies (G4), a REPORT of another kind (G3)
    "FI the last error is not cleared before the window title's length is read": (
        "winvm_batch3.py",
        'StringBuilder t = new StringBuilder(512); SetLastError(0); int n = GetWindowTextLength(h); int te = Marshal.GetLastWin32Error(); ',
        'StringBuilder t = new StringBuilder(512); int n = GetWindowTextLength(h); int te = Marshal.GetLastWin32Error(); ',
    ),
    "FJ a length of 0 with a last error passes for an empty title": (
        "winvm_batch3.py", 'if (n < 0 || (n == 0 && te != 0)) {', 'if (n < 0) {'),
    "FK the read-only call says ERR=0 whatever the reading did": (
        "winvm_batch3.py",
        '    "if ($busy -lt 0) { \'ERR=1\' } else { \'ERR=0\' }; \'WHY=\' + $why"\n',
        '    "\'ERR=0\'; \'WHY=\' + $why"\n',
    ),
    "FL a read-back without ERR=0 passes for a reading": (
        "winvm_batch3.py",
        '    if _line_of(out, "ERR=") != "0":\n        return None, _line_of(out, "WHY=") or f"the reply does not say the reading was taken: {out[:300]!r}"\n',
        '    if False:\n        return None, _line_of(out, "WHY=") or f"the reply does not say the reading was taken: {out[:300]!r}"\n',
    ),
    "FM a read-back without SHELL= passes for no shell owner": (
        "winvm_batch3.py",
        '    if not any(ln.startswith("SHELL=") for ln in out.splitlines()):\n',
        '    if False:\n',
    ),
    "FN the shell is read back after a lost reply by a call that reports no reading status": (
        "winvm_batch3.py",
        '        out = drv.desktop_eval(_EXPLORER_OWNER_READ_PS)\n',
        '        out = drv.desktop_eval("\'ERR=0\'; \'WHY=\'")\n',
    ),
    "FO an original instance is judged by its pid alone after a lost reply": (
        "winvm_batch3.py",
        '        survivors = sorted({f"{pid}|{ticks}" for pid, ticks in sorted(originals.items()) if seen.get(pid) == ticks} | alive)\n',
        '        survivors = sorted({f"{pid}|{ticks}" for pid, ticks in sorted(originals.items()) if pid in seen} | alive)\n',
    ),
    "FP an original instance is judged by its pid alone after a script that failed": (
        "winvm_batch3.py",
        '                None if seen is None else [f"{pid}|{ticks}" for pid, ticks in sorted(originals.items()) if seen.get(pid) == ticks]\n',
        '                None if seen is None else [f"{pid}|{ticks}" for pid, ticks in sorted(originals.items()) if pid in seen]\n',
    ),
    "FQ a read-back nobody answered is an empty reading": (
        "winvm_batch3.py",
        '        except (Exception, SystemExit) as exc2:  # noqa: BLE001 - the message below is the evidence\n            raise ScenarioFailure(\n',
        '        except (Exception, SystemExit) as exc2:  # noqa: BLE001 - the message below is the evidence\n            seen, read_error = {}, ""\n',
    ),
    "FR a success reply that names an ended process as the new shell passes": (
        "winvm_batch3.py",
        '        not set(new_instances.items()) & set(shell.items()),\n',
        '        True,\n',
    ),
    "FS the owners are not read as instances before the stop is sent (a lost reply has nothing to be judged by)": (
        "winvm_batch3.py",
        '    originals, unreadable = _shell_instances_now(drv)\n',
        '    originals, unreadable = {int(pid): 0 for pid in before}, ""\n',
    ),
    "FT a stop is sent although the owners could not be read before it": (
        "winvm_batch3.py",
        '    if originals is None:\n',
        '    if False:\n',
    ),
    "FU a success reply whose reading failed (BUSY=-1) passes": (
        "winvm_batch3.py",
        '    if int(count.group(1)) != 0 or busy is None or int(busy.group(1)) != 0:\n',
        '    if int(count.group(1)) != 0 or busy is None:\n',
    ),
    "FV the start time is left out of a process instance": (
        "winvm_batch3.py",
        '    "$inst = [string]$wpid + \'|\' + $p.StartTime.ToUniversalTime().Ticks; "\n',
        '    "$inst = [string]$wpid + \'|0\'; "\n',
    ),
    "FW the start time of a reported instance is not read": (
        "winvm_batch3.py",
        '        instances[int(found.group(1))] = int(found.group(2))\n',
        '        instances[int(found.group(1))] = 0\n',
    ),
    "FX a read-back that says ERR=1 passes for a reading of the shell": (
        "winvm_batch3.py",
        '        return None, _line_of(out, "WHY=") or f"the reply does not say the reading was taken: {out[:300]!r}"\n',
        '        return _instances_of(out, "SHELL="), _line_of(out, "WHY=")\n',
    ),
    "FY a transport failure is taken for a script that ran": (
        "winvm_scenarios.py",
        '            if exc.code == "COMMAND_FAILED":\n',
        '            if True:\n',
    ),
    "FZ a COMMAND_FAILED reply is not a script that ran": (
        "winvm_scenarios.py",
        '                raise ScriptFailedError(exc.detail, code=exc.code) from exc\n',
        '                raise\n',
    ),
    "GA the kind of a failed eval is judged by the error's text": (
        "winvm_scenarios.py",
        '            if exc.code == "COMMAND_FAILED":\n',
        '            if "Add-Type" in str(exc.detail) or "Desktop eval failed" in str(exc):\n',
    ),
    "GB a PowerShell error record in an ok reply is returned as the script's text": (
        "winvm_scenarios.py",
        '            raise ScriptFailedError(str(res["error"]))\n',
        '            pass\n',
    ),
    "GC a REPORT without a note passes for a sync report": (
        "winvm_synclog.py",
        '    return str(r.get("note") or "").startswith(SYNC_REPORT_NOTE)\n',
        '    return "sync-collection" in str(r.get("note") or "sync-collection")\n',
    ),
    "GD a rejected REPORT passes for a sync report": (
        "winvm_synclog.py",
        '        if int(r.get("status")) != 207:\n            return False\n',
        '        if False:\n            return False\n',
    ),
    "GE workspace switch silently replaces its window": (
        "winvm_batch3.py",
        'and int(windows[0]["Hwnd"]) == hwnd,\n',
        'and True,\n',
    ),
    "GF workspace switch does not wait for the requested form": (
        "winvm_batch3.py",
        'if len(toggles) == 1 and toggles[0].get("name") == after:\n',
        'if len(toggles) == 1:\n',
    ),
    "GG contradictory today and selected labels accepted": (
        "winvm_batch3.py",
        '    _check((selected.group(1) == "今天") == (selected_date == today_date), "workspace selected date and today label disagree")\n',
        '    pass\n',
    ),
    "GH neutral background accepted as today highlight": (
        "winvm_batch3.py",
        '    return round(sum(pixel[2] - pixel[0] for pixel in dominant) / len(dominant))\n',
        '    return 35\n',
    ),
    "GI sync status accepted without its unique button": (
        "winvm_scenarios.py",
        '            if len(names) == 1 and names[0].startswith("同步状态："):\n',
        '            if names and names[0].startswith("同步状态："):\n',
    ),
    "GJ in-progress sync counted as idle": (
        "winvm_scenarios.py",
        '            if last_status and "同步中" not in last_status:\n',
        '            if last_status:\n',
    ),
    "GK a normal workspace accepted as maximized": (
        "winvm_batch3.py",
        '    _check(placement["showCmd"] == (3 if expected else 1), f"workspace maximize state should be {expected}: {placement}")\n',
        '    pass\n',
    ),
}


def run(work: pathlib.Path) -> tuple[int, list[str]]:
    proc = subprocess.run(
        [sys.executable, "-B", "-m", "unittest", "discover", "-s", str(work / "tools/tests"), "-p", "test_*.py"],
        capture_output=True, text=True, cwd=str(work),
    )
    failed = [line.split(" ")[1].strip(":") for line in proc.stderr.splitlines() if line.startswith(("FAIL:", "ERROR:"))]
    return proc.returncode, failed


def main() -> int:
    scratch = ROOT / ".build" / "mutation"
    scratch.mkdir(parents=True, exist_ok=True)
    tmp = pathlib.Path(tempfile.mkdtemp(prefix="run-", dir=str(scratch)))
    try:
        shutil.copytree(SRC, tmp / "tools", ignore=shutil.ignore_patterns("__pycache__"))
        originals = {name: (SRC / name).read_text(encoding="utf-8") for name in MODULES}
        code, failed = run(tmp)
        print(f"baseline: exit={code} failed={failed}")
        if code != 0:
            print("the unmodified tree does not pass - nothing to measure")
            return 2
        survived = []
        for name, (module, old, new) in MUTATIONS.items():
            original = originals[module]
            if original.count(old) != 1:
                raise SystemExit(f"{name}: anchor found {original.count(old)} times in tools/{module} - update the anchor")
            (tmp / "tools" / module).write_text(original.replace(old, new), encoding="utf-8")
            try:
                code, failed = run(tmp)
            finally:
                (tmp / "tools" / module).write_text(original, encoding="utf-8")
            if code == 0:
                survived.append(name)
            print(f"{'SURVIVED' if code == 0 else 'killed':9s} | {name} -> {failed or 'all tests still pass'}")
    finally:
        shutil.rmtree(tmp, ignore_errors=True)
    print(f"mutation score: {len(MUTATIONS) - len(survived)}/{len(MUTATIONS)} killed")
    return 1 if survived else 0


if __name__ == "__main__":
    raise SystemExit(main())
