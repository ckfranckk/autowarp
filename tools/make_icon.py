"""Gera assets/autowarp.ico (multi-tamanho) e assets/autowarp.png. Requer Pillow."""
import math
import os

from PIL import Image, ImageDraw


def make_icon(size=1024):
    S = size
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    pad = int(S * 0.035)
    d.rounded_rectangle(
        [pad, pad, S - pad, S - pad],
        radius=int(S * 0.215),
        fill=(11, 18, 32, 255),
        outline=(51, 65, 85, 255),
        width=int(S * 0.02),
    )
    cx = cy = S / 2.0
    r = S * 0.27
    w = int(S * 0.085)
    color = (34, 211, 238, 255)

    def arrow(start_deg, end_deg):
        d.arc([cx - r, cy - r, cx + r, cy + r], start=start_deg, end=end_deg, fill=color, width=w)
        th = math.radians(end_deg)
        px, py = cx + r * math.cos(th), cy + r * math.sin(th)
        tx, ty = -math.sin(th), math.cos(th)   # tangente no sentido horário
        nx, ny = math.cos(th), math.sin(th)    # radial
        tip = (px + tx * S * 0.15, py + ty * S * 0.15)
        b1 = (px - tx * S * 0.07 + nx * S * 0.12, py - ty * S * 0.07 + ny * S * 0.12)
        b2 = (px - tx * S * 0.07 - nx * S * 0.12, py - ty * S * 0.07 - ny * S * 0.12)
        d.polygon([tip, b1, b2], fill=color)

    arrow(205, 335)
    arrow(25, 155)
    return img


def main():
    here = os.path.dirname(os.path.abspath(__file__))
    assets = os.path.join(here, "..", "assets")
    os.makedirs(assets, exist_ok=True)
    img = make_icon(1024)
    ico = os.path.join(assets, "autowarp.ico")
    img.save(
        ico,
        format="ICO",
        sizes=[(16, 16), (20, 20), (24, 24), (32, 32), (40, 40), (48, 48), (64, 64), (128, 128), (256, 256)],
    )
    img.resize((256, 256), Image.LANCZOS).save(os.path.join(assets, "autowarp.png"))
    print("ok:", os.path.normpath(ico))


if __name__ == "__main__":
    main()
