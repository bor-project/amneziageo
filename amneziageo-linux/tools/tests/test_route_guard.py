"""Run as root with AG_LINUX_APP pointing to the published agent and CLI."""

import base64
import errno
import json
from multiprocessing import get_context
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


def probe_dns(uid, held):
    if uid:
        os.setgroups([])
        os.setgid(uid)
        os.setuid(uid)
    check = unittest.TestCase()
    question = bytes.fromhex("192a0100000100000000000005677561726404746573740000010001")
    for family, host in ((socket.AF_INET, "192.0.2.21"), (socket.AF_INET6, "2001:db8::21")):
        endpoint = (host, 53)
        for packet in (question, b"marker"):
            with socket.socket(family, socket.SOCK_DGRAM) as probe:
                if held:
                    with check.assertRaises(PermissionError):
                        probe.sendto(packet, endpoint)
                else:
                    check.assertEqual(probe.sendto(packet, endpoint), len(packet))
        with socket.socket(family, socket.SOCK_STREAM) as probe:
            probe.setblocking(False)
            code = probe.connect_ex(endpoint)
            if not held:
                check.assertIn(code, (errno.EINPROGRESS, 0), (uid, host, code))


def watch_tcp():
    rules = """
        table inet guard_test {
            chain after_guard {
                type filter hook output priority 50; policy accept;
                ip daddr 192.0.2.21 tcp dport 53 counter
                ip6 daddr 2001:db8::21 tcp dport 53 counter
            }
        }
        """
    subprocess.run(["nft", "-f", "-"], input=rules, text=True, timeout=5, check=True)


def tcp_packets():
    state = json.loads(run("nft", "-j", "list", "table", "inet", "guard_test"))
    return [expr["counter"]["packets"] for entry in state["nftables"]
            for expr in entry.get("rule", {}).get("expr", []) if "counter" in expr]


def check_dns(held):
    for uid in (0, 65534):
        before = tcp_packets()
        worker = get_context("fork").Process(target=probe_dns, args=(uid, held))
        worker.start()
        worker.join(timeout=2)
        if worker.is_alive():
            worker.kill()
            worker.join()
            raise TimeoutError("DNS probe did not finish")
        if worker.exitcode != 0:
            raise AssertionError(f"DNS guard mismatch for UID {uid}, held={held}")
        after = tcp_packets()
        if len(before) != 2 or len(after) != 2 or any((a == b) != held for a, b in zip(after, before)):
            raise AssertionError(f"TCP/53 counters for UID {uid}, held={held}: {before} -> {after}")


def serve_dns(ready, asked):
    with open("/run/netns/resolver", "rb") as network:
        os.setns(network.fileno())
    name = b"\x08recovery\x05guard\x04test\x00"
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as resolver:
        resolver.bind(("192.0.2.21", 53))
        ready.set()
        while True:
            question, sender = resolver.recvfrom(4096)
            if not question[12:].lower().startswith(name):
                continue
            end = 12 + len(name) + 4
            ipv4 = question[end - 4:end] == b"\x00\x01\x00\x01"
            answer = bytes.fromhex("c00c000100010000000100047f000001") if ipv4 else b""
            header = question[:2] + bytes.fromhex("81800001") + bytes((0, int(ipv4))) + bytes(4)
            resolver.sendto(header + question[12:end] + answer, sender)
            if ipv4:
                asked.set()


def start_resolver():
    run("ip", "netns", "add", "resolver")
    run("ip", "link", "add", "underlay", "type", "veth", "peer", "name", "other")
    run("ip", "link", "set", "other", "netns", "resolver")
    run("ip", "-n", "resolver", "address", "add", "192.0.2.21/24", "dev", "other")
    run("ip", "-n", "resolver", "link", "set", "other", "up")
    config = Path("/tmp/resolv.conf")
    config.write_text("nameserver 192.0.2.21\nnameserver 2001:db8::21\noptions attempts:1 timeout:1\n")
    target = Path("/etc/resolv.conf").resolve()
    if target.is_relative_to("/run"):
        target.parent.mkdir(parents=True, exist_ok=True)
        target.touch()
    run("mount", "--bind", config, target)
    nss = Path("/tmp/nsswitch.conf")
    nss.write_text("hosts: files dns\n")
    run("mount", "--bind", nss, "/etc/nsswitch.conf")
    fork = get_context("fork")
    ready, asked = fork.Event(), fork.Event()
    server = fork.Process(target=serve_dns, args=(ready, asked), daemon=True)
    server.start()
    if not ready.wait(timeout=3):
        raise TimeoutError("Isolated DNS server is unavailable")
    return asked


def check_first_dial(check, reject):
    cli("select", "waiting")
    cli("config", "hold", "waiting", "on")
    with socket.socket(socket.AF_UNIX) as client:
        client.settimeout(4)
        client.connect("/tmp/CoreFxPipe_AmneziaGeo.Agent")
        reader = client.makefile("r", encoding="utf-8-sig")
        command = {"type": "command", "command": {"op": "set-connection", "args": ["connect"]}}
        client.sendall((json.dumps(command) + "\n").encode())
        observed = False
        while True:
            data = json.loads(reader.readline())
            if data["type"] == "ack":
                check.assertEqual(data["ack"]["ok"], not reject)
                break
            if data.get("snapshot", {}).get("boundStatus") == "connecting":
                check.assertFalse(reject)
                with check.assertRaises(PermissionError):
                    send_probe()
                observed = True
        check.assertEqual(observed, not reject)
        if reject:
            check.assertIn("TrafficProtection_Unavailable", data["ack"]["message"])
        else:
            with check.assertRaises(PermissionError):
                send_probe()
            cli("down")
        check.assertEqual(send_probe(), 5)


def isolated(mode):
    named = mode == "--named"
    first = mode in ("--first", "--reject")
    if os.getpid() != 1:
        raise RuntimeError("Run inside a fresh PID namespace")
    for path in ("/tmp", "/run"):
        run("mount", "-t", "tmpfs", "tmpfs", path)
    os.environ["AMNEZIAGEO_RESOLV_CONF"] = "/tmp/resolv.conf"
    Path("/tmp/resolv.conf").write_text("nameserver 127.0.0.1\n")
    run("ip", "link", "set", "lo", "up")
    if named:
        asked = start_resolver()
    else:
        run("ip", "link", "add", "underlay", "type", "dummy")
    run("ip", "address", "add", "192.0.2.10/24", "dev", "underlay")
    run("ip", "-6", "address", "add", "2001:db8::10/64", "dev", "underlay", "nodad")
    run("ip", "link", "set", "underlay", "up")
    watch_tcp()
    agent = Path(os.environ["AG_LINUX_APP"]) / "AmneziaGeo.Linux.App"
    args = [agent, "--data", "/tmp/state"]
    if first:
        run("ip", "route", "add", "default", "via", "192.0.2.1")
        if mode == "--reject":
            args.extend(["--iface", "invalid-device-name"])
    with socket.socket() as stalled, subprocess.Popen(args, stdout=subprocess.DEVNULL) as process:
        try:
            stalled.bind(("127.0.0.1", 0))
            stalled.listen()
            port = stalled.getsockname()[1]
            private = base64.b64encode(os.urandom(32)).decode()
            public = base64.b64encode(os.urandom(32)).decode()
            host = "recovery.guard.test" if named else "127.0.0.1"
            routes = "# ag-routes: hello\n"
            if first:
                host = "192.0.2.20"
                routes = "AllowedIPs = 203.0.113.150/32\n"
            path = Path("/tmp/fixture.conf")
            path.write_text(
                f"[Interface]\nPrivateKey = {private}\nAddress = 10.77.0.2/24\n"
                f"[Peer]\nPublicKey = {public}\nEndpoint = {host}:{port}\n"
                f"{routes}"
            )
            for _ in range(100):
                if Path("/tmp/CoreFxPipe_AmneziaGeo.Agent").is_socket():
                    break
                time.sleep(0.05)
            cli("config", "import", "waiting", "--file", path)
            cli("config", "routing", "waiting", "off")
            check = unittest.TestCase()
            check.assertEqual(send_probe(), 5)
            if first:
                check_first_dial(check, mode == "--reject")
                return
            check_dns(False)
            if named:
                asked.clear()
            cli("up", "waiting")
            check.assertRegex(cli("status"), r"(?m)^state\s+connecting$")
            with check.assertRaises(PermissionError):
                send_probe()
            if named:
                check.assertTrue(asked.wait(timeout=3), "Agent failed to resolve the service")
                rules = run("nft", "list", "table", "inet", "amneziageo_handoff")
                check.assertIn("socket cgroupv2", rules)
                check.assertIn("192.0.2.21", rules)
                check.assertIn("2001:db8::21", rules)
            check_dns(True)
            cli("down")
            check_dns(False)
            if named:
                return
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
    def test_first_dial_blocks_udp_before_connecting_and_ack(self):
        self.inside("--first")

    def test_failed_guard_never_publishes_connecting_or_accepts_the_dial(self):
        self.inside("--reject")

    def test_waiting_for_server_routes_holds_traffic_until_cancelled(self):
        self.inside("--isolated")

    @unittest.skipUnless(hasattr(os, "setns") and Path("/sys/fs/cgroup/cgroup.controllers").exists(),
                         "Requires Python 3.12 and cgroup v2")
    def test_agent_resolves_its_server_while_root_in_the_parent_group_cannot(self):
        self.inside("--named")

    def inside(self, mode):
        subprocess.run(
            ["unshare", "--net", "--mount", "--propagation", "private", "--pid",
             "--fork", "--kill-child", "--mount-proc", sys.executable, __file__, mode],
            check=True,
            timeout=30,
        )


if __name__ == "__main__":
    if sys.argv[1:] in (["--isolated"], ["--named"], ["--first"], ["--reject"]):
        isolated(sys.argv[1])
    else:
        unittest.main()
