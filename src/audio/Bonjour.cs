// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;

namespace TuneRelay.Audio
{
    internal sealed class Bonjour
    {
        private const string Dll = "dnssd.dll";
        private delegate void BrowseCallback(IntPtr service, uint flags, uint nic, int error, IntPtr name, IntPtr type,
                                             IntPtr domain, IntPtr context);
        private delegate void ResolveCallback(IntPtr service, uint flags, uint nic, int error, IntPtr full, IntPtr host,
                                              ushort port, ushort length, IntPtr txt, IntPtr context);
        private delegate void QueryCallback(IntPtr service, uint flags, uint nic, int error, IntPtr full, ushort kind,
                                            ushort cls, ushort length, IntPtr data, uint ttl, IntPtr context);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32),
         DllImport(Dll, CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern int DNSServiceBrowse(out IntPtr service, uint flags, uint nic, string type, string domain,
                                                   BrowseCallback cb, IntPtr context);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll)]
        private static extern int DNSServiceResolve(out IntPtr service, uint flags, uint nic, IntPtr name, IntPtr type,
                                                    IntPtr domain, ResolveCallback cb, IntPtr context);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll)]
        private static extern int DNSServiceQueryRecord(out IntPtr service, uint flags, uint nic, IntPtr host,
                                                        ushort type, ushort cls, QueryCallback cb, IntPtr context);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll)]
        private static extern int DNSServiceRefSockFD(IntPtr service);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll)]
        private static extern int DNSServiceProcessResult(IntPtr service);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll)]
        private static extern void DNSServiceRefDeallocate(IntPtr service);
        [StructLayout(LayoutKind.Sequential)]
        private struct PollFd
        {
            internal IntPtr fd;
            internal short events, revents;
        }
        [DllImport("ws2_32.dll")]
        private static extern int WSAPoll([In, Out] PollFd[] sockets, uint count, int timeout);
        private readonly Dictionary<IntPtr, IntPtr> handles = new Dictionary<IntPtr, IntPtr>();
        private readonly List<Delegate> callbacks = new List<Delegate>();
        private readonly HashSet<string> names = new HashSet<string>();
        private readonly List<Dictionary<string, object>> devices = new List<Dictionary<string, object>>();
        private static byte[] Copy(IntPtr p, int count)
        {
            var b = new byte[count];
            if (count > 0)
                Marshal.Copy(p, b, 0, count);
            return b;
        }
        private void Watch(int error, IntPtr handle, Delegate callback)
        {
            if (error != 0)
                return;
            int fd = DNSServiceRefSockFD(handle);
            if (fd < 0)
            {
                DNSServiceRefDeallocate(handle);
                return;
            }
            handles[(IntPtr)fd] = handle;
            callbacks.Add(callback);
        }
        private void Found(IntPtr service, uint flags, uint nic, int err, IntPtr name, IntPtr type, IntPtr domain,
                           IntPtr unused)
        {
            if (err != 0 || (flags & 2) == 0 || handles.Count >= 128)
                return;
            int n = 0;
            while (n < 255 && Marshal.ReadByte(name, n) != 0)
                n++;
            string title = Wire.Utf8.GetString(Copy(name, n));
            if (!names.Add(nic + "/" + title))
                return;
            ResolveCallback resolve = (s, f, index, e, full, hostname, networkPort, length, p, ctx) =>
            {
                if (e != 0 || hostname == IntPtr.Zero || handles.Count >= 128)
                    return;
                var txt = Discovery.Txt(Copy(p, length), 0, length);
                int port = (ushort)IPAddress.NetworkToHostOrder((short)networkPort);
                QueryCallback query = (q, added, iface, errcode, host, kind, cls, size, ptr, ttl, c) =>
                {
                    if (errcode == 0 && (added & 2) != 0 && kind == 1 && size == 4)
                        devices.Add(Discovery.Device(title, new IPAddress(Copy(ptr, 4)).ToString(), port, txt));
                };
                int result = DNSServiceQueryRecord(out var h, 0, index, hostname, 1, 1, query, IntPtr.Zero);
                Watch(result, h, query);
            };
            int status = DNSServiceResolve(out var handle, 0, nic, name, type, domain, resolve, IntPtr.Zero);
            Watch(status, handle, resolve);
        }
        private void Browse(double deadline)
        {
            BrowseCallback browse = Found;
            try
            {
                int result = DNSServiceBrowse(out var service, 0, 0, "_airplay._tcp", "local.", browse, IntPtr.Zero);
                Watch(result, service, browse);
                while (handles.Count > 0 && Wire.Seconds < deadline)
                {
                    var poll = handles.Keys.Select(fd => new PollFd { fd = fd, events = 0x0300 }).ToArray();
                    if (WSAPoll(poll, (uint)poll.Length, 120) < 0)
                        break;
                    foreach (var item in poll)
                        if (item.revents != 0)
                        {
                            IntPtr handle = handles[item.fd];
                            if (DNSServiceProcessResult(handle) != 0)
                            {
                                handles.Remove(item.fd);
                                DNSServiceRefDeallocate(handle);
                            }
                        }
                }
            }
            finally
            {
                foreach (var handle in handles.Values)
                    DNSServiceRefDeallocate(handle);
                GC.KeepAlive(callbacks);
            }
        }
        internal static List<Dictionary<string, object>> Find(double deadline)
        {
            var instance = new Bonjour();
            try
            {
                instance.Browse(deadline);
            }
            catch (DllNotFoundException)
            {
            }
            catch (EntryPointNotFoundException)
            {
            }
            catch (BadImageFormatException)
            {
            }
            return instance.devices;
        }
    }
}
