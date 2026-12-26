import base64
import json
import os
import sys
from pathlib import Path

# Reserve stdout for the parent protocol, including when native dependencies log.
reply = os.fdopen(os.dup(sys.stdout.fileno()), "w", encoding="utf-8", newline="\n")
os.dup2(sys.stderr.fileno(), sys.stdout.fileno())
os.environ["CUDA_VISIBLE_DEVICES"] = "-1"
os.environ["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True"
os.environ["HF_HUB_OFFLINE"] = "1"


def offline(event, _):
    if event in ("socket.connect", "socket.getaddrinfo"):
        raise OSError("The local OCR worker has no outbound network access")


sys.addaudithook(offline)


def send(message):
    reply.write(json.dumps(message, ensure_ascii=False, allow_nan=False) + "\n")
    reply.flush()


def fail(exc):
    print(str(exc)[:1500], file=sys.stderr, flush=True)
    send({"error": (type(exc).__name__ + ": " + str(exc))[:1500]})


def main():
    det, rec, det_name, rec_name, threads, side, threshold, box_threshold, unclip, batch = sys.argv[1:]
    for directory in (det, rec):
        if not all((Path(directory) / name).is_file() for name in ("inference.onnx", "inference.yml")):
            raise FileNotFoundError("Local ONNX weights and inference.yml are required")

    import cv2
    import numpy as np
    import onnxruntime
    import psutil
    import yaml
    from paddleocr import PaddleOCR

    if "CPUExecutionProvider" not in onnxruntime.get_available_providers():
        raise RuntimeError("ONNX Runtime CPUExecutionProvider is unavailable")

    def model_name(directory, fallback):
        with (Path(directory) / "inference.yml").open(encoding="utf-8") as source:
            metadata = yaml.safe_load(source)
        return (metadata or {}).get("Global", {}).get("model_name") or fallback

    det_name, rec_name = model_name(det, det_name), model_name(rec, rec_name)
    cv2.setNumThreads(int(threads) if int(threads) else cv2.getNumberOfCPUs())
    ocr = PaddleOCR(
        device="cpu", engine="onnxruntime",
        engine_config={"providers": ["CPUExecutionProvider"], "intra_op_num_threads": int(threads),
                       "inter_op_num_threads": 1},
        text_detection_model_name=det_name, text_detection_model_dir=det,
        text_recognition_model_name=rec_name, text_recognition_model_dir=rec,
        use_doc_orientation_classify=False, use_doc_unwarping=False, use_textline_orientation=False,
        text_det_limit_side_len=int(side), text_det_limit_type="max", text_det_thresh=float(threshold),
        text_det_box_thresh=float(box_threshold), text_det_unclip_ratio=float(unclip), text_rec_score_thresh=0,
        text_recognition_batch_size=int(batch),
    )
    send({"ready": "CPUExecutionProvider"})
    for line in sys.stdin.buffer:
        try:
            header = line.startswith(b"header:")
            payload = line[7:] if header else line
            image = cv2.imdecode(np.frombuffer(base64.b64decode(payload.strip(), validate=True),
                                                dtype=np.uint8), cv2.IMREAD_COLOR)
            if image is None:
                raise ValueError("PNG decode failed")
            left = top = 0
            sx = sy = 1
            if header:
                height, width = image.shape[:2]
                left, right = int(width * .22), int(width * .72)
                top, bottom = int(height * .02), int(height * .19)
                crop = image[top:bottom, left:right]
                if not crop.size:
                    raise ValueError("Header crop is empty")
                # The darkest strokes of a red title remain distinct from a brighter overprinted stamp.
                maximum = crop.max(axis=2)
                _, strokes = cv2.threshold(maximum, 175, 255, cv2.THRESH_BINARY)
                scale = min(1.7, 2048 / crop.shape[1], 1024 / crop.shape[0])
                image = cv2.resize(strokes, None, fx=scale, fy=scale, interpolation=cv2.INTER_CUBIC)
                sx, sy = image.shape[1] / crop.shape[1], image.shape[0] / crop.shape[0]
                image = cv2.cvtColor(image, cv2.COLOR_GRAY2BGR)
            result, = ocr.predict(image)
            texts, scores, polygons = result["rec_texts"], result["rec_scores"], result["rec_polys"]
            if not len(texts) == len(scores) == len(polygons):
                raise ValueError("Unexpected OCR result size")
            send({"peakWorkingSetBytes": getattr(psutil.Process().memory_info(), "peak_wset", None),
                  "blocks": [{"Text": text, "Score": float(score),
                              "Polygon": [{"X": left + round(int(x) / sx), "Y": top + round(int(y) / sy)} for x, y in polygon]}
                             for text, score, polygon in zip(texts, scores, polygons)]})
        except Exception as exc:  # noqa: BLE001 - report any engine failure to the caller and keep serving images
            fail(exc)


if __name__ == "__main__":
    try:
        if sys.argv[1:] == ["--probe"]:
            from inspect import signature

            import cv2
            import numpy
            import onnxruntime
            import psutil
            from paddleocr import PaddleOCR
            if "CPUExecutionProvider" not in onnxruntime.get_available_providers():
                raise RuntimeError("ONNX Runtime CPUExecutionProvider is unavailable")
            send({"OpenCV": cv2.__version__, "NumPy": numpy.__version__, "psutil": psutil.__version__,
                  "Python": sys.version.split()[0], "ONNX Runtime": onnxruntime.__version__,
                  "Providers": onnxruntime.get_available_providers(), "PaddleOCR": str(signature(PaddleOCR))})
        else:
            main()
    except Exception as exc:  # noqa: BLE001 - report startup failures via JSON before exiting nonzero
        fail(exc)
        sys.exit(1)
