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

namespace TuneRelay.Audio
{
    internal sealed class Timing : IDisposable
    {
        private const long Billion = 1000000000;
        private readonly long epoch = (DateTime.UtcNow.Ticks - 621355968000000000L) * 100;
        private readonly long origin = Stopwatch.GetTimestamp();
        private readonly IPAddress[] peers;
        private readonly Dictionary<IPAddress, long> exchanges = new Dictionary<IPAddress, long>();
        private readonly bool group;
        private readonly ulong own;
        private readonly List<Socket> sockets = new List<Socket>();
        private readonly Thread worker;
        private readonly object timeline = new object();
        private ulong master, grandmaster, source;
        private long offset, lastExchange;
        private double lastMasterRequest;
        private readonly Queue<long> samples = new Queue<long>();
        private readonly Dictionary<Tuple<ulong, ushort, ushort>, long> syncs =
            new Dictionary<Tuple<ulong, ushort, ushort>, long>();
        private readonly Dictionary<Tuple<ulong, ushort, ushort>, long> follows =
            new Dictionary<Tuple<ulong, ushort, ushort>, long>();
        private volatile bool stopping;
        internal volatile Exception Problem;
        internal readonly ManualResetEvent Ready = new ManualResetEvent(false);
        internal readonly string Mode;
        internal int Port => ((IPEndPoint)sockets[0].LocalEndPoint).Port;
        internal bool Expired =>
            IsExpired();
        private bool IsExpired()
        {
            if (!group) return (Stopwatch.GetTimestamp() - Interlocked.Read(ref lastExchange)) / (double)Stopwatch.Frequency > 12;
            lock (exchanges) return peers.Any(p => !exchanges.ContainsKey(p) ||
                (Stopwatch.GetTimestamp()-exchanges[p])/(double)Stopwatch.Frequency > 12);
        }

        internal Timing(string mode, IPAddress local, IPAddress peer, ulong clock)
            : this(mode,local,new[] { peer },clock,false) { }
        internal Timing(string mode, IPAddress local, IPAddress[] peers, ulong clock, bool group)
        {
            Mode = mode;
            this.peers = peers.Distinct().ToArray();
            this.group = group;
            own = master = clock;
            try
            {
                if (mode == "PTP")
                {
                    sockets.Add(Wire.Udp(local, 319));
                    sockets.Add(Wire.Udp(local, 320));
                }
                else
                    sockets.Add(Wire.Udp(local));
            }
            catch (SocketException error)
            {
                Dispose();
                throw new IOException(mode == "PTP" ? "无法打开 PTP 时钟端口 UDP 319/320。" : "无法打开 NTP 时钟端口。",
                                      error);
            }
            worker = new Thread(Run) { IsBackground = true, Name = "AirPlay clock" };
            worker.Start();
        }
        private long Now()
        {
            long ticks = Stopwatch.GetTimestamp() - origin, freq = Stopwatch.Frequency;
            return epoch + ticks / freq * Billion + (ticks % freq) * Billion / freq;
        }
        private static ulong Ntp(long ns)
        {
            return ((ulong)(ns / Billion + 2208988800L) << 32) | (((ulong)(ns % Billion) << 32) / (ulong)Billion);
        }
        private static void Stamp(byte[] packet, int at, long ns)
        {
            Wire.Put(packet, at, 6, (ulong)(ns / Billion));
            Wire.Put(packet, at + 6, 4, (ulong)(ns % Billion));
        }
        private static long ReadStamp(byte[] packet)
        {
            return (long)Wire.Read(packet, 34, 6) * Billion + (long)Wire.Read(packet, 40, 4);
        }
        private void Mark(IPAddress from = null)
        {
            Interlocked.Exchange(ref lastExchange, Stopwatch.GetTimestamp());
            if (group) {
                lock (exchanges) {
                    exchanges[from] = Stopwatch.GetTimestamp();
                    if (!peers.All(p => exchanges.ContainsKey(p))) return;
                }
            }
            Ready.Set();
        }
        internal byte[] Announcement(uint rtp, uint latency, bool first)
        {
            bool ntp = Mode == "NTP";
            var p = new byte[ntp ? 20 : 28];
            p[0] = (byte)(first ? 0x90 : 0x80);
            p[1] = (byte)(ntp ? 0xd4 : 0xd7);
            Wire.Put(p, 2, 2, (uint)(ntp ? 7 : 6));
            Wire.Put(p, 4, 4, ntp ? unchecked(rtp - latency) : rtp);
            lock (timeline)
            {
                Wire.Put(p, 8, 8, ntp ? Ntp(Now()) : (ulong)(Now() + offset));
                Wire.Put(p, 16, 4, ntp ? rtp : unchecked(rtp - latency));
                if (!ntp)
                    Wire.Put(p, 20, 8, master);
            }
            return p;
        }
        private byte[] Header(int kind, int length, ushort seq, ushort flags = 0x0408, sbyte interval = -3)
        {
            var p = new byte[length];
            p[0] = (byte)(0x10 | kind);
            p[1] = 2;
            Wire.Put(p, 2, 2, (uint)length);
            Wire.Put(p, 6, 2, flags);
            Wire.Put(p, 20, 8, own);
            Wire.Put(p, 28, 2, 0x8005);
            Wire.Put(p, 30, 2, seq);
            p[33] = unchecked((byte)interval);
            return p;
        }
        private void Send(int socket, byte[] p, IPAddress destination = null)
        {
            foreach (var address in destination == null ? peers : new[] { destination })
                sockets[socket].SendTo(p, new IPEndPoint(address,319+socket));
        }
        private static readonly byte[] FollowInfo = { 0, 3, 0, 28, 0, 128, 194, 0, 0, 1 };
        private static readonly byte[] AppleInfo = { 0, 3, 0, 16, 0, 13, 147, 0, 0, 4 };
        private void Beacon(ushort seq)
        {
            if (master != own)
            {
                if (seq % 8 == 0)
                {
                    var delay = Header(1, 44, seq, interval: 0);
                    Stamp(delay, 34, Now());
                    Send(0, delay);
                }
                return;
            }
            if (seq % 8 == 0)
            {
                var a = Header(11, 76, seq, interval: 0);
                Stamp(a, 34, Now());
                a[47] = 250;
                a[48] = 248;
                a[49] = 254;
                a[50] = a[51] = 255;
                a[52] = 128;
                Wire.Put(a, 53, 8, own);
                a[63] = 0xa0;
                Wire.Put(a, 64, 2, 8);
                Wire.Put(a, 66, 2, 8);
                Wire.Put(a, 68, 8, own);
                Send(1, a);
            }
            long now = Now();
            var sync = Header(0, 44, seq, 0x0608);
            Stamp(sync, 34, now);
            Send(0, sync);
            var follow = Header(8, 96, seq);
            Stamp(follow, 34, now);
            Buffer.BlockCopy(FollowInfo, 0, follow, 44, 10);
            Buffer.BlockCopy(AppleInfo, 0, follow, 76, 10);
            Wire.Put(follow, 86, 8, own);
            Send(1, follow);
        }
        private void Ptp(byte[] p, int length, long arrived, IPAddress from)
        {
            if (length < 34 || (p[1] & 15) != 2)
                return;
            int kind = p[0] & 15;
            ulong sender = Wire.Read(p, 20, 8);
            ushort seq = Wire.U16(p, 30);
            if (sender == own)
                return;
            if (kind == 11 && length >= 64)
            {
                ulong gm = Wire.Read(p, 53, 8);
                if (gm != 0 && gm != own && gm != grandmaster)
                {
                    grandmaster = gm;
                    samples.Clear();
                }
                return;
            }
            if (length < 44)
                return;
            if (kind == 1 || kind == 2)
            {
                lastMasterRequest = Wire.Seconds;
                var response = Header(kind == 1 ? 9 : 3, 54, seq, (ushort)(kind == 1 ? 0x0408 : 0x0608));
                Stamp(response, 34, arrived);
                Buffer.BlockCopy(p, 20, response, 44, 10);
                Send(kind == 1 ? 1 : 0, response, from);
                if (kind == 2)
                {
                    var follow = Header(10, 54, seq);
                    Stamp(follow, 34, Now());
                    Buffer.BlockCopy(p, 20, follow, 44, 10);
                    Send(1, follow, from);
                }
                Mark(from);
                return;
            }
            // Native pairs share our one sender clock, never two independently followed clocks.
            if (group) return;
            if (kind != 0 && kind != 8)
                return;
            var key = Tuple.Create(sender, Wire.U16(p, 28), seq);
            long correction = unchecked((long)Wire.Read(p, 8, 8)) >> 16;
            if (kind == 0)
            {
                syncs[key] = arrived - correction;
                if ((p[6] & 2) == 0)
                    follows[key] = ReadStamp(p);
            }
            else
                follows[key] = ReadStamp(p) + correction;
            if (syncs.TryGetValue(key, out long received) && follows.TryGetValue(key, out long remote))
            {
                syncs.Remove(key);
                follows.Remove(key);
                if (source != sender)
                {
                    source = sender;
                    samples.Clear();
                }
                if (samples.Count == 24)
                    samples.Dequeue();
                samples.Enqueue(remote - received);
                if (samples.Count >= 2 && (grandmaster != 0 || Wire.Seconds - lastMasterRequest > 2))
                {
                    lock (timeline)
                    {
                        master = grandmaster != 0 ? grandmaster : sender;
                        offset = samples.Max();
                    }
                    Mark();
                }
            }
            if (syncs.Count > 32)
                syncs.Remove(syncs.Keys.First());
            if (follows.Count > 32)
                follows.Remove(follows.Keys.First());
        }
        private void Run()
        {
            var ready = new List<Socket>(2);
            var data = new byte[2048];
            double next = 0;
            ushort sequence = 0;
            try
            {
                while (!stopping)
                {
                    if (Mode == "PTP" && Wire.Seconds >= next)
                    {
                        Beacon(sequence++);
                        next = Wire.Seconds + 0.125;
                    }
                    ready.Clear();
                    ready.AddRange(sockets);
                    Socket.Select(ready, null, null, 40000);
                    foreach (var socket in ready)
                    {
                        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                        int count = socket.ReceiveFrom(data, ref from);
                        IPAddress address = ((IPEndPoint)from).Address;
                        if (!peers.Contains(address))
                            continue;
                        long arrived = Now();
                        if (Mode == "PTP")
                            Ptp(data, count, arrived, address);
                        else if (count >= 32 && (data[1] & 127) == 82)
                        {
                            var reply = new byte[32];
                            reply[0] = 128;
                            reply[1] = 0xd3;
                            reply[3] = 7;
                            Buffer.BlockCopy(data, 24, reply, 8, 8);
                            Wire.Put(reply, 16, 8, Ntp(arrived));
                            Wire.Put(reply, 24, 8, Ntp(Now()));
                            socket.SendTo(reply, from);
                            Mark();
                        }
                    }
                }
            }
            catch (Exception error)
            {
                if (!stopping)
                    Problem = error;
            }
        }
        public void Dispose()
        {
            stopping = true;
            worker?.Join();
            foreach (var socket in sockets)
                socket.Dispose();
            Ready.Dispose();
        }
    }
}
