"""Regression tests for ``winvm_synclog`` - the test server's request log read as synchronisation rounds (stdlib
``unittest``, no VM needed).

Which server traffic the 立即同步 menu item caused decides whether the tray-menu step and the reminder step pass. The
rule is applied by one function for both steps, and every way it could be fooled is a test here:

* a round is cut by request count (one successful sync report per calendar), never by time gaps: two rounds that
  follow each other within three seconds are two, and one slow round is not split;
* a round that began before the click is never the click's - the click stamp is taken before the click is sent, on
  the same host clock the server stamps with;
* reports that complete no round, or a second round inside the attribution window, make the verdict "not
  attributable" instead of being silently dropped;
* a run is a round only if it synchronises every calendar of the server's table exactly once: three reports of
  which two are the same calendar ("A, A, B") have the right count and are still left over whole (TODO 1.3,
  2026-12-15: counted as a round, such a run passed the reminder step as the click's synchronisation) - and the
  server's calendars are the hrefs of its live table entries, not the table's keys (slugs);
* the run that failed before the rule existed (full run batch3-022840, 2026-12-09) is judged by its verbatim log.

Run: ``python3 -m unittest discover -s tools/tests -p "test_*.py"`` (also step 3 of ``scripts/check.sh``).
"""
from __future__ import annotations

import sys
import unittest
from datetime import datetime, timezone
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))  # tools/

import winvm_batch3 as b3  # noqa: E402
import winvm_synclog as synclog  # noqa: E402
from winvm_synclog import ATTRIBUTION_WINDOW_S, SYNC_FAILED_LOG, is_sync_report, rounds_evidence, round_text, sync_rounds, verdict_text, wait_sync_round  # noqa: E402

# ---- the real log of full run batch3-022840 (2026-12-09 02:51) -------------------------------------------------------------
# Verbatim request log of the CalDAV test server for that run (tools/winvm_batch3.py scenario batch3; host clock, UTC).
# The app instance of the reminder step, CalDesk pid 4260, started 02:42:44.870 on the guest clock (UTC+8 = 18:42:44.870Z)
# with the default SyncIntervalMinutes (5). Its rounds: seq 16-18 the start-up synchronisation (timer tick 3 s after
# Start()), 19-21 the timer tick 5 minutes later, 22-24 the tray-menu step's 立即同步, 25-27 the reminder step's
# 立即同步, 28-30 the next timer tick. Seq 1-15 belong to the earlier instances of the account and lock steps.
#
# CONSTRUCTED on top of the verbatim log, and labelled so because the rule under test needs it: the server stamped
# whole seconds then, so every entry gets an arrival stamp (``recvEpoch``) half a second into its stamped second, and
# the kind of each request is not kept from that run, so every entry is taken as a successful sync-collection REPORT -
# which is what the nine entries after seq 24 are (three rounds of three calendars) - with the note the server gives
# one ("sync-collection(delta)" when the app sent its sync token, "sync-collection(empty)" when it sent none).
RUN_022840_STAMPS = [
    "183151", "183152", "183152", "183156", "183156", "183156", "183601", "183601", "183601", "183640", "183641", "183641",
    "184140", "184140", "184141", "184249", "184249", "184249", "184749", "184749", "184749", "184828", "184828", "184828",
    "185128", "185128", "185128", "185249", "185249", "185249",
]
RUN_022840_REQUESTS = [
    {
        "seq": seq,
        "timestamp": f"20261208T{stamp}Z",
        "recvEpoch": datetime.strptime(f"20261208T{stamp}Z", "%Y%m%dT%H%M%SZ").replace(tzinfo=timezone.utc).timestamp() + 0.5,
        "method": "REPORT",
        "path": f"/cal/{('work', 'home', 'shared')[seq % 3]}/",
        "status": 207,
        "note": "sync-collection(delta)",
    }
    for seq, stamp in enumerate(RUN_022840_STAMPS, start=1)
]
# The reminder step's click of that run. The tool stamped the BEGINNING of its click path and kept only requests
# stamped within 10 s of it; the round the click caused reached the server later and the run died with
# "... exactly one pass started by the 立即同步 click: []". The step raised before recording anything, so the beginning of
# the click path is only bounded here: at the latest 10 s before the round. The activation of the menu item is a
# reconstruction from the same stamps (the synchronisation starts right after the activation, as in the tray-menu step
# of the passing run batch3-031316: click 19:32:54Z, first request stamped 19:32:55Z).
PATH_BEGIN_022840 = datetime(2026, 12, 8, 18, 51, 17, tzinfo=timezone.utc)
ITEM_ACTIVATED_022840 = datetime(2026, 12, 8, 18, 51, 27, tzinfo=timezone.utc)

CLICK = datetime(2026, 12, 8, 18, 51, 27, tzinfo=timezone.utc).timestamp()
PATHS = ("/cal/work/", "/cal/home/", "/cal/shared/")


def _reports(first_seq: int, offsets_s: list[float], *, click: float = CLICK) -> list[dict]:
    """Successful sync reports (constructed) that reached the server ``offsets_s`` seconds after the click."""
    return _reports_paths(first_seq, [PATHS[i % 3] for i in range(len(offsets_s))], offsets_s, click=click)


def _reports_paths(first_seq: int, paths: list[str], offsets_s: list[float], *, click: float = CLICK) -> list[dict]:
    """Successful sync-collection reports (constructed), one for each entry of ``paths``, ``offsets_s`` seconds after the click."""
    return [
        {"seq": first_seq + i, "method": "REPORT", "path": path, "status": 207, "note": "sync-collection(delta)", "recvEpoch": click + offset}
        for i, (path, offset) in enumerate(zip(paths, offsets_s))
    ]


def _seqs(rounds: list[dict]) -> list[tuple[int, int]]:
    return [(r["firstSeq"], r["lastSeq"]) for r in rounds]


# The server's calendar table of the tests, in the shape of its real snapshot (``CalDavControl.state`` →
# ``snapshot_unlocked``, tools/caldav_test_server.py): keyed by SLUG (work, home, ...), each entry carrying its
# ``href`` - the path the app reports to. The first ``calendars`` entries are live, the rest deleted.
TABLE = tuple(zip(("work", "home", "shared", "fourth", "fifth"), PATHS + ("/cal/fourth/", "/cal/fifth/")))


class _Server:
    """Just enough of CalDavControl: the calendar table (``calendars`` live calendars of ``TABLE``, the rest deleted)
    and the request log, replaced between readings."""

    def __init__(self, requests: list[dict], calendars: int = 3, table: tuple[tuple[str, str], ...] = TABLE) -> None:
        self.calendars = {slug: {"slug": slug, "href": href, "deleted": i >= calendars} for i, (slug, href) in enumerate(table)}
        self.requests = requests
        self.readings = 0

    def state(self) -> dict:
        self.readings += 1
        return {"calendars": self.calendars, "requests": self.requests}


class _NoWaiting:
    """``winvm_synclog`` sleeps and looks at the clock only to pace a live run; here every sleep is over at once and
    every clock reading is later than the last."""

    def __init__(self) -> None:
        self.now = 1000.0
        self._patches = [mock.patch.object(synclog.time, "sleep", lambda s: self.tick(s)), mock.patch.object(synclog.time, "monotonic", self.tick)]

    def tick(self, *_: object) -> float:
        self.now += 0.25
        return self.now

    def __enter__(self) -> "_NoWaiting":
        for p in self._patches:
            p.start()
        return self

    def __exit__(self, *_: object) -> None:
        for p in self._patches:
            p.stop()


class SyncRoundsTest(unittest.TestCase):
    def test_the_round_a_slow_click_caused_is_the_clicks(self) -> None:
        # The rule of batch3-022840 (stamped at the beginning of the click path, 10 s window) lost this round.
        got = sync_rounds(RUN_022840_REQUESTS, 24, 3, ITEM_ACTIVATED_022840.timestamp(), PATHS)
        self.assertTrue(got["attributable"], verdict_text(got))
        self.assertEqual(_seqs(got["attributed"]), [(25, 27)])
        self.assertEqual((got["attributed"][0]["start"], got["attributed"][0]["end"]), (datetime(2026, 12, 8, 18, 51, 28, 500000, tzinfo=timezone.utc),) * 2)
        self.assertEqual(got["attributed"][0]["paths"], sorted(PATHS))
        # The timer round that followed during the 70 s re-observation is reported, never counted.
        self.assertEqual(_seqs(got["later"]), [(28, 30)])
        self.assertEqual((got["beforeClick"], got["leftover"], got["otherRequests"]), ([], 0, 0))
        self.assertEqual(round_text(got["attributed"][0]), "18:51:28.500Z–18:51:28.500Z, 3 requests")
        self.assertEqual(
            verdict_text(got),
            "menu item activated at 18:51:27.000Z: rounds before it = []; rounds within 10s after it = "
            "[18:51:28.500Z–18:51:28.500Z, 3 requests]; later rounds = [18:52:49.500Z–18:52:49.500Z, 3 requests]; "
            "sync reports completing no round = 0; other requests = 0; left over paths = []; other reports = []",
        )
        # The tray-menu step of the same run, read at the same point of the log: its round is the one before.
        tray = sync_rounds(RUN_022840_REQUESTS, 21, 3, ITEM_ACTIVATED_022840.replace(minute=48, second=20).timestamp(), PATHS)
        self.assertTrue(tray["attributable"], verdict_text(tray))
        self.assertEqual(_seqs(tray["attributed"]), [(22, 24)])
        self.assertEqual(_seqs(tray["later"]), [(25, 27), (28, 30)])

    def test_rounds_are_cut_by_request_count_not_by_time_gaps(self) -> None:
        # Two rounds within three seconds of each other: a gap rule saw one pass and passed it off as the click's.
        twice = sync_rounds(_reports(31, [0.5, 0.7, 0.9, 1.5, 1.7, 1.9]), 30, 3, CLICK, PATHS)
        self.assertEqual(_seqs(twice["attributed"]), [(31, 33), (34, 36)])
        self.assertFalse(twice["attributable"], twice)
        # One slow round whose requests are seconds apart is still one round, not three single-request passes.
        slow = sync_rounds(_reports(31, [0.2, 6.0, 11.9]), 30, 3, CLICK, PATHS)
        self.assertTrue(slow["attributable"], verdict_text(slow))
        self.assertEqual([(r["count"], round(r["start"].timestamp() - CLICK, 3), round(r["end"].timestamp() - CLICK, 3)) for r in slow["attributed"]], [(3, 0.2, 11.9)])

    def test_a_round_that_began_before_the_click_is_never_the_clicks(self) -> None:
        # Only a timer round, it ended after the click was stamped: nothing is attributed.
        early = sync_rounds(_reports(31, [-0.4, -0.3, -0.2]), 30, 3, CLICK, PATHS)
        self.assertEqual((_seqs(early["beforeClick"]), early["attributed"], early["attributable"]), ([(31, 33)], [], False))
        # A timer round just before the click and the click's own round after it: both are seen, and the click's
        # round is not passed off as "exactly one".
        both = sync_rounds(_reports(31, [-0.4, -0.3, -0.2, 0.5, 0.6, 0.7]), 30, 3, CLICK, PATHS)
        self.assertEqual((_seqs(both["beforeClick"]), _seqs(both["attributed"]), both["attributable"]), ([(31, 33)], [(34, 36)], False))
        # A millisecond before the click is before it: there is no grace any more. The real log with the item
        # activated after its round: the round is the timer's.
        hair = sync_rounds(_reports(31, [-0.001, 0.4, 0.5]), 30, 3, CLICK, PATHS)
        self.assertEqual((hair["attributed"], hair["attributable"]), ([], False))
        late_click = sync_rounds(RUN_022840_REQUESTS, 24, 3, ITEM_ACTIVATED_022840.replace(second=40).timestamp(), PATHS)
        self.assertEqual((_seqs(late_click["beforeClick"]), _seqs(late_click["attributed"]), _seqs(late_click["later"])), ([(25, 27)], [], [(28, 30)]))
        self.assertFalse(late_click["attributable"])

    def test_both_steps_give_the_same_verdict_for_the_same_log(self) -> None:
        # A round one second after the click and a timer round twelve seconds after it - the reminder step reads the
        # log again after its 70 s re-observation and must not count that second round.
        requests = _reports(31, [1.0, 1.1, 1.2, 12.0, 12.1, 12.2])
        tray_server, reminder_server = _Server(list(requests)), _Server(list(requests))
        with _NoWaiting():
            tray = b3._sync_round_evidence(tray_server, 30, datetime.fromtimestamp(CLICK, tz=timezone.utc))
            reminder = b3._sync_round_evidence(reminder_server, 30, datetime.fromtimestamp(CLICK, tz=timezone.utc), settle_s=0.0)
        self.assertEqual((tray["attributable"], reminder["attributable"]), (True, True))
        self.assertEqual((_seqs(tray["attributed"]), _seqs(tray["later"])), ([(31, 33)], [(34, 36)]))
        self.assertEqual(_seqs(reminder["attributed"]), [(31, 33)])
        # The reminder step reads before the second round exists: one round then, and the same verdict.
        reminder_server.requests = requests[:3]
        with _NoWaiting():
            early = b3._sync_round_evidence(reminder_server, 30, datetime.fromtimestamp(CLICK, tz=timezone.utc), settle_s=0.0)
        self.assertEqual((early["attributable"], early["later"]), (True, []))
        # The evidence both steps write to the report is JSON (times as ISO-8601 UTC).
        shown = rounds_evidence(tray)
        self.assertEqual(shown["attributed"][0]["start"], "2026-12-08T18:51:28.000+00:00")
        self.assertEqual((shown["beforeClick"], shown["later"][0]["firstSeq"], shown["leftover"]), ([], 34, 0))
        self.assertEqual((shown["expectedPaths"], shown["leftoverPaths"]), (sorted(PATHS), []))
        # A round's size is the number of calendars the server holds; a deleted one does not count.
        with _NoWaiting():
            four = b3._sync_round_evidence(_Server(list(requests[:3]), calendars=4), 30, datetime.fromtimestamp(CLICK, tz=timezone.utc), settle_s=0.0)
        self.assertEqual((four["perRound"], four["attributable"], four["leftover"]), (4, False, 3))
        self.assertEqual((four["expectedPaths"], four["leftoverPaths"]), (sorted(PATHS + ("/cal/fourth/",)), sorted(PATHS)))
        self.assertEqual((four["attributed"], four["beforeClick"], four["later"]), ([], [], []))

    def test_the_expected_paths_are_the_calendars_hrefs_not_the_tables_keys(self) -> None:
        # The server's snapshot is keyed by slug (work, home, shared) and each entry's href is the path the app reports
        # to (/cal/work/, ...) - the same cut of the request's target the server logs (``urlsplit(...).path``).
        # Steps 11 and 12 read the KEYS as paths until 2026-12-15, so on the real server every full round was judged a
        # stranger's: attributable=False with three reports left over - while these tests passed, because their table
        # was keyed by path. Keyed as the real one is, a full round must still be the click's.
        table = _Server([]).state()["calendars"]
        self.assertEqual(sorted(table), ["fifth", "fourth", "home", "shared", "work"])
        self.assertEqual([table[slug]["href"] for slug in sorted(table)], ["/cal/fifth/", "/cal/fourth/", "/cal/home/", "/cal/shared/", "/cal/work/"])
        self.assertTrue(all(slug != entry["href"] for slug, entry in table.items()))
        requests = _reports(31, [1.0, 1.1, 1.2])
        with _NoWaiting():
            seen = b3._sync_round_evidence(_Server(list(requests)), 30, datetime.fromtimestamp(CLICK, tz=timezone.utc), settle_s=0.0)
        self.assertEqual((seen["attributable"], _seqs(seen["attributed"]), seen["leftover"], seen["expectedPaths"]), (True, [(31, 33)], 0, sorted(PATHS)))
        # CONSTRUCTED boundary on the real snapshot's shape: an href that carries more than a path (a query string, a
        # fragment) is cut as the server cuts a request's target.
        odd = (("work", "/cal/work/?x=1"), ("home", "/cal/home/#top"), ("shared", "/cal/shared/"))
        with _NoWaiting():
            cut = b3._sync_round_evidence(_Server(list(requests), table=odd), 30, datetime.fromtimestamp(CLICK, tz=timezone.utc), settle_s=0.0)
        self.assertEqual((cut["attributable"], cut["expectedPaths"]), (True, sorted(PATHS)))

    def test_a_run_is_a_round_only_if_it_synchronises_every_calendar_exactly_once(self) -> None:
        # Three reports of the right count are no round when they are not the server's calendars, each once: the app
        # asked work twice and home once, shared never ("A, A, B"). Counted as a round, such a run passed the reminder
        # step as the click's synchronisation (TODO 1.3, 2026-12-15). It is left over whole, so nothing is the click's.
        doubled = _reports_paths(31, [PATHS[0], PATHS[0], PATHS[1]], [0.5, 0.6, 0.7])
        got = sync_rounds(doubled, 30, 3, CLICK, PATHS)
        self.assertEqual((got["attributed"], got["beforeClick"], got["later"]), ([], [], []))
        self.assertEqual((got["leftover"], got["reports"], got["otherRequests"], got["attributable"]), (3, 3, 0, False))
        self.assertEqual((got["expectedPaths"], got["leftoverPaths"]), (sorted(PATHS), sorted([PATHS[0], PATHS[0], PATHS[1]])))
        self.assertIn("sync reports completing no round = 3; other requests = 0; left over paths = ['/cal/home/', '/cal/work/', '/cal/work/']", verdict_text(got))
        # The same run through the reading both steps use: not a round there either, and the evidence names the
        # expected calendars.
        with _NoWaiting():
            seen = b3._sync_round_evidence(_Server(list(doubled)), 30, datetime.fromtimestamp(CLICK, tz=timezone.utc), settle_s=0.0)
        self.assertEqual((seen["attributable"], seen["attributed"], seen["leftover"], seen["expectedPaths"]), (False, [], 3, sorted(PATHS)))
        with _NoWaiting():
            waited = wait_sync_round(lambda: list(doubled), 30, 3, CLICK, PATHS, timeout_s=1.0, settle_s=0.0)
        self.assertEqual((waited["attributable"], waited["attributed"], waited["leftover"]), (False, [], 3))
        # A calendar the server does not hold is not accepted in place of the missing one.
        stranger = sync_rounds(_reports_paths(31, [PATHS[0], PATHS[1], "/cal/stranger/"], [0.5, 0.6, 0.7]), 30, 3, CLICK, PATHS)
        self.assertEqual((stranger["attributable"], stranger["attributed"], stranger["leftover"]), (False, [], 3))
        # A round of four with one calendar asked twice: the count is right, the round is not.
        four_paths = PATHS + ("/cal/fourth/",)
        repeated = sync_rounds(_reports_paths(31, [PATHS[0], PATHS[1], PATHS[2], PATHS[0]], [0.5, 0.6, 0.7, 0.8]), 30, 4, CLICK, four_paths)
        self.assertEqual((repeated["attributable"], repeated["attributed"], repeated["leftover"]), (False, [], 4))
        # Four reports for three calendars (one calendar asked twice): one round and a report left over that fails
        # the verdict - the stray report is never absorbed into a second round, and no round is made from four.
        extra = sync_rounds(_reports_paths(31, [PATHS[1], PATHS[0], PATHS[2], PATHS[1]], [0.5, 0.6, 0.7, 0.8]), 30, 3, CLICK, PATHS)
        self.assertEqual((extra["attributable"], _seqs(extra["attributed"]), extra["leftover"]), (False, [(31, 33)], 1))
        self.assertEqual(extra["leftoverPaths"], [PATHS[1]])
        # A run whose paths are all the server's calendars but not all of them: left over, not a round.
        partial = sync_rounds(_reports_paths(31, [PATHS[1], PATHS[1], PATHS[0]], [0.5, 0.6, 0.7]), 30, 3, CLICK, PATHS)
        self.assertEqual((partial["attributable"], partial["attributed"], partial["leftover"]), (False, [], 3))
        # One calendar short of the round: left over whole (two of three).
        stub = sync_rounds(_reports_paths(31, [PATHS[0], PATHS[1]], [0.5, 0.6]), 30, 3, CLICK, PATHS)
        self.assertEqual((stub["attributable"], stub["attributed"], stub["leftover"]), (False, [], 2))
        # A mis-shaped run before the click is left over, not a round before the click; the click's own round after
        # it is still seen, and the leftover fails the verdict.
        mixed = sync_rounds(_reports_paths(31, [PATHS[0], PATHS[0]], [-0.4, -0.3]) + _reports_paths(33, list(PATHS), [0.5, 0.6, 0.7]), 30, 3, CLICK, PATHS)
        self.assertEqual((_seqs(mixed["attributed"]), mixed["beforeClick"], mixed["leftover"], mixed["attributable"]), ([(33, 35)], [], 2, False))
        # Every calendar exactly once, whatever the order: the click's round.
        normal = sync_rounds(_reports_paths(31, [PATHS[2], PATHS[0], PATHS[1]], [0.5, 0.6, 0.7]), 30, 3, CLICK, PATHS)
        self.assertTrue(normal["attributable"], verdict_text(normal))
        self.assertEqual((normal["attributed"][0]["paths"], normal["leftover"], normal["expectedPaths"]), (sorted(PATHS), 0, sorted(PATHS)))
        # The round's size and the expected calendars must describe the same table.
        with self.assertRaises(ValueError):
            sync_rounds([], 0, 4, CLICK, PATHS)
        with self.assertRaises(ValueError):
            sync_rounds([], 0, 3, CLICK, (PATHS[0], PATHS[0], PATHS[1]))

    def test_reports_that_complete_no_round_are_left_over_and_fail_the_verdict(self) -> None:
        # The click caused a round that never finished (two of three calendars).
        stub = sync_rounds(_reports(31, [0.5, 0.6]), 30, 3, CLICK, PATHS)
        self.assertEqual((stub["attributed"], stub["leftover"], stub["attributable"]), ([], 2, False))
        # The click's round, then a timer round caught half-way by the reading.
        half = sync_rounds(_reports(31, [0.5, 0.6, 0.7, 300.2]), 30, 3, CLICK, PATHS)
        self.assertEqual((_seqs(half["attributed"]), half["later"], half["leftover"], half["attributable"]), ([(31, 33)], [], 1, False))
        self.assertIn("sync reports completing no round = 1", verdict_text(half))

    def test_a_round_straddling_the_marker_does_not_shift_the_clicks_round(self) -> None:
        # The marker was read while an earlier round was still running: its last two reports come after the marker
        # and before the click. They stay what they are - left over - and the click's round is exactly its own three.
        straddle = sync_rounds(_reports(31, [-5.0, -4.9, 0.5, 0.6, 0.7]), 30, 3, CLICK, PATHS)
        self.assertEqual((straddle["attributed"][0]["count"], _seqs(straddle["attributed"]), straddle["leftover"]), (3, [(33, 35)], 2))
        self.assertFalse(straddle["attributable"])
        # A complete round before the marker's successor is a round before the click, not a leftover.
        whole = sync_rounds(_reports(31, [-5.0, -4.9, -4.8, 0.5, 0.6, 0.7]), 30, 3, CLICK, PATHS)
        self.assertEqual((_seqs(whole["beforeClick"]), _seqs(whole["attributed"]), whole["leftover"]), ([(31, 33)], [(34, 36)], 0))
        self.assertFalse(whole["attributable"])

    def test_only_successful_sync_reports_count_towards_a_round(self) -> None:
        # A rejected token makes the app ask the same calendar twice; the second ask is the one that is a sync report.
        noise = [
            {"seq": 31, "method": "OPTIONS", "path": "/", "status": 200, "recvEpoch": CLICK + 0.1},
            {"seq": 32, "method": "REPORT", "path": PATHS[0], "status": 403, "recvEpoch": CLICK + 0.2},
        ]
        got = sync_rounds(noise + _reports(33, [0.5, 0.6, 0.7]) + [{"seq": 36, "method": "GET", "path": "/cal/work/1.ics", "status": 200, "recvEpoch": CLICK + 0.8}], 30, 3, CLICK, PATHS)
        self.assertTrue(got["attributable"], verdict_text(got))
        self.assertEqual((got["reports"], got["otherRequests"], _seqs(got["attributed"])), (3, 3, [(33, 35)]))

    def test_only_sync_collection_reports_count_towards_a_round(self) -> None:
        # A 207 REPORT is also what a calendar-query (a refetch, a full resynchronisation) and a calendar-multiget come
        # back as, and the test server tells the kinds apart only by its note on the request (tools/caldav_test_server.py:
        # "sync-collection(empty)" / "sync-collection(delta)" / "calendar-query" / "calendar-multiget"). Read by method
        # and status alone, two sync-collections and one calendar-query for the three calendars were cut into a round
        # and passed the step as the click's synchronisation (review 2026-12-15). The server's kinds, each once:
        mixed = [{**r, "note": note} for r, note in zip(_reports(31, [0.5, 0.6, 0.7]), ["sync-collection(delta)", "calendar-query", "sync-collection(empty)"])]
        self.assertEqual([is_sync_report(r) for r in mixed], [True, False, True])
        got = sync_rounds(mixed, 30, 3, CLICK, PATHS)
        self.assertEqual((got["attributed"], got["attributable"], got["reports"], got["otherRequests"]), ([], False, 2, 1))
        self.assertEqual((got["leftover"], got["leftoverPaths"]), (2, sorted([PATHS[0], PATHS[2]])))
        self.assertEqual(got["otherReports"], [{"seq": 32, "path": PATHS[1], "method": "REPORT", "status": 207, "note": "calendar-query"}])
        self.assertIn("sync reports completing no round = 2; other requests = 1", verdict_text(got))
        self.assertIn("other reports = [seq 32 /cal/home/ REPORT 207 calendar-query]", verdict_text(got))
        self.assertEqual(rounds_evidence(got)["otherReports"], got["otherReports"])
        # The same log through the reading both steps use: nothing is the click's.
        with _NoWaiting():
            seen = b3._sync_round_evidence(_Server(list(mixed)), 30, datetime.fromtimestamp(CLICK, tz=timezone.utc), settle_s=0.0)
        self.assertEqual((seen["attributable"], seen["attributed"], seen["leftover"], seen["otherReports"]), (False, [], 2, got["otherReports"]))
        # A multiget after a complete round is other traffic: the round is the click's, the refetch is named. Its path
        # is the calendar's (a collection): the server answers REPORT on an item's path with 404, never a 207
        # (tools/caldav_test_server.py, ``_handle_report``), so that fixture was a request no server makes.
        multiget = {**_reports(34, [0.8])[0], "note": "calendar-multiget", "path": PATHS[0]}
        self.assertEqual([p for p in PATHS if p == multiget["path"]], [PATHS[0]], "a multiget goes to the collection")
        refetch = sync_rounds(_reports(31, [0.5, 0.6, 0.7]) + [multiget], 30, 3, CLICK, PATHS)
        self.assertTrue(refetch["attributable"], verdict_text(refetch))
        self.assertEqual((refetch["otherRequests"], refetch["otherReports"]), (1, [{"seq": 34, "path": PATHS[0], "method": "REPORT", "status": 207, "note": "calendar-multiget"}]))
        # An entry without a note - a log kept before the server noted the kind, or another server - is no sync report
        # either: the kind is not known. Nothing is a round, and the verdict says why the reports did not count.
        bare = [{k: v for k, v in r.items() if k != "note"} for r in _reports(31, [0.5, 0.6, 0.7])]
        got = sync_rounds(bare, 30, 3, CLICK, PATHS)
        self.assertEqual((got["attributed"], got["reports"], got["otherRequests"], got["leftover"], got["attributable"]), ([], 0, 3, 0, False))
        self.assertIn("other requests = 3; left over paths = []", verdict_text(got))
        self.assertIn("other reports = [seq 31 /cal/work/ REPORT 207 (no note), seq 32 /cal/home/ REPORT 207 (no note), seq 33 /cal/shared/ REPORT 207 (no note)]", verdict_text(got))
        self.assertFalse(is_sync_report({"method": "REPORT", "status": 207, "note": None}))
        self.assertFalse(is_sync_report({"method": "REPORT", "status": 207, "note": "calendar-query"}))
        self.assertFalse(is_sync_report({"method": "REPORT", "status": 403, "note": "sync-collection(empty)"}))
        self.assertFalse(is_sync_report({"method": "PUT", "status": 207, "note": "sync-collection(empty)"}))
        self.assertTrue(is_sync_report({"method": "REPORT", "status": "207", "note": "sync-collection(delta)"}), "the status is read as a number, as before")

    def test_a_report_of_another_kind_ends_the_sequence_of_sync_reports(self) -> None:
        # The sync reports are not glued across a REPORT of another kind. Read as "drop every other request, then cut",
        # two batches that each cost one calendar another kind of REPORT made one round of three sync reports, and that
        # round passed as the click's (Sol's counterexample, review 2026-12-15 P1-3): batch 1 is work's and home's
        # sync-collection and shared's calendar-query; batch 2 is work's and home's calendar-query and shared's
        # sync-collection. Cut where the other REPORT sits, each batch is a broken round: nothing is the click's.
        work, home, shared = PATHS

        def report(seq: int, path: str, note: str, at: float, status: int = 207) -> dict:
            return {"seq": seq, "method": "REPORT", "path": path, "status": status, "note": note, "recvEpoch": CLICK + at}

        glued = [
            report(31, work, "sync-collection(delta)", 0.50),
            report(32, home, "sync-collection(delta)", 0.55),
            report(33, shared, "calendar-query", 0.60),
            report(34, work, "calendar-query", 0.65),
            report(35, home, "calendar-query", 0.70),
            report(36, shared, "sync-collection(delta)", 0.75),
        ]
        got = sync_rounds(glued, 30, 3, CLICK, PATHS)
        self.assertEqual((got["attributable"], got["attributed"], got["leftover"], got["reports"], got["otherRequests"]), (False, [], 3, 3, 3))
        self.assertEqual(got["leftoverPaths"], sorted(PATHS))
        self.assertIn("sync reports completing no round = 3; other requests = 3", verdict_text(got))
        # The same log through the reading both steps use: nothing is the click's.
        with _NoWaiting():
            seen = b3._sync_round_evidence(_Server(list(glued)), 30, datetime.fromtimestamp(CLICK, tz=timezone.utc), settle_s=0.0)
        self.assertEqual((seen["attributable"], seen["attributed"], seen["leftover"]), (False, [], 3))
        # Every REPORT that is no sync report and no known companion ends the sequence, between two sync reports of
        # one round: a calendar-query, a 207 with no note, a kind the server does not know, a report on an item's
        # path, a server error. With the break each side is a broken round; without it the round would be whole.
        for case, other in (
            ("calendar-query", report(32, home, "calendar-query", 0.55)),
            ("no note", {**report(32, home, "", 0.55), "note": None}),
            ("unknown kind", report(32, home, "principal-search", 0.55, status=400)),
            ("item path", report(32, home + "1.ics", None, 0.55, status=404)),
            ("server error", report(32, home, "sync-collection(delta)", 0.55, status=500)),
        ):
            with self.subTest(case):
                log = _reports_paths(31, [work], [0.50]) + [other] + _reports_paths(33, [home, shared], [0.60, 0.70])
                got = sync_rounds(log, 30, 3, CLICK, PATHS)
                self.assertEqual((got["attributable"], got["attributed"], got["leftover"]), (False, [], 3), verdict_text(got))
                self.assertEqual(got["leftoverPaths"], sorted(PATHS))
        # The companions that cost no sync report of another round do not end it: OPTIONS, GET, a calendar-multiget,
        # and a rejected sync token (403) - the app asks the same calendar again right after, noted or not.
        for case, other in (
            ("OPTIONS", {"seq": 32, "method": "OPTIONS", "path": "/", "status": 200, "note": None, "recvEpoch": CLICK + 0.55}),
            ("GET", {"seq": 32, "method": "GET", "path": work + "1.ics", "status": 200, "note": None, "recvEpoch": CLICK + 0.55}),
            ("multiget", report(32, work, "calendar-multiget", 0.55)),
            ("rejected token", report(32, home, "invalid-sync-token", 0.55, status=403)),
            ("rejected token, no note", report(32, home, "", 0.55, status=403)),
        ):
            with self.subTest(case):
                log = _reports_paths(31, [work], [0.50]) + [other] + _reports_paths(33, [home, shared], [0.60, 0.70])
                got = sync_rounds(log, 30, 3, CLICK, PATHS)
                self.assertTrue(got["attributable"], verdict_text(got))
                self.assertEqual((_seqs(got["attributed"]), got["leftover"]), ([(31, 34)], 0))

    def test_a_request_without_an_arrival_stamp_is_refused(self) -> None:
        # The server's whole-second stamp cannot tell on which side of a click in the same second a request fell.
        with self.assertRaises(ValueError) as caught:
            sync_rounds([{"seq": 31, "timestamp": "20261208T185128Z", "method": "REPORT", "path": PATHS[0], "status": 207, "note": "sync-collection(delta)"}], 30, 3, CLICK, PATHS)
        self.assertIn("test server request 31 has no arrival stamp (recvEpoch)", str(caught.exception))
        with self.assertRaises(ValueError):
            sync_rounds([], 0, 0, CLICK, PATHS)

    def test_the_reading_waits_for_the_clicks_round_and_then_for_a_second_one(self) -> None:
        # The server log grows while the step reads it: nothing, nothing, then the click's round - read again after
        # the settle time so that a queued duplicate would be seen.
        reports = _reports(31, [0.5, 0.6, 0.7])
        frames = iter([[], []])
        calls = []

        def growing() -> list[dict]:
            calls.append(1)
            return next(frames, reports)

        with _NoWaiting():
            got = wait_sync_round(growing, 30, 3, CLICK, PATHS, settle_s=3.0)
        self.assertTrue(got["attributable"], verdict_text(got))
        self.assertGreaterEqual(len(calls), 4)  # two empty readings, the round, and the reading after the settle time
        # Nothing at all reaches the server: the reading gives up after its timeout, with the verdict "not attributable".
        with _NoWaiting():
            none = wait_sync_round(lambda: [], 30, 3, CLICK, PATHS, timeout_s=15.0, settle_s=3.0)
        self.assertEqual((none["attributable"], none["attributed"], none["reports"]), (False, [], 0))
        # A later round still incomplete at the reading is given one more reading before it is reported as left over.
        partial, complete = reports + _reports(34, [300.0]), reports + _reports(34, [300.0, 300.1, 300.2])
        late_frames = iter([partial, partial])
        with _NoWaiting():
            again = wait_sync_round(lambda: next(late_frames, complete), 30, 3, CLICK, PATHS)
        self.assertEqual((again["attributable"], _seqs(again["later"]), again["leftover"]), (True, [(34, 36)], 0))
        # Still incomplete at that reading too: it is left over, and the verdict says so.
        with _NoWaiting():
            stuck = wait_sync_round(lambda: partial, 30, 3, CLICK, PATHS)
        self.assertEqual((stuck["attributable"], stuck["leftover"]), (False, 1))
        self.assertEqual(ATTRIBUTION_WINDOW_S, 10.0)

    def test_every_failure_line_of_the_sync_runner_counts_as_an_error(self) -> None:
        # The lines SyncRunner and StartupLog write (src/CalDesk.App/Services/SyncRunner.cs); the step used to know
        # only the first and the last of them.
        for line in (
            "03:32:55.123  Synchronization conflict: 2 conflict(s) (Work)",
            "03:32:55.123  Synchronization failed: System.Net.Http.HttpRequestException: No connection could be made",
            "03:32:55.123  Full synchronization failed: System.InvalidOperationException: store is locked",
            "03:32:55.123  Waiting for full synchronization: System.InvalidOperationException: store is locked",
            "03:32:55.123  Synchronization error: 403 Forbidden",
        ):
            with self.subTest(line=line):
                self.assertIsNotNone(SYNC_FAILED_LOG.search(line))
        for line in (
            "03:32:55.123  Synchronization warning: 1 event skipped",
            "03:32:55.123  Synchronization completed: 3 calendars",
            "03:36:31.002  Calendar reminder sent: uid=473962eb-0000-0000-0000-000000000000 start=2026-12-08T19:36:00.0000000+00:00 at=2026-12-08T19:36:31.0020000+00:00",
            "03:32:55.123  Showing calendar reminder: CalTest Batch3 Reminder",
        ):
            with self.subTest(line=line):
                self.assertIsNone(SYNC_FAILED_LOG.search(line))


def _between(text: str, start: str, end: str) -> str:
    return text[text.index(start):text.index(end, text.index(start))]


class StepWiringTest(unittest.TestCase):
    """The two steps themselves run only on the VM. What is checked here is the script they follow: both judge the click
    by this module's reading, and the reminder step proves the delivery before it waits for the toast and counts the
    showings after its long re-observation."""

    @classmethod
    def setUpClass(cls) -> None:
        cls.source = Path(b3.__file__).read_text(encoding="utf-8")
        cls.tray = _between(cls.source, "t_click = _click_tray_sync_now(drv)", 'record("托盘右键菜单 8 项逐项验证"')
        cls.reminder = _between(cls.source, "t_click_rem = _click_tray_sync_now(drv)", 'srv.delete_event("work", reminder_uid)')

    def test_both_steps_judge_the_click_by_the_one_reading(self) -> None:
        self.assertIn("rounds = _sync_round_evidence(srv, seq0, t_click)", self.tray)
        self.assertIn('_check(rounds["attributable"], "exactly one synchronisation round must be the 立即同步 click\'s: " + verdict_text(rounds))', self.tray)
        self.assertIn("**rounds_evidence(rounds)", self.tray)
        self.assertIn("round_seen = _sync_round_evidence(srv, seq0, t_click_rem, settle_s=0.0)", self.reminder)
        # Both readings expect the same calendars - the server's live calendar table, each taken by its href (the
        # snapshot is keyed by slug) - and the reminder step's second reading reuses the first one's expected paths, so
        # steps 11 and 12 cannot judge by different tables.
        self.assertIn('live = _calendar_paths(srv.state()["calendars"])', self.source)
        self.assertIn("seq0, len(live), click_utc.timestamp(), live, settle_s=settle_s)", self.source)
        self.assertIn('paths.append(urlsplit(str(entry["href"])).path or "/")', self.source)
        self.assertNotIn('srv.state()["calendars"].items()', self.source)
        self.assertIn(
            'rounds = sync_rounds(srv.state()["requests"], seq0, round_seen["perRound"], t_click_rem.timestamp(), round_seen["expectedPaths"])',
            self.reminder,
        )
        # No rule of its own is left in the scenario: everything that cut the log by time is gone.
        for gone in ("_sync_passes", "_attribute_manual_sync", "_MANUAL_SYNC_WINDOW_S", "_passes_text", "_manual_sync_evidence"):
            self.assertNotIn(gone, self.source)

    def test_the_reminder_step_proves_the_delivery_first_and_counts_showings_last(self) -> None:
        positions = [self.reminder.index(needle) for needle in (
            "round_seen = _sync_round_evidence(srv, seq0, t_click_rem, settle_s=0.0)",
            'round_seen["attributable"],',
            "occurrences = _ToastOccurrences()",
            "while time.monotonic() < first_at + REMINDER_REOBSERVE_S:",
            "len(occurrences.events) == 1,",
            "len(sent_lines) == 1,",
            'rounds = sync_rounds(srv.state()["requests"], seq0, round_seen["perRound"], t_click_rem.timestamp(), round_seen["expectedPaths"])',
            '_check(rounds["attributable"], "the reminder sync must be exactly one round started by the 立即同步 click: "',
        )]
        self.assertEqual(positions, sorted(positions))

    def test_the_timer_reading_and_the_showing_count_are_written_to_both_reports(self) -> None:
        self.assertIn('"timerTickWindowsInRound": timer_free["ticks"]', self.tray)
        self.assertIn('"itemClickUtc": t_click.isoformat(timespec="milliseconds")', self.tray)
        self.assertIn("timerTickWindowsInRound=timer_free[\"ticks\"]", self.reminder)
        self.assertIn("toastSamples=occurrences.samples", self.reminder)
        self.assertIn("reminderSentLogLines=sent_lines", self.reminder)


if __name__ == "__main__":
    unittest.main()
