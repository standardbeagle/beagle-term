#!/usr/bin/env python3
"""Print two cards to the terminal: one as an iTerm2 inline image (OSC 1337), one as sixel (DCS q).

usage: show-images [--no-hold] [label]

Uses Pillow when it is installed (cards with a title); otherwise draws the same gradient-and-bars
cards in pure Python (PNG via zlib, sixel from a fixed palette) with the label printed as text.
On a terminal it then stays open until `q`: the daemon restores a LIVE terminal's screen, images
included, across a reload, while an exited block keeps only its record.
"""
import base64, io, math, os, socket, struct, sys, zlib

args = [a for a in sys.argv[1:] if not a.startswith('--')]
label = args[0] if args else socket.gethostname()
W, H = 420, 170
BARS = [0.35, 0.6, 0.45, 0.8, 0.7, 0.95]


def pixel(x, y, hue):
    """The card's colour at (x, y): a gradient with white bars, so it reads as data."""
    bw = (W - 40) // len(BARS)
    i = (x - 20) // bw if x >= 20 else -1
    if 0 <= i < len(BARS):
        x0 = 20 + i * bw + 6
        top = H - 20 - int((H - 90) * BARS[i])
        if x0 <= x <= x0 + bw - 12 and top <= y <= H - 20:
            return (255, 255, 255)
    t = x / W
    return (int(40 + 120 * (0.5 + 0.5 * math.sin(hue + t * 3))),
            int(40 + 100 * (0.5 + 0.5 * math.sin(hue + 2 + t * 3))),
            int(90 + 120 * (y / H)))


try:
    from PIL import Image, ImageDraw, ImageFont
    HAVE_PIL = True
except ImportError:
    HAVE_PIL = False


def font(size):
    for f in ('/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf', '/usr/share/fonts/TTF/DejaVuSans-Bold.ttf'):
        try:
            return ImageFont.truetype(f, size)
        except OSError:
            pass
    return ImageFont.load_default()


def card_pil(hue, title, sub):
    img = Image.new('RGB', (W, H))
    img.putdata([pixel(x, y, hue) for y in range(H) for x in range(W)])
    d = ImageDraw.Draw(img)
    d.text((20, 14), title, font=font(26), fill=(255, 255, 255))
    d.text((20, 46), sub, font=font(16), fill=(230, 230, 230))
    return img


def png_bytes(rows):
    raw = b''.join(b'\x00' + bytes(c for px in row for c in px) for row in rows)
    chunk = lambda t, d: struct.pack('>I', len(d)) + t + d + struct.pack('>I', zlib.crc32(t + d) & 0xffffffff)
    return (b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', W, H, 8, 2, 0, 0, 0))
            + chunk(b'IDAT', zlib.compress(raw, 9)) + chunk(b'IEND', b''))


def iterm2(data):
    b64 = base64.b64encode(data).decode()
    return f"\x1b]1337;File=inline=1;size={len(data)};preserveAspectRatio=1:{b64}\x07"


def sixel(index_rows, palette):
    out = ['\x1bPq', f'"1;1;{W};{H}']
    for i, (r, g, b) in enumerate(palette):
        out.append(f'#{i};2;{r * 100 // 255};{g * 100 // 255};{b * 100 // 255}')
    for band in range(0, H, 6):
        rows = index_rows[band:band + 6]
        used = sorted({c for row in rows for c in row})
        for n, c in enumerate(used):
            out.append(f'#{c}')
            run_ch, run_len, line = None, 0, []
            for x in range(W):
                bits = 0
                for k, row in enumerate(rows):
                    if row[x] == c:
                        bits |= 1 << k
                ch = chr(63 + bits)
                if ch == run_ch:
                    run_len += 1
                else:
                    if run_ch is not None:
                        line.append(f'!{run_len}{run_ch}' if run_len > 3 else run_ch * run_len)
                    run_ch, run_len = ch, 1
            line.append(f'!{run_len}{run_ch}' if run_len > 3 else run_ch * run_len)
            out.append(''.join(line))
            out.append('$' if n < len(used) - 1 else '')
        out.append('-')
    out.append('\x1b\\')
    return ''.join(out)


if HAVE_PIL:
    a = card_pil(0.3, label, 'iTerm2 inline image (OSC 1337)')
    b = card_pil(2.4, label, 'sixel (DCS q), 32 colours')
    buf = io.BytesIO()
    a.save(buf, 'PNG')
    a_png = buf.getvalue()
    q = b.quantize(colors=32)
    pal = q.getpalette()[:96]
    palette = [tuple(pal[i:i + 3]) for i in range(0, 96, 3)]
    qd = list(q.get_flattened_data() if hasattr(q, "get_flattened_data") else q.getdata())
    b_rows = [qd[y * W:(y + 1) * W] for y in range(H)]
else:
    a_png = png_bytes([[pixel(x, y, 0.3) for x in range(W)] for y in range(H)])
    # A 4x4x2 colour cube is enough for a gradient this soft; pick the nearest entry per pixel.
    palette = [(r * 85, g * 85, 90 + b * 120) for r in range(4) for g in range(4) for b in range(2)][:31] + [(255, 255, 255)]
    near = lambda p: min(range(len(palette)), key=lambda i: sum((palette[i][k] - p[k]) ** 2 for k in range(3)))
    b_rows = [[near(pixel(x, y, 2.4)) for x in range(W)] for y in range(H)]

w = sys.stdout.write
w(f'\n\x1b[1m{label}: inline images\x1b[0m\n\n')
w(iterm2(a_png))
w('\ntext after the iTerm2 image stays on the right rows\n\n')
w(sixel(b_rows, palette))
w('\ntext after the sixel image stays on the right rows\n')
sys.stdout.flush()

if sys.stdin.isatty() and '--no-hold' not in sys.argv:
    import termios, tty
    w('\n\x1b[2m(press q to close)\x1b[0m')
    sys.stdout.flush()
    fd = sys.stdin.fileno()
    saved = termios.tcgetattr(fd)
    try:
        tty.setcbreak(fd, termios.TCSANOW)  # the default TCSAFLUSH would drop a q typed early
        while os.read(fd, 1) not in (b'q', b'Q', b'\x03', b''):
            pass
    except KeyboardInterrupt:
        pass
    finally:
        termios.tcsetattr(fd, termios.TCSADRAIN, saved)
    w('\n')
