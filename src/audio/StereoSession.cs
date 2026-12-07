// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using static TuneRelay.Audio.Wire;

namespace TuneRelay.Audio
{
    // One native HomePod pair: two encrypted receivers, one capture, RTP timeline and PTP clock.
    internal sealed class StereoSession
    {
        private sealed class Member : IDisposable
        {
            internal Dictionary<string,object> Target, TimingPeer;
            internal IPAddress Peer;
            internal Control Control;
            internal Events Events;
            internal Socket Audio, Rtcp;
            internal Aead Cipher;
            internal byte[] Secret;
            internal string Uri;
            internal bool Established;
            internal uint Latency, MaximumLatency;
            internal MediaLink Link;
            public void Dispose()
            {
                try {
                    if (Established) {
                        Control.Socket.ReceiveTimeout=800;
                        Control.Socket.SendTimeout=800;
                        Control.Request("TEARDOWN",Uri);
                    }
                } catch (Exception e) { Host.Log("立体声 TEARDOWN: "+e.Message); }
                finally {
                    foreach (var resource in new IDisposable[] { Events,Cipher,Audio,Rtcp,Control }) {
                        try { resource?.Dispose(); } catch (Exception e) { Host.Log("立体声资源释放："+e.Message); }
                    }
                    if (Secret != null) Array.Clear(Secret,0,Secret.Length);
                }
            }
        }
        private readonly Dictionary<string,object> target;
        private readonly string sender;
        private readonly SessionOptions options;
        private readonly WaitHandle stop;
        private readonly MuteLease lease;
        private readonly Action<string,Dictionary<string,object>> report;
        private readonly Func<IAudioSource> open;
        private Exception failure;
        internal StereoSession(Dictionary<string,object> target,string sender,SessionOptions options,WaitHandle stop,
            MuteLease lease,Action<string,Dictionary<string,object>> report,Func<IAudioSource> open)
        { this.target=target; this.sender=sender; this.options=options; this.stop=stop; this.lease=lease; this.report=report; this.open=open; }
        private void Fail(Exception error) { Interlocked.CompareExchange(ref failure,error,null); }
        private void Check()
        {
            if (stop.WaitOne(0)) throw new OperationCanceledException();
            if (Volatile.Read(ref failure) != null) throw Volatile.Read(ref failure);
        }
        private void Phase(string text) { Check(); report("phase",Map("message",text)); }
        private void Feedback(List<Member> members,ManualResetEvent end)
        {
            try {
                var volumes=members.Select(m => new SpeakerVolume(m.Control,m.Uri)).ToArray();
                double feedback=Seconds+2, poll=0;
                int acknowledged=0;
                while (!end.WaitOne(100)) {
                    if (Seconds >= feedback) {
                        foreach (var m in members) { if (end.WaitOne(0)) return; m.Control.Request("POST","/feedback"); }
                        feedback=Seconds+2;
                    }
                    int percent, request;
                    bool changing=options.TakeVolume(out percent,out request), accepted=true;
                    if (changing) {
                        foreach (var volume in volumes) { if (end.WaitOne(0)) return; accepted=volume.Set(percent) && accepted; }
                        acknowledged=request;
                    }
                    if (changing || Seconds >= poll) {
                        var readings=new List<int?>();
                        foreach (var volume in volumes) { if (end.WaitOne(0)) return; readings.Add(volume.Read()); }
                        bool confirmed=readings.All(v => v.HasValue) && readings.Distinct().Count()==1;
                        object actual=confirmed ? (object)readings[0].Value : null;
                        report("volume",Map("percent",actual,"confirmed",confirmed,"request",acknowledged,
                            "message",!accepted ? "部分音箱拒绝音量调整，请重试" : confirmed ? "" : "组合音量未一致确认，可拖动滑块统一调整"));
                        poll=Seconds+2;
                    }
                }
            } catch (Exception error) { if (!end.WaitOne(0)) Fail(error); }
        }
        internal void Run()
        {
            var targets=StereoGroups.Members(target);
            var members=new List<Member>();
            string uuid=Guid.NewGuid().ToString().ToUpperInvariant();
            uint session=(BitConverter.ToUInt32(Bytes(4),0)%0x7fffffff)+1;
            ushort seq=BitConverter.ToUInt16(Bytes(2),0);
            uint timestamp=BitConverter.ToUInt32(Bytes(4),0);
            ulong clockId=Convert.ToUInt64(sender.Replace(":","")+"0001",16);
            Timing timing=null;
            Thread feedback=null;
            using (var end=new ManualResetEvent(false)) {
                try {
                    IPAddress local=null;
                    foreach (var device in targets) {
                        Phase("正在连接立体声组合 "+(members.Count+1)+"/2");
                        IPAddress ip;
                        if (!IPAddress.TryParse(device.Str("host"),out ip) || ip.AddressFamily != AddressFamily.InterNetwork)
                            throw new AccessError("立体声组合包含无效的 IPv4 地址，请刷新设备列表。");
                        var m=new Member { Target=device, Peer=ip, Uri="rtsp://"+ip+"/"+session };
                        members.Add(m);
                        m.Control=new Control(Tcp(ip,Session.Port(device,"port")),sender,uuid);
                        IPAddress route=((IPEndPoint)m.Control.Socket.LocalEndPoint).Address;
                        if (local != null && !local.Equals(route)) throw new AccessError("两台音箱需要通过同一个局域网接口连接。");
                        local=route;
                        var info=Session.Info(m.Control,401,403,470);
                        m.Secret=Pairing.Run(m.Control,options.Password,Check);
                        if (info.Get("deviceID")==null) info=Session.Info(m.Control,404,405);
                        string id=Id(info.Get("deviceID") ?? info.Get("macAddress"));
                        if (id=="") {
                            bool advertised=Discovery.Find().Where(d => d.Str("stereoId")==target.Str("stereoId"))
                                .SelectMany(d => StereoGroups.Members(d)).Any(d => d.Str("id")==device.Str("id") &&
                                    d.Str("host")==device.Str("host") && Session.Port(d,"port")==Session.Port(device,"port"));
                            if (!advertised) throw new AccessError("无法确认立体声组合成员的设备身份。");
                        } else if (id!=device.Str("id")) throw new AccessError("立体声组合成员的设备身份已变化，请刷新设备列表。");
                    }
                    timing=new Timing("PTP",local,members.Select(m => m.Peer).ToArray(),clockId,true);
                    var own=Map("ID",uuid,"DeviceType",0,"ClockID",clockId,"Addresses",new[] { local.ToString() },
                        "SupportsClockPortMatchingOverride",false);
                    foreach (var m in members) {
                        Phase("正在协商立体声组合的共享时钟");
                        var setup=Map("deviceID",sender,"macAddress",sender,"name","TuneRelay","model","WindowsPC",
                            "sourceVersion",Channel.UserAgent.Split('/')[1],"sessionUUID",uuid,"groupUUID",uuid,
                            "timingProtocol","PTP","isMultiSelectAirPlay",true,"groupContainsGroupLeader",false,
                            "senderSupportsRelay",false,"timingPeerInfo",own,"timingPeerList",new[] { own });
                        var response=m.Control.Plist("SETUP",m.Uri,setup);
                        m.Established=true;
                        m.Events=new Events(m.Peer,Session.Port(response,"eventPort"),m.Secret,Fail);
                        var remote=response.Get("timingPeerInfo") as Dictionary<string,object>;
                        m.TimingPeer=remote != null && remote.Str("ID") != "" ? new Dictionary<string,object>(remote) :
                            Map("ID",m.Target.Str("id"),"Addresses",new[] { m.Peer.ToString() });
                        if (m.TimingPeer.Get("Addresses")==null) m.TimingPeer["Addresses"]=new[] { m.Peer.ToString() };
                        m.Control.Request("RECORD",m.Uri,null,null,new Dictionary<string,string> {
                            {"Range","npt=0-"},{"RTP-Info","seq="+seq+";rtptime="+timestamp} });
                        m.Audio=Udp(local); m.Rtcp=Udp(local);
                        byte[] key=Slice(m.Secret,0,32);
                        var stream=Map("type",96,"ct",2,"sr",Alac.Rate,"spf",Alac.Frames,"audioFormat",0x40000,
                            "audioMode","default","isMedia",true,"shk",key,"latencyMin",11025,"latencyMax",88200,
                            "supportsDynamicStreamID",false,"streamConnectionID",session,
                            "controlPort",((IPEndPoint)m.Rtcp.LocalEndPoint).Port);
                        var negotiated=m.Control.Plist("SETUP",m.Uri,Map("streams",new[] { stream }));
                        var media=(Dictionary<string,object>)((object[])negotiated["streams"])[0];
                        m.Audio.Connect(new IPEndPoint(m.Peer,Session.Port(media,"dataPort")));
                        int minimum=Convert.ToInt32(media.Get("latencyMin") ?? 11025);
                        int maximum=Convert.ToInt32(media.Get("latencyMax") ?? 88200);
                        if (minimum < 0 || maximum < Math.Max(minimum,Alac.Frames)) throw new IOException("音箱返回了无效的播放缓冲范围。");
                        m.Latency=(uint)Math.Max(Alac.Frames,minimum);
                        m.MaximumLatency=(uint)Math.Min(4*Alac.Rate,maximum);
                        m.Cipher=new Aead(key);
                        m.Link=new MediaLink(m.Cipher,m.Audio,m.Rtcp,new IPEndPoint(m.Peer,Session.Port(media,"controlPort")),session);
                    }
                    uint commonLatency=members.Max(m => m.Latency);
                    if (commonLatency > members.Min(m => m.MaximumLatency))
                        throw new IOException("两台音箱没有共同的播放缓冲范围，无法同步立体声组合。");
                    var peers=new List<object> { own };
                    peers.AddRange(members.Select(m => (object)m.TimingPeer));
                    string[] addresses=new[] { local.ToString() }.Concat(members.Select(m => m.Peer.ToString())).ToArray();
                    foreach (var m in members) {
                        m.Control.Plist("SETPEERS",m.Uri,addresses,400,404,405,451,501);
                        m.Control.Plist("SETPEERSX","/peer-list-changed-x",peers,400,404,405,451,501);
                    }
                    double deadline=Seconds+8;
                    while (!timing.Ready.WaitOne(50)) {
                        Check();
                        if (timing.Problem!=null) throw timing.Problem;
                        if (Seconds>=deadline) throw new IOException("立体声组合的两台音箱未同时确认 PTP 时钟，请检查 UDP 319/320 和家庭配对。");
                    }
                    Check();
                    Phase("正在启动立体声投放");
                    foreach (var m in members) m.Control.Socket.ReceiveTimeout=4000;
                    feedback=new Thread(() => Feedback(members,end)) { IsBackground=true, Name="Stereo control" };
                    feedback.Start();
                    using (var capture=open()) {
                        string muteError=null;
                        new Media().Play(capture,timing,members.Select(m => m.Link).ToArray(),seq,timestamp,
                            commonLatency,stop,Check,() => {
                                try { lease.Follow(options.Mute); muteError=null; }
                                catch (IOException e) { if (muteError!=e.Message) report("notice",Map("message",e.Message)); muteError=e.Message; }
                            },() => report("playing",Map("id",target.Str("id"),"name",target.Str("name"),
                                "host",target.Str("host"),"mode","PTP","stereo",true,"target",target)));
                    }
                } finally {
                    end.Set();
                    if (feedback!=null && !feedback.Join(9000)) {
                        foreach (var m in members) m.Control?.Socket.Dispose();
                        feedback.Join();
                    }
                    try {
                        try { lease.Restore(); }
                        catch (IOException e) { report("notice",Map("message","恢复本机声音失败："+e.Message)); }
                    } finally {
                        foreach (var m in members.AsEnumerable().Reverse()) {
                            try { m.Dispose(); } catch (Exception e) { Host.Log("立体声清理："+e.Message); }
                        }
                        timing?.Dispose();
                    }
                }
            }
        }
    }
}
