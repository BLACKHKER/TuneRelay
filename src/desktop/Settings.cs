// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace TuneRelay
{
    public sealed class Receiver
    {
        public string name { get; set; }
        public string host { get; set; }
        public int port { get; set; }
        public string id { get; set; }
        public string model { get; set; }
        public string version { get; set; }
        public string stereoId { get; set; }
        public Receiver[] members { get; set; }
        public string Key { get { return String.IsNullOrEmpty(id) ? host + ":" + port : id; } }
        [ScriptIgnore]
        public bool IsStereo { get { return !String.IsNullOrEmpty(stereoId); } }
        [ScriptIgnore]
        public string DisplayName { get { return (String.IsNullOrWhiteSpace(name) || name == host ? "HomePod" : name) +
            (IsStereo ? members != null && members.Length == 2 ? " · 立体声组合" : " · 组合不完整" : ""); } }
        [ScriptIgnore]
        public string Details { get { return (IsStereo ? "已在家庭 App 配对的立体声组合，使用共享 PTP 时钟\n" +
            String.Join("\n", Array.ConvertAll(members ?? new Receiver[0], m => m.name+"："+m.host+":"+m.port))+"\n" : "") + "地址：" + host + ":" + port +
            (String.IsNullOrWhiteSpace(model) ? "" : "\n型号：" + model) +
            (String.IsNullOrWhiteSpace(version) ? "" : "\n设备版本：" + version); } }
        public override string ToString() { return DisplayName; }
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
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TuneRelay");
        internal static readonly string PreviousDirectoryPath = Path.Combine(
            Path.GetDirectoryName(DirectoryPath), Release.PreviousName);
        private static string FilePath { get { return Path.Combine(DirectoryPath, "settings.json"); } }

        private static void MigratePreviousProfile()
        {
            // Never overwrite preferences already saved by the renamed application.
            if (File.Exists(FilePath)) return;
            string previous = Path.Combine(PreviousDirectoryPath, "settings.json");
            if (!File.Exists(previous)) return;
            Directory.CreateDirectory(DirectoryPath);
            File.Copy(previous, FilePath, false);
            // Move a crash recovery record once; a stale copy could undo a later mute.
            string lease = Path.Combine(PreviousDirectoryPath, "mute-lease.json");
            string destination = Path.Combine(DirectoryPath, "mute-lease.json");
            if (File.Exists(lease) && !File.Exists(destination)) File.Move(lease, destination);
        }

        internal static Preferences Load()
        {
            try {
                MigratePreviousProfile();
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
            Environment.GetFolderPath(Environment.SpecialFolder.Startup), "TuneRelay.lnk"); } }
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
            shortcut.Description = "TuneRelay";
            shortcut.Save();
        }
    }
}
