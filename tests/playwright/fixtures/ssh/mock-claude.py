#!/usr/bin/env python3
"""Mock Claude Code CLI for the SSH fixture container, which has no node: the part of ../mock-claude.js that resuming needs.

It speaks stream-json over stdio and keeps its conversations as the real CLI does (2.1.358): one file per conversation in
~/.claude/projects, in a folder named after the one it was started in.
  initialize                          -> answered, once it has the conversation
  a user message                      -> its init, then "Echo: <text>"
  --resume <id>                       -> goes on with that conversation, from any folder; exit 1 when there is none
  --fork-session --session-id <new>   -> goes on with a copy of it
A conversation that holds the words "mock: do not resume" is there and cannot be read.

It is not on the PATH: the spec that needs it links it as `claude`. No network, no credentials.
"""
import json
import os
import re
import subprocess
import sys
import uuid
from datetime import datetime, timezone
from pathlib import Path

PROJECTS = Path.home() / ".claude" / "projects"


def option(name):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv[:-1] else None


def send(obj):
    sys.stdout.write(json.dumps(obj) + "\n")
    sys.stdout.flush()


if "--version" in sys.argv:
    print("2.1.358 (Claude Code)")
    sys.exit(0)

resumed = option("--resume")
forks = "--fork-session" in sys.argv
session = (option("--session-id") if forks else resumed) or option("--session-id") or str(uuid.uuid4())
transcript = PROJECTS / re.sub(r"[^a-zA-Z0-9]", "-", os.getcwd()) / (session + ".jsonl")

if resumed:
    found = next(PROJECTS.glob("*/" + resumed + ".jsonl"), None)
    if found is None or "mock: do not resume" in found.read_text():
        message = "No conversation found with session ID: " + resumed
        send({"type": "result", "subtype": "error_during_execution", "is_error": True, "errors": [message]})
        sys.stderr.write(message + "\n")
        sys.exit(1)
    if forks:
        transcript.parent.mkdir(parents=True, exist_ok=True)
        transcript.write_text(found.read_text().replace(resumed, session))
    else:
        transcript = found


def branch():
    git = subprocess.run(["git", "branch", "--show-current"], capture_output=True, text=True, check=False)
    return (git.stdout.strip() or "HEAD") if git.returncode == 0 else None


def record(role, content):
    transcript.parent.mkdir(parents=True, exist_ok=True)
    with transcript.open("a") as kept:
        kept.write(json.dumps({"type": role, "isSidechain": False, "sessionId": session, "cwd": os.getcwd(), "gitBranch": branch(),
                               "timestamp": datetime.now(timezone.utc).isoformat(), "message": {"role": role, "content": content}}) + "\n")


def init():
    send({"type": "system", "subtype": "init", "session_id": session, "model": "mock-claude-test", "cwd": os.getcwd(), "tools": []})


for line in sys.stdin:
    try:
        msg = json.loads(line)
    except ValueError:
        continue
    if msg.get("type") == "control_request":
        send({"type": "control_response", "response": {"subtype": "success", "request_id": msg.get("request_id"), "response": {}}})
    elif msg.get("type") == "user":
        content = (msg.get("message") or {}).get("content")
        text = content if isinstance(content, str) else "".join(b.get("text", "") for b in content or [] if isinstance(b, dict))
        # As the real CLI does, driven over stream-json: with each turn, never before the first prompt. Sent as it starts, a
        # thread's conversation was named before the daemon knew whose thread it is, and never again.
        init()
        record("user", text)
        answer = [{"type": "text", "text": "Echo: " + text}]
        record("assistant", answer)
        send({"type": "assistant", "session_id": session,
              "message": {"model": "mock-claude-test", "id": "msg_" + uuid.uuid4().hex, "type": "message", "role": "assistant", "content": answer}})
        send({"type": "result", "subtype": "success", "is_error": False, "result": "Echo: " + text, "session_id": session})
