"""Run the production worker against synthetic invoice fields on Windows."""
import base64
import io
import json
import os
import subprocess
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

root = Path(sys.argv[1])
worker = (Path(sys.argv[2]).resolve() if len(sys.argv) > 2 else
          Path(__file__).resolve().parents[1] / "src/Invoice.App/Ocr/paddle_worker.py")
models = ["PP-OCRv6_medium_det", "PP-OCRv6_medium_rec"]
font = ImageFont.truetype(str(Path(os.environ["WINDIR"]) / "Fonts/arial.ttf"), 56)
requests = []
cases = [("Invoice", "01928374652038174652", "68.90"), ("Invoice", "82736405192837465012", "125.36")]
for fields in cases:
    image = Image.new("RGB", (1000, 400), "white")
    draw = ImageDraw.Draw(image)
    for i, field in enumerate(fields):
        draw.text((65, 40 + i * 110), field, fill="black", font=font)
    stream = io.BytesIO()
    image.save(stream, "PNG")
    requests.append(base64.b64encode(stream.getvalue()) + b"\n")

result = subprocess.run(
    [sys.executable, "-I", "-B", worker, *(root / (m + "_onnx") for m in models),
     *models, "0", "1600", "0.3", "0.6", "1.5", "6"],
    input=b"".join(requests), stdout=subprocess.PIPE, check=True,
)
ready, *responses = map(json.loads, result.stdout.splitlines())
if ready.get("ready") != "CPUExecutionProvider":
    raise RuntimeError(ready)
for expected, response in zip(cases, responses, strict=True):
    if "error" in response:
        raise RuntimeError(response["error"])
    texts = [block["Text"].strip() for block in response["blocks"]]
    print(texts)
    for value in expected:
        if value not in texts:
            raise AssertionError(f"Missing exact field {value!r} in {texts!r}")
