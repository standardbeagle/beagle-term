#!/usr/bin/env python3
"""A stand-in for an agent's full-screen UI, for the nested-alternate-screens video.

It enters the alternate screen, draws its UI ONCE and then only waits for keys, the way a picker
or an agent's menu does. From inside it, without leaving its screen, it opens:

  e  vim on notes.md                (vim enters an alternate screen of its own: a nested layer)
  s  a shell on a fresh screen      (bash enters one too; run vim in it for a third layer)
  q  quit

It never redraws after a child exits. Whatever brings its screen back is the terminal, not this
program: in BeagleTerm, the daemon's screen restores the layer under the one that ended.
"""
import os, subprocess, sys, termios, tty

ESC = "\033"
W = 64

def out(s):
    sys.stdout.write(s)
    sys.stdout.flush()

def box():
    rows = [
        "",
        "  \033[1;36mRelease assistant\033[0m   \033[2mv0.3.0 · beagle-demo\033[0m",
        "",
        "  Plan",
        "   \033[32m✓\033[0m bump version to 0.3.0",
        "   \033[32m✓\033[0m update CHANGELOG",
        "   \033[33m●\033[0m write release notes   \033[2m← waiting on you\033[0m",
        "   \033[2m○ tag and push\033[0m",
        "",
        "  \033[1me\033[0m edit notes in vim    \033[1ms\033[0m open a shell    \033[1mq\033[0m quit",
        "",
    ]
    s = f"{ESC}[?1049h{ESC}[H{ESC}[2J{ESC}[?25l"
    s += "\033[36m╭" + "─" * W + "╮\033[0m\r\n"
    for left in rows:
        s += "\033[36m│\033[0m" + left + " " * max(0, W - len(strip(left))) + "\033[36m│\033[0m\r\n"
    s += "\033[36m╰" + "─" * W + "╯\033[0m\r\n"
    return s

def strip(s):
    import re
    return re.sub(r"\033\[[0-9;?]*[A-Za-z]", "", s)

SHELL_RC = os.path.expanduser("~/.agent-console-shellrc")

def shell():
    with open(SHELL_RC, "w") as f:
        f.write("[ -f ~/.bashrc ] && . ~/.bashrc\n"
                "printf '\\033[?1049h\\033[H\\033[2J'\n"
                "trap \"printf '\\033[?1049l'\" EXIT\n"
                "echo 'shell opened by Release assistant (exit to go back)'\n")
    subprocess.call(["bash", "--rcfile", SHELL_RC, "-i"])

def main():
    fd = sys.stdin.fileno()
    saved = termios.tcgetattr(fd)
    out(box())
    try:
        while True:
            tty.setraw(fd)
            ch = os.read(fd, 1)
            termios.tcsetattr(fd, termios.TCSADRAIN, saved)
            if ch in (b"q", b"\x03"):
                break
            if ch == b"e":
                subprocess.call(["vim", "notes.md"])
            elif ch == b"s":
                shell()
            # Deliberately no redraw here.
    finally:
        termios.tcsetattr(fd, termios.TCSADRAIN, saved)
        out(f"{ESC}[?25h{ESC}[?1049l")

if __name__ == "__main__":
    main()
