#!/usr/bin/env python3
"""BeagleTerm System Stats Demo.

Demonstrates the BeagleTerm Terminal Socket Protocol iframe feature.
Runs as a command inside a BeagleTerm PTY session, displaying ANSI art
in the terminal AND opening a canvas-based interactive dashboard in an
iframe overlay.

Three concurrent activities:
  1. ANSI terminal display — CPU bars, memory gauge, process table
  2. Iframe dashboard — rich HTML/Canvas with animated interactive graphs
  3. Data bridge — streams live stats from the app to the iframe

Works standalone (without BeagleTerm) for the terminal display portion.
When BEAGLE_TERMINAL_SOCKET is set, also opens the iframe dashboard.
"""

from __future__ import annotations

import json
import os
import signal
import sys
import threading
import time
from pathlib import Path

from ansi import (
    BLUE,
    CYAN,
    DARK_GRAY,
    DIM_GRAY,
    GRAY,
    MAGENTA,
    WHITE,
    bold,
    clear_screen,
    dim,
    draw_bar,
    draw_box,
    draw_gauge,
    draw_sparkline,
    draw_table,
    format_bytes,
    format_bytes_rate,
    hide_cursor,
    move_cursor,
    reset_color,
    set_color,
    set_title,
    show_cursor,
    usage_color,
    write,
)
from protocol import MockTerminalSocket, TerminalSocket, create_client
from stats import collect_all, get_cpu_percent

# ---------------------------------------------------------------------------
# Constants
# ---------------------------------------------------------------------------

REFRESH_INTERVAL = 1.0  # seconds
DASHBOARD_HTML_PATH = Path(__file__).parent / "dashboard.html"

# ---------------------------------------------------------------------------
# Terminal layout
# ---------------------------------------------------------------------------

def get_terminal_size() -> tuple[int, int]:
    """Return (columns, rows) of the terminal."""
    try:
        cols, rows = os.get_terminal_size()
        return (cols, rows)
    except OSError:
        return (120, 40)


# ---------------------------------------------------------------------------
# ANSI rendering
# ---------------------------------------------------------------------------

# History buffers for sparklines
_cpu_avg_history: list[float] = []
_net_sent_rates: list[float] = []
_net_recv_rates: list[float] = []
_prev_net_sent: int = 0
_prev_net_recv: int = 0
_prev_net_time: float = 0.0


def render_header(cols: int) -> str:
    """Render the top header bar."""
    title = " BeagleTerm System Stats "
    left_pad = (cols - len(title)) // 2
    buf = []
    buf.append(move_cursor(1, 1))
    buf.append(set_color(fg=0, bg=CYAN))
    buf.append(" " * cols)
    buf.append(move_cursor(left_pad, 1))
    buf.append(bold() + title)
    buf.append(reset_color())
    return "".join(buf)


def render_cpu_panel(x: int, y: int, w: int, h: int, data: dict) -> str:
    """Render the CPU cores panel."""
    buf = []
    buf.append(draw_box(x, y, w, h, title="CPU Cores", color=CYAN))

    cpu = data.get("cpu", [])
    if not cpu:
        return "".join(buf)

    num_cores = len(cpu)
    inner_y = y + 1
    inner_x = x + 2
    bar_w = w - 18  # label + percentage

    for i in range(min(num_cores, h - 2)):
        label = f"C{i:>2}"
        buf.append(draw_bar(
            inner_x, inner_y + i, bar_w,
            cpu[i], 100.0,
            label=label,
        ))

    # Average
    avg = sum(cpu) / len(cpu)
    _cpu_avg_history.append(avg)
    if len(_cpu_avg_history) > 60:
        _cpu_avg_history.pop(0)

    return "".join(buf)


def render_memory_panel(x: int, y: int, w: int, h: int, data: dict) -> str:
    """Render the memory panel."""
    buf = []
    buf.append(draw_box(x, y, w, h, title="Memory", color=MAGENTA))

    mem = data.get("memory", {})
    total = mem.get("total", 0)
    used = mem.get("used", 0)
    available = mem.get("available", 0)
    pct = mem.get("percent", 0)

    inner_x = x + 2
    inner_y = y + 1

    # Large gauge bar
    buf.append(draw_gauge(inner_x, inner_y, w - 4, pct, "USED", 100))

    # Details
    buf.append(move_cursor(inner_x, inner_y + 2))
    buf.append(set_color(fg=GRAY))
    buf.append(f"Total:     {format_bytes(total):>10}")
    buf.append(move_cursor(inner_x, inner_y + 3))
    buf.append(f"Used:      {format_bytes(used):>10}")
    buf.append(move_cursor(inner_x, inner_y + 4))
    buf.append(f"Available: {format_bytes(available):>10}")
    buf.append(reset_color())

    return "".join(buf)


def render_load_panel(x: int, y: int, w: int, h: int, data: dict) -> str:
    """Render the load average and CPU sparkline panel."""
    buf = []
    buf.append(draw_box(x, y, w, h, title="Load / History", color=BLUE))

    load = data.get("load", [0, 0, 0])
    inner_x = x + 2
    inner_y = y + 1

    buf.append(move_cursor(inner_x, inner_y))
    buf.append(set_color(fg=GRAY))
    buf.append(f"Load: ")
    for i, label in enumerate(["1m", "5m", "15m"]):
        color = usage_color(load[i] / max(os.cpu_count() or 1, 1) * 100)
        buf.append(set_color(fg=color) + bold())
        buf.append(f"{load[i]:.2f}")
        buf.append(reset_color() + set_color(fg=GRAY))
        if i < 2:
            buf.append(" | ")
    buf.append(reset_color())

    # Sparkline of CPU avg
    if len(_cpu_avg_history) > 1:
        buf.append(move_cursor(inner_x, inner_y + 2))
        buf.append(set_color(fg=GRAY) + "CPU: " + reset_color())
        buf.append(draw_sparkline(
            inner_x + 5, inner_y + 2, w - 9,
            _cpu_avg_history,
            color=CYAN,
            min_val=0,
            max_val=100,
        ))

    return "".join(buf)


def render_network_panel(x: int, y: int, w: int, h: int, data: dict) -> str:
    """Render the network I/O panel."""
    global _prev_net_sent, _prev_net_recv, _prev_net_time
    buf = []
    buf.append(draw_box(x, y, w, h, title="Network I/O", color=34))

    net = data.get("network", {})
    bs = net.get("bytes_sent", 0)
    br = net.get("bytes_recv", 0)
    now = time.time()

    sent_rate = 0.0
    recv_rate = 0.0
    if _prev_net_time > 0:
        dt = now - _prev_net_time
        if dt > 0:
            sent_rate = max(0, (bs - _prev_net_sent) / dt)
            recv_rate = max(0, (br - _prev_net_recv) / dt)
    _prev_net_sent = bs
    _prev_net_recv = br
    _prev_net_time = now

    _net_sent_rates.append(sent_rate)
    _net_recv_rates.append(recv_rate)
    if len(_net_sent_rates) > 60:
        _net_sent_rates.pop(0)
    if len(_net_recv_rates) > 60:
        _net_recv_rates.pop(0)

    inner_x = x + 2
    inner_y = y + 1

    buf.append(move_cursor(inner_x, inner_y))
    buf.append(set_color(fg=34) + "\u2191 " + format_bytes_rate(sent_rate))
    buf.append("  ")
    buf.append(set_color(fg=35) + "\u2193 " + format_bytes_rate(recv_rate))
    buf.append(reset_color())

    # Sparklines
    spark_w = w - 12
    if len(_net_sent_rates) > 1:
        buf.append(move_cursor(inner_x, inner_y + 2))
        buf.append(set_color(fg=GRAY) + "Sent:" + reset_color())
        buf.append(draw_sparkline(inner_x + 6, inner_y + 2, spark_w, _net_sent_rates, color=CYAN))

    if len(_net_recv_rates) > 1:
        buf.append(move_cursor(inner_x, inner_y + 3))
        buf.append(set_color(fg=GRAY) + "Recv:" + reset_color())
        buf.append(draw_sparkline(inner_x + 6, inner_y + 3, spark_w, _net_recv_rates, color=34))

    # Totals
    buf.append(move_cursor(inner_x, inner_y + 5))
    buf.append(set_color(fg=DIM_GRAY))
    buf.append(f"Total: \u2191{format_bytes(bs)}  \u2193{format_bytes(br)}")
    buf.append(reset_color())

    return "".join(buf)


def render_process_panel(x: int, y: int, w: int, h: int, data: dict) -> str:
    """Render the top processes panel."""
    buf = []
    buf.append(draw_box(x, y, w, h, title="Top Processes", color=MAGENTA))

    procs = data.get("processes", [])
    if not procs:
        return "".join(buf)

    headers = ["PID", "NAME", "CPU%", "MEM%"]
    col_widths = [8, w - 28, 8, 8]

    rows = []
    for p in procs[:h - 3]:
        rows.append([
            str(p["pid"]),
            p["name"][:col_widths[1] - 2],
            f"{p['cpu_percent']:5.1f}",
            f"{p['memory_percent']:5.1f}",
        ])

    buf.append(draw_table(
        x + 2, y + 1,
        headers, rows,
        col_widths=col_widths,
        header_color=MAGENTA,
        max_rows=h - 3,
    ))

    return "".join(buf)


def render_disk_panel(x: int, y: int, w: int, h: int, data: dict) -> str:
    """Render the disk usage panel."""
    buf = []
    buf.append(draw_box(x, y, w, h, title="Disk", color=208))

    disks = data.get("disk", [])
    inner_x = x + 2
    inner_y = y + 1

    for i, d in enumerate(disks[:h - 2]):
        mount = d["mount"][:12]
        pct = d["percent"]
        buf.append(draw_bar(
            inner_x, inner_y + i, w - 20,
            pct, 100.0,
            label=f"{mount:<12}",
        ))

    return "".join(buf)


def render_status_bar(cols: int, rows: int, has_socket: bool, data: dict) -> str:
    """Render the bottom status bar."""
    buf = []
    buf.append(move_cursor(1, rows))
    buf.append(set_color(fg=0, bg=DIM_GRAY))
    buf.append(" " * cols)
    buf.append(move_cursor(2, rows))

    if has_socket:
        buf.append(set_color(fg=CYAN, bg=DIM_GRAY) + bold())
        buf.append("\u25cf CONNECTED")
    else:
        buf.append(set_color(fg=GRAY, bg=DIM_GRAY) + dim())
        buf.append("\u25cb STANDALONE")

    ts = data.get("timestamp", 0)
    if ts:
        time_str = time.strftime("%H:%M:%S", time.localtime(ts))
        buf.append(move_cursor(cols - len(time_str) - 1, rows))
        buf.append(set_color(fg=GRAY, bg=DIM_GRAY))
        buf.append(time_str)

    buf.append(reset_color())
    return "".join(buf)


def render_frame(data: dict, has_socket: bool) -> None:
    """Render a complete frame of the ANSI terminal display."""
    cols, rows = get_terminal_size()

    # Minimum size check
    if cols < 60 or rows < 20:
        write(clear_screen())
        write(move_cursor(1, 1))
        write(set_color(fg=196) + "Terminal too small. Need at least 60x20." + reset_color())
        return

    buf: list[str] = []

    # Header
    buf.append(render_header(cols))

    # Calculate layout
    cpu_count = len(data.get("cpu", []))
    left_w = max(40, cols // 2)
    right_w = cols - left_w
    panel_y = 2
    available_h = rows - 3  # header + status bar

    # Left column: CPU + Memory + Load
    cpu_h = min(cpu_count + 2, available_h // 2)
    mem_h = 7
    load_h = 5
    disk_h = max(3, len(data.get("disk", [])) + 2)

    buf.append(render_cpu_panel(1, panel_y, left_w, cpu_h, data))
    buf.append(render_memory_panel(1, panel_y + cpu_h, left_w, mem_h, data))

    remaining_left = available_h - cpu_h - mem_h
    if remaining_left >= load_h + disk_h:
        buf.append(render_load_panel(1, panel_y + cpu_h + mem_h, left_w, load_h, data))
        buf.append(render_disk_panel(1, panel_y + cpu_h + mem_h + load_h, left_w, min(disk_h, remaining_left - load_h), data))
    elif remaining_left >= load_h:
        buf.append(render_load_panel(1, panel_y + cpu_h + mem_h, left_w, load_h, data))
    elif remaining_left >= disk_h:
        buf.append(render_disk_panel(1, panel_y + cpu_h + mem_h, left_w, disk_h, data))

    # Right column: Processes + Network
    right_x = left_w + 1
    net_h = 8
    proc_h = max(8, available_h - net_h)

    buf.append(render_process_panel(right_x, panel_y, right_w, proc_h, data))
    buf.append(render_network_panel(right_x, panel_y + proc_h, right_w, net_h, data))

    # Status bar
    buf.append(render_status_bar(cols, rows, has_socket, data))

    write("".join(buf))


# ---------------------------------------------------------------------------
# Main loop
# ---------------------------------------------------------------------------

_running = True


def signal_handler(sig: int, frame) -> None:
    global _running
    _running = False


def main() -> None:
    global _running

    signal.signal(signal.SIGINT, signal_handler)
    signal.signal(signal.SIGTERM, signal_handler)

    # Set terminal title
    write(set_title("BeagleTerm Stats"))

    # Create socket client (real or mock)
    client = create_client()
    has_socket = isinstance(client, TerminalSocket)

    if has_socket:
        try:
            client.connect()
            client.authenticate()
        except Exception as e:
            print(f"Warning: Could not connect to BeagleTerm socket: {e}", file=sys.stderr)
            has_socket = False
            client = MockTerminalSocket()
            client.connect()

    # Load dashboard HTML and request iframe
    if has_socket:
        try:
            html_content = DASHBOARD_HTML_PATH.read_text(encoding="utf-8")
            client.iframe_request_srcdoc(html_content, title="System Stats Dashboard")
        except Exception as e:
            print(f"Warning: Could not load dashboard: {e}", file=sys.stderr)

    # Initial CPU read to seed delta calculation
    get_cpu_percent()
    time.sleep(0.2)

    # Setup terminal
    write(hide_cursor())
    write(clear_screen())

    try:
        while _running:
            loop_start = time.monotonic()

            # Collect stats
            data = collect_all()

            # Render ANSI terminal display
            render_frame(data, has_socket)

            # Send data to iframe via postMessage
            if has_socket:
                try:
                    client.post_message(data)
                except Exception:
                    pass  # Non-fatal: iframe might not be ready yet

            # Sleep for remainder of interval
            elapsed = time.monotonic() - loop_start
            sleep_time = max(0, REFRESH_INTERVAL - elapsed)
            if sleep_time > 0 and _running:
                time.sleep(sleep_time)

    finally:
        # Cleanup
        write(show_cursor())
        write(clear_screen())
        write(move_cursor(1, 1))
        write(reset_color())

        if has_socket:
            try:
                client.iframe_release()
            except Exception:
                pass
            try:
                client.close()
            except Exception:
                pass

        print("BeagleTerm Stats exited.")


if __name__ == "__main__":
    main()
