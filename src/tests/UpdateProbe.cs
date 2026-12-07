using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using PodRelay;

internal static class UpdateProbe
{
    private static readonly byte[] Payload = Enumerable.Range(0, 180000).Select(i => (byte)(i % 251)).ToArray();
    private static readonly string Future = new Version(new Version(Release.Version).Major,
        new Version(Release.Version).Minor, new Version(Release.Version).Build + 1).ToString();
    private static string Hash(byte[] bytes) {
        using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }
    private static string Metadata(string tag = "v0.0.3", bool draft = false, bool prerelease = false,
                                   string url = null, string digest = null, string asset = "0.0.3") {
        return new JavaScriptSerializer().Serialize(new {
            tag_name=tag, draft=draft, prerelease=prerelease,
            assets=new[] { new { name="PodRelay-Setup-"+asset+"-x64.exe", state="uploaded", size=Payload.Length,
                digest=digest ?? "sha256:" + Hash(Payload),
                browser_download_url=url ?? "https://github.com/BLACKHKER/PodRelay/releases/download/"+tag+
                                          "/PodRelay-Setup-"+asset+"-x64.exe" } }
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
        internal string Json = Metadata("v"+Future, asset:Future);
        internal byte[] Data = Payload;
        internal bool UnknownLength, Wait, Slow;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) {
            if (Wait) await Task.Delay(Timeout.Infinite, cancel);
            bool api = request.RequestUri.Host == "api.github.com";
            Check(request.Headers.UserAgent.ToString().Contains("PodRelay/"), "Missing user agent");
            var response = new HttpResponseMessage(Status) { RequestMessage=request };
            response.Content = api ? (HttpContent)new StringContent(Json) : new StreamContent(Slow ? new SlowStream(Data) : new MemoryStream(Data));
            if (!api && !UnknownLength) response.Content.Headers.ContentLength = Data.Length;
            return response;
        }
    }
    private static async Task ServiceTests(string directory) {
        Check(Updates.Parse(Metadata(), "0.0.2").Version == "0.0.3", "New release not found");
        Check(Updates.Parse(Metadata(), "0.0.3") == null, "Same version offered");
        Check(Updates.Parse(Metadata(), "0.0.4") == null, "Downgrade offered");
        Check(Updates.Parse(Metadata("v0.0.10", asset:"0.0.10"), "0.0.9") != null, "Lexical version comparison");
        Check(Updates.Parse(Metadata(draft:true), "0.0.2") == null, "Draft offered");
        Check(Updates.Parse(Metadata(prerelease:true), "0.0.2") == null, "Prerelease offered");
        Reject(() => Updates.Parse(Metadata("v0.0.3-beta"), "0.0.2"));
        Reject(() => Updates.Parse(Metadata(asset:"0.0.4"), "0.0.2"));
        Reject(() => Updates.Parse(Metadata(url:"https://example.com/setup.exe"), "0.0.2"));
        Reject(() => Updates.Parse(Metadata(url:"http://github.com/BLACKHKER/PodRelay/releases/download/v0.0.3/PodRelay-Setup-0.0.3-x64.exe"), "0.0.2"));
        Reject(() => Updates.Parse(Metadata(digest:""), "0.0.2"));
        Reject(() => Updates.Parse(Metadata().Replace("180000", "300000000"), "0.0.2"));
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
            try { await updates.Check(CancellationToken.None); throw new Exception("Rate limit ignored"); }
            catch (IOException) { }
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
                      test == 1 ? label.Text.Contains("暂无新版本") : label.Text.Contains("检查失败"), "Unexpected update UI: "+label.Text);
            }
            var stateType = typeof(Desktop).GetNestedType("State", BindingFlags.NonPublic);
            var set = typeof(Desktop).GetMethod("Set", BindingFlags.NonPublic | BindingFlags.Instance);
            var receive = typeof(Desktop).GetMethod("ReceiveVolume", BindingFlags.NonPublic | BindingFlags.Instance);
            var slider = (Slider)window.FindName("Volume");
            var volumeLabel = (TextBlock)window.FindName("VolumeValue");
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
        try { ServiceTests(args[0]).GetAwaiter().GetResult(); UiTests(); return 0; }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
