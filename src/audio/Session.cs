// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using static TuneRelay.Audio.Wire;

namespace TuneRelay.Audio
{
    internal sealed class SessionOptions
    {
        internal volatile bool Mute;
        internal string Password, Clock;
        internal int Serial;
        private readonly object volumeLock = new object();
        private int volume = -1, volumeRequest;
        internal void QueueVolume(int percent, int request)
        {
            if (percent < 0 || percent > 100 || request < 1) throw new ArgumentOutOfRangeException(nameof(percent));
            lock (volumeLock) { volume = percent; volumeRequest = request; }
        }
        internal bool TakeVolume(out int percent, out int request)
        {
            lock (volumeLock) {
                percent = volume; request = volumeRequest; volume = -1;
                return percent >= 0;
            }
        }
    }

    internal sealed class Events : IDisposable
    {
        private readonly Channel channel;
        private readonly Thread worker;
        private volatile bool stopping;
        internal Events(IPAddress peer, int port, byte[] secret, Action<Exception> fail)
        {
            Socket socket = null;
            for (int attempt = 0; socket == null; attempt++)
            {
                try
                {
                    socket = Tcp(peer, port);
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused && attempt < 2)
                {
                    Thread.Sleep(200);
                }
            }
            channel = new Channel(socket, () => stopping);
            try
            {
                channel.Keys(secret, true);
                socket.SendTimeout = 1500;
            }
            catch
            {
                channel.Dispose();
                throw;
            }
            worker =
                new Thread(() =>
                           {
                               try
                               {
                                   while (!stopping)
                                   {
                                       Reply r = channel.Read();
                                       int seq = 0;
                                       if (r.Fields.TryGetValue("CSeq", out var s) && !Int32.TryParse(s, out seq))
                                           throw new InvalidDataException("事件序号无效");
                                       channel.Write(Ascii.GetBytes("RTSP/1.0 200 OK\r\nServer: " + Channel.UserAgent +
                                                                    "\r\nCSeq: " + seq + "\r\n\r\n"));
                                       if (r.Line.StartsWith("TEARDOWN ", StringComparison.Ordinal))
                                           throw new IOException("HomePod 已结束播放会话");
                                   }
                               }
                               catch (Exception error)
                               {
                                   if (!stopping)
                                       fail(error);
                               }
                           }) { IsBackground = true, Name = "AirPlay events" };
            worker.Start();
        }
        public void Dispose()
        {
            stopping = true;
            worker.Join();
            channel.Dispose();
        }
    }

    internal sealed class Session
    {
        private readonly Dictionary<string, object> target;
        private readonly string sender;
        private readonly SessionOptions options;
        private readonly WaitHandle stop;
        private readonly MuteLease lease;
        private readonly Action<string, Dictionary<string, object>> report;
        private readonly Func<IAudioSource> open;
        private Exception failure;
        private string muteWarning;
        internal bool NegotiatingClock { get; private set; }
        internal Session(Dictionary<string, object> target, string sender, SessionOptions options, WaitHandle stop,
                         MuteLease lease, Action<string, Dictionary<string, object>> report,
                         Func<IAudioSource> source = null)
        {
            this.target = target;
            this.sender = sender;
            this.options = options;
            this.stop = stop;
            this.lease = lease;
            this.report = report;
            open = source ?? (() => new Capture());
        }
        private void Fail(Exception error) => Interlocked.CompareExchange(ref failure, error, null);
        private void Check()
        {
            if (stop.WaitOne(0))
                throw new OperationCanceledException();
            var error = Volatile.Read(ref failure);
            if (error != null)
                throw error;
        }
        private void Phase(string message)
        {
            Check();
            report("phase", Map("message", message));
        }
        internal static int Port(Dictionary<string, object> d, string key)
        {
            int n = Convert.ToInt32(d.Get(key));
            if (n < 1 || n > 65535)
                throw new InvalidDataException("设备未返回有效的 " + key);
            return n;
        }
        internal static Dictionary<string, object> Info(Control control, params int[] allow)
        {
            var reply = control.Request("GET", "/info", null, null, null, allow);
            return BinaryPlist.IsBinary(reply.Body) ? (Dictionary<string, object>)BinaryPlist.Decode(reply.Body)
                                                    : Map();
        }
        private void Feedback(Control control, string uri, WaitHandle end)
        {
            try
            {
                var volume = new SpeakerVolume(control, uri);
                double nextFeedback = Seconds + 2, nextVolume = 0;
                int acknowledged = 0;
                while (!end.WaitOne(100)) {
                    if (Seconds >= nextFeedback) {
                        control.Request("POST", "/feedback");
                        nextFeedback = Seconds + 2;
                    }
                    if (end.WaitOne(0)) break;
                    int percent, request;
                    if (options.TakeVolume(out percent, out request)) {
                        bool accepted = volume.Set(percent);
                        acknowledged = request;
                        if (end.WaitOne(0)) break;
                        int? actual = volume.Read();
                        report("volume", Map("percent", actual ?? (accepted ? (object)percent : null),
                            "confirmed", actual.HasValue, "request", acknowledged,
                            "message", accepted ? (actual.HasValue ? "" : "已设置，设备未回报当前音量") : "音量调整被设备拒绝"));
                        nextVolume = Seconds + 2;
                    } else if (Seconds >= nextVolume) {
                        int? actual = volume.Read();
                        report("volume", Map("percent", actual, "confirmed", actual.HasValue,
                            "request", acknowledged,
                            "message", actual.HasValue ? "" : "无法读取当前音量，可尝试调节"));
                        nextVolume = Seconds + 2;
                    }
                }
            }
            catch (Exception error)
            {
                if (!end.WaitOne(0))
                    Fail(error);
            }
        }
        private void FollowMute()
        {
            try
            {
                lease.Follow(options.Mute);
                muteWarning = null;
            }
            catch (IOException error)
            {
                if (error.Message != muteWarning)
                    report("notice", Map("message", error.Message));
                muteWarning = error.Message;
            }
        }
        internal void Run(string mode)
        {
            if (target.Str("stereoId") != "") {
                new StereoSession(target, sender, options, stop, lease, report, open).Run();
                return;
            }
            Phase("正在连接 HomePod");
            IPAddress peer = IPAddress.Parse(target.Str("host"));
            int port = Port(target, "port");
            string uuid = Guid.NewGuid().ToString().ToUpperInvariant();
            uint session = (BitConverter.ToUInt32(Bytes(4), 0) % 0x7fffffff) + 1;
            string uri = "rtsp://" + peer + "/" + session.ToString(CultureInfo.InvariantCulture);
            using (var control = new Control(Tcp(peer, port), sender, uuid))
            using (var end = new ManualResetEvent(false))
            {
                Thread feedback = null;
                bool established = false;
                Timing timing = null;
                Events events = null;
                try
                {
                    IPAddress local = ((IPEndPoint)control.Socket.LocalEndPoint).Address;
                    var info = Info(control, 401, 403, 470);
                    Phase("正在进行 AirPlay 2 配对");
                    byte[] secret = Pairing.Run(control, options.Password, Check);
                    Check();
                    if (info.Get("deviceID") == null)
                        info = Info(control, 404, 405);
                    string id = Id(info.Get("deviceID") ?? info.Get("macAddress")), expected = Id(target.Get("id"));
                    if (expected != "" && id == "" &&
                        Discovery.Find().Any(d => d.Str("id") == expected && d.Str("host") == peer.ToString() &&
                                                  Port(d, "port") == port))
                        id = expected;
                    if (expected != "" && expected != id)
                        throw new AccessError("此地址的设备身份与所选 HomePod 不符，请刷新设备列表。");
                    Phase("正在协商音频和 " + mode + " 时钟");
                    NegotiatingClock = true;
                    ulong clockId = Convert.ToUInt64(sender.Replace(":", "") + "0001", 16);
                    timing = new Timing(mode, local, peer, clockId);
                    using (var audio = Udp(local))
                    using (var rtcp = Udp(local))
                    {
                        var peerInfo =
                            Map("ID", uuid, "DeviceType", 0, "ClockID", clockId, "SupportsClockPortMatchingOverride",
                                false, "Addresses", new[] { local.ToString() });
                        var setup = Map("deviceID", sender, "macAddress", sender, "name", "TuneRelay", "model",
                                        "WindowsPC", "sourceVersion", Channel.UserAgent.Split('/')[1], "sessionUUID",
                                        uuid, "timingProtocol", mode, "isMultiSelectAirPlay", true,
                                        "groupContainsGroupLeader", false, "senderSupportsRelay", false);
                        if (mode == "PTP")
                        {
                            setup["timingPeerInfo"] = peerInfo;
                            setup["timingPeerList"] = new[] { peerInfo };
                        }
                        else
                            setup["timingPort"] = timing.Port;
                        var response = control.Plist("SETUP", uri, setup);
                        established = true;
                        events = new Events(peer, Port(response, "eventPort"), secret, Fail);
                        ushort seq = BitConverter.ToUInt16(Bytes(2), 0);
                        uint ts = BitConverter.ToUInt32(Bytes(4), 0);
                        var headers = new Dictionary<string, string> { { "Range", "npt=0-" },
                                                                       { "RTP-Info", $"seq={seq};rtptime={ts}" } };
                        if (mode == "PTP")
                        {
                            control.Request("RECORD", uri, null, null, headers);
                            var entries = new List<object> { peerInfo };
                            if (response.Get("timingPeerInfo") is Dictionary<string, object> remote &&
                                remote.ContainsKey("ID"))
                                entries.Add(remote);
                            control.Plist("SETPEERS", uri, new[] { peer.ToString(), local.ToString() }, 400, 404,
                                          405, 451, 501);
                            control.Plist("SETPEERSX", "/peer-list-changed-x", entries, 400, 404, 405, 451, 501);
                        }
                        var key = Slice(secret, 0, 32);
                        var stream =
                            Map("type", 96, "ct", 2, "sr", Alac.Rate, "spf", Alac.Frames, "audioFormat", 0x40000,
                                "audioMode", "default", "isMedia", true, "shk", key, "latencyMin", 11025,
                                "latencyMax", 88200, "supportsDynamicStreamID", false, "streamConnectionID",
                                session, "controlPort", ((IPEndPoint)rtcp.LocalEndPoint).Port);
                        Check();
                        var negotiated = control.Plist("SETUP", uri, Map("streams", new[] { stream }));
                        var media = (Dictionary<string, object>)((object[])negotiated["streams"])[0];
                        audio.Connect(new IPEndPoint(peer, Port(media, "dataPort")));
                        var controlPeer = new IPEndPoint(peer, Port(media, "controlPort"));
                        uint latency = (uint)Math.Max(
                            Alac.Frames,
                            Math.Min(4 * Alac.Rate, Convert.ToInt32(media.Get("latencyMin") ?? 11025)));
                        if (mode == "NTP")
                        {
                            control.Request("RECORD", uri, null, null, headers);
                            control.Request("FLUSH", uri, null, null, headers, 400, 405, 455, 501);
                        }
                        else
                        {
                            double deadline = Seconds + 5;
                            while (!timing.Ready.WaitOne(50))
                            {
                                Check();
                                if (timing.Problem != null)
                                    throw timing.Problem;
                                if (Seconds >= deadline)
                                    throw new IOException("未收到 HomePod 的 PTP 时钟应答，请检查专用网络权限。");
                            }
                        }
                        NegotiatingClock = false;
                        Phase("正在打开 Windows 系统音频");
                        using (var capture = open())
                        using (var cipher = new Aead(key))
                        {
                            control.Socket.ReceiveTimeout = 4000;
                            feedback = new Thread(() => Feedback(control, uri, end)) { IsBackground = true, Name = "AirPlay control" };
                            feedback.Start();
                            new Media().Play(
                                capture, timing, cipher, audio, rtcp, controlPeer, session, seq, ts, latency, stop,
                                Check, FollowMute,
                                () => report("playing", Map("id", id, "name", info.Str("name", target.Str("name")),
                                                            "mode", mode, "host", peer.ToString())));
                        }
                    }
                }
                finally
                {
                    try
                    {
                        end.Set();
                        try
                        {
                            lease.Restore();
                        }
                        catch (IOException e)
                        {
                            report("notice", Map("message", "恢复本机音量时遇到问题。" + e.Message));
                        }
                        if (feedback != null && !feedback.Join(4500))
                        {
                            control.Socket.Dispose();
                            feedback.Join();
                            established = false;
                        }
                        if (established)
                        {
                            try
                            {
                                control.Socket.ReceiveTimeout = 800;
                                control.Socket.SendTimeout = 800;
                                control.Request("TEARDOWN", uri);
                            }
                            catch (Exception e)
                            {
                                Host.Log("TEARDOWN: " + e.Message);
                            }
                        }
                    }
                    finally
                    {
                        try
                        {
                            events?.Dispose();
                        }
                        finally
                        {
                            timing?.Dispose();
                        }
                    }
                }
            }
        }
    }
}
