"""JSON-RPC 2.0 types and serialization for newline-delimited transport."""

from __future__ import annotations

import json
from dataclasses import dataclass, field
from typing import Any


@dataclass(frozen=True, slots=True)
class Request:
    """A JSON-RPC 2.0 request message."""

    method: str
    params: dict[str, Any] | None = None
    id: int | str | None = None

    def serialize(self) -> bytes:
        """Serialize to a newline-delimited JSON bytes line."""
        msg: dict[str, Any] = {"jsonrpc": "2.0", "method": self.method}
        if self.id is not None:
            msg["id"] = self.id
        if self.params is not None:
            msg["params"] = self.params
        return json.dumps(msg, separators=(",", ":")).encode("utf-8") + b"\n"


@dataclass(frozen=True, slots=True)
class Response:
    """A JSON-RPC 2.0 successful response."""

    id: int | str | None
    result: Any


@dataclass(frozen=True, slots=True)
class RPCError:
    """A JSON-RPC 2.0 error object."""

    code: int
    message: str
    data: Any = None


@dataclass(frozen=True, slots=True)
class ErrorResponse:
    """A JSON-RPC 2.0 error response."""

    id: int | str | None
    error: RPCError


@dataclass(frozen=True, slots=True)
class Notification:
    """A JSON-RPC 2.0 notification (server to client, no id)."""

    method: str
    params: dict[str, Any] = field(default_factory=dict)


def deserialize(line: bytes) -> Response | ErrorResponse | Notification:
    """Deserialize a single line of JSON into a JSON-RPC message.

    Raises:
        ValueError: If the line is not valid JSON-RPC 2.0.
    """
    try:
        msg = json.loads(line)
    except json.JSONDecodeError as exc:
        raise ValueError(f"Invalid JSON: {exc}") from exc

    if not isinstance(msg, dict) or msg.get("jsonrpc") != "2.0":
        raise ValueError("Not a JSON-RPC 2.0 message")

    # Notification: has "method" but no "id"
    if "method" in msg and "id" not in msg:
        return Notification(
            method=msg["method"],
            params=msg.get("params", {}),
        )

    # Error response
    if "error" in msg:
        err = msg["error"]
        return ErrorResponse(
            id=msg.get("id"),
            error=RPCError(
                code=err.get("code", -32603),
                message=err.get("message", "Unknown error"),
                data=err.get("data"),
            ),
        )

    # Success response
    if "result" in msg:
        return Response(
            id=msg.get("id"),
            result=msg["result"],
        )

    raise ValueError("Unrecognized JSON-RPC 2.0 message structure")
