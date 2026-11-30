"""Create local test artifacts only. Does not publish releases or install certificates."""
import argparse
from datetime import datetime, timezone
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import plistlib
import re
import shutil
import subprocess
import sys
import zipfile

ROOT = Path(__file__).resolve().parents[1]
VERSION = "0.5.12"


def run(*args):
    subprocess.run([str(a) for a in args], cwd=ROOT, check=True)


def reset_artifact_directory(path, artifacts):
    resolved = path.resolve()
    if not resolved.is_relative_to(artifacts.resolve()) or resolved == artifacts.resolve():
        raise ValueError(f"Refusing to clean a path outside the artifact directory: {resolved}")
    if path.exists():
        shutil.rmtree(path)
    path.mkdir(parents=True)


def copy_winui_resources(build_output, output):
    # Unpackaged WinUI publish can omit the app PRI/XBF payload. Preserve the
    # normal build's application resources beside the published executable.
    pri = build_output / "MiPlay.Windows.pri"
    xbf_files = list(build_output.rglob("*.xbf"))
    if not pri.is_file() or not xbf_files:
        raise RuntimeError("The Windows build did not produce the WinUI application PRI/XBF resources")
    shutil.copy2(pri, output / pri.name)
    for path in xbf_files:
        destination = output / path.relative_to(build_output)
        destination.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(path, destination)


def copy_windows_webp(library, source, output, resources):
    """Copy the private codec and its original upstream notices, never system DLLs."""
    shutil.copy2(library, output / library.name)
    notices = resources / "third-party/libwebp"
    notices.mkdir(parents=True, exist_ok=True)
    for name in ("COPYING", "PATENTS", "AUTHORS"):
        shutil.copy2(source / name, notices / name)
    shutil.copy2(ROOT / "scripts/prepare-desktop-webp-windows.py", notices / "build-recipe.py")
    shutil.copy2(library.parent / "build-info.json", notices / "build-info.json")


def main():
    global VERSION
    parser = argparse.ArgumentParser()
    parser.add_argument("platform", choices=["macos", "windows"])
    parser.add_argument("--version", default=VERSION, help="Unique local build version")
    args = parser.parse_args()
    if not re.fullmatch(r"\d+\.\d+\.\d+(?:-[A-Za-z0-9][A-Za-z0-9.-]*)?", args.version):
        parser.error("Version must have the form 0.7.0 or 0.7.0-preview.1")
    VERSION = args.version
    if args.platform == "windows" and sys.platform != "win32":
        parser.error("The WinUI 3 Windows package must be built on Windows with the .NET 10 SDK")
    spec = importlib.util.spec_from_file_location("ffmpeg_dependency", ROOT / "scripts/prepare-desktop-ffmpeg.py")
    dependency = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(dependency)
    ffmpeg, archive = dependency.prepare(args.platform)
    if args.platform == "windows":
        webp_spec = importlib.util.spec_from_file_location("webp_windows_dependency", ROOT / "scripts/prepare-desktop-webp-windows.py")
        webp_dependency = importlib.util.module_from_spec(webp_spec)
        webp_spec.loader.exec_module(webp_dependency)
        # Prepare before MSBuild evaluates the native Content items, so both
        # normal build and publish receive the same self-contained codec.
        webp_library, webp_source = webp_dependency.prepare()
    rid = "osx-arm64" if args.platform == "macos" else "win-x64"
    artifacts = ROOT / "artifacts/desktop"
    stage = artifacts / VERSION / rid
    reset_artifact_directory(stage, artifacts)
    if args.platform == "macos":
        app = stage / "MiPlay Desktop.app"
        output = app / "Contents/MacOS"
        resources = app / "Contents/Resources"
        resources.mkdir(parents=True)
    else:
        output = stage / "MiPlayDesktop"
        resources = output
    output.mkdir(parents=True)
    dotnet = os.environ.get("MIPLAY_DOTNET", "dotnet")
    project = "src/MiPlay.Engine/MiPlay.Engine.csproj" if args.platform == "macos" else "src/MiPlay.Windows/MiPlay.Windows.csproj"
    publish = [dotnet, "publish", project,
               "-c", "Release", "-r", rid, "--self-contained", "true", "-o", str(output), "-m:1", "-p:UseSharedCompilation=false", f"-p:Version={VERSION}"]
    if args.platform == "windows":
        build_output = artifacts / "build" / VERSION / rid
        reset_artifact_directory(build_output, artifacts)
        windows_properties = ["-p:Platform=x64", "-p:WindowsAppSDKSelfContained=true",
                              "-p:PublishSingleFile=false", "-p:DebugType=None", "-p:DebugSymbols=false"]
        run(dotnet, "build", project, "-c", "Release", "-r", rid, "--self-contained", "true",
            "-o", build_output, "-m:1", "-p:UseSharedCompilation=false", f"-p:Version={VERSION}", *windows_properties)
        publish += windows_properties
    else:
        # Keep managed PE assemblies inside the apphost rather than treating
        # loose .dll files in Contents/MacOS as unsigned nested native code.
        publish += ["-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=false", "-p:DebugType=None"]
    run(*publish)
    if args.platform == "windows":
        copy_winui_resources(build_output, output)
        copy_windows_webp(webp_library, webp_source, output, resources)
        for binary in ffmpeg.parent.iterdir():
            if binary.name == "ffmpeg.exe" or binary.suffix.lower() == ".dll":
                shutil.copy2(binary, output / binary.name)
        notices = resources / "third-party/ffmpeg"
        notices.mkdir(parents=True)
        for path in ffmpeg.parent.parent.iterdir():
            if path.is_file(): shutil.copy2(path, notices / path.name)
        if sys.platform == "win32":
            encoders = subprocess.check_output([str(output / "ffmpeg.exe"), "-hide_banner", "-encoders"], text=True)
            if "aac_mf" not in encoders: raise RuntimeError("Packaged Windows FFmpeg does not provide aac_mf")
            run(output / "MiPlay.Windows.exe", "--self-check")
    else:
        run("bash", "native/macos/build.sh", output)
        run("bash", "native/macos/build-app.sh", output)
        webp_notices = resources / "third-party/libwebp"
        webp_notices.mkdir(parents=True)
        webp_source = ROOT / "artifacts/dependencies/webp/libwebp-1.6.0"
        for name in ("COPYING", "PATENTS", "AUTHORS"):
            shutil.copy2(webp_source / name, webp_notices / name)
        shutil.copy2(ROOT / "scripts/prepare-desktop-webp.py", webp_notices / "build-recipe.py")
        media_notices = resources / "third-party/mediaremote-adapter"
        media_notices.mkdir(parents=True)
        shutil.copy2(ROOT / "native/macos/MediaRemote/vendor/LICENSE", media_notices / "LICENSE")
        shutil.copy2(ROOT / "native/macos/MediaRemote/README.md", media_notices / "README.md")
        shutil.copy2(ffmpeg, output / "ffmpeg")
        notices = resources / "third-party/ffmpeg"
        notices.mkdir(parents=True)
        shutil.copy2(archive, notices / archive.name)
        shutil.copy2(ffmpeg.parent / "COPYING.LGPLv2.1", notices / "COPYING.LGPLv2.1")
        shutil.copy2(ROOT / "scripts/prepare-desktop-ffmpeg.py", notices / "build-recipe.py")
        with (app / "Contents/Info.plist").open("wb") as file:
            plistlib.dump({"CFBundleName": "MiPlay Desktop", "CFBundleDisplayName": "MiPlay Desktop",
                          "CFBundleIdentifier": "com.zrim.miplaydesktop", "CFBundleExecutable": "MiPlay.Desktop",
                          "CFBundlePackageType": "APPL", "CFBundleShortVersionString": VERSION, "CFBundleVersion": "14",
                          "LSMinimumSystemVersion": "14.2", "NSHighResolutionCapable": True, "LSMultipleInstancesProhibited": True,
                          "NSAudioCaptureUsageDescription": "捕获电脑正在播放的声音，并投放到你选择的小米妙播音箱。",
                          "NSLocalNetworkUsageDescription": "查找并连接同一局域网中的小米妙播音箱。",
                          "NSAppleEventsUsageDescription": "读取音乐应用当前歌曲信息，以获取对应的高清封面及歌词，并投放到所选设备。不会通过此权限操作播放。",
                          "NSBonjourServices": ["_mi-connect._udp"]}, file)
        macho = {b"\xcf\xfa\xed\xfe", b"\xfe\xed\xfa\xcf", b"\xca\xfe\xba\xbe"}
        executable = output / "MiPlay.Desktop"
        for binary in output.rglob("*"):
            if binary.is_file():
                with binary.open("rb") as file: magic = file.read(4)
                if magic in macho and binary != executable: run("codesign", "--force", "--sign", "-", binary)
                elif magic not in macho:
                    if binary.suffix == ".dll": raise RuntimeError(f"Unexpected loose managed assembly: {binary}")
                    shutil.move(binary, resources / binary.name)
    shutil.copy2(ROOT / "packaging/desktop-dependencies.json", resources / "dependencies.json")
    shutil.copy2(ROOT / "docs/desktop-validation.md", resources / "VALIDATION.md")
    (resources / "TEST-BUILD.txt").write_text(
        "个人测试构建；真机兼容性、两小时播放和 Windows 安装验收尚需独立确认。\n"
        "上游主程序复用授权待确认。本测试包不代表公开分发许可。\n"
        "FFmpeg 为独立进程；来源与校验值见 dependencies.json，许可见 third-party。\n", encoding="utf-8")
    try:
        commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True, stderr=subprocess.DEVNULL).strip()
        dirty = bool(subprocess.check_output(["git", "status", "--porcelain", "--untracked-files=no"], cwd=ROOT, text=True).strip())
    except (FileNotFoundError, subprocess.CalledProcessError):
        commit, dirty = "unversioned", None
    (resources / "build-info.json").write_text(json.dumps({
        "source_commit": commit, "working_tree_dirty": dirty, "runtime": rid, "app_version": VERSION,
        "built_at_utc": datetime.now(timezone.utc).isoformat(),
        "speaker_hardware_validation": "pending", "public_release": False
    }, indent=2), encoding="utf-8")
    # Resource files must be present before the final bundle signature.
    if args.platform == "macos":
        run("codesign", "--force", "--sign", "-", executable)
        run("codesign", "--force", "--sign", "-", app)
        run("codesign", "--verify", "--deep", "--strict", app)
        run(executable, "--self-check")
    destination = artifacts / f"MiPlayDesktop-{VERSION}-{rid}.zip"
    destination.unlink(missing_ok=True)
    if args.platform == "macos":
        run("ditto", "-c", "-k", "--sequesterRsrc", "--keepParent", app, destination)
    else:
        with zipfile.ZipFile(destination, "w", zipfile.ZIP_DEFLATED) as zipped:
            for path in stage.rglob("*"):
                if path.is_file(): zipped.write(path, path.relative_to(stage))
    checksum = hashlib.sha256(destination.read_bytes()).hexdigest()
    destination.with_suffix(".zip.sha256").write_text(f"{checksum}  {destination.name}\n")
    print(destination)


if __name__ == "__main__":
    main()
