using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace PodRelay.Audio
{
    internal static class Alac
    {
        internal const int Frames = 352, Rate = 44100, Bytes = Frames * 4;
        // Uncompressed stereo channel-pair element. Samples start at bit 23 and are MSB-first.
        internal static int Encode(byte[] pcm, byte[] frame)
        {
            int peak = 0, carry = 2, dest = 2;
            frame[0] = 0x20;
            frame[1] = 0;
            for (int i = 0; i < Bytes; i += 2)
            {
                int word = pcm[i] | (pcm[i + 1] << 8);
                int signed = (short)word;
                peak = Math.Max(peak, Math.Abs(signed));
                frame[dest++] = (byte)(carry | (word >> 15));
                frame[dest++] = (byte)(word >> 7);
                carry = (word << 1) & 255;
            }
            frame[dest++] = (byte)(carry | 1);
            frame[dest] = 0xc0;
            return peak;
        }
    }

    // WASAPI and RTP use different packet sizes. Keep whole stereo samples in a bounded ring.
    internal sealed class PcmQueue
    {
        internal const int Headroom = 3 * Alac.Bytes;
        private readonly byte[] ring = new byte[20 * Alac.Bytes];
        private int head;
        internal int Count { get; private set; }
        internal void Append(byte[] data, int count)
        {
            int start = 0;
            if (Count + count > ring.Length)
            {
                int retain = Math.Max(0, Headroom - count);
                head = (head + Count - retain) % ring.Length;
                Count = retain;
                start = Math.Max(0, count - Headroom);
                count -= start;
            }
            int tail = (head + Count) % ring.Length, first = Math.Min(count, ring.Length - tail);
            Buffer.BlockCopy(data, start, ring, tail, first);
            Buffer.BlockCopy(data, start + first, ring, 0, count - first);
            Count += count;
        }
        internal void Take(byte[] dest)
        {
            int count = Math.Min(Count, dest.Length), first = Math.Min(count, ring.Length - head);
            Buffer.BlockCopy(ring, head, dest, 0, first);
            Buffer.BlockCopy(ring, 0, dest, first, count - first);
            if (count < dest.Length)
                Array.Clear(dest, count, dest.Length - count);
            Count -= count;
            head = (head + count) % ring.Length;
        }
    }

    internal sealed class Media
    {
        private const int Header = 12, Payload = Alac.Bytes + 4, PacketLength = Header + Payload + 16 + 8;
        private const double Period = (double)Alac.Frames / Alac.Rate;
        private readonly byte[][] history = new byte[256][];
        private readonly byte[] request = new byte[256], resend = new byte[PacketLength + 4];
        private readonly byte[] nonce = new byte[12], samples = new byte[Alac.Bytes], frame = new byte[Payload],
                                silent = new byte[Payload];
        private readonly byte[] captureBuffer = new byte[65536];
        private readonly PcmQueue pending = new PcmQueue();

        private void Retransmit(Socket socket, IPEndPoint peer)
        {
            for (int i = 0; i < 8 && socket.Available > 0; i++)
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int n = socket.ReceiveFrom(request, ref from);
                if (n != 8 || (request[1] & 127) != 85 || !((IPEndPoint)from).Address.Equals(peer.Address))
                    continue;
                int first = Wire.U16(request, 4), count = Math.Min(128, (int)Wire.U16(request, 6));
                for (int offset = 0; offset < count; offset++)
                {
                    ushort seq = unchecked((ushort)(first + offset));
                    byte[] original = history[seq & 255];
                    if (original == null || Wire.U16(original, 2) != seq)
                        continue;
                    resend[0] = 0x80;
                    resend[1] = 0xd6;
                    Wire.Put(resend, 2, 2, seq);
                    Buffer.BlockCopy(original, 0, resend, 4, PacketLength);
                    socket.SendTo(resend, from);
                }
            }
        }
        internal void Play(IAudioSource source, Timing clock, Aead cipher, Socket audio, Socket rtcp,
                           IPEndPoint destination, uint ssrc, ushort seq, uint timestamp, uint latency, WaitHandle stop,
                           Action check, Action followMute, Action playing, Action<int> meter)
        {
            Alac.Encode(samples, silent);
            double next = Wire.Seconds, nextSync = 0, nextLevel = 0, nextMute = 0, lastInput = next;
            ulong counter = 0;
            int peak = 0;
            bool priming = true;
            while (true)
            {
                check();
                if (clock.Problem != null)
                    throw clock.Problem;
                if (clock.Mode == "PTP" && clock.Expired)
                    throw new System.IO.IOException("与 HomePod 的时钟连接已中断");
                double now = Wire.Seconds;
                if (now < next)
                {
                    stop.WaitOne((int)Math.Ceiling((next - now) * 1000));
                    continue;
                }
                for (int i = 0; i < 48; i++)
                {
                    int count = source.Read(captureBuffer);
                    if (count == 0)
                        break;
                    pending.Append(captureBuffer, count);
                    lastInput = now;
                }
                Retransmit(rtcp, destination);
                if (now - next > 0.12)
                {
                    uint missed = (uint)((now - next) / Period);
                    timestamp = unchecked(timestamp + missed * Alac.Frames);
                    next += missed * Period;
                    nextSync = 0;
                }
                if (priming && (pending.Count >= PcmQueue.Headroom || (pending.Count > 0 && now - lastInput > 0.035)))
                    priming = false;
                byte[] input = silent;
                if (!priming && pending.Count > 0)
                {
                    pending.Take(samples);
                    peak = Math.Max(peak, Alac.Encode(samples, frame));
                    input = frame;
                }
                else if (pending.Count == 0 && now - lastInput > 0.035)
                    priming = true;
                if (now >= nextSync)
                {
                    rtcp.SendTo(clock.Announcement(timestamp, latency, counter == 0), destination);
                    nextSync = now + 0.5;
                }
                int slot = seq & 255;
                byte[] packet = history[slot] ?? (history[slot] = new byte[PacketLength]);
                packet[0] = 128;
                packet[1] = (byte)(counter == 0 ? 0xe0 : 0x60);
                Wire.Put(packet, 2, 2, seq);
                Wire.Put(packet, 4, 4, timestamp);
                Wire.Put(packet, 8, 4, ssrc);
                Wire.Little(nonce, 4, counter);
                Wire.Little(packet, PacketLength - 8, counter);
                cipher.Packet(true, nonce, packet, 4, 8, input, 0, Payload, packet, Header, packet, Header + Payload);
                audio.Send(packet);
                if (now >= nextMute)
                {
                    followMute();
                    nextMute = now + 0.5;
                }
                if (counter == 0)
                    playing();
                if (now >= nextLevel)
                {
                    meter((int)Math.Round(100.0 * peak / 32768));
                    peak = 0;
                    nextLevel = now + 0.25;
                }
                seq++;
                timestamp = unchecked(timestamp + Alac.Frames);
                counter++;
                next += Period;
            }
        }
    }
}
