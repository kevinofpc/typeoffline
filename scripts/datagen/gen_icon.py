# 生成简单的麦克风图标（暂用，PRD 第 11 节：正式图标待定）
import sys
from PIL import Image, ImageDraw
def draw(size, color=(37, 99, 235)):
    s = size * 4
    im = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    d.ellipse([s*0.04, s*0.04, s*0.96, s*0.96], fill=color)
    w = s * 0.22
    cx = s / 2
    d.rounded_rectangle([cx - w/2, s*0.2, cx + w/2, s*0.58], radius=w/2, fill="white")
    lw = max(4, int(s * 0.06))
    d.arc([cx - s*0.2, s*0.33, cx + s*0.2, s*0.67], start=0, end=180, fill="white", width=lw)
    d.line([cx, s*0.67, cx, s*0.78], fill="white", width=lw)
    d.line([cx - s*0.12, s*0.78, cx + s*0.12, s*0.78], fill="white", width=lw)
    return im.resize((size, size), Image.LANCZOS)
sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
imgs = [draw(z) for z in sizes]
imgs[-1].save(sys.argv[1], sizes=[(z, z) for z in sizes], append_images=imgs[:-1])
print("ok")
