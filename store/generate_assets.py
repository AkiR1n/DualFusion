#!/usr/bin/env python3
"""Generate all Microsoft Store MSIX visual assets and Partner Center promotional artwork from src/controller.svg."""

from pathlib import Path
import math
import subprocess
import sys
import tempfile
from PIL import Image, ImageDraw, ImageFilter, ImageFont

ROOT = Path(__file__).resolve().parent.parent
SVG_PATH = ROOT / "src" / "controller.svg"
ASSETS_DIR = ROOT / "store" / "Assets"
ARTWORK_DIR = ROOT / "store" / "listing" / "artwork"
CACHED_MASTER = Path("/tmp/dualfusion-master-1568.png")


def load_master() -> Image.Image:
    if CACHED_MASTER.exists():
        return Image.open(CACHED_MASTER).convert("RGBA")
    chrome = "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
    if not Path(chrome).exists():
        raise FileNotFoundError(
            f"Master PNG {CACHED_MASTER} not found and Chrome not available to rasterize {SVG_PATH}."
        )
    with tempfile.TemporaryDirectory() as td:
        html = Path(td) / "render.html"
        out = Path(td) / "master.png"
        html.write_text(
            f'<!doctype html><html><body style="margin:0;padding:0;background:transparent;overflow:hidden;">'
            f'<img src="file://{SVG_PATH}" style="width:1568px;height:1568px;display:block;"/></body></html>'
        )
        subprocess.run(
            [
                chrome,
                "--headless=new",
                "--disable-gpu",
                "--default-background-color=00000000",
                "--window-size=1568,1568",
                f"--screenshot={out}",
                f"file://{html}",
            ],
            check=True,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        return Image.open(out).convert("RGBA")


def place_centered(master: Image.Image, width: int, height: int, fill_ratio: float) -> Image.Image:
    canvas = Image.new("RGBA", (width, height), (0, 0, 0, 0))
    side = max(1, round(min(width, height) * fill_ratio))
    icon = master.resize((side, side), Image.Resampling.LANCZOS)
    x = (width - side) // 2
    y = (height - side) // 2
    canvas.alpha_composite(icon, (x, y))
    return canvas


def build_msix_assets(master: Image.Image) -> int:
    ASSETS_DIR.mkdir(parents=True, exist_ok=True)
    # Remove stale files so makepri never sees duplicate conflicting qualifiers
    for old in ASSETS_DIR.glob("*.png"):
        old.unlink()

    scales = [100, 125, 150, 200, 400]
    count = 0

    def emit_scaled(prefix: str, base_w: int, base_h: int, ratio: float):
        nonlocal count
        for s in scales:
            w = math.ceil(base_w * s / 100)
            h = math.ceil(base_h * s / 100)
            img = place_centered(master, w, h, ratio)
            img.save(ASSETS_DIR / f"{prefix}.scale-{s}.png", optimize=True)
            count += 1

    emit_scaled("StoreLogo", 50, 50, 0.88)
    emit_scaled("Square44x44Logo", 44, 44, 0.86)
    emit_scaled("SmallTile", 71, 71, 0.72)
    emit_scaled("Square150x150Logo", 150, 150, 0.62)
    emit_scaled("Wide310x150Logo", 310, 150, 0.66)
    emit_scaled("LargeTile", 310, 310, 0.56)
    emit_scaled("SplashScreen", 620, 300, 0.52)

    # Taskbar / Explorer / Start unplated targetsize variants
    for ts in (16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 256):
        img = place_centered(master, ts, ts, 0.92 if ts <= 24 else 0.90)
        img.save(ASSETS_DIR / f"Square44x44Logo.targetsize-{ts}.png", optimize=True)
        img.save(ASSETS_DIR / f"Square44x44Logo.altform-unplated_targetsize-{ts}.png", optimize=True)
        img.save(ASSETS_DIR / f"Square44x44Logo.altform-lightunplated_targetsize-{ts}.png", optimize=True)
        count += 3

    return count


def load_font(size: int, bold: bool = False) -> ImageFont.FreeTypeFont:
    candidates = (
        [
            "/System/Library/Fonts/Supplemental/Arial Bold.ttf",
            "/System/Library/Fonts/SFNS.ttf",
            "/System/Library/Fonts/Helvetica.ttc",
        ]
        if bold
        else [
            "/System/Library/Fonts/SFNS.ttf",
            "/System/Library/Fonts/Helvetica.ttc",
            "/System/Library/Fonts/Supplemental/Arial.ttf",
        ]
    )
    for path in candidates:
        if Path(path).exists():
            try:
                return ImageFont.truetype(path, size)
            except OSError:
                continue
    return ImageFont.load_default()


def make_store_backdrop(width: int, height: int) -> Image.Image:
    # Deep restrained Windows 11 midnight slate canvas with soft dual azure/emerald ambient glow
    bg = Image.new("RGBA", (width, height), (17, 20, 28, 255))
    glow = Image.new("RGBA", (width, height), (0, 0, 0, 0))
    d = ImageDraw.Draw(glow)
    r1 = int(min(width, height) * 0.58)
    r2 = int(min(width, height) * 0.52)
    cx1, cy1 = int(width * 0.34), int(height * 0.36)
    cx2, cy2 = int(width * 0.68), int(height * 0.64)
    d.ellipse((cx1 - r1, cy1 - r1, cx1 + r1, cy1 + r1), fill=(28, 128, 240, 72))
    d.ellipse((cx2 - r2, cy2 - r2, cx2 + r2, cy2 + r2), fill=(36, 178, 114, 62))
    glow = glow.filter(ImageFilter.GaussianBlur(radius=int(min(width, height) * 0.16)))
    bg.alpha_composite(glow)
    return bg


def build_store_artwork(master: Image.Image) -> int:
    ARTWORK_DIR.mkdir(parents=True, exist_ok=True)
    count = 0

    # 1. Partner Center App Icon (300x300 transparent PNG)
    place_centered(master, 300, 300, 0.90).save(ARTWORK_DIR / "StoreIcon-300x300.png", optimize=True)
    count += 1

    # 2. Box Art 1:1 (1080x1080)
    box = make_store_backdrop(1080, 1080)
    icon_box = master.resize((520, 520), Image.Resampling.LANCZOS)
    box.alpha_composite(icon_box, ((1080 - 520) // 2, 196))
    d = ImageDraw.Draw(box)
    title_f = load_font(84, bold=True)
    sub_f = load_font(34, bold=False)
    tb = d.textbbox((0, 0), "DualFusion", font=title_f)
    d.text(((1080 - (tb[2] - tb[0])) // 2, 766), "DualFusion", fill=(244, 247, 252, 255), font=title_f)
    sub = "DualSense Companion for Windows 11"
    sb = d.textbbox((0, 0), sub, font=sub_f)
    d.text(((1080 - (sb[2] - sb[0])) // 2, 874), sub, fill=(182, 196, 218, 230), font=sub_f)
    box.convert("RGB").save(ARTWORK_DIR / "BoxArt-1080x1080.png", optimize=True)
    count += 1

    # 3. Poster Art 2:3 (720x1080)
    poster = make_store_backdrop(720, 1080)
    icon_p = master.resize((420, 420), Image.Resampling.LANCZOS)
    poster.alpha_composite(icon_p, ((720 - 420) // 2, 224))
    d = ImageDraw.Draw(poster)
    pt_f = load_font(68, bold=True)
    ps_f = load_font(28, bold=False)
    tb = d.textbbox((0, 0), "DualFusion", font=pt_f)
    d.text(((720 - (tb[2] - tb[0])) // 2, 704), "DualFusion", fill=(244, 247, 252, 255), font=pt_f)
    sub2 = "DualSense Protocol Companion"
    sb = d.textbbox((0, 0), sub2, font=ps_f)
    d.text(((720 - (sb[2] - sb[0])) // 2, 796), sub2, fill=(182, 196, 218, 230), font=ps_f)
    poster.convert("RGB").save(ARTWORK_DIR / "PosterArt-720x1080.png", optimize=True)
    count += 1

    # 4. Hero Art 16:9 (1920x1080)
    hero = make_store_backdrop(1920, 1080)
    icon_h = master.resize((520, 520), Image.Resampling.LANCZOS)
    hero.alpha_composite(icon_h, (240, (1080 - 520) // 2))
    d = ImageDraw.Draw(hero)
    ht_f = load_font(112, bold=True)
    hs_f = load_font(42, bold=False)
    hc_f = load_font(30, bold=False)
    d.text((830, 355), "DualFusion", fill=(246, 249, 255, 255), font=ht_f)
    d.text((836, 502), "DualSense & Edge Companion for Windows 11", fill=(198, 212, 232, 238), font=hs_f)
    d.text((836, 578), "Multi-Protocol  ·  Radial Overlay  ·  Gyro & Mapping  ·  Hardware Test", fill=(142, 162, 190, 220), font=hc_f)
    hero.convert("RGB").save(ARTWORK_DIR / "HeroArt-1920x1080.png", optimize=True)
    count += 1

    return count


def main() -> int:
    master = load_master()
    n_msix = build_msix_assets(master)
    n_art = build_store_artwork(master)
    print(f"Generated {n_msix} MSIX assets in {ASSETS_DIR} and {n_art} Store artwork files in {ARTWORK_DIR}.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
