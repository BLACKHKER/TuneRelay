// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System.Reflection;
using System.Runtime.Versioning;

[assembly: TargetFramework(".NETFramework,Version=v4.8")]
[assembly: AssemblyVersion(Release.Version + ".0")]
[assembly: AssemblyFileVersion(Release.Version + ".0")]
[assembly: AssemblyInformationalVersion(Release.Version)]
[assembly: AssemblyCopyright("Copyright (C) 2026 blackhker and contributors")]

internal static class Release
{
    internal const string Version = "0.1.1";
    // Kept only to migrate installations and user data created before the rename.
    internal const string PreviousName = "PodRelay";
}
