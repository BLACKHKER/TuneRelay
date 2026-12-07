// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace TuneRelay.Audio
{
    internal static class Discovery
    {
        private const char Separator = '\0';
        private const string Service = "_airplay\0_tcp\0local";
        private static readonly IPEndPoint Group = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);
        internal static Dictionary<string, string> Txt(byte[] data, int start, int end)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (start < end)
            {
                int n = data[start++];
                if (n > end - start)
                    break;
                string item = Wire.Utf8.GetString(data, start, n);
                int equals = item.IndexOf('=');
                if (equals > 0)
                    result[item.Substring(0, equals)] = item.Substring(equals + 1);
                start += n;
            }
            return result;
        }
        internal static Dictionary<string, object> Device(string title, string host, int port,
                                                          Dictionary<string, string> txt)
        {
            txt.TryGetValue("deviceid", out string id);
            txt.TryGetValue("name", out string name);
            txt.TryGetValue("model", out string model);
            txt.TryGetValue("osvers", out string version);
            txt.TryGetValue("tsid", out string pair);
            txt.TryGetValue("gpn", out string groupName);
            txt.TryGetValue("psgtp", out string theater);
            return Wire.Map("name", String.IsNullOrEmpty(name) ? title : name, "host", host, "port", port, "id",
                            Wire.Id(id), "model", model ?? "AirPlay 2", "version", version ?? "",
                            "stereoId", theater == "1" || !(model ?? "").StartsWith("AudioAccessory", StringComparison.Ordinal)
                                ? "" : StereoGroups.PairId(pair), "groupName", String.IsNullOrWhiteSpace(groupName) ? name ?? title : groupName);
        }

        private static string Name(byte[] packet, int end, ref int cursor)
        {
            int pos = cursor, resume = -1, bytes = 0;
            var labels = new List<string>();
            for (int hops = 0; hops < 128 && pos < end; hops++)
            {
                int n = packet[pos++];
                if (n == 0)
                {
                    cursor = resume < 0 ? pos : resume;
                    return String.Join(Separator.ToString(), labels);
                }
                if ((n & 0xc0) == 0xc0)
                {
                    if (pos >= end)
                        break;
                    if (resume < 0)
                        resume = pos + 1;
                    pos = ((n & 63) << 8) | packet[pos];
                    continue;
                }
                if (n > 63 || n > end - pos || (bytes += 1 + n) > 255)
                    break;
                labels.Add(Wire.Utf8.GetString(packet, pos, n));
                pos += n;
            }
            throw new InvalidDataException("无效的 mDNS 名称");
        }
        private static byte[] Question(string name, int kind, bool unicast)
        {
            using (var stream = new MemoryStream())
            {
                var header = new byte[12];
                if (unicast)
                    Buffer.BlockCopy(Wire.Bytes(2), 0, header, 0, 2);
                header[5] = 1;
                stream.Write(header, 0, 12);
                foreach (string label in name.Split(Separator))
                {
                    byte[] b = Wire.Utf8.GetBytes(label);
                    if (b.Length > 63)
                        throw new InvalidDataException("mDNS 标签过长");
                    stream.WriteByte((byte)b.Length);
                    stream.Write(b, 0, b.Length);
                }
                stream.WriteByte(0);
                stream.WriteByte(0);
                stream.WriteByte((byte)kind);
                stream.WriteByte((byte)(unicast ? 128 : 0));
                stream.WriteByte(1);
                return stream.ToArray();
            }
        }
        internal sealed class Records
        {
            private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;
            private readonly Dictionary<string, string> titles = new Dictionary<string, string>(Comparer);
            private readonly Dictionary<string, Tuple<string, int>> services =
                new Dictionary<string, Tuple<string, int>>(Comparer);
            private readonly Dictionary<string, Dictionary<string, string>> fields =
                new Dictionary<string, Dictionary<string, string>>(Comparer);
            private readonly Dictionary<string, string> addresses = new Dictionary<string, string>(Comparer);
            private static bool AirPlay(string s) => s.EndsWith(Separator + Service,
                                                                StringComparison.OrdinalIgnoreCase);
            internal void Parse(byte[] b, int end)
            {
                if (end < 12 || (b[2] & 128) == 0)
                    return;
                int pos = 12, questions = Wire.U16(b, 4), records = Wire.U16(b, 6) + Wire.U16(b, 8) + Wire.U16(b, 10);
                for (int i = 0; i < questions; i++)
                {
                    Name(b, end, ref pos);
                    pos += 4;
                }
                for (int i = 0; i < records; i++)
                {
                    string name = Name(b, end, ref pos);
                    if (pos > end - 10)
                        throw new InvalidDataException();
                    int type = Wire.U16(b, pos), cls = Wire.U16(b, pos + 2) & 0x7fff;
                    ulong ttl = Wire.Read(b, pos + 4, 4);
                    int size = Wire.U16(b, pos + 8);
                    pos += 10;
                    int next = pos + size;
                    if (next > end)
                        throw new InvalidDataException();
                    if (ttl > 0 && cls == 1)
                    {
                        if (type == 12 && Comparer.Equals(name, Service))
                        {
                            string instance = Name(b, end, ref pos);
                            if (AirPlay(instance))
                                titles[instance] = instance.Split(Separator)[0];
                        }
                        else if (type == 33 && size >= 7 && AirPlay(name))
                        {
                            int port = Wire.U16(b, pos + 4);
                            pos += 6;
                            services[name] = Tuple.Create(Name(b, end, ref pos), port);
                            titles[name] = name.Split(Separator)[0];
                        }
                        else if (type == 16 && AirPlay(name))
                            fields[name] = Txt(b, pos, next);
                        else if (type == 1 && size == 4)
                            addresses[name] = new IPAddress(Wire.Slice(b, pos, 4)).ToString();
                    }
                    pos = next;
                }
            }
            internal IEnumerable<Tuple<string, int>> Questions()
            {
                yield return Tuple.Create(Service, 12);
                foreach (string name in titles.Keys)
                {
                    if (!services.ContainsKey(name))
                        yield return Tuple.Create(name, 33);
                    if (!fields.ContainsKey(name))
                        yield return Tuple.Create(name, 16);
                }
                foreach (var service in services.Values)
                    if (!addresses.ContainsKey(service.Item1))
                        yield return Tuple.Create(service.Item1, 1);
            }
            internal List<Dictionary<string, object>> Results()
            {
                var result = new List<Dictionary<string, object>>();
                foreach (var pair in services)
                {
                    if (pair.Value.Item2 == 0 || !addresses.TryGetValue(pair.Value.Item1, out string ip))
                        continue;
                    fields.TryGetValue(pair.Key, out var txt);
                    result.Add(Device(titles[pair.Key], ip, pair.Value.Item2, txt ?? new Dictionary<string, string>()));
                }
                return result;
            }
        }
        private static List<Dictionary<string, object>> Multicast(double deadline)
        {
            var data = new Records();
            var sockets = new List<Socket>();
            Socket multi = null;
            var locals = NetworkInterface.GetAllNetworkInterfaces()
                             .Where(n => n.OperationalStatus == OperationalStatus.Up)
                             .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                             .Select(a => a.Address)
                             .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                             .Distinct();
            try
            {
                foreach (var ip in locals)
                {
                    var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    try
                    {
                        s.Bind(new IPEndPoint(ip, 0));
                        s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                                          ip.GetAddressBytes());
                        s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
                        sockets.Add(s);
                    }
                    catch (SocketException)
                    {
                        s.Dispose();
                    }
                }
                if (sockets.Count == 0)
                    throw new IOException("没有可用于发现 HomePod 的 IPv4 局域网接口");
                var senders = sockets.ToArray();
                multi = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    multi.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    multi.Bind(new IPEndPoint(IPAddress.Any, 5353));
                    foreach (var s in senders)
                    {
                        try
                        {
                            multi.SetSocketOption(
                                SocketOptionLevel.IP, SocketOptionName.AddMembership,
                                new MulticastOption(Group.Address, ((IPEndPoint)s.LocalEndPoint).Address));
                        }
                        catch (SocketException)
                        {
                        }
                    }
                    sockets.Add(multi);
                }
                catch (SocketException)
                {
                    multi.Dispose();
                    multi = null;
                }
                var packet = new byte[9000];
                var ready = new List<Socket>();
                double next = 0;
                while (Wire.Seconds < deadline)
                {
                    if (Wire.Seconds >= next)
                    {
                        foreach (var q in data.Questions().Distinct().Take(64))
                        {
                            byte[] query = Question(q.Item1, q.Item2, true),
                                   groupQuery = Question(q.Item1, q.Item2, false);
                            foreach (var s in senders)
                            {
                                try
                                {
                                    s.SendTo(query, Group);
                                }
                                catch (SocketException)
                                {
                                }
                                if (multi != null)
                                    try
                                    {
                                        multi.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                                                              ((IPEndPoint)s.LocalEndPoint).Address.GetAddressBytes());
                                        multi.SendTo(groupQuery, Group);
                                    }
                                    catch (SocketException)
                                    {
                                    }
                            }
                        }
                        next = Wire.Seconds + 0.65;
                    }
                    ready.Clear();
                    ready.AddRange(sockets);
                    Socket.Select(ready, null, null, 150000);
                    foreach (var s in ready)
                    {
                        try
                        {
                            int count = s.Receive(packet);
                            data.Parse(packet, count);
                        }
                        catch (SocketException)
                        {
                        }
                        catch (InvalidDataException)
                        {
                        }
                    }
                }
                return data.Results();
            }
            finally
            {
                foreach (var s in sockets)
                    s.Dispose();
            }
        }
        internal static List<Dictionary<string, object>> Find()
        {
            double deadline = Wire.Seconds + 2.8;
            var bonjour = Task.Run(() => Bonjour.Find(deadline));
            var devices = new List<Dictionary<string, object>>();
            Exception issue = null;
            try
            {
                devices.AddRange(Multicast(deadline));
            }
            catch (Exception e)
            {
                issue = e;
            }
            devices.AddRange(bonjour.GetAwaiter().GetResult());
            if (devices.Count == 0 && issue != null)
                throw issue;
            return StereoGroups.Combine(devices
                .GroupBy(d => String.IsNullOrEmpty(d.Str("id")) ? d.Str("host") + ":" + d["port"] : d.Str("id"))
                .Select(g => g.Last())
                .OrderBy(d => d.Str("name"), StringComparer.CurrentCultureIgnoreCase)
                .ToList());
        }
    }
}
