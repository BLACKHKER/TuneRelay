// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ellipse = System.Windows.Shapes.Ellipse;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace TuneRelay
{
    internal sealed class Desktop : IDisposable
    {
        private enum State { Starting, Idle, Connecting, Playing, Stopping, Waiting, Error }
        private readonly Window window;
        private readonly Preferences prefs = Preferences.Load();
        private readonly Engine engine;
        private readonly Forms.NotifyIcon tray;
        private readonly System.Drawing.Icon icon;
        private readonly DispatcherTimer timer;
        private readonly ComboBox devices, clock;
        private readonly Button connect, scan;
        private readonly PasswordBox password;
        private readonly CheckBox mute, auto, startup;
        private readonly Forms.ToolStripMenuItem trayAction;
        private State state;
        private Receiver target;
        private List<Receiver> discovered = new List<Receiver>();
        private Receiver manual;
        private bool ready, quitting, ignore, inSession, wantPlay, scanning;
        private int serial, failures, engineFailures;
        private DateTime retryAt, restartAt = DateTime.MaxValue;
        private string passwordInUse = "", lastIssue = "";
        private readonly Updates updates;
        private readonly CancellationTokenSource updateLifetime = new CancellationTokenSource();
        private CancellationTokenSource downloadCancel;
        private AvailableUpdate availableUpdate;
        private bool checkingUpdate, downloadingUpdate;
        private DateTime nextUpdateCheck = DateTime.MaxValue;
        private bool syncingVolume;
        private int volumeRequest;

        internal Desktop(Window window, Updates updates = null)
        {
            this.window = window;
            this.updates = updates ?? new Updates();
            devices = Get<ComboBox>("Devices"); clock = Get<ComboBox>("Clock");
            connect = Get<Button>("Connect"); scan = Get<Button>("Scan"); password = Get<PasswordBox>("Password");
            mute = Get<CheckBox>("Mute"); auto = Get<CheckBox>("Auto"); startup = Get<CheckBox>("Startup");
            engine = new Engine(window.Dispatcher, OnMessage, EngineStopped);
            icon = System.Drawing.Icon.ExtractAssociatedIcon(Process.GetCurrentProcess().MainModule.FileName);
            if (icon != null) window.Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                icon.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromWidthAndHeight(32,32));
            tray = new Forms.NotifyIcon { Icon = icon, Text = "TuneRelay" };
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("打开 TuneRelay", null, (s,e) => Show());
            trayAction = new Forms.ToolStripMenuItem("连接并播放", null, (s,e) => Primary());
            menu.Items.Add(trayAction);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("退出", null, (s,e) => Quit());
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += (s,e) => Show();
            window.Closing += (s,e) => { if (!quitting) { e.Cancel = true; window.Hide(); } };
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            timer.Tick += (s,e) => Tick();
            mute.IsChecked = prefs.Mute; auto.IsChecked = prefs.AutoConnect; startup.IsChecked = LoginShortcut.Exists;
            clock.SelectedIndex = prefs.Clock == "PTP" ? 2 : prefs.Clock == "NTP" ? 1 : 0;
            devices.SelectionChanged += (s,e) => {
                if (!ignore) {
                    password.Password = prefs.PasswordFor(Selected);
                    if (state == State.Waiting) CancelWaiting();
                    Controls();
                }
            };
            connect.Click += (s,e) => Primary();
            scan.Click += (s,e) => Scan();
            Get<Button>("Add").Click += (s,e) => AddDevice();
            Get<Button>("Logs").Click += (s,e) => OpenLog();
            Get<TextBlock>("UpdateStatus").Text = "当前版本 " + Release.Version;
            Get<Button>("Update").Click += (s,e) => UpdateClicked();
            Get<Slider>("Volume").ValueChanged += (s,e) => {
                if (syncingVolume || state != State.Playing) return;
                SendVolume();
            };
            mute.Click += (s,e) => {
                prefs.Mute = mute.IsChecked == true; Save();
                engine.Send(new {cmd="mute", enabled=prefs.Mute});
            };
            auto.Click += (s,e) => {
                prefs.AutoConnect = auto.IsChecked == true; Save();
                if (!prefs.AutoConnect && state == State.Waiting) CancelWaiting();
                else if (prefs.AutoConnect && !inSession && ready && prefs.Last != null)
                    StartSession(prefs.Last, true);
            };
            startup.Click += (s,e) => {
                try { LoginShortcut.Set(startup.IsChecked == true); }
                catch (Exception ex) { startup.IsChecked = LoginShortcut.Exists; Notice(ex.Message); }
            };
            clock.SelectionChanged += (s,e) => {
                prefs.Clock = clock.SelectedIndex == 2 ? "PTP" : clock.SelectedIndex == 1 ? "NTP" : "auto";
                Save();
            };
        }
        private T Get<T>(string name) where T : class { return (T)window.FindName(name); }
        private Receiver Selected { get { return devices.SelectedItem as Receiver; } }
        private static string Str(Dictionary<string,object> data, string key)
        {
            object value; return data.TryGetValue(key, out value) && value != null ? value.ToString() : "";
        }
        private void Save()
        {
            try { prefs.Save(); } catch (Exception ex) { Notice("无法保存设置。" + ex.Message); }
        }
        internal void Start(bool hidden)
        {
            tray.Visible = true;
            RefreshChoices(prefs.Last);
            Set(State.Starting, "正在启动", "正在打开音频服务。");
            timer.Start();
            if (!hidden) Show();
            LaunchEngine();
            CheckUpdates(false);
        }
        private void LaunchEngine()
        {
            restartAt = DateTime.MaxValue;
            try { engine.Start(); } catch (Exception ex) { EngineStopped(ex.Message); }
        }
        internal void Show()
        {
            window.Show();
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
        }
        internal void Quit()
        {
            if (quitting) return;
            quitting = true;
            updateLifetime.Cancel();
            timer.Stop();
            tray.Visible = false;
            engine.Dispose();
            Application.Current.Shutdown();
        }
        public void Dispose()
        {
            updateLifetime.Cancel();
            updates.Dispose();
            timer.Stop();
            engine.Dispose();
            tray.Visible = false;
            if (tray.ContextMenuStrip != null) tray.ContextMenuStrip.Dispose();
            tray.Dispose();
            if (icon != null) icon.Dispose();
        }
        private void Notice(string message)
        {
            var label = Get<TextBlock>("Warning");
            label.Text = message;
            label.Visibility = String.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        }
        private void Set(State value, string title, string detail)
        {
            state = value;
            Get<TextBlock>("Status").Text = title;
            Get<TextBlock>("Detail").Text = detail;
            Get<TextBlock>("Detail").ToolTip = detail;
            string color = value == State.Playing ? "#1C7C67" :
                value == State.Error || value == State.Waiting ? "#AF6C2F" :
                value == State.Connecting ? "#50918A" : "#809689";
            Get<Ellipse>("StatusLight").Fill = (Brush)new BrushConverter().ConvertFromString(color);
            Get<Slider>("Volume").IsEnabled = value == State.Playing;
            if (value != State.Playing && value != State.Connecting) ResetVolume();
            string hint = "TuneRelay · " + title + (value == State.Playing && target != null ? " · " + target.DisplayName : "");
            tray.Text = hint.Length > 62 ? hint.Substring(0,62) : hint;
            Controls();
        }
        private void Controls()
        {
            bool busy = inSession || state == State.Stopping;
            devices.IsEnabled = !busy;
            scan.IsEnabled = ready && !scanning && !busy;
            Get<Button>("Add").IsEnabled = !busy;
            password.IsEnabled = !busy; clock.IsEnabled = !busy && !(Selected?.IsStereo ?? false);
            clock.ToolTip = Selected?.IsStereo == true ? "立体声组合固定使用共享 PTP 时钟" : null;
            string command = state == State.Playing ? "断开连接" :
                state == State.Connecting ? "取消连接" : state == State.Waiting ? "取消自动重连" :
                state == State.Stopping ? "正在断开…" : Selected?.IsStereo == true ? "连接立体声组合" : "连接并播放";
            connect.Content = command;
            connect.IsEnabled = ready && (busy || Selected != null) && state != State.Stopping;
            trayAction.Text = command;
            trayAction.Enabled = connect.IsEnabled;
        }
        private void Scan()
        {
            if (!ready || scanning) return;
            scanning = engine.Send(new {cmd="scan"});
            if (scanning) Get<TextBlock>("ScanResult").Text = "正在发现局域网中的设备…";
            Controls();
        }
        private static bool Same(Receiver a, Receiver b)
        {
            if (a == null || b == null) return false;
            if (!String.IsNullOrEmpty(a.id) && !String.IsNullOrEmpty(b.id)) return a.id == b.id;
            return a.host == b.host && a.port == b.port;
        }
        private void RefreshChoices(Receiver preferred)
        {
            var items = new List<Receiver>(discovered);
            Func<Receiver,Receiver,bool> matches = (a,b) => Same(a,b) ||
                (a.IsStereo && a.members != null && a.members.Any(m => Same(m,b)));
            foreach (Receiver item in new[] { manual, prefs.Last, preferred })
                if (item != null && !items.Any(d => matches(d,item))) items.Add(item);
            ignore = true;
            Receiver before = Selected;
            devices.ItemsSource = items;
            devices.SelectedItem = items.FirstOrDefault(d => matches(d,preferred)) ?? items.FirstOrDefault();
            if (!Same(before, Selected)) password.Password = prefs.PasswordFor(Selected);
            ignore = false;
            Controls();
        }
        private void AddDevice()
        {
            string address = AddressDialog.Ask(window);
            if (address == null) return;
            string[] parts = address.Split(':');
            int port = parts.Length == 2 ? Int32.Parse(parts[1]) : 7000;
            manual = new Receiver { name="HomePod", host=parts[0], port=port, id="", model="AirPlay 2" };
            if (state == State.Waiting) CancelWaiting();
            RefreshChoices(manual);
        }
        private void Primary()
        {
            if (state == State.Waiting) { CancelWaiting(); return; }
            if (inSession) {
                wantPlay = false;
                engine.Send(new {cmd="stop"});
                Set(State.Stopping, "正在断开", "正在释放 HomePod 并恢复本机声音。");
            } else if (ready && Selected != null) {
                failures = 0; StartSession(Selected, false);
            }
        }
        private void StartSession(Receiver receiver, bool automatic)
        {
            if (quitting || !ready || inSession || receiver == null) return;
            ResetVolume();
            target = receiver;
            passwordInUse = Same(receiver, Selected) ? password.Password : prefs.PasswordFor(receiver);
            wantPlay = true; inSession = true; serial++;
            Notice("");
            Set(State.Connecting, "正在连接", receiver.DisplayName);
            if (!engine.Send(new { cmd="start", serial=serial, target=receiver, rediscover=automatic,
                                   mute=prefs.Mute, clock=prefs.Clock, password=passwordInUse })) {
                inSession = false;
                Set(State.Error, "音频服务不可用", "请重新启动 TuneRelay。");
            }
        }
        private void CancelWaiting()
        {
            wantPlay = false; failures = 0;
            Set(State.Idle, "已断开", "已暂停本次自动重连。");
        }
        private void EngineStopped(string message)
        {
            if (quitting) return;
            ready = inSession = scanning = false;
            engineFailures++;
            Set(State.Error, "音频服务已停止", message);
            restartAt = DateTime.UtcNow.AddSeconds(Math.Min(60, 2 << Math.Min(5, engineFailures-1)));
        }
        private void Schedule(string issue)
        {
            failures = Math.Min(failures + 1, 6);
            retryAt = DateTime.UtcNow.AddSeconds(Math.Min(60, 3 * (1 << (failures - 1))));
            lastIssue = issue;
            Waiting();
        }
        private void Waiting()
        {
            int seconds = Math.Max(0, (int)Math.Ceiling((retryAt - DateTime.UtcNow).TotalSeconds));
            Set(State.Waiting, "等待自动重连", lastIssue + "  " + seconds + " 秒后重试。");
        }
        private void Tick()
        {
            if (quitting) return;
            if (!checkingUpdate && !downloadingUpdate && DateTime.UtcNow >= nextUpdateCheck) CheckUpdates(false);
            if (!ready && DateTime.UtcNow >= restartAt) { LaunchEngine(); return; }
            if (state != State.Waiting) return;
            if (DateTime.UtcNow >= retryAt) StartSession(target, true);
            else Waiting();
        }
        private bool everReady;
        private void OnMessage(Dictionary<string,object> m)
        {
            if (quitting) return;
            string kind = Str(m,"event");
            if (m.ContainsKey("serial") && Convert.ToInt32(m["serial"]) != serial) return;
            switch (kind) {
                case "ready":
                    ready = true; engineFailures = 0;
                    Set(State.Idle, "待连接", "选择同一局域网中的 HomePod");
                    Scan();
                    if (prefs.AutoConnect && ((!everReady && prefs.Last != null) || (everReady && wantPlay)))
                        StartSession(target ?? prefs.Last, true);
                    everReady = true;
                    break;
                case "devices":
                    scanning = false;
                    discovered = Preferences.Json.ConvertToType<List<Receiver>>(m["devices"]);
                    RefreshChoices(Selected ?? prefs.Last);
                    string issue = Str(m,"message");
                    Get<TextBlock>("ScanResult").Text = !String.IsNullOrEmpty(issue) ? issue :
                        discovered.Count == 0 ? "未发现设备，可在「更多设置」中手动添加。" : "";
                    break;
                case "phase":
                    if (state != State.Stopping) Set(State.Connecting, "正在连接", Str(m,"message"));
                    break;
                case "playing":
                    if (!wantPlay || state == State.Stopping) { engine.Send(new {cmd="stop"}); break; }
                    string oldKey = target.Key;
                    if (m.ContainsKey("target")) target = Preferences.Json.ConvertToType<Receiver>(m["target"]);
                    if (!String.IsNullOrEmpty(Str(m,"id"))) target.id = Str(m,"id");
                    target.name = Str(m,"name"); target.host = Str(m,"host");
                    if (target.Key != oldKey) prefs.Passwords.Remove(oldKey);
                    prefs.RememberPassword(target, passwordInUse);
                    prefs.Last = target; Save();
                    RefreshChoices(target);
                    failures = 0;
                    Set(State.Playing, "正在投放", target.IsStereo ? "立体声组合 · 2 台 HomePod" : "通过 AirPlay 2 投放系统声音");
                    Get<TextBlock>("Detail").ToolTip = target.Details + "\n时钟：" + Str(m,"mode");
                    break;
                case "notice": Notice(Str(m,"message")); break;
                case "volume": ReceiveVolume(m); break;
                case "ended":
                    inSession = false; passwordInUse = "";
                    string why = Str(m,"message");
                    bool retry = m.ContainsKey("retry") && Convert.ToBoolean(m["retry"]);
                    if (wantPlay && prefs.AutoConnect && retry) {
                        Schedule(why.Length == 0 ? "连接已中断。" : why);
                    } else {
                        wantPlay = false;
                        Set(why.Length == 0 ? State.Idle : State.Error, why.Length == 0 ? "已断开" : "连接失败",
                            why.Length == 0 ? "可以选择设备再次播放。" : why);
                    }
                    break;
            }
        }
        private void OpenLog()
        {
            string path = Path.Combine(Preferences.DirectoryPath, "audio.log");
            try {
                if (File.Exists(path)) Process.Start(new ProcessStartInfo("notepad.exe", "\"" + path + "\"") { UseShellExecute=false });
                else Notice("音频服务尚未生成日志。");
            } catch (Exception ex) { Notice(ex.Message); }
        }

        private void ResetVolume()
        {
            volumeRequest = 0;
            syncingVolume = true;
            Get<Slider>("Volume").Value = 0;
            syncingVolume = false;
            Get<TextBlock>("VolumeValue").Text = "—";
            Get<TextBlock>("VolumeValue").ToolTip = null;
        }
        private void SendVolume()
        {
            if (state != State.Playing || quitting) return;
            volumeRequest++;
            int percent = (int)Get<Slider>("Volume").Value;
            var label = Get<TextBlock>("VolumeValue");
            label.Text = percent + "%";
            label.ToolTip = null;
            if (!engine.Send(new { cmd="volume", serial=serial, request=volumeRequest, percent=percent })) {
                label.Text = "—";
                label.ToolTip = "音频服务不可用，未调整音量";
            }
        }
        private void ReceiveVolume(Dictionary<string,object> message)
        {
            if (state != State.Playing && state != State.Connecting) return;
            if (Convert.ToInt32(message["request"]) < volumeRequest) return;
            object value;
            bool known = message.TryGetValue("percent", out value) && value != null;
            Get<TextBlock>("VolumeValue").Text = known ? Convert.ToInt32(value) + "%" : "—";
            Get<TextBlock>("VolumeValue").ToolTip = String.IsNullOrEmpty(Str(message,"message")) ? null : Str(message,"message");
            if (known && !Get<Slider>("Volume").IsMouseCaptureWithin) {
                syncingVolume = true;
                Get<Slider>("Volume").Value = Convert.ToInt32(value);
                syncingVolume = false;
            }
        }

        private async void CheckUpdates(bool manual)
        {
            if (quitting || checkingUpdate || downloadingUpdate) return;
            checkingUpdate = true;
            nextUpdateCheck = DateTime.UtcNow.AddHours(6);
            var button = Get<Button>("Update");
            var label = Get<TextBlock>("UpdateStatus");
            button.IsEnabled = false;
            label.Text = "正在检查更新…";
            label.ToolTip = null;
            try {
                availableUpdate = await updates.Check(updateLifetime.Token);
                if (quitting) return;
                label.Text = availableUpdate == null ? "当前已是最新版本 · " + Release.Version :
                             "发现新版本 " + availableUpdate.Version;
            } catch (Exception ex) {
                if (quitting) return;
                RecordUpdateFailure(ex);
                label.ToolTip = ex.ToString();
                label.Text = availableUpdate != null ? "发现新版本 " + availableUpdate.Version :
                             "检查失败：" + Updates.Explain(ex);
            } finally {
                checkingUpdate = false;
                if (!quitting) {
                    button.IsEnabled = true;
                    button.Content = availableUpdate == null ? "检查更新" : "↑ 更新到 " + availableUpdate.Version;
                }
            }
        }

        private async void UpdateClicked()
        {
            if (quitting) return;
            if (checkingUpdate) return;
            if (downloadingUpdate) { downloadCancel?.Cancel(); return; }
            if (availableUpdate == null) { CheckUpdates(true); return; }
            downloadingUpdate = true;
            if (MessageBox.Show(window, "下载 TuneRelay " + availableUpdate.Version + " 并打开安装向导？\n\n" +
                "下载完成后将停止投放并退出当前程序。安装版会使用已登记的位置；便携版将进入安装流程。",
                "更新 TuneRelay", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) {
                downloadingUpdate = false;
                return;
            }
            var button = Get<Button>("Update");
            var label = Get<TextBlock>("UpdateStatus");
            button.Content = "取消下载";
            label.Text = "正在下载安装包…";
            label.ToolTip = null;
            using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token)) {
                downloadCancel = cancel;
                var progress = new Progress<int>(value => {
                    if (!quitting && downloadingUpdate) label.Text = "正在下载更新 " + value + "%";
                });
                try {
                    string installer = await updates.Download(availableUpdate,
                        Path.Combine(Preferences.DirectoryPath, "updates"), progress, cancel.Token);
                    if (quitting) return;
                    cancel.Token.ThrowIfCancellationRequested();
                    using (var process = Process.Start(Updates.InstallerCommand(installer))) {
                        if (process == null) throw new IOException("无法启动安装向导。");
                    }
                    Quit();
                } catch (Exception ex) {
                    if (!quitting) {
                        if (!cancel.IsCancellationRequested) RecordUpdateFailure(ex);
                        label.Text = cancel.IsCancellationRequested ? "已取消下载，可重新更新" :
                                     "更新失败：" + Updates.Explain(ex);
                        label.ToolTip = ex.ToString();
                    }
                } finally {
                    downloadingUpdate = false;
                    downloadCancel = null;
                    if (!quitting) button.Content = "↑ 更新到 " + availableUpdate.Version;
                }
            }
        }

        private static void RecordUpdateFailure(Exception error)
        {
            try {
                Directory.CreateDirectory(Preferences.DirectoryPath);
                string path = Path.Combine(Preferences.DirectoryPath, "updates.log");
                if (File.Exists(path) && new FileInfo(path).Length > 512000) File.Delete(path);
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + error + Environment.NewLine);
            } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal static class AddressDialog
    {
        internal static string Ask(Window owner)
        {
            var dialog = new Window { Owner=owner, Title="输入 HomePod 地址", SizeToContent=SizeToContent.Height,
                Width=365, ResizeMode=ResizeMode.NoResize, WindowStartupLocation=WindowStartupLocation.CenterOwner,
                ShowInTaskbar=false, FontFamily=owner.FontFamily, FontSize=14,
                Background=owner.Background, Foreground=owner.Foreground, Resources=owner.Resources };
            var panel = new StackPanel { Margin=new Thickness(18) };
            panel.Children.Add(new TextBlock { Text="HomePod 的局域网 IPv4 地址，可附端口" });
            var entry = new TextBox { MinHeight=30, Margin=new Thickness(0,8,0,3), VerticalContentAlignment=VerticalAlignment.Center };
            panel.Children.Add(entry);
            var hint = new TextBlock { Text="例如 192.168.1.20 或 192.168.1.20:7000", FontSize=12 };
            panel.Children.Add(hint);
            var ok = new Button { Content="添加设备", IsDefault=true, MinHeight=32, Margin=new Thickness(0,12,0,0) };
            panel.Children.Add(ok);
            string result = null;
            ok.Click += (s,e) => {
                string[] parts = entry.Text.Trim().Split(':'); IPAddress ip; int port = 7000;
                if (parts.Length <= 2 && parts[0].Split('.').Length == 4 && IPAddress.TryParse(parts[0], out ip)
                    && ip.AddressFamily == AddressFamily.InterNetwork && (parts.Length == 1 ||
                        (Int32.TryParse(parts[1], out port) && port > 0 && port < 65536))) {
                    result = ip.ToString() + ":" + port; dialog.DialogResult = true;
                } else hint.Text="请填写有效的 IPv4 地址和端口。";
            };
            dialog.Content = panel;
            dialog.Loaded += (s,e) => entry.Focus();
            dialog.ShowDialog();
            return result;
        }
    }
}
