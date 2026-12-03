# Optional local OCR components

The self-contained InvoiceDesk directory includes the application-owned Python worker and the built-in KIE prompt. The full OCR publishing script adds the model files, the llama.cpp release with CUDA runtime libraries, the portable Python distribution and pinned Python wheels. Keep the licenses directory and package notices when distributing the full OCR directory.

| Component | License or distribution terms |
| --- | --- |
| llama.cpp b10568 | [MIT and bundled notices](https://github.com/ggml-org/llama.cpp/blob/873e5d8e39feb34a376e0efd01bf3f665dfffeb5/LICENSE) |
| CUDA 12.4 runtime and cuBLAS | [NVIDIA CUDA Toolkit EULA and redistributables](https://docs.nvidia.com/cuda/archive/12.4.1/eula/index.html) |
| Xiaomi-OCR-0 and community GGUF conversions | [Original Apache-2.0 model](https://huggingface.co/xiaomi-research/Xiaomi-OCR-0) · [xzl01 Apache-2.0 license and notices](https://github.com/xzl01/Xiaomi-OCR-0-GGUF/tree/v1.0.0) · [richardyoung model card](https://huggingface.co/richardyoung/Xiaomi-OCR-0-GGUF) · [prithivMLmods model card](https://huggingface.co/prithivMLmods/Xiaomi-OCR-0-GGUF) |
| PP-OCRv6 models, PaddleOCR and PaddleX | [PaddleOCR Apache-2.0](https://github.com/PaddlePaddle/PaddleOCR/blob/v3.7.0/LICENSE) · [PaddleX Apache-2.0](https://github.com/PaddlePaddle/PaddleX/blob/v3.7.0/LICENSE) · [Official detection model](https://huggingface.co/PaddlePaddle/PP-OCRv6_medium_det_onnx) · [Official recognition model](https://huggingface.co/PaddlePaddle/PP-OCRv6_medium_rec_onnx) |
| ONNX Runtime CPU 1.26.0 | [MIT and third-party notices](https://github.com/microsoft/onnxruntime/tree/v1.26.0) |
| Python 3.12.14 | [Python Software Foundation license](https://docs.python.org/3.12/license.html) |

The Windows worker dependency set is pinned in `scripts/requirements-ocr-win-x64.txt`. Transitive Python packages keep their respective licenses and notices in the downloaded wheel metadata.
