"""Pub/sub event methods for the BeagleTerm Terminal Socket Protocol.

These methods are mixed into TerminalClient via composition. They allow
child processes to publish events, subscribe to topics, and receive
event deliveries from other clients.
"""

from __future__ import annotations

from typing import TYPE_CHECKING, Any, Callable

if TYPE_CHECKING:
    from beagleterm.client import TerminalClient


async def publish(
    client: TerminalClient,
    topic: str,
    data: Any = None,
) -> None:
    """Publish an event to all subscribed clients.

    The publishing client does NOT receive its own event.

    Args:
        client: The connected terminal client.
        topic: Event topic name.
        data: Optional JSON-serializable event payload.
    """
    params: dict[str, Any] = {"topic": topic}
    if data is not None:
        params["data"] = data
    await client._call("event.publish", params)


async def subscribe(
    client: TerminalClient,
    topic: str,
    handler: Callable[[Any], None],
) -> None:
    """Subscribe to events on a topic.

    When an event is published on this topic by another client, the
    handler is called with the event data. Only one handler per topic
    is supported; subscribing again replaces the previous handler.

    Args:
        client: The connected terminal client.
        topic: Event topic to subscribe to.
        handler: Callback receiving the event data.
    """
    client._event_handlers[topic] = handler
    await client._call("event.subscribe", {"topic": topic})


async def unsubscribe(client: TerminalClient, topic: str) -> None:
    """Unsubscribe from events on a topic.

    Args:
        client: The connected terminal client.
        topic: Event topic to unsubscribe from.
    """
    client._event_handlers.pop(topic, None)
    await client._call("event.unsubscribe", {"topic": topic})
