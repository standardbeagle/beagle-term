"""Session information types for the BeagleTerm Terminal Socket Protocol."""

from __future__ import annotations

from dataclasses import dataclass


@dataclass(frozen=True, slots=True)
class SessionInfo:
    """Information about the current terminal session.

    Attributes:
        session_id: Unique session identifier.
        socket_path: Filesystem path of the Unix domain socket.
        connected_clients: Number of currently connected clients.
    """

    session_id: str
    socket_path: str
    connected_clients: int
