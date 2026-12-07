# SPDX-License-Identifier: GPL-3.0-only
# Copyright (C) 2026 blackhker and contributors

"""Exercise the packaged desktop EXE, its private runtime and reconnect timer in an isolated profile."""
import contextlib
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time

from receiver import args, DEVICE, HOST, Receiver, TARGET


def wait_for(check, description, receiver=None, process=None, seconds=18):
    deadline = time.monotonic()+seconds
    while time.monotonic() < deadline:
        if receiver and not receiver.errors.empty():
            raise receiver.errors.get()
        if process and process.poll() is not None:
            raise RuntimeError(f"Desktop exited early ({process.returncode})")
        if check():
            return
        time.sleep(.06)
    raise TimeoutError(description)


def run(app):
    exe = app/"TuneRelay.exe"
    with tempfile.TemporaryDirectory() as temp, contextlib.ExitStack() as stack:
        profile = Path(temp)/"TuneRelay"
        profile.mkdir()
        env = dict(os.environ, LOCALAPPDATA=temp)
        listener = stack.enter_context(socket.socket())
        listener.bind((HOST,0))
        listener.listen(2)
        listener.settimeout(22)
        target = dict(TARGET, port=listener.getsockname()[1], model="AudioAccessory5,1")
        settings = dict(Last=target, Mute=False, Clock="NTP", AutoConnect=True, Passwords={})
        (profile/"settings.json").write_text(json.dumps(settings), encoding="utf-8")
        first = Receiver("NTP", listener, "3939")
        stack.callback(first.stack.close)
        proc = subprocess.Popen([str(exe), "--tray"], env=env)
        try:
            wait_for(lambda:first.feedback, "Resume playback at startup", first, proc)
            event_connection = first.push_event()
            packet, _ = first.audio.recvfrom(2048)
            assert len(packet) > 1200 and packet[1] & 127 == 96
            assert first.recorded and first.event_ack
            saved = json.loads((profile/"settings.json").read_text("utf-8-sig"))
            assert saved["Last"]["id"] == DEVICE.replace(":","") and not saved["Mute"]
            print("Packaged desktop launched to tray and restored the previous receiver.")
            second = Receiver("NTP", listener, "3939")
            stack.callback(second.stack.close)
            event_connection.sock.shutdown(socket.SHUT_RDWR)
            wait_for(lambda:second.feedback,"Reconnect after loss of the event channel",second,proc,24)
            assert first.torn_down and second.recorded
            print("Automatic reconnect established a new encrypted session after simulated network loss.")
            subprocess.run([str(exe),"--exit"], env=env, check=True, timeout=8)
            assert proc.wait(10) == 0
            wait_for(lambda:second.torn_down,"Desktop exit did not tear down the session",second)
            print("Normal desktop exit released the receiver and stopped the bundled audio engine.")
        except BaseException:
            log = profile/"audio.log"
            if log.exists():
                print(log.read_text("utf-8", errors="replace")[-2500:].encode("ascii","backslashreplace").decode())
            raise
        finally:
            if proc.poll() is None:
                try:
                    subprocess.run([str(exe),"--exit"],env=env,timeout=3)
                    proc.wait(6)
                except subprocess.TimeoutExpired:
                    proc.terminate()
                    proc.wait(4)


if __name__ == "__main__":
    if not args.app:
        raise SystemExit("Pass --app PATH to the extracted application directory.")
    run(args.app.resolve())
