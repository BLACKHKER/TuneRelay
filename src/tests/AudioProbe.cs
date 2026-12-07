// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using TuneRelay.Audio;

internal static class AudioProbe
{
    private sealed class Tone : IAudioSource
    {
        private readonly byte[] pcm;
        private double next = Wire.Seconds;
        internal Tone(byte[] pcm)
        {
            this.pcm = pcm;
        }
        public int Read(byte[] destination)
        {
            if (Wire.Seconds < next)
                return 0;
            Buffer.BlockCopy(pcm, 0, destination, 0, pcm.Length);
            next += (double)Alac.Frames / Alac.Rate;
            return pcm.Length;
        }
        public void Dispose() {}
    }
    private static void Assert(bool value, string message)
    {
        if (!value)
            throw new Exception(message);
    }
    private static byte[] Hex(string value) =>
        Enumerable.Range(0, value.Length / 2).Select(i => Convert.ToByte(value.Substring(i * 2, 2), 16)).ToArray();
    private static void Crypto()
    {
        var key = Enumerable.Range(128, 32).Select(i => (byte)i).ToArray();
        byte[] n = Hex("070000004041424344454647"), a = Hex("50515253c0c1c2c3c4c5c6c7");
        byte[] input = Wire.Ascii.GetBytes("Ladies and Gentlemen of the class of '99: If I could offer you only " +
                                           "one tip for the future, sunscreen would be it.");
        var output = new byte[input.Length + 16];
        using (var crypto = new Aead(key))
        {
            crypto.Packet(true, n, a, 0, a.Length, input, 0, input.Length, output, 0, output, input.Length);
            Assert(output.Take(16).SequenceEqual(Hex("d31a8d34648e60db7b86afbc53ef7ec2")), "RFC ciphertext");
            Assert(output.Skip(input.Length).SequenceEqual(Hex("1ae10b594f09e26a7e902ecbd0600691")), "RFC tag");
            output[input.Length] ^= 2;
            try
            {
                crypto.Packet(false, n, a, 0, a.Length, output, 0, input.Length, input, 0, output, input.Length);
            }
            catch (IOException)
            {
                return;
            }
            throw new Exception("Invalid tag accepted");
        }
    }
    private static void Mute(string dir)
    {
        var states = new Dictionary<string, bool> { { "a", false }, { "b", true }, { "c", false } };
        string selected = "a";
        Func<string, int, bool> endpoint = (id, change) =>
        {
            if (change >= 0)
                states[id] = change != 0;
            return states[id];
        };
        var lease = new MuteLease(dir, () => selected, endpoint);
        lease.Follow(true);
        Assert(states["a"], "Mute on connect");
        selected = "b";
        lease.Follow(true);
        Assert(!states["a"] && states["b"], "Endpoint switch");
        selected = "c";
        lease.Follow(true);
        Assert(states["c"], "New endpoint mute");
        new MuteLease(dir, () => selected, endpoint).Restore();
        Assert(!states["a"] && states["b"] && !states["c"], "Mute crash recovery");
    }
    private static void Dns()
    {
        var records = new Discovery.Records();
        byte[] ptr = Hex("000084000001000100000000085f616972706c6179045f746370056c6f63616c00000c0001c00c000c00010" +
                         "000002d000704526f6f6dc00c");
        records.Parse(ptr, ptr.Length);
        Assert(records.Questions().Any(q => q.Item1.StartsWith("Room\0") && q.Item2 == 33), "DNS pointer");
    }
    private static void Stream(string[] args)
    {
        bool muted = false;
        string dir = args[4];
        byte[] pcm = File.ReadAllBytes(Path.Combine(dir, "tone.pcm"));
        var stop = new ManualResetEvent(false);
        new Thread(() =>
                   {
                       Console.ReadLine();
                       stop.Set();
                   }) { IsBackground = true }
            .Start();
        var lease = new MuteLease(dir, () => "test",
                                  (id, n) =>
                                  {
                                      if (n >= 0)
                                          muted = n != 0;
                                      return muted;
                                  });
        var target =
            Wire.Map("id", "020001020304", "port", Int32.Parse(args[3]), "host", args[2], "name", "Loopback");
        var session =
            new Session(target, "02:11:22:33:44:55",
                        new SessionOptions { Clock = args[1], Mute = true, Password = "123456" }, stop, lease,
                        (kind, fields) =>
                        {
                            if (kind == "playing")
                            {
                                Assert(muted, "Live mute");
                                Console.WriteLine("PLAYING");
                                Console.Out.Flush();
                            }
                        },
                        () => new Tone(pcm));
        try
        {
            session.Run(args[1]);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("STOPPED");
        }
        catch (EndOfStreamException)
        {
            Console.WriteLine("DISCONNECTED");
        }
        catch (IOException) when (args[1] == "PTP")
        {
            Console.WriteLine("DISCONNECTED");
        }
        Assert(!muted, "Restored mute");
    }
    private static void Stereo(string[] args)
    {
        string dir=args[1];
        string pair="11111111-2222-3333-4444-555555555555";
        Func<string,string,int,Dictionary<string,object>> device=(id,ip,port) => Discovery.Device("HomePod",ip,port,
            new Dictionary<string,string> { {"deviceid",id},{"model","AudioAccessory5,1"},{"tsid",pair},{"gpn","Living room"} });
        var one=device("02:00:01:02:03:04","127.0.0.2",Int32.Parse(args[2]));
        var two=device("02:00:01:02:03:05","127.0.0.3",Int32.Parse(args[3]));
        var target=StereoGroups.Combine(new List<Dictionary<string,object>> { two, one }).Single();
        Assert(StereoGroups.Members(target).Length==2,"Pair grouping");
        var options=new SessionOptions { Password="123456",Mute=true };
        bool muted=false;
        int opened=0;
        using (var stop=new ManualResetEvent(false)) {
            new Thread(() => {
                string line;
                while ((line=Console.ReadLine())!=null && line.StartsWith("VOLUME ")) options.QueueVolume(Int32.Parse(line.Substring(7)),1);
                stop.Set();
            }) { IsBackground=true }.Start();
            var lease=new MuteLease(dir,()=>"test",(id,n)=> { if (n>=0) muted=n!=0; return muted; });
            var session=new Session(target,"02:11:22:33:44:55",options,stop,lease,(kind,fields)=> {
                if (kind=="playing") Assert(muted,"Stereo mute lease");
                Console.WriteLine(kind.ToUpperInvariant()+" "+new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(fields));
                Console.Out.Flush();
            },()=> { opened++; return new Tone(File.ReadAllBytes(Path.Combine(dir,"tone.pcm"))); });
            try { session.Run("PTP"); }
            catch (OperationCanceledException) { Console.WriteLine("STOPPED"); }
            catch (IOException e) { Console.WriteLine("DISCONNECTED "+e.Message); }
            Assert(!muted,"Stereo mute restored");
            Assert(opened <= 1,"Stereo opened multiple captures");
            Console.WriteLine("CAPTURES "+opened);
        }
    }
    private static void StereoDiscovery()
    {
        const string pair="11111111-2222-3333-4444-555555555555";
        Func<string,string,Dictionary<string,string>> txt=(id,model)=>new Dictionary<string,string> {
            {"deviceid",id},{"model",model},{"tsid",pair},{"gid",pair+"+1+"+Guid.NewGuid()},{"gpn","Room"} };
        var a=Discovery.Device("A","192.0.2.1",7000,txt("020001020304","AudioAccessory5,1"));
        var b=Discovery.Device("B","192.0.2.2",7000,txt("020001020305","AudioAccessory5,1"));
        var grouped=StereoGroups.Combine(new List<Dictionary<string,object>> { a,b }).Single();
        Assert(grouped.Str("id")=="stereo:"+pair.ToUpperInvariant(),"Stable native pair identity");
        Assert(StereoGroups.Members(grouped).Length==2,"Both native members retained");
        b["model"]="AudioAccessorySingle5,1";
        Assert(StereoGroups.Members(grouped).Length==2,"Equivalent HomePod model aliases rejected");
        var missing=StereoGroups.Combine(new List<Dictionary<string,object>> { a }).Single();
        try { StereoGroups.Members(missing); throw new Exception("Incomplete pair accepted"); } catch (IOException) { }
        b["model"]="AudioAccessory6,1";
        try { StereoGroups.Members(grouped); throw new Exception("Mismatched models accepted"); } catch (AccessError) { }
        b["model"]="AudioAccessory5,1"; b["stereoId"]=Guid.NewGuid().ToString();
        Assert(StereoGroups.Combine(new List<Dictionary<string,object>> { a,b }).Count==2,"Different pairs merged");
        var normal=txt("020001020306","AudioAccessory5,1"); normal.Remove("tsid");
        var single=Discovery.Device("C","192.0.2.3",7000,normal);
        Assert(single.Str("stereoId")=="","Multi-room gid mistaken for stereo pair");
        normal["tsid"]="not-a-uuid";
        Assert(Discovery.Device("C","192.0.2.3",7000,normal).Str("stereoId")=="","Malformed stereo id accepted");
    }
    private static void Benchmark(string dir, int count)
    {
        var pcm = File.ReadAllBytes(Path.Combine(dir, "tone.pcm"));
        var frame = new byte[Alac.Bytes + 4];
        var packet = new byte[frame.Length + 36];
        var nonce = new byte[12];
        var key = new byte[32];
        using (var cipher = new Aead(key))
        {
            for (int run = -1; run < 5; run++)
            {
                var timer = Stopwatch.StartNew();
                for (int i = 0; i < count; i++)
                {
                    Alac.Encode(pcm, frame);
                    Wire.Little(nonce, 4, (ulong)(((long)run + 1) * count + i));
                    cipher.Packet(true, nonce, packet, 4, 8, frame, 0, frame.Length, packet, 12, packet,
                                  12 + frame.Length);
                }
                timer.Stop();
                if (run >= 0)
                    Console.WriteLine((timer.Elapsed.TotalMilliseconds * 1000 / count)
                                          .ToString("F3", CultureInfo.InvariantCulture));
            }
        }
    }
    [MTAThread]
    private static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = Wire.Utf8;
            switch (args[0])
            {
            case "crypto":
                Crypto();
                break;
            case "dns":
                Dns();
                break;
            case "plist":
                object peer = BinaryPlist.Decode(File.ReadAllBytes(Path.Combine(args[1], "peer.plist")));
                File.WriteAllBytes(Path.Combine(args[1], "roundtrip.plist"), BinaryPlist.Encode(peer));
                break;
            case "mute":
                Mute(args[1]);
                break;
            case "capture":
                using (var input = new Capture())
                {
                    Thread.Sleep(40);
                    Assert(input.Read(new byte[65536]) % 4 == 0, "PCM alignment");
                }
                break;
            case "stream":
                Stream(args);
                break;
            case "stereo":
                Stereo(args);
                break;
            case "stereo-discovery":
                StereoDiscovery();
                break;
            case "benchmark":
                Benchmark(args[1], Int32.Parse(args[2]));
                break;
            default:
                throw new ArgumentException("Unknown test");
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}
