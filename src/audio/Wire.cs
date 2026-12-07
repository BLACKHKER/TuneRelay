// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace TuneRelay.Audio
{
    internal static class Wire
    {
        internal static readonly Encoding Utf8 = new UTF8Encoding(false);
        internal static readonly Encoding Ascii = Encoding.ASCII;
        internal static double Seconds => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
        internal static byte[] Bytes(int count)
        {
            var b = new byte[count];
            using (var r = RandomNumberGenerator.Create())
                r.GetBytes(b);
            return b;
        }
        internal static ushort U16(byte[] b, int p) => (ushort)((b[p] << 8) | b[p + 1]);
        internal static ulong Read(byte[] b, int p, int count)
        {
            if (count < 0 || count > 8 || p < 0 || p > b.Length - count)
                throw new InvalidDataException("无效的网络数据长度");
            ulong value = 0;
            for (int i = 0; i < count; i++)
                value = (value << 8) | b[p + i];
            return value;
        }
        internal static void Put(byte[] b, int p, int count, ulong v)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                b[p + i] = (byte)v;
                v >>= 8;
            }
        }
        internal static void Little(byte[] b, int p, ulong v)
        {
            for (int i = 0; i < 8; i++)
            {
                b[p + i] = (byte)v;
                v >>= 8;
            }
        }
        internal static byte[] Slice(byte[] b, int start, int count)
        {
            var part = new byte[count];
            Buffer.BlockCopy(b, start, part, 0, count);
            return part;
        }
        internal static byte[] Join(params byte[][] parts)
        {
            int size = 0;
            foreach (var p in parts)
                size = checked(size + p.Length);
            var data = new byte[size];
            int pos = 0;
            foreach (var p in parts)
            {
                Buffer.BlockCopy(p, 0, data, pos, p.Length);
                pos += p.Length;
            }
            return data;
        }
        internal static Dictionary<string, object> Map(params object[] pairs)
        {
            var d = new Dictionary<string, object>();
            for (int i = 0; i < pairs.Length; i += 2)
                d.Add((string)pairs[i], pairs[i + 1]);
            return d;
        }
        internal static object Get(this Dictionary<string, object> d,
                                   string key) => d.TryGetValue(key, out var value) ? value : null;
        internal static string Str(this Dictionary<string, object> d, string key,
                                   string fallback = "") => d.Get(key) as string ?? fallback;
        internal static string Id(object value)
        {
            if (value is byte[] b && b.Length == 6)
                return BitConverter.ToString(b).Replace("-", "");
            string s = (value as string ?? "").Replace(":", "").Replace("-", "").ToUpperInvariant();
            if (s.Length != 12)
                return "";
            foreach (char ch in s)
                if (!Uri.IsHexDigit(ch))
                    return "";
            return s;
        }
        internal static Socket Udp(IPAddress local, int port = 0)
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                s.Bind(new IPEndPoint(local, port));
                s.IOControl(unchecked((IOControlCode)0x9800000C), new byte[4], null);
                return s;
            }
            catch
            {
                s.Dispose();
                throw;
            }
        }
        internal static Socket Tcp(IPAddress ip, int port)
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                var op = s.BeginConnect(ip, port, null, null);
                using (var done = op.AsyncWaitHandle)
                {
                    if (!done.WaitOne(5000))
                        throw new SocketException((int)SocketError.TimedOut);
                    s.EndConnect(op);
                }
                s.NoDelay = true;
                s.ReceiveTimeout = 5000;
                s.SendTimeout = 5000;
                return s;
            }
            catch
            {
                s.Dispose();
                throw;
            }
        }
    }
}
