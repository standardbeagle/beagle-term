"""Error types for the BeagleTerm Terminal Socket Protocol."""

from __future__ import annotations

from typing import Any

# Standard JSON-RPC 2.0 error codes
PARSE_ERROR = -32700
INVALID_REQUEST = -32600
METHOD_NOT_FOUND = -32601
INVALID_PARAMS = -32602
INTERNAL_ERROR = -32603

# BeagleTerm custom error codes
AUTH_REQUIRED = -32000
AUTH_FAILED = -32001


class TerminalError(Exception):
    """Raised when the terminal host returns a JSON-RPC error response.

    Attributes:
        code: The JSON-RPC error code.
        message: Human-readable error description.
        data: Optional additional error data from the server.
    """

    def __init__(self, code: int, message: str, data: Any = None) -> None:
        self.code = code
        self.message = message
        self.data = data
        super().__init__(f"[{code}] {message}")

    def __repr__(self) -> str:
        return f"TerminalError(code={self.code!r}, message={self.message!r}, data={self.data!r})"
