# SPDX-License-Identifier: GPL-3.0-only
# Copyright (C) 2026 blackhker and contributors

"""Test the packaged engine against a receiver that independently owns its volume."""
import json
import queue
import subprocess
import tempfile
import threading
import time
import unittest

from receiver import args, Receiver, TARGET


class VolumeTests(unittest.TestCase):
    def exercise(self, read="parameter", writable=True):
        readable = read in ("parameter", "info")
        receiver = Receiver("NTP", password="3939", volume_read=read, volume_write=writable)
        self.addCleanup(receiver.stack.close)
        with tempfile.TemporaryDirectory() as temp:
            proc = subprocess.Popen([str((args.app / "engine/TuneRelay.Audio.exe").resolve()), "--state-dir", temp],
                                    stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                    encoding="utf-8", creationflags=subprocess.CREATE_NO_WINDOW)
            output = queue.Queue()
            history = []

            def collect():
                for line in proc.stdout:
                    item = json.loads(line)
                    history.append(item)
                    output.put(item)
            reader = threading.Thread(target=collect, daemon=True)
            reader.start()

            def send(**command):
                proc.stdin.write(json.dumps(command) + "\n")
                proc.stdin.flush()

            def wait(check, seconds=10):
                until = time.monotonic() + seconds
                while time.monotonic() < until:
                    if not receiver.errors.empty():
                        raise receiver.errors.get()
                    try:
                        message = output.get(timeout=.1)
                    except queue.Empty:
                        continue
                    if check(message):
                        return message
                self.fail("Missing engine event: " + repr(history))

            def volume(request, percent, confirmed=True):
                event = wait(lambda m: m.get("event") == "volume" and m.get("request") == request)
                self.assertEqual(event["percent"], percent)
                self.assertEqual(event["confirmed"], confirmed)
                self.assertEqual(event["serial"], 7)
                return event

            try:
                wait(lambda m: m.get("event") == "ready")
                target = dict(TARGET, port=receiver.main.getsockname()[1])
                send(cmd="start", serial=7, target=target, rediscover=False, mute=False, clock="NTP", password="")
                wait(lambda m: m.get("event") == "playing")
                receiver.push_event()
                volume(0, 40 if readable else None, readable)
                self.assertEqual(receiver.volume_sets, [], "Connecting must preserve the receiver's volume")

                if readable:
                    receiver.volume = -12.0
                    volume(0, 60)

                send(cmd="volume", serial=6, request=99, percent=100)
                for invalid in (-1, 101):
                    send(cmd="volume", serial=7, request=99, percent=invalid)
                    wait(lambda m: m.get("event") == "notice")

                for request, percent in enumerate((0, 50, 100), 1):
                    send(cmd="volume", serial=7, request=request, percent=percent)
                    actual = percent if writable else (60 if readable else None)
                    event = volume(request, actual, readable)
                    if not writable:
                        self.assertTrue(event["message"])
                self.assertEqual(receiver.volume_sets, [-144.0, -15.0, 0.0] if writable else [])

                if writable and readable:
                    receiver.volume_limit = 60
                    send(cmd="volume", serial=7, request=4, percent=80)
                    volume(4, 60)
                send(cmd="stop")
                wait(lambda m: m.get("event") == "ended")
                self.assertTrue(receiver.torn_down)
                send(cmd="shutdown")
                self.assertEqual(proc.wait(8), 0)
            finally:
                if proc.poll() is None:
                    proc.kill()
                    proc.wait(5)
                reader.join(2)
                proc.stdin.close()
                proc.stdout.close()

    def test_read_write_and_external_changes(self):
        self.exercise()

    def test_info_fallback(self):
        self.exercise("info")

    def test_missing_readback_is_not_reported_as_current(self):
        self.exercise("none")

    def test_rejected_change_preserves_playback(self):
        self.exercise(writable=False)

    def test_invalid_volume_is_not_reported_as_current(self):
        self.exercise("malformed")

    def test_malformed_optional_info_preserves_playback(self):
        self.exercise("brokenplist")


if __name__ == "__main__":
    unittest.main(verbosity=2, argv=[__file__])
