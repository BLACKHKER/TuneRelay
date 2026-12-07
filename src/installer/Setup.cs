// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly:AssemblyTitle("TuneRelay 安装程序")]
[assembly:AssemblyProduct("TuneRelay")]

internal static class Setup
{
    private static readonly string Log = Path.Combine(Path.GetTempPath(), "TuneRelay-install.log");

    private static void VerifyPayload(string target)
    {
        foreach (string relative in new[] { "TuneRelay.exe", @"engine\TuneRelay.Audio.exe", @"engine\TuneRelay.Native.dll", "LICENSE", "NOTICE" })
        {
            string path = Path.Combine(target, relative);
            if (!File.Exists(path))
                throw new IOException("安装后缺少程序文件：" + path + "。请重试安装。安装日志位于 " + Log);
        }
    }

    private static string Arguments(string msi, string target, bool repair, bool keepLogin)
    {
        // A quoted drive root must not end in a backslash immediately before the closing quote.
        string directory = target.EndsWith("\\", StringComparison.Ordinal) ? target + "." : target;
        return "/i \"" + msi + "\" INSTALLDIR=\"" + directory + "\"" +
               (repair ? " REINSTALL=ALL REINSTALLMODE=vamus" : "") + (keepLogin ? " KEEPLOGIN=1" : "") +
               " /qn /norestart /L*v \"" + Log + "\"";
    }

    private static int Install(string target)
    {
        if (File.Exists(target))
            throw new IOException("所选位置是文件。请选择文件夹。");
        string sid;
        using (WindowsIdentity user = WindowsIdentity.GetCurrent()) sid = user.User.Value;
        using (var mutex = new Mutex(false, @"Local\TuneRelay.Setup." + sid))
        {
            try
            {
                if (!mutex.WaitOne(0))
                    return 1618;
            }
            catch (AbandonedMutexException)
            {
            }
            try
            {
                var current = InstallerPackage.FindInstalled();
                string code = InstallerPackage.SelectProduct(current, target);
                bool repair = current != null && current.Code == code;
                bool keepLogin = current != null &&
                                 (File.Exists(Path.Combine(
                                     Environment.GetFolderPath(Environment.SpecialFolder.Startup), "TuneRelay.lnk")) ||
                                  File.Exists(Path.Combine(
                                     Environment.GetFolderPath(Environment.SpecialFolder.Startup), Release.PreviousName + ".lnk")));
                string work = Path.Combine(Path.GetTempPath(), "TuneRelay-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(work);
                string msi = Path.Combine(work, "TuneRelay.msi");
                try
                {
                    InstallerPackage.Extract(msi, code);
                    var info =
                        new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                                             Arguments(msi, target, repair, keepLogin)) { UseShellExecute = false,
                                                                                          CreateNoWindow = true };
                    using (Process child = Process.Start(info))
                    {
                        child.WaitForExit();
                        if (child.ExitCode == 0 || child.ExitCode == 3010)
                            VerifyPayload(target);
                        return child.ExitCode;
                    }
                }
                finally
                {
                    File.Delete(msi);
                    Directory.Delete(work, false);
                }
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        bool quiet = Array.IndexOf(args, "--quiet") >= 0;
        try
        {
            if (args.Length == 2 && args[0] == "--extract")
            {
                InstallerPackage.Extract(Path.GetFullPath(args[1]), PackageIds.Primary);
                return 0;
            }
            string requested = null;
            for (int i = 0; i < args.Length; ++i)
            {
                if (args[i] == "--quiet")
                    continue;
                if (args[i] != "--install-dir" || requested != null || i + 1 == args.Length)
                    throw new ArgumentException("用法：TuneRelay-Setup.exe [--quiet] [--install-dir \"完整路径\"]");
                requested = InstallerPackage.NormalizeDirectory(args[++i]);
            }
            if (Environment.OSVersion.Version.Build < 22000)
            {
                if (!quiet)
                    MessageBox.Show("此版本的系统声音采集需要 Windows 11 x64。", "TuneRelay");
                return 1633;
            }
            var current = InstallerPackage.FindInstalled();
            string target = requested ?? InstallerPackage.SuggestedDirectory(current);
            return quiet ? Install(target) : Wizard(current, target);
        }
        catch (Exception error)
        {
            if (!quiet)
                MessageBox.Show(error.Message, "TuneRelay", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return error is ArgumentException ? 87 : 1;
        }
    }

    private static string ActionText(InstalledProduct current, string path)
    {
        if (current == null)
            return "安装";
        if (!InstallerPackage.SameDirectory(current.Directory, path))
            return "迁移安装";
        return InstallerPackage.IsCurrent(current.Code) ? "修复安装" : "更新安装";
    }

    private static int Wizard(InstalledProduct current, string initialDirectory)
    {
        Application.EnableVisualStyles();
        using (var form = new Form { Text = "安装 TuneRelay " + Release.Version, StartPosition = FormStartPosition.CenterScreen,
                                     FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false,
                                     MinimizeBox = false, ClientSize = new Size(546, 274),
                                     AutoScaleDimensions = new SizeF(96, 96), AutoScaleMode = AutoScaleMode.Dpi,
                                     Font = new Font("Microsoft YaHei UI", 9), BackColor = Color.FromArgb(244, 247, 243) })
        {
            form.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            var title = new Label { Text = "TuneRelay", Font = new Font("Segoe UI", 21, FontStyle.Bold),
                                    AutoSize = true, Location = new Point(20, 12) };
            var detail = new Label { Text = "将 Windows 系统声音发送到 HomePod。", AutoSize = true,
                                     Location = new Point(23, 62), ForeColor = Color.FromArgb(101, 120, 109) };
            var label =
                new Label { Text = "安装位置(&D)", AutoSize = true, Location = new Point(23, 101), TabIndex = 0 };
            var directory =
                new TextBox { Name = "InstallDirectory", Text = initialDirectory,
                              Bounds = new Rectangle(24, 125, 405, 25), TabIndex = 1, AccessibleName = "安装位置" };
            var browse = new Button { Text = "浏览…", Bounds = new Rectangle(437, 122, 85, 30), TabIndex = 2 };
            var status = new Label { Bounds = new Rectangle(23, 158, 500, 47), ForeColor = detail.ForeColor };
            string hint = current == null ? "为当前 Windows 用户安装。"
                                          : "已检测到 TuneRelay。选择其他文件夹可迁移程序，并保留音箱和自启设置。";
            status.Text = hint;
            var launch = new CheckBox { Text = "安装完成后打开 TuneRelay", Checked = true, AutoSize = true,
                                        Location = new Point(24, 226), TabIndex = 3 };
            var action = new Button { Text = ActionText(current, initialDirectory),
                                      Bounds = new Rectangle(419, 215, 103, 36),
                                      BackColor = Color.FromArgb(28, 124, 103),
                                      FlatStyle = FlatStyle.Flat,
                                      ForeColor = Color.White,
                                      TabIndex = 4 };
            action.FlatAppearance.BorderSize = 0;
            form.Controls.AddRange(
                new Control[] { title, detail, label, directory, browse, status, launch, action });
            form.AcceptButton = action;
            bool busy = false;
            int result = 1602;
            string normalized = initialDirectory;
            Action validate = () =>
            {
                try
                {
                    normalized = InstallerPackage.NormalizeDirectory(directory.Text);
                    if (File.Exists(normalized))
                        throw new ArgumentException("所选位置是文件。请选择文件夹。");
                    action.Text = ActionText(current, normalized);
                    status.Text = hint;
                    status.ForeColor = detail.ForeColor;
                    action.Enabled = true;
                }
                catch (Exception error)
                {
                    normalized = null;
                    action.Enabled = false;
                    status.Text = error.Message;
                    status.ForeColor = Color.Firebrick;
                }
            };
            directory.TextChanged += (s, e) => validate();
            browse.Click += (s, e) =>
            {
                using (var picker = new FolderBrowserDialog { Description = "选择 TuneRelay 的安装文件夹",
                                                              ShowNewFolderButton = true })
                {
                    string start = normalized;
                    while (!String.IsNullOrEmpty(start) && !Directory.Exists(start))
                        start = Path.GetDirectoryName(start);
                    if (!String.IsNullOrEmpty(start))
                        picker.SelectedPath = start;
                    if (picker.ShowDialog(form) == DialogResult.OK)
                        directory.Text = picker.SelectedPath;
                }
            };
            form.FormClosing += (s, e) =>
            {
                if (busy)
                    e.Cancel = true;
            };
            action.Click += async (s, e) =>
            {
                if (busy || normalized == null)
                    return;
                string target = normalized;
                busy = true;
                directory.Enabled = browse.Enabled = launch.Enabled = action.Enabled = false;
                status.ForeColor = detail.ForeColor;
                status.Text =
                    ActionText(current, target) == "迁移安装" ? "正在迁移到所选位置…" : "正在安装到所选位置…";
                action.Text = "请稍候…";
                try
                {
                    result = await Task.Run(() => Install(target));
                    if (result == 0 || result == 3010)
                    {
                        if (launch.Checked)
                        {
                            try
                            {
                                Process.Start(new ProcessStartInfo(Path.Combine(target, "TuneRelay.exe")) {
                                    WorkingDirectory = target, UseShellExecute = false
                                });
                            }
                            catch (Exception error)
                            {
                                MessageBox.Show(form, "安装已完成。打开 TuneRelay 时遇到问题。\r\n" + error.Message,
                                                "TuneRelay");
                            }
                        }
                        busy = false;
                        form.Close();
                        return;
                    }
                    status.Text = result == 1618 ? "另一个安装正在进行，请稍后重试。"
                                                 : "Windows Installer 返回 " + result + "。安装日志位于 " + Log;
                }
                catch (Exception error)
                {
                    status.Text = error.Message;
                    result = 1;
                }
                busy = false;
                directory.Enabled = browse.Enabled = launch.Enabled = action.Enabled = true;
                status.ForeColor = Color.Firebrick;
                action.Text = "重试";
            };
            validate();
            Application.Run(form);
            return result;
        }
    }
}
