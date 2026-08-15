#!/usr/bin/env python3
"""Mock ACP (Agent Client Protocol) agent for the SSH fixture container.

A Python twin of tests/BeagleTerm.Tests/Fixtures/mock-acp.js. The container has no node, and
the /acp remote path needs a real agent ON THE REMOTE HOST to be verifiable end to end --
without one, an SSH test can only show that the channel reports a failure, never that a
session works.

Speaks newline-delimited JSON-RPC 2.0 over stdio, matching AcpConnection:
  initialize      -> capability result (handshake step 1)
  session/new     -> {"sessionId": ...} (handshake step 2; REQUIRED or create fails)
  session/prompt  -> streams one agent_message_chunk ("Echo: <text>"), then ends the turn
  notifications   -> ignored (no id)

Exits on stdin EOF. No network, no credentials.
Launch with: /acp python3 /usr/local/bin/mock-acp.py
"""
import json
import sys

_session_counter = 0


def send(obj):
    sys.stdout.write(json.dumps(obj) + "\n")
    sys.stdout.flush()


def prompt_text(params):
    blocks = (params or {}).get("prompt")
    if isinstance(blocks, list):
        return "".join(b.get("text", "") for b in blocks if isinstance(b, dict) and b.get("type") == "text")
    return ""


def handle(msg):
    global _session_counter

    msg_id = msg.get("id")
    method = msg.get("method")
    params = msg.get("params") or {}

    # Notifications carry no id and expect no reply (e.g. session/cancel from Abort()).
    if msg_id is None:
        return

    if method == "initialize":
        send({"jsonrpc": "2.0", "id": msg_id,
              "result": {"protocolVersion": 1, "agentCapabilities": {"loadSession": False}}})
    elif method == "session/new":
        _session_counter += 1
        send({"jsonrpc": "2.0", "id": msg_id,
              "result": {"sessionId": "acp-mock-py-%d" % _session_counter}})
    elif method == "session/prompt":
        send({"jsonrpc": "2.0", "method": "session/update",
              "params": {"sessionId": params.get("sessionId"),
                         "update": {"sessionUpdate": "agent_message_chunk",
                                    "content": {"text": "Echo: " + prompt_text(params)}}}})
        send({"jsonrpc": "2.0", "id": msg_id, "result": {"stopReason": "end_turn"}})
    else:
        # Unknown method: reply empty so the handshake can never stall.
        send({"jsonrpc": "2.0", "id": msg_id, "result": {}})


def main():
    # readline(), NOT `for line in sys.stdin`. Iterating the file object uses a read-ahead
    # buffer that does not return until it fills or stdin reaches EOF, so on a pipe the agent
    # never sees the `initialize` request and the client's handshake times out with
    # "Failed to start remote ACP agent: A task was canceled." readline returns per line.
    while True:
        line = sys.stdin.readline()
        if not line:
            break  # EOF: the client closed stdin
        line = line.strip()
        if not line:
            continue
        try:
            handle(json.loads(line))
        except (ValueError, TypeError):
            continue  # skip non-JSON, matching the node mock


if __name__ == "__main__":
    main()
