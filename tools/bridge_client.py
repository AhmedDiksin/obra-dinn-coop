#!/usr/bin/env python3
"""Stdlib-only loopback TCP newline-delimited JSON-RPC client for ObraDinnCoop.

Usage:
    python3.12.exe tools/bridge_client.py --port 19001 ping
    python3.12.exe tools/bridge_client.py --port 19001 call coop.host '{"port":27777}'
"""

from __future__ import annotations

import argparse
import json
import socket
import sys
import time
from typing import Any


class BridgeError(RuntimeError):
    """Raised when the game bridge returns ok:false or a protocol error."""


class BridgeClient:
    def __init__(self, port: int, host: str = "127.0.0.1", timeout: float = 20.0):
        self.host = host
        self.port = port
        self.timeout = timeout
        self._sock: socket.socket | None = None
        self._buf = bytearray()
        self._next_id = 1

    def connect(self) -> None:
        if self._sock is not None:
            return
        sock = socket.create_connection((self.host, self.port), timeout=self.timeout)
        sock.settimeout(self.timeout)
        sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self._sock = sock
        self._buf.clear()

    def close(self) -> None:
        if self._sock is not None:
            try:
                self._sock.close()
            except OSError:
                pass
            self._sock = None
        self._buf.clear()

    def __enter__(self) -> "BridgeClient":
        self.connect()
        return self

    def __exit__(self, exc_type, exc, tb) -> None:
        self.close()

    def _readline(self, deadline: float) -> str:
        assert self._sock is not None
        while True:
            nl = self._buf.find(b"\n")
            if nl >= 0:
                line = bytes(self._buf[:nl]).decode("utf-8", errors="replace").strip()
                del self._buf[: nl + 1]
                return line

            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError(f"Timed out waiting for bridge reply on {self.host}:{self.port}")
            self._sock.settimeout(remaining)
            chunk = self._sock.recv(65536)
            if not chunk:
                raise ConnectionError(f"Bridge connection closed by {self.host}:{self.port}")
            self._buf.extend(chunk)

    def call(self, method: str, params: dict[str, Any] | None = None, timeout: float | None = None) -> Any:
        if self._sock is None:
            self.connect()
        assert self._sock is not None

        req_id = self._next_id
        self._next_id += 1
        eff_timeout = self.timeout if timeout is None else timeout
        deadline = time.monotonic() + eff_timeout

        payload = {
            "id": req_id,
            "method": method,
            "params": params if params is not None else {},
        }
        raw = (json.dumps(payload, separators=(",", ":")) + "\n").encode("utf-8")
        self._sock.sendall(raw)

        while True:
            line = self._readline(deadline)
            if not line:
                continue
            try:
                resp = json.loads(line)
            except json.JSONDecodeError as exc:
                raise BridgeError(f"Invalid JSON from bridge: {exc}: {line!r}") from exc

            if not isinstance(resp, dict):
                raise BridgeError(f"Non-object JSON reply from bridge: {resp!r}")

            resp_id = resp.get("id")
            if resp_id != req_id:
                # Skip late replies from earlier timed-out requests.
                continue

            if not resp.get("ok", False):
                err = resp.get("error", "unknown bridge error")
                raise BridgeError(f"RPC {method} failed: {err}")

            return resp.get("result")

    def ping(self, timeout: float | None = None) -> Any:
        return self.call("ping", {}, timeout=timeout)


def main() -> int:
    parser = argparse.ArgumentParser(description="Call ObraDinnCoop loopback JSON-RPC bridge")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, required=True)
    parser.add_argument("--timeout", type=float, default=20.0)
    sub = parser.add_subparsers(dest="cmd", required=True)

    sub.add_parser("ping", help="Send ping")
    call_p = sub.add_parser("call", help="Call arbitrary RPC method")
    call_p.add_argument("method", help="RPC method name")
    call_p.add_argument("params", nargs="?", default="{}", help="JSON object params")

    args = parser.parse_args()
    try:
        with BridgeClient(port=args.port, host=args.host, timeout=args.timeout) as client:
            if args.cmd == "ping":
                res = client.ping()
            else:
                params = json.loads(args.params)
                if not isinstance(params, dict):
                    raise ValueError("params JSON must be an object")
                res = client.call(args.method, params)
            print(json.dumps(res, indent=2, sort_keys=True))
            return 0
    except Exception as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
