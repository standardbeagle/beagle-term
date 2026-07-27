"""BeagleTerm Terminal Socket Protocol SDK.

Provides an async Python client for communicating with the BeagleTerm
terminal host over JSON-RPC 2.0 on Unix domain sockets.
"""

from beagleterm.client import TerminalClient
from beagleterm.errors import TerminalError
from beagleterm.session import SessionInfo

__all__ = ["TerminalClient", "TerminalError", "SessionInfo"]
