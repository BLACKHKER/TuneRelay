// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Collections.Generic;
using System.Collections;
using System.IO;
using System.Text;

namespace TuneRelay.Audio
{
    internal static class BinaryPlist
    {
        private static readonly byte[] Header = Wire.Ascii.GetBytes("bplist00");
        private static readonly DateTime AppleEpoch = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static int Width(ulong n) => n <= 255 ? 1 : n <= 65535 ? 2 : n <= UInt32.MaxValue ? 4 : 8;
        private static int Power(int width) => width == 1 ? 0 : width == 2 ? 1 : width == 4 ? 2 : 3;
        private static void Number(Stream s, ulong n, int width)
        {
            for (int i = width - 1; i >= 0; i--)
                s.WriteByte((byte)(n >> (8 * i)));
        }
        private static void Marker(Stream s, int kind, int length)
        {
            s.WriteByte((byte)(kind | Math.Min(length, 15)));
            if (length < 15)
                return;
            int w = Width((uint)length);
            s.WriteByte((byte)(16 + Power(w)));
            Number(s, (uint)length, w);
        }

        private sealed class Node
        {
            internal object Value;
            internal int[] References;
        }
        private static int Add(List<Node> nodes, object value)
        {
            if (nodes.Count >= 100000)
                throw new InvalidDataException("属性列表过大");
            var node = new Node { Value = value };
            int index = nodes.Count;
            nodes.Add(node);
            if (value is Dictionary<string, object> d)
            {
                node.References = new int[d.Count * 2];
                int i = 0;
                foreach (var pair in d)
                {
                    node.References[i] = Add(nodes, pair.Key);
                    node.References[i + d.Count] = Add(nodes, pair.Value);
                    i++;
                }
            }
            else if (value is IList a && !(value is byte[]))
            {
                node.References = new int[a.Count];
                for (int i = 0; i < a.Count; i++)
                    node.References[i] = Add(nodes, a[i]);
            }
            return index;
        }

        internal static byte[] Encode(object value)
        {
            var nodes = new List<Node>();
            Add(nodes, value);
            int refs = Width((uint)nodes.Count);
            using (var s = new MemoryStream())
            {
                s.Write(Header, 0, Header.Length);
                var offsets = new int[nodes.Count];
                for (int i = 0; i < nodes.Count; i++)
                {
                    offsets[i] = (int)s.Position;
                    Node n = nodes[i];
                    if (n.References != null)
                    {
                        bool dict = n.Value is Dictionary<string, object>;
                        Marker(s, dict ? 208 : 160, n.References.Length / (dict ? 2 : 1));
                        foreach (int r in n.References)
                            Number(s, (uint)r, refs);
                    }
                    else if (n.Value is string str)
                    {
                        bool ascii = true;
                        foreach (char c in str)
                            if (c > 127)
                            {
                                ascii = false;
                                break;
                            }
                        byte[] bytes = (ascii ? Wire.Ascii : Encoding.BigEndianUnicode).GetBytes(str);
                        Marker(s, ascii ? 80 : 96, str.Length);
                        s.Write(bytes, 0, bytes.Length);
                    }
                    else if (n.Value is byte[] data)
                    {
                        Marker(s, 64, data.Length);
                        s.Write(data, 0, data.Length);
                    }
                    else if (n.Value is bool b)
                        s.WriteByte((byte)(b ? 9 : 8));
                    else if (n.Value == null)
                        s.WriteByte(0);
                    else if (n.Value is DateTime || n.Value is double || n.Value is float)
                    {
                        double real;
                        if (n.Value is DateTime date)
                        {
                            real = (date.ToUniversalTime() - AppleEpoch).TotalSeconds;
                            s.WriteByte(0x33);
                        }
                        else
                        {
                            real = Convert.ToDouble(n.Value);
                            s.WriteByte(0x23);
                        }
                        Number(s, unchecked((ulong)BitConverter.DoubleToInt64Bits(real)), 8);
                    }
                    else if (!(n.Value is ulong) && Convert.ToInt64(n.Value) < 0)
                    {
                        s.WriteByte(0x13);
                        Number(s, unchecked((ulong)Convert.ToInt64(n.Value)), 8);
                    }
                    else
                    {
                        ulong number = Convert.ToUInt64(n.Value);
                        int w = Width(number);
                        if (number > Int64.MaxValue)
                        {
                            s.WriteByte(20);
                            Number(s, 0, 8);
                        }
                        else
                            s.WriteByte((byte)(16 + Power(w)));
                        Number(s, number, w);
                    }
                }
                ulong table = (ulong)s.Position;
                int offSize = Width(table);
                foreach (int offset in offsets)
                    Number(s, (uint)offset, offSize);
                Number(s, 0, 6);
                s.WriteByte((byte)offSize);
                s.WriteByte((byte)refs);
                Number(s, (uint)nodes.Count, 8);
                Number(s, 0, 8);
                Number(s, table, 8);
                return s.ToArray();
            }
        }

        internal static bool IsBinary(byte[] b) => b.Length >= 8 && Wire.Ascii.GetString(b, 0, 8) == "bplist00";
        internal static object Decode(byte[] b) => new Reader(b).Root();
        private sealed class Reader
        {
            private readonly byte[] bytes, state;
            private readonly int[] offsets;
            private readonly object[] cache;
            private readonly int refs, table, root;
            private static InvalidDataException Invalid() =>
                new InvalidDataException("HomePod 返回了无效的二进制属性列表");
            internal Reader(byte[] b)
            {
                bytes = b;
                if (b.Length < 40 || !IsBinary(b))
                    throw Invalid();
                int t = b.Length - 32, w = b[t + 6];
                refs = b[t + 7];
                int count = checked((int)Wire.Read(b, t + 8, 8));
                root = checked((int)Wire.Read(b, t + 16, 8));
                table = checked((int)Wire.Read(b, t + 24, 8));
                if (count < 1 || count > 100000 || root >= count || w < 1 || w > 8 || refs < 1 || refs > 8 ||
                    table < 8 || table > t || count > (t - table) / w)
                    throw Invalid();
                offsets = new int[count];
                state = new byte[count];
                cache = new object[count];
                for (int i = 0; i < count; i++)
                {
                    offsets[i] = checked((int)Wire.Read(b, table + w * i, w));
                    if (offsets[i] < 8 || offsets[i] >= table)
                        throw Invalid();
                }
            }
            internal object Root() => Read(root, 0);
            private void Fits(int pos, int count)
            {
                if (count < 0 || pos > table - count)
                    throw Invalid();
            }
            private object Read(int index, int depth)
            {
                if (index < 0 || index >= offsets.Length || depth > 64 || state[index] == 1)
                    throw Invalid();
                if (state[index] == 2)
                    return cache[index];
                state[index] = 1;
                int p = offsets[index], tag = bytes[p++], kind = tag >> 4, n = tag & 15;
                object value;
                if (kind == 0)
                    value = tag == 9 ? (object) true : tag == 8 ? (object) false : null;
                else if (kind == 1 || kind == 8)
                {
                    int size = kind == 1 ? 1 << n : n + 1;
                    Fits(p, size);
                    if (size == 16)
                    {
                        ulong high = Wire.Read(bytes, p, 8), low = Wire.Read(bytes, p+8, 8);
                        if (high == 0)
                            value = low;
                        else if (high == UInt64.MaxValue && low > Int64.MaxValue)
                            value = unchecked((long)low);
                        else
                            throw Invalid();
                    }
                    else
                    {
                        ulong integer = Wire.Read(bytes, p, size);
                        value = kind == 1 && size == 8 ? (object)unchecked((long)integer) : integer;
                    }
                }
                else if (kind == 2 || kind == 3)
                {
                    int size = 1 << n;
                    if (size != 4 && size != 8)
                        throw Invalid();
                    Fits(p, size);
                    var raw = Wire.Slice(bytes, p, size);
                    Array.Reverse(raw);
                    double real = size == 4 ? (double)BitConverter.ToSingle(raw, 0) : BitConverter.ToDouble(raw, 0);
                    value = kind == 3 ? (object)AppleEpoch.AddTicks(checked((long)Math.Round(real * TimeSpan.TicksPerSecond))) : real;
                }
                else
                {
                    if (n == 15)
                    {
                        Fits(p, 1);
                        int marker = bytes[p++], w = 1 << (marker & 15);
                        if ((marker >> 4) != 1 || w > 8)
                            throw Invalid();
                        Fits(p, w);
                        n = checked((int)Wire.Read(bytes, p, w));
                        p += w;
                    }
                    switch (kind)
                    {
                    case 4:
                        Fits(p, n);
                        value = Wire.Slice(bytes, p, n);
                        break;
                    case 5:
                    case 7:
                        Fits(p, n);
                        value = (kind == 5 ? Wire.Ascii : Wire.Utf8).GetString(bytes, p, n);
                        break;
                    case 6:
                        Fits(p, checked(n * 2));
                        value = Encoding.BigEndianUnicode.GetString(bytes, p, n * 2);
                        break;
                    case 10:
                    case 11:
                    case 12:
                        Fits(p, checked(n * refs));
                        var a = new object[n];
                        for (int i = 0; i < n; i++)
                            a[i] = Read(checked((int)Wire.Read(bytes, p + i * refs, refs)), depth + 1);
                        value = a;
                        break;
                    case 13:
                        Fits(p, checked(n * refs * 2));
                        var d = new Dictionary<string, object>();
                        for (int i = 0; i < n; i++)
                        {
                            string key = Read(checked((int)Wire.Read(bytes, p + i * refs, refs)), depth + 1) as string;
                            if (key == null)
                                throw Invalid();
                            d[key] = Read(checked((int)Wire.Read(bytes, p + (i + n) * refs, refs)), depth + 1);
                        }
                        value = d;
                        break;
                    default:
                        throw Invalid();
                    }
                }
                cache[index] = value;
                state[index] = 2;
                return value;
            }
        }
    }
}
