"""Deterministic duration-weighted test sharding and profile execution for EmbedIO.Tests."""
from __future__ import annotations

import argparse
from dataclasses import dataclass
import json
import os
from pathlib import Path
import re
import subprocess
import sys

CLASS_SEGMENT = re.compile(r"^[A-Za-z_][A-Za-z0-9_+`]*$")
METHOD_SEGMENT = re.compile(r"^[A-Za-z_][A-Za-z0-9_]*$")

# NUnit3TestAdapter falls back to running the entire assembly (and post-filtering
# results) when a VSTest filter selects too many test cases (~2000) or clauses (~100).
# Keep per-shard packing well under these thresholds whenever shard count allows.
MAX_PREFILTER_CLAUSES = 92
MAX_PREFILTER_TESTS = 1850

# Exact mapping from the five OpenAPI-generating test classes to the seven JSON
# documents independently validated by openapi-spec-validator in CI.
OPENAPI_CLASS_FILES: dict[str, tuple[str, ...]] = {
    "EmbedIO.Tests.HttpResultsTest": ("typed-errors.json",),
    "EmbedIO.Tests.Issues.Issue139_OpenApi": ("people.json", "values.json"),
    "EmbedIO.Tests.Issues.Issue139_OpenApiSecurity": ("declared.json", "security.json"),
    "EmbedIO.Tests.MinimalEndpointsTest": ("minimal-endpoints.json",),
    "EmbedIO.Tests.TypedRequestBindingTest": ("typed-binding.json",),
}

# macOS pull-request targeted profile: exercises every macOS-sensitive transport,
# TLS/QUIC/HTTP3/WebTransport/WebSocket, socket/accept-reset, filesystem, CLI,
# and constrained-ZIP test fixture while main pushes run the full sharded suite.
MACOS_PR_PATTERN = re.compile(
    r"Http3|Quic|WebTransport|ExtendedConnect|WebSocket|Tls|Https|Certificate|Ssl|"
    r"HttpTunnel|Mac|DirectoryBrowser|FileModule|CliTest|ZipConcurrency|DirectDispatch|"
    r"AcceptReset|IncompleteAndDisconnected|Issue404|Issue407|Issue556|Issue491|Issue38"
)

# Very large, slow fixture classes split across shards at method granularity so
# no single shard becomes a 2+ minute straggler.
SPLIT_BY_METHOD_CLASSES: frozenset[str] = frozenset({
    "EmbedIO.Tests.Http3ListenerTest",
})

# Empirical max(ubuntu, windows) fixture runtimes in seconds from CI TRX runs,
# used solely for Longest-Processing-Time bin packing (never affects test selection).
CLASS_WEIGHT_SECONDS: dict[str, float] = {
    "EmbedIO.Tests.Http3QuicTest": 36.0,
    "EmbedIO.Tests.HttpApplicationLifecycleAuditTest": 34.5,
    "EmbedIO.Tests.Issues.Issue136_RequestLimits": 34.0,
    "EmbedIO.Tests.Http1IdleClosureTest": 32.0,
    "EmbedIO.Tests.Issues.Issue595_TwoServers": 30.5,
    "EmbedIO.Tests.ListenerAdmissionConcurrencyTest": 20.0,
    "EmbedIO.Tests.Issues.Issue141_RateLimiting": 19.5,
    "EmbedIO.Tests.Issues.Issue574_LargeResponses": 13.5,
    "EmbedIO.Tests.Issues.Issue148_TlsPolicy": 13.0,
    "EmbedIO.Tests.ManagedConnectionDrainTest": 12.6,
    "EmbedIO.Tests.WebSocketCloseAndKeepAliveTest": 12.5,
    "EmbedIO.Tests.Issues.Issue148_CertificateRotation": 9.5,
    "EmbedIO.Tests.HttpConformanceFindingsTest": 9.0,
    "EmbedIO.Tests.Issues.Issue280_WebSocketDrain": 8.5,
    "EmbedIO.Tests.ExtendedConnectAcceptanceTest": 7.5,
    "EmbedIO.Tests.Http1RejectionLifetimeTest": 7.2,
    "EmbedIO.Tests.Http2InteroperabilityTest": 7.0,
    "EmbedIO.Tests.JsonStreamingTest": 6.8,
    "EmbedIO.Tests.DirectDispatchTest": 5.8,
    "EmbedIO.Tests.MultiplexedRequestModelTest": 5.6,
    "EmbedIO.Tests.ListenerBoundaryRegressionTest": 5.6,
    "EmbedIO.Tests.Http3ListenerRestartTest": 5.4,
    "EmbedIO.Tests.DefaultUnhandledExceptionWireTest": 4.6,
    "EmbedIO.Tests.HttpTunnelLifetimeTest": 4.4,
    "EmbedIO.Tests.Issues.Issue407_ResponseTiming": 4.2,
    "EmbedIO.Tests.SharedEndpointTlsPolicyWireTest": 4.2,
    "EmbedIO.Tests.Issues.Issue129_Customization": 4.1,
    "EmbedIO.Tests.Issues.Issue38_MacAcceptReset": 3.8,
    "EmbedIO.Tests.Issues.Issue457_ProxyDisconnects": 3.7,
}

METHOD_WEIGHT_SECONDS: dict[str, float] = {
    "EmbedIO.Tests.Http3ListenerTest.GracefulListenerDrainCanAbortUnfinishedResponses": 32.0,
    "EmbedIO.Tests.Http3ListenerTest.BidirectionalStreamsMissingTheirHeaderAreRejected": 9.5,
    "EmbedIO.Tests.Http3ListenerTest.UnidirectionalStreamsMissingTheirHeaderAreRefused": 7.3,
    "EmbedIO.Tests.Http3ListenerTest.HeadersInsideTheDeadlineAndIdleConnectionsAreServed": 6.2,
    "EmbedIO.Tests.Http3ListenerTest.Http3SuccessfulOutputRequiresExplicitAcceptance": 4.6,
    "EmbedIO.Tests.Http3ListenerTest.ServedListenerRebindsItsEndpointImmediately": 3.5,
}

TRX_COUNTERS_RE = re.compile(r"<Counters\b([^>]*)/>")
XML_ATTR_RE = re.compile(r'\b([A-Za-z_][A-Za-z0-9_]*)="([^"]*)"')


@dataclass(frozen=True)
class FilterTerm:
    operator: str  # "~" (contains) or "=" (exact)
    value: str

    def matches(self, uid: str) -> bool:
        if self.operator == "=":
            return uid == self.value
        return self.value in uid

    def render(self) -> str:
        return f"FullyQualifiedName{self.operator}{self.value}"


@dataclass(frozen=True)
class ShardUnit:
    unit_id: str
    class_key: str
    terms: tuple[FilterTerm, ...]
    test_count: int
    weight_seconds: float


def clean_class_key(test: dict) -> str:
    """Return the exact dotted fixture class key for a discovered MTP test node."""
    type_info = test.get("type") or {}
    namespace = (type_info.get("namespace") or "").strip()
    type_name = (type_info.get("typeName") or "").strip()
    full = f"{namespace}.{type_name}" if namespace else type_name
    parts: list[str] = []
    for segment in full.split("."):
        if CLASS_SEGMENT.match(segment):
            parts.append(segment)
        else:
            break
    if not parts:
        raise ValueError(f"Could not extract clean fixture class name from test: {test.get('uid')!r}")
    return ".".join(parts)


def group_tests_by_class(tests: list[dict]) -> dict[str, list[dict]]:
    """Group discovered tests by fixture class and verify prefix filter disjointness."""
    if not tests:
        raise ValueError("No tests were discovered in the test assembly.")

    grouped: dict[str, list[dict]] = {}
    for test in tests:
        uid = test.get("uid")
        if not isinstance(uid, str) or not uid:
            raise ValueError(f"Discovered test is missing a valid uid: {test!r}")
        key = clean_class_key(test)
        prefix = key + "."
        if not uid.startswith(prefix):
            raise ValueError(f"Test uid {uid!r} does not start with class prefix {prefix!r}")
        grouped.setdefault(key, []).append(test)

    # FullyQualifiedName~<class>. is a substring filter in NUnit3TestAdapter.
    # Verify no class key prefix matches any test belonging to a different class.
    prefixes = [(key, key + ".") for key in sorted(grouped)]
    for key, class_tests in grouped.items():
        for other_key, other_prefix in prefixes:
            if other_key == key:
                continue
            for test in class_tests:
                if other_prefix in test["uid"]:
                    raise ValueError(
                        f"Class filter prefix {other_prefix!r} cross-matches test "
                        f"{test['uid']!r} belonging to class {key!r}"
                    )

    return grouped


def _split_class_by_method(
    class_key: str,
    class_tests: list[dict],
    slice_count: int,
) -> list[ShardUnit]:
    """Split a large fixture class into disjoint method-level ShardUnits."""
    prefix = class_key + "."
    by_method: dict[str, list[dict]] = {}
    for test in class_tests:
        rest = test["uid"].removeprefix(prefix)
        method = rest.split("(", 1)[0]
        if not METHOD_SEGMENT.match(method):
            raise ValueError(f"Cannot split non-identifier method {method!r} in {class_key!r}")
        by_method.setdefault(method, []).append(test)

    if len(by_method) < slice_count:
        slice_count = max(1, len(by_method))

    method_terms: dict[str, FilterTerm] = {}
    all_uids = [t["uid"] for t in class_tests]
    for method, method_tests in sorted(by_method.items()):
        own_uids = {t["uid"] for t in method_tests}
        other_uids = [u for u in all_uids if u not in own_uids]
        base = f"{class_key}.{method}"
        candidates: list[FilterTerm] = [FilterTerm("~", base)]
        if all("(" in u for u in own_uids):
            candidates.append(FilterTerm("~", base + "("))
        if own_uids == {base}:
            candidates.append(FilterTerm("=", base))

        chosen: FilterTerm | None = None
        for candidate in candidates:
            if all(candidate.matches(u) for u in own_uids) and not any(
                candidate.matches(u) for u in other_uids
            ):
                chosen = candidate
                break
        if chosen is None:
            raise ValueError(
                f"Could not construct disjoint method filter for {base!r} in {class_key!r}"
            )
        method_terms[method] = chosen

    def method_weight(method: str) -> float:
        full_name = f"{class_key}.{method}"
        if full_name in METHOD_WEIGHT_SECONDS:
            return METHOD_WEIGHT_SECONDS[full_name]
        return max(0.5, 0.4 * len(by_method[method]))

    ordered = sorted(
        by_method.keys(),
        key=lambda m: (-method_weight(m), -len(by_method[m]), m),
    )
    buckets: list[list[str]] = [[] for _ in range(slice_count)]
    weights = [0.0] * slice_count
    counts = [0] * slice_count
    for method in ordered:
        idx = min(range(slice_count), key=lambda i: (weights[i], counts[i], i))
        buckets[idx].append(method)
        weights[idx] += method_weight(method)
        counts[idx] += len(by_method[method])

    units: list[ShardUnit] = []
    for idx, methods in enumerate(buckets):
        sorted_methods = sorted(methods)
        terms = tuple(method_terms[m] for m in sorted_methods)
        test_count = sum(len(by_method[m]) for m in sorted_methods)
        units.append(
            ShardUnit(
                unit_id=f"{class_key}#slice-{idx + 1}-of-{slice_count}",
                class_key=class_key,
                terms=terms,
                test_count=test_count,
                weight_seconds=weights[idx],
            )
        )
    return units


def build_shard_units(grouped: dict[str, list[dict]], total: int) -> list[ShardUnit]:
    """Convert class groups into schedulable ShardUnits, splitting huge fixtures."""
    units: list[ShardUnit] = []
    for class_key in sorted(grouped):
        class_tests = grouped[class_key]
        if total >= 2 and class_key in SPLIT_BY_METHOD_CLASSES and len(class_tests) >= 2:
            units.extend(_split_class_by_method(class_key, class_tests, min(total, 3)))
        else:
            weight = CLASS_WEIGHT_SECONDS.get(class_key, max(0.15, 0.04 * len(class_tests)))
            units.append(
                ShardUnit(
                    unit_id=class_key,
                    class_key=class_key,
                    terms=(FilterTerm("~", class_key + "."),),
                    test_count=len(class_tests),
                    weight_seconds=weight,
                )
            )
    return units


def assign_balanced_units(units: list[ShardUnit], total: int) -> list[list[ShardUnit]]:
    """Deterministically pack units across `total` shards by estimated runtime."""
    if total < 1:
        raise ValueError(f"Shard total must be >= 1; got {total}")
    ordered = sorted(units, key=lambda u: (-u.weight_seconds, -u.test_count, u.unit_id))
    buckets: list[list[ShardUnit]] = [[] for _ in range(total)]
    weights = [0.0] * total
    counts = [0] * total
    clauses = [0] * total
    for unit in ordered:
        term_count = len(unit.terms)
        candidates = [
            i
            for i in range(total)
            if clauses[i] + term_count <= MAX_PREFILTER_CLAUSES
            and counts[i] + unit.test_count <= MAX_PREFILTER_TESTS
        ]
        if not candidates:
            candidates = [
                i for i in range(total) if clauses[i] + term_count <= MAX_PREFILTER_CLAUSES
            ]
        if not candidates:
            candidates = list(range(total))
        target = min(candidates, key=lambda i: (weights[i], counts[i], clauses[i], i))
        buckets[target].append(unit)
        weights[target] += unit.weight_seconds
        counts[target] += unit.test_count
        clauses[target] += term_count
    return [sorted(bucket, key=lambda u: u.unit_id) for bucket in buckets]


def assign_balanced_shards(grouped: dict[str, list[dict]], total: int) -> list[list[str]]:
    """Compatibility helper returning class-only balanced shards."""
    if total < 1:
        raise ValueError(f"Shard total must be >= 1; got {total}")
    ordered = sorted(grouped.items(), key=lambda item: (-len(item[1]), item[0]))
    buckets: list[list[str]] = [[] for _ in range(total)]
    counts = [0] * total
    for class_key, class_tests in ordered:
        target = min(range(total), key=lambda idx: (counts[idx], idx))
        buckets[target].append(class_key)
        counts[target] += len(class_tests)
    return [sorted(bucket) for bucket in buckets]


def select_shard(
    grouped: dict[str, list[dict]],
    *,
    mode: str,
    shard: int | None = None,
    total: int | None = None,
) -> tuple[list[ShardUnit], list[str], int]:
    """Select exact ShardUnits, touched class keys, and expected test count."""
    if mode == "shard":
        subset = grouped
        if shard is None or total is None or shard < 1 or shard > total:
            raise ValueError(f"Invalid shard specification: {shard}/{total}")
    elif mode == "macos-pr":
        subset = {key: tests for key, tests in grouped.items() if MACOS_PR_PATTERN.search(key)}
        if not subset:
            raise ValueError("Selection mode 'macos-pr' produced zero test classes.")
        if shard is None and total is None:
            shard, total = 1, 1
        elif shard is None or total is None or shard < 1 or shard > total:
            raise ValueError(f"Invalid shard specification for macos-pr: {shard}/{total}")
    else:
        raise ValueError(f"Unknown selection mode: {mode!r}")

    units = build_shard_units(subset, total)
    buckets = assign_balanced_units(units, total)
    selected_units = buckets[shard - 1]
    if not selected_units:
        raise ValueError(f"Selection {mode} {shard}/{total} produced zero test units.")
    selected_classes = sorted({unit.class_key for unit in selected_units})
    expected = sum(unit.test_count for unit in selected_units)
    return selected_units, selected_classes, expected


def select_classes(
    grouped: dict[str, list[dict]],
    *,
    mode: str,
    shard: int | None = None,
    total: int | None = None,
) -> tuple[list[str], int]:
    """Return sorted class keys and expected test count for a selection."""
    _, classes, expected = select_shard(grouped, mode=mode, shard=shard, total=total)
    return classes, expected


def expected_openapi_files(selected_classes: list[str]) -> list[str]:
    """Return sorted OpenAPI JSON filenames expected from the selected classes."""
    files: list[str] = []
    for class_key in selected_classes:
        files.extend(OPENAPI_CLASS_FILES.get(class_key, ()))
    return sorted(files)


def build_filter_expression(selected: list[ShardUnit] | list[str]) -> str:
    """Render an NUnit VSTest filter expression from ShardUnits or class keys."""
    clauses: list[str] = []
    for item in selected:
        if isinstance(item, ShardUnit):
            clauses.extend(term.render() for term in item.terms)
        else:
            clauses.append(f"FullyQualifiedName~{item}.")
    return "|".join(clauses)


def parse_trx_counters(trx_path: Path) -> dict[str, int]:
    """Extract numeric attributes from the TRX <Counters .../> element."""
    if not trx_path.is_file():
        raise RuntimeError(f"Expected TRX report was not created: {trx_path}")
    text = trx_path.read_text(encoding="utf-8", errors="replace")
    match = TRX_COUNTERS_RE.search(text)
    if match is None:
        raise RuntimeError(f"TRX report is missing a <Counters /> summary: {trx_path}")
    attrs = {k: int(v) for k, v in XML_ATTR_RE.findall(match.group(1)) if v.isdigit()}
    for required in ("total", "executed", "passed", "failed"):
        if required not in attrs:
            raise RuntimeError(f"TRX <Counters /> missing required attribute {required!r}: {trx_path}")
    return attrs


def verify_trx_counters(trx_path: Path, expected_total: int, max_skipped: int) -> dict[str, int]:
    """Fail closed unless TRX matches exact discovered count, zero failures, and bounded skips."""
    counters = parse_trx_counters(trx_path)
    total = counters["total"]
    executed = counters["executed"]
    passed = counters["passed"]
    failed = counters["failed"]
    bad_fields = {
        key: counters.get(key, 0)
        for key in ("failed", "error", "timeout", "aborted", "inconclusive", "notRunnable")
        if counters.get(key, 0) != 0
    }
    if bad_fields:
        raise RuntimeError(f"TRX reported non-passing outcomes {bad_fields} in {trx_path}")
    if total != expected_total:
        raise RuntimeError(
            f"TRX total {total} differs from exact shard expected count {expected_total} in {trx_path}"
        )
    if executed != passed:
        raise RuntimeError(
            f"TRX executed ({executed}) != passed ({passed}) with failed={failed} in {trx_path}"
        )
    skipped = total - executed
    if skipped < 0 or skipped > max_skipped:
        raise RuntimeError(
            f"TRX skipped {skipped} tests (total={total}, executed={executed}), "
            f"exceeding allowed --max-skipped={max_skipped} in {trx_path}"
        )
    return counters


def discover_tests(dotnet: str, assembly: Path) -> list[dict]:
    """Run Microsoft.Testing.Platform `--list-tests json` and return the test list."""
    env = dict(os.environ)
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    env["TESTINGPLATFORM_TELEMETRY_OPTOUT"] = "1"
    result = subprocess.run(
        [dotnet, str(assembly), "--list-tests", "json"],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        encoding="utf-8",
        errors="replace",
        env=env,
        timeout=120,
        check=False,
    )
    if result.returncode != 0:
        sys.stderr.write(result.stdout)
        sys.stderr.write(result.stderr)
        raise RuntimeError(f"Test discovery exited with code {result.returncode}")
    start = result.stdout.find("{")
    if start < 0:
        raise RuntimeError("Test discovery output did not contain a JSON payload.")
    payload = json.loads(result.stdout[start:])
    if payload.get("schemaVersion") != 1 or not isinstance(payload.get("tests"), list):
        raise RuntimeError("Unexpected --list-tests json payload shape.")
    return payload["tests"]


def write_response_file(
    path: Path,
    *,
    filter_expr: str,
    results_dir: Path,
    timeout: str,
    minimum_expected: int,
    coverlet: bool,
    trx_filename: str | None = None,
) -> None:
    lines = [
        "--filter",
        filter_expr,
        "--report-trx",
    ]
    if trx_filename:
        lines.extend(["--report-trx-filename", trx_filename])
    lines.extend([
        "--results-directory",
        str(results_dir),
        "--timeout",
        timeout,
        "--minimum-expected-tests",
        str(minimum_expected),
    ])
    if coverlet:
        lines.append("--coverlet")
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text("\n".join(lines) + "\n", encoding="utf-8")


def validate_openapi(validator: Path, openapi_dir: Path, selected_classes: list[str]) -> None:
    """Validate every OpenAPI document expected from the classes run in this shard."""
    files = expected_openapi_files(selected_classes)
    if not files:
        print("OpenAPI validation: no OpenAPI-generating fixtures in this shard.", flush=True)
        return
    targets: list[str] = []
    for name in files:
        target = openapi_dir / name
        if not target.is_file() or target.stat().st_size == 0:
            raise RuntimeError(f"Expected OpenAPI output missing or empty: {target}")
        targets.append(str(target))
    print(f"OpenAPI validation: checking {', '.join(files)}", flush=True)
    subprocess.run([str(validator), *targets], check=True, timeout=120)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--assembly", type=Path, required=True)
    parser.add_argument("--mode", choices=("shard", "macos-pr"), default="shard")
    parser.add_argument("--shard", type=int)
    parser.add_argument("--total", type=int)
    parser.add_argument("--minimum-total-tests", type=int, default=7680)
    parser.add_argument("--minimum-selected-tests", type=int, default=1)
    parser.add_argument("--max-skipped", type=int, default=20)
    parser.add_argument("--results-directory", type=Path, default=Path("TestResults"))
    parser.add_argument("--trx-filename")
    parser.add_argument("--timeout", default="8m")
    parser.add_argument("--coverlet", action="store_true")
    parser.add_argument("--openapi-validator", type=Path)
    parser.add_argument("--openapi-dir", type=Path)
    parser.add_argument("--list-only", action="store_true")
    args = parser.parse_args(argv)

    assembly = args.assembly.resolve()
    if not assembly.is_file():
        raise FileNotFoundError(f"Test assembly not found: {assembly}")

    tests = discover_tests(args.dotnet, assembly)
    grouped = group_tests_by_class(tests)
    total_tests = len(tests)
    if total_tests < args.minimum_total_tests:
        raise RuntimeError(
            f"Discovered {total_tests} tests, below minimum required {args.minimum_total_tests}."
        )

    selected_units, selected_classes, expected_count = select_shard(
        grouped, mode=args.mode, shard=args.shard, total=args.total
    )
    if expected_count < args.minimum_selected_tests:
        raise RuntimeError(
            f"Selected {expected_count} tests for {args.mode}, below minimum {args.minimum_selected_tests}."
        )

    clause_count = sum(len(u.terms) for u in selected_units)
    est_seconds = sum(u.weight_seconds for u in selected_units)
    shard_tag = (
        f"shard {args.shard}/{args.total}"
        if args.shard is not None and args.total is not None
        else args.mode
    )
    print(
        f"EmbedIO.Tests {args.mode} {shard_tag}: {len(selected_units)} units "
        f"({len(selected_classes)}/{len(grouped)} classes, {clause_count} filter clauses), "
        f"{expected_count}/{total_tests} tests, est={est_seconds:.1f}s",
        flush=True,
    )

    if args.list_only:
        return 0

    results_dir = args.results_directory.resolve()
    results_dir.mkdir(parents=True, exist_ok=True)
    suffix = (
        f"{args.mode}-{args.shard}-of-{args.total}"
        if args.shard is not None and args.total is not None
        else args.mode
    )
    trx_filename = args.trx_filename or f"{suffix}.trx"
    rsp_path = results_dir / f"{suffix}.rsp"
    mtp_minimum = max(1, expected_count - max(0, args.max_skipped))
    write_response_file(
        rsp_path,
        filter_expr=build_filter_expression(selected_units),
        results_dir=results_dir,
        timeout=args.timeout,
        minimum_expected=mtp_minimum,
        coverlet=args.coverlet,
        trx_filename=trx_filename,
    )

    result = subprocess.run([args.dotnet, str(assembly), f"@{rsp_path}"], check=False)
    if result.returncode != 0:
        return result.returncode

    counters = verify_trx_counters(results_dir / trx_filename, expected_count, args.max_skipped)
    print(
        f"TRX verified ({trx_filename}): total={counters['total']} "
        f"passed={counters['passed']} skipped={counters['total'] - counters['executed']}",
        flush=True,
    )

    if args.openapi_validator is not None:
        openapi_dir = args.openapi_dir or (assembly.parent / "openapi")
        validate_openapi(args.openapi_validator, openapi_dir, selected_classes)

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
