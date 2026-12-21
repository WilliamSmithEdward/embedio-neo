"""Unit tests for deterministic fixture-balanced EmbedIO.Tests sharding."""
from __future__ import annotations

from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from run_test_shard import (
    OPENAPI_CLASS_FILES,
    assign_balanced_shards,
    build_filter_expression,
    clean_class_key,
    expected_openapi_files,
    group_tests_by_class,
    select_classes,
    write_response_file,
)


def make_test(namespace: str, type_name: str, method: str, uid: str | None = None) -> dict:
    full_uid = uid or f"{namespace}.{type_name}.{method}"
    return {
        "uid": full_uid,
        "displayName": method,
        "type": {
            "namespace": namespace,
            "typeName": type_name,
            "methodName": method,
        },
    }


class TestRunTestShard(unittest.TestCase):
    def test_clean_class_key_handles_ordinary_nested_and_custom_display_names(self):
        self.assertEqual(
            clean_class_key(make_test("EmbedIO.Tests", "Adler32Test", "Checks")),
            "EmbedIO.Tests.Adler32Test",
        )
        self.assertEqual(
            clean_class_key(make_test("EmbedIO.Tests", "FileModuleTest+GetFiles", "Gets")),
            "EmbedIO.Tests.FileModuleTest+GetFiles",
        )
        self.assertEqual(
            clean_class_key(
                make_test(
                    "EmbedIO.Tests.Issues.Issue138_GeneratedBinding",
                    "POST /api/form s=x&alias=1",
                    "GeneratedBindingMatchesReflection",
                    uid="EmbedIO.Tests.Issues.Issue138_GeneratedBinding.POST /api/form s=x&alias=1",
                )
            ),
            "EmbedIO.Tests.Issues.Issue138_GeneratedBinding",
        )

    def test_shards_are_disjoint_exhaustive_and_balanced(self):
        tests = []
        counts = [140, 130, 120, 90, 50, 25, 10, 5, 2, 1]
        for idx, count in enumerate(counts):
            for case in range(count):
                tests.append(make_test("EmbedIO.Tests", f"Fixture{idx:02d}Test", f"Case{case}"))
        grouped = group_tests_by_class(tests)

        for total in (1, 2, 3, 4):
            buckets = assign_balanced_shards(grouped, total)
            self.assertEqual(len(buckets), total)
            flattened = [key for bucket in buckets for key in bucket]
            self.assertEqual(len(flattened), len(grouped))
            self.assertEqual(set(flattened), set(grouped.keys()))
            shard_totals = [sum(len(grouped[key]) for key in bucket) for bucket in buckets]
            self.assertEqual(sum(shard_totals), len(tests))
            if total == 4:
                self.assertLessEqual(max(shard_totals) - min(shard_totals), 10)

    def test_cross_matching_prefix_fails_closed(self):
        tests = [
            make_test("EmbedIO.Tests", "Alpha", "Run"),
            make_test(
                "EmbedIO.Tests",
                "Beta",
                "Run",
                uid="EmbedIO.Tests.Beta.EmbedIO.Tests.Alpha.Nested",
            ),
        ]
        with self.assertRaises(ValueError):
            group_tests_by_class(tests)

    def test_macos_pr_profile_selects_platform_sensitive_fixtures(self):
        tests = [
            make_test("EmbedIO.Tests", "Http3ListenerTest", "Serves"),
            make_test("EmbedIO.Tests", "WebTransportCoreTest", "Sends"),
            make_test("EmbedIO.Tests", "WebSocketModuleTest", "Echoes"),
            make_test("EmbedIO.Tests", "FileModuleTest+GetFiles", "Reads"),
            make_test("EmbedIO.Tests.Issues", "Issue38_MacAcceptReset", "Survives"),
            make_test("EmbedIO.Tests", "Adler32Test", "Hashes"),
        ]
        grouped = group_tests_by_class(tests)
        selected, count = select_classes(grouped, mode="macos-pr")
        self.assertEqual(count, 5)
        self.assertNotIn("EmbedIO.Tests.Adler32Test", selected)
        self.assertIn("EmbedIO.Tests.Http3ListenerTest", selected)
        self.assertIn("EmbedIO.Tests.Issues.Issue38_MacAcceptReset", selected)

    def test_openapi_documents_are_covered_exactly_once_across_shards(self):
        tests = [
            make_test("EmbedIO.Tests", "HttpResultsTest", "Errors"),
            make_test("EmbedIO.Tests.Issues", "Issue139_OpenApi", "People"),
            make_test("EmbedIO.Tests.Issues", "Issue139_OpenApiSecurity", "Security"),
            make_test("EmbedIO.Tests", "MinimalEndpointsTest", "Minimal"),
            make_test("EmbedIO.Tests", "TypedRequestBindingTest", "Binding"),
            make_test("EmbedIO.Tests", "Adler32Test", "Hashes"),
        ]
        grouped = group_tests_by_class(tests)
        seen: list[str] = []
        for shard in range(1, 5):
            selected, _ = select_classes(grouped, mode="shard", shard=shard, total=4)
            seen.extend(expected_openapi_files(selected))
        all_expected = sorted(name for names in OPENAPI_CLASS_FILES.values() for name in names)
        self.assertEqual(sorted(seen), all_expected)
        self.assertEqual(len(seen), 7)

    def test_write_response_file_contains_exact_flags(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            rsp = root / "shard.rsp"
            expr = build_filter_expression(["EmbedIO.Tests.A", "EmbedIO.Tests.B"])
            write_response_file(
                rsp,
                filter_expr=expr,
                results_dir=root / "out",
                timeout="8m",
                minimum_expected=42,
                coverlet=True,
                trx_filename="shard1.trx",
            )
            lines = rsp.read_text(encoding="utf-8").splitlines()
            self.assertEqual(lines[0], "--filter")
            self.assertEqual(lines[1], "FullyQualifiedName~EmbedIO.Tests.A.|FullyQualifiedName~EmbedIO.Tests.B.")
            self.assertIn("--coverlet", lines)
            self.assertIn("--minimum-expected-tests", lines)
            self.assertIn("42", lines)
            self.assertIn("shard1.trx", lines)


if __name__ == "__main__":
    unittest.main()
