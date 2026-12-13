from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


INSTALL = Path(__file__).resolve().parents[1] / "install.sh"
PACKAGES = ["amneziageo_2.0.2.0_amd64.deb", "amneziageo-gui_2.0.2.0_amd64.deb"]

COMMAND = r"""#!/bin/bash
name=${0##*/}
printf '%s' "$name" >> "$CALLS"
printf '\t%s' "$@" >> "$CALLS"
printf '\n' >> "$CALLS"
case "$name" in
  id) echo 0 ;;
  dpkg)
    case "$1" in
      --print-architecture) echo amd64 ;;
      --audit)
        printf '%s' "$AUDIT"
        exit "$AUDIT_CODE" ;;
      *) exit 99 ;;
    esac ;;
  apt-get)
    case " $* " in
      *" --simulate "*|*" -s "*)
        [ "$LC_ALL" = C ] || exit 98
        printf '%s\n' "$PLAN"
        if [ "$APT_CODE" != 0 ]; then
          echo "E: Unable to fetch PPA metadata" >&2
        fi
        exit "$APT_CODE" ;;
      *) exit 0 ;;
    esac ;;
  curl)
    [ "$1" = -fsSL ] && [ "$3" = -o ] || exit 97
    case "$2" in
      */releases/latest) cp "$ASSETS" "$4" ;;
      *.deb) printf 'fixture' > "$4" ;;
      *) exit 96 ;;
    esac ;;
  systemctl) exit 0 ;;
  *) exit 95 ;;
esac
"""


class PackageGuardTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="package guard ")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.calls = self.root / "calls"
        self.packages = [self.root / item for item in PACKAGES]
        for package in self.packages:
            package.write_bytes(b"fixture")
        assets = self.root / "assets"
        assets.write_text("".join(
            '{"browser_download_url":"https://example.invalid/' + name + '"}\n'
            for name in PACKAGES
        ))
        tools = self.root / "tools"
        tools.mkdir()
        for name in ("id", "dpkg", "apt-get", "curl", "wget", "systemctl", "dkms", "modprobe", "reboot"):
            tool = tools / name
            tool.write_text(COMMAND)
            tool.chmod(0o755)
        for name in ("bash", "awk", "sed", "grep", "head", "tail", "cut", "tr", "cat", "sort",
                     "mktemp", "basename", "dirname", "readlink", "rm", "cp", "sha256sum"):
            (tools / name).symlink_to(shutil.which(name))
        self.env = {
            "PATH": str(tools), "TMPDIR": str(self.root), "HOME": str(self.root),
            "CALLS": str(self.calls), "ASSETS": str(assets), "LC_ALL": "C.UTF-8",
            "APT_CODE": "0", "AUDIT_CODE": "0", "AUDIT": "", "PLAN": "Inst amneziageo (2.0.2.0 local)",
        }

    def invoke(self, args, expected, **settings):
        self.calls.write_text("")
        result = subprocess.run(["bash", str(INSTALL), *args], env={**self.env, **settings},
                                cwd=self.root, stdin=subprocess.DEVNULL, capture_output=True,
                                text=True, timeout=15)
        log = [call.split("\t") for call in self.calls.read_text().splitlines()]
        self.assertEqual(expected, result.returncode, (log, result.stdout, result.stderr))
        return log

    def check(self, expected, **settings):
        for count in (1, 2):
            with self.subTest(packages=count, **settings):
                files = [str(file) for file in self.packages[:count]]
                calls = self.invoke(["--check-packages", *files], expected, **settings)
                self.assertEqual(["dpkg", "--audit"], calls[0])
                self.assertEqual(1 if expected == 41 else 2, len(calls), calls)
                if expected != 41:
                    self.assert_simulation(calls[1], files)
                for file in self.packages:
                    self.assertEqual(b"fixture", file.read_bytes())

    def assert_simulation(self, call, files):
        self.assertEqual("apt-get", call[0])
        self.assertTrue("--simulate" in call or "-s" in call)
        for flag in ("install", "-y", "--allow-downgrades", "--reinstall", "--no-remove"):
            self.assertIn(flag, call)
        self.assertEqual(files, [arg for arg in call if arg.endswith(".deb")])

    def test_invalid_packages_are_rejected_before_apt(self):
        for args in ([], [PACKAGES[0]], [str(self.root / "absent.deb")], [str(self.root / "assets")]):
            with self.subTest(files=args):
                self.assertEqual([], self.invoke(["--check-packages", *args], 43))

    def test_userspace_only_needs_no_dkms_or_ppa(self):
        self.check(0, PLAN="Inst libicu76 (76.1 Debian)\nConf amneziageo (2.0.2.0 local)")

    def test_unfinished_or_unreadable_dpkg_stops_before_apt(self):
        self.check(41, AUDIT="The following packages are only half configured:\n linux-image-7.0.0-44-generic")
        self.check(41, AUDIT_CODE="2")

    def test_unavailable_repository_fails_closed(self):
        self.check(43, APT_CODE="100")

    def test_rejects_kernel_changes_reconfiguration_and_removals(self):
        for action in ("Inst linux-image-7.0.0-44-generic", "Inst linux-headers-generic",
                       "Conf linux-modules-extra-7.0.0-44-generic", "Conf amneziawg-dkms",
                       "Conf dkms", "Inst dracut-core", "Conf initramfs-tools-core",
                       "Inst grub-efi-amd64", "Inst linux-image-arm64:arm64", "Conf shim-signed",
                       "Inst other-dkms:amd64", "Conf systemd-boot", "Remv unrelated-package", "Purg package"):
            self.check(42, PLAN="Inst amneziageo (2.0.2.0 local)\n" + action + " (1.0 Ubuntu)")

    def test_installer_checks_the_same_files_it_applies(self):
        for mode, count in (("--no-gui", 1), ("--gui", 2)):
            with self.subTest(mode=mode):
                calls = self.invoke([mode, "--no-shortcut"], 0)
                apt = [call for call in calls if call[0] == "apt-get"]
                self.assertEqual(2, len(apt), calls)
                paths = [arg for arg in apt[1] if arg.endswith(".deb")]
                self.assertEqual(PACKAGES[:count], [Path(item).name for item in paths])
                self.assert_simulation(apt[0], paths)
                self.assertEqual([arg for arg in apt[0] if arg not in ("-s", "--simulate")], apt[1])
                self.assertIn("--no-remove", apt[1])
                self.assertNotIn("--simulate", apt[1])
                self.assertNotIn("-s", apt[1])
                self.assertIn(["dpkg", "--audit"], calls[:calls.index(apt[0])])
                self.assertTrue(all(not Path(item).exists() for item in paths))

    def test_installer_stops_before_applying_a_dangerous_transaction(self):
        for mode in ("--no-gui", "--gui"):
            with self.subTest(mode=mode):
                calls = self.invoke([mode, "--no-shortcut"], 42, PLAN="Conf amneziawg-dkms (1.0 PPA)")
                apt = [call for call in calls if call[0] == "apt-get"]
                self.assertEqual(1, len(apt), calls)
                self.assertTrue("--simulate" in apt[0] or "-s" in apt[0])
                self.assertFalse(any(c[0] == "systemctl" for c in calls))


if __name__ == "__main__":
    unittest.main()
