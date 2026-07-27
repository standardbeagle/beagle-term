"""Async client for the BeagleTerm Terminal Socket Protocol.

Connects to the terminal host over a Unix domain socket and communicates
using JSON-RPC 2.0 with newline-delimited framing.
"""

from __future__ import annotations

import asyncio
import os
from typing import Any, Callable

from beagleterm import background, events, iframe
from beagleterm.errors import TerminalError
from beagleterm.jsonrpc import (
    ErrorResponse,
    Notification,
    Request,
    Response,
    deserialize,
)
from beagleterm.session import SessionInfo


class TerminalClient:
    """Async client for communicating with the BeagleTerm terminal host.

    Use ``connect()`` or ``connect_to()`` to create a connected instance.
    Supports use as an async context manager for automatic cleanup.

    Example::

        async with await TerminalClient.connect() as client:
            info = await client.get_session_info()
            print(info.session_id)
    """

    def __init__(self) -> None:
        self._reader: asyncio.StreamReader | None = None
        self._writer: asyncio.StreamWriter | None = None
        self._next_id: int = 0
        self._pending: dict[int | str, asyncio.Future[Any]] = {}
        self._read_task: asyncio.Task[None] | None = None
        self._closed: bool = False

        # Notification handlers
        self._event_handlers: dict[str, Callable[[Any], None]] = {}
        self._iframe_message_handler: Callable[[Any], None] | None = None

    @classmethod
    async def connect(cls) -> TerminalClient:
        """Connect using environment variables.

        Reads ``BEAGLE_TERMINAL_SOCKET`` for the socket path and
        ``BEAGLE_TERMINAL_AUTH`` for the authentication key.

        Raises:
            EnvironmentError: If the required environment variables are not set.
            TerminalError: If authentication fails.
            ConnectionError: If the socket connection fails.
        """
        socket_path = os.environ.get("BEAGLE_TERMINAL_SOCKET")
        auth_key = os.environ.get("BEAGLE_TERMINAL_AUTH")

        if not socket_path:
            raise EnvironmentError(
                "BEAGLE_TERMINAL_SOCKET environment variable is not set"
            )
        if not auth_key:
            raise EnvironmentError(
                "BEAGLE_TERMINAL_AUTH environment variable is not set"
            )

        return await cls.connect_to(socket_path, auth_key)

    @classmethod
    async def connect_to(cls, socket_path: str, auth_key: str) -> TerminalClient:
        """Connect with explicit socket path and authentication key.

        Args:
            socket_path: Filesystem path to the Unix domain socket.
            auth_key: Authentication key for the terminal session.

        Raises:
            TerminalError: If authentication fails.
            ConnectionError: If the socket connection fails.
        """
        client = cls()
        try:
            client._reader, client._writer = await asyncio.open_unix_connection(
                socket_path
            )
        except (OSError, ConnectionRefusedError) as exc:
            raise ConnectionError(
                f"Failed to connect to terminal socket at {socket_path}: {exc}"
            ) from exc

        # Start background reader before auth so we can receive the response
        client._read_task = asyncio.create_task(
            client._read_loop(), name="beagleterm-reader"
        )

        # Authenticate -- clean up on failure
        try:
            await client._call("auth", {"key": auth_key})
        except BaseException:
            await client.close()
            raise

        return client

    async def close(self) -> None:
        """Close the connection and clean up resources."""
        if self._closed:
            return
        self._closed = True

        # Cancel the read loop
        if self._read_task is not None and not self._read_task.done():
            self._read_task.cancel()
            try:
                await self._read_task
            except asyncio.CancelledError:
                pass

        # Close the writer (which closes the underlying socket)
        if self._writer is not None:
            try:
                self._writer.close()
                await self._writer.wait_closed()
            except OSError:
                pass

        # Cancel all pending futures
        for future in self._pending.values():
            if not future.done():
                future.cancel()
        self._pending.clear()

    async def __aenter__(self) -> TerminalClient:
        return self

    async def __aexit__(
        self,
        exc_type: type[BaseException] | None,
        exc_val: BaseException | None,
        exc_tb: Any,
    ) -> None:
        await self.close()

    # --- Protocol methods ---

    async def get_session_info(self) -> SessionInfo:
        """Get information about the current terminal session."""
        result = await self._call("session.info")
        return SessionInfo(
            session_id=result["sessionId"],
            socket_path=result["socketPath"],
            connected_clients=result["connectedClients"],
        )

    async def request_srcdoc(
        self, content: str, title: str | None = None
    ) -> None:
        """Request an iframe overlay with inline HTML content."""
        await iframe.request_srcdoc(self, content, title)

    async def request_src(self, url: str, title: str | None = None) -> None:
        """Request an iframe overlay pointing to a localhost URL."""
        await iframe.request_src(self, url, title)

    async def release_iframe(self) -> None:
        """Release (close) the iframe overlay."""
        await iframe.release_iframe(self)

    async def post_message_to_iframe(self, data: Any) -> None:
        """Send a postMessage to the iframe content."""
        await iframe.post_message_to_iframe(self, data)

    def on_iframe_message(self, handler: Callable[[Any], None]) -> None:
        """Register a handler for messages received from the iframe."""
        iframe.on_iframe_message(self, handler)

    async def publish(self, topic: str, data: Any = None) -> None:
        """Publish an event to all subscribed clients."""
        await events.publish(self, topic, data)

    async def subscribe(
        self, topic: str, handler: Callable[[Any], None]
    ) -> None:
        """Subscribe to events on a topic."""
        await events.subscribe(self, topic, handler)

    async def unsubscribe(self, topic: str) -> None:
        """Unsubscribe from events on a topic."""
        await events.unsubscribe(self, topic)

    async def start_background(
        self,
        command: str,
        args: list[str] | None = None,
        cwd: str | None = None,
    ) -> str:
        """Start a background process managed by the terminal.

        Returns:
            The request ID assigned by the terminal host.
        """
        return await background.start_background(self, command, args, cwd)

    # --- Internal transport ---

    async def _call(
        self,
        method: str,
        params: dict[str, Any] | None = None,
    ) -> Any:
        """Send a JSON-RPC request and wait for the response.

        Args:
            method: The RPC method name.
            params: Optional parameters dictionary.

        Returns:
            The result field from the JSON-RPC response.

        Raises:
            TerminalError: If the server returns an error response.
            ConnectionError: If the connection is closed.
        """
        if self._closed or self._writer is None:
            raise ConnectionError("Client is not connected")

        request_id = self._next_id
        self._next_id += 1

        future: asyncio.Future[Any] = asyncio.get_running_loop().create_future()
        self._pending[request_id] = future

        request = Request(method=method, params=params, id=request_id)
        try:
            self._writer.write(request.serialize())
            await self._writer.drain()
        except OSError as exc:
            self._pending.pop(request_id, None)
            raise ConnectionError(f"Failed to send request: {exc}") from exc

        try:
            return await future
        except asyncio.CancelledError:
            self._pending.pop(request_id, None)
            raise

    async def _read_loop(self) -> None:
        """Background task that reads lines from the socket and dispatches them."""
        assert self._reader is not None

        try:
            while not self._closed:
                line = await self._reader.readline()
                if not line:
                    break  # EOF

                try:
                    msg = deserialize(line)
                except ValueError:
                    continue  # Skip malformed messages

                if isinstance(msg, Response):
                    future = self._pending.pop(msg.id, None)
                    if future is not None and not future.done():
                        future.set_result(msg.result)

                elif isinstance(msg, ErrorResponse):
                    future = self._pending.pop(msg.id, None)
                    if future is not None and not future.done():
                        future.set_exception(
                            TerminalError(
                                code=msg.error.code,
                                message=msg.error.message,
                                data=msg.error.data,
                            )
                        )

                elif isinstance(msg, Notification):
                    self._dispatch_notification(msg)

        except asyncio.CancelledError:
            pass
        except OSError:
            pass
        finally:
            # On disconnect, fail all pending requests
            for future in self._pending.values():
                if not future.done():
                    future.set_exception(
                        ConnectionError("Connection closed unexpectedly")
                    )
            self._pending.clear()

    def _dispatch_notification(self, notification: Notification) -> None:
        """Route a server notification to the appropriate handler."""
        if notification.method == "event.delivery":
            topic = notification.params.get("topic")
            data = notification.params.get("data")
            if topic is not None:
                handler = self._event_handlers.get(topic)
                if handler is not None:
                    handler(data)

        elif notification.method == "iframe.message":
            data = notification.params.get("data")
            if self._iframe_message_handler is not None:
                self._iframe_message_handler(data)
