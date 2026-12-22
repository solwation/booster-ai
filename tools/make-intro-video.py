#!/usr/bin/env python3
"""Build the landing page's animated intro video (docs/intro.webm, H.264 fallback docs/intro.mp4),
its poster (docs/intro-poster.png) and Swedish subtitles (docs/intro.sv.vtt).

The video is made only from headless BoosterAI screenshots (`--screenshot` with the neutral
example config below and the `--fake-*` sample modes): no screen is recorded, no microphone,
agent or WSL is used and nothing personal can appear. Real UI states are animated with Pillow
(eased curved pointer paths, click press & ripple feedback, live spinning status arcs, hover
previews, layout switching, progressive voice dictation & waveform, and interactive chart hover)
and encoded with ffmpeg.

    python3 tools/make-intro-video.py                 # build, render, compose, encode
    python3 tools/make-intro-video.py --frames DIR    # also keep the rendered screenshots
    python3 tools/make-intro-video.py --no-build      # reuse the existing Release build
    python3 tools/make-intro-video.py --no-mp4        # skip the H.264 fallback docs/intro.mp4

Requirements: the .NET SDK (to build and render), Pillow, and an ffmpeg with libvpx-vp9 (and
libx264 for the MP4 fallback). ffmpeg is taken from $FFMPEG, then PATH, then the pip package
imageio-ffmpeg (`python3 -m pip install --user imageio-ffmpeg`, a static binary). See
docs/DEVELOPMENT.md, "Website and README".
"""
import argparse
from concurrent.futures import ThreadPoolExecutor
import json
import math
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
WIDTH, HEIGHT, FPS = 1280, 720, 30
CAPTION_H = 78            # caption bar at the bottom of every frame
MARGIN = 14               # space around the screenshot above the caption bar
BUDGET = 4 * 1024 * 1024  # all committed video files together (webm, optional mp4, poster)

# The README's neutral example: projects Atlas (subtabs Atlas-api, Atlas-tests), Boreal, Cirrus, Delta;
# a claude default account named Privat and an extra Work account. Invented folders only.
CONFIG = {
    "Language": "en",
    "ProjectSearchRoot": "/home/me/Projects",
    "DefaultAccountNames": {"claude": "Private"},
    "Accounts": [{"Id": "claude-work", "Agent": "claude", "Name": "Work", "Directory": "~/.claude-work"}],
    "Tabs": [
        {"Name": "Atlas", "Directory": "/srv/atlas", "Llm": "claude", "Model": "claude-opus-5-5", "Effort": "high", "Orkester": True, "Enabled": True,
         "SubTabs": [{"Name": "Atlas-api", "Llm": "codex", "Command": "/review", "CommandArgs": "main"},
                     {"Name": "Atlas-tests", "Llm": "agy"}]},
        {"Name": "Boreal", "Directory": "/srv/boreal", "Llm": "codex", "Enabled": True},
        {"Name": "Cirrus", "Directory": "/srv/cirrus", "Llm": "claude", "Account": "claude-work", "Enabled": True},
        {"Name": "Delta", "Directory": "/srv/delta", "Llm": "agy", "Enabled": True},
    ],
}

# Stage area above the caption bar. Main dashboard and usage views render at 1380x760; the embedded
# terminal and 2x2 grid render at 1440x860 so all four panes (and the 2x2 menu item) stay enabled.
AREA_W, AREA_H = WIDTH - 2 * MARGIN, HEIGHT - CAPTION_H - 2 * MARGIN
MAIN_SIZE = (1380, 760)
TERM_SIZE = (1440, 860)
FULL = ["--width", str(MAIN_SIZE[0]), "--height", str(MAIN_SIZE[1])]
TERM_FULL = ["--width", str(TERM_SIZE[0]), "--height", str(TERM_SIZE[1])]

MAIN_ANIM_MS = [0, 200, 400, 600, 800, 1000, 1200, 1400]
LAYOUT_ANIM_MS = [200, 600, 1000, 1400]
USAGE_HOVER_FRACTIONS = [0.07, 0.21, 0.36, 0.50, 0.64, 0.79, 0.93]
USAGE_BAR_XS = [196, 370, 544, 718, 892, 1066, 1239]

# Screenshots: name -> BoosterAI arguments.
SHOTS = {
    **{f"main-a{i}": FULL + ["--fake-limits", "--fake-channel", "status", "--fake-resources", "--anim-time", str(ms)]
       for i, ms in enumerate(MAIN_ANIM_MS)},
    "main-hover": FULL + ["--fake-limits", "--fake-channel", "status", "--fake-resources", "--fake-box-hover", "0", "--anim-time", "400"],
    "agent": ["--fake-agent-list", "0", "--fake-limits"],
    "starting": FULL + ["--fake-starting", "--fake-limits"],
    "running-thumb": FULL + ["--fake-limits", "--fake-channel", "status", "--fake-resources", "--fake-thumbnail", "0", "--anim-time", "800"],
    "terminal": TERM_FULL + ["--fake-terminal-view", "--fake-limits", "--fake-resources", "--anim-time", "400"],
    "terminal-layout-menu": TERM_FULL + ["--fake-terminal-view", "--fake-limits", "--fake-resources", "--fake-layout-menu", "--anim-time", "400"],
    **{f"layout-a{i}": TERM_FULL + ["--fake-terminal-layout", "grid-2x2", "--fake-limits", "--fake-channel", "status",
                                    "--fake-statistics", "--fake-monitor", "compact", "--fake-resources", "--anim-time", str(ms)]
       for i, ms in enumerate(LAYOUT_ANIM_MS)},
    "voice-listening": ["--window", "voice", "--section", "listening"],
    "voice-review": ["--window", "voice"],
    "usage-base": FULL + ["--fake-usage-view", "0", "--fake-usage-history"],
    **{f"usage-h{i}": FULL + ["--fake-usage-view", "0", "--fake-usage-history", "--fake-chart-hover", f"{f:.2f}"]
       for i, f in enumerate(USAGE_HOVER_FRACTIONS)},
}

# Chapters in order: (start_s, end_s, English caption, Swedish caption for intro.sv.vtt).
CHAPTERS = [
    (0.0, 7.2,
     "BoosterAI: pick Agent, Model and Effort for every project",
     "BoosterAI: välj Agent, Modell och ansträngningsnivå för varje projekt"),
    (7.2, 14.8,
     "Start every tab together and follow live status",
     "Starta alla flikar tillsammans och följ status i realtid"),
    (14.8, 21.8,
     "Follow three agents and live statistics side by side",
     "Följ tre agenter och aktuell statistik sida vid sida"),
    (21.8, 29.6,
     "Dictate a prompt locally, refine with AI and send",
     "Tala in en prompt lokalt, förbättra med AI och skicka"),
    (29.6, 37.0,
     "Inspect token history, quotas and daily usage",
     "Granska tokenhistorik, kvoter och dagens användning"),
]
TOTAL_DURATION = CHAPTERS[-1][1]
LOOP_FADE = 0.6


def fail(message):
    print(f"make-intro-video: {message}", file=sys.stderr)
    sys.exit(2)


def find_ffmpeg():
    if os.environ.get("FFMPEG"):
        return os.environ["FFMPEG"]
    if shutil.which("ffmpeg"):
        return shutil.which("ffmpeg")
    try:
        import imageio_ffmpeg  # noqa: PLC0415
        return imageio_ffmpeg.get_ffmpeg_exe()
    except Exception:  # noqa: BLE001
        fail("ffmpeg is missing. Install it (e.g. `sudo apt install ffmpeg`), or user-locally with "
             "`python3 -m pip install --user imageio-ffmpeg`, or point $FFMPEG at an ffmpeg binary with libvpx-vp9.")


def load_pillow():
    try:
        from PIL import Image, ImageDraw, ImageFilter, ImageFont  # noqa: PLC0415
        return Image, ImageDraw, ImageFilter, ImageFont
    except ImportError:
        fail("Pillow is missing: `python3 -m pip install --user Pillow` (or `sudo apt install python3-pil`).")


def render(shots_dir, config, build):
    project = ROOT / "src" / "BoosterAI"
    if build:
        print("Building BoosterAI (Release)...")
        subprocess.run(["dotnet", "build", str(project), "-c", "Release", "--nologo", "-v", "q"], check=True, cwd=ROOT)
    dll = project / "bin" / "Release" / "net10.0" / "BoosterAI.dll"
    base_cmd = (["dotnet", str(dll)] if dll.exists()
                else ["dotnet", "run", "--project", str(project), "-c", "Release", "--no-build", "--"])

    def render_one(item):
        name, args = item
        out = shots_dir / f"{name}.png"
        cmd = [*base_cmd, "--screenshot", str(out), "--theme", "dark", "--config", str(config), *args]
        result = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True, timeout=300)
        if result.returncode != 0 or not out.exists():
            raise RuntimeError(f"rendering {name} failed ({result.returncode}):\n{result.stdout}\n{result.stderr}")
        return name

    workers = min(4, max(1, os.cpu_count() or 2))
    print(f"Rendering {len(SHOTS)} screenshots ({workers} parallel)...")
    try:
        with ThreadPoolExecutor(max_workers=workers) as pool:
            for idx, name in enumerate(pool.map(render_one, SHOTS.items()), 1):
                if idx % 7 == 0 or idx == len(SHOTS):
                    print(f"  rendered {idx}/{len(SHOTS)} ({name})")
    except RuntimeError as exc:
        fail(str(exc))


def clamp(v, lo=0.0, hi=1.0):
    return lo if v < lo else hi if v > hi else v


def ease_in_out(u):
    u = clamp(u)
    return u * u * u * (u * (u * 6.0 - 15.0) + 10.0)


def ease_out_cubic(u):
    u = clamp(u)
    return 1.0 - (1.0 - u) ** 3


def quad_bezier(p0, p1, u, arc=0.11):
    """Smooth curved pointer path between p0 and p1 with a gentle perpendicular arc."""
    e = ease_in_out(u)
    x0, y0 = p0
    x1, y1 = p1
    dx, dy = x1 - x0, y1 - y0
    cx = (x0 + x1) * 0.5 - dy * arc
    cy = (y0 + y1) * 0.5 + dx * arc
    inv = 1.0 - e
    return (inv * inv * x0 + 2.0 * inv * e * cx + e * e * x1,
            inv * inv * y0 + 2.0 * inv * e * cy + e * e * y1)


def card_layout(native_w, native_h):
    """Return (scale, offset_x, offset_y, scaled_w, scaled_h) for pasting a card centered in the stage."""
    scale = min(AREA_W / native_w, AREA_H / native_h, 1.0)
    sw, sh = round(native_w * scale), round(native_h * scale)
    ox = (WIDTH - sw) // 2
    oy = MARGIN + (AREA_H - sh) // 2
    return scale, ox, oy, sw, sh


def to_canvas(native_size, px, py):
    scale, ox, oy, _, _ = card_layout(native_size[0], native_size[1])
    return ox + px * scale, oy + py * scale


class Composer:
    def __init__(self, shots_dir):
        self.Image, self.Draw, self.Filter, font = load_pillow()
        fonts = ROOT / "assets" / "fonts"
        self.font = font.truetype(str(fonts / "IBMPlexSans-Medium.ttf"), 27)
        self.small = font.truetype(str(fonts / "IBMPlexSans-SemiBold.ttf"), 17)
        self.key_font = font.truetype(str(fonts / "IBMPlexSans-SemiBold.ttf"), 15)
        self.shots_dir = shots_dir
        self.background = self._background()
        self.raw = {name: self.Image.open(shots_dir / f"{name}.png").convert("RGB") for name in SHOTS}
        self.agent_size = self.raw["agent"].size
        self.voice_size = self.raw["voice-listening"].size
        self.voice_word_ends = self._detect_voice_word_ends()
        self.cursor_normal = self._make_cursor(1.0)
        self.cursor_pressed = self._make_cursor(0.86)
        self.card_cache = {}
        self.dim_cache = {}
        # Pre-cache static full-frame cards for fast rendering.
        for name in ("starting", "running-thumb", "terminal", "terminal-layout-menu", "usage-base",
                     *(f"main-a{i}" for i in range(len(MAIN_ANIM_MS))),
                     *(f"layout-a{i}" for i in range(len(LAYOUT_ANIM_MS))),
                     *(f"usage-h{i}" for i in range(len(USAGE_HOVER_FRACTIONS)))):
            self.card_cache[name] = self._compose_card_frame(self.raw[name])
        # Pre-crop Atlas's real hovered Agent-Model box from --fake-box-hover 0 so status arcs keep spinning.
        self.hover_box_rect = (755, 122, 1140, 165)
        self.hover_box_crop = self.raw["main-hover"].crop(self.hover_box_rect)
        # Pre-render dimmed backgrounds for modals.
        self.dim_main = self._compose_card_frame(self._dim_image(self.raw["main-a2"], 0.56))
        self.dim_layout = self._compose_card_frame(self._dim_image(self.raw["layout-a1"], 0.58))
        # Build all key coordinates in 1280x720 canvas space from exact native UI coordinates.
        self._init_targets()

    def _init_targets(self):
        self.pt_entry = (WIDTH - 130, HEIGHT - 155)
        self.pt_atlas_agent = to_canvas(MAIN_SIZE, 945, 144)
        self.pt_start_btn = to_canvas(MAIN_SIZE, 1274, 717)
        self.pt_atlas_row = to_canvas(MAIN_SIZE, 285, 145)
        # Agent modal targets
        self.pt_picker_codex = to_canvas(self.agent_size, 250, 445)
        self.pt_picker_claude = to_canvas(self.agent_size, 250, 210)
        self.pt_picker_sonnet = to_canvas(self.agent_size, 725, 300)
        self.pt_picker_opus = to_canvas(self.agent_size, 725, 235)
        self.pt_picker_effort = to_canvas(self.agent_size, 824, 592)
        self.pt_picker_confirm = to_canvas(self.agent_size, 913, 679)
        # Terminal & Layout targets (1440x860)
        self.pt_term_center = to_canvas(TERM_SIZE, 640, 420)
        self.pt_layout_btn = to_canvas(TERM_SIZE, 1211, 41)
        self.pt_layout_opt_2 = to_canvas(TERM_SIZE, 1020, 138)
        self.pt_layout_opt_4 = to_canvas(TERM_SIZE, 1020, 228)
        self.pt_mic_btn = to_canvas(TERM_SIZE, 1306, 38)
        self.pt_pane0_usage = to_canvas(TERM_SIZE, 625, 86)
        # Voice popup targets
        # The voice area's round microphone/stop button and the footer's Send button (#590, #592).
        self.pt_voice_stop = to_canvas(self.voice_size, 64, 118)
        self.pt_voice_send = to_canvas(self.voice_size, 612, 489)
        # Usage chart bar targets (1380x760)
        self.pt_usage_bars = [to_canvas(MAIN_SIZE, x, 312) for x in USAGE_BAR_XS]

    def _background(self):
        # The landing page's colours: a deep navy with a soft cyan/purple glow.
        Image = self.Image
        base = Image.new("RGB", (WIDTH, HEIGHT), (9, 12, 19))
        glow = Image.new("RGB", (WIDTH, HEIGHT), (0, 0, 0))
        d = self.Draw.Draw(glow)
        d.ellipse((-200, -420, WIDTH + 200, 300), fill=(20, 52, 74))
        d.ellipse((WIDTH - 520, 120, WIDTH + 260, 760), fill=(38, 24, 62))
        glow = glow.filter(self.Filter.GaussianBlur(120))
        return Image.blend(base, glow, 0.55)

    def _dim_image(self, image, factor):
        return self.Image.blend(image, self.Image.new("RGB", image.size, (0, 0, 0)), factor)

    def _scale_shot(self, image, extra_scale=1.0):
        scale, _, _, sw, sh = card_layout(image.width, image.height)
        if abs(extra_scale - 1.0) > 1e-4:
            sw = max(2, round(image.width * scale * extra_scale))
            sh = max(2, round(image.height * scale * extra_scale))
        if sw != image.width or sh != image.height:
            return image.resize((sw, sh), self.Image.LANCZOS)
        return image

    def _paste_card(self, frame, image, x, y, radius=12, alpha=1.0):
        Image = self.Image
        if alpha <= 0.0:
            return
        shadow_alpha = round(150 * alpha)
        shadow = Image.new("L", (WIDTH, HEIGHT), 0)
        self.Draw.Draw(shadow).rounded_rectangle((x + 4, y + 10, x + image.width + 4, y + image.height + 10),
                                                 radius, fill=shadow_alpha)
        shadow = shadow.filter(self.Filter.GaussianBlur(14))
        frame.paste(Image.new("RGB", (WIDTH, HEIGHT), (0, 0, 0)), (0, 0), shadow)
        mask = Image.new("L", image.size, 0)
        self.Draw.Draw(mask).rounded_rectangle((0, 0, image.width - 1, image.height - 1), radius,
                                               fill=round(255 * alpha))
        frame.paste(image, (x, y), mask)
        if alpha >= 0.99:
            self.Draw.Draw(frame).rounded_rectangle((x, y, x + image.width - 1, y + image.height - 1), radius,
                                                    outline=(60, 70, 92), width=1)
        else:
            overlay = Image.new("RGBA", (WIDTH, HEIGHT), (0, 0, 0, 0))
            self.Draw.Draw(overlay).rounded_rectangle((x, y, x + image.width - 1, y + image.height - 1), radius,
                                                      outline=(68, 82, 108, round(255 * alpha)), width=1)
            frame.paste(overlay, (0, 0), overlay)

    def _compose_card_frame(self, raw_image):
        frame = self.background.copy()
        scaled = self._scale_shot(raw_image)
        ox = (WIDTH - scaled.width) // 2
        oy = MARGIN + (AREA_H - scaled.height) // 2
        self._paste_card(frame, scaled, ox, oy)
        return frame

    def _detect_voice_word_ends(self):
        """Scan voice-listening.png for word boundaries so progressive typing never slices a letter."""
        img = self.raw["voice-listening"]
        px = img.load()
        col_has = []
        # The first text line of the text card (#591): y 192..208, from x 30.
        for x in range(30, min(680, img.width)):
            ink = False
            for y in range(192, 209):
                r, g, b = px[x, y]
                if (r + g + b) > 285:
                    ink = True
                    break
            col_has.append(ink)
        inks = [i for i, v in enumerate(col_has) if v]
        if not inks:
            return [595]
        x_start = inks[0] + 30
        x_end = inks[-1] + 30
        ends = []
        in_gap, gs = False, 0
        for i, v in enumerate(col_has):
            if not v and not in_gap:
                gs, in_gap = i, True
            elif v and in_gap:
                if i - gs >= 4 and (gs + 30) > x_start:
                    ends.append(gs + 31)
                in_gap = False
        ends.append(x_end + 2)
        return ends

    def _make_cursor(self, scale=1.0):
        """4x supersampled crisp white arrow pointer with dark outline and soft drop shadow."""
        Image = self.Image
        ss = 4
        # Base polygon with tip precisely at (0, 0), scaled to ~28px tall at scale=1.0.
        poly = [
            (0.0, 0.0),
            (0.0, 23.0),
            (5.4, 18.0),
            (9.4, 26.8),
            (13.0, 25.2),
            (9.0, 16.5),
            (16.2, 16.2),
        ]
        pad = 8
        cw, ch = 40, 44
        hi = Image.new("RGBA", (cw * ss, ch * ss), (0, 0, 0, 0))
        pts = [((pad + x * scale) * ss, (pad + y * scale) * ss) for x, y in poly]
        # Soft drop shadow
        sh = Image.new("RGBA", hi.size, (0, 0, 0, 0))
        sh_pts = [(x + 2 * ss, y + 3 * ss) for x, y in pts]
        self.Draw.Draw(sh).polygon(sh_pts, fill=(0, 0, 0, 125))
        sh = sh.filter(self.Filter.GaussianBlur(2.2 * ss))
        hi = Image.alpha_composite(hi, sh)
        # Crisp dark border + bright white interior
        d = self.Draw.Draw(hi)
        d.polygon(pts, fill=(250, 252, 255, 255), outline=(10, 14, 24, 255), width=round(1.9 * ss))
        small = hi.resize((cw, ch), Image.LANCZOS)
        return small, pad, pad

    def _draw_cursor(self, frame, pos, pressed=False, alpha=1.0):
        if pos is None or alpha <= 0.01:
            return
        sprite, hx, hy = self.cursor_pressed if pressed else self.cursor_normal
        if alpha < 0.99:
            r, g, b, a = sprite.split()
            a = a.point(lambda v: round(v * alpha))
            sprite = self.Image.merge("RGBA", (r, g, b, a))
        x = round(pos[0] - hx)
        y = round(pos[1] - hy)
        frame.paste(sprite, (x, y), sprite)

    def _draw_ripple(self, frame, pos, age, duration=0.44):
        if age < 0.0 or age > duration:
            return
        u = age / duration
        e = ease_out_cubic(u)
        radius = 5.0 + 26.0 * e
        alpha = round(215 * (1.0 - u) ** 1.35)
        fill_alpha = round(58 * (1.0 - u) ** 1.7)
        cx, cy = pos
        pad = int(radius) + 6
        box_sz = pad * 2 + 1
        layer = self.Image.new("RGBA", (box_sz, box_sz), (0, 0, 0, 0))
        d = self.Draw.Draw(layer)
        d.ellipse((pad - radius, pad - radius, pad + radius, pad + radius),
                  fill=(56, 189, 248, fill_alpha), outline=(56, 189, 248, alpha), width=2)
        if u < 0.55:
            r2 = 3.0 + 13.0 * ease_out_cubic(u / 0.55)
            a2 = round(165 * (1.0 - u / 0.55))
            d.ellipse((pad - r2, pad - r2, pad + r2, pad + r2), outline=(240, 249, 255, a2), width=2)
        frame.paste(layer, (round(cx - pad), round(cy - pad)), layer)

    def _draw_keycap(self, frame, label, anchor_pos, alpha):
        if alpha <= 0.02:
            return
        layer = self.Image.new("RGBA", (WIDTH, HEIGHT), (0, 0, 0, 0))
        d = self.Draw.Draw(layer)
        tw = d.textlength(label, font=self.key_font)
        w, h = tw + 22, 28
        x = anchor_pos[0] - w / 2
        y = anchor_pos[1] + 24
        a_bg = round(235 * alpha)
        a_bd = round(220 * alpha)
        a_tx = round(255 * alpha)
        d.rounded_rectangle((x, y, x + w, y + h), 7, fill=(18, 28, 44, a_bg), outline=(56, 189, 248, a_bd), width=1)
        d.text((x + w / 2, y + h / 2), label, font=self.key_font, fill=(224, 242, 254, a_tx), anchor="mm")
        frame.paste(layer, (0, 0), layer)

    def _draw_menu_highlight(self, frame, native_size, rect_native, alpha=0.09):
        x0, y0 = to_canvas(native_size, rect_native[0], rect_native[1])
        x1, y1 = to_canvas(native_size, rect_native[2], rect_native[3])
        layer = self.Image.new("RGBA", (WIDTH, HEIGHT), (0, 0, 0, 0))
        self.Draw.Draw(layer).rounded_rectangle((x0, y0, x1, y1), 6,
                                                fill=(255, 255, 255, round(255 * alpha)),
                                                outline=(56, 189, 248, round(155 * min(1.0, alpha * 7))), width=1)
        frame.paste(layer, (0, 0), layer)

    def _main_anim_raw(self, t, speed=1.0, hover_box=False):
        idx = int((t * 5.0 * speed) % len(MAIN_ANIM_MS))
        img = self.raw[f"main-a{idx}"]
        if hover_box:
            img = img.copy()
            img.paste(self.hover_box_crop, self.hover_box_rect[:2])
        return img

    def _main_anim_frame(self, t, speed=1.0, hover_box=False):
        if not hover_box:
            idx = int((t * 5.0 * speed) % len(MAIN_ANIM_MS))
            return self.card_cache[f"main-a{idx}"].copy()
        return self._compose_card_frame(self._main_anim_raw(t, speed=speed, hover_box=True))

    def _layout_anim_frame(self, t):
        idx = int((t * 2.5) % len(LAYOUT_ANIM_MS))
        return self.card_cache[f"layout-a{idx}"].copy()

    def _starting_frame(self, local_t):
        """Real --fake-starting frame with a smooth moving indeterminate progress pill bottom-left."""
        raw = self.raw["starting"].copy()
        d = self.Draw.Draw(raw)
        # Track area measured from starting.png: x=[28..139], y=[680..683]
        d.rounded_rectangle((28, 680, 139, 683), 2, fill=(58, 62, 74))
        phase = (local_t * 1.15) % 1.0
        seg_w = 34
        sx = 28 + (139 - 28 - seg_w) * (0.5 - 0.5 * math.cos(phase * 2.0 * math.pi))
        d.rounded_rectangle((round(sx), 680, round(sx + seg_w), 683), 2, fill=(91, 95, 242))
        return self._compose_card_frame(raw)

    def _voice_listening_raw(self, local_t, duration):
        """Animate the voice area's level meter (#590) and the word-by-word text reveal in the text card."""
        raw = self.raw["voice-listening"].copy()
        d = self.Draw.Draw(raw)

        def level_at(t):
            u = clamp(t / max(0.01, duration))
            if not 0.05 <= u <= 0.90:
                return 0.06 + 0.03 * math.sin(t * 10.0)
            wave = (0.48
                    + 0.24 * math.sin(t * 15.5)
                    + 0.16 * math.sin(t * 26.3 + 0.9)
                    + 0.12 * math.cos(t * 9.7))
            # Natural brief breath pause mid-sentence
            pause = 1.0 - 0.65 * math.exp(-((u - 0.52) / 0.06) ** 2)
            return clamp(wave * pause, 0.10, 0.92)

        # The level meter: 28 bars of 3 px with 2 px gaps at x=106..243, centred on y=129.5, 3..22 px high, newest on the right
        # (one bar per 0.1 s, as the app's timer moves it), on the recording card's tint.
        d.rectangle((104, 116, 246, 143), fill=(46, 36, 44))
        for i in range(28):
            level = level_at(local_t - (27 - i) * 0.1) if local_t - (27 - i) * 0.1 >= 0 else 0.0
            h = 3 + math.sqrt(clamp(level)) * 19
            x0 = 106 + i * 5
            d.rounded_rectangle((x0, 129.5 - h / 2, x0 + 2, 129.5 + h / 2), 1, fill=(255, 107, 111))
        # Progressive word-by-word reveal of BoosterAI's rendered transcription inside the textbox
        words = self.voice_word_ends
        reveal_u = clamp((local_t - 0.15) / max(0.1, duration - 0.45))
        shown = min(len(words), int(reveal_u * len(words) + 0.35))
        bg = (20, 21, 27)
        if shown == 0:
            reveal_x = 39
        else:
            reveal_x = words[shown - 1]
        if reveal_x < 675:
            d.rectangle((reveal_x, 190, 675, 211), fill=bg)
        # Blinking typing caret while dictating
        if int(local_t * 4.5) % 2 == 0 or shown < len(words):
            cx = min(670, reveal_x + 2)
            d.rectangle((cx, 193, cx + 2, 208), fill=(196, 210, 255))
        return raw

    def _paste_modal(self, base_frame, modal_raw, alpha=1.0, scale_mul=1.0):
        if alpha <= 0.01:
            return base_frame
        scaled = self._scale_shot(modal_raw, extra_scale=scale_mul)
        ox = (WIDTH - scaled.width) // 2
        oy = MARGIN + (AREA_H - scaled.height) // 2
        self._paste_card(base_frame, scaled, ox, oy, radius=12, alpha=alpha)
        return base_frame

    def _caption(self, frame, t):
        # Find active chapter and gently crossfade captions over 0.25s at boundaries.
        idx = 0
        for i, (s, e, _, _) in enumerate(CHAPTERS):
            if s <= t < e or (i == len(CHAPTERS) - 1 and t >= s):
                idx = i
                break
        s, e, caption, _ = CHAPTERS[idx]
        alpha = 1.0
        fade = 0.22
        if idx > 0 and t - s < fade:
            alpha = (t - s) / fade
        elif idx < len(CHAPTERS) - 1 and e - t < fade:
            alpha = (e - t) / fade
        elif idx == len(CHAPTERS) - 1 and TOTAL_DURATION - t < LOOP_FADE:
            # Smoothly blend caption back to chapter 1 on the loop seam.
            alpha = max(0.0, (TOTAL_DURATION - t) / LOOP_FADE)

        layer = self.Image.new("RGBA", (WIDTH, HEIGHT), (0, 0, 0, 0))
        d = self.Draw.Draw(layer)
        y0 = HEIGHT - CAPTION_H
        chip = f"{idx + 1}/{len(CHAPTERS)}"
        cw = d.textlength(chip, font=self.small) + 22
        tw = d.textlength(caption, font=self.font)
        total = cw + 16 + tw
        x = (WIDTH - total) / 2
        cy = y0 + CAPTION_H / 2 - 4
        a = round(255 * clamp(alpha))
        d.rounded_rectangle((x, cy - 16, x + cw, cy + 16), 16, fill=(56, 189, 248, a))
        d.text((x + cw / 2, cy), chip, font=self.small, fill=(9, 12, 19, a), anchor="mm")
        d.text((x + cw + 16, cy), caption, font=self.font, fill=(248, 250, 252, a), anchor="lm")
        # Subtle thin progress line along the bottom edge of the frame.
        bar_w = round(WIDTH * clamp(t / TOTAL_DURATION))
        d.rectangle((0, HEIGHT - 3, WIDTH, HEIGHT), fill=(30, 41, 59, 160))
        if bar_w > 0:
            d.rectangle((0, HEIGHT - 3, bar_w, HEIGHT), fill=(56, 189, 248, 220))
        frame.paste(layer, (0, 0), layer)

    def _scene_frame(self, t):
        """Render the stage + pointer + interactive feedback at time t (seconds)."""
        Image = self.Image
        cursor = None
        cursor_alpha = 1.0
        pressed = False
        ripples = []
        keycap = None

        # --- Chapter 1 (0.0 -> 7.2s): Dashboard & Agent/Model picker ---
        if t < 7.2:
            if t < 1.95:
                hover = t >= 1.15
                frame = self._main_anim_frame(t, hover_box=hover)
                if t < 0.25:
                    cursor = None
                elif t < 1.15:
                    u = (t - 0.25) / 0.90
                    cursor = quad_bezier(self.pt_entry, self.pt_atlas_agent, u, arc=-0.12)
                    cursor_alpha = clamp((t - 0.25) / 0.25)
                else:
                    cursor = self.pt_atlas_agent
                if 1.72 <= t < 1.86:
                    pressed = True
                if t >= 1.72:
                    ripples.append((self.pt_atlas_agent, t - 1.72))
            elif t < 5.75:
                # Agent & Model modal opens over dimmed dashboard, cursor inspects options & clicks Use selection
                open_u = clamp((t - 1.95) / 0.28)
                e_open = ease_out_cubic(open_u)
                if open_u < 1.0:
                    bg = Image.blend(self._main_anim_frame(t, hover_box=True), self.dim_main, e_open)
                else:
                    bg = self.dim_main.copy()
                frame = self._paste_modal(bg, self.raw["agent"], alpha=e_open, scale_mul=0.94 + 0.06 * e_open)
                # Keep click ripple finishing cleanly during opening
                if t - 1.72 < 0.44:
                    ripples.append((self.pt_atlas_agent, t - 1.72))
                # Cursor choreography inside the Agent, Model & Effort picker
                if t < 2.25:
                    cursor = self.pt_atlas_agent
                elif t < 2.90:
                    cursor = quad_bezier(self.pt_atlas_agent, self.pt_picker_codex, (t - 2.25) / 0.65, arc=0.10)
                elif t < 3.50:
                    cursor = quad_bezier(self.pt_picker_codex, self.pt_picker_sonnet, (t - 2.90) / 0.60, arc=-0.12)
                elif t < 4.05:
                    cursor = quad_bezier(self.pt_picker_sonnet, self.pt_picker_opus, (t - 3.50) / 0.55, arc=0.06)
                elif t < 4.70:
                    cursor = quad_bezier(self.pt_picker_opus, self.pt_picker_effort, (t - 4.05) / 0.65, arc=-0.08)
                elif t < 5.38:
                    cursor = quad_bezier(self.pt_picker_effort, self.pt_picker_confirm, (t - 4.70) / 0.68, arc=-0.06)
                else:
                    cursor = self.pt_picker_confirm
                # Subtle hover highlights when passing over claude-sonnet-5-5 and Effort level "high"
                if 3.30 <= t < 3.80:
                    self._draw_menu_highlight(frame, self.agent_size, (604, 274, 974, 326), alpha=0.08)
                elif 4.45 <= t < 5.00:
                    self._draw_menu_highlight(frame, self.agent_size, (802, 579, 846, 606), alpha=0.14)
                if 5.48 <= t < 5.62:
                    pressed = True
                if t >= 5.48:
                    ripples.append((self.pt_picker_confirm, t - 5.48))
            else:
                # Modal closes smoothly; cursor glides toward Start 3 tabs button
                close_u = clamp((t - 5.75) / 0.25)
                e_close = ease_out_cubic(close_u)
                base = self._main_anim_frame(t)
                if close_u < 1.0:
                    bg = Image.blend(self.dim_main, base, e_close)
                    frame = self._paste_modal(bg, self.raw["agent"], alpha=1.0 - e_close,
                                              scale_mul=1.0 - 0.04 * e_close)
                else:
                    frame = base
                if t - 5.48 < 0.44:
                    ripples.append((self.pt_picker_confirm, t - 5.48))
                u = clamp((t - 5.95) / 1.45)
                cursor = quad_bezier(self.pt_picker_confirm, self.pt_start_btn, u, arc=0.14)

        # --- Chapter 2 (7.2 -> 14.8s): Start & Live status + Hover Preview ---
        elif t < 14.8:
            if t < 7.85:
                frame = self._main_anim_frame(t)
                if t < 7.40:
                    cursor = quad_bezier(self.pt_picker_confirm, self.pt_start_btn, clamp((t - 5.95) / 1.45), arc=0.14)
                else:
                    cursor = self.pt_start_btn
                if 7.62 <= t < 7.76:
                    pressed = True
                if t >= 7.62:
                    ripples.append((self.pt_start_btn, t - 7.62))
            elif t < 9.45:
                # Real --fake-starting state ("Starting…" + animated WSL progress bar)
                local = t - 7.85
                start_img = self._starting_frame(local)
                if local < 0.18:
                    frame = Image.blend(self._main_anim_frame(t), start_img, local / 0.18)
                else:
                    frame = start_img
                cursor = self.pt_start_btn
                if t - 7.62 < 0.44:
                    ripples.append((self.pt_start_btn, t - 7.62))
            elif t < 11.75:
                # Live running dashboard with 8 --anim-time frames spinning visibly!
                live = self._main_anim_frame(t, speed=1.35)
                if t < 9.75:
                    frame = Image.blend(self._starting_frame(t - 7.85), live, (t - 9.45) / 0.30)
                else:
                    frame = live
                if t < 10.35:
                    cursor = self.pt_start_btn
                else:
                    u = clamp((t - 10.35) / 1.25)
                    cursor = quad_bezier(self.pt_start_btn, self.pt_atlas_row, u, arc=-0.16)
            elif t < 14.25:
                # Real --fake-thumbnail 0 hover preview pops in smoothly below Atlas!
                live = self._main_anim_frame(t, speed=1.35)
                thumb = self.card_cache["running-thumb"]
                u_in = clamp((t - 11.75) / 0.24)
                frame = Image.blend(live, thumb, ease_out_cubic(u_in)) if u_in < 1.0 else thumb.copy()
                cursor = self.pt_atlas_row
                if 13.88 <= t < 14.02:
                    pressed = True
                if t >= 13.88:
                    ripples.append((self.pt_atlas_row, t - 13.88))
            else:
                # Smooth crossfade from clicked Atlas row into Embedded Terminal view
                u = clamp((t - 14.25) / 0.55)
                frame = Image.blend(self.card_cache["running-thumb"], self.card_cache["terminal"], ease_in_out(u))
                cursor = quad_bezier(self.pt_atlas_row, self.pt_term_center, u, arc=0.10)
                if t - 13.88 < 0.44:
                    ripples.append((self.pt_atlas_row, t - 13.88))

        # --- Chapter 3 (14.8 -> 21.8s): Embedded Terminal -> Layout menu -> 4-pane 2x2 ---
        elif t < 21.8:
            if t < 15.95:
                frame = self.card_cache["terminal"].copy()
                if t < 15.65:
                    cursor = quad_bezier(self.pt_term_center, self.pt_layout_btn, (t - 14.8) / 0.85, arc=-0.12)
                else:
                    cursor = self.pt_layout_btn
                if 15.72 <= t < 15.86:
                    pressed = True
                if t >= 15.72:
                    ripples.append((self.pt_layout_btn, t - 15.72))
            elif t < 18.00:
                # Real --fake-layout-menu opens smoothly; cursor glides down to "4 panes (2x2)"
                u_open = clamp((t - 15.95) / 0.20)
                menu_img = self.card_cache["terminal-layout-menu"]
                frame = (Image.blend(self.card_cache["terminal"], menu_img, ease_out_cubic(u_open))
                         if u_open < 1.0 else menu_img.copy())
                if t - 15.72 < 0.44:
                    ripples.append((self.pt_layout_btn, t - 15.72))
                if t < 16.20:
                    cursor = self.pt_layout_btn
                elif t < 16.85:
                    cursor = quad_bezier(self.pt_layout_btn, self.pt_layout_opt_2, (t - 16.20) / 0.65, arc=-0.08)
                elif t < 17.55:
                    cursor = quad_bezier(self.pt_layout_opt_2, self.pt_layout_opt_4, (t - 16.85) / 0.70, arc=0.04)
                else:
                    cursor = self.pt_layout_opt_4
                # Subtle row highlight tracking the pointer down the Layout menu
                if 16.70 <= t < 17.05:
                    self._draw_menu_highlight(frame, TERM_SIZE, (901, 124, 1277, 152), alpha=0.07)
                elif 17.05 <= t < 17.25:
                    self._draw_menu_highlight(frame, TERM_SIZE, (901, 154, 1277, 182), alpha=0.07)
                elif 17.25 <= t < 17.42:
                    self._draw_menu_highlight(frame, TERM_SIZE, (901, 184, 1277, 212), alpha=0.07)
                elif t >= 17.42:
                    self._draw_menu_highlight(frame, TERM_SIZE, (901, 214, 1277, 242), alpha=0.11)
                if 17.75 <= t < 17.89:
                    pressed = True
                if t >= 17.75:
                    ripples.append((self.pt_layout_opt_4, t - 17.75))
            else:
                # Real 2x2 grid with three terminals, Statistics and an AI summary; cursor glides to Microphone
                grid = self._layout_anim_frame(t)
                if t < 18.42:
                    frame = Image.blend(self.card_cache["terminal-layout-menu"], grid, ease_in_out((t - 18.00) / 0.42))
                else:
                    frame = grid
                if t - 17.75 < 0.44:
                    ripples.append((self.pt_layout_opt_4, t - 17.75))
                if t < 19.60:
                    # Subtle settle toward center-top while viewer admires the agents and statistics
                    cursor = quad_bezier(self.pt_layout_opt_4, to_canvas(TERM_SIZE, 980, 340),
                                         clamp((t - 18.20) / 1.10), arc=0.10)
                elif t < 21.15:
                    cursor = quad_bezier(to_canvas(TERM_SIZE, 980, 340), self.pt_mic_btn,
                                         (t - 19.60) / 1.55, arc=-0.14)
                else:
                    cursor = self.pt_mic_btn
                # Show crisp F8 hotkey badge when cursor hovers/clicks Microphone
                if t >= 20.95:
                    keycap = ("F8", self.pt_mic_btn, clamp((t - 20.95) / 0.20))
                if 21.40 <= t < 21.54:
                    pressed = True
                if t >= 21.40:
                    ripples.append((self.pt_mic_btn, t - 21.40))

        # --- Chapter 4 (21.8 -> 29.6s): Voice dictation + AI refinement + Send ---
        elif t < 29.6:
            if t < 25.55:
                # Voice listening popup pops over dimmed 4-pane terminal; live waveform + progressive typing
                u_open = clamp((t - 21.80) / 0.28)
                e_open = ease_out_cubic(u_open)
                bg = (Image.blend(self._layout_anim_frame(t), self.dim_layout, e_open)
                      if u_open < 1.0 else self.dim_layout.copy())
                voice_img = self._voice_listening_raw(max(0.0, t - 22.05), duration=3.35)
                frame = self._paste_modal(bg, voice_img, alpha=e_open, scale_mul=0.94 + 0.06 * e_open)
                if t - 21.40 < 0.44:
                    ripples.append((self.pt_mic_btn, t - 21.40))
                if t < 22.35:
                    keycap = ("F8", self.pt_mic_btn, clamp(1.0 - (t - 21.80) / 0.55))
                if t < 24.10:
                    # Keep pointer resting politely at top-right while text dictates
                    cursor = self.pt_mic_btn
                elif t < 25.15:
                    cursor = quad_bezier(self.pt_mic_btn, self.pt_voice_stop, (t - 24.10) / 1.05, arc=0.14)
                else:
                    cursor = self.pt_voice_stop
                if 25.30 <= t < 25.44:
                    pressed = True
                if t >= 25.30:
                    ripples.append((self.pt_voice_stop, t - 25.30))
            elif t < 28.55:
                # Transition to "Refined by AI" review -> cursor glides to Send (4 s) and clicks!
                u_rev = clamp((t - 25.55) / 0.30)
                if u_rev < 1.0:
                    finished_listen = self._voice_listening_raw(3.35, duration=3.35)
                    modal_raw = Image.blend(finished_listen, self.raw["voice-review"], ease_in_out(u_rev))
                else:
                    modal_raw = self.raw["voice-review"]
                frame = self._paste_modal(self.dim_layout.copy(), modal_raw, alpha=1.0, scale_mul=1.0)
                if t - 25.30 < 0.44:
                    ripples.append((self.pt_voice_stop, t - 25.30))
                if t < 26.25:
                    cursor = self.pt_voice_stop
                elif t < 27.65:
                    cursor = quad_bezier(self.pt_voice_stop, self.pt_voice_send, (t - 26.25) / 1.40, arc=-0.12)
                else:
                    cursor = self.pt_voice_send
                if 28.28 <= t < 28.42:
                    pressed = True
                if t >= 28.28:
                    ripples.append((self.pt_voice_send, t - 28.28))
            else:
                # Voice popup closes back to 4-pane view; cursor glides onto Atlas usage meters & clicks!
                u_close = clamp((t - 28.55) / 0.24)
                live_grid = self._layout_anim_frame(t)
                if u_close < 1.0:
                    e_c = ease_out_cubic(u_close)
                    bg = Image.blend(self.dim_layout, live_grid, e_c)
                    frame = self._paste_modal(bg, self.raw["voice-review"], alpha=1.0 - e_c, scale_mul=1.0 - 0.04 * e_c)
                else:
                    frame = live_grid
                if t - 28.28 < 0.44:
                    ripples.append((self.pt_voice_send, t - 28.28))
                if t < 29.32:
                    cursor = quad_bezier(self.pt_voice_send, self.pt_pane0_usage, clamp((t - 28.60) / 0.72), arc=-0.12)
                else:
                    cursor = self.pt_pane0_usage
                if 29.36 <= t < 29.50:
                    pressed = True
                if t >= 29.36:
                    ripples.append((self.pt_pane0_usage, t - 29.36))

        # --- Chapter 5 (29.6 -> 37.0s): Usage page + live interactive hover across all 7 bars ---
        else:
            if t < 30.20:
                u = clamp((t - 29.60) / 0.42)
                if u < 1.0:
                    frame = Image.blend(self._layout_anim_frame(t), self.card_cache["usage-base"], ease_in_out(u))
                else:
                    frame = self.card_cache["usage-base"].copy()
                if t - 29.36 < 0.44:
                    ripples.append((self.pt_pane0_usage, t - 29.36))
                cursor = quad_bezier(self.pt_pane0_usage, self.pt_usage_bars[0], clamp((t - 29.60) / 0.60), arc=0.14)
            elif t < 35.60:
                # Smoothly glide across all 7 daily token bars (9 Dec -> 15 Dec) while BoosterAI's
                # real --fake-chart-hover highlight, dotted line & value box follow the pointer!
                sweep_u = clamp((t - 30.20) / 5.10)
                e_sweep = ease_in_out(sweep_u)
                bar_pos = e_sweep * (len(self.pt_usage_bars) - 1)
                bar_idx = min(len(self.pt_usage_bars) - 1, round(bar_pos))
                frame = self.card_cache[f"usage-h{bar_idx}"].copy()
                x0 = self.pt_usage_bars[0][0]
                x1 = self.pt_usage_bars[-1][0]
                cx = x0 + (x1 - x0) * e_sweep
                # Subtle natural vertical wave over the stacked bar heights
                cy = self.pt_usage_bars[0][1] + 10.0 * e_sweep - 8.0 * math.sin(e_sweep * math.pi)
                cursor = (cx, cy)
            else:
                # Settle on last bar / base and fade cursor out gracefully before the loop crossfade.
                frame = self.card_cache["usage-h6"].copy()
                cursor = self.pt_usage_bars[-1]
                cursor_alpha = clamp(1.0 - (t - 35.60) / 0.60)

        # Draw keycap, click ripples, and cursor on top of the stage.
        if keycap is not None:
            self._draw_keycap(frame, keycap[0], keycap[1], keycap[2])
        for r_pos, r_age in ripples:
            self._draw_ripple(frame, r_pos, r_age)
        self._draw_cursor(frame, cursor, pressed=pressed, alpha=cursor_alpha)
        self._caption(frame, t)
        return frame

    def render_frame(self, t):
        """Render final 1280x720 RGB frame at time t, with a seamless loop blend at the end."""
        frame = self._scene_frame(t)
        if t > TOTAL_DURATION - LOOP_FADE:
            alpha = clamp((t - (TOTAL_DURATION - LOOP_FADE)) / LOOP_FADE)
            if not hasattr(self, "_first_frame"):
                self._first_frame = self._scene_frame(0.0)
            frame = self.Image.blend(frame, self._first_frame, ease_in_out(alpha))
        return frame


def stream_frames(composer, sink):
    count = round(TOTAL_DURATION * FPS)
    poster_frame = None
    for n in range(count):
        t = n / FPS
        image = composer.render_frame(t)
        if n == 0:
            poster_frame = image.copy()
            composer._first_frame = poster_frame
        sink.write(image.tobytes())
    return poster_frame, TOTAL_DURATION


def encode(ffmpeg, composer, out, codec_args):
    cmd = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-f", "rawvideo", "-pix_fmt", "rgb24",
           "-s", f"{WIDTH}x{HEIGHT}", "-r", str(FPS), "-i", "-", "-an", *codec_args, str(out)]
    process = subprocess.Popen(cmd, stdin=subprocess.PIPE)
    poster_frame, total = stream_frames(composer, process.stdin)
    process.stdin.close()
    if process.wait() != 0:
        fail(f"ffmpeg failed for {out.name}")
    return poster_frame, total


def vtt_time(seconds):
    ms = round(seconds * 1000)
    return f"{ms // 3600000:02}:{ms // 60000 % 60:02}:{ms // 1000 % 60:02}.{ms % 1000:03}"


def write_vtt(path):
    lines = ["WEBVTT", ""]
    for i, (start, end, _, sv_caption) in enumerate(CHAPTERS, 1):
        lines += [str(i), f"{vtt_time(start)} --> {vtt_time(end)}", sv_caption, ""]
    path.write_text("\n".join(lines), encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--out", type=Path, default=ROOT / "docs", help="output folder (default: docs/)")
    parser.add_argument("--frames", type=Path, help="keep the rendered screenshots in this folder")
    parser.add_argument("--no-build", action="store_true", help="use the existing Release build")
    parser.add_argument("--crf", type=int, default=34, help="VP9 quality, higher is smaller (default 34)")
    parser.add_argument("--mp4-crf", type=int, default=29, help="H.264 quality, higher is smaller (default 29)")
    parser.add_argument("--no-mp4", action="store_true", help="skip the H.264 fallback intro.mp4 (it is also left out when it would exceed 4 MB)")
    args = parser.parse_args()

    ffmpeg = find_ffmpeg()
    load_pillow()
    with tempfile.TemporaryDirectory(prefix="intro-video-") as tmp:
        tmp = Path(tmp)
        shots = args.frames or tmp / "shots"
        shots.mkdir(parents=True, exist_ok=True)
        config = tmp / "neutral-en.json"
        config.write_text(json.dumps(CONFIG, indent=1), encoding="utf-8")
        render(shots, config, build=not args.no_build)

        composer = Composer(shots)
        args.out.mkdir(parents=True, exist_ok=True)
        webm = args.out / "intro.webm"
        print("Encoding intro.webm (VP9)...")
        poster_frame, total = encode(ffmpeg, composer, webm, [
            "-c:v", "libvpx-vp9", "-b:v", "0", "-crf", str(args.crf), "-row-mt", "1", "-deadline", "good",
            "-cpu-used", "2", "-g", str(FPS * 8), "-pix_fmt", "yuv420p"])
        poster = args.out / "intro-poster.png"
        poster_frame.quantize(colors=256, method=composer.Image.Quantize.MEDIANCUT,
                              dither=composer.Image.Dither.NONE).save(poster, optimize=True)
        write_vtt(args.out / "intro.sv.vtt")
        used = webm.stat().st_size + poster.stat().st_size
        mp4 = args.out / "intro.mp4"
        mp4_info = ""
        if not args.no_mp4:
            print("Encoding intro.mp4 (H.264)...")
            encode(ffmpeg, composer, mp4, ["-c:v", "libx264", "-crf", str(args.mp4_crf), "-preset", "slow",
                                           "-pix_fmt", "yuv420p", "-movflags", "+faststart"])
            if used + mp4.stat().st_size > BUDGET:
                print(f"intro.mp4 ({mp4.stat().st_size / 1e6:.2f} MB) would exceed the 4 MB budget; removed.")
                mp4.unlink()
            else:
                used += mp4.stat().st_size
                mp4_info = f", intro.mp4 {mp4.stat().st_size / 1e6:.2f} MB"
        print(f"Done: {total:.1f} s at {WIDTH}x{HEIGHT}, {FPS} fps; intro.webm {webm.stat().st_size / 1e6:.2f} MB"
              f"{mp4_info}, poster {poster.stat().st_size / 1e6:.2f} MB, total {used / 1e6:.2f} MB")
        if used > BUDGET:
            fail(f"the video files take {used / 1e6:.2f} MB, over the 4 MB budget: raise --crf")


if __name__ == "__main__":
    main()
