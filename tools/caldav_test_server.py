#!/usr/bin/env python3
"""Standalone, dependency-free CalDAV test server for CalDesk E2E testing.

Uses only the Python 3 standard library (ThreadingHTTPServer + xml.etree + json).
Designed to match CalDesk.CalDav (CalDavClient, MultistatusReader, RequestBodies,
and SyncEngine) 100%, and provides a /_control/* JSON API for fault injection,
state inspection, event/calendar manipulation, and fixture seeding.
"""

from __future__ import annotations

import argparse
import base64
import collections
from dataclasses import dataclass, field
from datetime import date, datetime, time, timedelta, timezone
import hmac
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import re
import secrets
import socket
import sys
import threading
import time as time_mod
from typing import Any
from urllib.parse import quote, unquote, urlsplit
from xml.etree import ElementTree as ET
from xml.sax.saxutils import escape as xml_escape

try:
    from zoneinfo import ZoneInfo
except ImportError:  # pragma: no cover
    ZoneInfo = None  # type: ignore[assignment]


DAV_NS = "DAV:"
CALDAV_NS = "urn:ietf:params:xml:ns:caldav"
CS_NS = "http://calendarserver.org/ns/"
ICAL_NS = "http://apple.com/ns/ical/"

PRINCIPAL_PATH = "/principals/caltest/"
HOME_PATH = "/calendars/caltest/"
MAX_REQUEST_LOG = 2000


def _local_name(tag: str) -> str:
    if "}" in tag:
        return tag.split("}", 1)[1]
    return tag


def _format_utc(dt: datetime) -> str:
    return dt.astimezone(timezone.utc).strftime("%Y%m%dT%H%M%SZ")


def _format_date(d: date) -> str:
    return d.strftime("%Y%m%d")


def _unfold_ics(raw: str) -> str:
    normalized = raw.replace("\r\n", "\n").replace("\r", "\n")
    return re.sub(r"\n[ \t]", "", normalized)


def _unescape_ics_text(value: str) -> str:
    return (
        value.replace("\\n", "\n")
        .replace("\\N", "\n")
        .replace("\\,", ",")
        .replace("\\;", ";")
        .replace("\\\\", "\\")
    )


def _escape_ics_text(value: str) -> str:
    return (
        value.replace("\\", "\\\\")
        .replace(";", "\\;")
        .replace(",", "\\,")
        .replace("\r\n", "\\n")
        .replace("\n", "\\n")
    )


def _parse_ics_datetime(value: str, params: dict[str, str]) -> tuple[datetime | None, bool]:
    """Parse an iCalendar DATE or DATE-TIME value into UTC datetime + all_day flag."""
    raw = value.strip()
    is_date = params.get("VALUE", "").upper() == "DATE" or (
        len(raw) == 8 and raw.isdigit()
    )
    if is_date:
        try:
            d = datetime.strptime(raw[:8], "%Y%m%d").date()
            return datetime(d.year, d.month, d.day, tzinfo=timezone.utc), True
        except ValueError:
            return None, True

    if raw.endswith("Z") and len(raw) >= 16:
        try:
            dt = datetime.strptime(raw[:15], "%Y%m%dT%H%M%S").replace(tzinfo=timezone.utc)
            return dt, False
        except ValueError:
            return None, False

    if len(raw) >= 15 and "T" in raw:
        try:
            naive = datetime.strptime(raw[:15], "%Y%m%dT%H%M%S")
            tzid = params.get("TZID")
            if tzid and ZoneInfo is not None:
                try:
                    return naive.replace(tzinfo=ZoneInfo(tzid)).astimezone(timezone.utc), False
                except Exception:
                    pass
            return naive.astimezone(timezone.utc), False
        except ValueError:
            return None, False

    return None, False


def _parse_iso_datetime(value: str) -> datetime:
    text = value.strip()
    if text.endswith("Z"):
        text = text[:-1] + "+00:00"
    dt = datetime.fromisoformat(text)
    if dt.tzinfo is None:
        return dt.replace(tzinfo=timezone.utc)
    return dt.astimezone(timezone.utc)


def parse_ics_summary(raw_ics: str) -> dict[str, Any]:
    """Extract key VEVENT fields from raw iCalendar text for state & query filtering."""
    unfolded = _unfold_ics(raw_ics)
    in_vevent = False
    alarm_depth = 0
    props: dict[str, tuple[dict[str, str], str]] = {}

    for line in unfolded.split("\n"):
        stripped = line.strip()
        if not stripped:
            continue
        upper = stripped.upper()
        if upper == "BEGIN:VEVENT":
            in_vevent = True
            alarm_depth = 0
            continue
        if upper == "END:VEVENT":
            break
        if not in_vevent:
            continue
        if upper.startswith("BEGIN:"):
            alarm_depth += 1
            continue
        if upper.startswith("END:"):
            if alarm_depth > 0:
                alarm_depth -= 1
            continue
        if alarm_depth > 0:
            continue

        if ":" not in stripped:
            continue
        left, val = stripped.split(":", 1)
        parts = left.split(";")
        name = parts[0].upper()
        params: dict[str, str] = {}
        for p in parts[1:]:
            if "=" in p:
                pk, pv = p.split("=", 1)
                params[pk.upper()] = pv.strip('"')
        if name not in props:
            props[name] = (params, val)

    uid = props.get("UID", ({}, ""))[1].strip()
    summary = _unescape_ics_text(props.get("SUMMARY", ({}, ""))[1])
    rrule = props.get("RRULE", ({}, ""))[1].strip() or None

    dtstart_dt: datetime | None = None
    dtend_dt: datetime | None = None
    all_day = False
    dtstart_str: str | None = None
    dtend_str: str | None = None

    if "DTSTART" in props:
        p_start, v_start = props["DTSTART"]
        dtstart_str = v_start.strip()
        dtstart_dt, all_day = _parse_ics_datetime(v_start, p_start)

    if "DTEND" in props:
        p_end, v_end = props["DTEND"]
        dtend_str = v_end.strip()
        dtend_dt, _ = _parse_ics_datetime(v_end, p_end)
    elif dtstart_dt is not None:
        dtend_dt = dtstart_dt + (timedelta(days=1) if all_day else timedelta(hours=1))
        dtend_str = _format_date(dtend_dt.date()) if all_day else _format_utc(dtend_dt)

    return {
        "uid": uid,
        "summary": summary,
        "dtstart": dtstart_str,
        "dtend": dtend_str,
        "dtstart_utc": dtstart_dt,
        "dtend_utc": dtend_dt,
        "rrule": rrule,
        "all_day": all_day,
    }


def build_ics_from_fields(uid: str, fields: dict[str, Any]) -> str:
    """Build a valid RFC 5545 VCALENDAR/VEVENT from structured fields."""
    summary = str(fields.get("summary") or "Untitled Event")
    all_day = bool(fields.get("all_day", False))
    rrule = fields.get("rrule")
    location = fields.get("location")
    description = fields.get("description")
    exdate = fields.get("exdate")
    valarm_minutes = fields.get("valarm_minutes")
    extra_lines: list[str] = list(fields.get("extra_lines") or [])

    now_stamp = _format_utc(datetime.now(timezone.utc))
    lines = [
        "BEGIN:VCALENDAR",
        "VERSION:2.0",
        "PRODID:-//CalDesk//TestCalDAV//EN",
        "CALSCALE:GREGORIAN",
        "BEGIN:VEVENT",
        f"UID:{uid}",
        f"DTSTAMP:{now_stamp}",
    ]

    if all_day:
        start_raw = fields.get("start_date") or fields.get("start_utc")
        if start_raw:
            s_text = str(start_raw).strip()
            if len(s_text) == 10 and "-" in s_text:
                start_date = date.fromisoformat(s_text)
            elif len(s_text) == 8 and s_text.isdigit():
                start_date = datetime.strptime(s_text, "%Y%m%d").date()
            else:
                start_date = _parse_iso_datetime(s_text).date()
        else:
            start_date = datetime.now().astimezone().date()

        end_raw = fields.get("end_date") or fields.get("end_utc")
        if end_raw:
            e_text = str(end_raw).strip()
            if len(e_text) == 10 and "-" in e_text:
                end_date = date.fromisoformat(e_text)
            elif len(e_text) == 8 and e_text.isdigit():
                end_date = datetime.strptime(e_text, "%Y%m%d").date()
            else:
                end_date = _parse_iso_datetime(e_text).date()
            if end_date <= start_date:
                end_date = start_date + timedelta(days=1)
        else:
            end_date = start_date + timedelta(days=1)

        lines.append(f"DTSTART;VALUE=DATE:{_format_date(start_date)}")
        lines.append(f"DTEND;VALUE=DATE:{_format_date(end_date)}")
    else:
        start_dt = (
            _parse_iso_datetime(str(fields["start_utc"]))
            if fields.get("start_utc")
            else datetime.now(timezone.utc)
        )
        end_dt = (
            _parse_iso_datetime(str(fields["end_utc"]))
            if fields.get("end_utc")
            else start_dt + timedelta(hours=1)
        )
        lines.append(f"DTSTART:{_format_utc(start_dt)}")
        lines.append(f"DTEND:{_format_utc(end_dt)}")

    lines.append(f"SUMMARY:{_escape_ics_text(summary)}")
    if location:
        lines.append(f"LOCATION:{_escape_ics_text(str(location))}")
    if description:
        lines.append(f"DESCRIPTION:{_escape_ics_text(str(description))}")
    if rrule:
        lines.append(f"RRULE:{str(rrule).strip()}")
    if exdate:
        if isinstance(exdate, list):
            for ex in exdate:
                lines.append(f"EXDATE:{ex}")
        else:
            lines.append(f"EXDATE:{exdate}")
    for extra in extra_lines:
        lines.append(str(extra))
    if valarm_minutes is not None:
        mins = int(valarm_minutes)
        lines.extend(
            [
                "BEGIN:VALARM",
                "ACTION:DISPLAY",
                "DESCRIPTION:Reminder",
                f"TRIGGER:-PT{mins}M",
                "END:VALARM",
            ]
        )

    lines.extend(["END:VEVENT", "END:VCALENDAR", ""])
    return "\r\n".join(lines)


def _safe_filename_from_uid(uid: str) -> str:
    if uid and all(ch.isalnum() or ch in "-_.@" for ch in uid):
        return f"{uid}.ics"
    encoded = "".join(f"{ord(ch):04x}" for ch in uid)
    return f"~{encoded}.ics"


def _canonical_item_href(slug: str, filename: str) -> str:
    # Escape '@' as '%40' etc. to match CalDavClient.CanonicalPath.
    return f"{HOME_PATH}{quote(slug, safe='-_.~')}/{quote(filename, safe='-_.~')}"


def _normalize_etag_token(etag: str) -> str:
    token = etag.strip()
    if token.startswith("W/") or token.startswith("w/"):
        token = token[2:].strip()
    if len(token) >= 2 and token.startswith('"') and token.endswith('"'):
        token = token[1:-1]
    return token


def _if_header_matches(header_val: str, current_etag: str | None) -> bool:
    """Evaluate RFC 7232 ETag list (used for If-Match and If-None-Match)."""
    parts = [p.strip() for p in header_val.split(",") if p.strip()]
    if "*" in parts:
        return current_etag is not None
    if current_etag is None:
        return False
    cur_norm = _normalize_etag_token(current_etag)
    for part in parts:
        if part == current_etag or _normalize_etag_token(part) == cur_norm:
            return True
    return False


@dataclass
class EventItem:
    uid: str
    filename: str
    href: str
    etag: str
    raw_ics: str
    parsed: dict[str, Any]


@dataclass
class CalendarCollection:
    slug: str
    displayname: str
    color: str
    read_only: bool
    deleted: bool = False
    sync_rev: int = 1
    etag_seq: int = 0
    events: dict[str, EventItem] = field(default_factory=dict)  # keyed by filename
    changelog: list[tuple[int, str, str]] = field(default_factory=list)  # (rev, filename, href)

    @property
    def href(self) -> str:
        return f"{HOME_PATH}{self.slug}/"

    def ctag(self, epoch: int) -> str:
        return f"ctag-{self.slug}-{epoch}-{self.sync_rev}"

    def sync_token(self, epoch: int) -> str:
        return f"http://caldesk.local/sync/{epoch}-{self.sync_rev}"


class CalDavState:
    """Thread-safe in-memory store for calendars, events, sync tokens, and fault injection."""

    def __init__(self, quiet: bool = False) -> None:
        self.lock = threading.RLock()
        self.quiet = quiet
        self.epoch = 0
        self.offline = False
        self.offline_status = 503
        self.calendars: dict[str, CalendarCollection] = {}
        self.bump_hooks: dict[tuple[str, str], dict[str, Any]] = {}
        self.request_seq = 0
        self.requests: collections.deque[dict[str, Any]] = collections.deque(maxlen=MAX_REQUEST_LOG)
        self.reset(seed=False)

    def reset(self, seed: bool = False, tz_offset_minutes: int | None = None) -> dict[str, Any]:
        with self.lock:
            self.epoch += 1
            self.offline = False
            self.offline_status = 503
            self.bump_hooks.clear()
            self.requests.clear()
            self.calendars = {
                "work": CalendarCollection(
                    slug="work",
                    displayname="Work",
                    color="#2563EB",
                    read_only=False,
                ),
                "personal": CalendarCollection(
                    slug="personal",
                    displayname="Personal",
                    color="#16A34A",
                    read_only=False,
                ),
                "holidays": CalendarCollection(
                    slug="holidays",
                    displayname="Holidays",
                    color="#DC2626",
                    read_only=True,
                ),
            }
            if seed:
                self._seed_batch2_fixtures(tz_offset_minutes=tz_offset_minutes)
            return self.snapshot_unlocked()

    def _seed_batch2_fixtures(self, tz_offset_minutes: int | None = None) -> None:
        now_utc = datetime.now(timezone.utc).replace(microsecond=0)
        if tz_offset_minutes is None:
            local_off_td = datetime.now().astimezone().utcoffset() or timedelta(0)
        else:
            local_off_td = timedelta(minutes=tz_offset_minutes)
        local_today = (now_utc + local_off_td).date()
        local_today_start_utc = datetime.combine(local_today, time(0, 0, 0), tzinfo=timezone.utc) - local_off_td
        utc_today = now_utc.date()

        # 1) All-day event for today ("CalTest AllDay Today")
        self._upsert_unlocked(
            slug="work",
            uid="caltest-allday-today",
            fields={
                "summary": "CalTest AllDay Today",
                "all_day": True,
                "start_date": local_today.isoformat(),
                "end_date": (local_today + timedelta(days=1)).isoformat(),
            },
        )

        # 2) Past timed event earlier today (anchored inside local_today before Ongoing Now)
        past_end = now_utc - timedelta(hours=2)
        past_start = now_utc - timedelta(hours=3)
        if past_start < local_today_start_utc + timedelta(minutes=5):
            past_start = local_today_start_utc + timedelta(minutes=5)
            past_end = max(past_start + timedelta(minutes=15), min(now_utc - timedelta(minutes=25), past_start + timedelta(minutes=45)))
        self._upsert_unlocked(
            slug="work",
            uid="caltest-past-hidden",
            fields={
                "summary": "CalTest Past Hidden",
                "all_day": False,
                "start_utc": past_start.isoformat(),
                "end_utc": past_end.isoformat(),
            },
        )

        # 3) Ongoing timed event right now (start now-20m, end now+40m)
        self._upsert_unlocked(
            slug="work",
            uid="caltest-ongoing-now",
            fields={
                "summary": "CalTest Ongoing Now",
                "all_day": False,
                "start_utc": (now_utc - timedelta(minutes=20)).isoformat(),
                "end_utc": (now_utc + timedelta(minutes=40)).isoformat(),
            },
        )

        # 4) Upcoming timed event later today/tomorrow (start now+2h, end now+3h)
        self._upsert_unlocked(
            slug="work",
            uid="caltest-upcoming",
            fields={
                "summary": "CalTest Upcoming",
                "all_day": False,
                "start_utc": (now_utc + timedelta(hours=2)).isoformat(),
                "end_utc": (now_utc + timedelta(hours=3)).isoformat(),
            },
        )

        # 5) Mobile complex recurring event: today+1 10:00-11:00 UTC
        start_complex = datetime.combine(utc_today + timedelta(days=1), time(10, 0, 0), tzinfo=timezone.utc)
        end_complex = start_complex + timedelta(hours=1)
        # Pick the first Monday or Wednesday >= start_complex + 7 days for a valid EXDATE
        ex_day = start_complex + timedelta(days=7)
        while ex_day.weekday() not in (0, 2):
            ex_day += timedelta(days=1)

        self._upsert_unlocked(
            slug="work",
            uid="caltest-mobile-complex",
            fields={
                "summary": "CalTest Mobile Complex",
                "all_day": False,
                "start_utc": start_complex.isoformat(),
                "end_utc": end_complex.isoformat(),
                "rrule": "FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE",
                "exdate": _format_utc(ex_day),
                "valarm_minutes": 15,
                "extra_lines": ["X-MOBILE-CUSTOM:preserve-me"],
            },
        )

    def _bump_event_unlocked(
        self,
        cal: CalendarCollection,
        filename: str,
        raw_ics: str,
        uid_hint: str | None = None,
    ) -> tuple[EventItem, bool]:
        existed = filename in cal.events
        cal.sync_rev += 1
        cal.etag_seq += 1
        parsed = parse_ics_summary(raw_ics)
        uid = parsed["uid"] or uid_hint or filename.removesuffix(".ics")
        href = _canonical_item_href(cal.slug, filename)
        etag = f'"{self.epoch}-{cal.sync_rev}-{cal.etag_seq}"'
        item = EventItem(
            uid=uid,
            filename=filename,
            href=href,
            etag=etag,
            raw_ics=raw_ics,
            parsed=parsed,
        )
        cal.events[filename] = item
        cal.changelog.append((cal.sync_rev, filename, href))
        return item, not existed

    def _upsert_unlocked(
        self,
        slug: str,
        uid: str | None = None,
        ics: str | None = None,
        fields: dict[str, Any] | None = None,
    ) -> EventItem:
        cal = self.calendars.get(slug)
        if cal is None or cal.deleted:
            raise KeyError(f"Calendar '{slug}' not found")

        if ics is not None:
            parsed = parse_ics_summary(ics)
            resolved_uid = uid or parsed["uid"] or f"uid-{cal.etag_seq + 1}"
            raw_ics = ics
        else:
            f = fields or {}
            resolved_uid = uid or str(f.get("uid") or f"uid-{cal.etag_seq + 1}")
            raw_ics = build_ics_from_fields(resolved_uid, f)

        filename = None
        for existing in cal.events.values():
            if existing.uid == resolved_uid:
                filename = existing.filename
                break
        if filename is None:
            filename = _safe_filename_from_uid(resolved_uid)

        item, _ = self._bump_event_unlocked(cal, filename, raw_ics, uid_hint=resolved_uid)
        return item

    def _delete_event_unlocked(self, cal: CalendarCollection, filename: str) -> EventItem:
        item = cal.events.pop(filename)
        cal.sync_rev += 1
        cal.changelog.append((cal.sync_rev, filename, item.href))
        return item

    def parse_sync_token(self, token: str) -> int | None:
        m = re.fullmatch(r"http://caldesk\.local/sync/(\d+)-(\d+)", token.strip())
        if not m:
            return None
        tok_epoch = int(m.group(1))
        tok_rev = int(m.group(2))
        if tok_epoch != self.epoch:
            return None
        return tok_rev

    def snapshot_unlocked(self) -> dict[str, Any]:
        cals_out: dict[str, Any] = {}
        events_by_cal: dict[str, list[dict[str, Any]]] = {}
        for slug, cal in self.calendars.items():
            cals_out[slug] = {
                "slug": cal.slug,
                "displayname": cal.displayname,
                "color": cal.color,
                "read_only": cal.read_only,
                "deleted": cal.deleted,
                "href": cal.href,
                "ctag": cal.ctag(self.epoch),
                "sync_token": cal.sync_token(self.epoch),
                "sync_rev": cal.sync_rev,
                "event_count": len(cal.events),
            }
            ev_list: list[dict[str, Any]] = []
            for item in cal.events.values():
                ev_list.append(
                    {
                        "uid": item.uid,
                        "href": item.href,
                        "etag": item.etag,
                        "raw_ics": item.raw_ics,
                        "summary": item.parsed["summary"],
                        "dtstart": item.parsed["dtstart"],
                        "dtend": item.parsed["dtend"],
                        "rrule": item.parsed["rrule"],
                        "all_day": item.parsed["all_day"],
                    }
                )
            events_by_cal[slug] = ev_list

        return {
            "offline": self.offline,
            "offline_status": self.offline_status,
            "epoch": self.epoch,
            "latest_req_seq": self.request_seq,
            "calendars": cals_out,
            "requests": list(self.requests),
            "events_by_cal": events_by_cal,
        }

    def log_request(
        self,
        method: str,
        path: str,
        status: int,
        depth: str | None = None,
        note: str | None = None,
    ) -> dict[str, Any]:
        with self.lock:
            self.request_seq += 1
            ts = _format_utc(datetime.now(timezone.utc))
            entry = {
                "seq": self.request_seq,
                "timestamp": ts,
                # When the request reached the server, host epoch seconds at millisecond resolution (``timestamp`` is
                # whole seconds). The sync-round attribution (tools/winvm_synclog.py) orders requests against a click
                # stamped on the same clock and needs the precision.
                "recvEpoch": time_mod.time(),
                "method": method,
                "path": path,
                "status": status,
                "depth": depth,
                "note": note,
            }
            self.requests.append(entry)
            if not self.quiet:
                depth_part = f" depth={depth}" if depth is not None else ""
                note_part = f" note={note}" if note else ""
                print(
                    f"[seq={self.request_seq}] {ts} {method} {path} {status}{depth_part}{note_part}",
                    file=sys.stderr,
                    flush=True,
                )
            return entry


class CalDavRequestHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "CalDeskTestCalDAV/1.0"

    def log_request(self, code: int | str = "-", size: int | str = "-") -> None:
        # Suppress duplicate default BaseHTTPRequestHandler lines; CalDavState.log_request emits structured lines.
        return

    def log_message(self, format: str, *args: Any) -> None:
        if getattr(self.server, "quiet", False):
            return
        super().log_message(format, *args)

    @property
    def state(self) -> CalDavState:
        return self.server.state  # type: ignore[attr-defined]

    def _read_body(self) -> bytes:
        raw_len = self.headers.get("Content-Length")
        if raw_len:
            try:
                length = max(0, int(raw_len))
                return self.rfile.read(length) if length > 0 else b""
            except ValueError:
                return b""
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            chunks: list[bytes] = []
            while True:
                size_line = self.rfile.readline()
                if not size_line:
                    break
                size_str = size_line.strip().split(b";", 1)[0]
                chunk_size = int(size_str, 16)
                if chunk_size == 0:
                    while True:
                        trailer = self.rfile.readline()
                        if not trailer or trailer in (b"\r\n", b"\n"):
                            break
                    break
                chunks.append(self.rfile.read(chunk_size))
                self.rfile.read(2)  # trailing CRLF
            return b"".join(chunks)
        return b""

    def _send_bytes(
        self,
        status: int,
        body: bytes = b"",
        content_type: str | None = None,
        extra_headers: dict[str, str] | None = None,
        send_body: bool = True,
    ) -> None:
        self.send_response(status)
        if content_type is not None:
            self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        if extra_headers:
            for k, v in extra_headers.items():
                self.send_header(k, v)
        self.end_headers()
        if send_body and body:
            self.wfile.write(body)

    def _send_json(self, status: int, payload: Any) -> None:
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self._send_bytes(status, body, "application/json; charset=utf-8")

    def _send_xml(
        self,
        status: int,
        xml_text: str,
        extra_headers: dict[str, str] | None = None,
    ) -> None:
        body = xml_text.encode("utf-8")
        self._send_bytes(status, body, "application/xml; charset=utf-8", extra_headers=extra_headers)

    def _send_dav_error(
        self,
        status: int,
        precondition_tag: str,
        extra_headers: dict[str, str] | None = None,
    ) -> None:
        headers = dict(extra_headers or {})
        headers["Precondition"] = precondition_tag
        xml_text = (
            '<?xml version="1.0" encoding="utf-8"?>'
            f'<D:error xmlns:D="{DAV_NS}" xmlns:C="{CALDAV_NS}">'
            f"<D:{precondition_tag}/>"
            "</D:error>"
        )
        self._send_xml(status, xml_text, extra_headers=headers)

    def _check_auth(self) -> bool:
        expected_user: str = self.server.username  # type: ignore[attr-defined]
        expected_pass: str = self.server.password  # type: ignore[attr-defined]
        auth = self.headers.get("Authorization", "")
        if auth.startswith("Basic "):
            token = auth[6:].strip()
            try:
                decoded = base64.b64decode(token, validate=True).decode("utf-8")
            except Exception:
                decoded = ""
            if ":" in decoded:
                user, pwd = decoded.split(":", 1)
                if hmac.compare_digest(user, expected_user) and hmac.compare_digest(pwd, expected_pass):
                    return True
        self._send_bytes(
            401,
            b"Unauthorized\n",
            "text/plain; charset=utf-8",
            extra_headers={"WWW-Authenticate": 'Basic realm="CalDAV Test Server"'},
        )
        return False

    def _check_offline(self, method: str, path: str) -> bool:
        with self.state.lock:
            is_offline = self.state.offline
            status = self.state.offline_status
        if not is_offline:
            return False
        if status == 0:
            self.state.log_request(method, path, 0, note="offline-drop")
            self.close_connection = True
            try:
                self.connection.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            try:
                self.connection.close()
            except OSError:
                pass
            return True
        self.state.log_request(method, path, status, note="offline")
        self._send_bytes(status, f"Simulated offline ({status})\n".encode("utf-8"), "text/plain; charset=utf-8")
        return True

    def _dispatch(self, method: str) -> None:
        path = urlsplit(self.path).path or "/"
        body_bytes = self._read_body()

        if path.startswith("/_control/"):
            self._handle_control(method, path, body_bytes)
            return

        if self._check_offline(method, path):
            return

        if not self._check_auth():
            self.state.log_request(method, path, 401, depth=self.headers.get("Depth"))
            return

        if method == "OPTIONS":
            self._send_bytes(
                200,
                b"",
                extra_headers={
                    "DAV": "1, 2, 3, calendar-access",
                    "Allow": "OPTIONS, GET, HEAD, PUT, DELETE, PROPFIND, REPORT",
                },
            )
            self.state.log_request(method, path, 200)
            return

        if method == "PROPFIND":
            self._handle_propfind(path, body_bytes)
        elif method == "REPORT":
            self._handle_report(path, body_bytes)
        elif method in ("GET", "HEAD"):
            self._handle_get(method, path)
        elif method == "PUT":
            self._handle_put(path, body_bytes)
        elif method == "DELETE":
            self._handle_delete(path)
        else:
            self._send_bytes(405, b"Method Not Allowed\n", "text/plain; charset=utf-8")
            self.state.log_request(method, path, 405)

    def do_OPTIONS(self) -> None:
        self._dispatch("OPTIONS")

    def do_PROPFIND(self) -> None:
        self._dispatch("PROPFIND")

    def do_REPORT(self) -> None:
        self._dispatch("REPORT")

    def do_GET(self) -> None:
        self._dispatch("GET")

    def do_HEAD(self) -> None:
        self._dispatch("HEAD")

    def do_PUT(self) -> None:
        self._dispatch("PUT")

    def do_DELETE(self) -> None:
        self._dispatch("DELETE")

    def do_POST(self) -> None:
        self._dispatch("POST")

    # ---- Control API -------------------------------------------------------

    def _check_control_access(self) -> bool:
        peer = (self.client_address[0] or "").strip()
        if peer not in ("127.0.0.1", "::1", "::ffff:127.0.0.1"):
            self._send_json(403, {"error": "Control API is loopback-only"})
            return False
        expected: str = self.server.control_token  # type: ignore[attr-defined]
        given = self.headers.get("X-Control-Token", "")
        if not expected or not hmac.compare_digest(given, expected):
            self._send_json(403, {"error": "Missing or invalid X-Control-Token"})
            return False
        return True

    def _handle_control(self, method: str, path: str, body_bytes: bytes) -> None:
        if not self._check_control_access():
            return
        data: dict[str, Any] = {}
        if body_bytes.strip():
            try:
                parsed = json.loads(body_bytes.decode("utf-8"))
                if not isinstance(parsed, dict):
                    self._send_json(400, {"error": "JSON body must be an object"})
                    return
                data = parsed
            except Exception as exc:
                self._send_json(400, {"error": f"Invalid JSON: {exc}"})
                return

        if method == "GET" and path == "/_control/state":
            with self.state.lock:
                self._send_json(200, self.state.snapshot_unlocked())
            return

        if method == "POST" and path == "/_control/offline":
            raw_offline = data.get("offline", False)
            if not isinstance(raw_offline, bool):
                self._send_json(400, {"error": "'offline' must be a boolean"})
                return
            new_status: int | None = None
            if "status" in data and data["status"] is not None:
                raw_status = data["status"]
                if isinstance(raw_status, bool) or not isinstance(raw_status, int) or (raw_status != 0 and not (400 <= raw_status <= 599)):
                    self._send_json(400, {"error": "'status' must be 0 or an HTTP 4xx/5xx integer"})
                    return
                new_status = raw_status
            with self.state.lock:
                self.state.offline = raw_offline
                if new_status is not None:
                    self.state.offline_status = new_status
                resp = {
                    "ok": True,
                    "offline": self.state.offline,
                    "status": self.state.offline_status,
                }
            self._send_json(200, resp)
            return

        if method == "POST" and path == "/_control/calendar/delete":
            slug = str(data.get("slug") or "").strip()
            with self.state.lock:
                cal = self.state.calendars.get(slug)
                if cal is None:
                    self._send_json(404, {"error": f"Calendar '{slug}' not found"})
                    return
                cal.deleted = True
            self._send_json(200, {"ok": True, "slug": slug, "deleted": True})
            return

        if method == "POST" and path == "/_control/event/upsert":
            slug = str(data.get("slug") or "").strip()
            uid = data.get("uid")
            ics = data.get("ics")
            fields = data.get("fields") if isinstance(data.get("fields"), dict) else data
            with self.state.lock:
                try:
                    item = self.state._upsert_unlocked(
                        slug=slug,
                        uid=str(uid) if uid is not None else None,
                        ics=str(ics) if ics is not None else None,
                        fields=fields,
                    )
                    cal = self.state.calendars[slug]
                    sync_token = cal.sync_token(self.state.epoch)
                except KeyError as exc:
                    self._send_json(404, {"error": str(exc)})
                    return
            self._send_json(
                200,
                {
                    "ok": True,
                    "slug": slug,
                    "uid": item.uid,
                    "href": item.href,
                    "etag": item.etag,
                    "sync_token": sync_token,
                },
            )
            return

        if method == "POST" and path == "/_control/event/delete":
            slug = str(data.get("slug") or "").strip()
            uid = str(data.get("uid") or "").strip()
            href_arg = str(data.get("href") or "").strip()
            with self.state.lock:
                cal = self.state.calendars.get(slug)
                if cal is None or cal.deleted:
                    self._send_json(404, {"error": f"Calendar '{slug}' not found"})
                    return
                target_filename = None
                for fname, item in cal.events.items():
                    if (uid and item.uid == uid) or (href_arg and item.href == href_arg):
                        target_filename = fname
                        break
                if target_filename is None:
                    self._send_json(404, {"error": "Event not found"})
                    return
                removed = self.state._delete_event_unlocked(cal, target_filename)
                sync_token = cal.sync_token(self.state.epoch)
            self._send_json(
                200,
                {
                    "ok": True,
                    "slug": slug,
                    "uid": removed.uid,
                    "href": removed.href,
                    "sync_token": sync_token,
                },
            )
            return

        if method == "POST" and path == "/_control/bump_on_put":
            slug = str(data.get("slug") or "").strip()
            uid = str(data.get("uid") or "").strip()
            fields = data.get("fields") if isinstance(data.get("fields"), dict) else data
            with self.state.lock:
                cal = self.state.calendars.get(slug)
                if cal is None or cal.deleted:
                    self._send_json(404, {"error": f"Calendar '{slug}' not found"})
                    return
                fname = _safe_filename_from_uid(uid)
                for ev in cal.events.values():
                    if ev.uid == uid:
                        fname = ev.filename
                        break
                self.state.bump_hooks[(slug, fname)] = {"uid": uid, "ics": data.get("ics"), "fields": dict(fields)}
            self._send_json(200, {"ok": True, "slug": slug, "filename": fname})
            return

        if method == "POST" and path == "/_control/reset":
            seed = bool(data.get("seed", False))
            tz_off = data.get("tz_offset_minutes")
            tz_val = int(tz_off) if isinstance(tz_off, int) and not isinstance(tz_off, bool) else None
            snapshot = self.state.reset(seed=seed, tz_offset_minutes=tz_val)
            self._send_json(200, {"ok": True, "seeded": seed, "state": snapshot})
            return

        self._send_json(404, {"error": f"Unknown control endpoint: {method} {path}"})

    # ---- WebDAV / CalDAV handlers ------------------------------------------

    def _calendar_props_xml(self, cal: CalendarCollection, epoch: int) -> str:
        if cal.read_only:
            privs = "<D:privilege><D:read/></D:privilege>"
        else:
            privs = (
                "<D:privilege><D:read/></D:privilege>"
                "<D:privilege><D:write/></D:privilege>"
                "<D:privilege><D:write-content/></D:privilege>"
            )
        return (
            "<D:response>"
            f"<D:href>{xml_escape(cal.href)}</D:href>"
            "<D:propstat>"
            "<D:prop>"
            "<D:resourcetype><D:collection/><C:calendar/></D:resourcetype>"
            '<C:supported-calendar-component-set><C:comp name="VEVENT"/></C:supported-calendar-component-set>'
            f"<D:displayname>{xml_escape(cal.displayname)}</D:displayname>"
            f"<ICAL:calendar-color>{xml_escape(cal.color)}</ICAL:calendar-color>"
            f"<CS:getctag>{xml_escape(cal.ctag(epoch))}</CS:getctag>"
            f"<D:sync-token>{xml_escape(cal.sync_token(epoch))}</D:sync-token>"
            f"<D:current-user-privilege-set>{privs}</D:current-user-privilege-set>"
            "</D:prop>"
            "<D:status>HTTP/1.1 200 OK</D:status>"
            "</D:propstat>"
            "</D:response>"
        )

    def _multistatus_wrap(self, inner_xml: str) -> str:
        return (
            '<?xml version="1.0" encoding="utf-8"?>'
            f'<D:multistatus xmlns:D="{DAV_NS}" xmlns:C="{CALDAV_NS}" '
            f'xmlns:CS="{CS_NS}" xmlns:ICAL="{ICAL_NS}">'
            f"{inner_xml}"
            "</D:multistatus>"
        )

    def _parse_calendar_item_path(self, path: str) -> tuple[str, str | None] | None:
        """Match /calendars/caltest/<slug>/ or /calendars/caltest/<slug>/<item>.ics."""
        if not path.startswith(HOME_PATH):
            return None
        rest = path[len(HOME_PATH):]
        if not rest:
            return None
        if "/" not in rest:
            return unquote(rest), None
        slug_part, item_part = rest.split("/", 1)
        slug = unquote(slug_part)
        if not item_part:
            return slug, None
        if "/" in item_part:
            return None
        return slug, unquote(item_part)

    def _handle_propfind(self, path: str, _body_bytes: bytes) -> None:
        depth = (self.headers.get("Depth") or "0").strip()

        if path in ("/.well-known/caldav", "/.well-known/caldav/", "/"):
            inner = (
                "<D:response>"
                f"<D:href>{xml_escape(path)}</D:href>"
                "<D:propstat>"
                "<D:prop>"
                f"<D:current-user-principal><D:href>{PRINCIPAL_PATH}</D:href></D:current-user-principal>"
                "<D:resourcetype><D:collection/></D:resourcetype>"
                "</D:prop>"
                "<D:status>HTTP/1.1 200 OK</D:status>"
                "</D:propstat>"
                "</D:response>"
            )
            self._send_xml(207, self._multistatus_wrap(inner))
            self.state.log_request("PROPFIND", path, 207, depth=depth)
            return

        if path.rstrip("/") == PRINCIPAL_PATH.rstrip("/"):
            inner = (
                "<D:response>"
                f"<D:href>{PRINCIPAL_PATH}</D:href>"
                "<D:propstat>"
                "<D:prop>"
                f"<C:calendar-home-set><D:href>{HOME_PATH}</D:href></C:calendar-home-set>"
                f"<D:current-user-principal><D:href>{PRINCIPAL_PATH}</D:href></D:current-user-principal>"
                "</D:prop>"
                "<D:status>HTTP/1.1 200 OK</D:status>"
                "</D:propstat>"
                "</D:response>"
            )
            self._send_xml(207, self._multistatus_wrap(inner))
            self.state.log_request("PROPFIND", path, 207, depth=depth)
            return

        if path.rstrip("/") == HOME_PATH.rstrip("/"):
            with self.state.lock:
                epoch = self.state.epoch
                parts = [
                    "<D:response>"
                    f"<D:href>{HOME_PATH}</D:href>"
                    "<D:propstat>"
                    "<D:prop>"
                    "<D:resourcetype><D:collection/></D:resourcetype>"
                    "<D:displayname>Calendars</D:displayname>"
                    "</D:prop>"
                    "<D:status>HTTP/1.1 200 OK</D:status>"
                    "</D:propstat>"
                    "</D:response>"
                ]
                if depth != "0":
                    for cal in self.state.calendars.values():
                        if not cal.deleted:
                            parts.append(self._calendar_props_xml(cal, epoch))
            self._send_xml(207, self._multistatus_wrap("".join(parts)))
            self.state.log_request("PROPFIND", path, 207, depth=depth)
            return

        parsed = self._parse_calendar_item_path(path)
        if parsed is not None:
            slug, item_name = parsed
            with self.state.lock:
                cal = self.state.calendars.get(slug)
                if cal is None or cal.deleted:
                    self._send_bytes(404, b"Calendar Not Found\n", "text/plain; charset=utf-8")
                    self.state.log_request("PROPFIND", path, 404, depth=depth)
                    return

                if item_name is None:
                    parts = [self._calendar_props_xml(cal, self.state.epoch)]
                    if depth != "0":
                        for item in cal.events.values():
                            parts.append(
                                "<D:response>"
                                f"<D:href>{xml_escape(item.href)}</D:href>"
                                "<D:propstat>"
                                "<D:prop>"
                                "<D:resourcetype/>"
                                f"<D:getetag>{xml_escape(item.etag)}</D:getetag>"
                                "<D:getcontenttype>text/calendar; charset=utf-8</D:getcontenttype>"
                                "</D:prop>"
                                "<D:status>HTTP/1.1 200 OK</D:status>"
                                "</D:propstat>"
                                "</D:response>"
                            )
                    self._send_xml(207, self._multistatus_wrap("".join(parts)))
                    self.state.log_request("PROPFIND", path, 207, depth=depth)
                    return

                item = cal.events.get(item_name)
                if item is None:
                    self._send_bytes(404, b"Not Found\n", "text/plain; charset=utf-8")
                    self.state.log_request("PROPFIND", path, 404, depth=depth)
                    return

                inner = (
                    "<D:response>"
                    f"<D:href>{xml_escape(item.href)}</D:href>"
                    "<D:propstat>"
                    "<D:prop>"
                    "<D:resourcetype/>"
                    f"<D:getetag>{xml_escape(item.etag)}</D:getetag>"
                    "</D:prop>"
                    "<D:status>HTTP/1.1 200 OK</D:status>"
                    "</D:propstat>"
                    "</D:response>"
                )
            self._send_xml(207, self._multistatus_wrap(inner))
            self.state.log_request("PROPFIND", path, 207, depth=depth)
            return

        self._send_bytes(404, b"Not Found\n", "text/plain; charset=utf-8")
        self.state.log_request("PROPFIND", path, 404, depth=depth)

    def _handle_report(self, path: str, body_bytes: bytes) -> None:
        depth = (self.headers.get("Depth") or "1").strip()
        parsed = self._parse_calendar_item_path(path)
        if parsed is None or parsed[1] is not None:
            self._send_bytes(404, b"Not Found\n", "text/plain; charset=utf-8")
            self.state.log_request("REPORT", path, 404, depth=depth)
            return

        slug = parsed[0]
        try:
            root = ET.fromstring(body_bytes.decode("utf-8"))
        except Exception:
            self._send_bytes(400, b"Invalid XML\n", "text/plain; charset=utf-8")
            self.state.log_request("REPORT", path, 400, depth=depth)
            return

        report_type = _local_name(root.tag)

        with self.state.lock:
            cal = self.state.calendars.get(slug)
            if cal is None or cal.deleted:
                self._send_bytes(404, b"Calendar Not Found\n", "text/plain; charset=utf-8")
                self.state.log_request("REPORT", path, 404, depth=depth, note=report_type)
                return

            if report_type == "sync-collection":
                self._report_sync_collection_unlocked(cal, root, path, depth)
                return
            if report_type == "calendar-query":
                self._report_calendar_query_unlocked(cal, root, path, depth)
                return
            if report_type == "calendar-multiget":
                self._report_calendar_multiget_unlocked(cal, root, path, depth)
                return

        self._send_bytes(400, f"Unsupported REPORT: {report_type}\n".encode("utf-8"), "text/plain; charset=utf-8")
        self.state.log_request("REPORT", path, 400, depth=depth, note=report_type)

    def _item_propstat_xml(self, item: EventItem) -> str:
        return (
            "<D:response>"
            f"<D:href>{xml_escape(item.href)}</D:href>"
            "<D:propstat>"
            "<D:prop>"
            f"<D:getetag>{xml_escape(item.etag)}</D:getetag>"
            f"<C:calendar-data>{xml_escape(item.raw_ics)}</C:calendar-data>"
            "</D:prop>"
            "<D:status>HTTP/1.1 200 OK</D:status>"
            "</D:propstat>"
            "</D:response>"
        )

    def _report_sync_collection_unlocked(
        self,
        cal: CalendarCollection,
        root: ET.Element,
        path: str,
        depth: str,
    ) -> None:
        token_el = next((el for el in root if _local_name(el.tag) == "sync-token"), None)
        client_token = (token_el.text or "").strip() if token_el is not None else ""

        responses: list[str] = []
        if not client_token:
            for item in cal.events.values():
                responses.append(self._item_propstat_xml(item))
        else:
            client_rev = self.state.parse_sync_token(client_token)
            if client_rev is None or client_rev > cal.sync_rev:
                self._send_dav_error(403, "valid-sync-token")
                self.state.log_request("REPORT", path, 403, depth=depth, note="invalid-sync-token")
                return

            touched: dict[str, str] = {}
            for rev, fname, href in cal.changelog:
                if rev > client_rev:
                    touched[fname] = href

            for fname, href in touched.items():
                item = cal.events.get(fname)
                if item is not None:
                    responses.append(self._item_propstat_xml(item))
                else:
                    responses.append(
                        "<D:response>"
                        f"<D:href>{xml_escape(href)}</D:href>"
                        "<D:status>HTTP/1.1 404 Not Found</D:status>"
                        "</D:response>"
                    )

        new_token = cal.sync_token(self.state.epoch)
        inner = "".join(responses) + f"<D:sync-token>{xml_escape(new_token)}</D:sync-token>"
        self._send_xml(207, self._multistatus_wrap(inner))
        kind_note = "sync-collection(empty)" if not client_token else "sync-collection(delta)"
        self.state.log_request("REPORT", path, 207, depth=depth, note=kind_note)

    def _report_calendar_query_unlocked(
        self,
        cal: CalendarCollection,
        root: ET.Element,
        path: str,
        depth: str,
    ) -> None:
        tr_start: datetime | None = None
        tr_end: datetime | None = None
        for el in root.iter():
            if _local_name(el.tag) == "time-range":
                s_attr = el.attrib.get("start")
                e_attr = el.attrib.get("end")
                if s_attr:
                    tr_start, _ = _parse_ics_datetime(s_attr, {})
                if e_attr:
                    tr_end, _ = _parse_ics_datetime(e_attr, {})
                break

        responses: list[str] = []
        for item in cal.events.values():
            if tr_start is not None or tr_end is not None:
                ev_start = item.parsed["dtstart_utc"]
                ev_end = item.parsed["dtend_utc"]
                has_rrule = bool(item.parsed["rrule"])
                if has_rrule:
                    if tr_end is not None and ev_start is not None and ev_start >= tr_end:
                        continue
                else:
                    if tr_end is not None and ev_start is not None and ev_start >= tr_end:
                        continue
                    if tr_start is not None and ev_end is not None and ev_end <= tr_start:
                        continue
            responses.append(self._item_propstat_xml(item))

        self._send_xml(207, self._multistatus_wrap("".join(responses)))
        self.state.log_request("REPORT", path, 207, depth=depth, note="calendar-query")

    def _report_calendar_multiget_unlocked(
        self,
        cal: CalendarCollection,
        root: ET.Element,
        path: str,
        depth: str,
    ) -> None:
        requested_hrefs = [
            (el.text or "").strip()
            for el in root.iter()
            if _local_name(el.tag) == "href" and (el.text or "").strip()
        ]
        responses: list[str] = []
        for raw_href in requested_hrefs:
            req_path = urlsplit(raw_href).path
            parsed_item = self._parse_calendar_item_path(req_path)
            if parsed_item and parsed_item[0] == cal.slug and parsed_item[1] in cal.events:
                responses.append(self._item_propstat_xml(cal.events[parsed_item[1]]))
            else:
                responses.append(
                    "<D:response>"
                    f"<D:href>{xml_escape(raw_href)}</D:href>"
                    "<D:status>HTTP/1.1 404 Not Found</D:status>"
                    "</D:response>"
                )
        self._send_xml(207, self._multistatus_wrap("".join(responses)))
        self.state.log_request("REPORT", path, 207, depth=depth, note="calendar-multiget")

    def _handle_get(self, method: str, path: str) -> None:
        parsed = self._parse_calendar_item_path(path)
        if parsed is None or parsed[1] is None:
            self._send_bytes(404, b"Not Found\n", "text/plain; charset=utf-8")
            self.state.log_request(method, path, 404)
            return

        slug, item_name = parsed
        with self.state.lock:
            cal = self.state.calendars.get(slug)
            if cal is None or cal.deleted or item_name not in cal.events:
                self._send_bytes(404, b"Not Found\n", "text/plain; charset=utf-8")
                self.state.log_request(method, path, 404)
                return
            item = cal.events[item_name]
            payload = item.raw_ics.encode("utf-8")
            etag = item.etag

        self._send_bytes(
            200,
            payload,
            "text/calendar; charset=utf-8",
            extra_headers={"ETag": etag},
            send_body=(method == "GET"),
        )
        self.state.log_request(method, path, 200)

    def _handle_put(self, path: str, body_bytes: bytes) -> None:
        parsed = self._parse_calendar_item_path(path)
        if parsed is None or parsed[1] is None:
            self._send_bytes(404, b"Not Found\n", "text/plain; charset=utf-8")
            self.state.log_request("PUT", path, 404)
            return

        slug, item_name = parsed
        if_none_match = self.headers.get("If-None-Match")
        if_match = self.headers.get("If-Match")

        try:
            raw_ics = body_bytes.decode("utf-8")
        except UnicodeDecodeError:
            self._send_bytes(400, b"Invalid UTF-8 iCalendar\n", "text/plain; charset=utf-8")
            self.state.log_request("PUT", path, 400)
            return

        with self.state.lock:
            cal = self.state.calendars.get(slug)
            if cal is None or cal.deleted:
                self._send_bytes(404, b"Calendar Not Found\n", "text/plain; charset=utf-8")
                self.state.log_request("PUT", path, 404)
                return

            if cal.read_only:
                self._send_dav_error(403, "need-privileges")
                self.state.log_request("PUT", path, 403, note="read-only")
                return

            # One-shot concurrent-edit simulator: if armed for (slug, item_name), bump remote
            # ETag BEFORE validating If-Match so PUT sees a genuine stale-ETag 412.
            hook = self.state.bump_hooks.pop((slug, item_name), None)
            if hook is not None:
                self.state._upsert_unlocked(
                    slug=slug,
                    uid=hook.get("uid") or None,
                    ics=hook.get("ics"),
                    fields=hook.get("fields"),
                )

            existing = cal.events.get(item_name)
            current_etag = existing.etag if existing is not None else None

            if if_none_match is not None and _if_header_matches(if_none_match, current_etag):
                self._send_bytes(412, b"Precondition Failed\n", "text/plain; charset=utf-8")
                self.state.log_request("PUT", path, 412, note="if-none-match")
                return

            if if_match is not None and not _if_header_matches(if_match, current_etag):
                self._send_bytes(412, b"Precondition Failed\n", "text/plain; charset=utf-8")
                self.state.log_request("PUT", path, 412, note="if-match")
                return

            item, created = self.state._bump_event_unlocked(cal, item_name, raw_ics)
            new_etag = item.etag

        status = 201 if created else 204
        self._send_bytes(status, b"", extra_headers={"ETag": new_etag}, send_body=False)
        self.state.log_request("PUT", path, status)

    def _handle_delete(self, path: str) -> None:
        parsed = self._parse_calendar_item_path(path)
        if parsed is None or parsed[1] is None:
            self._send_bytes(404, b"Not Found\n", "text/plain; charset=utf-8")
            self.state.log_request("DELETE", path, 404)
            return

        slug, item_name = parsed
        if_match = self.headers.get("If-Match")

        with self.state.lock:
            cal = self.state.calendars.get(slug)
            if cal is None or cal.deleted:
                self._send_bytes(404, b"Calendar Not Found\n", "text/plain; charset=utf-8")
                self.state.log_request("DELETE", path, 404)
                return

            if cal.read_only:
                self._send_dav_error(403, "need-privileges")
                self.state.log_request("DELETE", path, 403, note="read-only")
                return

            # One-shot concurrent-edit simulator: if armed for (slug, item_name), bump remote
            # ETag BEFORE validating If-Match so PUT sees a genuine stale-ETag 412.
            hook = self.state.bump_hooks.pop((slug, item_name), None)
            if hook is not None:
                self.state._upsert_unlocked(
                    slug=slug,
                    uid=hook.get("uid") or None,
                    ics=hook.get("ics"),
                    fields=hook.get("fields"),
                )

            existing = cal.events.get(item_name)
            if existing is None:
                self._send_bytes(404, b"Not Found\n", "text/plain; charset=utf-8")
                self.state.log_request("DELETE", path, 404)
                return

            if if_match is not None and not _if_header_matches(if_match, existing.etag):
                self._send_bytes(412, b"Precondition Failed\n", "text/plain; charset=utf-8")
                self.state.log_request("DELETE", path, 412, note="if-match")
                return

            self.state._delete_event_unlocked(cal, item_name)

        self._send_bytes(204, b"", send_body=False)
        self.state.log_request("DELETE", path, 204)


class CalDavTestServer(ThreadingHTTPServer):
    allow_reuse_address = True
    daemon_threads = True

    def __init__(
        self,
        server_address: tuple[str, int],
        username: str = "caltest",
        password: str = "calpass",
        quiet: bool = False,
        control_token: str | None = None,
    ) -> None:
        self.username = username
        self.password = password
        self.quiet = quiet
        self.control_token = control_token or secrets.token_hex(24)
        self.state = CalDavState(quiet=quiet)
        super().__init__(server_address, CalDavRequestHandler)


# ---- Self-test suite -------------------------------------------------------

def _http_req(
    port: int,
    method: str,
    path: str,
    body: bytes | str | None = None,
    headers: dict[str, str] | None = None,
    auth: tuple[str, str] | None = ("caltest", "calpass"),
) -> tuple[int, dict[str, str], bytes]:
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=5)
    try:
        hdrs = dict(headers or {})
        if auth is not None and "Authorization" not in hdrs:
            token = base64.b64encode(f"{auth[0]}:{auth[1]}".encode("utf-8")).decode("ascii")
            hdrs["Authorization"] = f"Basic {token}"
        payload = body.encode("utf-8") if isinstance(body, str) else body
        conn.request(method, path, body=payload, headers=hdrs)
        resp = conn.getresponse()
        data = resp.read()
        resp_headers = {k.lower(): v for k, v in resp.getheaders()}
        return resp.status, resp_headers, data
    finally:
        conn.close()


def _parse_multistatus(xml_bytes: bytes) -> tuple[list[dict[str, Any]], str | None]:
    root = ET.fromstring(xml_bytes.decode("utf-8"))
    responses: list[dict[str, Any]] = []
    sync_token = None
    for child in root:
        lname = _local_name(child.tag)
        if lname == "sync-token":
            sync_token = (child.text or "").strip()
        elif lname == "response":
            href = ""
            status = None
            props: dict[str, str] = {}
            for rchild in child:
                rlname = _local_name(rchild.tag)
                if rlname == "href":
                    href = (rchild.text or "").strip()
                elif rlname == "status":
                    status = (rchild.text or "").strip()
                elif rlname == "propstat":
                    pstatus = ""
                    pprop = None
                    for pc in rchild:
                        if _local_name(pc.tag) == "status":
                            pstatus = (pc.text or "").strip()
                        elif _local_name(pc.tag) == "prop":
                            pprop = pc
                    if "200" in pstatus and pprop is not None:
                        for prop in pprop:
                            pname = _local_name(prop.tag)
                            if pname == "resourcetype":
                                props[pname] = " ".join(_local_name(x.tag) for x in prop)
                            elif pname == "current-user-privilege-set":
                                privs = []
                                for priv in prop:
                                    if _local_name(priv.tag) == "privilege":
                                        privs.extend(_local_name(x.tag) for x in priv)
                                props[pname] = " ".join(privs)
                            elif pname == "supported-calendar-component-set":
                                props[pname] = " ".join(
                                    x.attrib.get("name", "") for x in prop if _local_name(x.tag) == "comp"
                                )
                            else:
                                props[pname] = "".join(prop.itertext()).strip()
            responses.append({"href": href, "status": status, "props": props})
    return responses, sync_token


def run_self_test() -> int:
    server = CalDavTestServer(("127.0.0.1", 0), quiet=True)
    port = server.server_address[1]
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()

    try:
        # 1. Auth check
        st, _, _ = _http_req(port, "PROPFIND", "/.well-known/caldav", auth=None, headers={"Depth": "0"})
        assert st == 401, f"Expected 401 without auth, got {st}"
        st, _, _ = _http_req(port, "PROPFIND", "/.well-known/caldav", auth=("caltest", "wrong"), headers={"Depth": "0"})
        assert st == 401, f"Expected 401 with bad password, got {st}"
        print("[PASS] Basic auth 401 checks")

        # 2. Discovery
        for disc_path in ("/.well-known/caldav", "/"):
            st, _, body = _http_req(
                port,
                "PROPFIND",
                disc_path,
                body='<?xml version="1.0" encoding="utf-8"?><d:propfind xmlns:d="DAV:"><d:prop><d:current-user-principal/></d:prop></d:propfind>',
                headers={"Depth": "0", "Content-Type": "application/xml"},
            )
            assert st == 207, f"Expected 207 on {disc_path}, got {st}"
            resps, _ = _parse_multistatus(body)
            assert resps[0]["props"]["current-user-principal"] == "/principals/caltest/"

        st, _, body = _http_req(
            port,
            "PROPFIND",
            "/principals/caltest/",
            body='<?xml version="1.0" encoding="utf-8"?><d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><d:prop><c:calendar-home-set/></d:prop></d:propfind>',
            headers={"Depth": "0", "Content-Type": "application/xml"},
        )
        assert st == 207
        resps, _ = _parse_multistatus(body)
        assert resps[0]["props"]["calendar-home-set"] == "/calendars/caltest/"

        st, _, body = _http_req(port, "PROPFIND", "/calendars/caltest/", headers={"Depth": "1"})
        assert st == 207
        resps, _ = _parse_multistatus(body)
        cals = {r["href"]: r["props"] for r in resps if "calendar" in r["props"].get("resourcetype", "")}
        assert set(cals.keys()) == {
            "/calendars/caltest/work/",
            "/calendars/caltest/personal/",
            "/calendars/caltest/holidays/",
        }
        assert cals["/calendars/caltest/work/"]["calendar-color"] == "#2563EB"
        assert cals["/calendars/caltest/work/"]["displayname"] == "Work"
        assert "write" in cals["/calendars/caltest/work/"]["current-user-privilege-set"]
        assert cals["/calendars/caltest/holidays/"]["current-user-privilege-set"] == "read"
        assert cals["/calendars/caltest/work/"]["supported-calendar-component-set"] == "VEVENT"

        st, _, body = _http_req(port, "PROPFIND", "/calendars/caltest/work/", headers={"Depth": "0"})
        assert st == 207
        resps, _ = _parse_multistatus(body)
        assert len(resps) == 1 and resps[0]["props"]["displayname"] == "Work"
        print("[PASS] Discovery endpoints & calendar properties")

        # 3. sync-collection incremental add / modify / delete + calendar-query + multiget
        sync_body = lambda tok: (
            '<?xml version="1.0" encoding="utf-8"?>'
            '<d:sync-collection xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">'
            f"<d:sync-token>{tok}</d:sync-token><d:sync-level>1</d:sync-level>"
            "<d:prop><d:getetag/><c:calendar-data/></d:prop></d:sync-collection>"
        )
        st, _, body = _http_req(port, "REPORT", "/calendars/caltest/work/", body=sync_body(""), headers={"Depth": "1"})
        assert st == 207
        resps, tok0 = _parse_multistatus(body)
        assert resps == [] and tok0 is not None

        ics_v1 = build_ics_from_fields("ev1@caldesk", {"summary": "First Event"})
        st, hdrs, _ = _http_req(
            port,
            "PUT",
            "/calendars/caltest/work/ev1%40caldesk.ics",
            body=ics_v1,
            headers={"Content-Type": "text/calendar; charset=utf-8", "If-None-Match": "*"},
        )
        assert st == 201, f"Expected 201 Created, got {st}"
        etag1 = hdrs["etag"]

        st, hdrs, raw_get = _http_req(port, "GET", "/calendars/caltest/work/ev1%40caldesk.ics")
        assert st == 200 and hdrs["etag"] == etag1 and "First Event" in raw_get.decode("utf-8")

        st, _, body = _http_req(port, "REPORT", "/calendars/caltest/work/", body=sync_body(tok0), headers={"Depth": "1"})
        assert st == 207
        resps, tok1 = _parse_multistatus(body)
        assert len(resps) == 1
        assert resps[0]["href"] == "/calendars/caltest/work/ev1%40caldesk.ics"
        assert resps[0]["props"]["getetag"] == etag1
        assert "First Event" in resps[0]["props"]["calendar-data"]
        assert tok1 != tok0

        # Modify + 412 conflict check
        ics_v2 = build_ics_from_fields("ev1@caldesk", {"summary": "Updated Event"})
        st, _, _ = _http_req(
            port,
            "PUT",
            "/calendars/caltest/work/ev1%40caldesk.ics",
            body=ics_v2,
            headers={"If-None-Match": "*"},
        )
        assert st == 412, f"Expected 412 on If-None-Match: *, got {st}"

        st, _, _ = _http_req(
            port,
            "PUT",
            "/calendars/caltest/work/ev1%40caldesk.ics",
            body=ics_v2,
            headers={"If-Match": '"wrong-etag"'},
        )
        assert st == 412, f"Expected 412 on wrong If-Match, got {st}"

        st, hdrs, _ = _http_req(
            port,
            "PUT",
            "/calendars/caltest/work/ev1%40caldesk.ics",
            body=ics_v2,
            headers={"If-Match": etag1},
        )
        assert st == 204, f"Expected 204 on update, got {st}"
        etag2 = hdrs["etag"]
        assert etag2 != etag1

        # calendar-query & calendar-multiget
        q_body = (
            '<?xml version="1.0" encoding="utf-8"?>'
            '<c:calendar-query xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">'
            "<d:prop><d:getetag/><c:calendar-data/></d:prop>"
            '<c:filter><c:comp-filter name="VCALENDAR"><c:comp-filter name="VEVENT"/></c:comp-filter></c:filter>'
            "</c:calendar-query>"
        )
        st, _, body = _http_req(port, "REPORT", "/calendars/caltest/work/", body=q_body, headers={"Depth": "1"})
        assert st == 207
        resps, _ = _parse_multistatus(body)
        assert len(resps) == 1 and "Updated Event" in resps[0]["props"]["calendar-data"]

        mg_body = (
            '<?xml version="1.0" encoding="utf-8"?>'
            '<c:calendar-multiget xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">'
            "<d:prop><d:getetag/><c:calendar-data/></d:prop>"
            "<d:href>/calendars/caltest/work/ev1%40caldesk.ics</d:href>"
            "<d:href>/calendars/caltest/work/missing.ics</d:href>"
            "</c:calendar-multiget>"
        )
        st, _, body = _http_req(port, "REPORT", "/calendars/caltest/work/", body=mg_body, headers={"Depth": "1"})
        assert st == 207
        resps, _ = _parse_multistatus(body)
        assert len(resps) == 2 and resps[0]["props"]["getetag"] == etag2 and "404" in (resps[1]["status"] or "")

        # Delete + tombstone
        st, _, _ = _http_req(
            port,
            "DELETE",
            "/calendars/caltest/work/ev1%40caldesk.ics",
            headers={"If-Match": etag1},
        )
        assert st == 412, f"Expected 412 on stale DELETE If-Match, got {st}"

        st, _, _ = _http_req(
            port,
            "DELETE",
            "/calendars/caltest/work/ev1%40caldesk.ics",
            headers={"If-Match": etag2},
        )
        assert st == 204

        st, _, body = _http_req(port, "REPORT", "/calendars/caltest/work/", body=sync_body(tok1), headers={"Depth": "1"})
        assert st == 207
        resps, tok2 = _parse_multistatus(body)
        assert len(resps) == 1
        assert resps[0]["href"] == "/calendars/caltest/work/ev1%40caldesk.ics"
        assert "404" in (resps[0]["status"] or "")
        assert tok2 != tok1
        print("[PASS] sync-collection incremental add/modify/delete, query, multiget & 412 conflicts")

        # 4. RO 403
        st, _, _ = _http_req(port, "PUT", "/calendars/caltest/holidays/x.ics", body=ics_v1)
        assert st == 403, f"Expected 403 on RO PUT, got {st}"
        st, _, _ = _http_req(port, "DELETE", "/calendars/caltest/holidays/x.ics")
        assert st == 403, f"Expected 403 on RO DELETE, got {st}"
        print("[PASS] Read-only calendar 403 enforcement")

        ctrl_hdr = {"X-Control-Token": server.control_token}

        # 5. Control security + Missing & deleted calendar 404
        st, _, _ = _http_req(port, "GET", "/_control/state", auth=None)
        assert st == 403, f"Expected 403 on /_control/state without token, got {st}"
        st, _, _ = _http_req(port, "GET", "/_control/state", headers={"X-Control-Token": "wrong-token"}, auth=None)
        assert st == 403, f"Expected 403 on /_control/state with wrong token, got {st}"
        # Non-loopback peer carrying valid token must also get 403
        non_loop = CalDavRequestHandler.__new__(CalDavRequestHandler)
        non_loop.server = server
        non_loop.client_address = ("203.0.113.10", 54321)
        non_loop.headers = {"X-Control-Token": server.control_token}
        captured: list[int] = []
        non_loop._send_json = lambda code, _obj: captured.append(code)  # type: ignore[method-assign]
        assert non_loop._check_control_access() is False and captured == [403], f"Expected 403 for non-loopback peer, got {captured}"

        st, _, _ = _http_req(port, "POST", "/_control/offline", body=json.dumps({"offline": True, "status": 999}), headers=ctrl_hdr, auth=None)
        assert st == 400, f"Expected 400 on invalid offline status, got {st}"
        assert not server.state.offline, "Invalid /_control/offline mutated offline flag!"

        st, _, _ = _http_req(port, "PROPFIND", "/calendars/caltest/nope/", headers={"Depth": "0"})
        assert st == 404
        st, _, _ = _http_req(port, "POST", "/_control/calendar/delete", body=json.dumps({"slug": "personal"}), headers=ctrl_hdr, auth=None)
        assert st == 200
        st, _, _ = _http_req(port, "PROPFIND", "/calendars/caltest/personal/", headers={"Depth": "0"})
        assert st == 404
        st, _, _ = _http_req(port, "REPORT", "/calendars/caltest/personal/", body=sync_body(""), headers={"Depth": "1"})
        assert st == 404
        print("[PASS] Control auth/validation & missing/deleted calendar 404 checks")

        # 6. Offline toggle
        st, _, _ = _http_req(
            port,
            "POST",
            "/_control/offline",
            body=json.dumps({"offline": True, "status": 503}),
            headers=ctrl_hdr,
            auth=None,
        )
        assert st == 200
        st, _, _ = _http_req(port, "PROPFIND", "/calendars/caltest/work/", headers={"Depth": "0"})
        assert st == 503

        st, _, _ = _http_req(
            port,
            "POST",
            "/_control/offline",
            body=json.dumps({"offline": True, "status": 0}),
            headers=ctrl_hdr,
            auth=None,
        )
        assert st == 200
        dropped = False
        try:
            _http_req(port, "PROPFIND", "/calendars/caltest/work/", headers={"Depth": "0"})
        except (http.client.RemoteDisconnected, ConnectionResetError, BrokenPipeError, EOFError):
            dropped = True
        assert dropped, "Expected connection drop when offline status == 0"

        st, _, _ = _http_req(
            port,
            "POST",
            "/_control/offline",
            body=json.dumps({"offline": False}),
            headers=ctrl_hdr,
            auth=None,
        )
        assert st == 200
        st, _, _ = _http_req(port, "PROPFIND", "/calendars/caltest/work/", headers={"Depth": "0"})
        assert st == 207
        print("[PASS] Offline simulation (503 + connection drop + recovery)")

        # 7. Control event upsert/delete + bump_on_put 412 + reset seed
        st, _, _ = _http_req(
            port,
            "POST",
            "/_control/event/upsert",
            body=json.dumps({"slug": "work", "uid": "ctrl-1", "summary": "Control Upsert"}),
            headers=ctrl_hdr,
            auth=None,
        )
        assert st == 200
        st, hdrs, _ = _http_req(port, "GET", "/calendars/caltest/work/ctrl-1.ics")
        assert st == 200
        ctrl1_etag = hdrs["etag"]
        st, _, _ = _http_req(
            port,
            "POST",
            "/_control/bump_on_put",
            body=json.dumps({"slug": "work", "uid": "ctrl-1", "summary": "Concurrent Remote"}),
            headers=ctrl_hdr,
            auth=None,
        )
        assert st == 200
        st, _, _ = _http_req(
            port,
            "PUT",
            "/calendars/caltest/work/ctrl-1.ics",
            body=build_ics_from_fields("ctrl-1", {"summary": "Local Update"}),
            headers={"If-Match": ctrl1_etag},
        )
        assert st == 412, f"Expected 412 after bump_on_put hook, got {st}"
        st, _, _ = _http_req(
            port,
            "POST",
            "/_control/event/delete",
            body=json.dumps({"slug": "work", "uid": "ctrl-1"}),
            headers=ctrl_hdr,
            auth=None,
        )
        assert st == 200

        st, _, _ = _http_req(
            port,
            "POST",
            "/_control/reset",
            body=json.dumps({"seed": True}),
            headers=ctrl_hdr,
            auth=None,
        )
        assert st == 200

        # Old pre-reset sync token must fail with 403 valid-sync-token
        st, hdrs, _ = _http_req(port, "REPORT", "/calendars/caltest/work/", body=sync_body(tok2), headers={"Depth": "1"})
        assert st == 403 and hdrs.get("precondition") == "valid-sync-token"

        st, _, state_bytes = _http_req(port, "GET", "/_control/state", headers=ctrl_hdr, auth=None)
        assert st == 200
        state = json.loads(state_bytes.decode("utf-8"))
        assert set(state["calendars"].keys()) == {"work", "personal", "holidays"}
        assert not state["calendars"]["personal"]["deleted"]
        work_events = state["events_by_cal"]["work"]
        summaries = {e["summary"] for e in work_events}
        assert summaries == {
            "CalTest AllDay Today",
            "CalTest Past Hidden",
            "CalTest Ongoing Now",
            "CalTest Upcoming",
            "CalTest Mobile Complex",
        }, f"Unexpected seeded summaries: {summaries}"
        complex_ev = next(e for e in work_events if e["summary"] == "CalTest Mobile Complex")
        assert complex_ev["rrule"] == "FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE"
        assert "BEGIN:VALARM" in complex_ev["raw_ics"]
        assert "EXDATE:" in complex_ev["raw_ics"]
        assert "X-MOBILE-CUSTOM:preserve-me" in complex_ev["raw_ics"]
        print("[PASS] Control upsert/delete, reset --seed fixtures & invalid token 403")
        return 0
    finally:
        server.shutdown()
        server.server_close()


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="CalDesk disposable CalDAV test server")
    parser.add_argument("--host", default="0.0.0.0", help="Listen host (default: 0.0.0.0)")
    parser.add_argument("--port", type=int, default=18440, help="Listen port (default: 18440)")
    parser.add_argument("--user", default="caltest", help="Basic auth username (default: caltest)")
    parser.add_argument("--password", default="calpass", help="Basic auth password (default: calpass)")
    parser.add_argument("--seed", action="store_true", help="Seed Batch 2 fixtures on startup")
    parser.add_argument("--control-token-file", help="Path to read loopback X-Control-Token secret from")
    parser.add_argument("--quiet", action="store_true", help="Suppress HTTP access logs")
    parser.add_argument("--self-test", action="store_true", help="Run built-in self-test suite and exit")
    args = parser.parse_args(argv)

    if args.self_test:
        return run_self_test()

    control_token = None
    if args.control_token_file:
        with open(args.control_token_file, "r", encoding="utf-8") as fh:
            control_token = fh.read().strip()

    server = CalDavTestServer(
        (args.host, args.port),
        username=args.user,
        password=args.password,
        quiet=args.quiet,
        control_token=control_token,
    )
    if args.seed:
        server.state.reset(seed=True)

    print(
        f"CalDAV test server listening on http://{args.host}:{server.server_address[1]}/ "
        f"(user={args.user}, seeded={args.seed})",
        flush=True,
    )
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
