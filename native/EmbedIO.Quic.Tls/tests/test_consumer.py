"""Package consumers must prove native delivery through the core dependency."""
import copy
import importlib.util
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("quic_consumer", Path(__file__).resolve().parents[3] /
                                            "test/EmbedIO.Quic.PackageConsumer/validate.py")
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)

hardened_spec = importlib.util.spec_from_file_location("quic_hardened", Path(__file__).resolve().parents[3] /
                                                     "test/EmbedIO.Quic.PackageConsumer/validate_hardened.py")
hardened_module = importlib.util.module_from_spec(hardened_spec)
hardened_spec.loader.exec_module(hardened_module)


class ConsumerTests(unittest.TestCase):
    def test_runtime_resolves_transitively_from_exact_core(self):
        group = {"EmbedIO-Neo": {"type": "Direct", "resolved": "2.16.0",
                                "dependencies": {"EmbedIO-Neo.Quic.Native": "2.16.0"}},
                 "EmbedIO-Neo.Quic.Native": {"type": "Transitive", "resolved": "2.16.0"}}
        for change in (None, "rid-valid", "rid-direct", "rid-version", "direct", "missing", "version", "core", "edge", "empty"):
            with self.subTest(change=change), tempfile.TemporaryDirectory() as temporary:
                candidate = copy.deepcopy(group)
                if change == "direct":
                    candidate["EmbedIO-Neo.Quic.Native"]["type"] = "Direct"
                elif change == "missing":
                    del candidate["EmbedIO-Neo.Quic.Native"]
                elif change == "version":
                    candidate["EmbedIO-Neo.Quic.Native"]["resolved"] = "2.15.0"
                elif change == "core":
                    candidate["EmbedIO-Neo"]["type"] = "Project"
                elif change == "edge":
                    candidate["EmbedIO-Neo"]["dependencies"] = {}
                lock = Path(temporary) / "packages.lock.json"
                dependencies = {} if change == "empty" else {"net10.0": candidate}
                if change in ("rid-valid", "rid-direct", "rid-version"):
                    runtime = copy.deepcopy(candidate["EmbedIO-Neo.Quic.Native"])
                    if change == "rid-direct":
                        runtime["type"] = "Direct"
                    elif change == "rid-version":
                        runtime["resolved"] = "2.15.0"
                    dependencies["net10.0/linux-x64"] = {"EmbedIO-Neo.Quic.Native": runtime}
                lock.write_text(json.dumps({"dependencies": dependencies}), encoding="utf-8")
                if change in (None, "rid-valid"):
                    module.verify_transitive_runtime(lock, "2.16.0")
                else:
                    with self.assertRaises(RuntimeError):
                        module.verify_transitive_runtime(lock, "2.16.0")

    def test_expected_runtime_inventory_defaults_and_subsets(self):
        rids, complete = module.expected_runtime_inventory("linux-x64")
        self.assertEqual(rids, sorted(module.RIDS))
        self.assertTrue(complete)

        ci_rids = ["linux-x64", "linux-arm64", "linux-musl-x64", "linux-musl-arm64", "osx-arm64"]
        rids, complete = module.expected_runtime_inventory("osx-arm64", expected_rids=ci_rids)
        self.assertEqual(rids, sorted(ci_rids))
        self.assertFalse(complete)

        rids, complete = module.expected_runtime_inventory("linux-x64", preview=True)
        self.assertEqual(rids, ["linux-x64"])
        self.assertFalse(complete)

        with self.assertRaises(RuntimeError):
            module.expected_runtime_inventory("osx-x64", expected_rids=ci_rids)
        with self.assertRaises(RuntimeError):
            module.expected_runtime_inventory("linux-x64", preview=True, expected_rids=ci_rids)
        with self.assertRaises(RuntimeError):
            module.expected_runtime_inventory("linux-x64", expected_rids=["linux-x64", "linux-x64"])

    def test_hardened_sign_strips_existing_file_signatures_and_fails_closed(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            binary = root / "libclrgc.dylib"
            binary.write_bytes(b"macho")
            bundle = root / "Consumer.app"
            bundle.mkdir()
            log = root / "sign.log"

            calls = []
            def fake_run(cmd, **kwargs):
                calls.append(cmd)
                if cmd[:2] == ["codesign", "--remove-signature"]:
                    return subprocess.CompletedProcess(cmd, 0, stdout="")
                return subprocess.CompletedProcess(cmd, 0)

            with patch.object(hardened_module.subprocess, "run", side_effect=fake_run):
                hardened_module.sign(binary, "-", log)
                hardened_module.sign(bundle, "-", log)

            self.assertEqual(calls[0], ["codesign", "--remove-signature", str(binary)])
            self.assertEqual(calls[1], ["codesign", "--force", "--sign", "-", "--timestamp=none", str(binary)])
            # .app bundles are directories and skip --remove-signature.
            self.assertEqual(calls[2], ["codesign", "--force", "--sign", "-", "--timestamp=none", str(bundle)])

            # Unsigned binaries report "not signed at all" and proceed cleanly.
            with patch.object(
                hardened_module.subprocess,
                "run",
                return_value=subprocess.CompletedProcess(["codesign"], 1, stdout="code object is not signed at all\n"),
            ):
                hardened_module.strip_signature(binary, log)

            # Real codesign failures still fail closed.
            with patch.object(
                hardened_module.subprocess,
                "run",
                return_value=subprocess.CompletedProcess(["codesign"], 1, stdout="permission denied\n"),
            ):
                with self.assertRaises(subprocess.CalledProcessError):
                    hardened_module.strip_signature(binary, log)


if __name__ == "__main__":
    unittest.main()
