using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ellipse = System.Windows.Shapes.Ellipse;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace PodRelay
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

        internal Desktop(Window window)
        {
            this.window = window;
            devices = Get<ComboBox>("Devices"); clock = Get<ComboBox>("Clock");
            connect = Get<Button>("Connect"); scan = Get<Button>("Scan"); password = Get<PasswordBox>("Password");
            mute = Get<CheckBox>("Mute"); auto = Get<CheckBox>("Auto"); startup = Get<CheckBox>("Startup");
            engine = new Engine(window.Dispatcher, OnMessage, EngineStopped);
            icon = System.Drawing.Icon.ExtractAssociatedIcon(Process.GetCurrentProcess().MainModule.FileName);
            tray = new Forms.NotifyIcon { Icon = icon, Text = "PodRelay" };
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("打开 PodRelay", null, (s,e) => Show());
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
            timer.Stop();
            tray.Visible = false;
            engine.Dispose();
            Application.Current.Shutdown();
        }
        public void Dispose()
        {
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
            string color = value == State.Playing ? "#6CE0B4" :
                value == State.Error || value == State.Waiting ? "#FAC58B" :
                value == State.Connecting ? "#AEC5FF" : "#A6B2D1";
            Get<Ellipse>("StatusLight").Fill = (Brush)new BrushConverter().ConvertFromString(color);
            Get<StackPanel>("MeterPanel").Visibility = value == State.Playing ? Visibility.Visible : Visibility.Collapsed;
            if (value != State.Playing) Get<ProgressBar>("Meter").Value = 0;
            string hint = "PodRelay · " + title + (value == State.Playing && target != null ? " · " + target.name : "");
            tray.Text = hint.Length > 62 ? hint.Substring(0,62) : hint;
            Controls();
        }
        private void Controls()
        {
            bool busy = inSession || state == State.Stopping;
            devices.IsEnabled = !busy;
            scan.IsEnabled = ready && !scanning && !busy;
            Get<Button>("Add").IsEnabled = !busy;
            password.IsEnabled = !busy; clock.IsEnabled = !busy;
            string command = state == State.Playing ? "断开连接" :
                state == State.Connecting ? "取消连接" : state == State.Waiting ? "取消自动重连" :
                state == State.Stopping ? "正在断开…" : "连接并播放";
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
            foreach (Receiver item in new[] { manual, prefs.Last, preferred })
                if (item != null && !items.Any(d => Same(d,item))) items.Add(item);
            ignore = true;
            Receiver before = Selected;
            devices.ItemsSource = items;
            devices.SelectedItem = items.FirstOrDefault(d => Same(d,preferred)) ?? items.FirstOrDefault();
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
            target = receiver;
            passwordInUse = Same(receiver, Selected) ? password.Password : prefs.PasswordFor(receiver);
            wantPlay = true; inSession = true; serial++;
            Notice("");
            Set(State.Connecting, "正在连接", receiver.name);
            if (!engine.Send(new { cmd="start", serial=serial, target=receiver, rediscover=automatic,
                                   mute=prefs.Mute, clock=prefs.Clock, password=passwordInUse })) {
                inSession = false;
                Set(State.Error, "音频服务不可用", "请重新启动 PodRelay。");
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
                    Set(State.Idle, "待连接", "选择与电脑在同一局域网的 HomePod。");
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
                        discovered.Count == 0 ? "未发现在线设备，可点「输入 IP」连接。" : "发现 " + discovered.Count + " 台局域网设备";
                    break;
                case "phase":
                    if (state != State.Stopping) Set(State.Connecting, "正在连接", Str(m,"message"));
                    break;
                case "playing":
                    if (!wantPlay || state == State.Stopping) { engine.Send(new {cmd="stop"}); break; }
                    string oldKey = target.Key;
                    if (!String.IsNullOrEmpty(Str(m,"id"))) target.id = Str(m,"id");
                    target.name = Str(m,"name"); target.host = Str(m,"host");
                    if (target.Key != oldKey) prefs.Passwords.Remove(oldKey);
                    prefs.RememberPassword(target, passwordInUse);
                    prefs.Last = target; Save();
                    RefreshChoices(target);
                    failures = 0;
                    Set(State.Playing, "正在投放", target.name + "   ·   AirPlay 2 / " + Str(m,"mode"));
                    break;
                case "meter":
                    Get<ProgressBar>("Meter").Value = Convert.ToDouble(m["peak"]);
                    break;
                case "notice": Notice(Str(m,"message")); break;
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
    }

    internal static class AddressDialog
    {
        internal static string Ask(Window owner)
        {
            var dialog = new Window { Owner=owner, Title="输入 HomePod 地址", SizeToContent=SizeToContent.Height,
                Width=365, ResizeMode=ResizeMode.NoResize, WindowStartupLocation=WindowStartupLocation.CenterOwner,
                ShowInTaskbar=false, FontFamily=owner.FontFamily, FontSize=14 };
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
