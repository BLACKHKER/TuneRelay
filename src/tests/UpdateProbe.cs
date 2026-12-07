// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using TuneRelay;

internal static class UpdateProbe
{
    private static readonly byte[] Payload = Enumerable.Range(0, 180000).Select(i => (byte)(i % 251)).ToArray();
    private static readonly string Future = new Version(new Version(Release.Version).Major,
        new Version(Release.Version).Minor, new Version(Release.Version).Build + 1).ToString();
    private static string Hash(byte[] bytes) {
        using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }
    private static string Metadata(string tag = "v0.0.3", bool draft = false, bool prerelease = false,
                                   string url = null, string digest = null, string asset = "0.0.3", string extension = ".exe") {
        return new JavaScriptSerializer().Serialize(new {
            tag_name=tag, draft=draft, prerelease=prerelease,
            assets=new[] { new { name="TuneRelay-Setup-"+asset+"-x64"+extension, state="uploaded", size=Payload.Length,
                digest=digest ?? "sha256:" + Hash(Payload),
                browser_download_url=url ?? "https://github.com/BLACKHKER/TuneRelay/releases/download/"+tag+
                                          "/TuneRelay-Setup-"+asset+"-x64"+extension } }
        });
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Reject(Action action) {
        try { action(); } catch (IOException) { return; }
        throw new Exception("Invalid release accepted");
    }
    private sealed class SlowStream : MemoryStream
    {
        internal SlowStream(byte[] data) : base(data) { }
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancel) {
            await Task.Delay(5000, cancel);
            return await base.ReadAsync(buffer, offset, count, cancel);
        }
    }
    private sealed class Progress : IProgress<int>
    {
        internal int Last = -1;
        public void Report(int value) { Check(value >= Last && value <= 100, "Invalid progress"); Last = value; }
    }
    private sealed class Handler : HttpMessageHandler
    {
        internal HttpStatusCode Status = HttpStatusCode.OK;
        internal HttpStatusCode ManifestStatus = HttpStatusCode.NotFound;
        internal string Json = Metadata("v"+Future, asset:Future);
        internal string Reset;
        internal int ApiCalls;
        internal byte[] Data = Payload;
        internal bool UnknownLength, Wait, Slow;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) {
            if (Wait) await Task.Delay(Timeout.Infinite, cancel);
            bool api = request.RequestUri.Host == "api.github.com";
            bool manifest = request.RequestUri.AbsolutePath.EndsWith("/update.json", StringComparison.Ordinal);
            if (api) ApiCalls++;
            Check(request.Headers.UserAgent.ToString().Contains("TuneRelay/"), "Missing user agent");
            var response = new HttpResponseMessage(manifest ? ManifestStatus : Status) { RequestMessage=request };
            if (api && Reset != null) {
                response.Headers.Add("X-RateLimit-Remaining", "0");
                response.Headers.Add("X-RateLimit-Reset", Reset);
            }
            response.Content = api || manifest ? (HttpContent)new StringContent(Json) : new StreamContent(Slow ? new SlowStream(Data) : new MemoryStream(Data));
            if (!api && !manifest && !UnknownLength) response.Content.Headers.ContentLength = Data.Length;
            return response;
        }
    }
    private static async Task ServiceTests(string directory) {
        Check(Updates.Explain(new IOException("发布版本号格式不正确。")).Contains("版本号"), "Metadata error masked as network failure");
        Check(Updates.Explain(new HttpRequestException("Failed", new System.Net.Sockets.SocketException(10013))).Contains("Windows"), "Firewall error hidden");
        Check(Updates.Explain(new TaskCanceledException()).Contains("超时"), "Timeout error hidden");
        Check(Updates.Explain(new HttpRequestException("Failed", new ArgumentException("Invalid protocol", "sslProtocolType"))).Contains("TLS"),
              "TLS compatibility error misreported as network failure");
        Check(Updates.Parse(Metadata(), "0.0.2").Version == "0.0.3", "New release not found");
        Check(Updates.Parse(Metadata(), "0.0.3") == null, "Same version offered");
        Check(Updates.Parse(Metadata(), "0.0.4") == null, "Downgrade offered");
        Check(Updates.Parse(Metadata("v0.0.10", asset:"0.0.10"), "0.0.9") != null, "Lexical version comparison");
        Check(Updates.Parse(Metadata(draft:true), "0.0.2") == null, "Draft offered");
        Check(Updates.Parse(Metadata(prerelease:true), "0.0.2") == null, "Prerelease offered");
        Reject(() => Updates.Parse(Metadata("v0.0.3-beta"), "0.0.2"));
        Reject(() => Updates.Parse(Metadata(asset:"0.0.4"), "0.0.2"));
        Reject(() => Updates.Parse(Metadata(url:"https://example.com/setup.exe"), "0.0.2"));
        Reject(() => Updates.Parse(Metadata(url:"http://github.com/BLACKHKER/TuneRelay/releases/download/v0.0.3/TuneRelay-Setup-0.0.3-x64.exe"), "0.0.2"));
        Reject(() => Updates.Parse(Metadata(digest:""), "0.0.2"));
        Reject(() => Updates.Parse(Metadata().Replace("180000", "300000000"), "0.0.2"));
        Check(Updates.Parse(Metadata(extension:".msi"), "0.0.2").FileName.EndsWith(".msi"), "MSI-only release rejected");
        var mixed = new JavaScriptSerializer().Deserialize<Updates.ReleaseInfo>(Metadata(extension:".msi"));
        mixed.assets.Add(new JavaScriptSerializer().Deserialize<Updates.ReleaseInfo>(Metadata()).assets[0]);
        Check(Updates.Parse(new JavaScriptSerializer().Serialize(mixed), "0.0.2").FileName.EndsWith(".exe"), "EXE wizard not preferred");
        mixed.assets[1].state = "starter";
        Check(Updates.Parse(new JavaScriptSerializer().Serialize(mixed), "0.0.2").FileName.EndsWith(".msi"), "Unfinished EXE blocked uploaded MSI");
        Reject(() => Updates.Parse(Metadata(extension:".msi", url:"https://example.com/setup.msi"), "0.0.2"));
        Reject(() => Updates.Parse(Metadata(extension:".msi", digest:""), "0.0.2"));
        Reject(() => Updates.Parse(Metadata(extension:".msi", asset:"0.0.4"), "0.0.2"));
        try { Updates.Parse(Metadata(extension:".zip"), "0.0.2"); throw new Exception("ZIP accepted as an installer"); }
        catch (IOException ex) { Check(ex.Message.Contains("ZIP") && ex.Message.Contains("update.json"), "Missing installer guidance is unclear"); }
        var handler = new Handler();
        using (var updates = new Updates(handler)) {
            var update = await updates.Check(CancellationToken.None);
            var progress = new Progress();
            string path = await updates.Download(update, directory, progress, CancellationToken.None);
            Check(File.ReadAllBytes(path).SequenceEqual(Payload), "Downloaded content changed");
            Check(progress.Last == 100, "Download progress incomplete");
            var command = Updates.InstallerCommand(path);
            Check(command.FileName == path && command.UseShellExecute && command.Arguments == "", "Wrong installation handoff");
            Directory.Delete(Path.GetDirectoryName(path), true);
            handler.Json = Metadata("v"+Future, asset:Future, extension:".msi");
            var msiUpdate = await updates.Check(CancellationToken.None);
            string msiPath = await updates.Download(msiUpdate, directory, null, CancellationToken.None);
            var msiCommand = Updates.InstallerCommand(msiPath);
            Check(File.ReadAllBytes(msiPath).SequenceEqual(Payload) && msiPath.EndsWith(".msi") &&
                  msiCommand.FileName == Path.Combine(Environment.SystemDirectory,"msiexec.exe") &&
                  msiCommand.Arguments == "/i \""+msiPath+"\"" && msiCommand.UseShellExecute,
                  "MSI download or Windows Installer handoff failed");
            Directory.Delete(Path.GetDirectoryName(msiPath), true);
            handler.Json = Metadata("v"+Future, asset:Future);
            handler.Data = Payload.Select(b => (byte)(b ^ 1)).ToArray();
            try { await updates.Download(update, directory, null, CancellationToken.None); throw new Exception("Bad hash accepted"); }
            catch (IOException) { }
            handler.Data = Payload.Take(100).ToArray();
            handler.UnknownLength = true;
            try { await updates.Download(update, directory, null, CancellationToken.None); throw new Exception("Truncated download accepted"); }
            catch (IOException) { }
            Check(!Directory.EnumerateFileSystemEntries(directory).Any(), "Failed downloads left files behind");
            handler.Status = HttpStatusCode.NotFound;
            Check(await updates.Check(CancellationToken.None) == null, "No-release response mishandled");
            handler.Status = (HttpStatusCode)429;
            handler.Reset = DateTimeOffset.UtcNow.AddMinutes(20).ToUnixTimeSeconds().ToString();
            try { await updates.Check(CancellationToken.None); throw new Exception("Rate limit ignored"); }
            catch (IOException ex) { Check(ex.Message.Contains("后重试"), "API reset time not shown"); }
            int before = handler.ApiCalls;
            try { await updates.Check(CancellationToken.None); throw new Exception("API cooldown ignored"); }
            catch (IOException) { Check(handler.ApiCalls == before, "API retried before its reset time"); }
            handler.ManifestStatus = HttpStatusCode.OK;
            Check((await updates.Check(CancellationToken.None)).Version == Future && handler.ApiCalls == before,
                  "Manifest did not bypass the exhausted API quota");
            handler.Json = Metadata("v"+Release.Version, asset:Release.Version);
            Check(await updates.Check(CancellationToken.None) == null && handler.ApiCalls == before,
                  "Up-to-date manifest unnecessarily queried API");
            handler.Json = Metadata("v"+Future, asset:Future, digest:"");
            try { await updates.Check(CancellationToken.None); throw new Exception("Manifest without digest accepted"); }
            catch (IOException) { Check(handler.ApiCalls == before, "Invalid manifest fell back to API"); }
            handler.Json = Metadata("v"+Future, asset:Future);
            handler.Wait = true;
            using (var cancel = new CancellationTokenSource(100)) {
                try { await updates.Check(cancel.Token); throw new Exception("Check not cancelled"); }
                catch (OperationCanceledException) { }
            }
            using (var cancel = new CancellationTokenSource(100)) {
                try { await updates.Download(update, directory, null, cancel.Token); throw new Exception("Download not cancelled"); }
                catch (OperationCanceledException) { }
            }
            Check(!Directory.EnumerateFileSystemEntries(directory).Any(), "Cancelled download left files behind");
            handler.Wait = false;
            handler.Slow = true;
            handler.Status = HttpStatusCode.OK;
            handler.Data = Payload;
            using (var cancel = new CancellationTokenSource(100)) {
                try { await updates.Download(update, directory, null, cancel.Token); throw new Exception("Streaming download not cancelled"); }
                catch (OperationCanceledException) { }
            }
            Check(!Directory.EnumerateFileSystemEntries(directory).Any(), "Cancelled stream left files behind");
        }
        Console.WriteLine("Update detection, version ordering, trusted assets, integrity, HTTP failures, cancellation and installer handoff passed.");
        Console.WriteLine("MSI-only releases, EXE preference, MSI trust checks and Windows Installer handoff passed.");
    }
    private static void TlsHandshake()
    {
        using (var rsa = RSA.Create()) {
            rsa.KeySize = 2048;
            var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using (var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1))) {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try {
                    var serving = Task.Run(() => {
                        using (var peer = listener.AcceptTcpClient())
                        using (var tls = new SslStream(peer.GetStream())) {
                            peer.ReceiveTimeout = peer.SendTimeout = 5000;
                            tls.AuthenticateAsServer(certificate, false, SslProtocols.Tls12, false);
                            tls.WriteByte(42);
                        }
                    });
                    bool clientCompleted = false;
                    try {
                        using (var connection = new TcpClient()) {
                            connection.Connect((IPEndPoint)listener.LocalEndpoint);
                            connection.ReceiveTimeout = connection.SendTimeout = 5000;
                            // Trust only this temporary test certificate; the system trust store is untouched.
                            using (var tls = new SslStream(connection.GetStream(), false,
                                (sender, cert, chain, errors) => cert != null && cert.GetCertHashString() == certificate.GetCertHashString())) {
                                tls.AuthenticateAsClient("localhost", null, SslProtocols.None, false);
                                Check(tls.ReadByte() == 42 && tls.SslProtocol == SslProtocols.Tls12,
                                      "OS-default TLS negotiation failed");
                            }
                        }
                        clientCompleted = true;
                    } finally {
                        try {
                            if (!serving.Wait(7000)) throw new Exception("TLS fixture did not stop");
                        } catch (AggregateException) when (!clientCompleted) { }
                    }
                } finally { listener.Stop(); }
            }
        }
        Console.WriteLine("Real loopback TLS handshake with OS-default protocol selection passed.");
    }
    private static void RenameMigrationTests() {
        string previous = Preferences.PreviousDirectoryPath;
        Directory.CreateDirectory(previous);
        var remembered = new Preferences { Mute = false, Clock = "PTP",
            Last = new Receiver { host = "192.0.2.7", port = 7000, name = "Remembered receiver" } };
        remembered.Passwords["receiver-key"] = "saved DPAPI ciphertext";
        string oldSettings = Path.Combine(previous, "settings.json");
        string original = Preferences.Json.Serialize(remembered);
        File.WriteAllText(oldSettings, original);
        File.WriteAllText(Path.Combine(previous, "mute-lease.json"), "[]");
        var migrated = Preferences.Load();
        Check(!migrated.Mute && migrated.Clock == "PTP" && migrated.Last.host == "192.0.2.7" &&
              migrated.Passwords["receiver-key"] == "saved DPAPI ciphertext", "Rename lost saved preferences");
        Check(File.ReadAllText(oldSettings) == original, "Rename modified the previous profile");
        Check(File.Exists(Path.Combine(Preferences.DirectoryPath, "mute-lease.json")) &&
              !File.Exists(Path.Combine(previous, "mute-lease.json")), "Crash recovery record not transferred once");
        migrated.Clock = "NTP";
        migrated.Save();
        Check(Preferences.Load().Clock == "NTP", "Previous settings overwrote new preferences");
        string instance;
        using (var hash = SHA256.Create())
            instance = @"Local\" + Release.PreviousName + ".Desktop." + BitConverter.ToString(
                hash.ComputeHash(System.Text.Encoding.UTF8.GetBytes(previous.ToUpperInvariant())), 0, 10);
        using (var ready = new ManualResetEvent(false)) {
            bool exited = false;
            var legacy = new Thread(() => {
                using (var guard = new Mutex(true, instance))
                using (var stop = new EventWaitHandle(false, EventResetMode.AutoReset, instance + ".Exit")) {
                    ready.Set();
                    exited = stop.WaitOne(5000);
                    guard.ReleaseMutex();
                }
            });
            legacy.Start();
            Check(ready.WaitOne(3000), "Previous instance simulation did not start");
            typeof(Program).GetMethod("StopPreviousInstance", BindingFlags.NonPublic | BindingFlags.Static)
                           .Invoke(null, null);
            Check(legacy.Join(3000) && exited, "Previous desktop was not stopped before migration");
        }
        Console.WriteLine("Rename preserves saved receivers and encrypted passwords, transfers mute recovery once, and closes the previous instance.");
    }

    private static void UiTests() {
        var app = new Application();
        Window window;
        using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml"))
            window = (Window)XamlReader.Load(xaml);
        var handler = new Handler();
        using (var desktop = new Desktop(window, new Updates(handler))) {
            var method = typeof(Desktop).GetMethod("CheckUpdates", BindingFlags.NonPublic | BindingFlags.Instance);
            var button = (Button)window.FindName("Update");
            var label = (TextBlock)window.FindName("UpdateStatus");
            Check(((Button)window.FindName("Logs")).Visibility == Visibility.Collapsed, "Log button still visible");
            foreach (int test in new[] { 0, 1, 2 }) {
                handler.Json = test == 1 ? Metadata("v"+Release.Version, asset:Release.Version) : Metadata("v"+Future, asset:Future);
                handler.Status = test == 2 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK;
                method.Invoke(desktop, new object[] { true });
                DateTime until = DateTime.UtcNow.AddSeconds(5);
                while (!button.IsEnabled && DateTime.UtcNow < until) {
                    var frame = new DispatcherFrame();
                    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue=false));
                    Dispatcher.PushFrame(frame);
                }
                Check(button.IsEnabled, "UI remained disabled");
                Check(test == 0 ? button.Content.ToString().Contains(Future) :
                      test == 1 ? label.Text.Contains("当前已是最新版本") : label.Text.Contains("检查失败"), "Unexpected update UI: "+label.Text);
                if (test == 2) Check(label.Text.Contains("503") && !label.Text.Contains("检查网络"), "HTTP error misreported as network failure");
            }
            var stateType = typeof(Desktop).GetNestedType("State", BindingFlags.NonPublic);
            var set = typeof(Desktop).GetMethod("Set", BindingFlags.NonPublic | BindingFlags.Instance);
            var receive = typeof(Desktop).GetMethod("ReceiveVolume", BindingFlags.NonPublic | BindingFlags.Instance);
            var slider = (Slider)window.FindName("Volume");
            var volumeLabel = (TextBlock)window.FindName("VolumeValue");
            slider.ApplyTemplate();
            var track = (System.Windows.Controls.Primitives.Track)slider.Template.FindName("PART_Track",slider);
            track.Value = 41;
            Check(slider.Value == 41, "Custom slider track does not update the volume value");
            slider.Value = 0;
            var advanced = (Expander)window.FindName("Advanced");
            advanced.ApplyTemplate();
            var header = (System.Windows.Controls.Primitives.ToggleButton)advanced.Template.FindName("HeaderSite",advanced);
            header.IsChecked = true;
            Check(advanced.IsExpanded && ((ContentPresenter)advanced.Template.FindName("ExpandSite",advanced)).Visibility == Visibility.Visible,
                  "Connection options cannot expand with the new template");
            header.IsChecked = false;
            Check(!advanced.IsExpanded, "Connection options cannot collapse");
            var devices = (ComboBox)window.FindName("Devices");
            var receiver = new Receiver { name="Living room HomePod", host="192.0.2.19", port=7000,
                model="HomePod mini", version="27.2.1" };
            devices.ItemsSource = new[] { receiver };
            devices.SelectedIndex = 0;
            var scroll = (ScrollViewer)window.FindName("MainScroll");
            scroll.Measure(new Size(400,300));
            scroll.Arrange(new Rect(0,0,400,300));
            scroll.UpdateLayout();
            Check(devices.SelectionBoxItem.ToString() == receiver.name &&
                  devices.ToolTip.ToString().Contains(receiver.host), "Device names and hover details are not separated");
            Check(scroll.ComputedVerticalScrollBarVisibility == Visibility.Collapsed && scroll.ScrollableHeight > 0,
                  "Compact layout shows a scrollbar or disables overflow scrolling");
            scroll.ScrollToEnd();
            scroll.UpdateLayout();
            Check(scroll.VerticalOffset > 0, "Hidden scrollbar prevents reaching the bottom of a small window");
            scroll.ScrollToTop();
            var pair = new Receiver { name="Living room", id="stereo:11111111-2222-3333-4444-555555555555",
                stereoId="11111111-2222-3333-4444-555555555555",host=receiver.host,port=receiver.port,
                members=new[] { receiver,new Receiver { name="Second HomePod",host="192.0.2.20",port=7000 } } };
            typeof(Desktop).GetField("discovered",BindingFlags.NonPublic|BindingFlags.Instance).SetValue(desktop,
                new System.Collections.Generic.List<Receiver> { pair });
            typeof(Desktop).GetMethod("RefreshChoices",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(desktop,new object[] { receiver });
            Check(devices.SelectedItem == pair && !((ComboBox)window.FindName("Clock")).IsEnabled &&
                  pair.DisplayName.Contains("立体声组合") && pair.Details.Contains("192.0.2.20"),
                  "Native pair selection, member details or PTP locking failed");
            var sink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName, "--volume-sink") {
                UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true, RedirectStandardOutput=true });
            var engine = typeof(Desktop).GetField("engine", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(desktop);
            typeof(Engine).GetField("child", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(engine,sink);
            Check(window.FindName("VolumeHint") == null, "Volume status row is still visible");
            Check(!slider.IsEnabled && volumeLabel.Text == "—", "Disconnected volume is not unknown");
            set.Invoke(desktop, new object[] { Enum.Parse(stateType, "Playing"), "Playing", "Loopback" });
            Func<int,int?,bool,object[]> reading = (request, percent, confirmed) => new object[] {
                new System.Collections.Generic.Dictionary<string,object> { {"request",request}, {"percent",percent},
                    {"confirmed",confirmed}, {"message",""} } };
            receive.Invoke(desktop, reading(0,40,true));
            Check(slider.IsEnabled && slider.Value == 40 && volumeLabel.Text == "40%", "Receiver volume not shown");
            int requestId = 0;
            foreach (int target in new[] { 70, 80, 90 }) {
                slider.Value = target;
                var sent = sink.StandardOutput.ReadLineAsync();
                Check(sent.Wait(2000), "Moving slider did not immediately send a command");
                var command = new JavaScriptSerializer().Deserialize<System.Collections.Generic.Dictionary<string,object>>(sent.Result);
                Check((string)command["cmd"] == "volume" && Convert.ToInt32(command["percent"]) == target &&
                      Convert.ToInt32(command["request"]) == ++requestId && volumeLabel.Text == target+"%", "Immediate volume command incorrect");
            }
            receive.Invoke(desktop, reading(0,45,true));
            Check(slider.Value == 90, "Poll interrupted user input");
            receive.Invoke(desktop, reading(1,70,true));
            Check(slider.Value == 90, "Old acknowledgement overwrote pending change");
            receive.Invoke(desktop, reading(requestId,60,true));
            Check(slider.Value == 60 && volumeLabel.Text == "60%", "Receiver readback not applied");
            var writeOnly = reading(requestId,50,false);
            ((System.Collections.Generic.Dictionary<string,object>)writeOnly[0])["message"] = "已设置，设备未回报当前音量";
            receive.Invoke(desktop, writeOnly);
            Check(volumeLabel.Text == "50%" && volumeLabel.ToolTip != null, "Write-only details missing from tooltip");
            receive.Invoke(desktop, reading(requestId,null,false));
            Check(volumeLabel.Text == "—", "Unknown volume fabricated");
            set.Invoke(desktop, new object[] { Enum.Parse(stateType, "Idle"), "Idle", "" });
            receive.Invoke(desktop, reading(requestId,80,true));
            Check(!slider.IsEnabled && volumeLabel.Text == "—", "Disconnect left stale volume controls");
        }
        app.Shutdown();
        Console.WriteLine("WPF update indicator, latest-version status and network failure recovery passed.");
        Console.WriteLine("WPF volume display, editing, acknowledgement order and disconnect reset passed.");
        Console.WriteLine("Compact device names, hover details and scrolling with hidden scrollbars passed.");
    }
    [STAThread]
    private static int Main(string[] args) {
        if (args.Length > 0 && args[0] == "--volume-sink") {
            string line;
            while ((line = Console.ReadLine()) != null) {
                Console.WriteLine(line); Console.Out.Flush();
                if (line.Contains("shutdown")) break;
            }
            return 0;
        }
        try {
            RenameMigrationTests();
            ServiceTests(args[0]).GetAwaiter().GetResult();
            try { TlsHandshake(); }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == unchecked((int)0x8009030E)) {
                // Restricted Windows accounts may be unable to acquire Schannel credentials.
                // The original sslProtocolType ArgumentException must still fail this test.
                Console.WriteLine("TLS protocol initialization passed; full handshake unavailable: sandbox Schannel credentials (SEC_E_NO_CREDENTIALS).");
            }
            UiTests(); return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
