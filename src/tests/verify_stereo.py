# SPDX-License-Identifier: GPL-3.0-only
# Copyright (C) 2026 blackhker and contributors
"""Two independent encrypted receivers test a native pair, without claiming hardware certification."""
import json
from contextlib import contextmanager
import socket
import struct
import subprocess
import tempfile
import threading
import time
import unittest
from pathlib import Path

from receiver import args, Receiver, TONE, Aead
from verify_audio import build_probe

@contextmanager
def receiver(*arguments, **options):
    options.setdefault('control_timeout', 20)
    value = Receiver(*arguments, **options)
    try:
        yield value
    finally:
        value.stack.close()

class StereoTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.temp.cleanup)
        cls.work = Path(cls.temp.name)
        cls.probe = build_probe(args.app.resolve(), cls.work)
        (cls.work / 'tone.pcm').write_bytes(TONE)

    def wait_for(self, check, output, seconds=12):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            if check():
                return
            time.sleep(.03)
        self.fail('Timed out: ' + '\n'.join(output))

    def launch(self, first, second):
        process = subprocess.Popen([str(self.probe), 'stereo', str(self.work),
            str(first.main.getsockname()[1]), str(second.main.getsockname()[1])],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding='utf-8')
        def close():
            if process.poll() is None:
                process.kill()
            process.wait(5)
            for stream in (process.stdin, process.stdout, process.stderr):
                stream.close()
        self.addCleanup(close)
        output = []
        threading.Thread(target=lambda: output.extend(iter(process.stdout.readline, '')), daemon=True).start()
        return process, output

    def finish(self, process, output):
        self.assertEqual(process.wait(18), 0, process.stderr.read())
        self.wait_for(lambda: any('CAPTURES' in x for x in output), output)

    def test_discovery_and_membership_validation(self):
        subprocess.run([str(self.probe), 'stereo-discovery'], check=True, timeout=10)

    def receive(self, receiver):
        with_key = Aead(receiver.stream['shk'])
        try:
            for _ in range(64):
                packet, _ = receiver.audio.recvfrom(2048)
                clear = with_key.crypt(bytes(4)+packet[-8:], packet[4:12], packet[12:-24], packet[-24:-8])
                bits = int.from_bytes(clear, 'big')
                be = ((bits >> 9) & ((1 << (len(TONE)*8))-1)).to_bytes(len(TONE), 'big')
                pcm = struct.pack('<704h', *struct.unpack('>704h', be))
                if any(pcm):
                    self.assertEqual(pcm, TONE)  # Both L/R channels remain intact at both receivers.
                    return packet, clear
            self.fail('Only silence received')
        finally:
            with_key.close()

    def play_pair(self, drop):
        with receiver('PTP') as first, receiver('PTP', host='127.0.0.3', device='02:00:01:02:03:05') as second:
            process, output = self.launch(first, second)
            self.wait_for(lambda: first.phase1.is_set() and second.phase1.is_set(), output)
            event = first.push_event()
            second.push_event()
            self.wait_for(lambda: any(x.startswith('PLAYING ') for x in output), output)
            self.assertEqual(first.setup['groupUUID'], second.setup['groupUUID'])
            self.assertEqual(first.setup['timingPeerInfo'], second.setup['timingPeerInfo'])
            self.assertEqual(first.peers, second.peers)
            self.assertEqual(len(first.peers), 3)
            packet_a, clear_a = self.receive(first)
            packet_b, clear_b = self.receive(second)
            self.assertEqual(packet_a[:12], packet_b[:12])  # sequence, RTP timestamp and stream id
            self.assertEqual(packet_a[-8:], packet_b[-8:])
            self.assertEqual(clear_a, clear_b)
            self.assertNotEqual(first.stream['shk'], second.stream['shk'])
            first.check_media()
            second.check_media()
            process.stdin.write('VOLUME 65\n')
            process.stdin.flush()
            self.wait_for(lambda: first.volume_sets and second.volume_sets and any(
                x.startswith('VOLUME ') and json.loads(x[7:]).get('percent') == 65 and
                json.loads(x[7:]).get('confirmed') for x in output), output)
            if drop:
                event.sock.shutdown(socket.SHUT_RDWR)
            else:
                process.stdin.write('STOP\n')
                process.stdin.flush()
            self.finish(process, output)
            self.assertIn('CAPTURES 1', ''.join(output))
            self.assertTrue(first.torn_down and second.torn_down)
            self.assertTrue(any(x.startswith('DISCONNECTED' if drop else 'STOPPED') for x in output))
            for member in (first, second):
                if not member.errors.empty():
                    raise member.errors.get()

    def test_shared_audio_clock_volume_and_normal_stop(self):
        self.play_pair(False)

    def test_one_member_loss_stops_both(self):
        self.play_pair(True)

    def test_second_member_rejects_setup_no_partial_playback(self):
        with receiver('PTP') as first, receiver('PTP', host='127.0.0.3', device='02:00:01:02:03:05', reject_stream=True) as second:
            process, output = self.launch(first, second)
            self.finish(process, output)
            self.assertFalse(any(x.startswith('PLAYING ') for x in output))
            self.assertIn('CAPTURES 0', ''.join(output))
            self.assertTrue(first.torn_down and second.torn_down)

    def test_both_clocks_required_before_capture_or_playback(self):
        with receiver('PTP') as first, receiver('PTP', host='127.0.0.3', device='02:00:01:02:03:05', ptp_enabled=False) as second:
            process, output = self.launch(first, second)
            self.finish(process, output)
            self.assertFalse(any(x.startswith('PLAYING ') for x in output))
            self.assertIn('CAPTURES 0', ''.join(output))
            self.assertTrue(first.torn_down and second.torn_down)

    def test_incompatible_buffer_ranges_do_not_start_playback(self):
        with receiver('PTP', latency_min=44100) as first, receiver('PTP', host='127.0.0.3',
                device='02:00:01:02:03:05', latency_max=22050) as second:
            process, output = self.launch(first, second)
            self.finish(process, output)
            self.assertFalse(any(x.startswith('PLAYING ') for x in output))
            self.assertIn('CAPTURES 0', ''.join(output))
            self.assertTrue(first.torn_down and second.torn_down)


if __name__ == '__main__':
    unittest.main(verbosity=2, argv=['verify_stereo'])
