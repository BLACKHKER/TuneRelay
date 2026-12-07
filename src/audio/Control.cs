// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;

namespace TuneRelay.Audio
{
    internal sealed class Reply
    {
        internal string Line;
        internal int Code;
        internal readonly Dictionary<string, string> Fields =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        internal byte[] Body;
    }

    internal class Channel : IDisposable
    {
        internal const string UserAgent = "AirPlay/770.8.1";
        internal readonly Socket Socket;
        private readonly NetworkStream network;
        private readonly Stream wire;
        private readonly Func<bool> cancelled;
        private readonly byte[] clear = new byte[1024], encrypted = new byte[1040], prefix = new byte[2],
                                readNonce = new byte[12];
        private int pos, end;
        private ulong sent, received;
        private Aead reader, writer;
        internal Channel(Socket socket, Func<bool> cancelled = null)
        {
            Socket = socket;
            network = new NetworkStream(socket, false);
            this.cancelled = cancelled;
            wire = cancelled == null ? (Stream) new BufferedStream(network, 16384) : network;
        }
        internal void Keys(byte[] secret, bool events)
        {
            string name = events ? "Events" : "Control";
            writer =
                new Aead(Pairing.Key(secret, name + "-Salt", name + (events ? "-Read" : "-Write") + "-Encryption-Key"));
            reader =
                new Aead(Pairing.Key(secret, name + "-Salt", name + (events ? "-Write" : "-Read") + "-Encryption-Key"));
        }
        private void Exact(byte[] b, int count)
        {
            for (int n = 0; n < count;)
            {
                // Event sockets can remain idle for the entire session, including inside a partial frame.
                if (cancelled != null)
                {
                    while (!cancelled() && !Socket.Poll(120000, SelectMode.SelectRead))
                    {
                    }
                    if (cancelled())
                        throw new OperationCanceledException();
                }
                int fresh = wire.Read(b, n, count - n);
                if (fresh == 0)
                    throw new EndOfStreamException("HomePod 已关闭连接");
                n += fresh;
            }
        }
        private void Fill()
        {
            Exact(prefix, 2);
            int size = prefix[0] + (prefix[1] << 8);
            if (size < 1 || size > 1024)
                throw new InvalidDataException("AirPlay 加密帧长度错误");
            Exact(encrypted, size + 16);
            Wire.Little(readNonce, 4, received++);
            reader.Packet(false, readNonce, prefix, 0, 2, encrypted, 0, size, clear, 0, encrypted, size);
            pos = 0;
            end = size;
        }
        private int Next()
        {
            if (reader == null)
            {
                int b = wire.ReadByte();
                if (b < 0)
                    throw new EndOfStreamException("HomePod 已关闭连接");
                return b;
            }
            if (pos == end)
                Fill();
            return clear[pos++];
        }
        internal Reply Read()
        {
            var header = new StringBuilder();
            int tail = 0;
            do
            {
                int b = Next();
                header.Append((char)b);
                tail = unchecked((tail << 8) | b);
                if (header.Length > 65536)
                    throw new InvalidDataException("RTSP 响应头过大");
            } while (tail != 0x0D0A0D0A);
            var lines = header.ToString(0, header.Length - 4).Split(new[] { "\r\n" }, StringSplitOptions.None);
            var reply = new Reply { Line = lines[0] };
            for (int i = 1; i < lines.Length; i++)
            {
                int split = lines[i].IndexOf(':');
                if (split < 1)
                    throw new InvalidDataException("无效的 RTSP 响应头");
                reply.Fields[lines[i].Substring(0, split)] = lines[i].Substring(split + 1).Trim();
            }
            int length = 0;
            if (reply.Fields.TryGetValue("Content-Length", out var size) &&
                (!Int32.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out length) ||
                 length > 2097152))
                throw new InvalidDataException("无效的 RTSP 正文长度");
            reply.Body = new byte[length];
            if (reader == null)
                Exact(reply.Body, length);
            else
                for (int n = 0; n < length;)
                {
                    if (pos == end)
                        Fill();
                    int count = Math.Min(end - pos, length - n);
                    Buffer.BlockCopy(clear, pos, reply.Body, n, count);
                    n += count;
                    pos += count;
                }
            return reply;
        }
        internal void Write(byte[] data)
        {
            if (writer == null)
            {
                network.Write(data, 0, data.Length);
                return;
            }
            var packet = new byte[1042];
            var nonce = new byte[12];
            for (int p = 0; p < data.Length; p += 1024)
            {
                int count = Math.Min(1024, data.Length - p);
                packet[0] = (byte)count;
                packet[1] = (byte)(count >> 8);
                Wire.Little(nonce, 4, sent++);
                writer.Packet(true, nonce, packet, 0, 2, data, p, count, packet, 2, packet, count + 2);
                network.Write(packet, 0, count + 18);
            }
        }
        public void Dispose()
        {
            Socket.Dispose();
            wire.Dispose();
            reader?.Dispose();
            writer?.Dispose();
        }
    }

    internal sealed class Control : Channel
    {
        private int sequence;
        private string session;
        private readonly Dictionary<string, string> identity;
        internal Control(Socket sock, string device, string uuid) : base(sock)
        {
            string id = device.Replace(":", "");
            identity = new Dictionary<string, string> {
                { "User-Agent", UserAgent },
                { "X-Apple-Device-ID", device },
                { "Client-Instance", id },
                { "DACP-ID", id },
                { "Active-Remote",
                  (BitConverter.ToUInt32(Wire.Bytes(4), 0) & 0x7FFFFFFF).ToString(CultureInfo.InvariantCulture) },
                { "X-Apple-Client-Name", "TuneRelay" },
                { "X-Apple-ProtocolVersion", "1" },
                { "X-Apple-Session-ID", uuid }
            };
        }
        internal Reply Request(string method, string path, byte[] body = null, string content = null,
                               Dictionary<string, string> extra = null, params int[] allow)
        {
            int seq = ++sequence;
            var head = new StringBuilder().Append(method).Append(' ').Append(path).Append(" RTSP/1.0\r\n");
            var fields =
                new Dictionary<string, string>(identity) { { "CSeq", seq.ToString(CultureInfo.InvariantCulture) } };
            if (session != null)
                fields["Session"] = session;
            if (content != null)
                fields["Content-Type"] = content;
            if (body != null || method == "POST" || method == "SETUP" || method == "SETPEERS" ||
                method == "SETPEERSX" || method == "TEARDOWN")
                fields["Content-Length"] = (body?.Length ?? 0).ToString(CultureInfo.InvariantCulture);
            if (extra != null)
                foreach (var pair in extra)
                    fields[pair.Key] = pair.Value;
            foreach (var pair in fields)
                head.Append(pair.Key).Append(": ").Append(pair.Value).Append("\r\n");
            var header = Wire.Ascii.GetBytes(head.Append("\r\n").ToString());
            Write(body == null ? header : Wire.Join(header, body));
            Reply reply = Read();
            string[] line = reply.Line.Split(' ');
            if (line.Length < 2 ||
                (!line[0].StartsWith("RTSP/", StringComparison.Ordinal) &&
                 !line[0].StartsWith("HTTP/", StringComparison.Ordinal)) ||
                !Int32.TryParse(line[1], out reply.Code))
                throw new InvalidDataException("设备未返回 AirPlay 控制响应");
            if (reply.Fields.TryGetValue("CSeq", out var echo) && (!Int32.TryParse(echo, out int n) || n != seq))
                throw new InvalidDataException("RTSP 响应序号不匹配");
            if (path != "/feedback")
                Host.Log(method + " " + path + " -> " + reply.Code);
            if (reply.Code < 200 || reply.Code >= 300)
            {
                if (Array.IndexOf(allow, reply.Code) >= 0)
                    return reply;
                if (reply.Code == 401 || reply.Code == 403 || reply.Code == 470)
                    throw new AccessError("HomePod 拒绝访问 (" + reply.Code +
                                          ")。请检查家庭 App 的扬声器访问权限和播放密码。");
                throw new IOException("HomePod 在 " + method + " 阶段返回 RTSP " + reply.Code);
            }
            if (reply.Fields.TryGetValue("Session", out var value))
                session = value.Split(';')[0];
            return reply;
        }
        internal Dictionary<string, object> Plist(string method, string path, object value, params int[] allow)
        {
            Reply r = Request(method, path, BinaryPlist.Encode(value), "application/x-apple-binary-plist", null, allow);
            return r.Code >= 200 && r.Code < 300 && r.Body.Length != 0
                       ? (Dictionary<string, object>)BinaryPlist.Decode(r.Body)
                       : new Dictionary<string, object>();
        }
    }
}
