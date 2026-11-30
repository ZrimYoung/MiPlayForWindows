"""Build the pinned Windows x64 WebP codec with MSVC and a static CRT.

Only the encoder/decoder and their static SharpYUV dependency are built. No
image tools, mux/demux libraries, system codecs, or installed VC runtime are
required by the resulting libMiPlayWebP.dll. All generated files stay in artifacts.
"""
import argparse
import ctypes
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import sys
import tarfile

ROOT = Path(__file__).resolve().parents[1]
CACHE = ROOT / "artifacts/dependencies/webp-windows"
EXPORTS = ("WebPEncodeBGRA", "WebPFree", "WebPGetInfo", "WebPDecodeBGRAInto",
           "WebPGetFeaturesInternal", "WebPGetEncoderVersion", "WebPGetDecoderVersion")
LIBRARY = "libMiPlayWebP.dll"


def digest(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def reset_generated_directory(path):
    resolved = path.resolve()
    if resolved == CACHE.resolve() or not resolved.is_relative_to(CACHE.resolve()):
        raise ValueError(f"Refusing to clean outside the WebP build cache: {resolved}")
    if path.exists():
        shutil.rmtree(path)


def msvc_environment():
    installer = Path(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)"))
    vswhere = installer / "Microsoft Visual Studio/Installer/vswhere.exe"
    if not vswhere.is_file():
        raise RuntimeError("Visual Studio C++ Build Tools are required (vswhere.exe was not found)")
    location = subprocess.check_output([
        str(vswhere), "-latest", "-products", "*", "-requires",
        "Microsoft.VisualStudio.Component.VC.Tools.x86.x64", "-property", "installationPath"
    ], text=True).strip()
    devcmd = Path(location) / "Common7/Tools/VsDevCmd.bat"
    if not location or not devcmd.is_file():
        raise RuntimeError("Install the Visual Studio C++ x64 tools and Windows SDK before building WebP")
    # cmd.exe handles the batch file only; no file deletion/moving is sent to it.
    command = f'call "{devcmd}" -no_logo -arch=x64 -host_arch=x64 >nul && set'
    comspec = os.environ.get("COMSPEC", r"C:\Windows\System32\cmd.exe")
    output = subprocess.check_output(f'"{comspec}" /d /s /c "{command}"', text=True)
    # Windows environment names are case-insensitive. Avoid retaining both the
    # original PATH and VsDevCmd's Path, which would hide cl/nmake from Python.
    env = {key.upper(): value for key, value in os.environ.items()}
    for line in output.splitlines():
        key, separator, value = line.partition("=")
        if separator and key:
            env[key.upper()] = value
    for key in ("CL", "_CL_", "LINK", "_LINK_"):
        env.pop(key, None)
    if env.get("VSCMD_ARG_TGT_ARCH") != "x64":
        raise RuntimeError("VsDevCmd did not configure an x64 compiler")
    for name in ("cl.exe", "nmake.exe", "link.exe", "dumpbin.exe"):
        if not shutil.which(name, path=env.get("PATH")):
            raise RuntimeError(f"The selected C++ toolchain does not provide {name}")
    return env


def source_archive(spec):
    archive = CACHE / f"libwebp-{spec['version']}.tar.gz"
    if not archive.is_file():
        temporary = archive.with_suffix(archive.suffix + ".download")
        system_curl = Path(os.environ.get("SystemRoot", r"C:\Windows")) / "System32/curl.exe"
        curl = str(system_curl) if system_curl.is_file() else shutil.which("curl.exe")
        if not curl:
            raise RuntimeError("curl.exe is required to download the pinned WebP source")
        subprocess.run([curl, "-fL", "--retry", "3", "--connect-timeout", "15", "--max-time", "180",
                        "--proto", "=https", "--proto-redir", "=https", spec["url"], "-o", str(temporary)], check=True)
        if digest(temporary) != spec["sha256"]:
            raise RuntimeError(f"WebP source checksum mismatch: {temporary}")
        temporary.replace(archive)
    if digest(archive) != spec["sha256"]:
        raise RuntimeError(f"WebP source checksum mismatch: {archive}")
    return archive


def extract_source(archive, source):
    reset_generated_directory(source)
    with tarfile.open(archive) as tar:
        members = tar.getmembers()
        for member in members:
            target = (CACHE / member.name).resolve()
            if not target.is_relative_to(source.resolve()) or not (member.isfile() or member.isdir()):
                raise RuntimeError(f"Unexpected entry in the pinned source archive: {member.name}")
        # The archive is pinned and every path/type was checked above. The data
        # filter supplies additional protection on Python versions that offer it.
        if hasattr(tarfile, "data_filter"):
            tar.extractall(CACHE, members=members, filter="data")
        else:
            tar.extractall(CACHE, members=members)


def validate_x64(path):
    data = Path(path).read_bytes()
    if data[:2] != b"MZ" or len(data) < 64:
        raise RuntimeError("WebP output is not a Windows PE library")
    offset = struct.unpack_from("<I", data, 60)[0]
    if offset + 24 > len(data) or data[offset:offset + 4] != b"PE\0\0":
        raise RuntimeError("WebP output has an invalid PE header")
    machine = struct.unpack_from("<H", data, offset + 4)[0]
    characteristics = struct.unpack_from("<H", data, offset + 22)[0]
    if machine != 0x8664 or not characteristics & 0x2000:
        raise RuntimeError("WebP output must be an AMD64 DLL")


def smoke(path):
    """Exercise the actual C ABI with padded BGRA pixels, alpha and invalid input."""
    validate_x64(path)
    library = ctypes.CDLL(str(Path(path).resolve()))
    for name in EXPORTS:
        getattr(library, name)
    library.WebPGetEncoderVersion.restype = ctypes.c_int
    library.WebPGetDecoderVersion.restype = ctypes.c_int
    if library.WebPGetEncoderVersion() != 0x010600 or library.WebPGetDecoderVersion() != 0x010600:
        raise RuntimeError("Unexpected WebP encoder/decoder version")
    byte_pointer = ctypes.POINTER(ctypes.c_uint8)
    library.WebPEncodeBGRA.argtypes = [byte_pointer, ctypes.c_int, ctypes.c_int, ctypes.c_int,
                                       ctypes.c_float, ctypes.POINTER(ctypes.c_void_p)]
    library.WebPEncodeBGRA.restype = ctypes.c_size_t
    library.WebPFree.argtypes = [ctypes.c_void_p]
    library.WebPFree.restype = None
    library.WebPGetInfo.argtypes = [byte_pointer, ctypes.c_size_t, ctypes.POINTER(ctypes.c_int), ctypes.POINTER(ctypes.c_int)]
    library.WebPGetInfo.restype = ctypes.c_int
    library.WebPDecodeBGRAInto.argtypes = [byte_pointer, ctypes.c_size_t, byte_pointer, ctypes.c_size_t, ctypes.c_int]
    library.WebPDecodeBGRAInto.restype = ctypes.c_void_p
    width, height = 19, 13
    stride = width * 4 + 8
    pixels = (ctypes.c_uint8 * (stride * height))()
    for y in range(height):
        for x in range(width):
            pixels[y * stride + x * 4:y * stride + x * 4 + 4] = [x * 11, y * 17, 121, (x * 13 + y * 7) % 256]
    encoded = ctypes.c_void_p()
    size = library.WebPEncodeBGRA(pixels, width, height, stride, 90, ctypes.byref(encoded))
    try:
        if not encoded.value or size <= 20:
            raise RuntimeError("WebP BGRA encoding failed")
        data = ctypes.string_at(encoded, size)
    finally:
        if encoded.value:
            library.WebPFree(encoded)
    compressed = (ctypes.c_uint8 * len(data)).from_buffer_copy(data)
    actual_width, actual_height = ctypes.c_int(), ctypes.c_int()
    if data[:4] != b"RIFF" or data[8:12] != b"WEBP" or not library.WebPGetInfo(
            compressed, len(data), ctypes.byref(actual_width), ctypes.byref(actual_height)):
        raise RuntimeError("WebP encoded output has an invalid header")
    if (actual_width.value, actual_height.value) != (width, height):
        raise RuntimeError("WebP dimensions did not survive the round trip")
    decoded = (ctypes.c_uint8 * len(pixels))()
    if not library.WebPDecodeBGRAInto(compressed, len(data), decoded, len(decoded), stride):
        raise RuntimeError("WebP BGRA decoding failed")
    if any(decoded[y * stride + x * 4 + 3] != pixels[y * stride + x * 4 + 3]
           for y in range(height) for x in range(width)):
        raise RuntimeError("WebP alpha did not survive the round trip")
    invalid = (ctypes.c_uint8 * 4)(1, 2, 3, 4)
    if library.WebPGetInfo(invalid, 4, None, None) or library.WebPDecodeBGRAInto(invalid, 4, decoded, len(decoded), stride):
        raise RuntimeError("WebP accepted invalid compressed input")
    return {"round_trip": "BGRA with alpha and padded stride", "width": width, "height": height,
            "encoded_bytes": len(data), "invalid_input_rejected": True}


def prepare():
    if sys.platform != "win32":
        raise RuntimeError("The Windows WebP library must be built on Windows with MSVC x64")
    spec = json.loads((ROOT / "packaging/desktop-dependencies.json").read_text(encoding="utf-8"))["webp"]
    CACHE.mkdir(parents=True, exist_ok=True)
    archive = source_archive(spec)
    source = CACHE / f"libwebp-{spec['version']}"
    library = CACHE / LIBRARY
    env = msvc_environment()
    configuration = {"source_sha256": spec["sha256"], "recipe_sha256": digest(__file__),
                     "architecture": "x64", "crt": "static", "msvc_version": env.get("VCTOOLSVERSION"),
                     "exports": list(EXPORTS)}
    stamp = CACHE / "build-info.json"
    try:
        previous = json.loads(stamp.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        previous = {}
    if previous.get("configuration") != configuration or not library.is_file() or digest(library) != previous.get("library_sha256"):
        extract_source(archive, source)
        reset_generated_directory(CACHE / "obj")
        staging = CACHE / "staging"
        reset_generated_directory(staging)
        staging.mkdir()
        definition = staging / "MiPlayWebP.def"
        definition.write_text("LIBRARY libMiPlayWebP\nEXPORTS\n " + "\n ".join(EXPORTS) + "\n", encoding="ascii")
        def tool(name):
            return shutil.which(name, path=env["PATH"])
        with (CACHE / "build.log").open("w", encoding="utf-8") as log:
            subprocess.run([tool("nmake.exe"), "/nologo", "/f", "Makefile.vc", "CFG=release-static",
                            "ARCH=x64", "RTLIBCFG=static", r"..\obj\release-static\x64\lib\libwebp.lib"],
                           cwd=source, env=env, stdout=log, stderr=subprocess.STDOUT, check=True)
            libraries = CACHE / "obj/release-static/x64/lib"
            subprocess.run([tool("link.exe"), "/DLL", "/NOLOGO", "/MACHINE:X64", "/OPT:REF", "/OPT:ICF",
                            "/INCREMENTAL:NO", "/DYNAMICBASE", "/NXCOMPAT", "/Brepro", "/OUT:" + str(staging / LIBRARY),
                            "/IMPLIB:" + str(staging / "libMiPlayWebP.lib"), "/DEF:" + str(definition),
                            str(libraries / "libwebp.lib"), str(libraries / "libsharpyuv.lib")],
                           cwd=staging, env=env, stdout=log, stderr=subprocess.STDOUT, check=True)
        validate_x64(staging / LIBRARY)
        for action in ("headers", "exports", "dependents"):
            report = subprocess.check_output([tool("dumpbin.exe"), "/nologo", "/" + action, str(staging / LIBRARY)], env=env, text=True)
            (CACHE / f"{action}.txt").write_text(report, encoding="utf-8")
            if action == "exports" and any(not re.search(r"\b" + name + r"\b", report) for name in EXPORTS):
                raise RuntimeError("The WebP DLL does not export every required C function")
            if action == "dependents":
                imports = re.findall(r"^\s+([\w.-]+\.dll)\s*$", report, re.MULTILINE | re.IGNORECASE)
                if not imports or {name.lower() for name in imports} != {"kernel32.dll"}:
                    raise RuntimeError(f"Unexpected WebP runtime dependency: {imports}")
        # Keep the previous usable DLL until a successful build has been checked.
        (staging / LIBRARY).replace(library)
        stamp.write_text(json.dumps({"configuration": configuration, "source_url": spec["url"],
                                    "library_sha256": digest(library), "library_bytes": library.stat().st_size}, indent=2) + "\n", encoding="utf-8")
    if not all((source / name).is_file() for name in ("COPYING", "PATENTS", "AUTHORS")):
        extract_source(archive, source)
    notices = CACHE / "licenses"
    notices.mkdir(exist_ok=True)
    for name in ("COPYING", "PATENTS", "AUTHORS"):
        shutil.copy2(source / name, notices / name)
    result = smoke(library)
    (CACHE / "smoke.json").write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    print(f"Windows WebP {spec['version']} x64/static CRT: {library}")
    return library, source


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--smoke-only", action="store_true", help="Verify an existing DLL without rebuilding")
    args = parser.parse_args()
    if args.smoke_only:
        print(json.dumps(smoke(CACHE / LIBRARY), indent=2))
    else:
        prepare()
