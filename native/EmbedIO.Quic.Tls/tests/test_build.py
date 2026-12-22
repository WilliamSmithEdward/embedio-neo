"""Exercise the build archive, download retry, and cache verification trust boundaries."""
import contextlib
import importlib.util
import io
import json
import os
from pathlib import Path
import subprocess
import tarfile
import tempfile
import unittest
from unittest import mock

SOURCE_DIR = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("native_build", SOURCE_DIR / "build.py")
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


class ArchiveTests(unittest.TestCase):
    def archive(self, folder, name, kind=tarfile.REGTYPE, link=""):
        archive = folder / "source.tar.gz"
        item = tarfile.TarInfo(name)
        item.type, item.linkname, item.mode = kind, link, 0o7777
        contents = b"source"
        item.size = len(contents) if kind == tarfile.REGTYPE else 0
        with tarfile.open(archive, "w:gz") as bundle:
            bundle.addfile(item, io.BytesIO(contents) if item.size else None)
        return archive

    def test_regular_source_file_and_permissions(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            work = root / "work"
            work.mkdir()
            archive = self.archive(root, "openssl-3.5.9/sub/Configure")
            module.extract_source(archive, work)
            result = work / "openssl-3.5.9/sub/Configure"
            self.assertEqual(result.read_bytes(), b"source")
            if os.name != "nt":
                self.assertEqual(result.stat().st_mode & 0o7777, 0o755)

    def test_rejects_paths_links_and_special_files(self):
        cases = [("../outside", tarfile.REGTYPE, ""), ("/absolute", tarfile.REGTYPE, ""),
                 ("wrong-root/file", tarfile.REGTYPE, ""),
                 ("openssl-3.5.9/../../outside", tarfile.REGTYPE, ""),
                 ("openssl-3.5.9/link", tarfile.SYMTYPE, "../outside"),
                 ("openssl-3.5.9/link", tarfile.LNKTYPE, "../outside"),
                 ("openssl-3.5.9/device", tarfile.CHRTYPE, "")]
        for name, kind, link in cases:
            with self.subTest(name=name, kind=kind), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                sentinel = root / "outside"
                sentinel.write_bytes(b"unchanged")
                work = root / "work"
                work.mkdir()
                with self.assertRaises(RuntimeError):
                    module.extract_source(self.archive(root, name, kind, link), work)
                self.assertEqual(sentinel.read_bytes(), b"unchanged")
                self.assertEqual(list(work.iterdir()), [])


class DownloadAndLoggingTests(unittest.TestCase):
    def test_download_command_stays_compatible_with_baseline_curl(self):
        command = module.download_command(Path("/tmp/openssl.tar.gz"))
        self.assertIn("--fail", command)
        self.assertIn("--show-error", command)
        self.assertIn("--retry", command)
        self.assertIn("--retry-delay", command)
        self.assertIn("--retry-max-time", command)
        self.assertNotIn("--retry-all-errors", command)
        self.assertEqual(command[-1], module.URL)

    def test_download_retries_transient_http_errors_and_clears_partial_file(self):
        with tempfile.TemporaryDirectory() as temporary:
            work = Path(temporary)
            archive = work / f"openssl-{module.VERSION}.tar.gz"
            sleeps = []
            calls = 0

            def fake_run(command, cwd, stdout, stderr, check):
                nonlocal calls
                calls += 1
                if calls < 3:
                    archive.write_bytes(b"partial")
                    stdout.write(b"curl: (22) The requested URL returned error: 503\n")
                    return subprocess.CompletedProcess(command, 22)
                self.assertFalse(archive.exists())
                archive.write_bytes(b"complete")
                return subprocess.CompletedProcess(command, 0)

            stderr_buf = io.StringIO()
            with mock.patch.object(module.subprocess, "run", side_effect=fake_run), contextlib.redirect_stderr(stderr_buf):
                command = module.download_archive(archive, work, sleep=sleeps.append)
            self.assertEqual(command[-1], module.URL)
            self.assertEqual(calls, 3)
            self.assertEqual(sleeps, [3, 6])
            self.assertEqual(archive.read_bytes(), b"complete")
            self.assertIn("retrying in 3s", stderr_buf.getvalue())

    def test_download_exhaustion_emits_log_tail_to_stderr(self):
        with tempfile.TemporaryDirectory() as temporary:
            work = Path(temporary)
            archive = work / f"openssl-{module.VERSION}.tar.gz"
            sleeps = []

            def fake_run(command, cwd, stdout, stderr, check):
                stdout.write(b"curl: (22) The requested URL returned error: 429\n")
                return subprocess.CompletedProcess(command, 22)

            stderr_buf = io.StringIO()
            with mock.patch.object(module.subprocess, "run", side_effect=fake_run), contextlib.redirect_stderr(stderr_buf):
                with self.assertRaises(subprocess.CalledProcessError) as ctx:
                    module.download_archive(archive, work, sleep=sleeps.append)
            self.assertEqual(ctx.exception.returncode, 22)
            self.assertEqual(sleeps, list(module.DOWNLOAD_RETRY_DELAYS))
            text = stderr_buf.getvalue()
            self.assertIn("--- download.log (tail) ---", text)
            self.assertIn("returned error: 429", text)

    def test_run_logged_emits_log_tail_on_failure(self):
        with tempfile.TemporaryDirectory() as temporary:
            work = Path(temporary)
            log_path = work / "link.log"

            def fake_run(command, cwd, stdout, stderr, check):
                stdout.write(b"ld: undefined reference to symbol\n")
                raise subprocess.CalledProcessError(1, command)

            stderr_buf = io.StringIO()
            with mock.patch.object(module.subprocess, "run", side_effect=fake_run), contextlib.redirect_stderr(stderr_buf):
                with self.assertRaises(subprocess.CalledProcessError):
                    module.run_logged(["cc"], log_path, "link", work)
            self.assertIn("--- link.log (tail) ---", stderr_buf.getvalue())
            self.assertIn("undefined reference to symbol", stderr_buf.getvalue())


class VerifyCachedTests(unittest.TestCase):
    def make_cached_output(self, root, system="Linux", machine="x86_64"):
        output = root / "cached"
        output.mkdir()
        lib_name = "libembedio_quic_tls.dylib" if system == "Darwin" else "libembedio_quic_tls.so"
        lib_bytes = b"\x7fELFfake-native-library"
        (output / lib_name).write_bytes(lib_bytes)
        license_bytes = (SOURCE_DIR / "OpenSSL-LICENSE.txt").read_bytes()
        (output / "OpenSSL-LICENSE.txt").write_bytes(license_bytes)
        audit_data = {
            "schemaVersion": 1,
            "format": "Mach-O" if system == "Darwin" else "ELF64",
            "runtimeIdentifier": "osx-arm64" if system == "Darwin" else "linux-x64",
            "librarySha256": module.digest_bytes(lib_bytes),
        }
        audit_bytes = (json.dumps(audit_data, indent=2) + "\n").encode("utf-8")
        (output / "binary-audit.json").write_bytes(audit_bytes)
        receipt = {
            "opensslVersion": module.VERSION,
            "opensslArchiveSha256": module.SHA256,
            "upstreamUrl": module.URL,
            "host": {"system": system, "architecture": machine, "platform": "test"},
            "configure": ["linux-x86_64", "no-shared", "no-quic", "no-tests", "no-apps", "no-docs",
                          "no-autoload-config", "no-dso", "no-module", "-fPIC"],
            "commands": [],
            "nativeSourceHashes": {name: module.digest(SOURCE_DIR / name) for name in module.SOURCES},
            "binaryAudit": audit_data,
            "outputs": {
                lib_name: module.digest_bytes(lib_bytes),
                "binary-audit.json": module.digest_bytes(audit_bytes),
                "OpenSSL-LICENSE.txt": module.digest_bytes(license_bytes),
            },
        }
        (output / "build-receipt.json").write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")
        return output, audit_data

    def test_accepts_valid_source_matched_cache(self):
        with tempfile.TemporaryDirectory() as temporary:
            output, audit_data = self.make_cached_output(Path(temporary))
            with mock.patch.object(module.platform, "system", return_value="Linux"), \
                 mock.patch.object(module.platform, "machine", return_value="x86_64"):
                result = module.verify_cached(output, SOURCE_DIR, inspector=lambda _lib, _rid: dict(audit_data))
            self.assertTrue(result["cached"])
            self.assertEqual(result["sha256"], audit_data["librarySha256"])

    def test_rejects_tampered_source_hash_foreign_file_host_or_live_audit(self):
        mutations = [
            "foreign-file",
            "wrong-host",
            "wrong-source-hash",
            "wrong-openssl-sha",
            "missing-no-quic",
            "tampered-library",
            "tampered-license",
            "live-audit-mismatch",
        ]
        for case in mutations:
            with self.subTest(case=case), tempfile.TemporaryDirectory() as temporary:
                output, audit_data = self.make_cached_output(Path(temporary))
                inspector = lambda _lib, _rid: dict(audit_data)
                if case == "foreign-file":
                    (output / "extra.txt").write_text("foreign", encoding="utf-8")
                elif case == "wrong-host":
                    receipt = json.loads((output / "build-receipt.json").read_text(encoding="utf-8"))
                    receipt["host"]["architecture"] = "aarch64"
                    (output / "build-receipt.json").write_text(json.dumps(receipt), encoding="utf-8")
                elif case == "wrong-source-hash":
                    receipt = json.loads((output / "build-receipt.json").read_text(encoding="utf-8"))
                    receipt["nativeSourceHashes"]["native.c"] = "0" * 64
                    (output / "build-receipt.json").write_text(json.dumps(receipt), encoding="utf-8")
                elif case == "wrong-openssl-sha":
                    receipt = json.loads((output / "build-receipt.json").read_text(encoding="utf-8"))
                    receipt["opensslArchiveSha256"] = "0" * 64
                    (output / "build-receipt.json").write_text(json.dumps(receipt), encoding="utf-8")
                elif case == "missing-no-quic":
                    receipt = json.loads((output / "build-receipt.json").read_text(encoding="utf-8"))
                    receipt["configure"].remove("no-quic")
                    (output / "build-receipt.json").write_text(json.dumps(receipt), encoding="utf-8")
                elif case == "tampered-library":
                    (output / "libembedio_quic_tls.so").write_bytes(b"\x7fELFmodified")
                elif case == "tampered-license":
                    (output / "OpenSSL-LICENSE.txt").write_bytes(b"modified")
                elif case == "live-audit-mismatch":
                    inspector = lambda _lib, _rid: {**audit_data, "runtimeIdentifier": "linux-arm64"}
                with mock.patch.object(module.platform, "system", return_value="Linux"), \
                     mock.patch.object(module.platform, "machine", return_value="x86_64"):
                    with self.assertRaises(RuntimeError):
                        module.verify_cached(output, SOURCE_DIR, inspector=inspector)


if __name__ == "__main__":
    unittest.main()
