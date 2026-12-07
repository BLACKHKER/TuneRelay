# SPDX-License-Identifier: GPL-3.0-only
# Copyright (C) 2026 blackhker and contributors

"""Exercise the released C# sender against an independent loopback AirPlay receiver."""
import argparse
import datetime
import plistlib
import queue
from pathlib import Path
import shutil
import socket
import statistics
import subprocess
import sys
import tempfile
import threading
import time
import unittest
import zipfile

from receiver import args, remaining, HOST, Receiver, TONE

SRC = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(SRC))
from build import csc


def build_probe(app, directory):
    for name in ("TuneRelay.Audio.exe", "TuneRelay.Native.dll"):
        shutil.copy2(app / "engine" / name, directory / name)
    probe = directory / "TuneRelay.Audio.Tests.exe"
    csc(probe, [SRC / "tests/AudioProbe.cs"], references=[
        "System.dll", "System.Core.dll", "System.Web.Extensions.dll", directory / "TuneRelay.Audio.exe"
    ], target="exe")
    return probe


def benchmark(app, prior_zip):
    # Compare the same PCM samples and Windows ChaCha20-Poly1305 operation.
    old_code = """
import sys, time
from pathlib import Path
from session import alac_frame
from windows_audio import Aead
pcm = Path(sys.argv[1]).read_bytes()
count = int(sys.argv[2])
cipher = Aead(bytes(32))
for run in range(6):
    start = time.perf_counter()
    for i in range(count):
        nonce = bytes(4) + (run*count+i).to_bytes(8, 'little')
        payload = cipher.crypt(nonce, bytes(8), alac_frame(pcm))
    if run:
        print((time.perf_counter()-start)*1e6/count)
cipher.close()
"""
    with tempfile.TemporaryDirectory() as temp:
        work = Path(temp)
        probe = build_probe(app, work)
        with zipfile.ZipFile(prior_zip) as archive:
            archive.extractall(work / "previous")
        # Historical archives retain their original executable name.
        previous, = (work / "previous/runtime").glob("*.Audio.exe")
        tone = work / "tone.pcm"
        tone.write_bytes(TONE)
        for label, cmd in (
            ("Python", [previous, "-I", "-B", "-c", old_code, tone, "18000"]),
            ("C#", [probe, "benchmark", work, "18000"])
        ):
            result = subprocess.check_output(cmd, encoding="utf-8", timeout=60)
            timings = [float(line) for line in result.splitlines()]
            print(f"{label}: median {statistics.median(timings):.3f} us/frame, five 18,000-frame runs.")


class AudioTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.temp.cleanup)
        cls.work = Path(cls.temp.name)
        cls.probe = build_probe(args.app.resolve(), cls.work)
        (cls.work / "tone.pcm").write_bytes(TONE)

    def unit(self, name):
        subprocess.run([self.probe, name, self.work], check=True, timeout=12)

    def test_rfc8439(self):
        self.unit("crypto")

    def test_dns_compression(self):
        self.unit("dns")

    def test_timing_peer_property_list(self):
        peer = {"ClockID": 2**64-17, "offset": -53, "rate": -0.125, "name": "起居室",
                "timestamp": datetime.datetime(2025, 1, 1, 0, 0, 0, 125000), "addresses": ["192.0.2.1"]}
        (self.work / "peer.plist").write_bytes(plistlib.dumps(peer, fmt=plistlib.FMT_BINARY))
        self.unit("plist")
        self.assertEqual(plistlib.loads((self.work / "roundtrip.plist").read_bytes()), peer)

    def test_mute_ownership_and_device_change(self):
        self.unit("mute")

    def test_real_capture_opens(self):
        self.unit("capture")

    def transmit(self, mode, drop):
        receiver = Receiver(mode)
        self.addCleanup(receiver.stack.close)
        port = receiver.main.getsockname()[1]
        with subprocess.Popen([self.probe, "stream", mode, HOST, str(port), self.work],
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                              encoding="utf-8", errors="replace", creationflags=subprocess.CREATE_NO_WINDOW) as proc:
            lines = queue.Queue()
            output = []

            def read():
                for line in proc.stdout:
                    output.append(line)
                    lines.put(line.strip())
                lines.put(None)

            reader = threading.Thread(target=read, daemon=True)
            reader.start()
            try:
                self.assertEqual(lines.get(timeout=15), "PLAYING", "".join(output))
                self.assertTrue(receiver.recorded)
                events = receiver.push_event()
                receiver.check_media()
                if drop:
                    events.sock.shutdown(socket.SHUT_RDWR)
                else:
                    deadline = time.monotonic() + 5
                    while not receiver.feedback and time.monotonic() < deadline:
                        time.sleep(.03)
                    self.assertTrue(receiver.feedback)
                    proc.stdin.write("stop\n")
                    proc.stdin.flush()
                status = proc.wait(8)
                reader.join(2)
                self.assertEqual(status, 0, "".join(output))
                self.assertIn("DISCONNECTED" if drop else "STOPPED", "".join(output))
                self.assertTrue(receiver.torn_down and receiver.event_ack)
                if not receiver.errors.empty():
                    raise receiver.errors.get()
            finally:
                if proc.poll() is None:
                    proc.kill()
                    proc.wait(5)

    def test_ntp_playback_and_disconnect(self):
        self.transmit("NTP", False)

    def test_ptp_playback_and_connection_loss(self):
        self.transmit("PTP", True)


if __name__ == "__main__":
    options = argparse.ArgumentParser(add_help=False)
    options.add_argument("--benchmark-against", type=Path)
    bench, tests = options.parse_known_args(remaining)
    if bench.benchmark_against:
        benchmark(args.app.resolve(), bench.benchmark_against)
    else:
        unittest.main(argv=[sys.argv[0], *tests], verbosity=2)
