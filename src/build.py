# SPDX-License-Identifier: GPL-3.0-only
# Copyright (C) 2026 blackhker and contributors

"""Run with 64-bit CPython 3.12 on Windows. No packages are downloaded."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
from functools import lru_cache
import shutil
import struct
import subprocess
import sys
import tempfile
import zipfile
from urllib.parse import urlparse

SRC = Path(__file__).resolve().parent
ROOT = SRC.parent
VERSION = re.search(r'const string Version = "([0-9.]+)"', (SRC/"Release.cs").read_text("utf-8"))[1]
PREVIOUS_NAME = re.search(r'const string PreviousName = "([^"]+)"', (SRC/"Release.cs").read_text("utf-8"))[1]


def latest(directory):
    return max(directory.iterdir(), key=lambda p: tuple(map(int, p.name.split("."))))


@lru_cache(maxsize=1)
def visual_studio():
    pf86 = Path(os.environ["ProgramFiles(x86)"])
    vswhere = pf86 / "Microsoft Visual Studio/Installer/vswhere.exe"
    return Path(subprocess.check_output([vswhere, "-latest", "-products", "*", "-requires",
                                  "Microsoft.VisualStudio.Component.VC.Tools.x86.x64",
                                  "Microsoft.Component.MSBuild", "-property", "installationPath"], text=True).strip())


def compile_native(output, work):
    compiler = latest(visual_studio() / "VC/Tools/MSVC")
    sdk = Path(os.environ["ProgramFiles(x86)"]) / "Windows Kits/10"
    includes = latest(sdk / "Include")
    libs = sdk / "Lib" / includes.name
    env = os.environ.copy()
    env["INCLUDE"] = os.pathsep.join(map(str, [compiler/"include"] +
                            [includes/n for n in ("ucrt", "shared", "um", "winrt", "cppwinrt")]))
    env["LIB"] = os.pathsep.join(map(str, (compiler/"lib/x64", libs/"ucrt/x64", libs/"um/x64")))
    tools = compiler / "bin/Hostx64/x64"
    env["PATH"] = str(tools) + os.pathsep + env["PATH"]
    subprocess.run([tools/"cl.exe", "/nologo", "/O2", "/MT", "/EHsc", "/std:c++17", "/W4",
                    "/utf-8", "/LD", str(SRC/"native/audio.cpp"), "/link", "/INCREMENTAL:NO",
                    "/OUT:" + str(output), "mmdevapi.lib", "ole32.lib", "bcrypt.lib",
                    "uuid.lib", "runtimeobject.lib"], cwd=work, env=env, check=True)


def csc(output, sources, resources=(), references=(), options=(), target="winexe"):
    framework = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319"
    compiler = visual_studio()/"MSBuild/Current/Bin/Roslyn/csc.exe"
    subprocess.run([compiler, "/nologo", "/noconfig", "/nostdlib+", "/langversion:7.3", "/optimize+", "/target:"+target,
                    "/platform:x64", "/utf8output", "/codepage:65001", "/out:" + str(output),
                    *["/reference:" + str(framework / r) for r in ("mscorlib.dll", *references)],
                    *["/resource:" + str(path) + "," + name for path, name in resources],
                    *options, *map(str, sources)], check=True)


def make_signer(thumbprint, timestamp_url):
    """Use an existing CurrentUser\\My certificate; no private keys are exported."""
    thumbprint = re.sub(r"\s", "", thumbprint)
    if not re.fullmatch(r"[0-9a-fA-F]{40}", thumbprint):
        raise ValueError("签名证书指纹必须是 40 位十六进制 SHA-1 指纹。")
    url = urlparse(timestamp_url)
    if url.scheme not in ("https", "http") or not url.netloc or url.username or url.password:
        raise ValueError("时间戳服务必须是有效的 HTTP/HTTPS 地址。")
    sdk = Path(os.environ["ProgramFiles(x86)"]) / "Windows Kits/10/bin"
    candidates = [p for p in sdk.glob("*/x64/signtool.exe") if re.fullmatch(r"[0-9.]+", p.parent.parent.name)]
    if not candidates:
        raise FileNotFoundError("未找到 Windows SDK 的 x64 signtool.exe。")
    tool = max(candidates, key=lambda p: tuple(map(int, p.parent.parent.name.split("."))))

    def sign(path):
        subprocess.run([tool, "sign", "/s", "My", "/sha1", thumbprint, "/fd", "SHA256",
                        "/tr", timestamp_url, "/td", "SHA256", "/d", "TuneRelay", str(path)], check=True)
        subprocess.run([tool, "verify", "/pa", "/all", str(path)], check=True)
    return sign


def write_update_manifest(installer, tag):
    packages = [installer, installer.with_suffix(".msi")]
    assets = []
    for package in packages:
        payload = package.read_bytes()
        assets.append({"name": package.name, "state": "uploaded", "size": len(payload),
                       "digest": "sha256:" + hashlib.sha256(payload).hexdigest(),
                       "browser_download_url": "https://github.com/BLACKHKER/TuneRelay/releases/download/" + tag + "/" + package.name})
    manifest = ROOT / "update.json"
    manifest.write_text(json.dumps({
        "tag_name": tag, "draft": False, "prerelease": False,
        "assets": assets
    }, indent=2) + "\n", encoding="utf-8")
    print(manifest)


def build(stage, work, tag, signer=None):
    engine = stage / "engine"
    engine.mkdir(parents=True, exist_ok=True)
    for name in ("LICENSE", "NOTICE"):
        shutil.copyfile(ROOT / name, stage / name)
    compile_native(engine/"TuneRelay.Native.dll", work)
    from packaging_win import make_icon, compile_gui, make_installer
    icon = work / "TuneRelay.ico"
    make_icon(icon)
    csc(engine/"TuneRelay.Audio.exe", [SRC/"Release.cs", *sorted((SRC/"audio").glob("*.cs"))],
        references=["System.dll","System.Core.dll","System.Numerics.dll","System.Web.Extensions.dll"],
        options=["/unsafe+", "/win32icon:"+str(icon), "/win32manifest:"+str(SRC/"desktop/app.manifest")], target="exe")
    compile_gui(stage, icon)
    if signer:
        for path in sorted(stage.rglob("*")):
            if path.suffix.lower() in (".exe", ".dll"):
                signer(path)
    make_installer(stage, work, icon, signer)
    portable = ROOT / ("TuneRelay-Portable-"+VERSION+"-x64.zip")
    with zipfile.ZipFile(portable, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
        for path in sorted(stage.rglob("*")):
            if path.is_file():
                archive.write(path, path.relative_to(stage))
    print(portable)
    write_update_manifest(ROOT / ("TuneRelay-Setup-"+VERSION+"-x64.exe"), tag)
    if not signer:
        print("构建未签名。Microsoft Store 的 MSI/EXE 提交要求安装包及内部 EXE/DLL 均具有可信代码签名。")


if __name__ == "__main__":
    if sys.version_info[:2] != (3, 12) or struct.calcsize("P") != 8:
        raise SystemExit("请用 Windows x64 CPython 3.12 构建。")
    parser = argparse.ArgumentParser()
    parser.add_argument("--stage", type=Path, help="保留可直接运行的程序目录")
    parser.add_argument("--tag", default="v"+VERSION, choices=["v"+VERSION, VERSION], help="与 GitHub Release 的标签完全一致")
    parser.add_argument("--sign-thumbprint", help="使用当前用户 My 证书存储中的代码签名证书指纹签名所有 EXE、DLL、MSI")
    parser.add_argument("--timestamp-url", help="RFC 3161 时间戳服务地址，默认 http://timestamp.digicert.com")
    args = parser.parse_args()
    if args.timestamp_url and not args.sign_thumbprint:
        parser.error("--timestamp-url 需要同时指定 --sign-thumbprint")
    signer = make_signer(args.sign_thumbprint, args.timestamp_url or "http://timestamp.digicert.com") if args.sign_thumbprint else None
    with tempfile.TemporaryDirectory(prefix="tunerelay-build-") as temp:
        work = Path(temp)
        stage = work/"app"
        build(stage, work, args.tag, signer)
        if args.stage:
            shutil.copytree(stage, args.stage.resolve(), dirs_exist_ok=True)
