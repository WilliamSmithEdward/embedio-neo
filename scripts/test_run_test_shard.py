"""Unit tests for deterministic duration-weighted EmbedIO.Tests sharding."""
from __future__ import annotations

from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from run_test_shard import (
    OPENAPI_CLASS_FILES,
    FilterTerm,
    ShardUnit,
    assign_balanced_shards,
    build_filter_expression,
    build_shard_units,
    clean_class_key,
    expected_openapi_files,
    group_tests_by_class,
    select_classes,
    select_shard,
    verify_trx_counters,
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

    def test_http3_listener_test_splits_into_disjoint_method_slices(self):
        tests = [
            make_test(
                "EmbedIO.Tests",
                "Http3ListenerTest",
                "GracefulListenerDrainCanAbortUnfinishedResponses",
                uid="EmbedIO.Tests.Http3ListenerTest.GracefulListenerDrainCanAbortUnfinishedResponses(True)",
            ),
            make_test(
                "EmbedIO.Tests",
                "Http3ListenerTest",
                "GracefulListenerDrainCanAbortUnfinishedResponses",
                uid="EmbedIO.Tests.Http3ListenerTest.GracefulListenerDrainCanAbortUnfinishedResponses(False)",
            ),
            # Prefix-colliding method names: exact '=' vs parameterized '(' must stay disjoint.
            make_test("EmbedIO.Tests", "Http3ListenerTest", "Drain"),
            make_test(
                "EmbedIO.Tests",
                "Http3ListenerTest",
                "DrainAll",
                uid="EmbedIO.Tests.Http3ListenerTest.DrainAll(1)",
            ),
            make_test("EmbedIO.Tests", "Http3ListenerTest", "Rebinds"),
            make_test("EmbedIO.Tests", "Http3ListenerTest", "Echoes"),
            make_test("EmbedIO.Tests", "Adler32Test", "Hashes"),
        ]
        grouped = group_tests_by_class(tests)
        units = build_shard_units(grouped, total=4)
        h3_units = [u for u in units if u.class_key == "EmbedIO.Tests.Http3ListenerTest"]
        self.assertEqual(len(h3_units), 3)
        self.assertEqual(sum(u.test_count for u in h3_units), 6)

        all_uids = [t["uid"] for t in tests]
        matched_by_unit = []
        for unit in units:
            matched = [u for u in all_uids if any(term.matches(u) for term in unit.terms)]
            self.assertEqual(len(matched), unit.test_count)
            matched_by_unit.extend(matched)
        self.assertEqual(sorted(matched_by_unit), sorted(all_uids))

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

    def test_macos_pr_profile_supports_single_and_sharded_selection(self):
        tests = [
            make_test("EmbedIO.Tests", "Http3ListenerTest", "ServesA"),
            make_test("EmbedIO.Tests", "Http3ListenerTest", "ServesB"),
            make_test("EmbedIO.Tests", "Http3ListenerTest", "ServesC"),
            make_test("EmbedIO.Tests", "WebTransportCoreTest", "Sends"),
            make_test("EmbedIO.Tests", "WebSocketModuleTest", "Echoes"),
            make_test("EmbedIO.Tests", "FileModuleTest+GetFiles", "Reads"),
            make_test("EmbedIO.Tests.Issues", "Issue38_MacAcceptReset", "Survives"),
            make_test("EmbedIO.Tests", "Adler32Test", "Hashes"),
        ]
        grouped = group_tests_by_class(tests)
        selected, count = select_classes(grouped, mode="macos-pr")
        self.assertEqual(count, 7)
        self.assertNotIn("EmbedIO.Tests.Adler32Test", selected)
        self.assertIn("EmbedIO.Tests.Http3ListenerTest", selected)
        self.assertIn("EmbedIO.Tests.Issues.Issue38_MacAcceptReset", selected)

        total_sharded = 0
        seen_terms: list[FilterTerm] = []
        for shard in (1, 2, 3):
            units, _, shard_count = select_shard(grouped, mode="macos-pr", shard=shard, total=3)
            total_sharded += shard_count
            for unit in units:
                seen_terms.extend(unit.terms)
        self.assertEqual(total_sharded, 7)
        self.assertEqual(len(seen_terms), len(set(seen_terms)))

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

    def test_verify_trx_counters_enforces_exact_total_zero_failures_and_skip_budget(self):
        with TemporaryDirectory() as directory:
            trx = Path(directory) / "shard.trx"
            trx.write_text(
                '<TestRun><ResultSummary outcome="Completed">'
                '<Counters total="960" executed="957" passed="957" failed="0" error="0" '
                'timeout="0" aborted="0" inconclusive="0" notRunnable="0" notExecuted="3" />'
                "</ResultSummary></TestRun>",
                encoding="utf-8",
            )
            counters = verify_trx_counters(trx, expected_total=960, max_skipped=10)
            self.assertEqual(counters["passed"], 957)

            with self.assertRaises(RuntimeError):
                verify_trx_counters(trx, expected_total=961, max_skipped=10)
            with self.assertRaises(RuntimeError):
                verify_trx_counters(trx, expected_total=960, max_skipped=2)

            trx.write_text(
                '<TestRun><ResultSummary outcome="Failed">'
                '<Counters total="960" executed="960" passed="959" failed="1" />'
                "</ResultSummary></TestRun>",
                encoding="utf-8",
            )
            with self.assertRaises(RuntimeError):
                verify_trx_counters(trx, expected_total=960, max_skipped=10)

    def test_write_response_file_contains_exact_flags(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            rsp = root / "shard.rsp"
            units = [
                ShardUnit("A", "EmbedIO.Tests.A", (FilterTerm("~", "EmbedIO.Tests.A."),), 10, 1.0),
                ShardUnit("B", "EmbedIO.Tests.B", (FilterTerm("=", "EmbedIO.Tests.B.One"),), 1, 0.5),
            ]
            expr = build_filter_expression(units)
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
            self.assertEqual(lines[1], "FullyQualifiedName~EmbedIO.Tests.A.|FullyQualifiedName=EmbedIO.Tests.B.One")
            self.assertIn("--coverlet", lines)
            self.assertIn("--minimum-expected-tests", lines)
            self.assertIn("42", lines)
            self.assertIn("shard1.trx", lines)


if __name__ == "__main__":
    unittest.main()
