// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

internal sealed class InstalledProduct
{
    internal readonly string Code;
    internal readonly string Directory;

    internal InstalledProduct(string code, string directory)
    {
        Code = code;
        Directory = directory;
    }
}

internal static class InstallerPackage
{
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiQueryProductStateW(string product);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiEnumRelatedProductsW(string upgrade, uint reserved, uint index,
                                                       StringBuilder product);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiGetProductInfoW(string product, string property, StringBuilder value,
                                                  ref uint length);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiGetComponentPathW(string product, string component, StringBuilder path,
                                                   ref uint length);

    internal static readonly string DefaultDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "TuneRelay");

    internal static string SuggestedDirectory(InstalledProduct current)
    {
        if (current == null) return DefaultDirectory;
        string path = current.Directory.TrimEnd('\\');
        if (String.Equals(Path.GetFileName(path), Release.PreviousName, StringComparison.OrdinalIgnoreCase))
            return Path.Combine(Path.GetDirectoryName(path), "TuneRelay");
        return current.Directory;
    }

    internal static InstalledProduct FindInstalled()
    {
        foreach (string family in new[] { PackageIds.Upgrade, PackageIds.LegacyUpgrade })
        {
            for (uint index = 0;; index++)
            {
                var product = new StringBuilder(39);
                uint result = MsiEnumRelatedProductsW(family, 0, index, product);
                if (result == 259)
                    break;
                Check(result);
                string code = product.ToString();
                if (MsiQueryProductStateW(code) != 5)
                    continue;
                var value = new StringBuilder(32768);
                uint length = (uint)value.Capacity;
                Check(MsiGetProductInfoW(code, "VersionString", value, ref length));
                var version = new Version(value.ToString());
                if (family == PackageIds.LegacyUpgrade &&
                    (version < new Version(1, 0, 0) || version > new Version(1, 1, 0)))
                    continue;
                if (family == PackageIds.Upgrade && version > new Version(Release.Version))
                    throw new InvalidOperationException("已安装更新的 TuneRelay " + version + "。");
                value.Length = 0;
                length = (uint)value.Capacity;
                if (MsiGetProductInfoW(code, "InstallLocation", value, ref length) == 0 && value.Length > 0)
                    return new InstalledProduct(code, NormalizeDirectory(value.ToString()));
                // 1.0.0 registered its executable but did not publish ARPINSTALLLOCATION.
                if (code == PackageIds.Legacy)
                {
                    value.Length = 0;
                    length = (uint)value.Capacity;
                    int state = MsiGetComponentPathW(code, PackageIds.LegacyExe, value, ref length);
                    if (state >= 0 && value.Length > 0)
                        return new InstalledProduct(code,
                                                    NormalizeDirectory(Path.GetDirectoryName(value.ToString())));
                    return new InstalledProduct(code, DefaultDirectory);
                }
                throw new IOException("Windows Installer 无法读取 TuneRelay 已登记的安装位置。");
            }
        }
        return null;
    }

    internal static string NormalizeDirectory(string input)
    {
        string path = Environment.ExpandEnvironmentVariables((input ?? "").Trim()).Replace('/', '\\');
        if (path.Length > 1 && path[0] == '"' && path[path.Length - 1] == '"')
            path = path.Substring(1, path.Length - 2);
        bool drive = path.Length >= 3 && Char.IsLetter(path[0]) && path[1] == ':' && path[2] == '\\';
        bool unc = path.StartsWith(@"\\", StringComparison.Ordinal);
        string[] parts = (drive ? path.Substring(3) : unc ? path.Substring(2) : path).Split('\\');
        if ((!drive && !unc) || (unc && (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0)))
            throw new ArgumentException(@"请输入完整的安装路径，例如 D:\应用\TuneRelay。");
        char[] invalid = Path.GetInvalidFileNameChars();
        foreach (string part in parts)
        {
            if (part.IndexOfAny(invalid) >= 0 || (unc && (parts[0] == "." || parts[0] == "..")))
                throw new ArgumentException("安装路径中含有无效字符。");
        }
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full);
        full = full.TrimEnd('\\');
        if (full.Length < root.Length)
            full = root;
        return full;
    }

    internal static bool SameDirectory(string first, string second)
    {
        return String.Equals(first.TrimEnd('\\'), second.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    internal static string SelectProduct(InstalledProduct current, string target)
    {
        if (current == null || !IsCurrent(current.Code))
            return PackageIds.Primary;
        if (SameDirectory(current.Directory, target))
            return current.Code;
        return current.Code == PackageIds.Primary ? PackageIds.Alternate : PackageIds.Primary;
    }

    internal static bool IsCurrent(string code)
    {
        return code == PackageIds.Primary || code == PackageIds.Alternate;
    }

    private static void CopyResource(string name, string path)
    {
        using (Stream source = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
        using (var dest = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            source.CopyTo(dest);
    }

    private static void Check(uint status)
    {
        if (status != 0)
            throw new Win32Exception((int)status);
    }

    internal static void Extract(string destination, string code)
    {
        string id = Guid.NewGuid().ToString("N");
        string staged = Path.Combine(Path.GetDirectoryName(destination), id + ".msi");
        try
        {
            CopyResource(code == PackageIds.Alternate ? "Alternate.msi" : "Primary.msi", staged);
            File.Move(staged, destination);
        }
        finally
        {
            File.Delete(staged);
        }
    }
}
