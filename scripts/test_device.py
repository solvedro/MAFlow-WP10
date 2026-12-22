"""Automated device & Music Assistant protocol verification suite for MAFlow (Win10 Mobile)."""
import base64
import hashlib
import json
import os
import socket
import struct
import subprocess
import sys
import time

WINAPPDEPLOY = r"C:\Program Files (x86)\Windows Kits\10\bin\10.0.15063.0\x86\WinAppDeployCmd.exe"
MA_HOST = os.environ.get("MA_HOST", "192.168.100.116")
MA_WS_PORT = int(os.environ.get("MA_WS_PORT", "8095"))
MA_SLIM_PORT = int(os.environ.get("MA_SLIM_PORT", "3483"))


def run_winappdeploy(*args):
    proc = subprocess.run([WINAPPDEPLOY, *args], capture_output=True, text=True, timeout=30)
    return proc.returncode, (proc.stdout or "") + (proc.stderr or "")


def test_lumia_usb_connected():
    rc, out = run_winappdeploy("devices")
    if rc != 0 or "Lumia" not in out:
        return False, f"Lumia device not detected (rc={rc}): {out.strip()}"
    return True, "Lumia 950 XL detected over USB (127.0.0.1)"


def test_package_installed():
    rc, out = run_winappdeploy("list", "-ip", "127.0.0.1")
    for line in out.splitlines():
        if "MAFlow.Win10Mobile" in line:
            return True, f"Installed package found: {line.strip()}"
    return False, f"MAFlow.Win10Mobile not found in installed packages (rc={rc})"


def test_ma_websocket_greeting():
    sock = socket.create_connection((MA_HOST, MA_WS_PORT), timeout=5)
    try:
        key = base64.b64encode(os.urandom(16)).decode("ascii")
        req = (
            f"GET /ws HTTP/1.1\r\n"
            f"Host: {MA_HOST}:{MA_WS_PORT}\r\n"
            f"Upgrade: websocket\r\n"
            f"Connection: Upgrade\r\n"
            f"Sec-WebSocket-Key: {key}\r\n"
            f"Sec-WebSocket-Version: 13\r\n\r\n"
        ).encode("ascii")
        sock.sendall(req)

        buf = b""
        while b"\r\n\r\n" not in buf:
            chunk = sock.recv(4096)
            if not chunk:
                return False, "HTTP upgrade closed early"
            buf += chunk

        hdr_end = buf.index(b"\r\n\r\n") + 4
        hdr = buf[:hdr_end].decode("ascii", errors="replace")
        if "101 Switching Protocols" not in hdr:
            return False, f"Unexpected WS handshake: {hdr.splitlines()[0]}"

        rem = buf[hdr_end:]
        while len(rem) < 2:
            rem += sock.recv(4096)
        b1, b2 = rem[0], rem[1]
        length = b2 & 0x7F
        offset = 2
        if length == 126:
            while len(rem) < 4:
                rem += sock.recv(4096)
            length = struct.unpack("!H", rem[2:4])[0]
            offset = 4
        while len(rem) < offset + length:
            rem += sock.recv(4096)
        payload = rem[offset : offset + length].decode("utf-8", errors="replace")
        greeting = json.loads(payload)
        srv_ver = greeting.get("server_version", "?")
        schema = greeting.get("schema_version", "?")
        return True, f"MA WebSocket greeting OK (version={srv_ver}, schema={schema})"
    finally:
        sock.close()


def send_slim_frame(sock, cmd, payload):
    frame = cmd.encode("ascii") + struct.pack(">I", len(payload)) + payload
    sock.sendall(frame)


def test_slimproto_handshake_and_heartbeat():
    sock = socket.create_connection((MA_HOST, MA_SLIM_PORT), timeout=5)
    try:
        mac = bytes([0x02, 0xDE, 0xAD, 0xBE, 0xEF, 0x99])
        caps = b"Model=squeezeplay,ModelName=MAFlowTestProbe,Firmware=1.0,MaxSampleRate=48000,aac,mp3,flc,pcm"
        helo = bytes([12, 0]) + mac + (b"\x00" * 28) + caps
        send_slim_frame(sock, "HELO", helo)

        name_payload = b"\x00" + b"MAFlowTestProbe" + b"\x00"
        send_slim_frame(sock, "SETD", name_payload)

        seen_cmds = []
        deadline = time.time() + 3.0
        buf = b""
        sock.settimeout(1.0)
        while time.time() < deadline and len(seen_cmds) < 2:
            try:
                chunk = sock.recv(4096)
            except socket.timeout:
                break
            if not chunk:
                break
            buf += chunk
            while len(buf) >= 2:
                slen = struct.unpack(">H", buf[:2])[0]
                if len(buf) < 2 + slen:
                    break
                pkt = buf[2 : 2 + slen]
                buf = buf[2 + slen :]
                if len(pkt) >= 4:
                    cmd = pkt[:4].decode("ascii", errors="replace")
                    seen_cmds.append(cmd)
                    if cmd == "strm" and len(pkt) >= 5 and chr(pkt[4]) == "t":
                        hb = pkt[18:22] if len(pkt) >= 22 else b"\x00\x00\x00\x00"
                        stat = bytearray(51)
                        stat[0:4] = b"STAT"
                        stat[23:25] = struct.pack(">H", 100)
                        stat[47:51] = hb
                        send_slim_frame(sock, "STAT", bytes(stat))

        if not seen_cmds:
            return False, "No Slimproto commands received after HELO"
        return True, f"Slimproto server handshake OK (received: {', '.join(seen_cmds)})"
    finally:
        sock.close()


def main():
    tests = [
        ("Lumia USB Connection", test_lumia_usb_connected),
        ("Installed MAFlow Package", test_package_installed),
        ("Music Assistant WebSocket Greeting", test_ma_websocket_greeting),
        ("Slimproto HELO/Heartbeat Handshake", test_slimproto_handshake_and_heartbeat),
    ]
    all_ok = True
    for name, fn in tests:
        try:
            ok, msg = fn()
        except Exception as ex:
            ok, msg = False, str(ex)
        status = "PASS" if ok else "FAIL"
        print(f"[{status}] {name}: {msg}")
        if not ok:
            all_ok = False
    return 0 if all_ok else 1


if __name__ == "__main__":
    sys.exit(main())
