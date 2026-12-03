# Windows 本地双 OCR

可靠原生 PDF 继续直接解析。单页扫描 PDF、图片或原生文本存疑的单页 PDF 可用双本地 OCR。两个引擎各自读取同一哈希对应的文件快照，然后比较发票号码、开票日期、价税合计和购买方税号。真实税号与任务目标不同会进入税号异常。模型意见不一致、缺少字段、版式或单票条件不明时，可在原件旁查看证据并人工复核。

## 安装

基础发布目录支持 Windows x64，与 PR 1 的 .NET 10 支持范围相同。可选 OCR 组件独立存放。首次准备组件需要网络和足够磁盘空间。应用启动、打开设置和扫描文件均不会下载组件。

在一台联网的 Windows x64 电脑上，从仓库根目录执行以下命令。准备脚本会验证 llama.cpp 发布 ZIP、GGUF、ONNX 及 YAML 的 SHA-256。它将验证后的路径写入 OCR 验证用 JSON，供填写界面设置或运行验证。

~~~powershell
$ocrDir = 'D:\InvoiceOCR-components'
.\scripts\Prepare-LocalOcrModels.ps1 -Directory $ocrDir
uv python install 3.12.14
uv venv --python 3.12.14 "$ocrDir\.venv"
uv pip sync --python "$ocrDir\.venv\Scripts\python.exe" scripts\requirements-ocr-win-x64.txt
~~~

默认使用已通过合成票验收的 prithivMLmods Q4_K_M 和 xzl01 F16 投影器。已有 `Xiaomi-OCR-0.Q4_K_M.gguf` 可通过 `-ExistingXiaomiQ4 D:\Projects\xiaomi-ocr-0\Xiaomi-OCR-0.Q4_K_M.gguf` 复用。传入 `-Quantization Q8_0` 可准备 richardyoung Q8_0 和同一修订的 F16 投影器。若要用相同转换来源和投影器对照两种量化，另用 `-MatchedGguf` 准备其 Q4_K_M 版本。

断网部署时，复制模型及 llama.cpp 目录。Python 虚拟环境引用基础解释器路径，应在目标机的本地 Python 3.12.14 下重新创建。可在联网机器上预备 Windows x64 Python 发行包和 wheelhouse，再在目标机按以下方法离线安装。联机准备与离线安装分别使用对应的两个命令。

~~~powershell
# 联网 Windows x64 上，用带 pip 的 Python 3.12 预下载 Windows wheels
python -m pip download --only-binary=:all: -r scripts\requirements-ocr-win-x64.txt -d D:\ocr-wheelhouse

# 目标 Windows x64 上，用本地 Python 3.12.14 创建环境、从 wheelhouse 安装
uv venv --offline --python D:\Python312\python.exe "$ocrDir\.venv"
uv pip sync --offline --no-index --find-links D:\ocr-wheelhouse --python "$ocrDir\.venv\Scripts\python.exe" scripts\requirements-ocr-win-x64.txt
~~~

在 **设置 → 本地 OCR 设置** 浏览并选择 `llama-server.exe`、语言权重、F16 投影器、虚拟环境的 `python.exe`、检测模型目录和识别模型目录。点击 **选择样本并测试实际图片推理**，核对两边的字段、CUDA 层卸载和 CPU 提供程序。保存 OCR 设置后，再点击外层的 **保存设置**。重扫旧任务会处理 PR 1 中待 OCR 的记录。想忽略已有识别缓存时，选中记录后点击 **重跑本地 OCR**。已保存的人工结论仍与原内容哈希绑定。

### 固定版本

| 组件 | 固定版本 |
| --- | --- |
| llama.cpp | `b10568`，Windows 官方构建提交 `873e5d8e39feb34a376e0efd01bf3f665dfffeb5`，CUDA 12.4 x64 |
| 默认 Q4_K_M | prithivMLmods 修订 `7bbfa072e0f3d70ac722e26fbccef5b9f64b7121`，配合 xzl01 `v1.0.0` F16 投影器 |
| Q8_0 及同源 Q4_K_M 对照 | richardyoung 修订 `a0cb6d2813d1bf778f06d22bb7a78e35bc4287b8`，配合同一修订的 F16 投影器 |
| PP-OCRv6 medium 检测和识别 | PaddlePaddle 官方 ONNX，检测 `61323801669c338b7891481ec7bac61ce31b576a`，识别 `50c7eacafc52fa7bcf4194e8cd08e46f8558504b` |
| PP-OCRv6 small 检测和识别 | PaddlePaddle 官方 ONNX，检测 `28fe5895c24fd108c19eb3e8479f4ab385fbfc62`，识别 `b8f84f0b80c529de40b4fbb3544b84fa7233a513` |
| OCR 工作进程 | Python 3.12.14 x64、PaddleOCR 3.7.0、PaddleX 3.7.0、ONNX Runtime 1.26.0 CPU |

PP-OCRv6 工作进程直接复用官方检测、裁剪、识别、字典和解码，强制使用 `CPUExecutionProvider`。识别字典位于识别模型的 `inference.yml`。发布基线为 medium。切换 small 时，在准备脚本中使用 `-Variant small`，并在界面选择 small 和对应的两个模型目录。

Xiaomi 模型使用 Qwen3.5 多模态 GGUF、匹配的视觉投影器和 llama.cpp 图像预处理。KIE 提示词在 `src/Invoice.Core/Ocr/invoice-kie.txt`，可在设置中替换。默认使用 GGUF 的 Jinja 模板，发送单图和单条用户消息，关掉思考、提示缓存和上下文检查点，并用该版本支持的 JSON Schema 约束响应。C# 验证生成是否正常结束，并独立检查 JSON、字段类型、字段证据及业务约束。PP-OCRv6 的文本框坐标为处理后图像的像素坐标，原点在左上。关联记录含输出尺寸、原件尺寸、EXIF 方向、追加旋转及 PDF 页框和旋转。Xiaomi 的 KIE 返回文本证据。

[llama.cpp b10568](https://github.com/ggml-org/llama.cpp/releases/tag/b10568) · [Xiaomi-OCR-0](https://github.com/xiaomi-research/Xiaomi-OCR-0) · [prithivMLmods 权重](https://huggingface.co/prithivMLmods/Xiaomi-OCR-0-GGUF/tree/7bbfa072e0f3d70ac722e26fbccef5b9f64b7121) · [xzl01 F16 投影器](https://github.com/xzl01/Xiaomi-OCR-0-GGUF/releases/tag/v1.0.0) · [richardyoung 量化](https://huggingface.co/richardyoung/Xiaomi-OCR-0-GGUF/tree/a0cb6d2813d1bf778f06d22bb7a78e35bc4287b8) · [PaddleOCR 文档](https://www.paddleocr.ai/latest/en/version3.x/algorithm/PP-OCRv6/PP-OCRv6.html)

## MX150 和显存

目标为 Pascal Compute Capability 6.1。Windows 驱动应选同时支持实际 MX150 和 CUDA 12.4 的版本。建议使用支持该 GPU 的 551.78 或更高版本作为起点。预编译 DLL 可先用 `cuobjdump --list-elf ggml-cuda.dll` 和 `cuobjdump --list-ptx ggml-cuda.dll` 检查 `sm_61`。若没有可用的核函数，使用 CUDA 12.4 Update 1 和 VS 2022 v143 14.39（MSVC 19.39）的 x64 开发者终端构建。 [NVIDIA CUDA 12.4 Update 1 驱动要求](https://docs.nvidia.com/cuda/archive/12.4.1/cuda-toolkit-release-notes/) · [CUDA 12.4 Windows 编译器支持](https://docs.nvidia.com/cuda/archive/12.4.1/cuda-installation-guide-microsoft-windows/)

~~~powershell
git clone https://github.com/ggml-org/llama.cpp.git
Set-Location llama.cpp
git checkout 873e5d8e39feb34a376e0efd01bf3f665dfffeb5
cmake -S . -B build-mx150 -G Ninja -DCMAKE_BUILD_TYPE=Release -DGGML_CUDA=ON -DGGML_NATIVE=OFF -DCMAKE_CUDA_ARCHITECTURES=61-real -DLLAMA_CURL=OFF "-DCMAKE_CUDA_COMPILER=$env:CUDA_PATH_V12_4\bin\nvcc.exe"
cmake --build build-mx150 --target llama-server
cuobjdump --list-elf build-mx150\bin\ggml-cuda.dll
build-mx150\bin\llama-server.exe --list-devices
~~~

将 `build-mx150\bin` 中服务器和依赖文件保留在同一目录，配合 CUDA 12.4 运行库。先使用 Q4_K_M、F16 视觉投影器在 CPU、20 层 CUDA 卸载、4096 上下文、256/128 batch/ubatch、1024 视觉 token、单 GPU 请求、Flash Attention 关闭。默认是待实机验证的起点。GPU 仍执行部分语言模型计算。实测允许后可启用视觉投影 CUDA。达到日志中估算的配置阈值或发生 OOM 时，允许一次降低卸载层数和计算批大小的重试。重试使用 CPU 视觉投影，保留图像和视觉 token 设置。没有 CUDA 层卸载时该引擎失败。日志缓冲区估算和整卡采样各自保留，WDDM 下整卡数据包含桌面和其他程序。

### 实际推理验收

从仓库根目录执行。验收读取临时目录中的合成票，核对人工已知的字段，走完扫描 PDF、图片、双模型确认、查重、Excel 导出及安全重命名。测量脚本以 100 ms 间隔保存整卡显存和利用率，同时记录测试及 llama.cpp 报告的缓冲区。采样峰值可能低于瞬时峰值。

~~~powershell
dotnet restore InvoiceDesk.slnx --locked-mode
.\scripts\Measure-LocalOcr.ps1 -Config "$ocrDir\ocr-Q4_K_M-medium.json" -OutputDirectory D:\ocr-test\q4
.\scripts\Measure-LocalOcr.ps1 -Config "$ocrDir\ocr-Q8_0-medium.json" -OutputDirectory D:\ocr-test\q8
~~~

额外图像样本测试覆盖 EXIF 旋转 JPEG、TIFF、WebP 和低清晰度 JPEG。清晰度不足时允许保留双模型证据并转复核。任何自动确认的值都必须与预期字段相同。

~~~powershell
$env:INVOICE_DESK_OCR_TEST_CONFIG = "$ocrDir\ocr-Q4_K_M-medium.json"
$env:INVOICE_DESK_OCR_TEST_EXTENDED = '1'
dotnet test --no-restore --filter Category=RealOcrExtended --logger 'console;verbosity=detailed'
~~~

在交互式 Windows 桌面中，同时设置 `INVOICE_GUI_TEST=1` 和 `INVOICE_DESK_OCR_GUI_TEST=1`，然后使用 `dotnet test --no-restore --filter FullyQualifiedName~WindowRemainsResponsive` 验证开始真实推理后仍可点击暂停、未结束的记录没有合格状态且本应用拥有的 CUDA 进程退出。

在 MX150 上先保存空闲基线，并关闭其他 GPU 密集程序。用相同原件副本、相同 F16 投影器和同一人工预期表对照 Q4_K_M 与 Q8_0，记录 GPU 驱动、编译和模型版本、PDF/图片尺寸、各字段读数、整卡峰值、任务管理器按 PID 的专用显存及两引擎工作集、耗时和批量吞吐量。WDDM 未提供进程级显存时明确记录缺失。用多张票连续运行以观察内存，分别测试低清晰度、红字金额、短税号、分栏版式、方向异常、实际占满显存、暂停、恢复及退出。成功判据同时包括 CUDA 实际推理、PP-OCRv6 CPU 日志、字段正确性以及可用显存。模型刚启动能枚举 GPU 只是前置检查。

### 2026-12-03 开发机实测

Windows 11 26H2 x64（26300.9974）、GeForce RTX 5070 Laptop GPU、驱动 616.92。使用 F16 视觉投影 CPU、20 层 CUDA、4096 上下文、256/128 batch/ubatch、1024 视觉 token 和 2 CPU 线程。下表为同一张 2560 × 1401 像素合成票的 PNG 和扫描 PDF 共两次识别，包含模型启动。整卡显存为 100 ms 采样，缓冲区为运行时日志估算。

| 权重与投影器 | CUDA 卸载 | 整卡采样峰值 | CUDA 日志缓冲区 | Xiaomi / PP 峰值工作集 | 两份文件耗时 |
| --- | ---: | ---: | ---: | ---: | ---: |
| prithivMLmods Q4_K_M + xzl01 F16 | 20/25 层 | 784 MiB | 517 MiB | 2,093 / 2,208 MiB | 27.3 秒 |
| richardyoung Q8_0 + 配套 F16 | 20/26 层 | 984 MiB | 720 MiB | 2,454 / 2,209 MiB | 30.9 秒 |
| richardyoung Q4_K_M + 配套 F16 | 20/26 层 | 768 MiB | 502 MiB | 2,193 / 2,209 MiB | 29.9 秒 |

默认 Q4_K_M 和 Q8_0 均正确读出测试的四个必需字段，并通过查重、Excel 导出和重命名哈希检查。同源对照中的 richardyoung Q4_K_M 把不含税合计误读为价税合计，两份样本均转复核。额外用默认 Q4_K_M 运行 EXIF 旋转 JPEG、TIFF 和 WebP，三份样本识别一致。低清晰度 JPEG 转复核。17 位实际税号在两个模型中保持原样，并由业务校验列为不匹配。上述数据为合成票功能验收。型号间的准确率、代表性批量吞吐量和长期内存行为尚需样本集评估。

small 完成了相同 PNG 与扫描 PDF 流程。WPF 实测能在真实 CUDA 工作进程启动后暂停，未完成文件保持未确认，工作进程退出。开启 GPU 投影并将应用缓冲区阈值设为 700 MiB，可触发一次受控降载。重试转为 CPU 投影、10/25 层 CUDA 卸载，日志缓冲区约 360 MiB，两份样本处理通过。

已从 Windows CUDA 12.4 发布 DLL 中列出 `sm_61` PTX。MX150 实机 CUDA 核函数执行、峰值显存、吞吐量、准确率及物理 OOM 恢复仍待验收。

## 缓存与后续仲裁

模型进程同一批次按需启动，默认复用。高级设置支持关闭复用和控制 CPU 线程数及文本识别批大小。批次逐文件保存，CPU 和 GPU 仅在同一张票的独立识别阶段并行。Xiaomi 使用随机回环端口、一次性认证密钥和连接四元组 PID 校验。Paddle 通过私有标准流接收图像。暂停、退出和超时清理应用启动的进程。

双 OCR 的缓存键包含原始内容哈希、原生解析版本、OCR 流程版本、模型和运行组件指纹、提示词、模板和推理参数。缺组件、引擎失败和取消可重试。更换目标购买方税号只重跑业务校验。PR 1 数据库通过兼容的 JSON 字段和追加枚举值读取。

PR 3 可从 `InvoiceRow` 取得原始路径、当前路径和快照哈希，从 `Recognition.Local` 的 `LocalOcrDetails` 读取两模型独立候选、差异、字段证据、页码与输入几何以及原生证据。 `ConfirmedFields` 表达已确认字段，`InvoiceRules` 继续负责可信结果的统一业务校验。
