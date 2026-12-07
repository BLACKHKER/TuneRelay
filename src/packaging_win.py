# SPDX-License-Identifier: GPL-3.0-only
# Copyright (C) 2026 blackhker and contributors

"""Build a per-user Windows Installer database and embed it in the EXE installer."""
import hashlib
import ctypes as c
import math
import os
from pathlib import Path
import shutil
import struct
import uuid
import zlib

from build import ROOT, SRC, VERSION, csc

NAMESPACE = uuid.UUID("054e1ec5-c118-49ad-91f0-f7595bb923a5")
LEGACY = "{B97474EB-22D1-4162-8E93-A9558F0207D1}"
LEGACY_UPGRADE = "{9F4BAD64-7EEC-4C7D-890A-F2FDD1170C57}"
UPGRADE = "{3F00F857-49F5-40FB-9206-7336FCC1B9F1}"


def file_version(path):
    """Use the PE's real version metadata for Windows Installer file costing."""
    api = c.WinDLL("msi").MsiGetFileVersionW
    api.argtypes = [c.c_wchar_p, c.c_wchar_p, c.POINTER(c.c_uint), c.c_wchar_p, c.POINTER(c.c_uint)]
    api.restype = c.c_uint
    version, language = c.create_unicode_buffer(256), c.create_unicode_buffer(1024)
    version_size, language_size = c.c_uint(len(version)), c.c_uint(len(language))
    status = api(str(path), version, c.byref(version_size), language, c.byref(language_size))
    if status == 1006:  # ERROR_FILE_INVALID: no version resource (e.g. the native DLL).
        return None, None
    if status:
        raise c.WinError(status)
    return version.value or None, language.value or None


def guid(namespace, name):
    return "{" + str(uuid.uuid5(namespace, name)).upper() + "}"


def make_icon(path):
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))

    entries, images = [], []
    sizes = (16, 24, 32, 48, 64, 128, 256)
    offset = 6 + 16 * len(sizes)
    for size in sizes:
        pixels = bytearray()
        for y in range(size):
            pixels.append(0)
            for x in range(size):
                u, v = (x + .5) / size, (y + .5) / size
                dx, dy = max(.26 - u, u - .74, 0), max(.26 - v, v - .74, 0)
                alpha = max(0, min(1, (.225 - math.hypot(dx, dy)) * size + .5))
                white = 0
                for i, halfheight in enumerate((.055, .13, .21, .105, .055)):
                    dist = math.hypot(u - (.265 + i * .118), max(abs(v - .5) - halfheight, 0))
                    white = max(white, min(1, max(0, (.031 - dist) * size + .5)))
                pixels.extend([int(c + (255-c)*white) for c in (67, 91, 211)] + [round(alpha*255)])
        png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">2I5B", size,size,8,6,0,0,0))
        png += chunk(b"IDAT", zlib.compress(bytes(pixels),9)) + chunk(b"IEND", b"")
        entries.append(struct.pack("<4B2H2I", size % 256, size % 256, 0, 0, 1, 32, len(png), offset))
        images.append(png)
        offset += len(png)
    path.write_bytes(struct.pack("<3H", 0,1,len(entries)) + b"".join(entries + images))


def compile_gui(stage, icon):
    wpf = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/WPF"
    libs = ["System.dll", "System.Core.dll", "System.Drawing.dll", "System.Windows.Forms.dll",
            "System.Security.dll", "System.Net.Http.dll", "System.Web.Extensions.dll", "System.Xaml.dll", "System.Xml.dll", "Microsoft.CSharp.dll"]
    libs += [wpf/(name+".dll") for name in ("WindowsBase", "PresentationCore", "PresentationFramework")]
    csc(stage/"PodRelay.exe", [SRC/"Release.cs", *sorted((SRC/"desktop").glob("*.cs"))],
        [(SRC/"desktop/Main.xaml", "Main.xaml")], libs,
        ["/win32icon:"+str(icon), "/win32manifest:"+str(SRC/"desktop/app.manifest")])


def make_installer(stage, work, icon):
    import msilib as msi
    from msilib import schema, sequence
    # A rebuilt installer is a new product even when the visible version stays the
    # same. The shared UpgradeCode and inclusive version range replace the prior
    # build instead of trying to repair it from an MSI with a different hash.
    build_id = uuid.uuid4()
    primary = guid(build_id, VERSION + "/primary")
    alternate = guid(build_id, VERSION + "/alternate")
    msi_path = work/"Primary.msi"
    db = msi.init_database(str(msi_path), schema, "PodRelay", primary, VERSION, "PodRelay")
    summary = db.GetSummaryInformation(4)
    summary.SetProperty(msi.PID_WORDCOUNT, 10)  # Internal CAB, long names, per-user LUA package.
    summary.SetProperty(msi.PID_PAGECOUNT, 500)
    summary.Persist()
    msi.add_tables(db, sequence)
    msi.add_data(db, "Property", [("UpgradeCode", UPGRADE), ("ARPNOMODIFY","1"),
        ("ARPPRODUCTICON","PodRelayIcon"), ("SecureCustomProperties","INSTALLDIR;KEEPLOGIN;LEGACYPRODUCTS;LOGINLINK;NEWER;PREVIOUS;SAVEDINSTALLDIR")])
    msi.add_data(db, "Upgrade", [
        (LEGACY_UPGRADE, "1.0.0", "1.1.0", None, 256|512, None, "LEGACYPRODUCTS"),
        (UPGRADE, None, VERSION, None, 512, None, "PREVIOUS"),
        (UPGRADE, VERSION, None, None, 2, None, "NEWER")])
    msi.add_data(db, "LaunchCondition", [("NOT NEWER OR Installed", "A newer PodRelay is already installed.")])
    # Repair and removal through Windows Settings must also resolve the saved directory.
    install_key = r"Software\PodRelay\Installer"
    msi.add_data(db, "RegLocator", [("SavedDirectory", 1, install_key, "Directory", 2 | 16)])
    msi.add_data(db, "AppSearch", [("SAVEDINSTALLDIR","SavedDirectory"), ("LOGINLINK","StartupLinkFile")])
    msi.add_data(db, "Signature", [("StartupLinkFile","PodRelay.lnk",None,None,None,None,None,None,None)])
    msi.add_data(db, "DrLocator", [("StartupLinkFile",None,"[StartupFolder]",0)])
    msi.add_data(db, "CustomAction", [
        ("UseSavedDirectory", 51, "INSTALLDIR", "[SAVEDINSTALLDIR]"),
        ("PublishDirectory", 51, "ARPINSTALLLOCATION", "[INSTALLDIR]")])
    for table in ("InstallExecuteSequence", "InstallUISequence"):
        view = db.OpenView("UPDATE "+table+" SET Sequence=250 WHERE Action='LaunchConditions'")
        view.Execute(None)
        view.Close()
        msi.add_data(db, table, [("UseSavedDirectory","SAVEDINSTALLDIR AND NOT INSTALLDIR",750),
                                 ("PublishDirectory",None,1010)])
    # Remove the previous location inside the same rollback transaction as the new install.
    view = db.OpenView("UPDATE InstallExecuteSequence SET Sequence=1501 WHERE Action='RemoveExistingProducts'")
    view.Execute(None)
    view.Close()
    feature = msi.Feature(db, "Main", "PodRelay", "Windows system audio sender", 1)
    cab = msi.CAB("AppFiles")
    root = msi.Directory(db, cab, None, str(stage), "TARGETDIR", "SourceDir")
    local = msi.Directory(db, cab, root, "", "LocalAppDataFolder", ".")
    programs = msi.Directory(db, cab, local, "", "ProgramsRoot", "Programs")
    install = msi.Directory(db, cab, programs, "", "INSTALLDIR", "PodRelay")
    msi.Directory(db, cab, root, "", "ProgramMenuFolder", ".")
    msi.Directory(db, cab, root, "", "StartupFolder", ".")
    dirs = {Path("."): install}
    component_names = {}
    exe_component = exe_file = None
    for path in sorted(stage.rglob("*")):
        rel = path.relative_to(stage)
        parent = dirs[rel.parent]
        if path.is_dir():
            dirs[rel] = msi.Directory(db, cab, parent, path.name, "Dir"+path.name, path.name)
            continue
        name = "C" + hashlib.sha256(rel.as_posix().encode()).hexdigest()[:24]
        component_names[name] = rel.as_posix()
        parent.start_component(name, feature, flags=0, keyfile=path.name,
                               uuid=guid(uuid.UUID(primary), rel.as_posix()))
        version, language = file_version(path)
        identifier = parent.add_file(path.name, version=version, language=language)
        if rel.as_posix() == "PodRelay.exe":
            exe_component, exe_file = name, identifier
    # The desktop manages the login shortcut while running. Re-evaluate its current state on repair.
    component_names["LoginEntry"] = "login shortcut"
    msi.add_data(db, "Component", [("LoginEntry",guid(uuid.UUID(primary),"login shortcut"),"StartupFolder",
        256|64|4,"(KEEPLOGIN OR LOGINLINK) AND (PREVIOUS OR LEGACYPRODUCTS OR Installed)","LoginMarker")])
    msi.add_data(db, "FeatureComponents", [("Main","LoginEntry")])
    msi.add_data(db, "Registry", [
        ("InstalledDirectory",1,install_key,"Directory","[INSTALLDIR]",exe_component),
        ("LoginMarker",1,install_key,"LoginShortcut","#1","LoginEntry")])
    msi.add_data(db, "Shortcut", [
        ("MainShortcut","ProgramMenuFolder","PodRelay",exe_component,
         "[INSTALLDIR]PodRelay.exe",None,"PodRelay",None,"PodRelayIcon",0,1,"INSTALLDIR"),
        ("LoginShortcut","StartupFolder","PodRelay","LoginEntry",
         "[INSTALLDIR]PodRelay.exe","--tray","PodRelay",None,"PodRelayIcon",0,1,"INSTALLDIR")])
    msi.add_data(db, "Icon", [("PodRelayIcon", msi.Binary(str(icon)))])
    msi.add_data(db, "RemoveFile", [("RemoveLoginShortcut", exe_component, "PodRelay.lnk", "StartupFolder", 2)])
    # Let the running desktop restore its mute lease before MSI costs locked files.
    msi.add_data(db, "CustomAction", [("ClosePodRelay", 18 | 64, exe_file, "--exit")])
    msi.add_data(db, "InstallExecuteSequence", [("ClosePodRelay", "Installed", 1300)])
    cabinet = work/"AppFiles.cab"
    msi.FCICreate(str(cabinet), cab.files)
    msi.add_data(db, "Media", [(1,cab.index,None,"#AppFiles",None,None)])
    # Finalize the complete MSI once. Rewriting it at extraction changes its hash,
    # which Windows Installer rejects during SecureRepair even for the same EXE.
    msi.add_data(db, "_Streams", [("AppFiles", msi.Binary(str(cabinet)))])
    db.Commit()
    del summary, view
    db.Close()
    # Windows Installer can repair a product in place, but relocation needs a major upgrade.
    # Alternate the product identity on moves. Each database contains the complete payload.
    second = work/"Alternate.msi"
    shutil.copyfile(msi_path, second)
    db = msi.OpenDatabase(str(second), msi.MSIDBOPEN_TRANSACT)
    summary = db.GetSummaryInformation(1)
    summary.SetProperty(msi.PID_REVNUMBER, msi.gen_uuid())
    summary.Persist()
    del summary
    changes = [f"UPDATE Property SET Value='{alternate}' WHERE Property='ProductCode'"]
    for name, source in component_names.items():
        alternate_guid = guid(uuid.UUID(alternate), source)
        changes.append(f"UPDATE Component SET ComponentId='{alternate_guid}' WHERE Component='{name}'")
    for sql in changes:
        view = db.OpenView(sql)
        view.Execute(None)
        view.Close()
    del view
    db.Commit()
    db.Close()
    ids = work/"PackageIds.cs"
    ids.write_text(
        'internal static class PackageIds {\n' +
        "".join(f'    internal const string {key} = "{value}";\n' for key, value in (
            ("Primary",primary), ("Alternate",alternate), ("Legacy",LEGACY),
            ("LegacyExe",guid(NAMESPACE,"PodRelay.exe")), ("Upgrade",UPGRADE), ("LegacyUpgrade",LEGACY_UPGRADE))) + "}\n",
        encoding="utf-8")
    output = ROOT / ("PodRelay-Setup-"+VERSION+"-x64.exe")
    csc(output, [SRC/"Release.cs", *sorted((SRC/"installer").glob("*.cs")), ids],
        [(msi_path,"Primary.msi"),(second,"Alternate.msi")],
        ["System.dll","System.Core.dll","System.Drawing.dll","System.Windows.Forms.dll"],
        ["/win32icon:"+str(icon), "/win32manifest:"+str(SRC/"desktop/app.manifest")])
    print(output)
