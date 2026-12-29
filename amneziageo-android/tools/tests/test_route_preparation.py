"""Run with AG_ANDROID_EMULATOR set to a disposable AVD running org.amneziageo.qa1316 with VPN consent."""

import base64
import concurrent.futures
import json
import os
import re
import secrets
import shlex
import socket
import struct
import subprocess
import time
import unittest
import uuid
import zlib


SERIAL = os.getenv("AG_ANDROID_EMULATOR", "")
PACKAGE = os.getenv("AG_ANDROID_QA_PACKAGE", "org.amneziageo.qa1316")
if not re.fullmatch(r"org\.amneziageo\.qa[0-9]+", PACKAGE):
    raise ValueError("Requires a QA package")


def adb(*args):
    return subprocess.check_output(
        ["adb", "-s", SERIAL, *args], text=True, timeout=30
    ).strip()


def cli(command):
    receiver = PACKAGE + "/org.amneziageo.android.CliReceiver"
    result = adb("shell", "am broadcast -a org.amneziageo.android.CLI -n "
                 + receiver + " --es cmd " + shlex.quote(command))
    return result.partition("Broadcast completed: ")[2]


def link(port):
    private = base64.b64encode(secrets.token_bytes(32)).decode()
    public = base64.b64encode(secrets.token_bytes(32)).decode()
    text = (
        f"[Interface]\nPrivateKey = {private}\nAddress = 10.77.0.2/32\n"
        f"# AmneziaGeo Services = {port}\n[Peer]\nPublicKey = {public}\n"
        "Endpoint = 127.0.0.1:32157\n# ag-routes: hello"
    )
    document = {"containers": [{
        "container": "amnezia-wireguard",
        "wireguard": {"last_config": json.dumps({"config": text})}
    }], "defaultContainer": "amnezia-wireguard"}
    data = json.dumps(document).encode()
    encoded = base64.urlsafe_b64encode(struct.pack(">I", len(data)) + zlib.compress(data))
    return "vpn://" + encoded.decode().rstrip("=")


def markers(port, count):
    command = (
        f"for i in {' '.join(map(str, range(count)))}; do "
        f"echo probe-$i | timeout 1 nc -u -w 1 10.0.2.2 {port} >/dev/null 2>&1 & "
        "echo sent; sleep 0.1; done; wait"
    )
    return adb("shell", command).count("sent")


def tun_present():
    interfaces = adb("shell", "ls /sys/class/net").split()
    return any(re.fullmatch(r"tun[0-9]+", name) for name in interfaces)


@unittest.skipUnless(re.fullmatch(r"emulator-\d+", SERIAL), "Requires a disposable Android emulator")
class RoutePreparationTest(unittest.TestCase):
    @unittest.skipUnless(os.getenv("AG_ANDROID_ROUTE_PROFILE"), "Requires a routed AWG test profile")
    def test_single_tunnel_through_signed_hello(self):
        """Use a fresh ag-routes: hello profile with local routing off and traffic hold on."""
        profile = os.environ["AG_ANDROID_ROUTE_PROFILE"]
        self.assertRegex(profile, r"^[A-Za-z0-9_-]+$")
        self.assertFalse(tun_present())
        self.assertEqual(TunnelStartTest.state(profile), "disconnected")
        self.addCleanup(cli, "down")
        monitor = (
            'for i in $(seq 1 800); do '
            'for f in /sys/class/net/tun[0-9]*; do '
            'if [ -e "$f" ]; then echo "${f##*/}"; else echo none; fi; '
            'done; sleep 0.02; done'
        )
        with concurrent.futures.ThreadPoolExecutor(1) as pool:
            capture = pool.submit(adb, "shell", monitor)
            self.assertTrue(cli("up " + profile).startswith("result=0"))
            samples = capture.result(timeout=32).split()
        deadline = time.monotonic() + 60
        while time.monotonic() < deadline and TunnelStartTest.state(profile) == "connecting":
            time.sleep(1)
        self.assertEqual(TunnelStartTest.state(profile), "connected")
        devices = [name for name in samples if name != "none"]
        self.assertTrue(devices)
        self.assertEqual(set(samples[samples.index(devices[0]):]), {devices[0]})
        self.assertIn(devices[0], adb("shell", "ls /sys/class/net").split())

    def test_wait_and_failure(self):
        self.assertIn(PACKAGE, adb("shell", "pm list packages " + PACKAGE))
        self.assertFalse(tun_present())
        config = "RouteWait" + secrets.token_hex(4)
        with socket.socket() as gate, socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
            gate.bind(("127.0.0.1", 0))
            gate.listen()
            gate.settimeout(12)
            probe.bind(("127.0.0.1", 0))
            probe.settimeout(2)
            port = probe.getsockname()[1]
            host = gate.getsockname()[1]
            guest = int(adb("reverse", "tcp:0", f"tcp:{host}"))
            self.addCleanup(adb, "reverse", "--remove", f"tcp:{guest}")
            imported = cli(f"config import {config} --link {link(guest)}")
            self.assertTrue(imported.startswith("result=0"))
            self.addCleanup(cli, f"config remove {config}")
            other = config + "Other"
            standby = cli(f"config import {other} --link {link(1)}")
            self.assertTrue(standby.startswith("result=0"))
            self.addCleanup(cli, f"config remove {other}")
            self.addCleanup(cli, "down")
            self.assertTrue(cli(f"config routing {config} off").startswith("result=0"))
            self.assertTrue(cli("select " + other).startswith("result=0"))
            gate.settimeout(1)
            while True:
                try:
                    pending, _ = gate.accept()
                except socket.timeout:
                    break
                pending.close()
            gate.settimeout(12)
            self.assertTrue(cli("select " + config).startswith("result=0"))
            warmup, _ = gate.accept()
            with warmup:
                warmup.settimeout(2)
                self.assertTrue(warmup.recv(4096))
                self.assertFalse(tun_present())
                self.assertEqual(markers(port, 1), 1)
                self.assertEqual(probe.recv(32), b"probe-0\n")
            for command in ("up", "up " + config) * 3:
                if command != "up":
                    self.assertTrue(cli("select " + other).startswith("result=0"))
                with concurrent.futures.ThreadPoolExecutor(1) as pool:
                    call = pool.submit(cli, command)
                    connection, _ = gate.accept()
                    with connection:
                        connection.settimeout(2)
                        self.assertTrue(connection.recv(4096))
                        self.assertTrue(tun_present())
                        self.assertEqual(markers(port, 5), 5)
                        self.assertFalse(call.done())
                        probe.settimeout(0.1)
                        with self.assertRaises(socket.timeout):
                            probe.recv(32)
                    self.assertIn("result=1", call.result(timeout=12))
                deadline = time.monotonic() + 4
                while tun_present() and time.monotonic() < deadline:
                    time.sleep(0.1)
                self.assertFalse(tun_present())
                probe.settimeout(2)
                self.assertEqual(markers(port, 1), 1)
                self.assertEqual(probe.recv(32), b"probe-0\n")


@unittest.skipUnless(re.fullmatch(r"emulator-\d+", SERIAL), "Requires a disposable Android emulator")
class TunnelStartTest(unittest.TestCase):
    def test_slow_xray_stays_connecting_until_cancelled(self):
        self.assertIn(PACKAGE, adb("shell", "pm list packages " + PACKAGE))
        self.assertFalse(tun_present())
        name = "Slow" + secrets.token_hex(4)
        with socket.socket() as gate:
            gate.bind(("127.0.0.1", 0))
            gate.listen(64)
            gate.settimeout(30)
            port = gate.getsockname()[1]
            endpoint = f"vless://{uuid.uuid4()}@10.0.2.2:{port}?type=tcp&encryption=none&security=none"
            imported = cli(f"config import {name} --link {endpoint}")
            self.assertTrue(imported.startswith("result=0"))
            self.addCleanup(cli, f"config remove {name}")
            self.addCleanup(cli, "down")
            self.assertTrue(cli("up " + name).startswith("result=0"))
            first, _ = gate.accept()
            with first:
                deadline = time.monotonic() + 25
                seen_tun = False
                while time.monotonic() < deadline:
                    self.assertEqual(self.state(name), "connecting")
                    seen_tun |= tun_present()
                    time.sleep(1)
                self.assertTrue(seen_tun)
                self.assertTrue(cli("down").startswith("result=0"))
            deadline = time.monotonic() + 8
            while time.monotonic() < deadline and self.state(name) != "disconnected":
                time.sleep(0.25)
        for _ in range(3):
            self.assertEqual(self.state(name), "disconnected")
            self.assertFalse(tun_present())
            time.sleep(1)

    @staticmethod
    def state(name):
        lines = cli("config list").splitlines()
        return next(line.split()[-1] for line in lines if line.startswith(name + " "))


if __name__ == "__main__":
    unittest.main()
