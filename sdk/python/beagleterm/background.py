"""Background process methods for the BeagleTerm Terminal Socket Protocol.

These methods are mixed into TerminalClient via composition. They allow
child processes to start background tasks managed by the terminal host.
"""

from __future__ import annotations

from typing import TYPE_CHECKING, Any

if TYPE_CHECKING:
    from beagleterm.client import TerminalClient


async def start_background(
    client: TerminalClient,
    command: str,
    args: list[str] | None = None,
    cwd: str | None = None,
) -> str:
    """Start a background process managed by the terminal.

    Args:
        client: The connected terminal client.
        command: Command to execute.
        args: Optional command arguments.
        cwd: Optional working directory.

    Returns:
        The request ID assigned by the terminal host.
    """
    params: dict[str, Any] = {"command": command}
    if args is not None:
        params["args"] = args
    if cwd is not None:
        params["cwd"] = cwd
    result = await client._call("background.start", params)
    return result["requestId"]
