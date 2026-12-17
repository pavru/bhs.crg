"""Exercise the observer's subprocess deadlines without a Docker service."""

import asyncio
import importlib.util
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch


spec = importlib.util.spec_from_file_location(
    "observer", Path(__file__).with_name("backend-postgres-observer.py")
)
observer = importlib.util.module_from_spec(spec)
spec.loader.exec_module(observer)

REPLY = """
import sys
for line in sys.stdin:
    if line.rstrip().endswith(";"):
        print('{"visible_pids": [], "finished_at": "now"}', flush=True)
"""


class ObserverTests(unittest.IsolatedAsyncioTestCase):
    async def run_transport(self, program, error=None):
        children = []
        start = asyncio.create_subprocess_exec

        async def substitute(*args, **kwargs):
            child = await start(sys.executable, "-u", "-c", program, **kwargs)
            children.append(child)
            return child

        with (
            tempfile.TemporaryDirectory() as tmp,
            patch.object(observer.asyncio, "create_subprocess_exec", substitute),
            patch.object(observer, "IO_TIMEOUT", 1),
            patch.object(observer.signal, "signal"),
        ):
            directory = Path(tmp)
            result = asyncio.wait_for(observer.observe("stub", directory, 1, None), timeout=5)
            if error is None:
                await result
            else:
                with self.assertRaises(error):
                    await result
            self.assertIsNotNone(children[0].returncode)
            complete = (directory / "postgres-observer-complete").exists()
            self.assertEqual(error is None, complete)
            activity = directory / "postgres-activity.jsonl"
            return activity.is_file() and activity.stat().st_size > 0

    async def test_normal_transport_marks_collection_complete(self):
        self.assertTrue(await self.run_transport(REPLY))

    async def test_silent_transport_is_killed_after_sample_deadline(self):
        self.assertFalse(await self.run_transport("import time; time.sleep(30)", RuntimeError))

    async def test_malformed_response_reaps_transport(self):
        program = 'import time; print("broken", flush=True); time.sleep(30)'
        self.assertFalse(await self.run_transport(program, ValueError))

    async def test_transport_hanging_after_eof_keeps_partial_artifact(self):
        self.assertTrue(await self.run_transport(REPLY + "\nimport time; time.sleep(30)", TimeoutError))


if __name__ == "__main__":
    unittest.main()
