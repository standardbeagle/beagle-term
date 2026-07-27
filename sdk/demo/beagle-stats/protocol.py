"""Standalone BeagleTerm Terminal Socket Protocol client.

This module provides a self-contained, synchronous JSON-RPC 2.0 client
for the BeagleTerm terminal socket. It does NOT depend on the SDK package
so the demo can run standalone.

It reads BEAGLE_TERMINAL_SOCKET and BEAGLE_TERMINAL_AUTH from the
environment, connects to the Unix domain socket, and provides simple
methods for authentication, iframe management, and postMessage.
"""

from __future__ import annotations

import json
import os
import socket
import sys
import threading
import time
from typing import Any, Callable, Optional


class ProtocolError(Exception):
    """Raised when the server returns a JSON-RPC error."""

    def __init__(self, code: int, message: str, data: Any = None) -> None:
        self.code = code
        self.message = message
        self.data = data
        super().__init__(f"[{code}] {message}")


class TerminalSocket:
    """Synchronous client for the BeagleTerm Terminal Socket Protocol.

    Thread-safe: the socket write is protected by a lock so multiple
    threads can call methods concurrently.

    Usage::

        ts = TerminalSocket.from_env()
        ts.connect()
        ts.authenticate()
        ts.iframe_request_srcdoc(html_content, title="Dashboard")
        ts.post_message({"cpu": [10, 20, 30]})
        ts.close()
    """

    def __init__(self, socket_path: str, auth_key: str) -> None:
        self._socket_path = socket_path
        self._auth_key = auth_key
        self._sock: Optional[socket.socket] = None
        self._file = None  # buffered reader for the socket
        self._req_id = 0
        self._lock = threading.Lock()
        self._pending: dict[int, threading.Event] = {}
        self._results: dict[int, Any] = {}
        self._errors: dict[int, ProtocolError] = {}
        self._notification_handlers: dict[str, Callable] = {}
        self._reader_thread: Optional[threading.Thread] = None
        self._running = False

    @classmethod
    def from_env(cls) -> TerminalSocket:
        """Create a client from environment variables.

        Raises:
            RuntimeError: If required environment variables are not set.
        """
        socket_path = os.environ.get("BEAGLE_TERMINAL_SOCKET")
        auth_key = os.environ.get("BEAGLE_TERMINAL_AUTH")
        if not socket_path or not auth_key:
            raise RuntimeError(
                "BEAGLE_TERMINAL_SOCKET and BEAGLE_TERMINAL_AUTH must be set. "
                "This application must be run inside a BeagleTerm PTY session."
            )
        return cls(socket_path, auth_key)

    def connect(self, timeout: float = 5.0) -> None:
        """Connect to the Unix domain socket."""
        self._sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self._sock.settimeout(timeout)
        self._sock.connect(self._socket_path)
        self._file = self._sock.makefile("rb")
        self._running = True
        self._reader_thread = threading.Thread(
            target=self._reader_loop, daemon=True, name="beagle-protocol-reader"
        )
        self._reader_thread.start()

    def close(self) -> None:
        """Close the socket connection."""
        self._running = False
        if self._sock:
            try:
                self._sock.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            self._sock.close()
            self._sock = None
        if self._file:
            try:
                self._file.close()
            except OSError:
                pass
            self._file = None

    @property
    def connected(self) -> bool:
        return self._sock is not None and self._running

    # -------------------------------------------------------------------
    # JSON-RPC transport
    # -------------------------------------------------------------------

    def _next_id(self) -> int:
        self._req_id += 1
        return self._req_id

    def _send(self, method: str, params: Optional[dict] = None, *, is_notification: bool = False) -> Optional[int]:
        """Send a JSON-RPC message. Returns the request id or None for notifications."""
        msg: dict[str, Any] = {"jsonrpc": "2.0", "method": method}
        req_id: Optional[int] = None
        if not is_notification:
            req_id = self._next_id()
            msg["id"] = req_id
        if params is not None:
            msg["params"] = params
        data = json.dumps(msg, separators=(",", ":")).encode("utf-8") + b"\n"
        with self._lock:
            if self._sock is None:
                raise RuntimeError("Not connected")
            self._sock.sendall(data)
        return req_id

    def _call(self, method: str, params: Optional[dict] = None, timeout: float = 10.0) -> Any:
        """Send a request and wait for the response."""
        req_id = self._send(method, params)
        if req_id is None:
            return None
        event = threading.Event()
        self._pending[req_id] = event
        if not event.wait(timeout):
            self._pending.pop(req_id, None)
            raise TimeoutError(f"Timed out waiting for response to {method} (id={req_id})")
        self._pending.pop(req_id, None)
        if req_id in self._errors:
            err = self._errors.pop(req_id)
            raise err
        return self._results.pop(req_id, None)

    def _reader_loop(self) -> None:
        """Background thread that reads responses from the socket."""
        while self._running and self._file:
            try:
                line = self._file.readline()
                if not line:
                    break
                msg = json.loads(line)
                if not isinstance(msg, dict) or msg.get("jsonrpc") != "2.0":
                    continue

                # Notification (no id, has method)
                if "method" in msg and "id" not in msg:
                    method = msg["method"]
                    params = msg.get("params", {})
                    handler = self._notification_handlers.get(method)
                    if handler:
                        try:
                            handler(params)
                        except Exception:
                            pass
                    continue

                # Response (has id)
                rid = msg.get("id")
                if rid is None:
                    continue

                if "error" in msg:
                    err = msg["error"]
                    self._errors[rid] = ProtocolError(
                        code=err.get("code", -32603),
                        message=err.get("message", "Unknown error"),
                        data=err.get("data"),
                    )
                elif "result" in msg:
                    self._results[rid] = msg["result"]

                event = self._pending.get(rid)
                if event:
                    event.set()

            except (json.JSONDecodeError, OSError):
                if not self._running:
                    break
                continue

    # -------------------------------------------------------------------
    # Protocol methods
    # -------------------------------------------------------------------

    def authenticate(self) -> bool:
        """Authenticate with the terminal host. Must be called first."""
        result = self._call("auth", {"key": self._auth_key})
        return result.get("authenticated", False) if isinstance(result, dict) else False

    def session_info(self) -> dict:
        """Get information about the current terminal session."""
        return self._call("session.info")

    def iframe_request_srcdoc(self, content: str, title: Optional[str] = None) -> bool:
        """Request an iframe overlay with inline HTML content."""
        params: dict[str, Any] = {"mode": "srcdoc", "content": content}
        if title is not None:
            params["title"] = title
        result = self._call("iframe.request", params)
        return result.get("requested", False) if isinstance(result, dict) else False

    def iframe_request_src(self, url: str, title: Optional[str] = None) -> bool:
        """Request an iframe overlay pointing to a localhost URL."""
        params: dict[str, Any] = {"mode": "src", "url": url}
        if title is not None:
            params["title"] = title
        result = self._call("iframe.request", params)
        return result.get("requested", False) if isinstance(result, dict) else False

    def iframe_release(self) -> bool:
        """Release (close) the iframe overlay."""
        result = self._call("iframe.release")
        return result.get("released", False) if isinstance(result, dict) else False

    def post_message(self, data: Any) -> bool:
        """Send a postMessage to the iframe content."""
        result = self._call("iframe.postMessage", {"data": data})
        return result.get("sent", False) if isinstance(result, dict) else False

    def on_iframe_message(self, handler: Callable[[Any], None]) -> None:
        """Register a handler for messages received from the iframe."""
        self._notification_handlers["iframe.message"] = lambda params: handler(params.get("data"))

    def on_notification(self, method: str, handler: Callable[[dict], None]) -> None:
        """Register a handler for a specific notification method."""
        self._notification_handlers[method] = handler


class MockTerminalSocket:
    """A mock socket for running outside of BeagleTerm (standalone mode).

    When BEAGLE_TERMINAL_SOCKET is not set, this mock is used instead.
    It silently accepts all calls so the ANSI terminal display still works.
    """

    def __init__(self) -> None:
        self._connected = False

    @classmethod
    def from_env(cls) -> MockTerminalSocket:
        return cls()

    def connect(self, timeout: float = 5.0) -> None:
        self._connected = True

    def close(self) -> None:
        self._connected = False

    @property
    def connected(self) -> bool:
        return self._connected

    def authenticate(self) -> bool:
        return True

    def session_info(self) -> dict:
        return {"sessionId": "mock-session", "socketPath": "", "connectedClients": 0}

    def iframe_request_srcdoc(self, content: str, title: Optional[str] = None) -> bool:
        return True

    def iframe_request_src(self, url: str, title: Optional[str] = None) -> bool:
        return True

    def iframe_release(self) -> bool:
        return True

    def post_message(self, data: Any) -> bool:
        return True

    def on_iframe_message(self, handler: Callable[[Any], None]) -> None:
        pass

    def on_notification(self, method: str, handler: Callable[[dict], None]) -> None:
        pass


def create_client() -> TerminalSocket | MockTerminalSocket:
    """Create a terminal socket client, using mock if not in BeagleTerm."""
    socket_path = os.environ.get("BEAGLE_TERMINAL_SOCKET")
    auth_key = os.environ.get("BEAGLE_TERMINAL_AUTH")
    if socket_path and auth_key:
        return TerminalSocket(socket_path, auth_key)
    return MockTerminalSocket()
