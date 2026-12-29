"""Run as root with AG_LINUX_APP pointing to the published agent and CLI."""

import base64
import os
from pathlib import Path
import socket
import subprocess
import sys
import time
import unittest


def run(*command):
    return subprocess.check_output(command, text=True, timeout=10)


def cli(*args):
    return run(Path(os.environ["AG_LINUX_APP"]) / "amneziageo", "--lang", "en", *args)


def send_probe():
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
        return probe.sendto(b"probe", ("192.0.2.21", 8080))


def isolated():
    if os.getpid() != 1:
        raise RuntimeError("Run inside a fresh PID namespace")
    for path in ("/tmp", "/run"):
        run("mount", "-t", "tmpfs", "tmpfs", path)
    os.environ["AMNEZIAGEO_RESOLV_CONF"] = "/tmp/resolv.conf"
    Path("/tmp/resolv.conf").write_text("nameserver 127.0.0.1\n")
    run("ip", "link", "set", "lo", "up")
    run("ip", "link", "add", "underlay", "type", "dummy")
    run("ip", "address", "add", "192.0.2.10/24", "dev", "underlay")
    run("ip", "link", "set", "underlay", "up")
    agent = Path(os.environ["AG_LINUX_APP"]) / "AmneziaGeo.Linux.App"
    with socket.socket() as stalled, subprocess.Popen(
        [agent, "--data", "/tmp/state"], stdout=subprocess.DEVNULL
    ) as process:
        try:
            stalled.bind(("127.0.0.1", 0))
            stalled.listen()
            port = stalled.getsockname()[1]
            private = base64.b64encode(os.urandom(32)).decode()
            public = base64.b64encode(os.urandom(32)).decode()
            path = Path("/tmp/fixture.conf")
            path.write_text(
                f"[Interface]\nPrivateKey = {private}\nAddress = 10.77.0.2/24\n"
                f"[Peer]\nPublicKey = {public}\nEndpoint = 127.0.0.1:{port}\n"
                "# ag-routes: hello\n"
            )
            for _ in range(100):
                if Path("/tmp/CoreFxPipe_AmneziaGeo.Agent").is_socket():
                    break
                time.sleep(0.05)
            cli("config", "import", "waiting", "--file", path)
            cli("config", "routing", "waiting", "off")
            check = unittest.TestCase()
            check.assertEqual(send_probe(), 5)
            cli("up", "waiting")
            check.assertRegex(cli("status"), r"(?m)^state\s+connecting$")
            with check.assertRaises(PermissionError):
                send_probe()
            cli("down")
            check.assertEqual(send_probe(), 5)
            cli("up", "waiting")
            with check.assertRaises(PermissionError):
                send_probe()
            for _ in range(60):
                status = cli("status")
                if "failed" in status:
                    break
                time.sleep(0.1)
            check.assertRegex(status, r"(?m)^state\s+failed$")
            check.assertEqual(send_probe(), 5)
        finally:
            process.terminate()
            try:
                process.wait(timeout=5)
            except subprocess.TimeoutExpired:
                process.kill()


@unittest.skipUnless(os.environ.get("AG_LINUX_APP"), "AG_LINUX_APP is not set")
class RouteGuardTests(unittest.TestCase):
    def test_waiting_for_server_routes_holds_traffic_until_cancelled(self):
        subprocess.run(
            ["unshare", "--net", "--mount", "--propagation", "private", "--pid",
             "--fork", "--kill-child", "--mount-proc", sys.executable, __file__, "--isolated"],
            check=True,
            timeout=30,
        )


if __name__ == "__main__":
    if sys.argv[1:] == ["--isolated"]:
        isolated()
    else:
        unittest.main()
