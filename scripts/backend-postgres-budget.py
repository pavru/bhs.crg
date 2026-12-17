#!/usr/bin/env python3
"""Reconcile server samples and connection receipts from a profiled Backend CI job."""

import argparse
import bisect
import json
from collections import Counter, defaultdict
from datetime import datetime, timedelta
from pathlib import Path

LOG_RESOLUTION = timedelta(milliseconds=1)


def parse_time(value: str) -> datetime:
    return datetime.fromisoformat(value.replace(" UTC", "+00:00"))


def summarize(samples, receipts, settings, complete, directory=None):
    if not samples:
        return {"complete": False, "reason": "no server samples"}
    starts = [parse_time(sample["server_time"]) for sample in samples]
    scan_ends = [parse_time(sample["process_scan_finished_at"]) for sample in samples]
    if starts != sorted(starts) or scan_ends != sorted(scan_ends) or any(
        end < start for start, end in zip(starts, scan_ends)
    ):
        return {"complete": False, "reason": "server clock changed during observation"}
    visible = [set(sample["visible_pids"]) for sample in samples]
    first, last = starts[0], scan_ends[-1]
    events = []
    matching = defaultdict(list)

    for pid, opened_at in receipts:
        index = bisect.bisect_right(starts, opened_at + LOG_RESOLUTION)
        while index < len(visible) and pid in visible[index]:
            index += 1
        closed_by = scan_ends[index] if index < len(visible) else last
        if opened_at > last or closed_by < first:
            continue
        events.extend(((max(opened_at, first), 1), (closed_by, -1)))
        matching[pid].append((opened_at, closed_by))

    occupied = peak = 0
    peak_time = first
    # При совпадении временных меток сначала учитывать открытие.
    for timestamp, change in sorted(events, key=lambda event: (event[0], -event[1])):
        occupied += change
        if occupied > peak:
            peak, peak_time = occupied, timestamp

    uncovered = set()
    observed_peak = {}
    breakdown = {}
    peak_sessions = []
    roles = set()
    for at, sample in zip(starts, samples):
        sessions = [session for session in sample["sessions"] if session["backend_type"] == "client backend"]
        for session in sessions:
            roles.add(session["usename"])
            if not any(start <= at <= end for start, end in matching[session["pid"]]):
                uncovered.add(session["pid"])
        if len(sessions) > observed_peak.get("count", -1):
            observed_peak = {"count": len(sessions), "at": sample["server_time"]}
            peak_sessions = sessions
            counts = Counter((s["application_name"], s["datname"], s["state"], s["claim"]) for s in sessions)
            breakdown = [
                {"application_name": app, "database": db, "state": state, "claim": claim, "slots": count}
                for (app, db, state, claim), count in counts.most_common()
            ]

    limits = {}
    for role in settings["login_roles"]:
        # У сессии starting роль ещё может отсутствовать. В таком случае
        # показать запас для каждой потенциально применимой роли.
        if None not in roles and role["name"] not in roles:
            continue
        limit = settings["max_connections"]
        if not role["superuser"]:
            limit -= settings["superuser_reserved_connections"]
            if not role["use_reserved"]:
                limit -= settings["reserved_connections"]
        limits[role["name"]] = limit
    complete = (complete and not uncovered and (roles - {None}) <= limits.keys()
                and bool(limits) and peak >= observed_peak["count"])
    upper_bound = min(peak, settings["max_connections"])
    traces = list(load_traces(directory, observed_peak["at"], {s["pid"] for s in peak_sessions})) if directory else []
    return {
        "complete": complete,
        "sample_peak": observed_peak,
        "sample_peak_sessions": breakdown,
        "sample_peak_owners": describe_owners(peak_sessions, observed_peak["at"], traces),
        "upper_bound": upper_bound if complete else None,
        "candidate_upper_bound": peak,
        "upper_bound_at": peak_time.isoformat(),
        "unmatched_backend_pids": sorted(uncovered),
        "role_limits": limits,
        "minimum_headroom_by_role": {role: max(0, limit - upper_bound) for role, limit in limits.items()}
        if complete else {},
    }


def describe_owners(sessions, at, traces):
    at = parse_time(at)
    owners = []
    for session in sessions:
        started = parse_time(session["backend_start"])
        owner = {"backend_pid": session["pid"], "application_name": session["application_name"]}
        for trace in traces:
            database = session["datname"]
            matching_events = [event for event in trace if started <= event["at"] <= at
                               and isinstance(event["data"], dict)
                               and event["data"].get("ConnectorId") == session["pid"]
                               and event["data"].get("Database") == database]
            starts = [event for event in trace if event["action"] == "trace-start" and
                      event["data"]["ApplicationName"] == session["application_name"]]
            if not matching_events and not starts:
                continue
            active_classes = set()
            hosts = {}
            for event in trace:
                if event["at"] > at:
                    break
                data = event["data"]
                match event["action"]:
                    case "class-start": active_classes.add(data)
                    case "class-end": active_classes.discard(data)
                    case "host-ready" if data["database"] == database: hosts[data["instance"]] = data["type"]
                    case "host-stopped": hosts.pop(data["instance"], None)
            configurations = {event["data"]["connectionConfiguration"] for event in matching_events
                              if "connectionConfiguration" in event["data"]}
            owner.setdefault("candidates", []).append({
                "process_id": trace[0]["process_id"],
                "active_classes": sorted(active_classes),
                "hosts_for_database": sorted(hosts.values()),
                "connection_configurations": sorted(configurations),
            })
        owners.append(owner)
    return owners


def load_traces(directory, at, backend_pids):
    at = parse_time(at)
    lifecycle = {"trace-start", "class-start", "class-end", "host-ready", "host-stopped"}
    for path in directory.glob("stream-*/connections-*.jsonl"):
        trace = []
        process_id = int(path.stem.removeprefix("connections-"))
        with path.open(encoding="utf-8") as lines:
            for line in lines:
                try:
                    event = json.loads(line)
                except json.JSONDecodeError:
                    # Отмена процесса может оставить последнюю запись незавершённой.
                    break
                event_time = parse_time(event["utc"])
                if event_time > at:
                    break
                data = event["data"]
                if event["action"] in lifecycle or isinstance(data, dict) and data.get("ConnectorId") in backend_pids:
                    trace.append(event | {"at": event_time, "process_id": process_id})
        if trace:
            yield trace


def main(directory: Path) -> None:
    settings = json.loads((directory / "postgres-settings.json").read_text(encoding="utf-8"))
    samples = [json.loads(line) for line in (directory / "postgres-activity.jsonl").read_text(encoding="utf-8").splitlines()]
    complete = all((directory / marker).exists() for marker in
                   ("postgres-events-complete", "postgres-observer-complete"))
    complete = complete and "receipt" in settings["log_connections"].split(",")
    receipts = []
    for line in (directory / "postgres-events.txt").read_text(encoding="utf-8").splitlines():
        timestamp, pid, _session, _code, event = line.split("|")
        if event == "received":
            receipts.append((int(pid), parse_time(timestamp)))
    print(json.dumps(summarize(samples, receipts, settings, complete, directory),
                     ensure_ascii=False, indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    main(parser.parse_args().directory)
