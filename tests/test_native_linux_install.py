import subprocess
import sys
import threading
import unittest
from unittest.mock import patch

from scripts.native_linux import install


class UbuntuInstallerTests(unittest.TestCase):
    simulation = (
        "Inst gperf (3.1-1build1 Ubuntu:24.04/noble [amd64])\n"
        "Conf gperf (3.1-1build1 Ubuntu:24.04/noble [amd64])\n"
    )

    def test_plan_accepts_only_the_pinned_cached_package(self):
        with patch.object(install, "check_host_and_cache"), patch.object(install.subprocess, "run") as run:
            run.return_value = subprocess.CompletedProcess([], 0, self.simulation, "")
            plan = install.installation_plan()
            self.assertEqual(plan["status"], "AVAILABLE")
            self.assertEqual(plan["packages"][0]["sha256"], install.SHA256)
            self.assertIn("--simulate", run.call_args.args[0])
            self.assertIn("--no-download", run.call_args.args[0])
            for output in (self.simulation + "Remv other [1.0]\n", self.simulation.replace("amd64", "arm64"),
                           self.simulation.replace("3.1-1build1", "3.1-2"), ""):
                with self.subTest(output=output):
                    run.return_value.stdout = output
                    self.assertEqual(install.installation_plan()["status"], "BLOCKED")

    def test_install_rechecks_consent_and_reports_system_denial(self):
        with patch.object(install, "check_host_and_cache"), patch.object(install.subprocess, "run") as run:
            run.return_value = subprocess.CompletedProcess([], 0, self.simulation, "")
            approval = install.installation_plan()["approvalSha256"]
            self.assertEqual(install.install("wrong", threading.Event())["status"], "BLOCKED")
            self.assertTrue(all("--simulate" in call.args[0] for call in run.call_args_list))

            cancelled = threading.Event()
            cancelled.set()
            self.assertEqual(install.install(approval, cancelled)["status"], "CANCELLED")
            self.assertTrue(all("--simulate" in call.args[0] for call in run.call_args_list))

            run.side_effect = [subprocess.CompletedProcess([], 0, self.simulation, ""),
                               subprocess.CompletedProcess([], 126, None, "")]
            result = install.install(approval, threading.Event())
            self.assertEqual((result["status"], result["exitCode"]), ("CANCELLED", 126))
            command = run.call_args.args[0]
            self.assertEqual(command[:3], ["/usr/bin/pkexec", "--disable-internal-agent", "/usr/bin/apt-get"])
            self.assertIn("--no-download", command)
            self.assertIn("DPkg::Tools::Options::/usr/bin/python3::Version=3", command)

    def test_guard_refuses_changed_actions_before_reading_an_archive(self):
        payload = ("VERSION 3\nFixture=value\n\n"
                   "gperf - - none < 3.1-1build1 amd64 foreign /tmp/unapproved.deb\n"
                   "gperf - - none < 3.1-1build1 amd64 foreign **CONFIGURE**\n")
        result = subprocess.run([sys.executable, "-I", "-B", "-c", install.APT_GUARD, str(install.ARCHIVE), install.SHA256],
                                input=payload, text=True, capture_output=True, check=False)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(install.SCOPE_REJECTED, result.stderr)
