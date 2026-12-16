"""Verify the consumer restore and registry validation commands."""

import json
import os
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest
import urllib.error
from unittest import mock
import xml.etree.ElementTree as ET
import zipfile


RELEASE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(RELEASE))
module = runpy.run_path(str(RELEASE / "verify-published.py"))
verify_published = module["verify_published"]
wait_for_nuget = module["wait_for_nuget"]
PACKAGE = "Knightfall.ScaleSet.Client"
VERSION = "0.1.0-alpha.1"
POLICY = {"packages": [PACKAGE], "version": VERSION}
CREDENTIALS = "NuGetPackageSourceCredentials_release"


def write_package(path, data, *, signed=False):
    path.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(path, "w") as archive:
        archive.writestr("lib/net10.0/ScaleSet.Client.dll", data)
        if signed:
            archive.writestr(".signature.p7s", b"fixture signature")


class VerifyPublishedTests(unittest.TestCase):
    def verify_with_cli_fixture(self, registry, *, changed=False, unavailable=False, invalid_signature=False):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "release & evidence"
            write_package(root / "packages" / f"{PACKAGE}.{VERSION}.nupkg", b"candidate")
            calls = []

            def run(args, *, cwd, env, check=False):
                command, *options = args[1:]
                calls.append(command if command != "restore" else options[1])
                self.assertEqual("dotnet", args[0])
                self.assertTrue((cwd / "global.json").is_file())
                config = ET.parse(cwd / "NuGet.Config")
                source = config.find("./packageSources/add[@key='release']").get("value")
                package_map = config.find("./packageSourceMapping/packageSource[@key='release']/package")
                if registry == "candidate":
                    self.assertEqual(str((root / "packages").resolve()), source)
                elif registry == "nuget":
                    self.assertEqual("https://api.nuget.org/v3/index.json", source)
                else:
                    self.assertEqual("https://nuget.pkg.github.com/knightfall/index.json", source)
                if registry == "github":
                    self.assertEqual("Username=knightfall;Password=fixture;ValidAuthenticationTypes=Basic", env[CREDENTIALS])
                else:
                    self.assertNotIn(CREDENTIALS, env)
                self.assertEqual("*" if registry == "nuget" else "Knightfall.ScaleSet.*", package_map.get("pattern"))

                status = 0
                if command == "restore" and "--no-http-cache" in options:
                    self.assertEqual(["--packages", cwd / "obj" / "packages", "--no-http-cache"], options[1:])
                    if unavailable or len(calls) == 1:
                        status = 1
                    else:
                        name = PACKAGE.lower()
                        downloaded = options[2] / name / VERSION / f"{name}.{VERSION}.nupkg"
                        write_package(downloaded, b"changed" if changed else b"candidate", signed=registry != "candidate")
                elif command == "restore":
                    self.assertEqual(["--locked-mode", "--packages", cwd / "obj" / "packages"], options[1:])
                elif command == "nuget":
                    self.assertEqual("verify", options[0])
                    self.assertEqual("--all", options[-1])
                    status = 1 if invalid_signature else 0
                else:
                    self.assertEqual(["--project", cwd / "Consumer.csproj", "--configuration", "Release", "--no-restore"], options)
                result = subprocess.CompletedProcess(args, status)
                if check:
                    result.check_returncode()
                return result

            with mock.patch.dict(os.environ, {"RUNNER_TEMP": directory, "GH_TOKEN": "fixture", CREDENTIALS: "ambient"}), \
                 mock.patch.dict(verify_published.__globals__, wait_for_nuget=mock.Mock()) as scope, \
                 mock.patch("subprocess.run", side_effect=run), mock.patch("time.sleep") as sleep:
                if unavailable:
                    with self.assertRaisesRegex(RuntimeError, "did not become available"):
                        verify_published(registry, root, POLICY)
                    self.assertEqual([mock.call(10)] * 12, sleep.call_args_list)
                elif changed or invalid_signature:
                    reason = "content differs" if changed else "signature verification failed"
                    with self.assertRaisesRegex(RuntimeError, reason):
                        verify_published(registry, root, POLICY)
                else:
                    verify_published(registry, root, POLICY)
                    sleep.assert_called_once_with(10)
                if registry == "nuget":
                    scope["wait_for_nuget"].assert_called_once_with("https://api.nuget.org/v3/index.json", root, POLICY)
                else:
                    scope["wait_for_nuget"].assert_not_called()
                self.assertEqual("ambient", os.environ[CREDENTIALS])
            self.assertEqual([root], list(Path(directory).iterdir()))
            return calls

    def test_registry_cases_restore_with_isolated_cache_and_verify_before_execution(self):
        for registry in ("candidate", "nuget", "github"):
            with self.subTest(registry=registry):
                calls = self.verify_with_cli_fixture(registry)
                expected = ["--packages", "--packages", "--locked-mode"]
                if registry == "nuget":
                    expected.append("nuget")
                self.assertEqual([*expected, "run"], calls)

    def test_retry_is_bounded_when_package_stays_unavailable(self):
        self.assertEqual(["--packages"] * 12, self.verify_with_cli_fixture("github", unavailable=True))

    def test_changed_payload_or_invalid_signature_prevents_execution(self):
        self.assertEqual(["--packages", "--packages", "--locked-mode"], self.verify_with_cli_fixture("candidate", changed=True))
        self.assertEqual(["--packages", "--packages", "--locked-mode", "nuget"],
                         self.verify_with_cli_fixture("nuget", invalid_signature=True))


class NuGetAvailabilityTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.now = 0
        self.source = "https://api.nuget.org/v3/index.json"
        self.base = "https://api.nuget.org/v3-flatcontainer"
        self.policy = json.loads((RELEASE / "policy.json").read_text())
        self.version = self.policy["version"]
        self.urls = {}
        for package in self.policy["packages"]:
            name = package.lower()
            self.urls[package] = f"{self.base}/{name}/{self.version}/{name}.{self.version}.nupkg"
            write_package(self.root / "packages" / f"{package}.{self.version}.nupkg", b"candidate")

    def wait(self, download):
        def sleep(seconds):
            self.assertGreater(seconds, 0)
            self.assertLessEqual(seconds, 15)
            self.now += seconds

        index = {"resources": [{"@type": "PackageBaseAddress/3.0.0", "@id": self.base + "/"}]}
        with mock.patch("check_existing.fetch", return_value=json.dumps(index)) as discover, \
             mock.patch.dict(wait_for_nuget.__globals__, fetch=download), \
             mock.patch("time.monotonic", side_effect=lambda: self.now), \
             mock.patch("time.sleep", side_effect=sleep), mock.patch("builtins.print"):
            wait_for_nuget(self.source, self.root, self.policy)
            discover.assert_called_once_with(self.source, None, 1024 * 1024, timeout=30)

    def test_waits_for_last_exact_download_and_stops_immediately(self):
        last = list(self.urls.values())[-1]
        requests = []

        def download(url, authorization, limit, *, allow_missing, timeout):
            self.assertIsNone(authorization)
            self.assertTrue(allow_missing)
            requests.append(url)
            return None if url == last and self.now < 600 else b"package"

        self.wait(download)
        self.assertEqual(600, self.now)
        self.assertEqual([*self.urls.values(), *([last] * 40)], requests)

    def test_timeout_names_only_missing_versions_and_counts_network_time(self):
        def download(url, authorization, limit, *, allow_missing, timeout):
            if url == self.urls[PACKAGE]:
                return b"package"
            self.assertLessEqual(timeout, 900 - self.now)
            self.now += min(7, timeout)
            return None

        with self.assertRaisesRegex(RuntimeError, "15 minutes") as error:
            self.wait(download)
        self.assertEqual(900, self.now)
        self.assertNotIn(PACKAGE, str(error.exception))
        for package in self.urls:
            if package != PACKAGE:
                self.assertIn(f"{package} {self.version}", str(error.exception))

    def test_retries_transient_errors_but_fails_on_forbidden(self):
        def error(code):
            return urllib.error.HTTPError(self.source, code, "fixture", {}, None)

        self.wait(mock.Mock(side_effect=[error(429), error(503), TimeoutError(), *([b"ok"] * len(self.urls))]))
        self.assertEqual(45, self.now)
        with self.assertRaises(urllib.error.HTTPError):
            self.wait(mock.Mock(side_effect=error(403)))
        self.assertEqual(45, self.now)
