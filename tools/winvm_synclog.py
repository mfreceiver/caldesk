"""The test server's request log, read as synchronisation rounds.

Every step that must say which server traffic the 立即同步 menu item caused (the tray-menu step, and the reminder
step whose synchronisation is also started from that menu) asks this module, so the two cannot judge the same facts
by different rules.

What a round is. The app's SyncRunner synchronises every configured calendar once per round, and one calendar costs
exactly one successful CalDAV sync-collection REPORT (status 207) on the server - told from the app's REPORTs of
other kinds by the server's note on the request (``sync-collection...``), never by status alone (``is_sync_report``).
The successful sync reports are
therefore cut, in sequence-number order, into runs of ``per_round`` - per stretch: a REPORT that is no sync report
and no companion of a synchronisation ends the sequence, and the reports before it and after it are cut separately
(``ends_sync_sequence``). Time plays no part in the cutting - a slow
round is not split and two rounds that follow each other at once are not merged - and only decides which round a
click caused: the click's round is the one that began at or after the click and within ``ATTRIBUTION_WINDOW_S`` of
it. The click stamp is taken before the click is sent, on the host clock, and the test server runs on the host on
that same clock, so a round that began before the stamp can never be the click's - not even by a millisecond.
"""
from __future__ import annotations

import re
import time
from datetime import datetime, timezone
from typing import Any, Callable

# A synchronisation caused by a menu click must begin within this many seconds of the click.
ATTRIBUTION_WINDOW_S = 10.0

# What the app's log may not contain after a synchronisation that was expected to succeed.
SYNC_FAILED_LOG = re.compile(r"Synchronization (?:error|conflict|failed)|Full synchronization failed|Waiting for full synchronization")


def request_epoch(r: dict) -> float:
    """When the test server received request ``r``: host epoch seconds at millisecond resolution.

    Entries without an arrival stamp are refused: the server's other stamp has whole-second resolution and cannot
    tell on which side of a click in the same second a request fell."""
    try:
        return float(r["recvEpoch"])
    except (KeyError, TypeError, ValueError):
        raise ValueError(f"test server request {r.get('seq')} has no arrival stamp (recvEpoch): {r!r}") from None


def request_utc(r: dict) -> datetime:
    """When the test server received request ``r`` (aware UTC)."""
    return datetime.fromtimestamp(request_epoch(r), tz=timezone.utc)


# How the test server's note on a sync-collection REPORT begins (tools/caldav_test_server.py): "sync-collection(empty)"
# when the app sent no sync token, "sync-collection(delta)" when it sent one.
SYNC_REPORT_NOTE = "sync-collection"


def is_sync_report(r: dict) -> bool:
    """A successful CalDAV sync-collection REPORT: what one calendar costs in a synchronisation round.

    Method and status alone do not tell it: a calendar-query (a refetch, a full resynchronisation) and a
    calendar-multiget come back 207 as well. The kind is known only from the server's note on the request, so an
    entry without a note is no sync report - the verdict names it (``otherReports``) instead of guessing, and a
    REPORT that is no sync report and no companion ends the sequence of sync reports (:func:`ends_sync_sequence`)."""
    if str(r.get("method")) != "REPORT":
        return False
    try:
        if int(r.get("status")) != 207:
            return False
    except (TypeError, ValueError):
        return False
    return str(r.get("note") or "").startswith(SYNC_REPORT_NOTE)


# How the test server's note on a calendar-multiget REPORT begins.
MULTIGET_NOTE = "calendar-multiget"


def ends_sync_sequence(r: dict) -> bool:
    """A REPORT that is no sync report and no companion of a synchronisation: it ends the sequence of sync reports,
    and no round is cut across it (``sync_rounds``).

    The app's companions cost no sync report and do not end it: whatever is no REPORT at all (OPTIONS, PUT, GET,
    the principal and calendar collection queries), a REPORT the server rejected with 403 (an invalid sync token:
    the app asks the same calendar again at once, without the token) and a calendar-multiget. Anything else that is
    a REPORT is work of another kind between two sync reports - a calendar-query (a refetch, a full
    resynchronisation), a 207 REPORT without the server's note, a kind the server does not know, an error - and the
    sync reports before and after it are two sequences. Read as "drop it and glue" before (2026-12-15, review
    P1-3): two batches that each cost one calendar a refetch made one round of three sync reports."""
    if str(r.get("method")) != "REPORT" or is_sync_report(r):
        return False
    try:
        if int(r.get("status")) == 403:
            return False
    except (TypeError, ValueError):
        pass
    return not str(r.get("note") or "").startswith(MULTIGET_NOTE)


def other_report(r: dict) -> dict:
    """A request after the marker that is no sync report, for the verdict and the evidence: what it was, and the
    server's note on it (``None`` when the log keeps none)."""
    return {"seq": int(r["seq"]), "path": str(r.get("path")), "method": str(r.get("method")), "status": r.get("status"), "note": r.get("note")}


def other_report_text(r: dict) -> str:
    return f"seq {r['seq']} {r['path']} {r['method']} {r['status']} {r['note'] if r.get('note') is not None else '(no note)'}"


def sync_rounds(requests: list[dict], seq0: int, per_round: int, click_epoch: float, expected_paths) -> dict:
    """Cut the server's sync reports after ``seq0`` into rounds and tell which of them the click caused.

    The first report that reached the server at or after ``click_epoch`` anchors the cutting, so requests that
    straddle ``seq0`` cannot shift the click's round; reports before the anchor are cut backwards from it.

    A REPORT that is no sync report and no companion of a synchronisation (:func:`ends_sync_sequence`) ends the
    sequence: the reports before it and the reports after it are cut separately and no round is made of both. The
    anchor's cutting applies within its own stretch; the stretches before it are cut backwards from their end and
    the stretches after it forwards from their start.

    A cut-out run is a round only if it is one synchronisation of the whole calendar table: its path multiset
    equals ``expected_paths`` (the paths of the test server's calendars) - every path exactly once. Three reports
    of which two are the same calendar ("A, A, B") have the right count and are still no round; such a run is
    left over whole (every report of it counts), so a round is never made out of the reports of two attempts.

    Each round carries ``start`` / ``end`` (aware UTC), ``count``, ``firstSeq`` / ``lastSeq`` and the distinct
    ``paths`` (one per calendar). The rounds are sorted into ``beforeClick`` (began before the click: a timer round,
    whatever the menu did), ``attributed`` (began within ``ATTRIBUTION_WINDOW_S`` at or after the click) and
    ``later`` (began after that window: a timer tick during a long observation is legitimate). ``leftover`` counts
    sync reports that complete no round, ``otherRequests`` the requests after ``seq0`` that are no successful sync
    report (a rejected token, a refetch).

    ``attributable`` is True exactly when one round is the click's and nothing else is unexplained: no round began
    before the click and no report is left over.

    ``otherReports`` lists the requests after ``seq0`` that are no sync report, with the server's note on each: a
    rejected token, a refetch - or a 207 REPORT of another kind (:func:`is_sync_report`)."""
    expected = sorted({str(path) for path in expected_paths})
    if per_round < 1:
        raise ValueError(f"per_round must be at least 1, got {per_round}")
    if len(expected) != per_round:
        raise ValueError(f"per_round {per_round} does not match the {len(expected)} expected calendar path(s)")
    after = sorted((r for r in requests if int(r["seq"]) > seq0), key=lambda r: int(r["seq"]))
    reports = [r for r in after if is_sync_report(r)]
    limit = click_epoch + ATTRIBUTION_WINDOW_S
    anchor = next((i for i, r in enumerate(reports) if request_epoch(r) >= click_epoch), len(reports))
    # The sync reports form one stretch per sequence: a REPORT that ends the sequence starts a new one, and no run
    # is made of reports from two stretches. The companions (OPTIONS, GET, a rejected token, a multiget) stay
    # within the stretch - they cost no report and end nothing.
    stretches: list[list[dict]] = [[]]
    for r in after:
        if is_sync_report(r):
            stretches[-1].append(r)
        elif ends_sync_sequence(r):
            stretches.append([])
    anchor_report = reports[anchor] if anchor < len(reports) else None
    anchor_at = next((i for i, stretch in enumerate(stretches) if any(r is anchor_report for r in stretch)), None)
    runs: list[list[dict]] = []
    for i, stretch in enumerate(stretches):
        if not stretch:
            continue
        if anchor_at is None or i < anchor_at:
            # A stretch entirely before the anchor (or no report at or after the click): cut backwards from its end.
            head = len(stretch) % per_round
            if head:
                runs.append(stretch[:head])  # the rest of a round that began before this stretch
            start = head
        elif i == anchor_at:
            leading = next(j for j, r in enumerate(stretch) if r is anchor_report) % per_round
            if leading:
                runs.append(stretch[:leading])  # the tail of a round that began before the click's round
            start = leading
        else:
            start = 0  # a stretch after the anchor's: cut forwards from its start
        runs.extend(stretch[j:j + per_round] for j in range(start, len(stretch), per_round))
    before: list[dict] = []
    attributed: list[dict] = []
    later: list[dict] = []
    leftover = 0
    leftover_paths: list[str] = []
    for run in runs:
        if len(run) != per_round or sorted(str(r.get("path")) for r in run) != expected:
            leftover += len(run)
            leftover_paths.extend(str(r.get("path")) for r in run)
            continue
        start, end = request_epoch(run[0]), request_epoch(run[-1])
        rnd = {
            "start": datetime.fromtimestamp(start, tz=timezone.utc),
            "end": datetime.fromtimestamp(end, tz=timezone.utc),
            "count": len(run),
            "firstSeq": int(run[0]["seq"]),
            "lastSeq": int(run[-1]["seq"]),
            "paths": sorted({str(r.get("path")) for r in run}),
        }
        if start < click_epoch:
            before.append(rnd)
        elif start <= limit:
            attributed.append(rnd)
        else:
            later.append(rnd)
    return {
        "perRound": per_round,
        "clickEpoch": click_epoch,
        "reports": len(reports),
        "otherRequests": len(after) - len(reports),
        "otherReports": [other_report(r) for r in sorted(after, key=lambda r: int(r["seq"])) if not is_sync_report(r)],
        "beforeClick": before,
        "attributed": attributed,
        "later": later,
        "leftover": leftover,
        "expectedPaths": expected,
        "leftoverPaths": sorted(leftover_paths),
        "attributable": len(attributed) == 1 and not before and leftover == 0,
    }


def round_text(rnd: dict) -> str:
    """One round for a message: start, end and request count on the UTC clock, to the millisecond."""
    return f"{rnd['start']:%H:%M:%S}.{rnd['start'].microsecond // 1000:03d}Z–{rnd['end']:%H:%M:%S}.{rnd['end'].microsecond // 1000:03d}Z, {rnd['count']} requests"


def rounds_text(rounds: list[dict]) -> str:
    return "[" + ", ".join(round_text(r) for r in rounds) + "]"


def verdict_text(result: dict) -> str:
    """The whole verdict in one line, for the failure message of either step."""
    click = datetime.fromtimestamp(result["clickEpoch"], tz=timezone.utc)
    others = result.get("otherReports") or []
    unnoted = [r for r in others if r["method"] == "REPORT" and str(r["status"]) == "207" and r.get("note") is None]
    return (
        f"menu item activated at {click:%H:%M:%S}.{click.microsecond // 1000:03d}Z: "
        f"rounds before it = {rounds_text(result['beforeClick'])}; "
        f"rounds within {ATTRIBUTION_WINDOW_S:.0f}s after it = {rounds_text(result['attributed'])}; "
        f"later rounds = {rounds_text(result['later'])}; "
        f"sync reports completing no round = {result['leftover']}; other requests = {result['otherRequests']}; "
        f"left over paths = {result['leftoverPaths']}; "
        f"other reports = [{', '.join(other_report_text(r) for r in others)}]"
        + (" (a 207 REPORT without the server's note is not counted as a sync report: the log keeps no kind)"
           if unnoted else "")
    )


def wait_sync_round(
    get_requests: Callable[[], list[dict]], seq0: int, per_round: int, click_epoch: float, expected_paths, *, timeout_s: float = 15.0, settle_s: float = 3.0
) -> dict:
    """``sync_rounds`` over a request log that is read live, once the click's round has had time to finish.

    Waits until one complete round has begun at or after the click (or ``timeout_s``), then lets ``settle_s`` pass
    so that a second round - a timer tick or a queued duplicate - would show up. A round that is still incomplete
    at the first reading is given one more chance to complete before it is reported as left over. ``expected_paths``
    is passed through to :func:`sync_rounds`."""
    deadline = time.monotonic() + timeout_s
    while True:
        result = sync_rounds(get_requests(), seq0, per_round, click_epoch, expected_paths)
        if result["attributed"] or result["later"] or time.monotonic() >= deadline:
            break
        time.sleep(0.3)
    time.sleep(settle_s)
    result = sync_rounds(get_requests(), seq0, per_round, click_epoch, expected_paths)
    if result["leftover"] and not result["attributable"]:
        time.sleep(2.0)
        result = sync_rounds(get_requests(), seq0, per_round, click_epoch, expected_paths)
    return result


def rounds_evidence(result: dict) -> dict[str, Any]:
    """``sync_rounds`` output as the report's JSON evidence (times as ISO-8601 UTC to the millisecond)."""

    def shown(rnd: dict) -> dict[str, Any]:
        return {**rnd, "start": rnd["start"].isoformat(timespec="milliseconds"), "end": rnd["end"].isoformat(timespec="milliseconds")}

    return {
        "perRound": result["perRound"],
        "attributable": result["attributable"],
        "beforeClick": [shown(r) for r in result["beforeClick"]],
        "attributed": [shown(r) for r in result["attributed"]],
        "later": [shown(r) for r in result["later"]],
        "leftover": result["leftover"],
        "expectedPaths": result["expectedPaths"],
        "leftoverPaths": result["leftoverPaths"],
        "otherRequests": result["otherRequests"],
        "otherReports": result.get("otherReports") or [],
    }
