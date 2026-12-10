"""Audit real Windows artifacts in owned fixtures, preserving existing user caches."""
import argparse
import csv
import ctypes
import hashlib
import json
import os
from pathlib import Path
import queue
import shutil
import struct
import subprocess
import tempfile
import threading
import uuid

FLAGS = subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0


def digest(path):
    value = hashlib.sha256()
    with path.open("rb") as source:
        for chunk in iter(lambda: source.read(1024 * 1024), b""):
            value.update(chunk)
    return value.hexdigest()


def snapshot(roots):
    result = {}
    for root in sorted(roots):
        for path in [root, *sorted(root.rglob("*"))]:
            assert not path.is_symlink(), "Audit refuses linked old caches"
            stat = path.stat()
            result[str(path)] = [stat.st_mtime_ns, stat.st_ctime_ns,
                                 stat.st_size if path.is_file() else None, digest(path) if path.is_file() else None]
    return result


def execute(args, **kwargs):
    return subprocess.run([str(x) for x in args], capture_output=True, timeout=90, creationflags=FLAGS, **kwargs)


def prepare(executable):
    result = execute([executable, "--prepare-only"])
    assert result.returncode == 0 and not result.stderr, (result.returncode, result.stderr.decode("utf-8", "replace"))
    return json.loads(result.stdout)


def check_native_profile_markers(install):
    marker = install / "app/build-flavor.json"
    original = marker.read_bytes()
    base = {k: v for k, v in json.loads(original).items() if k != "serverProfile"}
    cases = [(base, 0), ({**base, "serverProfile": "s5a3"}, 0),
             ({**base, "serverProfile": "s5a9"}, 0),
             ({**base, "serverProfile": "unsupported"}, 2),
             ({**base, "unexpected": True}, 2)]
    try:
        for value, expected in cases:
            marker.write_text(json.dumps(value), encoding="utf-8")
            result = execute([install / "app/DNF90.exe", "--verify-launch-guard"])
            assert result.returncode == expected, (value, result.returncode)
    finally:
        marker.write_bytes(original)


def core_session(install, client, logs, label, env=None, legacy=False):
    core = subprocess.Popen([str(install / "app/DNF90.Core.exe")], stdin=subprocess.PIPE,
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE, creationflags=FLAGS,
                            cwd=install / "app", env=env)
    rows = queue.Queue()
    def read():
        for line in core.stdout:
            rows.put(line)
        rows.put(None)
    threading.Thread(target=read, daemon=True).start()
    captured = []
    def request(number, method):
        core.stdin.write((json.dumps({"id": number, "method": method, "args": {}}) + "\n").encode())
        core.stdin.flush()
        while True:
            line = rows.get(timeout=90)
            assert line is not None, "Core exited before response"
            captured.append(line)
            item = json.loads(line)
            if item.get("id") == number:
                assert item["ok"], item
                return item
    try:
        initial = request(1, "initialize")
        assert initial["state"]["preferences"]["clientDirectory"].casefold() == str(client).casefold()
        assert "POISON_OLD_C_DRIVE" not in json.dumps(initial)
        assert execute([install / "app/DNF90.exe", "--verify-launch-guard"]).returncode == 2
        cards = request(2, "doctorRun")["state"]["doctor"]["cards"]
        assert len(cards) == 12
        if legacy:
            assert initial["state"]["legacySingleFileEntry"] is True
            assert "旧版单文件" not in initial["state"]["message"]
            assert "非必须" in next(x for x in cards if x["id"] == "01_path")["message"]
        core.stdin.close()
        core.wait(timeout=30)
        error = core.stderr.read()
        assert core.returncode == 0 and not error, (core.returncode, error)
    finally:
        if core.poll() is None:
            core.kill()
            core.wait(timeout=15)
        (logs / (label + ".jsonl")).write_bytes(b"".join(captured))
    assert execute([install / "app/DNF90.exe", "--verify-launch-guard"]).returncode == 0


def long_path_manifest(executable):
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    signatures = {"LoadLibraryExW": ([ctypes.c_wchar_p, ctypes.c_void_p, ctypes.c_uint], ctypes.c_void_p),
                  "FindResourceW": ([ctypes.c_void_p] * 3, ctypes.c_void_p),
                  "LoadResource": ([ctypes.c_void_p] * 2, ctypes.c_void_p),
                  "LockResource": ([ctypes.c_void_p], ctypes.c_void_p),
                  "SizeofResource": ([ctypes.c_void_p] * 2, ctypes.c_uint),
                  "FreeLibrary": ([ctypes.c_void_p], ctypes.c_int)}
    for name, (arguments, result) in signatures.items():
        getattr(kernel, name).argtypes = arguments
        getattr(kernel, name).restype = result
    module = kernel.LoadLibraryExW(str(executable), None, 2 | 0x20)
    assert module
    try:
        resource = kernel.FindResourceW(module, 1, 24)
        assert resource, executable
        pointer = kernel.LockResource(kernel.LoadResource(module, resource))
        raw = ctypes.string_at(pointer, kernel.SizeofResource(module, resource))
        assert b"longPathAware" in raw and b">true</" in raw, executable
    finally:
        kernel.FreeLibrary(module)


def remove_owned_data(data, owner):
    data = data.resolve()
    assert data == owner.resolve() / ".purplemagic" and data.is_relative_to(owner.resolve())
    assert json.loads((data / ".data-root.json").read_text()) == {"format": 1, "product": "PurpleMagic-LocalData-v1"}
    assert not any(p.is_symlink() for p in data.rglob("*"))
    shutil.rmtree(data)


def run(executable, metadata_file, evidence_root, legacy_fixture_root):
    executable = executable.resolve()
    evidence_root = evidence_root.resolve()
    evidence_root.mkdir(parents=True, exist_ok=True)
    work = evidence_root / ("fixture-" + uuid.uuid4().hex[:8])
    client = work / "测试客户端 90"
    client.mkdir(parents=True)
    assert client.drive.upper() != "C:", "Primary artifact fixture must be on D or another test volume"
    assert len(str(client)) <= 115
    for name in ("ImagePacks2", "SoundPacks", "Music"):
        (client / name).mkdir()
    (client / "DNF.exe").write_bytes(b"MZ isolated client fixture")
    (client / "Script.pvf").write_bytes(b"isolated pvf fixture")
    entry = client / "PurpleMagic.exe"
    shutil.copy2(executable, entry)
    metadata = json.loads(metadata_file.read_text(encoding="utf-8"))
    flavor = metadata["buildFlavor"]
    local = Path(os.environ["LOCALAPPDATA"])
    before = snapshot(local.glob("DNF90Launcher*"))
    (evidence_root / "old-cache-before.json").write_text(json.dumps(before, indent=2), encoding="utf-8")
    processes = [subprocess.Popen([str(entry), "--prepare-only"], stdout=subprocess.PIPE,
                                 stderr=subprocess.PIPE, creationflags=FLAGS) for _ in range(2)]
    results = []
    for process in processes:
        output, error = process.communicate(timeout=90)
        assert process.returncode == 0 and not error, (process.returncode, error)
        results.append(json.loads(output))
    assert sorted(r["reused"] for r in results) == [False, True]
    data = client / ".purplemagic"
    install = data / "rt" / flavor / metadata["sha256"][:16]
    assert all(Path(r["directory"]) == install for r in results)
    assert json.loads((install / ".portable.json").read_text())["payloadSha256"] == metadata["sha256"]
    for name, item in metadata["files"].items():
        assert (install / name).stat().st_size == item["size"] and digest(install / name) == item["sha256"], name
    for exe in [entry, install / "DNF90Launcher.exe", install / "app/DNF90.exe", install / "app/DNF90.Core.exe"]:
        long_path_manifest(exe)
    check_native_profile_markers(install)
    core_session(install, client, evidence_root, "default-core")
    flavor_file = install / "app/build-flavor.json"
    flavor_marker = flavor_file.read_bytes()
    flavor_file.write_text(json.dumps({"format": 1, "flavor": flavor, "version": "1.1.0", "sourceRevision": "fixture"}), encoding="utf-8")
    assert execute([install / "app/DNF90.exe", "--verify-launch-guard"]).returncode == 0
    flavor_file.write_bytes(flavor_marker)
    assert "POISON_OLD_C_DRIVE" not in (data / "state" / flavor / "preferences.json").read_text(encoding="utf-8")

    # A real C-volume legacy transition; existing Windows user preferences are
    # never replaced. Poison old sibling files only inside this owned fixture.
    legacy = legacy_fixture_root.resolve() / ("pm-" + uuid.uuid4().hex[:8])
    assert legacy.drive.upper() == "C:"
    old = legacy / "DNF90Launcher"
    old.mkdir(parents=True)
    for name in ("preferences.json", "bootstrap.json", "portable-last-error.log"):
        (old / name).write_text(json.dumps({"account": "POISON_OLD_C_DRIVE", "clientDirectory": "C:\\POISON_OLD_C_DRIVE"}), encoding="utf-8")
    poison = snapshot([old])
    old_install = legacy / "old-slot"
    shutil.copytree(install, old_install)
    env = os.environ.copy()
    env["DNF90_LAUNCH_DIRECTORY"] = str(client)
    core_session(old_install, client, evidence_root, "legacy-core", env, legacy=True)
    assert snapshot([old]) == poison
    assert "POISON_OLD_C_DRIVE" not in (old_install / ".purplemagic/state" / flavor / "preferences.json").read_text(encoding="utf-8")

    app = install / "app/DNF90.exe"
    newer = app.read_bytes() + b"isolated-newer-app-fixture"
    app.write_bytes(newer)
    assert prepare(entry)["reused"] and app.read_bytes() == newer
    renamed = client / "RenamedLauncher.exe"
    shutil.copy2(entry, renamed)
    assert Path(prepare(renamed)["directory"]) == install and app.read_bytes() == newer
    bootstrap = install / "DNF90Launcher.exe"
    bootstrap.write_bytes(b"isolated-corrupt-root")
    bad = execute([entry, "--prepare-only"])
    assert bad.returncode == 2 and bootstrap.read_bytes() == b"isolated-corrupt-root"
    assert b"InvalidDataException" in bad.stderr and (data / "portable-last-error.log").is_file()

    archive = Path(tempfile.mkdtemp(prefix="Rar$EXa-PurpleMagic-"))
    denied = work / "acl-denied"
    denied.mkdir()
    for directory in [archive, denied]:
        shutil.copy2(entry, directory / "PurpleMagic.exe")
    sid = list(csv.reader(execute(["whoami", "/user", "/fo", "csv", "/nh"]).stdout.decode().splitlines()))[0][1]
    # Deny directory mutation only. Generic W also denies SYNCHRONIZE and can
    # prevent CreateProcess from reading the EXE before our guard ever runs.
    acl = execute(["icacls", denied, "/deny", "*" + sid + ":(WD,AD,WEA,WA)"])
    assert acl.returncode == 0, acl.stderr
    try:
        for directory in [archive, denied]:
            unchanged = snapshot([directory])
            rejected = execute([directory / "PurpleMagic.exe", "--prepare-only"])
            assert rejected.returncode == 2 and rejected.stderr, (directory, rejected.returncode)
            expected = "压缩包临时" if directory == archive else "无法安全写入"
            assert expected in rejected.stderr.decode("utf-8")
            assert snapshot([directory]) == unchanged
    finally:
        restored = execute(["icacls", denied, "/remove:d", "*" + sid])
        assert restored.returncode == 0, restored.stderr
        (archive / "PurpleMagic.exe").unlink()
        archive.rmdir()
    remove_owned_data(data, client)
    assert not prepare(entry)["reused"]
    core_session(install, client, evidence_root, "rebuilt-core")
    after = snapshot(local.glob("DNF90Launcher*"))
    (evidence_root / "old-cache-after.json").write_text(json.dumps(after, indent=2), encoding="utf-8")
    assert after == before, "Real old user cache changed"
    raw = executable.read_bytes()
    pe = struct.unpack_from("<I", raw, 0x3C)[0]
    assert struct.unpack_from("<H", raw, pe + 24 + 68)[0] == 2
    receipt = {"passed": True, "flavor": flavor, "portable_sha256": digest(executable), "bytes": len(raw),
               "binary_sha256": {name: digest(install / name) for name in ["DNF90Launcher.exe", "app/DNF90.exe", "app/DNF90.Core.exe"]},
               "checks": ["default-root concurrent native extraction", "all payload hashes and full SHA marker", "four longPathAware manifests",
                          "default Core initialize and twelve Doctor cards", "real Flutter guard 2 while Core held, 0 after exit",
                          "old user cache hashes/timestamps unchanged", "owned C legacy poison not imported; replacement warning",
                          "updated app preserved", "renamed entry shares cache", "corrupt bootstrap rejected",
                          "archive and real ACL denial exit2 without writes", "clean reconstruction"],
               "gui_started": False, "game_started": False, "network_scope": "fixture profile only",
               "user_state_modified": False, "fixture_root": str(work), "legacy_fixture": str(legacy)}
    (evidence_root / "receipt.json").write_text(json.dumps(receipt, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(receipt, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument("metadata", type=Path)
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--legacy-fixture-root", required=True, type=Path, help="Owned C-volume fixture base, never actual user cache")
    options = parser.parse_args()
    run(options.executable, options.metadata, options.evidence, options.legacy_fixture_root)
