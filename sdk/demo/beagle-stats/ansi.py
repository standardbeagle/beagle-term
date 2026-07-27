"""ANSI art rendering engine for terminal-based system stats display.

Provides primitives for drawing box-art frames, horizontal bars, gauges,
sparklines, and tables using Unicode box-drawing, block, and braille
characters with 256-color ANSI escape sequences.
"""

from __future__ import annotations

import sys
from typing import List, Optional, Sequence, Tuple

# ---------------------------------------------------------------------------
# ANSI escape helpers
# ---------------------------------------------------------------------------

ESC = "\033["


def move_cursor(x: int, y: int) -> str:
    """Move cursor to (x, y) where x=column (1-based), y=row (1-based)."""
    return f"{ESC}{y};{x}H"


def set_color(fg: Optional[int] = None, bg: Optional[int] = None) -> str:
    """Set 256-color foreground and/or background."""
    parts: list[str] = []
    if fg is not None:
        parts.append(f"{ESC}38;5;{fg}m")
    if bg is not None:
        parts.append(f"{ESC}48;5;{bg}m")
    return "".join(parts)


def reset_color() -> str:
    return f"{ESC}0m"


def bold() -> str:
    return f"{ESC}1m"


def dim() -> str:
    return f"{ESC}2m"


def italic() -> str:
    return f"{ESC}3m"


def underline() -> str:
    return f"{ESC}4m"


def clear_screen() -> str:
    return f"{ESC}2J{ESC}H"


def hide_cursor() -> str:
    return f"{ESC}?25l"


def show_cursor() -> str:
    return f"{ESC}?25h"


def clear_line() -> str:
    return f"{ESC}2K"


def set_title(title: str) -> str:
    return f"\033]0;{title}\007"


# ---------------------------------------------------------------------------
# Color gradient helpers (256-color palette)
# ---------------------------------------------------------------------------

# Usage gradient: green (34) -> yellow (226) -> red (196)
_GRADIENT_COLORS = [
    34, 34, 35, 35, 36, 36,       # 0-29%  green tones
    70, 70, 106, 106, 142, 142,    # 30-59% yellow-green
    178, 178, 214, 214, 208, 208,  # 60-89% orange
    202, 196,                       # 90-100% red
]


def usage_color(percent: float) -> int:
    """Return a 256-color code for a usage percentage (0-100)."""
    idx = int(min(99, max(0, percent)) / 100 * (len(_GRADIENT_COLORS) - 1))
    return _GRADIENT_COLORS[idx]


def gradient_color(value: float, min_val: float = 0, max_val: float = 100) -> int:
    """Map a value in [min_val, max_val] to the usage color gradient."""
    if max_val <= min_val:
        return _GRADIENT_COLORS[0]
    pct = (value - min_val) / (max_val - min_val) * 100
    return usage_color(pct)


# Neon accent colors matching the dashboard theme
CYAN = 51      # #00fff2
MAGENTA = 200  # #ff00e5
BLUE = 27      # #0066ff
WHITE = 255
GRAY = 245
DARK_GRAY = 238
DIM_GRAY = 235


# ---------------------------------------------------------------------------
# Box drawing
# ---------------------------------------------------------------------------

# Box characters: ┌ ─ ┐ │ └ ┘ ┬ ┴ ├ ┤ ┼
BOX_TL = "\u250c"
BOX_TR = "\u2510"
BOX_BL = "\u2514"
BOX_BR = "\u2518"
BOX_H = "\u2500"
BOX_V = "\u2502"
BOX_T_DOWN = "\u252c"
BOX_T_UP = "\u2534"
BOX_T_RIGHT = "\u251c"
BOX_T_LEFT = "\u2524"
BOX_CROSS = "\u253c"

# Double-line variants for emphasis
DBOX_TL = "\u2554"
DBOX_TR = "\u2557"
DBOX_BL = "\u255a"
DBOX_BR = "\u255d"
DBOX_H = "\u2550"
DBOX_V = "\u2551"


def draw_box(
    x: int, y: int, width: int, height: int,
    title: Optional[str] = None,
    color: int = CYAN,
    double: bool = False,
) -> str:
    """Draw a box-drawing character frame.

    Args:
        x: Column (1-based).
        y: Row (1-based).
        width: Total width including borders.
        height: Total height including borders.
        title: Optional title string to show in the top border.
        color: 256-color for the border.
        double: Use double-line box characters.
    """
    tl = DBOX_TL if double else BOX_TL
    tr = DBOX_TR if double else BOX_TR
    bl = DBOX_BL if double else BOX_BL
    br = DBOX_BR if double else BOX_BR
    h = DBOX_H if double else BOX_H
    v = DBOX_V if double else BOX_V

    buf: list[str] = [set_color(fg=color)]

    # Top border
    buf.append(move_cursor(x, y))
    if title:
        title_str = f" {title} "
        fill_len = width - 2 - len(title_str)
        left_fill = 2
        right_fill = fill_len - left_fill
        buf.append(tl + h * left_fill + reset_color() + bold() + set_color(fg=WHITE) + title_str + reset_color() + set_color(fg=color) + h * max(0, right_fill) + tr)
    else:
        buf.append(tl + h * (width - 2) + tr)

    # Side borders
    for row in range(1, height - 1):
        buf.append(move_cursor(x, y + row))
        buf.append(v)
        buf.append(move_cursor(x + width - 1, y + row))
        buf.append(v)

    # Bottom border
    buf.append(move_cursor(x, y + height - 1))
    buf.append(bl + h * (width - 2) + br)

    buf.append(reset_color())
    return "".join(buf)


# ---------------------------------------------------------------------------
# Block-character bar chart
# ---------------------------------------------------------------------------

# Block characters from thin to full
BLOCKS = " \u258f\u258e\u258d\u258c\u258b\u258a\u2589\u2588"


def draw_bar(
    x: int, y: int, width: int,
    value: float, max_value: float = 100.0,
    color: Optional[int] = None,
    label: Optional[str] = None,
    show_pct: bool = True,
) -> str:
    """Draw a horizontal bar chart using block characters.

    Args:
        x: Column.
        y: Row.
        width: Total width for the bar (not counting label/percentage).
        value: Current value.
        max_value: Maximum value.
        color: 256-color for the bar. If None, uses usage gradient.
        label: Optional label to show before the bar.
        show_pct: Show percentage value after the bar.
    """
    if color is None:
        pct = (value / max_value * 100) if max_value > 0 else 0
        color = usage_color(pct)

    ratio = min(1.0, max(0.0, value / max_value)) if max_value > 0 else 0
    filled_width = ratio * width
    full_blocks = int(filled_width)
    frac = filled_width - full_blocks
    frac_idx = int(frac * 8)

    buf: list[str] = []
    buf.append(move_cursor(x, y))

    if label:
        buf.append(set_color(fg=GRAY) + label + " " + reset_color())

    buf.append(set_color(fg=color))
    buf.append(BLOCKS[8] * full_blocks)
    if full_blocks < width:
        buf.append(BLOCKS[frac_idx])
        remaining = width - full_blocks - 1
        buf.append(set_color(fg=DIM_GRAY) + BLOCKS[1] * remaining)
    buf.append(reset_color())

    if show_pct:
        pct = (value / max_value * 100) if max_value > 0 else 0
        pct_str = f" {pct:5.1f}%"
        pct_color = color
        buf.append(set_color(fg=pct_color) + bold() + pct_str + reset_color())

    return "".join(buf)


# ---------------------------------------------------------------------------
# ASCII gauge (semicircle arc)
# ---------------------------------------------------------------------------

def draw_gauge(
    x: int, y: int, width: int, value: float, label: str = "",
    max_value: float = 100.0,
) -> str:
    """Draw a compact horizontal gauge with label and value."""
    buf: list[str] = []
    pct = (value / max_value * 100) if max_value > 0 else 0
    color = usage_color(pct)

    bar_w = width - 12  # leave room for label and value
    if bar_w < 4:
        bar_w = 4

    buf.append(move_cursor(x, y))
    buf.append(set_color(fg=GRAY))
    buf.append(f"{label:<6}")
    buf.append(set_color(fg=DIM_GRAY) + "[" + reset_color())

    filled = int(pct / 100 * bar_w)
    buf.append(set_color(fg=color))
    buf.append(BLOCKS[8] * filled)
    buf.append(set_color(fg=DIM_GRAY))
    buf.append("\u2500" * (bar_w - filled))
    buf.append("]" + reset_color())

    buf.append(set_color(fg=color) + bold())
    buf.append(f" {pct:5.1f}%")
    buf.append(reset_color())

    return "".join(buf)


# ---------------------------------------------------------------------------
# Sparkline using braille characters
# ---------------------------------------------------------------------------

# Braille patterns for sparklines (2-dot height per character)
# We map values to 0-7 levels within each character cell
_BRAILLE_BASE = 0x2800
# Bottom dot: 0x40 (left), 0x80 (right)
# Mid-low:    0x04 (left), 0x20 (right)
# Mid-high:   0x02 (left), 0x10 (right)
# Top:        0x01 (left), 0x08 (right)
_BRAILLE_LEFT  = [0x00, 0x40, 0x44, 0x46, 0x06, 0x07, 0x07, 0x47, 0x47]
_BRAILLE_RIGHT = [0x00, 0x80, 0xA0, 0xA0, 0xB0, 0xB8, 0xB8, 0xB8, 0xB8]

# Simplified: use block heights for sparklines
SPARK_CHARS = " \u2581\u2582\u2583\u2584\u2585\u2586\u2587\u2588"


def draw_sparkline(
    x: int, y: int, width: int,
    values: Sequence[float],
    color: int = CYAN,
    min_val: Optional[float] = None,
    max_val: Optional[float] = None,
) -> str:
    """Draw a mini sparkline using block characters.

    Args:
        x: Column.
        y: Row.
        width: Width in characters.
        values: Data points. Last `width` values are used.
        color: 256-color.
        min_val: Minimum value for scaling. Auto if None.
        max_val: Maximum value for scaling. Auto if None.
    """
    data = list(values)[-width:]
    if not data:
        return move_cursor(x, y) + " " * width

    lo = min_val if min_val is not None else min(data)
    hi = max_val if max_val is not None else max(data)
    span = hi - lo if hi > lo else 1.0

    buf: list[str] = [move_cursor(x, y), set_color(fg=color)]
    # Pad with spaces if we have fewer values than width
    padding = width - len(data)
    if padding > 0:
        buf.append(set_color(fg=DIM_GRAY) + SPARK_CHARS[0] * padding + set_color(fg=color))

    for v in data:
        level = int((v - lo) / span * 8)
        level = max(0, min(8, level))
        buf.append(SPARK_CHARS[level])

    buf.append(reset_color())
    return "".join(buf)


# ---------------------------------------------------------------------------
# Table
# ---------------------------------------------------------------------------

def draw_table(
    x: int, y: int,
    headers: List[str],
    rows: List[List[str]],
    col_widths: Optional[List[int]] = None,
    header_color: int = CYAN,
    row_colors: Optional[List[int]] = None,
    max_rows: Optional[int] = None,
) -> str:
    """Draw a formatted table with column alignment.

    Args:
        x: Column.
        y: Row.
        headers: Column headers.
        rows: Row data as strings.
        col_widths: Column widths. Auto-calculated if None.
        header_color: Color for header row.
        row_colors: Per-row colors. Alternating gray if None.
        max_rows: Maximum data rows to display.
    """
    if col_widths is None:
        col_widths = []
        for i, h in enumerate(headers):
            w = len(h)
            for row in rows:
                if i < len(row):
                    w = max(w, len(row[i]))
            col_widths.append(w + 2)

    buf: list[str] = []

    # Header
    buf.append(move_cursor(x, y))
    buf.append(bold() + set_color(fg=header_color))
    for i, h in enumerate(headers):
        w = col_widths[i] if i < len(col_widths) else len(h) + 2
        buf.append(h.ljust(w))
    buf.append(reset_color())

    # Separator
    buf.append(move_cursor(x, y + 1))
    total_w = sum(col_widths)
    buf.append(set_color(fg=DIM_GRAY) + BOX_H * total_w + reset_color())

    # Data rows
    display_rows = rows[:max_rows] if max_rows else rows
    for ri, row in enumerate(display_rows):
        buf.append(move_cursor(x, y + 2 + ri))
        if row_colors and ri < len(row_colors):
            clr = row_colors[ri]
        else:
            clr = GRAY if ri % 2 == 0 else 250
        buf.append(set_color(fg=clr))
        for i, cell in enumerate(row):
            w = col_widths[i] if i < len(col_widths) else len(cell) + 2
            # Right-align numeric columns
            if i > 0 and cell.replace(".", "").replace("%", "").replace(" ", "").isdigit():
                buf.append(cell.rjust(w))
            else:
                buf.append(cell.ljust(w))
        buf.append(reset_color())

    return "".join(buf)


# ---------------------------------------------------------------------------
# Composite helpers for the stats display
# ---------------------------------------------------------------------------

def format_bytes(b: int) -> str:
    """Format bytes as a human-readable string."""
    for unit in ("B", "KB", "MB", "GB", "TB"):
        if abs(b) < 1024:
            return f"{b:.1f}{unit}"
        b /= 1024
    return f"{b:.1f}PB"


def format_bytes_rate(b: float) -> str:
    """Format bytes/sec as a human-readable rate."""
    for unit in ("B/s", "KB/s", "MB/s", "GB/s"):
        if abs(b) < 1024:
            return f"{b:.1f}{unit}"
        b /= 1024
    return f"{b:.1f}TB/s"


def write(s: str) -> None:
    """Write a string to stdout without newline, flush immediately."""
    sys.stdout.write(s)
    sys.stdout.flush()
