"""Deterministic fixture-balanced test sharding and profile execution for EmbedIO.Tests."""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import sys

CLASS_SEGMENT = re.compile(r"^[A-Za-z_][A-Za-z0-9_+`]*$")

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


def assign_balanced_shards(grouped: dict[str, list[dict]], total: int) -> list[list[str]]:
    """Deterministically assign classes to `total` shards balanced by test count."""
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


def select_classes(
    grouped: dict[str, list[dict]],
    *,
    mode: str,
    shard: int | None = None,
    total: int | None = None,
) -> tuple[list[str], int]:
    """Select the exact sorted class keys and expected test count for this run."""
    if mode == "shard":
        if shard is None or total is None or shard < 1 or shard > total:
            raise ValueError(f"Invalid shard specification: {shard}/{total}")
        buckets = assign_balanced_shards(grouped, total)
        selected = buckets[shard - 1]
    elif mode == "macos-pr":
        selected = sorted(key for key in grouped if MACOS_PR_PATTERN.search(key))
    else:
        raise ValueError(f"Unknown selection mode: {mode!r}")

    if not selected:
        raise ValueError(f"Selection mode {mode!r} produced zero test classes.")
    expected = sum(len(grouped[key]) for key in selected)
    return selected, expected


def expected_openapi_files(selected_classes: list[str]) -> list[str]:
    """Return sorted OpenAPI JSON filenames expected from the selected classes."""
    files: list[str] = []
    for class_key in selected_classes:
        files.extend(OPENAPI_CLASS_FILES.get(class_key, ()))
    return sorted(files)


def build_filter_expression(selected_classes: list[str]) -> str:
    return "|".join(f"FullyQualifiedName~{class_key}." for class_key in selected_classes)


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

    selected_classes, expected_count = select_classes(
        grouped, mode=args.mode, shard=args.shard, total=args.total
    )
    if expected_count < args.minimum_selected_tests:
        raise RuntimeError(
            f"Selected {expected_count} tests for {args.mode}, below minimum {args.minimum_selected_tests}."
        )

    label = f"shard {args.shard}/{args.total}" if args.mode == "shard" else args.mode
    print(
        f"EmbedIO.Tests {label}: {len(selected_classes)}/{len(grouped)} classes, "
        f"{expected_count}/{total_tests} tests",
        flush=True,
    )

    if args.list_only:
        return 0

    results_dir = args.results_directory.resolve()
    results_dir.mkdir(parents=True, exist_ok=True)
    rsp_name = f"shard-{args.shard}-of-{args.total}.rsp" if args.mode == "shard" else f"{args.mode}.rsp"
    rsp_path = results_dir / rsp_name
    write_response_file(
        rsp_path,
        filter_expr=build_filter_expression(selected_classes),
        results_dir=results_dir,
        timeout=args.timeout,
        minimum_expected=expected_count,
        coverlet=args.coverlet,
        trx_filename=args.trx_filename,
    )

    result = subprocess.run([args.dotnet, str(assembly), f"@{rsp_path}"], check=False)
    if result.returncode != 0:
        return result.returncode

    if args.openapi_validator is not None:
        openapi_dir = args.openapi_dir or (assembly.parent / "openapi")
        validate_openapi(args.openapi_validator, openapi_dir, selected_classes)

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
