// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using static TuneRelay.Audio.Wire;

[assembly: AssemblyTitle("TuneRelay 音频引擎")]
[assembly: AssemblyProduct("TuneRelay")]
[assembly: InternalsVisibleTo("TuneRelay.Audio.Tests")]

namespace TuneRelay.Audio
{
    internal sealed class Host : IDisposable
    {
        private static readonly object logLock = new object();
        private static string logFile;
        private readonly object output = new object(), discoveryLock = new object();
        private readonly ManualResetEvent stop = new ManualResetEvent(false);
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly string sender;
        private readonly MuteLease lease;
        private Thread playback, scan;
        private SessionOptions options;
        private double lastScan = Double.NegativeInfinity;
        private List<Dictionary<string, object>> devices = new List<Dictionary<string, object>>();
        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint milliseconds);
        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint milliseconds);

        private Host(string directory)
        {
            logFile = Path.Combine(directory, "audio.log");
            lease = new MuteLease(directory);
            lease.Restore();
            string path = Path.Combine(directory, "sender-id");
            if (File.Exists(path))
            {
                string id = Id(File.ReadAllText(path).Trim());
                if (id.Length == 12)
                    sender = String.Join(":", Enumerable.Range(0, 6).Select(i => id.Substring(i * 2, 2)));
            }
            if (sender == null)
            {
                var b = Bytes(6);
                b[0] = (byte)((b[0] & 0x3c) | 2);
                sender = BitConverter.ToString(b).Replace('-', ':');
                File.WriteAllText(path, sender, Ascii);
            }
        }
        internal static void Log(string message)
        {
            lock (logLock)
            {
                if (logFile == null)
                    return;
                try
                {
                    var file = new FileInfo(logFile);
                    if (file.Exists && file.Length > 512000)
                    {
                        File.Delete(logFile + ".2");
                        if (File.Exists(logFile + ".1"))
                            File.Move(logFile + ".1", logFile + ".2");
                        File.Move(logFile, logFile + ".1");
                    }
                    File.AppendAllText(
                        logFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + message + Environment.NewLine,
                        Utf8);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
        private void Emit(string kind, Dictionary<string, object> fields)
        {
            fields["event"] = kind;
            lock (output)
            {
                string line = json.Serialize(fields);
                if (kind != "devices")
                    Log(line);
                try
                {
                    Console.WriteLine(line);
                    Console.Out.Flush();
                }
                catch (IOException)
                {
                    stop.Set();
                }
            }
        }
        private List<Dictionary<string, object>> Devices(bool force)
        {
            lock (discoveryLock)
            {
                if (force || Seconds - lastScan > 3)
                {
                    devices = Discovery.Find();
                    lastScan = Seconds;
                }
                return devices;
            }
        }
        private void Scan()
        {
            try
            {
                Emit("devices", Map("devices", Devices(true)));
            }
            catch (Exception error)
            {
                Emit("devices", Map("devices", new object[0], "message", error.Message));
            }
        }
        private void Play(Dictionary<string, object> command, SessionOptions settings)
        {
            int serial = Convert.ToInt32(command["serial"]);
            string message = "";
            bool retry = true;
            Action<string, Dictionary<string, object>> send = (kind, fields) =>
            {
                fields["serial"] = serial;
                Emit(kind, fields);
            };
            try
            {
                var target = (Dictionary<string, object>)command["target"];
                if ((Convert.ToBoolean(command.Get("rediscover")) || target.Str("stereoId") != "") && target.Str("id").Length > 0)
                {
                    send("phase", Map("message", "正在查找上次使用的 HomePod"));
                    try
                    {
                        var found = Devices(target.Str("stereoId") != "").FirstOrDefault(d => d.Str("id") == target.Str("id") ||
                            (d.Get("members") as Dictionary<string, object>[])?.Any(m => m.Str("id") == target.Str("id")) == true);
                        if (found == null && target.Str("stereoId") != "")
                            throw new IOException("未找到原立体声组合，请确认两台音箱在线且仍在家庭 App 中配对。");
                        target = found ?? target;
                    }
                    catch (Exception error)
                    {
                        Log("发现设备：" + error.Message);
                        if (target.Str("stereoId") != "") throw;
                    }
                }
                if (!IPAddress.TryParse(target.Str("host"), out var ip) ||
                    ip.AddressFamily != AddressFamily.InterNetwork)
                    throw new ArgumentException("请输入有效的局域网 IPv4 地址。");
                string[] modes = target.Str("stereoId") != "" ? new[] { "PTP" } : settings.Clock == "NTP" || settings.Clock == "PTP" ? new[] { settings.Clock }
                                                                                    : new[] { "NTP", "PTP" };
                for (int i = 0; i < modes.Length; i++)
                {
                    var session = new Session(target, sender, settings, stop, lease, send);
                    try
                    {
                        session.Run(modes[i]);
                        break;
                    }
                    catch (Exception error)
                        when (i + 1 < modes.Length && session.NegotiatingClock && !stop.WaitOne(0) &&
                              !(error is AccessError) && !(error is OperationCanceledException))
                    {
                        Log("NTP 协商：" + error.Message);
                        send("phase", Map("message", "正在尝试 PTP 时钟"));
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (AccessError e)
            {
                message = e.Message;
                retry = false;
            }
            catch (Exception e)
            {
                Log(e.ToString());
                var socket = e as SocketException ?? e.InnerException as SocketException;
                if (socket?.SocketErrorCode == SocketError.AccessDenied)
                {
                    message = "Windows 阻止了网络连接 (10013)，请检查 TuneRelay.Audio.exe 的专用网络权限。";
                    retry = false;
                }
                else
                    message = e.Message;
            }
            finally
            {
                settings.Password = "";
                send("ended", Map("message", stop.WaitOne(0) ? "" : message, "retry", retry));
            }
        }
        private void Serve()
        {
            Emit("ready", Map());
            string line;
            var input = new JavaScriptSerializer();
            while ((line = Console.ReadLine()) != null)
            {
                try
                {
                    var command = input.Deserialize<Dictionary<string, object>>(line);
                    switch (command.Str("cmd"))
                    {
                    case "shutdown":
                        return;
                    case "scan":
                        if (scan == null || !scan.IsAlive)
                        {
                            scan = new Thread(Scan) { IsBackground = true, Name = "Discovery" };
                            scan.Start();
                        }
                        break;
                    case "start":
                        if (playback != null && !playback.Join(100))
                        {
                            Emit("ended",
                                 Map("serial", command["serial"], "retry", true, "message", "上一会话正在关闭"));
                            break;
                        }
                        stop.Reset();
                        options = new SessionOptions { Mute = Convert.ToBoolean(command.Get("mute")),
                                                       Serial = Convert.ToInt32(command["serial"]),
                                                       Clock = command.Str("clock", "auto"),
                                                       Password = command.Str("password") };
                        var sessionOptions = options;
                        playback = new Thread(() => Play(command, sessionOptions)) { IsBackground = true,
                                                                                     Name = "AirPlay audio" };
                        playback.SetApartmentState(ApartmentState.MTA);
                        playback.Start();
                        break;
                    case "stop":
                        stop.Set();
                        break;
                    case "mute":
                        if (options != null)
                            options.Mute = Convert.ToBoolean(command.Get("enabled"));
                        break;
                    case "volume":
                        if (options != null && playback != null && playback.IsAlive && !stop.WaitOne(0) &&
                            Convert.ToInt32(command["serial"]) == options.Serial)
                            options.QueueVolume(Convert.ToInt32(command["percent"]), Convert.ToInt32(command["request"]));
                        break;
                    }
                }
                catch (Exception e)
                {
                    Emit("notice", Map("message", e.Message));
                }
            }
        }
        public void Dispose()
        {
            stop.Set();
            playback?.Join();
            lease.Restore();
            // Discovery may still be publishing its last IPC event when the desktop exits.
            scan?.Join();
            stop.Dispose();
        }
        private static void LockProfile(FileStream file)
        {
            double limit = Seconds + 10;
            while (true)
            {
                try
                {
                    file.Lock(0, 1);
                    return;
                }
                catch (IOException) when (Seconds < limit)
                {
                    Thread.Sleep(100);
                }
            }
        }
        [MTAThread]
        private static int Main(string[] args)
        {
            try
            {
                Console.InputEncoding = Utf8;
                Console.OutputEncoding = Utf8;
                string dir =
                    args.Length == 2 && args[0] == "--state-dir"
                        ? Path.GetFullPath(args[1])
                        : Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ??
                                           Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                       "TuneRelay");
                Directory.CreateDirectory(dir);
                using (var guard = new FileStream(Path.Combine(dir, "audio.lock"), FileMode.OpenOrCreate,
                                                  FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    LockProfile(guard);
                    using (var host = new Host(dir))
                    {
                        uint result = timeBeginPeriod(1);
                        try
                        {
                            host.Serve();
                        }
                        finally
                        {
                            if (result == 0)
                                timeEndPeriod(1);
                        }
                    }
                }
                return 0;
            }
            catch (Exception e)
            {
                Log(e.ToString());
                Console.Error.WriteLine(e.Message);
                return 1;
            }
        }
    }
}
