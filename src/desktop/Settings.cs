// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace PodRelay
{
    public sealed class Receiver
    {
        public string name { get; set; }
        public string host { get; set; }
        public int port { get; set; }
        public string id { get; set; }
        public string model { get; set; }
        public string version { get; set; }
        public string Key { get { return String.IsNullOrEmpty(id) ? host + ":" + port : id; } }
        public override string ToString()
        {
            string address = host + (port == 7000 ? "" : ":" + port);
            return name + "   ·   " + address + (String.IsNullOrWhiteSpace(version) ? "" : "   ·   " + version);
        }
    }

    public sealed class Preferences
    {
        public bool Mute { get; set; }
        public bool AutoConnect { get; set; }
        public string Clock { get; set; }
        public Receiver Last { get; set; }
        public Dictionary<string, string> Passwords { get; set; }
        public Preferences()
        {
            Mute = true;
            AutoConnect = true;
            Clock = "auto";
            Passwords = new Dictionary<string, string>();
        }
        internal static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        internal static readonly string DirectoryPath = Path.Combine(
            Environment.GetEnvironmentVariable("LOCALAPPDATA") ??
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PodRelay");
        private static string FilePath { get { return Path.Combine(DirectoryPath, "settings.json"); } }

        internal static Preferences Load()
        {
            try {
                Preferences p = Json.Deserialize<Preferences>(File.ReadAllText(FilePath, Encoding.UTF8));
                if (p == null) return new Preferences();
                if (p.Passwords == null) p.Passwords = new Dictionary<string, string>();
                if (p.Last != null && (String.IsNullOrEmpty(p.Last.host) || p.Last.port < 1 || p.Last.port > 65535))
                    p.Last = null;
                return p;
            }
            catch (IOException) { return new Preferences(); }
            catch (ArgumentException) { return new Preferences(); }
            catch (InvalidOperationException) { return new Preferences(); }
        }

        internal void Save()
        {
            Directory.CreateDirectory(DirectoryPath);
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, Json.Serialize(this), new UTF8Encoding(false));
            if (File.Exists(FilePath)) File.Replace(temp, FilePath, null);
            else File.Move(temp, FilePath);
        }

        internal string PasswordFor(Receiver receiver)
        {
            string encrypted;
            if (receiver == null || !Passwords.TryGetValue(receiver.Key, out encrypted)) return "";
            try {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(encrypted),
                                                                        null, DataProtectionScope.CurrentUser));
            }
            catch (CryptographicException) { return ""; }
            catch (FormatException) { return ""; }
        }

        internal void RememberPassword(Receiver receiver, string password)
        {
            if (String.IsNullOrEmpty(password)) { Passwords.Remove(receiver.Key); return; }
            if (PasswordFor(receiver) == password) return;
            Passwords[receiver.Key] = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(password),
                                                                    null, DataProtectionScope.CurrentUser));
        }
    }

    internal static class LoginShortcut
    {
        private static string FilePath { get { return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Startup), "PodRelay.lnk"); } }
        internal static bool Exists { get { return File.Exists(FilePath); } }
        internal static void Set(bool enabled)
        {
            Write(FilePath, Process.GetCurrentProcess().MainModule.FileName, enabled);
        }
        internal static void Write(string path, string exe, bool enabled)
        {
            if (!enabled) { File.Delete(path); return; }
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
            dynamic shortcut = shell.CreateShortcut(path);
            shortcut.TargetPath = exe;
            shortcut.Arguments = "--tray";
            shortcut.WorkingDirectory = Path.GetDirectoryName(exe);
            shortcut.Description = "PodRelay";
            shortcut.Save();
        }
    }
}
