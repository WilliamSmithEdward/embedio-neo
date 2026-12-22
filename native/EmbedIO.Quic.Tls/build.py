"""Build the private, TLS-only EmbedIO QUIC native boundary (Python 3.12+)."""
from __future__ import annotations
import argparse
import hashlib
import importlib.util
import json
from pathlib import Path
import platform
import re
import shutil
import subprocess
import sys
import tarfile
import time

VERSION = "3.5.9"
SHA256 = "603f5602e2eef00d77fbd429d34dcd5822bb301757a1bc9cdb24c670f1eb859a"
URL = f"https://github.com/openssl/openssl/releases/download/openssl-{VERSION}/openssl-{VERSION}.tar.gz"
SOURCES = ("native.c", "exports.map", "build.py", "audit.py")
REQUIRED_CONFIGURE = frozenset({"no-shared", "no-quic", "no-autoload-config", "no-dso", "no-module"})
DOWNLOAD_ATTEMPTS = 4
DOWNLOAD_RETRY_DELAYS = (3, 6, 12)


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def digest_bytes(data):
    return hashlib.sha256(data).hexdigest()


def canonical(data):
    return data.replace(b"\r\n", b"\n")


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def unique_pairs(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, "Duplicate JSON field")
        result[key] = value
    return result


def decode_json(path, limit=1024 * 1024):
    require(not path.is_symlink() and path.is_file() and path.stat().st_size <= limit,
            "Unexpected native metadata file: " + str(path))
    data = path.read_bytes()
    require(len(data) <= limit, "Native metadata file changed size")
    result = json.loads(data.decode("utf-8"), object_pairs_hook=unique_pairs)
    require(isinstance(result, dict), "Expected a native JSON object")
    return result, data


def download_command(archive):
    return ["curl", "--fail", "--show-error", "--location",
            "--retry", "3", "--retry-delay", "2", "--retry-max-time", "30",
            "--max-filesize", "104857600",
            "--connect-timeout", "20", "--max-time", "120",
            "--proto", "=https", "--proto-redir", "=https", "--tlsv1.2",
            "--output", str(archive), URL]


def emit_log_tail(log_path, label, stream=None, max_lines=40, max_bytes=4096):
    target = sys.stderr if stream is None else stream
    if not log_path.is_file():
        return
    data = log_path.read_bytes()
    if len(data) > max_bytes:
        data = data[-max_bytes:]
    lines = data.decode("utf-8", errors="replace").splitlines()[-max_lines:]
    if lines:
        print(f"--- {label}.log (tail) ---", file=target)
        for line in lines:
            print(line, file=target)
        print(f"--- end {label}.log ---", file=target)


def run_logged(command, log_path, label, cwd):
    try:
        with log_path.open("wb") as log:
            subprocess.run(command, cwd=cwd, stdout=log, stderr=subprocess.STDOUT, check=True)
    except subprocess.CalledProcessError:
        emit_log_tail(log_path, label)
        raise


def download_archive(archive, work, sleep=time.sleep):
    command = download_command(archive)
    log_path = work / "download.log"
    for attempt in range(1, DOWNLOAD_ATTEMPTS + 1):
        archive.unlink(missing_ok=True)
        with log_path.open("ab" if attempt > 1 else "wb") as log:
            if attempt > 1:
                log.write(f"\n--- download attempt {attempt}/{DOWNLOAD_ATTEMPTS} ---\n".encode("utf-8"))
            result = subprocess.run(command, cwd=work, stdout=log, stderr=subprocess.STDOUT, check=False)
        if result.returncode == 0:
            return command
        if attempt == DOWNLOAD_ATTEMPTS:
            emit_log_tail(log_path, "download")
            raise subprocess.CalledProcessError(result.returncode, command)
        delay = DOWNLOAD_RETRY_DELAYS[min(attempt - 1, len(DOWNLOAD_RETRY_DELAYS) - 1)]
        print(f"OpenSSL archive download attempt {attempt}/{DOWNLOAD_ATTEMPTS} failed with exit code "
              f"{result.returncode}; retrying in {delay}s...", file=sys.stderr, flush=True)
        sleep(delay)
    raise AssertionError("Unreachable")


def load_audit_module(source):
    spec = importlib.util.spec_from_file_location("embedio_quic_tls_audit", source / "audit.py")
    if spec is None or spec.loader is None:
        raise RuntimeError("Unable to load native audit module")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def verify_cached(output, source, rid=None, inspector=None):
    require(not output.is_symlink() and output.is_dir(), "Expected a cached native output directory")
    source = source.resolve()
    output = output.resolve()
    system, machine = platform.system(), platform.machine().lower()
    targets = {("Linux", "x86_64"): "linux-x86_64", ("Linux", "aarch64"): "linux-aarch64",
               ("Darwin", "x86_64"): "darwin64-x86_64-cc", ("Darwin", "arm64"): "darwin64-arm64-cc"}
    require((system, machine) in targets, f"Unsupported native build host: {system}/{machine}")
    library_name = "libembedio_quic_tls.dylib" if system == "Darwin" else "libembedio_quic_tls.so"
    expected_files = {library_name, "binary-audit.json", "build-receipt.json", "OpenSSL-LICENSE.txt"}
    entries = list(output.iterdir())
    require({item.name for item in entries} == expected_files, "Unexpected cached native output inventory")
    for item in entries:
        require(not item.is_symlink() and item.is_file(), "Unexpected cached native entry: " + item.name)
    audit_json, audit_bytes = decode_json(output / "binary-audit.json")
    receipt, _ = decode_json(output / "build-receipt.json")
    require(receipt.get("opensslVersion") == VERSION and receipt.get("opensslArchiveSha256") == SHA256
            and receipt.get("upstreamUrl") == URL, "Cached native archive pin differs")
    host = receipt.get("host")
    require(isinstance(host, dict) and host.get("system") == system and host.get("architecture") == machine,
            "Cached native host differs from executing host")
    configure = receipt.get("configure")
    require(isinstance(configure, list) and REQUIRED_CONFIGURE <= set(configure),
            "Cached native build is outside the TLS-only profile")
    source_hashes = receipt.get("nativeSourceHashes")
    require(isinstance(source_hashes, dict) and set(source_hashes) == set(SOURCES),
            "Unexpected cached native source inventory")
    for name in SOURCES:
        trusted = (source / name).read_bytes()
        require(source_hashes[name] in {digest_bytes(trusted), digest_bytes(canonical(trusted))},
                "Cached native source differs: " + name)
    library = output / library_name
    require(0 < library.stat().st_size <= 32 * 1024 * 1024, "Unexpected cached native library size")
    library_sha = digest(library)
    license_bytes = (output / "OpenSSL-LICENSE.txt").read_bytes()
    require(license_bytes == (source / "OpenSSL-LICENSE.txt").read_bytes(),
            "Cached native license differs from reviewed source")
    expected_outputs = {library_name: library_sha, "binary-audit.json": digest_bytes(audit_bytes),
                        "OpenSSL-LICENSE.txt": digest_bytes(license_bytes)}
    require(receipt.get("outputs") == expected_outputs, "Cached native output hashes differ")
    require(audit_json.get("schemaVersion") == 1 and audit_json.get("librarySha256") == library_sha
            and receipt.get("binaryAudit") == audit_json, "Cached native binary/audit/receipt hashes differ")
    if rid is not None:
        require(audit_json.get("runtimeIdentifier") == rid, "Cached native RID differs")
    audit_fn = inspector if inspector is not None else load_audit_module(source).inspect
    fresh_audit = audit_fn(library, rid)
    require(fresh_audit == audit_json, "Live binary audit differs from cached metadata")
    return {"library": str(library), "sha256": library_sha, "cached": True}


def extract_source(archive, work):
    with tarfile.open(archive, "r:gz") as bundle:
        members = bundle.getmembers()
        if not members or len(members) > 50000 or sum(item.size for item in members) > 512 * 1024 * 1024:
            raise RuntimeError("Unexpected OpenSSL archive size")
        root = work.resolve()
        for item in members:
            parts = Path(item.name).parts
            target = (root / item.name).resolve()
            if (not parts or parts[0] != f"openssl-{VERSION}" or ".." in parts
                    or not target.is_relative_to(root) or not (item.isdir() or item.isfile())):
                raise RuntimeError("Unexpected OpenSSL archive entry")
            if item.isdir():
                target.mkdir(parents=True, exist_ok=True)
            else:
                target.parent.mkdir(parents=True, exist_ok=True)
                content = bundle.extractfile(item)
                if content is None:
                    raise RuntimeError("Missing OpenSSL archive file contents")
                with content, target.open("xb") as output:
                    shutil.copyfileobj(content, output)
                if target.stat().st_size != item.size:
                    raise RuntimeError("Incomplete OpenSSL archive file")
                target.chmod(item.mode & 0o755)


def build(args):
    if sys.version_info < (3, 12):
        raise RuntimeError("Python 3.12 or newer is required for the supported native build environment")
    system, machine = platform.system(), platform.machine().lower()
    targets = {("Linux", "x86_64"): "linux-x86_64", ("Linux", "aarch64"): "linux-aarch64",
               ("Darwin", "x86_64"): "darwin64-x86_64-cc", ("Darwin", "arm64"): "darwin64-arm64-cc"}
    target = targets.get((system, machine))
    if target is None:
        raise RuntimeError(f"Unsupported native build host: {system}/{machine}")
    source = args.source.resolve()
    args.work.mkdir(parents=True, exist_ok=False)
    args.output.mkdir(parents=True, exist_ok=False)
    work, output = args.work.resolve(), args.output.resolve()
    commands = []
    def run(command, label, cwd=work):
        commands.append(command)
        run_logged(command, work / (label + ".log"), label, cwd)
    archive = args.archive
    if archive is None:
        archive = work / f"openssl-{VERSION}.tar.gz"
        commands.append(download_archive(archive, work))
    if digest(archive) != SHA256:
        raise RuntimeError("OpenSSL archive SHA-256 does not match the reviewed pin")
    extract_source(archive, work)
    upstream = work / f"openssl-{VERSION}"
    objects = work / "objects"
    objects.mkdir()
    # QUIC transport stays managed. No default configuration files or dynamically
    # loaded modules from a machine's different OpenSSL installation are used.
    options = [target, "no-shared", "no-quic", "no-tests", "no-apps", "no-docs",
               "no-autoload-config", "no-dso", "no-module", "-fPIC"]
    if system == "Darwin":
        options.append("-mmacosx-version-min=14.0")
    run(["perl", str(upstream / "Configure"), *options], "configure", objects)
    run(["make", f"-j{args.jobs}", "build_libs"], "make", objects)
    for name in ("libssl.a", "libcrypto.a"):
        listing = subprocess.check_output(["ar", "t", str(objects / name)], text=True)
        (work / (name + ".objects.txt")).write_text(listing, encoding="utf-8")
        if re.search(r"quic_(engine|channel|record_rx|record_tx)", listing):
            raise RuntimeError("TLS-only archive unexpectedly contains a QUIC transport engine")
    library = output / ("libembedio_quic_tls.dylib" if system == "Darwin" else "libembedio_quic_tls.so")
    command = [args.cc, "-std=c11", "-O2", "-fPIC", "-fvisibility=hidden", "-Wall", "-Wextra", "-Werror", "-Wpedantic",
               "-I" + str(objects / "include"), "-I" + str(upstream / "include"),
               "-dynamiclib" if system == "Darwin" else "-shared", str(source / "native.c"),
               str(objects / "libssl.a"), str(objects / "libcrypto.a")]
    if system == "Darwin":
        exports = work / "exports.txt"
        names = re.findall(r'visibility\("default"\)\)\) [^\n]*?\b(embedio_quic_tls_\w+)\(', (source / "native.c").read_text(encoding="utf-8"))
        if len(names) != 18 or len(set(names)) != len(names):
            raise RuntimeError("Unexpected private native ABI export inventory")
        exports.write_text("".join("_" + name + "\n" for name in names), encoding="utf-8")
        command += ["-mmacosx-version-min=14.0", "-Wl,-exported_symbols_list," + str(exports), "-Wl,-install_name,@rpath/" + library.name]
    else:
        command += ["-Wl,--exclude-libs,ALL", "-Wl,-Bsymbolic", "-Wl,-z,relro,-z,now,-z,noexecstack",
                    "-Wl,--version-script=" + str(source / "exports.map"), "-Wl,-soname," + library.name, "-ldl"]
    command += ["-pthread", "-o", str(library)]
    run(command, "link")
    if system == "Darwin":
        run(["otool", "-L", str(library)], "dependencies")
        run(["nm", "-gU", str(library)], "exports")
    else:
        run(["readelf", "-d", str(library)], "dependencies")
        run(["nm", "-D", "--defined-only", str(library)], "exports")
    audit = [sys.executable, str(source / "audit.py"), "--library", str(library), "--output", str(output / "binary-audit.json")]
    if args.rid:
        audit += ["--rid", args.rid]
    run(audit, "audit")
    shutil.copyfile(upstream / "LICENSE.txt", output / "OpenSSL-LICENSE.txt")
    receipt = {"opensslVersion": VERSION, "opensslArchiveSha256": SHA256, "upstreamUrl": URL,
               "host": {"system": system, "architecture": machine, "platform": platform.platform()},
               "configure": options, "commands": commands,
               "nativeSourceHashes": {name: digest(source / name) for name in SOURCES},
               "binaryAudit": json.loads((output / "binary-audit.json").read_text(encoding="utf-8")),
               "outputs": {p.name: digest(p) for p in output.iterdir() if p.is_file()},
               "scope": "TLS-only native build. Runtime interoperability, sanitizers, packaging and platform support require separate validation."}
    (output / "build-receipt.json").write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({"library": str(library), "sha256": digest(library)}), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", type=Path, default=Path(__file__).resolve().parent)
    parser.add_argument("--archive", type=Path)
    parser.add_argument("--work", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--cc", default="cc")
    parser.add_argument("--rid", choices=("linux-x64", "linux-arm64", "linux-musl-x64", "linux-musl-arm64", "osx-x64", "osx-arm64"))
    parser.add_argument("--jobs", type=int, default=2)
    parser.add_argument("--verify-cached", action="store_true")
    args = parser.parse_args()
    if args.verify_cached:
        print(json.dumps(verify_cached(args.output, args.source, args.rid)), flush=True)
    else:
        if args.work is None:
            parser.error("--work is required unless --verify-cached is specified")
        if not 1 <= args.jobs <= 64:
            parser.error("Jobs must be between 1 and 64")
        build(args)
