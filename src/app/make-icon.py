from pathlib import Path

from PIL import Image, ImageDraw


size = 256
icon = Image.new("RGBA", (size, size))
draw = ImageDraw.Draw(icon)
draw.rounded_rectangle((8, 8, 248, 248), radius=60, fill="#13483c")
draw.rounded_rectangle((52, 137, 92, 192), radius=10, fill="#8dd3bb")
draw.rounded_rectangle((108, 104, 148, 192), radius=10, fill="#58b597")
draw.rounded_rectangle((164, 65, 204, 192), radius=10, fill="#e4f7eb")
icon.save(Path(__file__).with_name("ModelRadar.ico"), sizes=[(n, n) for n in (16, 20, 24, 32, 40, 48, 64, 128, 256)])
