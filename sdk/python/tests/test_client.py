"""Tests for the BeagleTerm Python SDK.

Uses unittest with a mock JSON-RPC server over Unix domain sockets.
No external dependencies required -- stdlib only.

Run with: python -m pytest tests/ or python -m unittest tests.test_client
"""

from __future__ import annotations

import asyncio
import json
import os
import tempfile
import unittest
from typing import Any

from beagleterm import SessionInfo, TerminalClient, TerminalError
from beagleterm.jsonrpc import (
    ErrorResponse,
    Notification,
    Request,
    Response,
    RPCError,
    deserialize,
)


AUTH_KEY = "test-auth-key-12345"


class MockTerminalServer:
    """A minimal JSON-RPC 2.0 server that simulates the BeagleTerm terminal host.

    Handles auth, session.info, iframe.*, background.start, and event.* methods
    with canned responses matching the real server behavior.
    """

    def __init__(self, socket_path: str, auth_key: str) -> None:
        self.socket_path = socket_path
        self.auth_key = auth_key
        self._server: asyncio.AbstractServer | None = None
        self._authenticated_clients: set[asyncio.StreamWriter] = set()
        self._subscriptions: dict[asyncio.StreamWriter, set[str]] = {}
        self._clients: list[asyncio.StreamWriter] = []

        # Test instrumentation
        self.received_methods: list[str] = []
        self.received_params: list[dict[str, Any] | None] = []
        self.iframe_post_messages: list[Any] = []

    async def start(self) -> None:
        self._server = await asyncio.start_unix_server(
            self._handle_client, path=self.socket_path
        )

    async def stop(self) -> None:
        if self._server is not None:
            self._server.close()
            await self._server.wait_closed()
        # Clean up socket file
        try:
            os.unlink(self.socket_path)
        except OSError:
            pass

    async def send_notification(
        self, method: str, params: dict[str, Any] | None = None
    ) -> None:
        """Send a notification to all authenticated clients."""
        msg: dict[str, Any] = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            msg["params"] = params
        line = json.dumps(msg, separators=(",", ":")).encode("utf-8") + b"\n"
        for writer in self._authenticated_clients:
            try:
                writer.write(line)
                await writer.drain()
            except (OSError, ConnectionResetError):
                pass

    async def _handle_client(
        self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter
    ) -> None:
        self._clients.append(writer)
        self._subscriptions[writer] = set()

        try:
            while True:
                line = await reader.readline()
                if not line:
                    break

                try:
                    msg = json.loads(line)
                except json.JSONDecodeError:
                    error_resp = {
                        "jsonrpc": "2.0",
                        "id": None,
                        "error": {"code": -32700, "message": "Parse error"},
                    }
                    writer.write(
                        json.dumps(error_resp, separators=(",", ":")).encode("utf-8")
                        + b"\n"
                    )
                    await writer.drain()
                    continue

                method = msg.get("method", "")
                params = msg.get("params")
                msg_id = msg.get("id")

                self.received_methods.append(method)
                self.received_params.append(params)

                # Auth-gate: reject unauthenticated calls (except auth)
                if writer not in self._authenticated_clients and method != "auth":
                    await self._write_error(
                        writer, msg_id, -32000, "Authentication required"
                    )
                    continue

                await self._dispatch(writer, method, params, msg_id)
        except (asyncio.CancelledError, ConnectionResetError, BrokenPipeError):
            pass
        finally:
            self._authenticated_clients.discard(writer)
            self._subscriptions.pop(writer, None)
            self._clients.remove(writer)
            try:
                writer.close()
                await writer.wait_closed()
            except OSError:
                pass

    async def _dispatch(
        self,
        writer: asyncio.StreamWriter,
        method: str,
        params: dict[str, Any] | None,
        msg_id: int | str | None,
    ) -> None:
        match method:
            case "auth":
                if params and params.get("key") == self.auth_key:
                    self._authenticated_clients.add(writer)
                    await self._write_result(writer, msg_id, {"authenticated": True})
                else:
                    await self._write_error(
                        writer, msg_id, -32001, "Authentication failed"
                    )

            case "session.info":
                await self._write_result(
                    writer,
                    msg_id,
                    {
                        "sessionId": "test-session-001",
                        "socketPath": self.socket_path,
                        "connectedClients": len(self._authenticated_clients),
                    },
                )

            case "iframe.request":
                await self._write_result(writer, msg_id, {"requested": True})

            case "iframe.release":
                await self._write_result(writer, msg_id, {"released": True})

            case "iframe.postMessage":
                if params:
                    self.iframe_post_messages.append(params.get("data"))
                await self._write_result(writer, msg_id, {"sent": True})

            case "background.start":
                await self._write_result(
                    writer, msg_id, {"requestId": "bg-req-12345"}
                )

            case "event.publish":
                topic = params.get("topic") if params else None
                data = params.get("data") if params else None
                # Deliver to other subscribed clients
                if topic:
                    for other_writer, subs in self._subscriptions.items():
                        if other_writer is not writer and topic in subs:
                            await self.send_notification(
                                "event.delivery", {"topic": topic, "data": data}
                            )
                await self._write_result(writer, msg_id, {"published": True})

            case "event.subscribe":
                topic = params.get("topic") if params else None
                if topic:
                    self._subscriptions.setdefault(writer, set()).add(topic)
                    await self._write_result(
                        writer, msg_id, {"subscribed": topic}
                    )
                else:
                    await self._write_error(
                        writer, msg_id, -32602, "Missing 'topic' parameter"
                    )

            case "event.unsubscribe":
                topic = params.get("topic") if params else None
                if topic:
                    self._subscriptions.get(writer, set()).discard(topic)
                    await self._write_result(
                        writer, msg_id, {"unsubscribed": topic}
                    )
                else:
                    await self._write_error(
                        writer, msg_id, -32602, "Missing 'topic' parameter"
                    )

            case _:
                await self._write_error(
                    writer, msg_id, -32601, f"Method '{method}' not found"
                )

    async def _write_result(
        self,
        writer: asyncio.StreamWriter,
        msg_id: int | str | None,
        result: Any,
    ) -> None:
        resp = {"jsonrpc": "2.0", "id": msg_id, "result": result}
        writer.write(
            json.dumps(resp, separators=(",", ":")).encode("utf-8") + b"\n"
        )
        await writer.drain()

    async def _write_error(
        self,
        writer: asyncio.StreamWriter,
        msg_id: int | str | None,
        code: int,
        message: str,
    ) -> None:
        resp = {
            "jsonrpc": "2.0",
            "id": msg_id,
            "error": {"code": code, "message": message},
        }
        writer.write(
            json.dumps(resp, separators=(",", ":")).encode("utf-8") + b"\n"
        )
        await writer.drain()


class AsyncTestCase(unittest.TestCase):
    """Base class for async test methods using unittest."""

    def setUp(self) -> None:
        self.loop = asyncio.new_event_loop()
        asyncio.set_event_loop(self.loop)

    def tearDown(self) -> None:
        self.loop.close()

    def run_async(self, coro: Any) -> Any:
        return self.loop.run_until_complete(coro)


class TestJsonRpc(unittest.TestCase):
    """Tests for JSON-RPC serialization and deserialization."""

    def test_request_serialize(self) -> None:
        req = Request(method="auth", params={"key": "abc"}, id=1)
        line = req.serialize()
        msg = json.loads(line)
        self.assertEqual(msg["jsonrpc"], "2.0")
        self.assertEqual(msg["method"], "auth")
        self.assertEqual(msg["params"], {"key": "abc"})
        self.assertEqual(msg["id"], 1)
        self.assertTrue(line.endswith(b"\n"))

    def test_request_serialize_no_params(self) -> None:
        req = Request(method="session.info", id=2)
        msg = json.loads(req.serialize())
        self.assertNotIn("params", msg)

    def test_request_serialize_no_id(self) -> None:
        req = Request(method="event.delivery")
        msg = json.loads(req.serialize())
        self.assertNotIn("id", msg)

    def test_deserialize_response(self) -> None:
        line = b'{"jsonrpc":"2.0","id":1,"result":{"authenticated":true}}\n'
        msg = deserialize(line)
        self.assertIsInstance(msg, Response)
        assert isinstance(msg, Response)
        self.assertEqual(msg.id, 1)
        self.assertEqual(msg.result, {"authenticated": True})

    def test_deserialize_error_response(self) -> None:
        line = b'{"jsonrpc":"2.0","id":2,"error":{"code":-32001,"message":"Auth failed"}}\n'
        msg = deserialize(line)
        self.assertIsInstance(msg, ErrorResponse)
        assert isinstance(msg, ErrorResponse)
        self.assertEqual(msg.id, 2)
        self.assertEqual(msg.error.code, -32001)
        self.assertEqual(msg.error.message, "Auth failed")

    def test_deserialize_notification(self) -> None:
        line = b'{"jsonrpc":"2.0","method":"event.delivery","params":{"topic":"test","data":42}}\n'
        msg = deserialize(line)
        self.assertIsInstance(msg, Notification)
        assert isinstance(msg, Notification)
        self.assertEqual(msg.method, "event.delivery")
        self.assertEqual(msg.params["topic"], "test")
        self.assertEqual(msg.params["data"], 42)

    def test_deserialize_invalid_json(self) -> None:
        with self.assertRaises(ValueError):
            deserialize(b"not json\n")

    def test_deserialize_missing_jsonrpc(self) -> None:
        with self.assertRaises(ValueError):
            deserialize(b'{"id":1,"result":{}}\n')

    def test_deserialize_wrong_version(self) -> None:
        with self.assertRaises(ValueError):
            deserialize(b'{"jsonrpc":"1.0","id":1,"result":{}}\n')


class TestTerminalError(unittest.TestCase):
    """Tests for the TerminalError exception."""

    def test_attributes(self) -> None:
        err = TerminalError(code=-32001, message="Auth failed", data={"hint": "check key"})
        self.assertEqual(err.code, -32001)
        self.assertEqual(err.message, "Auth failed")
        self.assertEqual(err.data, {"hint": "check key"})
        self.assertIn("-32001", str(err))
        self.assertIn("Auth failed", str(err))

    def test_repr(self) -> None:
        err = TerminalError(code=-32603, message="Internal error")
        self.assertIn("TerminalError", repr(err))
        self.assertIn("-32603", repr(err))


class TestSessionInfo(unittest.TestCase):
    """Tests for the SessionInfo dataclass."""

    def test_fields(self) -> None:
        info = SessionInfo(
            session_id="abc", socket_path="/tmp/test.sock", connected_clients=3
        )
        self.assertEqual(info.session_id, "abc")
        self.assertEqual(info.socket_path, "/tmp/test.sock")
        self.assertEqual(info.connected_clients, 3)

    def test_frozen(self) -> None:
        info = SessionInfo(session_id="x", socket_path="/tmp/x", connected_clients=1)
        with self.assertRaises(AttributeError):
            info.session_id = "y"  # type: ignore[misc]


class TestClientConnect(AsyncTestCase):
    """Tests for client connection and authentication."""

    def test_connect_to_success(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    client = await TerminalClient.connect_to(sock_path, AUTH_KEY)
                    self.assertFalse(client._closed)
                    await client.close()
                finally:
                    await server.stop()

        self.run_async(run())

    def test_connect_to_auth_failure(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    with self.assertRaises(TerminalError) as ctx:
                        await TerminalClient.connect_to(sock_path, "wrong-key")
                    self.assertEqual(ctx.exception.code, -32001)
                finally:
                    await server.stop()

        self.run_async(run())

    def test_connect_missing_env(self) -> None:
        async def run() -> None:
            # Clear env vars
            env_backup_socket = os.environ.pop("BEAGLE_TERMINAL_SOCKET", None)
            env_backup_auth = os.environ.pop("BEAGLE_TERMINAL_AUTH", None)

            try:
                with self.assertRaises(EnvironmentError):
                    await TerminalClient.connect()
            finally:
                if env_backup_socket is not None:
                    os.environ["BEAGLE_TERMINAL_SOCKET"] = env_backup_socket
                if env_backup_auth is not None:
                    os.environ["BEAGLE_TERMINAL_AUTH"] = env_backup_auth

        self.run_async(run())

    def test_connect_from_env(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                env_backup_socket = os.environ.get("BEAGLE_TERMINAL_SOCKET")
                env_backup_auth = os.environ.get("BEAGLE_TERMINAL_AUTH")
                os.environ["BEAGLE_TERMINAL_SOCKET"] = sock_path
                os.environ["BEAGLE_TERMINAL_AUTH"] = AUTH_KEY

                try:
                    async with await TerminalClient.connect() as client:
                        self.assertFalse(client._closed)
                finally:
                    if env_backup_socket is not None:
                        os.environ["BEAGLE_TERMINAL_SOCKET"] = env_backup_socket
                    else:
                        os.environ.pop("BEAGLE_TERMINAL_SOCKET", None)
                    if env_backup_auth is not None:
                        os.environ["BEAGLE_TERMINAL_AUTH"] = env_backup_auth
                    else:
                        os.environ.pop("BEAGLE_TERMINAL_AUTH", None)
                    await server.stop()

        self.run_async(run())

    def test_connect_bad_socket_path(self) -> None:
        async def run() -> None:
            with self.assertRaises(ConnectionError):
                await TerminalClient.connect_to("/nonexistent/path.sock", AUTH_KEY)

        self.run_async(run())

    def test_context_manager(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    async with await TerminalClient.connect_to(
                        sock_path, AUTH_KEY
                    ) as client:
                        self.assertFalse(client._closed)
                    # After exit, should be closed
                    self.assertTrue(client._closed)
                finally:
                    await server.stop()

        self.run_async(run())


class TestClientSessionInfo(AsyncTestCase):
    """Tests for session.info method."""

    def test_get_session_info(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    async with await TerminalClient.connect_to(
                        sock_path, AUTH_KEY
                    ) as client:
                        info = await client.get_session_info()
                        self.assertIsInstance(info, SessionInfo)
                        self.assertEqual(info.session_id, "test-session-001")
                        self.assertEqual(info.socket_path, sock_path)
                        self.assertGreaterEqual(info.connected_clients, 1)
                finally:
                    await server.stop()

        self.run_async(run())


class TestClientIframe(AsyncTestCase):
    """Tests for iframe methods."""

    def test_request_srcdoc(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    async with await TerminalClient.connect_to(
                        sock_path, AUTH_KEY
                    ) as client:
                        await client.request_srcdoc(
                            "<h1>Hello</h1>", title="Test"
                        )
                        # Verify server received correct params
                        self.assertIn("iframe.request", server.received_methods)
                        idx = server.received_methods.index("iframe.request")
                        params = server.received_params[idx]
                        self.assertEqual(params["mode"], "srcdoc")
                        self.assertEqual(params["content"], "<h1>Hello</h1>")
                        self.assertEqual(params["title"], "Test")
                finally:
                    await server.stop()

        self.run_async(run())

    def test_request_src(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    async with await TerminalClient.connect_to(
                        sock_path, AUTH_KEY
                    ) as client:
                        await client.request_src("http://localhost:3000")
                        idx = server.received_methods.index("iframe.request")
                        params = server.received_params[idx]
                        self.assertEqual(params["mode"], "src")
                        self.assertEqual(params["url"], "http://localhost:3000")
                finally:
                    await server.stop()

        self.run_async(run())

    def test_release_iframe(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    async with await TerminalClient.connect_to(
                        sock_path, AUTH_KEY
                    ) as client:
                        await client.release_iframe()
                        self.assertIn("iframe.release", server.received_methods)
                finally:
                    await server.stop()

        self.run_async(run())

    def test_post_message_to_iframe(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    async with await TerminalClient.connect_to(
                        sock_path, AUTH_KEY
                    ) as client:
                        await client.post_message_to_iframe({"action": "update", "value": 42})
                        self.assertEqual(
                            server.iframe_post_messages,
                            [{"action": "update", "value": 42}],
                        )
                finally:
                    await server.stop()

        self.run_async(run())

    def test_on_iframe_message(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    async with await TerminalClient.connect_to(
                        sock_path, AUTH_KEY
                    ) as client:
                        received: list[Any] = []
                        client.on_iframe_message(lambda data: received.append(data))

                        # Server sends an iframe.message notification
                        await server.send_notification(
                            "iframe.message", {"data": {"fromIframe": True}}
                        )
                        # Give the read loop time to process
                        await asyncio.sleep(0.05)

                        self.assertEqual(received, [{"fromIframe": True}])
                finally:
                    await server.stop()

        self.run_async(run())


class TestClientBackground(AsyncTestCase):
    """Tests for background.start method."""

    def test_start_background(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    async with await TerminalClient.connect_to(
                        sock_path, AUTH_KEY
                    ) as client:
                        request_id = await client.start_background(
                            "npm", args=["run", "build"], cwd="/project"
                        )
                        self.assertEqual(request_id, "bg-req-12345")
                        idx = server.received_methods.index("background.start")
                        params = server.received_params[idx]
                        self.assertEqual(params["command"], "npm")
                        self.assertEqual(params["args"], ["run", "build"])
                        self.assertEqual(params["cwd"], "/project")
                finally:
                    await server.stop()

        self.run_async(run())

    def test_start_background_minimal(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    async with await TerminalClient.connect_to(
                        sock_path, AUTH_KEY
                    ) as client:
                        request_id = await client.start_background("echo")
                        self.assertEqual(request_id, "bg-req-12345")
                        idx = server.received_methods.index("background.start")
                        params = server.received_params[idx]
                        self.assertEqual(params["command"], "echo")
                        self.assertNotIn("args", params)
                        self.assertNotIn("cwd", params)
                finally:
                    await server.stop()

        self.run_async(run())


class TestClientEvents(AsyncTestCase):
    """Tests for event pub/sub methods."""

    def test_subscribe_and_receive(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    async with await TerminalClient.connect_to(
                        sock_path, AUTH_KEY
                    ) as client:
                        received: list[Any] = []
                        await client.subscribe(
                            "build:complete", lambda data: received.append(data)
                        )

                        # Server delivers an event
                        await server.send_notification(
                            "event.delivery",
                            {"topic": "build:complete", "data": {"status": "ok"}},
                        )
                        await asyncio.sleep(0.05)

                        self.assertEqual(received, [{"status": "ok"}])
                finally:
                    await server.stop()

        self.run_async(run())

    def test_unsubscribe(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    async with await TerminalClient.connect_to(
                        sock_path, AUTH_KEY
                    ) as client:
                        received: list[Any] = []
                        await client.subscribe(
                            "test:topic", lambda data: received.append(data)
                        )
                        await client.unsubscribe("test:topic")

                        # Event delivery after unsubscribe should not invoke handler
                        await server.send_notification(
                            "event.delivery",
                            {"topic": "test:topic", "data": "ignored"},
                        )
                        await asyncio.sleep(0.05)

                        self.assertEqual(received, [])
                finally:
                    await server.stop()

        self.run_async(run())

    def test_publish(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    async with await TerminalClient.connect_to(
                        sock_path, AUTH_KEY
                    ) as client:
                        await client.publish("my:event", {"key": "value"})
                        idx = server.received_methods.index("event.publish")
                        params = server.received_params[idx]
                        self.assertEqual(params["topic"], "my:event")
                        self.assertEqual(params["data"], {"key": "value"})
                finally:
                    await server.stop()

        self.run_async(run())

    def test_publish_no_data(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    async with await TerminalClient.connect_to(
                        sock_path, AUTH_KEY
                    ) as client:
                        await client.publish("ping")
                        idx = server.received_methods.index("event.publish")
                        params = server.received_params[idx]
                        self.assertEqual(params["topic"], "ping")
                        self.assertNotIn("data", params)
                finally:
                    await server.stop()

        self.run_async(run())


class TestClientMethodNotFound(AsyncTestCase):
    """Tests for error handling when calling unknown methods."""

    def test_unknown_method(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    async with await TerminalClient.connect_to(
                        sock_path, AUTH_KEY
                    ) as client:
                        with self.assertRaises(TerminalError) as ctx:
                            await client._call("nonexistent.method")
                        self.assertEqual(ctx.exception.code, -32601)
                finally:
                    await server.stop()

        self.run_async(run())


class TestClientClosedConnection(AsyncTestCase):
    """Tests for behavior after connection is closed."""

    def test_call_after_close(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    client = await TerminalClient.connect_to(sock_path, AUTH_KEY)
                    await client.close()

                    with self.assertRaises(ConnectionError):
                        await client.get_session_info()
                finally:
                    await server.stop()

        self.run_async(run())

    def test_double_close(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    client = await TerminalClient.connect_to(sock_path, AUTH_KEY)
                    await client.close()
                    await client.close()  # Should not raise
                finally:
                    await server.stop()

        self.run_async(run())


class TestMultipleRequests(AsyncTestCase):
    """Tests for concurrent and sequential request handling."""

    def test_sequential_requests(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    async with await TerminalClient.connect_to(
                        sock_path, AUTH_KEY
                    ) as client:
                        info1 = await client.get_session_info()
                        info2 = await client.get_session_info()
                        self.assertEqual(info1.session_id, info2.session_id)
                finally:
                    await server.stop()

        self.run_async(run())

    def test_concurrent_requests(self) -> None:
        async def run() -> None:
            with tempfile.TemporaryDirectory() as tmpdir:
                sock_path = os.path.join(tmpdir, "test.sock")
                server = MockTerminalServer(sock_path, AUTH_KEY)
                await server.start()

                try:
                    async with await TerminalClient.connect_to(
                        sock_path, AUTH_KEY
                    ) as client:
                        results = await asyncio.gather(
                            client.get_session_info(),
                            client.get_session_info(),
                            client.get_session_info(),
                        )
                        for info in results:
                            self.assertEqual(info.session_id, "test-session-001")
                finally:
                    await server.stop()

        self.run_async(run())


if __name__ == "__main__":
    unittest.main()
