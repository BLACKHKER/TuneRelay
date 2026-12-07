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


def verify(exe, portable, output, manifest=None):
    with tempfile.TemporaryDirectory() as temp:
        work = Path(temp)
        msi = work/"product.msi"
        subprocess.run([str(exe),"--extract",str(msi)],check=True,timeout=15)
        # Repairs must see the identical source package every time the EXE runs.
        repeated = work/"repeat.msi"
        subprocess.run([str(exe),"--extract",str(repeated)],check=True,timeout=15)
        assert msi.read_bytes() == repeated.read_bytes(), "MSI changes on repeated extraction (SecureRepair failure)"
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
            assert dirs["INSTALLDIR"] == ("ProgramsRoot","PodRelay")
            assert dirs["ProgramsRoot"] == ("LocalAppDataFolder","Programs")
            props = dict(rows(db,"Property",("Property","Value")))
            assert props["ProductVersion"] in exe.name
            assert "INSTALLDIR" in props["SecureCustomProperties"].split(";")
            upgrades = list(rows(db,"Upgrade",("VersionMin","VersionMax","Attributes","ActionProperty")))
            assert ("1.0.0","1.1.0","768","LEGACYPRODUCTS") in upgrades
            assert ("",props["ProductVersion"],"512","PREVIOUS") in upgrades, "Rebuilt same-version packages must replace prior builds"
            sequence = {key:int(n) for key,n in rows(db,"InstallExecuteSequence",("Action","Sequence"))}
            assert sequence["InstallInitialize"] < sequence["RemoveExistingProducts"] < sequence["ProcessComponents"]
            shortcuts = list(rows(db,"Shortcut",("Directory_","Target","Arguments","WkDir")))
            assert ("ProgramMenuFolder","[INSTALLDIR]PodRelay.exe","","INSTALLDIR") in shortcuts
            assert ("StartupFolder","[INSTALLDIR]PodRelay.exe","--tray","INSTALLDIR") in shortcuts
            assert ("PodRelay.lnk","StartupFolder") in list(rows(db,"RemoveFile",("FileName","DirProperty")))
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
            assert set(expected) == {"PodRelay.exe", "engine/PodRelay.Audio.exe", "engine/PodRelay.Native.dll", "LICENSE", "NOTICE"}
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
            asset, = metadata["assets"]
            assert asset["name"] == exe.name and asset["state"] == "uploaded"
            assert asset["size"] == exe.stat().st_size
            assert asset["digest"] == "sha256:" + hashlib.sha256(exe.read_bytes()).hexdigest()
            assert asset["browser_download_url"] == f"https://github.com/BLACKHKER/PodRelay/releases/download/{tag}/{exe.name}"
            print("Verified update.json tag, trusted download URL, size and SHA-256 against the installer.")
        print(f"Verified repeatable MSI extraction, EXE, MSI directory/shortcut/uninstall tables, and {len(expected)} CAB files against ZIP.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("installer", type=Path)
    parser.add_argument("portable", type=Path)
    parser.add_argument("destination", type=Path)
    parser.add_argument("--manifest", type=Path)
    opts = parser.parse_args()
    verify(opts.installer.resolve(),opts.portable.resolve(),opts.destination.resolve(),opts.manifest)
