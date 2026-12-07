// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace TuneRelay.Audio
{
    internal static unsafe class Native
    {
        private const string Dll = "TuneRelay.Native.dll";
        [DllImport(Dll)]
        internal static extern int AudioOpen(out IntPtr handle);
        [DllImport(Dll)]
        internal static extern int AudioRead(IntPtr handle, byte *pcm, uint capacityFrames, out uint frames);
        [DllImport(Dll)]
        internal static extern void AudioClose(IntPtr handle);
        [DllImport(Dll, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int EndpointDefault(StringBuilder device, uint count);
        [DllImport(Dll, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int EndpointMute(string device, int change, out int current);
        [DllImport(Dll)]
        internal static extern int AeadKey(byte[] key, out IntPtr handle);
        [DllImport(Dll)]
        internal static extern void AeadFree(IntPtr handle);
        [DllImport(Dll)]
        internal static extern int AeadPacket(IntPtr handle, int encrypt, byte *nonce, byte *aad, uint aadLength,
                                              byte *input, uint length, byte *output, byte *tag);
        internal static void Check(int result, string operation)
        {
            if (result < 0)
                throw new IOException(operation + "失败 (0x" + result.ToString("X8") + ")");
        }
        internal static string DefaultDevice()
        {
            var value = new StringBuilder(1024);
            Check(EndpointDefault(value, (uint)value.Capacity), "读取默认播放设备");
            return value.ToString();
        }
        internal static bool Mute(string device, int change)
        {
            Check(EndpointMute(device, change, out int muted), "访问本机静音开关");
            return muted != 0;
        }
    }

    internal interface IAudioSource : IDisposable
    {
        int Read(byte[] destination);
    }
    internal sealed class Capture : IAudioSource
    {
        private IntPtr handle;
        internal Capture()
        {
            Native.Check(Native.AudioOpen(out handle), "打开 Windows 系统音频采集");
        }
        public unsafe int Read(byte[] destination)
        {
            fixed (byte* pcm = destination)
            {
                Native.Check(Native.AudioRead(handle, pcm, (uint)destination.Length / 4, out uint frames),
                             "读取系统音频");
                return checked((int)frames * 4);
            }
        }
        public void Dispose()
        {
            if (handle != IntPtr.Zero)
            {
                Native.AudioClose(handle);
                handle = IntPtr.Zero;
            }
        }
    }

    internal sealed class Aead : IDisposable
    {
        private IntPtr key;
        internal Aead(byte[] secret)
        {
            if (secret.Length != 32)
                throw new ArgumentException("密钥长度错误");
            Native.Check(Native.AeadKey(secret, out key), "初始化 Windows 加密服务");
        }
        internal unsafe void Packet(bool encrypt, byte[] nonce, byte[] aad, int aadStart, int aadCount, byte[] input,
                                    int start, int count, byte[] output, int dest, byte[] tag, int tagAt)
        {
            if (nonce.Length != 12 || aadStart < 0 || aadCount < 0 || aadStart > aad.Length - aadCount || count < 0 ||
                start < 0 || start > input.Length - count || dest < 0 || dest > output.Length - count || tagAt < 0 ||
                tagAt > tag.Length - 16 || key == IntPtr.Zero)
                throw new ArgumentException("无效的加密帧");
            fixed (byte* n = nonce, a = aad, i = input, o = output, t = tag)
                Native.Check(Native.AeadPacket(key, encrypt ? 1 : 0, n, a + aadStart, (uint)aadCount, i + start,
                                               (uint)count, o + dest, t + tagAt),
                             encrypt ? "加密音频数据" : "校验接收数据");
        }
        public void Dispose()
        {
            if (key != IntPtr.Zero)
            {
                Native.AeadFree(key);
                key = IntPtr.Zero;
            }
        }
    }

    internal sealed class MuteLease
    {
        private readonly string file;
        private readonly Func<string> defaultDevice;
        private readonly Func<string, int, bool> mute;
        private readonly HashSet<string> owned;
        private string active;
        internal MuteLease(string directory, Func<string> defaultDevice = null, Func<string, int, bool> mute = null)
        {
            file = Path.Combine(directory, "mute-lease.json");
            this.defaultDevice = defaultDevice ?? Native.DefaultDevice;
            this.mute = mute ?? Native.Mute;
            owned = File.Exists(file)
                        ? new HashSet<string>(new JavaScriptSerializer().Deserialize<string[]>(File.ReadAllText(file)))
                        : new HashSet<string>();
        }
        private void Save()
        {
            if (owned.Count == 0)
            {
                File.Delete(file);
                return;
            }
            string temp = Path.ChangeExtension(file, ".tmp");
            byte[] data = Wire.Utf8.GetBytes(new JavaScriptSerializer().Serialize(owned));
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(data, 0, data.Length);
                stream.Flush(true);
            }
            if (File.Exists(file))
                File.Replace(temp, file, null);
            else
                File.Move(temp, file);
        }
        internal void Restore()
        {
            active = null;
            if (owned.Count == 0)
                return;
            foreach (string id in new List<string>(owned))
            {
                try
                {
                    if (mute(id, -1))
                        mute(id, 0);
                }
                catch (IOException)
                {
                    continue;
                }
                owned.Remove(id);
                Save();
            }
        }
        internal void Follow(bool enabled)
        {
            if (!enabled)
            {
                Restore();
                return;
            }
            string id = defaultDevice();
            if (active == id)
                return;
            Restore();
            if (!mute(id, -1))
            {
                owned.Add(id);
                try { Save(); }
                catch
                {
                    owned.Remove(id);
                    throw;
                }
                mute(id, 1);
            }
            active = id;
        }
    }
}
