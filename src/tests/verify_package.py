# SPDX-License-Identifier: GPL-3.0-only
# Copyright (C) 2026 blackhker and contributors

"""Extract the released EXE/MSI/CAB and compare it with the portable build."""
import argparse
import ctypes as c
import hashlib
import json
import msilib
from pathlib import Path
import subprocess
import tempfile
import zipfile


def cabinet(msi, dest):
    api = c.WinDLL("msi")
    handle = c.c_uint
    ref = c.POINTER(handle)
    signatures = {
        "MsiOpenDatabaseW": [c.c_wchar_p,c.c_void_p,ref],
        "MsiDatabaseOpenViewW": [handle,c.c_wchar_p,ref],
        "MsiViewExecute": [handle,handle],
        "MsiViewFetch": [handle,ref],
        "MsiRecordReadStream": [handle,c.c_uint,c.c_void_p,ref],
        "MsiCloseHandle": [handle],
    }
    for name, types in signatures.items():
        fn = getattr(api,name)
        fn.argtypes, fn.restype = types, c.c_uint
    db, view, record = handle(),handle(),handle()
    def check(status):
        if status:
            raise RuntimeError("Windows Installer error "+str(status))
    try:
        check(api.MsiOpenDatabaseW(str(msi),None,c.byref(db)))
        check(api.MsiDatabaseOpenViewW(db,"SELECT `Data` FROM `_Streams` WHERE `Name`='AppFiles'",c.byref(view)))
        check(api.MsiViewExecute(view,0))
        check(api.MsiViewFetch(view,c.byref(record)))
        buf = c.create_string_buffer(65536)
        with dest.open("wb") as out:
            while True:
                size = handle(len(buf))
                check(api.MsiRecordReadStream(record,1,buf,c.byref(size)))
                if not size.value:
                    break
                out.write(buf.raw[:size.value])
    finally:
        for item in (record,view,db):
            if item.value:
                api.MsiCloseHandle(item)


def rows(db, table, fields):
    columns = ", ".join(f"`{key}`" for key in fields)
    view = db.OpenView(f"SELECT {columns} FROM `{table}`")
    view.Execute(None)
    try:
        while (row := view.Fetch()) is not None:
            yield tuple(row.GetString(i) for i in range(1,len(fields)+1))
    finally:
        view.Close()


def verify(exe, portable, output, manifest=None, standalone=None):
    with tempfile.TemporaryDirectory() as temp:
        work = Path(temp)
        msi = work/"product.msi"
        subprocess.run([str(exe),"--extract",str(msi)],check=True,timeout=15)
        # Repairs must see the identical source package every time the EXE runs.
        repeated = work/"repeat.msi"
        subprocess.run([str(exe),"--extract",str(repeated)],check=True,timeout=15)
        assert msi.read_bytes() == repeated.read_bytes(), "MSI changes on repeated extraction (SecureRepair failure)"
        if standalone:
            assert standalone.read_bytes() == msi.read_bytes(), "Standalone MSI differs from the EXE's complete primary package"
            print("Verified standalone MSI is byte-identical to the embedded MSI (same product and payload).")
        cab = work/"payload.cab"
        cabinet(msi,cab)
        flat = work/"raw"
        flat.mkdir()
        subprocess.run(["expand.exe",str(cab),"-F:*",str(flat)],check=True,stdout=subprocess.DEVNULL)
        db = msilib.OpenDatabase(str(msi),msilib.MSIDBOPEN_READONLY)
        try:
            dirs = {key:(parent,name.split("|")[-1]) for key,parent,name in
                    rows(db,"Directory",("Directory","Directory_Parent","DefaultDir"))}
            components = dict(rows(db,"Component",("Component","Directory_")))
            assert dirs["INSTALLDIR"] == ("ProgramsRoot","TuneRelay")
            assert dirs["ProgramsRoot"] == ("LocalAppDataFolder","Programs")
            props = dict(rows(db,"Property",("Property","Value")))
            assert props["ProductName"] == "TuneRelay"
            assert props["UpgradeCode"] == "{3F00F857-49F5-40FB-9206-7336FCC1B9F1}", "Rename must keep the existing upgrade family"
            assert props["ProductVersion"] in exe.name
            summary = db.GetSummaryInformation(0)
            assert summary.GetProperty(msilib.PID_TEMPLATE) == b"x64;1033"
            assert summary.GetProperty(msilib.PID_WORDCOUNT) & 8, "Per-user installation must not require elevation"
            del summary
            assert not props.get("ALLUSERS"), "MSI must install for the current user"
            assert "INSTALLDIR" in props["SecureCustomProperties"].split(";")
            upgrades = list(rows(db,"Upgrade",("VersionMin","VersionMax","Attributes","ActionProperty")))
            assert ("1.0.0","1.1.0","768","LEGACYPRODUCTS") in upgrades
            assert ("",props["ProductVersion"],"512","PREVIOUS") in upgrades, "Rebuilt same-version packages must replace prior builds"
            sequence = {key:int(n) for key,n in rows(db,"InstallExecuteSequence",("Action","Sequence"))}
            assert sequence["InstallInitialize"] < sequence["RemoveExistingProducts"] < sequence["ProcessComponents"]
            assert sequence["AppSearch"] < sequence["LaunchConditions"] < sequence["CostInitialize"]
            conditions = dict(rows(db,"LaunchCondition",("Condition","Description")))
            assert "Installed OR (VersionNT64 AND WINDOWSBUILD >= 22000)" in conditions
            assert list(rows(db,"Media",("Cabinet",))) == [("#AppFiles",)], "MSI requires an external CAB download"
            assert all(int(flags) & 256 for _, flags in rows(db,"Component",("Component","Attributes")))
            login = dict(rows(db,"Component",("Component","Condition")))
            assert "PREVIOUSLOGINLINK" in login["LoginEntry"], "Direct MSI upgrades must preserve renamed startup shortcuts"
            shortcuts = list(rows(db,"Shortcut",("Directory_","Target","Arguments","WkDir")))
            assert ("ProgramMenuFolder","[INSTALLDIR]TuneRelay.exe","","INSTALLDIR") in shortcuts
            assert ("StartupFolder","[INSTALLDIR]TuneRelay.exe","--tray","INSTALLDIR") in shortcuts
            assert ("TuneRelay.lnk","StartupFolder") in list(rows(db,"RemoveFile",("FileName","DirProperty")))
            output.mkdir(parents=True,exist_ok=True)
            expected = {}
            for ident,component,name,version in rows(db,"File",("File","Component_","FileName","Version")):
                parent = components[component]
                rel = Path(name.split("|")[-1])
                if rel.suffix.lower() == ".exe":
                    assert version == props["ProductVersion"] + ".0", f"Missing or incorrect MSI file version: {rel} ({version!r})"
                while parent != "INSTALLDIR":
                    parent,folder = dirs[parent]
                    rel = Path(folder)/rel
                data = (flat/ident).read_bytes()
                target = output/rel
                target.parent.mkdir(parents=True,exist_ok=True)
                target.write_bytes(data)
                expected[rel.as_posix()] = hashlib.sha256(data).digest()
        finally:
            db.Close()
        with zipfile.ZipFile(portable) as archive:
            assert set(expected) == {"TuneRelay.exe", "engine/TuneRelay.Audio.exe", "engine/TuneRelay.Native.dll", "LICENSE", "NOTICE"}
            assert set(archive.namelist()) == set(expected)
            assert all(hashlib.sha256(archive.read(n)).digest() == digest for n,digest in expected.items())
            root = Path(__file__).resolve().parents[2]
            for name in ("LICENSE", "NOTICE"):
                assert archive.read(name) == (root / name).read_bytes(), f"Distribution has missing or altered {name}"
        if manifest:
            metadata = json.loads(manifest.read_text("utf-8"))
            tag = metadata["tag_name"]
            assert tag in (props["ProductVersion"], "v" + props["ProductVersion"])
            assert not metadata["draft"] and not metadata["prerelease"]
            assets = {asset["name"]: asset for asset in metadata["assets"]}
            for package in (exe, standalone) if standalone else (exe,):
                asset = assets[package.name]
                assert asset["state"] == "uploaded"
                assert asset["size"] == package.stat().st_size
                assert asset["digest"] == "sha256:" + hashlib.sha256(package.read_bytes()).hexdigest()
                assert asset["browser_download_url"] == f"https://github.com/BLACKHKER/TuneRelay/releases/download/{tag}/{package.name}"
            print("Verified update.json tag, trusted download URLs, sizes and SHA-256 against EXE/MSI installers.")
        print(f"Verified repeatable MSI extraction, EXE, MSI directory/shortcut/uninstall tables, and {len(expected)} CAB files against ZIP.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("installer", type=Path)
    parser.add_argument("portable", type=Path)
    parser.add_argument("destination", type=Path)
    parser.add_argument("--manifest", type=Path)
    parser.add_argument("--msi", type=Path, help="Compare the standalone MSI with the EXE's embedded package")
    opts = parser.parse_args()
    verify(opts.installer.resolve(),opts.portable.resolve(),opts.destination.resolve(),opts.manifest,opts.msi)
