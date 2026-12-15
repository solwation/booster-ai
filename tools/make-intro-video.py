#!/usr/bin/env python3
"""Build the landing page's intro video (docs/intro.webm, H.264 fallback docs/intro.mp4), its poster
(docs/intro-poster.png) and Swedish subtitles (docs/intro.sv.vtt).

The video is made only from headless BoosterAI screenshots (`--screenshot` with the neutral
example config below and the `--fake-*` sample modes): no screen is recorded, no microphone,
agent or WSL is used and nothing personal can appear. The frames are composed with Pillow
(burned-in English captions, crossfades) and encoded with ffmpeg.

    python3 tools/make-intro-video.py                 # build, render, compose, encode
    python3 tools/make-intro-video.py --frames DIR    # also keep the rendered screenshots
    python3 tools/make-intro-video.py --no-mp4        # skip the H.264 fallback docs/intro.mp4

Requirements: the .NET SDK (to build and render), Pillow, and an ffmpeg with libvpx-vp9. ffmpeg is
taken from $FFMPEG, then PATH, then the pip package imageio-ffmpeg (`python3 -m pip install --user
imageio-ffmpeg`, a static binary). See docs/DEVELOPMENT.md, "Website and README".
"""
import argparse
import json
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
WIDTH, HEIGHT, FPS = 1280, 720, 25
CAPTION_H = 78        # caption bar at the bottom of every frame
MARGIN = 14           # space around the screenshot above the caption bar
FADE = 0.6            # crossfade between scenes, seconds
BUDGET = 4 * 1024 * 1024  # all committed video files together (webm, optional mp4, poster)

# The README's neutral example: projects Atlas (subtabs Atlas-api, Atlas-tests), Boreal, Cirrus, Delta;
# a claude default account named Privat and an extra Work account. Invented folders only.
CONFIG = {
    "Language": "en",
    "ProjectSearchRoot": "/home/me/Projects",
    "DefaultAccountNames": {"claude": "Privat"},
    "Accounts": [{"Id": "claude-work", "Agent": "claude", "Name": "Work", "Directory": "~/.claude-work"}],
    "Tabs": [
        {"Name": "Atlas", "Directory": "/srv/atlas", "Llm": "claude", "Model": "claude-opus-5-5", "Orkester": True, "Enabled": True,
         "SubTabs": [{"Name": "Atlas-api", "Llm": "codex", "Command": "/review", "CommandArgs": "main"},
                     {"Name": "Atlas-tests", "Llm": "agy"}]},
        {"Name": "Boreal", "Directory": "/srv/boreal", "Llm": "codex", "Enabled": True},
        {"Name": "Cirrus", "Directory": "/srv/cirrus", "Llm": "claude", "Account": "claude-work", "Enabled": True},
        {"Name": "Delta", "Directory": "/srv/delta", "Llm": "agy", "Enabled": True},
    ],
}

# The area above the caption bar. The main window is rendered at a roomier size (rows, gauges and the
# status column all fit) and scaled down into it; the 2x2 layout needs 1440x860 to show four panes.
AREA_W, AREA_H = WIDTH - 2 * MARGIN, HEIGHT - CAPTION_H - 2 * MARGIN
FULL = ["--width", "1380", "--height", "760"]

# Screenshots: name -> BoosterAI arguments.
SHOTS = {
    "main": FULL + ["--fake-limits", "--fake-channel", "status", "--fake-resources", "--anim-time", "400"],
    "import": ["--window", "import", "--width", "1100", "--height", "600"],
    "projects": ["--window", "settings", "--tab", "projects", "--width", "1100", "--height", "600"],
    "agent": ["--fake-agent-list", "0"],
    "starting": FULL + ["--fake-starting", "--fake-limits"],
    "running": FULL + ["--fake-limits", "--fake-channel", "status", "--fake-resources", "--anim-time", "900"],
    "terminal": FULL + ["--fake-terminal-view", "--fake-limits", "--fake-resources", "--anim-time", "400"],
    "layout": ["--width", "1440", "--height", "860", "--fake-terminal-layout", "grid-2x2", "--fake-limits", "--fake-channel", "status"],
    "voice-listening": ["--window", "voice", "--section", "listening"],
    "voice-review": ["--window", "voice"],
    "usage": FULL + ["--fake-usage-view", "0"],
}

# Scenes in order: (screenshot, seconds on screen, English caption, Swedish caption for the optional track,
# background screenshot for a popup or None). The first scene's frame is the poster.
SCENES = [
    ("main", 3.4, "BoosterAI: start every project in one click",
     "BoosterAI: starta alla projekt med ett klick", None),
    ("import", 3.6, "Add a project: find folders with git or agent instructions",
     "Lägg till ett projekt: hitta mappar med git eller agentinstruktioner", None),
    ("projects", 3.4, "Each project becomes a tab with its own colour and subtabs",
     "Varje projekt blir en flik med egen färg och underflikar", None),
    ("agent", 4.2, "Pick the Agent and Model for each tab",
     "Välj Agent och Modell för varje flik", None),
    ("starting", 3.0, "Start: every checked tab opens at once",
     "Starta: alla markerade flikar öppnas på en gång", None),
    ("running", 5.0, "Follow each agent's status and plan usage in the main window",
     "Följ varje agents status och kvot i huvudfönstret", None),
    ("terminal", 4.6, "Watch the agent work in the built-in terminal view",
     "Se agenten arbeta i den inbyggda terminalvyn", None),
    ("layout", 3.8, "Run several agents side by side",
     "Kör flera agenter sida vid sida", None),
    ("voice-listening", 3.4, "Speak a prompt: transcribed locally on your computer",
     "Tala in en prompt: den skrivs ut lokalt på datorn", "terminal"),
    ("voice-review", 4.0, "Refine it with AI, then send it to the tab",
     "Förbättra den med AI och skicka den till fliken", "terminal"),
    ("usage", 4.6, "Open a tab's usage page: tokens, quotas and history",
     "Öppna flikens användningssida: tokens, kvoter och historik", None),
]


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
    for name, args in SHOTS.items():
        out = shots_dir / f"{name}.png"
        print(f"Rendering {name}...")
        cmd = ["dotnet", "run", "--project", str(project), "-c", "Release", "--no-build", "--",
               "--screenshot", str(out), "--theme", "dark", "--config", str(config), *args]
        result = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True, timeout=300)
        if result.returncode != 0 or not out.exists():
            fail(f"rendering {name} failed ({result.returncode}):\n{result.stdout}\n{result.stderr}")


class Composer:
    def __init__(self, shots_dir):
        self.Image, self.Draw, self.Filter, font = load_pillow()
        fonts = ROOT / "assets" / "fonts"
        self.font = font.truetype(str(fonts / "IBMPlexSans-Medium.ttf"), 27)
        self.small = font.truetype(str(fonts / "IBMPlexSans-SemiBold.ttf"), 17)
        self.shots_dir = shots_dir
        self.background = self._background()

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

    def shot(self, name):
        image = self.Image.open(self.shots_dir / f"{name}.png").convert("RGB")
        scale = min(AREA_W / image.width, AREA_H / image.height, 1.0)
        if scale < 1.0:
            image = image.resize((round(image.width * scale), round(image.height * scale)), self.Image.LANCZOS)
        return image

    def _paste_card(self, frame, image, x, y, radius=12):
        Image = self.Image
        shadow = Image.new("L", (WIDTH, HEIGHT), 0)
        self.Draw.Draw(shadow).rounded_rectangle((x + 4, y + 10, x + image.width + 4, y + image.height + 10), radius, fill=150)
        shadow = shadow.filter(self.Filter.GaussianBlur(14))
        frame.paste(Image.new("RGB", (WIDTH, HEIGHT), (0, 0, 0)), (0, 0), shadow)
        mask = Image.new("L", image.size, 0)
        self.Draw.Draw(mask).rounded_rectangle((0, 0, image.width - 1, image.height - 1), radius, fill=255)
        frame.paste(image, (x, y), mask)
        self.Draw.Draw(frame).rounded_rectangle((x, y, x + image.width - 1, y + image.height - 1), radius,
                                                outline=(60, 70, 92), width=1)

    def frame(self, index, scene):
        name, _, caption, _, under = scene
        frame = self.background.copy()
        top = MARGIN
        if under:
            back = self.shot(under)
            dim = self.Image.blend(back, self.Image.new("RGB", back.size, (0, 0, 0)), 0.55)
            self._paste_card(frame, dim, (WIDTH - back.width) // 2, top + (AREA_H - back.height) // 2)
        image = self.shot(name)
        self._paste_card(frame, image, (WIDTH - image.width) // 2, top + (AREA_H - image.height) // 2)
        self._caption(frame, index, caption)
        return frame

    def _caption(self, frame, index, caption):
        d = self.Draw.Draw(frame)
        y0 = HEIGHT - CAPTION_H
        chip = f"{index + 1}/{len(SCENES)}"
        cw = d.textlength(chip, font=self.small) + 22
        tw = d.textlength(caption, font=self.font)
        total = cw + 16 + tw
        x = (WIDTH - total) / 2
        cy = y0 + CAPTION_H / 2 - 4
        d.rounded_rectangle((x, cy - 16, x + cw, cy + 16), 16, fill=(56, 189, 248))
        d.text((x + cw / 2, cy), chip, font=self.small, fill=(9, 12, 19), anchor="mm")
        d.text((x + cw + 16, cy), caption, font=self.font, fill=(248, 250, 252), anchor="lm")


def timeline():
    """(start, end) of every scene; each scene's start overlaps the previous one by FADE."""
    t, spans = 0.0, []
    for i, scene in enumerate(SCENES):
        start = t
        end = start + scene[1] + (FADE if i < len(SCENES) - 1 else 0)
        spans.append((start, end))
        t = end - FADE if i < len(SCENES) - 1 else end
    return spans


def stream_frames(composer, sink):
    Image = composer.Image
    frames = [composer.frame(i, s) for i, s in enumerate(SCENES)]
    spans = timeline()
    total = spans[-1][1]
    # Loop seamlessly: the last FADE seconds blend back into the first scene.
    count = round(total * FPS)
    for n in range(count):
        t = n / FPS
        i = max(k for k, (s, _) in enumerate(spans) if s <= t)
        image = frames[i]
        if i > 0 and t < spans[i - 1][1]:
            alpha = (t - spans[i][0]) / FADE
            image = Image.blend(frames[i - 1], frames[i], min(max(alpha, 0.0), 1.0))
        elif i == len(SCENES) - 1 and t > total - FADE:
            alpha = (t - (total - FADE)) / FADE
            image = Image.blend(frames[i], frames[0], min(max(alpha, 0.0), 1.0))
        sink.write(image.tobytes())
    return frames, total


def encode(ffmpeg, composer, out, codec_args):
    cmd = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-f", "rawvideo", "-pix_fmt", "rgb24",
           "-s", f"{WIDTH}x{HEIGHT}", "-r", str(FPS), "-i", "-", "-an", *codec_args, str(out)]
    process = subprocess.Popen(cmd, stdin=subprocess.PIPE)
    frames, total = stream_frames(composer, process.stdin)
    process.stdin.close()
    if process.wait() != 0:
        fail(f"ffmpeg failed for {out.name}")
    return frames, total


def vtt_time(seconds):
    ms = round(seconds * 1000)
    return f"{ms // 3600000:02}:{ms // 60000 % 60:02}:{ms // 1000 % 60:02}.{ms % 1000:03}"


def write_vtt(path, spans):
    lines = ["WEBVTT", ""]
    for i, ((start, end), scene) in enumerate(zip(spans, SCENES)):
        lines += [str(i + 1), f"{vtt_time(start + (FADE / 2 if i else 0))} --> {vtt_time(end - FADE / 2)}", scene[3], ""]
    path.write_text("\n".join(lines), encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--out", type=Path, default=ROOT / "docs", help="output folder (default: docs/)")
    parser.add_argument("--frames", type=Path, help="keep the rendered screenshots in this folder")
    parser.add_argument("--no-build", action="store_true", help="use the existing Release build")
    parser.add_argument("--crf", type=int, default=38, help="VP9 quality, higher is smaller (default 38)")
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
        frames, total = encode(ffmpeg, composer, webm, [
            "-c:v", "libvpx-vp9", "-b:v", "0", "-crf", str(args.crf), "-row-mt", "1", "-deadline", "good",
            "-cpu-used", "2", "-g", str(FPS * 10), "-pix_fmt", "yuv420p"])
        poster = args.out / "intro-poster.png"
        frames[0].quantize(colors=256, method=composer.Image.Quantize.MEDIANCUT, dither=composer.Image.Dither.NONE).save(poster, optimize=True)
        write_vtt(args.out / "intro.sv.vtt", timeline())
        used = webm.stat().st_size + poster.stat().st_size
        mp4 = args.out / "intro.mp4"
        if not args.no_mp4:
            print("Encoding intro.mp4 (H.264)...")
            encode(ffmpeg, composer, mp4, ["-c:v", "libx264", "-crf", "30", "-preset", "slow", "-tune", "stillimage",
                                           "-pix_fmt", "yuv420p", "-movflags", "+faststart"])
            if used + mp4.stat().st_size > BUDGET:
                print(f"intro.mp4 ({mp4.stat().st_size / 1e6:.2f} MB) would exceed the 4 MB budget; removed.")
                mp4.unlink()
            else:
                used += mp4.stat().st_size
        print(f"Done: {total:.1f} s at {WIDTH}x{HEIGHT}, {FPS} fps; intro.webm {webm.stat().st_size / 1e6:.2f} MB, "
              f"poster {poster.stat().st_size / 1e6:.2f} MB, total {used / 1e6:.2f} MB")
        if used > BUDGET:
            fail(f"the video files take {used / 1e6:.2f} MB, over the 4 MB budget: raise --crf")


if __name__ == "__main__":
    main()
