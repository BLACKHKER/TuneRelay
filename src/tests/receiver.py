# SPDX-License-Identifier: GPL-3.0-only
# Copyright (C) 2026 blackhker and contributors

"""Independent loopback AirPlay receiver for the release tests."""
import argparse
import contextlib
import ctypes as ct
import hashlib
import hmac
import math
import os
from pathlib import Path
import plistlib
import queue
import socket
import struct
import threading

parser = argparse.ArgumentParser(add_help=False)
parser.add_argument("--app", required=True, type=Path)
args, remaining = parser.parse_known_args()
DLL = ct.WinDLL(str((args.app / "engine/TuneRelay.Native.dll").resolve()))
PTR = ct.c_void_p
UINT = ct.c_uint32
FRAMES, RATE = 352, 44100

N = int("""
FFFFFFFF FFFFFFFF C90FDAA2 2168C234 C4C6628B 80DC1CD1
29024E08 8A67CC74 020BBEA6 3B139B22 514A0879 8E3404DD
EF9519B3 CD3A431B 302B0A6D F25F1437 4FE1356D 6D51C245
E485B576 625E7EC6 F44C42E9 A637ED6B 0BFF5CB6 F406B7ED
EE386BFB 5A899FA5 AE9F2411 7C4B1FE6 49286651 ECE45B3D
C2007CB8 A163BF05 98DA4836 1C55D39A 69163FA8 FD24CF5F
83655D23 DCA3AD96 1C62F356 208552BB 9ED52907 7096966D
670C354E 4ABC9804 F1746C08 CA18217C 32905E46 2E36CE3B
E39E772C 180E8603 9B2783A2 EC07A28F B5C55DF0 6F4C52C9
DE2BCBF6 95581718 3995497C EA956AE5 15D22618 98FA0510
15728E5A 8AAAC42D AD33170D 04507A33 A85521AB DF1CBA64
ECFB8504 58DBEF0A 8AEA7157 5D060C7D B3970F85 A6E1E4C7
ABF5AE8C DB0933D7 1E8C94E0 4A25619D CEE3D226 1AD2EE6B
F12FFA06 D98A0864 D8760273 3EC86A64 521F2B18 177B200C
BBE11757 7A615D6C 770988C0 BAD946E2 08E24FA0 74E5AB31
43DB5BFC E0FD108E 4B82D120 A93AD2CA FFFFFFFF FFFFFFFF
""".replace(" ", "").replace("\n", ""), 16)


def hkdf(secret, salt, label):
    extract = hmac.digest(salt.encode(), secret, "sha512")
    return hmac.digest(extract, label.encode() + b"\x01", "sha512")[:32]


def tlv(items):
    out = bytearray()
    for kind, data in items:
        for pos in range(0, len(data), 255):
            part = data[pos:pos + 255]
            out.extend(bytes((kind, len(part))) + part)
    return bytes(out)


def decode_tlv(data):
    items, pos = {}, 0
    while pos < len(data):
        if pos + 2 > len(data):
            raise ValueError("配对响应缺少 TLV 头")
        kind, length = data[pos:pos + 2]
        pos += 2
        if pos + length > len(data):
            raise ValueError("配对响应不完整")
        items[kind] = items.get(kind, b"") + data[pos:pos + length]
        pos += length
    return items


def native(name, result, *arguments):
    fn = getattr(DLL, name)
    fn.argtypes = arguments
    fn.restype = result
    return fn


_key = native("AeadKey", ct.c_int32, PTR, ct.POINTER(PTR))
_free = native("AeadFree", None, PTR)
_packet = native("AeadPacket", ct.c_int32, PTR, ct.c_int, PTR, PTR, UINT, PTR, UINT, PTR, PTR)


def check(result, operation):
    if result < 0:
        raise OSError(f"{operation}失败 (0x{result & 0xffffffff:08X})")


class Aead:
    def __init__(self, key):
        if len(key) != 32:
            raise ValueError("ChaCha20 密钥长度错误")
        self.handle = PTR()
        check(_key(key, ct.byref(self.handle)), "初始化 Windows 加密服务")

    def close(self):
        if self.handle:
            _free(self.handle)
            self.handle = None

    def crypt(self, nonce, aad, data, tag=None):
        if not self.handle or len(nonce) != 12 or (tag is not None and len(tag) != 16):
            raise ValueError("加密帧格式错误")
        output = ct.create_string_buffer(max(1, len(data)))
        mac = ct.create_string_buffer(tag or bytes(16), 16)
        result = _packet(self.handle, int(tag is None), nonce, aad or None, len(aad), data,
                         len(data), output, mac)
        check(result, "音频加密" if tag is None else "校验接收数据")
        return output.raw[:len(data)] + (mac.raw if tag is None else b"")


HOST = "127.0.0.2"
DEVICE = "02:00:01:02:03:04"
TARGET = dict(name="Loopback", host=HOST, id="020001020304")
TONE = b"".join(struct.pack("<hh", int(4000 * math.sin(i / 15)), int(-2500 * math.sin(i / 15)))
                for i in range(FRAMES))


def digest(*parts):
    return hashlib.sha512(b"".join(parts)).digest()


def integer(n):
    return n.to_bytes((n.bit_length() + 7) // 8, "big")


class PeerWire:
    """Independent RTSP framing on the receiving side, including fragmented control messages."""
    def __init__(self, sock):
        self.sock = sock
        sock.settimeout(8)
        self.file = sock.makefile("rb")
        self.buf = bytearray()
        self.rx = self.tx = None
        self.read_count = self.write_count = 0

    def set_keys(self, shared, channel):
        read, write = ("Read", "Write") if channel == "Events" else ("Write", "Read")
        self.rx = Aead(hkdf(shared, channel+"-Salt", channel+"-"+read+"-Encryption-Key"))
        self.tx = Aead(hkdf(shared, channel+"-Salt", channel+"-"+write+"-Encryption-Key"))

    def fill(self):
        prefix = self.file.read(2)
        if len(prefix) != 2:
            raise EOFError()
        size = int.from_bytes(prefix, "little")
        assert 0 < size <= 1024
        data = self.file.read(size)
        tag = self.file.read(16)
        self.buf.extend(self.rx.crypt(bytes(4) + self.read_count.to_bytes(8, "little"), prefix, data, tag))
        self.read_count += 1

    def read(self):
        if self.rx:
            while b"\r\n\r\n" not in self.buf:
                self.fill()
            head, _, rest = self.buf.partition(b"\r\n\r\n")
            self.buf = bytearray(rest)
        else:
            lines = []
            while True:
                line = self.file.readline(16384)
                if not line:
                    raise EOFError()
                if line == b"\r\n":
                    break
                lines.append(line.rstrip(b"\r\n"))
            head = b"\r\n".join(lines)
        lines = head.decode("ascii").split("\r\n")
        fields = dict(line.split(": ", 1) for line in lines[1:])
        length = int(fields.get("Content-Length", 0))
        if self.rx:
            while len(self.buf) < length:
                self.fill()
            data = bytes(self.buf[:length])
            del self.buf[:length]
        else:
            data = self.file.read(length)
        return lines[0], fields, data

    def send(self, head, payload=b""):
        msg = (head + "\r\n\r\n").encode("ascii") + payload
        if not self.tx:
            self.sock.sendall(msg)
            return
        for start in range(0, len(msg), 173):
            data = msg[start:start+173]
            prefix = len(data).to_bytes(2, "little")
            nonce = bytes(4) + self.write_count.to_bytes(8, "little")
            self.sock.sendall(prefix + self.tx.crypt(nonce, prefix, data))
            self.write_count += 1

    def reply(self, cseq, data=b"", code=200):
        reason = "OK" if code == 200 else "Rejected"
        self.send("RTSP/1.0 " + str(code) + " " + reason + "\r\nCSeq: " + cseq + "\r\nContent-Length: "+str(len(data)), data)

    def close(self):
        self.file.close()
        self.sock.close()
        if self.rx:
            self.rx.close()
            self.tx.close()


class Receiver:
    def __init__(self, mode, listener=None, password="123456", volume_read="parameter", volume_write=True,
                 host=HOST, device=DEVICE, reject_stream=False, ptp_enabled=True, control_timeout=8,
                 latency_min=11025, latency_max=88200):
        self.host, self.device = host, device
        self.reject_stream, self.ptp_enabled = reject_stream, ptp_enabled
        self.control_timeout = control_timeout
        self.latency_min, self.latency_max = latency_min, latency_max
        self.setup = {}
        self.peers = None
        self.mode = mode
        self.password = password
        self.volume_read = volume_read
        self.volume_write = volume_write
        self.volume = -18.0
        self.volume_sets = []
        self.volume_limit = 100
        self.stack = contextlib.ExitStack()
        self.main = listener if listener is not None else self.bind(True)
        self.events = self.bind(True)
        self.audio = self.bind(False)
        self.rtcp = self.bind(False)
        self.timing = self.bind(False)
        self.errors = queue.Queue()
        self.recorded = self.feedback = self.torn_down = self.event_ack = False
        self.phase1 = threading.Event()
        self.peer = None
        self.stream = {}
        self.session = threading.Thread(target=self.control, daemon=True)
        self.session.start()

    def bind(self, tcp):
        sock = self.stack.enter_context(socket.socket(socket.AF_INET, socket.SOCK_STREAM if tcp else socket.SOCK_DGRAM))
        sock.bind((self.host, 0))
        sock.settimeout(8)
        if tcp:
            sock.listen(1)
        return sock

    def control(self):
        try:
            wire = PeerWire(self.main.accept()[0])
            wire.sock.settimeout(self.control_timeout)
            self.stack.callback(wire.close)
            salt = bytes.fromhex("bee6ed1f93308479ebff1623c97cd42a")
            # Calculate the accessory's SRP verifier and ephemeral public key independently.
            x = int.from_bytes(digest(salt, digest(b"Pair-Setup:"+self.password.encode())), "big")
            v = pow(5, x, N)
            b = int.from_bytes(os.urandom(32), "big")
            k = int.from_bytes(digest(integer(N), (5).to_bytes(384, "big")), "big")
            B = (k * v + pow(5, b, N)) % N
            while True:
                line, headers, data = wire.read()
                method, path, _ = line.split()
                payload, shared = b"", None
                if path == "/info":
                    details = dict(deviceID=self.device, name="Loopback", model="AudioAccessory5,1")
                    if self.volume_read == "info":
                        details["initialVolume"] = self.volume
                    elif self.volume_read == "malformed":
                        details["initialVolume"] = "unknown"
                    payload = plistlib.dumps(details, fmt=plistlib.FMT_BINARY)
                    if self.volume_read == "brokenplist" and self.recorded:
                        payload = b"bplist00broken"
                elif method == "GET_PARAMETER":
                    assert data == b"volume\r\n" and headers["Content-Type"] == "text/parameters"
                    if self.volume_read != "parameter":
                        if self.volume_read == "malformed":
                            wire.reply(headers["CSeq"], b"volume: NaN\r\n")
                            continue
                        wire.reply(headers["CSeq"], code=405)
                        continue
                    payload = ("\r\nvolume: %.6f\r\n" % self.volume).encode("ascii")
                elif method == "SET_PARAMETER":
                    assert headers["Content-Type"] == "text/parameters"
                    assert data.startswith(b"volume: ")
                    value = float(data.decode("ascii").split(":", 1)[1])
                    assert value == -144.0 or -30.0 <= value <= 0.0
                    if not self.volume_write:
                        wire.reply(headers["CSeq"], code=403)
                        continue
                    self.volume_sets.append(value)
                    self.volume = min(value, -30.0 + self.volume_limit * 0.3)
                elif path == "/pair-setup":
                    item = decode_tlv(data)
                    assert headers["X-Apple-HKP"] == "4"
                    if item[6] == b"\1":
                        assert item[0x13] == b"\x10"
                        payload = tlv([(6,b"\2"),(2,salt),(3,integer(B))])
                    else:
                        A = int.from_bytes(item[3], "big")
                        u = int.from_bytes(digest(A.to_bytes(384,"big"), B.to_bytes(384,"big")), "big")
                        shared = digest(integer(pow((A * pow(v,u,N)) % N,b,N)))
                        salt_group = bytes(a^g for a,g in zip(digest(integer(N)),digest(b"\5")))
                        proof = digest(salt_group, digest(b"Pair-Setup"), salt, item[3], integer(B), shared)
                        assert hmac.compare_digest(proof, item[4])
                        payload = tlv([(6,b"\4"),(4,digest(item[3],proof,shared))])
                        self.secret = shared
                elif method == "SETUP":
                    setup = plistlib.loads(data)
                    if "streams" not in setup:
                        self.setup = setup
                        assert setup["timingProtocol"] == self.mode
                        self.peer = wire.sock.getpeername()[0]
                        if self.mode == "NTP":
                            request = b"\x80\xd2\x00\x07" + bytes(20) + b"12345678"
                            self.timing.sendto(request,(self.peer,setup["timingPort"]))
                            response, _ = self.timing.recvfrom(128)
                            assert len(response) == 32 and response[8:16] == b"12345678"
                        payload = plistlib.dumps(dict(eventPort=self.events.getsockname()[1]),
                                                 fmt=plistlib.FMT_BINARY)
                    else:
                        if self.reject_stream:
                            wire.reply(headers["CSeq"],code=500)
                            continue
                        self.stream = setup["streams"][0]
                        assert self.stream["ct"] == 2 and self.stream["type"] == 96
                        assert self.stream["audioFormat"] == 0x40000 and self.stream["spf"] == FRAMES
                        payload = plistlib.dumps(dict(streams=[dict(dataPort=self.audio.getsockname()[1],
                            controlPort=self.rtcp.getsockname()[1], latencyMin=self.latency_min,
                            latencyMax=self.latency_max)]),fmt=plistlib.FMT_BINARY)
                elif method == "RECORD":
                    self.recorded = True
                elif method == "SETPEERSX":
                    self.peers = plistlib.loads(data)
                    if not self.ptp_enabled:
                        wire.reply(headers["CSeq"])
                        continue
                    p = bytearray(44)
                    p[:4] = bytes.fromhex("1102002c")
                    p[20:32] = struct.pack(">QHH", 45, 1, 13)
                    self.timing.sendto(p, (self.peer,319))
                elif path == "/feedback":
                    self.feedback = True
                elif method == "TEARDOWN":
                    self.torn_down = True
                wire.reply(headers["CSeq"],payload)
                if shared:
                    wire.set_keys(shared,"Control")
                if method == "SETUP" and "streams" not in setup:
                    self.phase1.set()
                if self.torn_down:
                    return
        except BaseException as error:
            self.errors.put(error)

    def push_event(self):
        events = PeerWire(self.events.accept()[0])
        self.stack.callback(events.close)
        events.set_keys(self.secret, "Events")
        body = plistlib.dumps({"type":"updateInfo"}, fmt=plistlib.FMT_BINARY)
        events.send("POST /command RTSP/1.0\r\nCSeq: 11\r\nContent-Length: "+str(len(body)),body)
        line, headers, data = events.read()
        assert line == "RTSP/1.0 200 OK" and headers["CSeq"] == "11" and not data
        self.event_ack = True
        return events

    def check_media(self):
        key = Aead(self.stream["shk"])
        try:
            for _ in range(32):
                wire, _ = self.audio.recvfrom(2048)
                suffix = wire[-8:]
                clear = key.crypt(bytes(4)+suffix,wire[4:12],wire[12:-24],wire[-24:-8])
                bits = int.from_bytes(clear, "big")
                nbits = len(TONE)*8
                assert bits >> (nbits+9) == (1<<20) + 1
                assert bits & 511 == 7<<6
                be = ((bits >> 9) & ((1<<nbits)-1)).to_bytes(len(TONE),"big")
                if any(be):
                    assert struct.pack("<704h",*struct.unpack(">704h",be)) == TONE
                    break
            else:
                raise AssertionError("Only silence received")
            seq = struct.unpack_from(">H",wire,2)[0]
            self.rtcp.sendto(struct.pack(">BBHHH",0x80,0xd5,1,seq,1),
                             (self.peer,self.stream["controlPort"]))
            saw_sync = False
            for _ in range(12):
                data, _ = self.rtcp.recvfrom(2048)
                if data[1] in (0xd4,0xd7):
                    assert len(data) == (20 if self.mode == "NTP" else 28)
                    saw_sync = True
                if data[1] == 0xd6:
                    assert data[4:] == wire and saw_sync
                    return
            raise AssertionError("Missing RTP retransmission")
        finally:
            key.close()
