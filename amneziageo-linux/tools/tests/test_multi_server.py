"""Run as root with AG_LINUX_APP pointing to the agent and CLI."""

import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import time
import unittest


def request(*args):
    cli = Path(os.environ["AG_LINUX_APP"]) / "amneziageo"
    return subprocess.run([cli, "--lang", "en", *args], capture_output=True, text=True, timeout=10)


def isolated():
    if os.getpid() != 1:
        raise RuntimeError("Run inside a fresh PID namespace")
    for path in ("/tmp", "/run"):
        subprocess.run(["mount", "-t", "tmpfs", "tmpfs", path], check=True)
    subprocess.run(["ip", "link", "set", "lo", "up"], check=True)
    os.environ.update(HOME="/tmp", AMNEZIAGEO_RESOLV_CONF="/tmp/resolv.conf")
    Path("/tmp/resolv.conf").write_text("nameserver 127.0.0.1\n")
    agent = Path(os.environ["AG_LINUX_APP"]) / "AmneziaGeo.Linux.App"
    checks = unittest.TestCase()
    for attempt in range(2):
        with subprocess.Popen([agent, "--data", "/tmp/state"], stdout=subprocess.DEVNULL) as process:
            try:
                deadline = time.monotonic() + 8
                while not Path("/tmp/CoreFxPipe_AmneziaGeo.Agent").is_socket():
                    if process.poll() is not None or time.monotonic() >= deadline:
                        raise RuntimeError("Agent is unavailable")
                    time.sleep(0.1)
                status = request("--json", "status")
                status.check_returncode()
                checks.assertFalse(json.loads(status.stdout)["multiServer"])
                if attempt == 0:
                    for value in ("on", "off"):
                        change = request("settings", "set", "multi-server", value)
                        checks.assertEqual(change.returncode, 1)
                        checks.assertIn("Linux", change.stdout + change.stderr)
                    request("settings", "set", "route-log", "on").check_returncode()
                with sqlite3.connect("file:/tmp/state/state.db?mode=ro", uri=True) as db:
                    row = db.execute("SELECT value FROM settings WHERE key='multi-server'").fetchone()
                    checks.assertIsNone(row)
            finally:
                process.terminate()
                try:
                    process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    process.kill()


@unittest.skipUnless(os.environ.get("AG_LINUX_APP"), "AG_LINUX_APP is not set")
class MultiServerTests(unittest.TestCase):
    def test_unsupported_setting_is_rejected_without_persisting(self):
        subprocess.run(
            ["unshare", "--net", "--mount", "--propagation", "private", "--pid",
             "--fork", "--kill-child", "--mount-proc", sys.executable, __file__, "--isolated"],
            check=True,
            timeout=45,
        )


if __name__ == "__main__":
    if sys.argv[1:] == ["--isolated"]:
        isolated()
    else:
        unittest.main()
