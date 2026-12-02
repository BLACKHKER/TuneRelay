"""Run with 64-bit CPython 3.12 on Windows. No packages are downloaded."""
import argparse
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

SRC = Path(__file__).resolve().parent
ROOT = SRC.parent
VERSION = re.search(r'const string Version = "([0-9.]+)"', (SRC/"Release.cs").read_text("utf-8"))[1]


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


def build(stage, work):
    engine = stage / "engine"
    engine.mkdir(parents=True, exist_ok=True)
    compile_native(engine/"PodRelay.Native.dll", work)
    from packaging_win import make_icon, compile_gui, make_installer
    icon = work / "PodRelay.ico"
    make_icon(icon)
    csc(engine/"PodRelay.Audio.exe", [SRC/"Release.cs", *sorted((SRC/"audio").glob("*.cs"))],
        references=["System.dll","System.Core.dll","System.Numerics.dll","System.Web.Extensions.dll"],
        options=["/unsafe+", "/win32icon:"+str(icon), "/win32manifest:"+str(SRC/"desktop/app.manifest")], target="exe")
    compile_gui(stage, icon)
    make_installer(stage, work, icon)
    portable = ROOT / ("PodRelay-Portable-"+VERSION+"-x64.zip")
    with zipfile.ZipFile(portable, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
        for path in sorted(stage.rglob("*")):
            if path.is_file():
                archive.write(path, path.relative_to(stage))
    print(portable)


if __name__ == "__main__":
    if sys.version_info[:2] != (3, 12) or struct.calcsize("P") != 8:
        raise SystemExit("请用 Windows x64 CPython 3.12 构建。")
    parser = argparse.ArgumentParser()
    parser.add_argument("--stage", type=Path, help="保留可直接运行的程序目录")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="podrelay-build-") as temp:
        work = Path(temp)
        stage = work/"app"
        build(stage, work)
        if args.stage:
            shutil.copytree(stage, args.stage.resolve(), dirs_exist_ok=True)
