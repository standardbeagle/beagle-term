"""Iframe display methods for the BeagleTerm Terminal Socket Protocol.

These methods are mixed into TerminalClient via composition. They allow
child processes to request an iframe overlay in the terminal UI, send
postMessage data to it, and receive messages back.
"""

from __future__ import annotations

from typing import TYPE_CHECKING, Any, Callable

if TYPE_CHECKING:
    from beagleterm.client import TerminalClient


async def request_srcdoc(
    client: TerminalClient,
    content: str,
    title: str | None = None,
) -> None:
    """Request an iframe overlay with inline HTML content.

    Args:
        client: The connected terminal client.
        content: HTML content for the iframe (srcdoc mode).
        title: Optional title for the iframe overlay.
    """
    params: dict[str, Any] = {"mode": "srcdoc", "content": content}
    if title is not None:
        params["title"] = title
    await client._call("iframe.request", params)


async def request_src(
    client: TerminalClient,
    url: str,
    title: str | None = None,
) -> None:
    """Request an iframe overlay pointing to a localhost URL.

    Args:
        client: The connected terminal client.
        url: Localhost HTTP(S) URL for the iframe (src mode).
        title: Optional title for the iframe overlay.
    """
    params: dict[str, Any] = {"mode": "src", "url": url}
    if title is not None:
        params["title"] = title
    await client._call("iframe.request", params)


async def release_iframe(client: TerminalClient) -> None:
    """Release (close) the iframe overlay.

    Args:
        client: The connected terminal client.
    """
    await client._call("iframe.release")


async def post_message_to_iframe(client: TerminalClient, data: Any) -> None:
    """Send a postMessage to the iframe content.

    Args:
        client: The connected terminal client.
        data: JSON-serializable data to send via postMessage.
    """
    await client._call("iframe.postMessage", {"data": data})


def on_iframe_message(
    client: TerminalClient,
    handler: Callable[[Any], None],
) -> None:
    """Register a handler for messages received from the iframe.

    The handler is called with the postMessage data whenever the iframe
    sends a message to the terminal host. Only one handler can be active
    at a time; calling this again replaces the previous handler.

    Args:
        client: The connected terminal client.
        handler: Callback receiving the message data.
    """
    client._iframe_message_handler = handler
