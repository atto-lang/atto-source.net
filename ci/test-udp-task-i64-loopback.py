#!/usr/bin/env python3
"""Exercise the compiled UDP guest against independently controlled socket peers."""

import argparse
import os
import selectors
import socket
import subprocess

parser = argparse.ArgumentParser()
parser.add_argument("guest")
parser.add_argument("--include-timeout", action="store_true")
args = parser.parse_args()


def check(payload, expected_code=0, error="", *, wrong_peer=False):
    with (socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as peer,
          socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as other):
        peer.bind(("127.0.0.1", 0))
        other.bind(("127.0.0.1", 0))
        peer.settimeout(3)
        child = subprocess.Popen([args.guest, "--peer-port", str(peer.getsockname()[1])],
                                 stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        pending = bytearray()

        def read_line(selector):
            while b"\n" not in pending:
                assert selector.select(5), "guest did not publish progress"
                more = os.read(child.stdout.fileno(), 4096)
                assert more, "guest exited before publishing progress"
                pending.extend(more)
            line, _, rest = pending.partition(b"\n")
            pending[:] = rest
            return line.decode()

        try:
            with selectors.DefaultSelector() as selector:
                selector.register(child.stdout, selectors.EVENT_READ)
                first = read_line(selector)
                assert first.startswith("UDP_BOUND="), first
                port = int(first.removeprefix("UDP_BOUND="))
                assert 0 < port < 65536
                assert read_line(selector) == "UDP_CHILD_RETIRED=38"
                # Neither peer sends until the guest's timer task physically
                # retires. The root receive must have released its scheduler turn.
                if payload is not None:
                    sender = other if wrong_peer else peer
                    sender.sendto(payload, ("127.0.0.1", port))
                if expected_code == 0:
                    response, endpoint = peer.recvfrom(64)
                    assert endpoint == ("127.0.0.1", port), endpoint
                    assert response == payload, response
                    assert read_line(selector) == str(38 + len(payload))
            stdout, stderr = child.communicate(timeout=11)
            assert not pending and not stdout, (pending, stdout)
            assert (child.returncode, stderr.decode()) == (expected_code, error), (
                child.returncode, stderr.decode())
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as reopened:
                reopened.bind(("127.0.0.1", port))
        finally:
            if child.poll() is None:
                child.kill()
                child.communicate(timeout=5)


receipt = ("UDP_I64_RECEIPT read_parks=1 io_wakes=2 timer_parks=1 "
           "both_frames_retired=True socket_closed=True\n")
check(bytes([0, 255, 81, 42]), error=receipt)
check(b"", error=receipt)
check(b"12345", 70, "UDP Task-i64 FAILED InvalidDataException\n")
check(b"no", 70, "UDP Task-i64 FAILED UnauthorizedAccessException\n", wrong_peer=True)
if args.include_timeout:
    check(None, 70, "UDP Task-i64 FAILED OperationCanceledException\n")
print("UDP_I64_LOOPBACK_PASS")
