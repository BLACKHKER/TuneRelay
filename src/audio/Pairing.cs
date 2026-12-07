// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;

namespace TuneRelay.Audio
{
    internal sealed class AccessError : Exception
    {
        internal AccessError(string message) : base(message) {}
    }

    internal static class Pairing
    {
        // RFC 5054 3072-bit group with generator 5, as used by transient AirPlay pairing.
        private static readonly BigInteger Group =
            BigInteger.Parse("0" + "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74" +
                                 "020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F1437" +
                                 "4FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
                                 "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF05" +
                                 "98DA48361C55D39A69163FA8FD24CF5F83655D23DCA3AD961C62F356208552BB" +
                                 "9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B" +
                                 "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF695581718" +
                                 "3995497CEA956AE515D2261898FA051015728E5A8AAAC42DAD33170D04507A33" +
                                 "A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7" +
                                 "ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864" +
                                 "D87602733EC86A64521F2B18177B200CBBE117577A615D6C770988C0BAD946E2" +
                                 "08E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF",
                             NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        private static BigInteger Integer(byte[] big)
        {
            var little = new byte[big.Length + 1];
            for (int i = 0; i < big.Length; i++)
                little[i] = big[big.Length - 1 - i];
            return new BigInteger(little);
        }
        private static byte[] Bytes(BigInteger value)
        {
            byte[] b = value.ToByteArray();
            if (b.Length > 1 && b[b.Length - 1] == 0)
                Array.Resize(ref b, b.Length - 1);
            Array.Reverse(b);
            return b;
        }
        private static byte[] Pad(byte[] b)
        {
            var result = new byte[384];
            Buffer.BlockCopy(b, 0, result, result.Length - b.Length, b.Length);
            return result;
        }
        private static byte[] Hash(params byte[][] parts)
        {
            using (var sha = SHA512.Create())
                return sha.ComputeHash(Wire.Join(parts));
        }
        internal static byte[] Key(byte[] shared, string salt, string label)
        {
            using (var extract = new HMACSHA512(Wire.Ascii.GetBytes(salt)))
            using (var expand = new HMACSHA512(extract.ComputeHash(shared)))
                return Wire.Slice(expand.ComputeHash(Wire.Join(Wire.Ascii.GetBytes(label), new byte[] { 1 })), 0, 32);
        }
        private static byte[] Tlv(params object[] pairs)
        {
            using (var stream = new MemoryStream())
            {
                for (int i = 0; i < pairs.Length; i += 2)
                {
                    byte type = (byte)(int)pairs[i];
                    var b = (byte[])pairs[i + 1];
                    for (int p = 0; p < b.Length; p += 255)
                    {
                        int size = Math.Min(255, b.Length - p);
                        stream.WriteByte(type);
                        stream.WriteByte((byte)size);
                        stream.Write(b, p, size);
                    }
                }
                return stream.ToArray();
            }
        }
        private static Dictionary<byte, byte[]> Exchange(Control control, int state, byte[] data)
        {
            var headers = new Dictionary<string, string> { { "X-Apple-HKP", "4" } };
            data = control.Request("POST", "/pair-setup", data, "application/octet-stream", headers).Body;
            var chunks = new Dictionary<byte, MemoryStream>();
            for (int p = 0; p < data.Length;)
            {
                if (p + 2 > data.Length)
                    throw new InvalidDataException("配对响应缺少 TLV 头");
                byte type = data[p++];
                int size = data[p++];
                if (p + size > data.Length)
                    throw new InvalidDataException("配对响应不完整");
                if (!chunks.TryGetValue(type, out var s))
                    chunks[type] = s = new MemoryStream();
                s.Write(data, p, size);
                p += size;
            }
            var result = new Dictionary<byte, byte[]>();
            foreach (var part in chunks)
            {
                result[part.Key] = part.Value.ToArray();
                part.Value.Dispose();
            }
            if (result.TryGetValue(7, out var error))
                throw new AccessError("HomePod 拒绝配对（代码 " + (error.Length > 0 ? error[0] : 0) +
                                      "）。请检查播放密码和家庭 App 的访问设置。");
            if (!result.TryGetValue(6, out var step) || step.Length != 1 || step[0] != state)
                throw new InvalidDataException("配对状态错误");
            return result;
        }
        internal static byte[] Run(Control control, string password, Action check)
        {
            control.Request("POST", "/pair-pin-start", null, "application/octet-stream",
                            new Dictionary<string, string> { { "X-Apple-HKP", "4" } }, 404, 405, 501);
            check();
            var m2 = Exchange(control, 2, Tlv(0, new byte[] { 0 }, 6, new byte[] { 1 }, 19, new byte[] { 16 }));
            byte[] salt = m2[2], remote = m2[3];
            if (salt.Length < 1 || salt.Length > 64 || remote.Length < 1 || remote.Length > 384)
                throw new InvalidDataException("配对参数长度错误");
            BigInteger server = Integer(remote);
            if (server <= 0 || server >= Group)
                throw new InvalidDataException("配对公钥无效");
            BigInteger a = BigInteger.Max(1, Integer(Wire.Bytes(32)));
            byte[] pub = Bytes(BigInteger.ModPow(5, a, Group)), g = { 5 }, n = Bytes(Group);
            BigInteger k = Integer(Hash(n, Pad(g)));
            BigInteger x =
                Integer(Hash(salt, Hash(Wire.Ascii.GetBytes("Pair-Setup:"),
                                        Wire.Utf8.GetBytes(String.IsNullOrEmpty(password) ? "3939" : password))));
            BigInteger u = Integer(Hash(Pad(pub), Pad(remote)));
            BigInteger basis = ((server - k * BigInteger.ModPow(5, x, Group)) % Group + Group) % Group;
            if (u.IsZero || basis.IsZero)
                throw new InvalidDataException("配对参数无效");
            byte[] shared = Hash(Bytes(BigInteger.ModPow(basis, a + u * x, Group)));
            byte[] groupHash = Hash(n), generatorHash = Hash(g);
            for (int i = 0; i < groupHash.Length; i++)
                groupHash[i] ^= generatorHash[i];
            byte[] proof = Hash(groupHash, Hash(Wire.Ascii.GetBytes("Pair-Setup")), salt, pub, remote, shared);
            check();
            var m4 = Exchange(control, 4, Tlv(6, new byte[] { 3 }, 3, pub, 4, proof));
            byte[] expected = Hash(pub, proof, shared);
            int different = 0;
            if (!m4.TryGetValue(4, out var actual) || actual.Length != expected.Length)
                different = 1;
            else
                for (int i = 0; i < expected.Length; i++)
                    different |= expected[i] ^ actual[i];
            if (different != 0)
                throw new AccessError("HomePod 的配对校验失败，请检查播放密码。");
            control.Keys(shared, false);
            return shared;
        }
    }
}
