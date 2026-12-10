"""Build a complete Flutter/native-core bundle without changing installed launchers."""
import argparse
import hashlib
import json
import os
import re
from pathlib import Path
import shutil
import subprocess
import zipfile

ROOT = Path(__file__).resolve().parents[2]


def run(args, cwd=ROOT):
    subprocess.run([str(x) for x in args], cwd=cwd, check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", default="1.2.3", help="Expected bundle version")
    parser.add_argument("--flutter", type=Path, default=Path(os.environ.get("FLUTTER_SDK", "D:/SDKs/flutter")))
    parser.add_argument("--dotnet", type=Path, default=ROOT / ".cache/dotnet8/dotnet.exe")
    parser.add_argument("--profile-dir", type=Path, default=ROOT / "runtime/launcher-input")
    parser.add_argument("--anticheat", action="store_true", help="Compile optional UAC anti-cheat support; policy remains opt-in")
    parser.add_argument("--output", type=Path, default=None)
    args = parser.parse_args()
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", args.version):
        raise SystemExit("Version must be x.y.z")
    version_sources = {
        "launcher/Host/Launcher.Host.csproj": r"<Version>([^<]+)</Version>",
        "launcher/Engine/LauncherEngine.cs": r'VersionText = "([^"]+)"',
        "launcher/Flutter/pubspec.yaml": r"(?m)^version: ([^+\s]+)",
    }
    for name, pattern in version_sources.items():
        match = re.search(pattern, (ROOT / name).read_text(encoding="utf-8"))
        if not match or match.group(1) != args.version:
            raise SystemExit("Version mismatch: " + name)
    flavor = 'anticheat' if args.anticheat else 'standard'
    if args.output is None:
        args.output = ROOT / ("dist/DNF90-Flutter-" + args.version + ('-anticheat' if args.anticheat else ''))
    target = args.output.resolve()
    if target.exists():
        raise SystemExit("Output already exists; choose a new --output to preserve it")
    profile = args.profile_dir.resolve()
    if not (profile / "profile.json").is_file():
        raise SystemExit("Missing approved private profile.json")
    configuration = json.loads((profile / 'profile.json').read_text(encoding='utf-8-sig'))
    server_profile = configuration.get('ServerProfile') or 's5a3'
    if server_profile not in ('s5a3', 's5a9'):
        raise SystemExit('ServerProfile must be s5a3 or s5a9')
    policy = configuration.get('AntiCheat') or {}
    if server_profile == 's5a9' and policy.get('Enabled'):
        raise SystemExit('s5a9 does not support this client policy')
    if policy.get('Enabled') and not args.anticheat:
        raise SystemExit('AntiCheat.Enabled requires --anticheat')
    project = ROOT / "launcher/Flutter"
    for name in ("background.webp", "announcement.webp"):
        if not (project / "assets" / name).is_file():
            raise SystemExit("Missing approved artwork: " + name)
    if not (project / "windows/runner/resources/app_icon.ico").is_file():
        raise SystemExit("Missing approved Windows app_icon.ico")
    if not (project / "brand/witch.png").is_file():
        raise SystemExit("Missing PurpleMagic brand/witch.png")
    vswhere = Path(os.environ["ProgramFiles(x86)"]) / "Microsoft Visual Studio/Installer/vswhere.exe"
    installations = json.loads(subprocess.check_output([str(vswhere), "-products", "*", "-requires", "Microsoft.VisualStudio.Component.VC.Tools.x86.x64", "-format", "json", "-utf8"], encoding="utf-8-sig"))
    vs = next((Path(x["installationPath"]) for x in installations if (Path(x["installationPath"]) / "VC/Tools/MSVC").is_dir()), None)
    if vs is None:
        raise SystemExit("Visual Studio C++ build tools are required")
    cmake = vs / "Common7/IDE/CommonExtensions/Microsoft/CMake/CMake/bin/cmake.exe"
    core = ROOT / "runtime/flutter-build" / flavor / "core"
    bootstrap = ROOT / "runtime/flutter-build/bootstrap"
    try:
        git_rev = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    except Exception:
        git_rev = "unknown"
    run([args.dotnet, "publish", "launcher/Host/Launcher.Host.csproj", "-c", "Release", "-r", "win-x64", "-p:AntiCheat=" + str(args.anticheat).lower(), "-p:LauncherInput=" + str(profile), "-p:SourceRevisionId=" + git_rev, "-o", core])
    if subprocess.check_output([str(core / 'DNF90.Core.exe'), '--build-flavor'], text=True).strip() != flavor:
        raise RuntimeError('Compiled core flavor mismatch')
    flutter = args.flutter / "bin/flutter.bat"
    run([flutter, "--no-version-check", "--suppress-analytics", "pub", "get", "--offline"], project)
    run([flutter, "--no-version-check", "--suppress-analytics", "build", "windows", "--release", "--no-pub"], project)
    run([cmake, "-S", ROOT / "launcher/Bootstrap", "-B", bootstrap, "-G", "Visual Studio 17 2022", "-A", "x64", "-DCMAKE_GENERATOR_INSTANCE=" + str(vs)])
    run([cmake, "--build", bootstrap, "--config", "Release"])
    target.mkdir(parents=True)
    shutil.copytree(project / "build/windows/x64/runner/Release", target / "app")
    shutil.copy2(core / "DNF90.Core.exe", target / "app/DNF90.Core.exe")
    (target / 'app/build-flavor.json').write_text(json.dumps({'format': 1, 'flavor': flavor, 'version': args.version, 'sourceRevision': git_rev, 'serverProfile': server_profile}), encoding='utf-8')
    shutil.copy2(bootstrap / "Release/DNF90Launcher.exe", target / "DNF90Launcher.exe")
    crt = sorted((vs / "VC/Redist/MSVC").glob("*/x64/Microsoft.VC143.CRT"))[-1]
    for name in ("msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll"):
        shutil.copy2(crt / name, target / "app" / name)
    (target / "launcher.id").write_text("DNF90-Flutter-bundle-v1\n", encoding="utf-8")
    # Verify the real native entry accepts the generated marker before packaging.
    subprocess.run([str(target / "app/DNF90.exe"), "--verify-launch-guard"],
                   cwd=target / "app", check=True, timeout=15,
                   creationflags=subprocess.CREATE_NO_WINDOW)
    client_exe = "ARAD.exe" if server_profile == "s5a9" else "DNF.exe"
    (target / "使用说明.txt").write_text(f"PurpleMagic 登录器 {args.version}\n\n双击 DNF90Launcher.exe。只需保留整个目录；app 内为运行文件，请勿单独移动。\n选择包含 {client_exe} / Script.pvf 的配套客户端目录。账号与密码发送到本服，密码不保存。\n客户端更新和公告需部署配套网关后发布；未部署时会明确提示，登录仍使用内置的本服兼容配置。\n更新前退出游戏。登录器自身更新会整体替换 app，并在启动失败时尝试恢复旧版。\n运行文件、账号/目录/界面设置及诊断缓存保存在入口所在目录的 .purplemagic\\，使用当前目录所在磁盘。请将客户端完整解压至本机可写目录。\n群主打包前请退出登录器与游戏，删除 .purplemagic\\ 后再打包，避免分发个人设置与缓存。\n进图诊断与队友可见性标记：游戏运行期间或设置 → 诊断日志中可记录队友不可见/晚出现/退出重进恢复并导出 Contract v1 诊断包（.zip）；增强诊断日志默认关闭，开启后额外记录异常栈与性能采样（.log）。\n频道配置过大时可进入设置，确认后备份并重置本机 DNF.cfg；游戏内账号记忆和个人设置可能重置，服务端角色与装备不受影响。\n", encoding="utf-8-sig")
    if args.anticheat:
        with (target / '使用说明.txt').open('a', encoding='utf-8') as help_file:
            help_file.write('\n反作弊可选版：默认关闭。服主通过签名 AntiCheat.Enabled 配置开启后，普通启动时保护助手请求 Windows 管理员授权；以管理员身份启动登录器时直接启动保护助手，游戏沿用管理员权限。保护期间锁定资源并检查配置的进程和模块规则；退出登录器会结束其启动的游戏。本机记录不自动上传。\n')
    files = {}
    for path in sorted(target.rglob("*")):
        if path.is_file():
            files[path.relative_to(target).as_posix()] = hashlib.sha256(path.read_bytes()).hexdigest()
    (target / "SHA256SUMS.txt").write_text("".join(f"{sha}  {path}\n" for path, sha in files.items()), encoding="utf-8")
    archive = target.with_name(target.name + ".zip")
    update = target.with_name(target.name + "-app-update.zip")
    if archive.exists() or update.exists():
        raise SystemExit("Archive already exists; preserving it")
    for path, base in ((archive, target.parent), (update, target / "app")):
        entries = target.rglob("*") if path == archive else (target / "app").rglob("*")
        with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
            for entry in sorted(entries):
                if entry.is_file():
                    z.write(entry, entry.relative_to(base))
        with zipfile.ZipFile(path) as z:
            if z.testzip() is not None:
                raise RuntimeError("ZIP integrity check failed")
    receipt = {"version": args.version, "directory": str(target), "complete_bytes": sum(x.stat().st_size for x in target.rglob("*") if x.is_file()), "zip_bytes": archive.stat().st_size, "zip_sha256": hashlib.sha256(archive.read_bytes()).hexdigest(), "update_bytes": update.stat().st_size, "files": files}
    receipt['buildFlavor'] = flavor
    receipt['serverProfile'] = server_profile
    (ROOT / "runtime/flutter-build" / flavor / "build-receipt.json").write_text(json.dumps(receipt, ensure_ascii=False, indent=2), encoding="utf-8")
    (ROOT / "runtime/flutter-build/build-receipt.json").write_text(json.dumps(receipt, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps({k: v for k, v in receipt.items() if k != "files"}, ensure_ascii=False))


if __name__ == "__main__":
    main()
