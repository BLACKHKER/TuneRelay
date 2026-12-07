# SPDX-License-Identifier: GPL-3.0-only
# Copyright (C) 2026 blackhker and contributors

"""Exercise updates offline without installing software or accessing a release server."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile

SRC = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(SRC))
from build import csc

with tempfile.TemporaryDirectory(prefix="tunerelay-update-tests-") as temp:
    work = Path(temp)
    downloads = work / "下载缓存 with spaces"
    downloads.mkdir()
    exe = work / "UpdateProbe.exe"
    wpf = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/WPF"
    csc(exe, [SRC/"Release.cs", *sorted((SRC/"desktop").glob("*.cs")), SRC/"tests/UpdateProbe.cs"],
        resources=[(SRC/"desktop/Main.xaml", "Main.xaml")],
        references=["System.dll", "System.Core.dll", "System.Net.Http.dll", "System.Drawing.dll",
                    "System.Windows.Forms.dll", "System.Security.dll", "System.Web.Extensions.dll",
                    "System.Xaml.dll", "System.Xml.dll", "Microsoft.CSharp.dll",
                    *[wpf/(name+".dll") for name in ("WindowsBase", "PresentationCore", "PresentationFramework")]],
        options=["/main:UpdateProbe"], target="exe")
    subprocess.run([str(exe), str(downloads)], check=True, timeout=30,
                   env=dict(os.environ, LOCALAPPDATA=str(work / "profile")))
