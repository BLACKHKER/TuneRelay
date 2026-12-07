# SPDX-License-Identifier: GPL-3.0-only
# Copyright (C) 2026 blackhker and contributors

"""Build a standalone per-user MSI and embed the same package in the EXE installer."""
import hashlib
import ctypes as c
import os
from pathlib import Path
import shutil
import subprocess
import uuid

from build import ROOT, SRC, VERSION, PREVIOUS_NAME, csc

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
    # Render all Windows icon sizes from the same vector and color as the WPF header.
    subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-STA", "-File",
                    str(SRC/"render_icon.ps1"), "-Source", str(SRC/"desktop/Main.xaml"),
                    "-Output", str(path)], check=True, creationflags=subprocess.CREATE_NO_WINDOW)


def compile_gui(stage, icon):
    wpf = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/WPF"
    libs = ["System.dll", "System.Core.dll", "System.Drawing.dll", "System.Windows.Forms.dll",
            "System.Security.dll", "System.Net.Http.dll", "System.Web.Extensions.dll", "System.Xaml.dll", "System.Xml.dll", "Microsoft.CSharp.dll"]
    libs += [wpf/(name+".dll") for name in ("WindowsBase", "PresentationCore", "PresentationFramework")]
    csc(stage/"TuneRelay.exe", [SRC/"Release.cs", *sorted((SRC/"desktop").glob("*.cs"))],
        [(SRC/"desktop/Main.xaml", "Main.xaml")], libs,
        ["/win32icon:"+str(icon), "/win32manifest:"+str(SRC/"desktop/app.manifest")])


def make_installer(stage, work, icon, signer=None):
    import msilib as msi
    from msilib import schema, sequence
    # A rebuilt installer is a new product even when the visible version stays the
    # same. The shared UpgradeCode and inclusive version range replace the prior
    # build instead of trying to repair it from an MSI with a different hash.
    build_id = uuid.uuid4()
    primary = guid(build_id, VERSION + "/primary")
    alternate = guid(build_id, VERSION + "/alternate")
    msi_path = work/"Primary.msi"
    db = msi.init_database(str(msi_path), schema, "TuneRelay", primary, VERSION, "TuneRelay")
    summary = db.GetSummaryInformation(4)
    summary.SetProperty(msi.PID_WORDCOUNT, 10)  # Internal CAB, long names, per-user LUA package.
    summary.SetProperty(msi.PID_PAGECOUNT, 500)
    summary.Persist()
    msi.add_tables(db, sequence)
    msi.add_data(db, "Property", [("UpgradeCode", UPGRADE), ("ARPNOMODIFY","1"),
        ("ARPPRODUCTICON","TuneRelayIcon"),
        ("ARPURLINFOABOUT","https://github.com/BLACKHKER/TuneRelay"),
        ("SecureCustomProperties","INSTALLDIR;KEEPLOGIN;LEGACYPRODUCTS;LOGINLINK;PREVIOUSLOGINLINK;NEWER;PREVIOUS;SAVEDINSTALLDIR;PREVIOUSINSTALLDIR;WINDOWSBUILD")])
    msi.add_data(db, "Upgrade", [
        (LEGACY_UPGRADE, "1.0.0", "1.1.0", None, 256|512, None, "LEGACYPRODUCTS"),
        (UPGRADE, None, VERSION, None, 512, None, "PREVIOUS"),
        (UPGRADE, VERSION, None, None, 2, None, "NEWER")])
    msi.add_data(db, "LaunchCondition", [
        ("NOT NEWER OR Installed", "A newer TuneRelay is already installed."),
        ("Installed OR (VersionNT64 AND WINDOWSBUILD >= 22000)", "TuneRelay requires Windows 11 x64 or later.")])
    # Repair and removal through Windows Settings must also resolve the saved directory.
    install_key = r"Software\TuneRelay\Installer"
    msi.add_data(db, "RegLocator", [
        ("SavedDirectory", 1, install_key, "Directory", 2 | 16),
        ("PreviousDirectory", 1, "Software\\"+PREVIOUS_NAME+"\\Installer", "Directory", 2 | 16),
        ("WindowsBuildNumber", 2, r"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", 2 | 16)])
    msi.add_data(db, "AppSearch", [("SAVEDINSTALLDIR","SavedDirectory"), ("LOGINLINK","StartupLinkFile"),
        ("PREVIOUSINSTALLDIR","PreviousDirectory"), ("PREVIOUSLOGINLINK","PreviousStartupLinkFile"),
        ("WINDOWSBUILD","WindowsBuildNumber")])
    msi.add_data(db, "Signature", [(name, filename,None,None,None,None,None,None,None) for name, filename in
        (("StartupLinkFile","TuneRelay.lnk"), ("PreviousStartupLinkFile",PREVIOUS_NAME+".lnk"))])
    msi.add_data(db, "DrLocator", [(name,None,"[StartupFolder]",0) for name in
        ("StartupLinkFile", "PreviousStartupLinkFile")])
    msi.add_data(db, "CustomAction", [
        ("UseSavedDirectory", 51, "INSTALLDIR", "[SAVEDINSTALLDIR]"),
        ("UsePreviousDirectory", 51, "INSTALLDIR", "[PREVIOUSINSTALLDIR]"),
        ("PublishDirectory", 51, "ARPINSTALLLOCATION", "[INSTALLDIR]")])
    for table in ("InstallExecuteSequence", "InstallUISequence"):
        # Conditions depend on FindRelatedProducts (200) and AppSearch (400).
        view = db.OpenView("UPDATE "+table+" SET Sequence=450 WHERE Action='LaunchConditions'")
        view.Execute(None)
        view.Close()
        msi.add_data(db, table, [("UseSavedDirectory","SAVEDINSTALLDIR AND NOT INSTALLDIR",750),
                                 ("UsePreviousDirectory","PREVIOUSINSTALLDIR AND NOT INSTALLDIR",760),
                                 ("PublishDirectory",None,1010)])
    # Remove the previous location inside the same rollback transaction as the new install.
    view = db.OpenView("UPDATE InstallExecuteSequence SET Sequence=1501 WHERE Action='RemoveExistingProducts'")
    view.Execute(None)
    view.Close()
    feature = msi.Feature(db, "Main", "TuneRelay", "Windows system audio sender", 1)
    cab = msi.CAB("AppFiles")
    root = msi.Directory(db, cab, None, str(stage), "TARGETDIR", "SourceDir")
    local = msi.Directory(db, cab, root, "", "LocalAppDataFolder", ".")
    programs = msi.Directory(db, cab, local, "", "ProgramsRoot", "Programs")
    install = msi.Directory(db, cab, programs, "", "INSTALLDIR", "TuneRelay")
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
        if rel.as_posix() == "TuneRelay.exe":
            exe_component, exe_file = name, identifier
    # The desktop manages the login shortcut while running. Re-evaluate its current state on repair.
    component_names["LoginEntry"] = "login shortcut"
    msi.add_data(db, "Component", [("LoginEntry",guid(uuid.UUID(primary),"login shortcut"),"StartupFolder",
        256|64|4,"(KEEPLOGIN OR LOGINLINK OR PREVIOUSLOGINLINK) AND (PREVIOUS OR LEGACYPRODUCTS OR Installed)","LoginMarker")])
    msi.add_data(db, "FeatureComponents", [("Main","LoginEntry")])
    msi.add_data(db, "Registry", [
        ("InstalledDirectory",1,install_key,"Directory","[INSTALLDIR]",exe_component),
        ("LoginMarker",1,install_key,"LoginShortcut","#1","LoginEntry")])
    msi.add_data(db, "Shortcut", [
        ("MainShortcut","ProgramMenuFolder","TuneRelay",exe_component,
         "[INSTALLDIR]TuneRelay.exe",None,"TuneRelay",None,"TuneRelayIcon",0,1,"INSTALLDIR"),
        ("LoginShortcut","StartupFolder","TuneRelay","LoginEntry",
         "[INSTALLDIR]TuneRelay.exe","--tray","TuneRelay",None,"TuneRelayIcon",0,1,"INSTALLDIR")])
    msi.add_data(db, "Icon", [("TuneRelayIcon", msi.Binary(str(icon)))])
    msi.add_data(db, "RemoveFile", [("RemoveLoginShortcut", exe_component, "TuneRelay.lnk", "StartupFolder", 2)])
    # Let the running desktop restore its mute lease before MSI costs locked files.
    msi.add_data(db, "CustomAction", [("CloseTuneRelay", 18 | 64, exe_file, "--exit")])
    msi.add_data(db, "InstallExecuteSequence", [("CloseTuneRelay", "Installed", 1300)])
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
    # Sign only after both databases are complete, before either is embedded or exported.
    if signer:
        signer(msi_path)
        signer(second)
    standalone = ROOT / ("TuneRelay-Setup-"+VERSION+"-x64.msi")
    shutil.copyfile(msi_path, standalone)
    print(standalone)
    ids = work/"PackageIds.cs"
    ids.write_text(
        'internal static class PackageIds {\n' +
        "".join(f'    internal const string {key} = "{value}";\n' for key, value in (
            ("Primary",primary), ("Alternate",alternate), ("Legacy",LEGACY),
            ("LegacyExe","{A8F028FE-9D12-5BB4-89BE-8B229B091E50}"), ("Upgrade",UPGRADE), ("LegacyUpgrade",LEGACY_UPGRADE))) + "}\n",
        encoding="utf-8")
    output = ROOT / ("TuneRelay-Setup-"+VERSION+"-x64.exe")
    csc(output, [SRC/"Release.cs", *sorted((SRC/"installer").glob("*.cs")), ids],
        [(msi_path,"Primary.msi"),(second,"Alternate.msi")],
        ["System.dll","System.Core.dll","System.Drawing.dll","System.Windows.Forms.dll"],
        ["/win32icon:"+str(icon), "/win32manifest:"+str(SRC/"desktop/app.manifest")])
    if signer:
        signer(output)
    print(output)
