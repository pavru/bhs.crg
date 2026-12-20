#!/usr/bin/env python3
"""Sample a disposable Backend CI PostgreSQL through one persistent connection."""

import argparse
import asyncio
import json
import signal
import time
from contextlib import suppress
from pathlib import Path


SETTINGS = """
SELECT json_build_object(
  'observer_pid', pg_backend_pid(),
  'server_version', current_setting('server_version'),
  'max_connections', current_setting('max_connections')::integer,
  'reserved_connections', current_setting('reserved_connections')::integer,
  'superuser_reserved_connections', current_setting('superuser_reserved_connections')::integer,
  'log_connections', current_setting('log_connections'),
  'log_disconnections', current_setting('log_disconnections'),
  'login_roles', (SELECT json_agg(json_build_object(
    'name', rolname, 'superuser', rolsuper,
    'use_reserved', pg_has_role(oid, 'pg_use_reserved_connections', 'USAGE')))
    FROM pg_roles WHERE rolcanlogin));
"""

ACTIVITY = """
SELECT json_build_object('server_time', clock_timestamp(), 'sessions',
  (SELECT coalesce(json_agg(row_to_json(session)), '[]'::json) FROM (
    SELECT pid, backend_start, datname, usename, application_name, client_addr, client_port,
      backend_type, state, wait_event_type, wait_event, xact_start, state_change,
      EXISTS (SELECT FROM pg_locks WHERE locktype = 'advisory' AND granted
        AND pg_locks.pid = activity.pid AND classid = 0 AND objid = 11422026 AND objsubid = 1) AS claim
    FROM pg_stat_activity AS activity
  ) AS session));
"""

PROCESS_SCAN = """
WITH processes AS MATERIALIZED (
  SELECT array_agg(entry::integer) AS pids FROM pg_ls_dir('/proc') AS entry WHERE entry ~ '^[0-9]+$'
)
SELECT json_build_object('finished_at', clock_timestamp(), 'visible_pids', pids) FROM processes;
"""


IO_TIMEOUT = 5


async def observe(container: str, directory: Path, limit: int | None, stop_file: Path | None) -> None:
    directory.mkdir(parents=True, exist_ok=True)
    stopping = False

    def stop(_signal, _frame):
        nonlocal stopping
        stopping = True

    signal.signal(signal.SIGTERM, stop)
    signal.signal(signal.SIGINT, stop)
    with (directory / "observer.stderr").open("w", encoding="utf-8") as errors:
        process = await asyncio.create_subprocess_exec(
            "docker", "exec", "-i", "-e", "PGAPPNAME=bhs-backend-observer",
            "-e", "PGOPTIONS=-c statement_timeout=3000 -c timezone=UTC",
            container, "psql", "-XqAt", "-v", "ON_ERROR_STOP=1", "-U", "postgres", "-d", "postgres",
            stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE, stderr=errors, limit=2**20,
        )

        async def query(sql):
            process.stdin.write((sql + "\n").encode())
            await process.stdin.drain()
            line = await process.stdout.readline()
            if not line:
                raise RuntimeError("psql closed stdout before replying")
            return json.loads(line)

        async def sample(sql):
            requested_at = time.monotonic_ns()
            try:
                result = await asyncio.wait_for(query(sql), IO_TIMEOUT)
            except TimeoutError as error:
                raise RuntimeError("Timed out waiting for a PostgreSQL sample") from error
            result["requested_monotonic_ns"] = requested_at
            result["received_monotonic_ns"] = time.monotonic_ns()
            return result

        try:
            config = await sample(SETTINGS)
            (directory / "postgres-settings.json").write_text(json.dumps(config), encoding="utf-8")
            with (directory / "postgres-activity.jsonl").open("w", encoding="utf-8") as samples:
                count = 0
                while True:
                    activity = await sample(ACTIVITY)
                    # PostgreSQL читает /proc собственного PID namespace. Отсутствие
                    # PID подтверждает выход даже после раннего FATAL без disconnection.
                    process_scan = await sample(PROCESS_SCAN)
                    activity["visible_pids"] = process_scan["visible_pids"]
                    activity["process_scan_finished_at"] = process_scan["finished_at"]
                    samples.write(json.dumps(activity) + "\n")
                    samples.flush()
                    count += 1
                    if stopping or count == limit or (stop_file is not None and stop_file.exists()):
                        break
                    await asyncio.sleep(0.25)
            process.stdin.close()
            if await asyncio.wait_for(process.wait(), IO_TIMEOUT):
                raise RuntimeError(f"psql exited with status {process.returncode}")
        finally:
            if process.returncode is None:
                with suppress(ProcessLookupError):
                    process.kill()
                await asyncio.wait_for(process.wait(), IO_TIMEOUT)

    (directory / "postgres-observer-complete").touch()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("container")
    parser.add_argument("directory", type=Path)
    parser.add_argument("--samples", type=int)
    parser.add_argument("--stop-file", type=Path)
    args = parser.parse_args()
    if args.samples is not None and args.samples < 1:
        parser.error("--samples must be positive")
    asyncio.run(observe(args.container, args.directory, args.samples, args.stop_file))
