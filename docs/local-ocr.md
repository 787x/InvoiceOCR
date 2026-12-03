# Windows 本地双 OCR

可靠原生 PDF 继续直接解析。单页扫描 PDF、图片或原生文本存疑的单页 PDF 可用双本地 OCR。两个引擎各自读取同一哈希对应的文件快照，然后比较发票号码、开票日期、价税合计和购买方税号。填写一个或多个目标税号时，真实税号未匹配清单中的任何一项会进入税号异常。留空时跳过此项核对。模型意见不一致、缺少字段、版式或单票条件不明时，可在原件旁查看证据并人工复核。

## 安装

日常使用请使用 **带本地 OCR 的 Windows x64 完整版**。复制完整目录并打开 **InvoiceDesk.exe** 即可整理发票。完整版自带两个 OCR 运行环境和一套默认模型。**设置 → 本地 OCR 设置** 可手动选择主识别模型、配套视觉模型或整套模型目录，也可选择一张样本检查识别结果。

维护者可在联网 Windows x64 构建机上生成完整版。需要 .NET 10 SDK 和 uv。构建脚本将可搬移的 Python、固定版本的 PaddleOCR 组件、CUDA 12.4 运行组件及默认模型放在应用目录中，并验证下载的 CUDA 组件和模型文件。将完整目录复制到目标机即可离线使用。Xiaomi 主模型需要目标机已有兼容的 NVIDIA 显卡驱动。

~~~powershell
.\scripts\Publish-InvoiceDeskOcr.ps1 -OutputDirectory artifacts\win-x64-ocr -ComponentCache D:\InvoiceOCR-components
~~~

已有 `Xiaomi-OCR-0.Q4_K_M.gguf` 可以向发布脚本传入 `-ExistingXiaomiQ4 D:\Projects\xiaomi-ocr-0\Xiaomi-OCR-0.Q4_K_M.gguf`。脚本会验证权重并配上匹配的 F16 视觉模型。可以使用 `-Quantization Q8_0` 构建相应模型版本的完整版。用于开发和测量的 `Prepare-LocalOcrModels.ps1` 仍支持 `-MatchedGguf` 同源量化对照和 `-Variant small`。

手动更换整套模型时，目录内的主模型和视觉模型分别使用 `Xiaomi-OCR-0.gguf` 和 `mmproj-f16.gguf`，并按 `PP-OCRv6_medium_det_onnx`、`PP-OCRv6_medium_rec_onnx` 放置两个复核模型。也可直接浏览任意文件名的 GGUF，在高级设置中选择任意位置的检测和识别模型。已保存的手动模型路径优先于目录中的默认模型。

普通 `dotnet publish` 仍可生成轻量版。完整版和轻量版均可在 **设置 → 本地 OCR 设置 → 高级设置** 指定自定义的 `llama-server.exe` 和 `python.exe`。自定义路径优先，文件缺失时会提示更正。点击 **恢复自带运行组件** 或清空路径即可恢复默认。高级设置显示当前组件和模型路径，样本测试报告实际设备、CUDA 层数、上下文和批大小。

开发或测试使用 `Prepare-LocalOcrModels.ps1` 时，先安装 .NET 10 SDK、uv，并使用有兼容驱动的 Windows x64 电脑。脚本同时安装 Python 3.12.14、创建并同步组件目录内的 `.venv`、验证 PP-OCRv6 可以导入 CPU 提供程序。输出 JSON 指向该环境和已校验的模型。发布要指定新目录或空目录，脚本会验证完整包组件和许可证；可以复制整个目录到已有兼容驱动的电脑。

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

Xiaomi 模型使用 Qwen3.5 多模态 GGUF、匹配的视觉投影器和 llama.cpp 图像预处理。KIE 提示词在 `src/Invoice.Core/Ocr/invoice-kie.txt`，可在设置中替换。默认使用 GGUF 的 Jinja 模板，发送单图和单条用户消息，关掉思考、提示缓存和上下文检查点，并用该版本支持的 JSON Schema 约束响应。C# 验证生成是否正常结束，并独立检查 JSON、字段类型、字段证据及业务约束。PP-OCRv6 的文本框坐标为处理后图像的像素坐标，原点在左上。关联记录含输出尺寸、原件尺寸、EXIF 方向、追加旋转及 PDF 页框和旋转。Xiaomi 的 KIE 返回文本证据。全页复核读不到票头而关键字段已有证据时，PP-OCRv6 会对原页上方局部降低亮色印章干扰，再单独读取票头。仍需两边确认一致的票种与单票条件。主引擎在大写栏重复小写金额时，只在复核引擎读到的中文大写与两边小写金额精确一致的情况下完成金额核对。

[llama.cpp b10568](https://github.com/ggml-org/llama.cpp/releases/tag/b10568) · [Xiaomi-OCR-0](https://github.com/xiaomi-research/Xiaomi-OCR-0) · [prithivMLmods 权重](https://huggingface.co/prithivMLmods/Xiaomi-OCR-0-GGUF/tree/7bbfa072e0f3d70ac722e26fbccef5b9f64b7121) · [xzl01 F16 投影器](https://github.com/xzl01/Xiaomi-OCR-0-GGUF/releases/tag/v1.0.0) · [richardyoung 量化](https://huggingface.co/richardyoung/Xiaomi-OCR-0-GGUF/tree/a0cb6d2813d1bf778f06d22bb7a78e35bc4287b8) · [PaddleOCR 文档](https://www.paddleocr.ai/latest/en/version3.x/algorithm/PP-OCRv6/PP-OCRv6.html)

## 消费分类

规则根据完整项目名称或星号标注的税收分类简称精确匹配。可靠原生 PDF 使用 PDFium 字形位置区分购销方、项目表头和合计区域。扫描 PDF 和图片复用已取得的 PP-OCRv6 文字框。只有可靠项目都归入同一类别时，规则才给出结果，例如「手机充电器」不会命中车辆充电服务。配置较宽的类别时，可在关键词或说明中列明能覆盖的商品与服务项目。

确认项目栏为空时直接保留待分类。项目区域无法定位、被图形覆盖或文字不完整时仍可使用图像分类。已经独立核对的引用与仅由模型读到的引用会分别标示。扫描件使用可靠的购销方区域和文字框补充采购方、销售方及备注，同一行或相邻文字框的标签和值可以合并。仅引用这些非项目文字会转为待分类。

规则关键词提供快速匹配，模型根据类别说明和实际用途判断语义。税收分类简称可与报销类别不同，例如会议茶歇可归入会议费。模型须考虑全部项目。已有多条独立明细时，响应需为每条明细附上可核对的摘录；程序核对引用和已配置的排除项，类别说明可使用自然语言。兜底可指定任意名称，用于消费性质明确且无具体候选类别适用的情况。

Xiaomi 分类使用本地单页图像和定位到的项目摘录。它复用 KIE 的 llama-server、设备设置、超时、取消和显存保护，以独立请求提交候选名称、说明及明确排除项。命中已知完整项目名的关键词可作为参考示例。分类响应最多生成 256 token，沿用既有上下文和图像参数。完整请求超过预算或上下文容量时会提示缩减分类设置或人工确认。规则命中的原生 PDF 可直接完成分类。

分类请求以动态 JSON Schema 约束当前类别和 null。固定的 b10568 版本将 enum（含 null）及 anyOf 转成语法约束，C# 另外检查结束状态、字段、类型、类别和引用。SQLite 单独保存规则结果和模型原始预测。模型缓存命中后会按当前字段和项目证据重新验证，人工复核时也执行同样的检查。自动分类开关与候选配置独立。旧版自动结果会显示为待分类，人工分类和核心 OCR 缓存继续使用。 [固定版本的 Schema 转换实现](https://github.com/ggml-org/llama.cpp/blob/873e5d8e39feb34a376e0efd01bf3f665dfffeb5/common/json-schema-to-grammar.cpp)

在已配置现有实模验收环境的 Windows 机器上可执行 `dotnet test InvoiceDesk.slnx --filter 'Category=RealClassification' --logger 'console;verbosity=detailed'`。该测试用合成发票覆盖原生 PDF、扫描 PDF、PNG、自定义类别和证据不足，并打印分类结果、耗时和 llama.cpp 记录的 CUDA 缓冲区。整卡峰值需要独立采样，日志缓冲区只反映部分显存使用。

2026-12-03 在 RTX 5070 Laptop（驱动 616.92）上以默认 Q4_K_M、F16 投影器、CUDA 卸载 20 层、CPU 投影和 4096 上下文完成实模分类测试。

| 合成样本 | 结果 | 分类请求耗时 |
| --- | --- | ---: |
| 餐饮原生 PDF | 餐饮 | 12.18 秒 |
| 住宿扫描 PDF | 住宿 | 10.61 秒 |
| 交通 PNG | 交通 | 10.76 秒 |
| 会议茶歇原生 PDF | 命中含引号、通配符和换行的自定义名称 | 11.92 秒 |
| 项目空白的原生 PDF | 待分类，拒绝仅凭销售方得出的分类 | 10.80 秒 |

整组复用同一 llama-server 进程，整卡采样峰值为 778 MiB，llama.cpp 记录的缓冲区约 517 MiB。首个请求包含启动开销，表中时间为分类请求自身。此次使用合成票进行功能验证，未在 MX150 上复测分类峰值。原有双 OCR 实模测试在本机出现价税合计分歧，使用同一配置在未改动的 main 上复现，均进入复核。

分类可靠性修复后，在同一设备用八张合成票复测。餐饮、住宿、交通和自定义类别保持预期结果。手机充电器因命中通讯费的排除项目而保留待分类，餐饮与住宿混合项目及无法定位项目栏的票据也保留待分类，确认空白的项目栏跳过了模型请求。实际发出的分类请求耗时约 10.2 至 12.8 秒，整卡采样峰值 760 MiB。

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

将 `build-mx150\bin` 中服务器和依赖文件保留在同一目录，配合 CUDA 12.4 运行库。先使用 Q4_K_M、F16 视觉投影器在 CPU、20 层 CUDA 卸载、4096 上下文、256/128 batch/ubatch、1024 视觉 token、单 GPU 请求、Flash Attention 关闭。默认是待实机验证的起点。GPU 仍执行部分语言模型计算。高级设置提供 **显卡投影 + 12 层** 与 **显卡投影 + 全部层（试跑）** 两个起点，均使用 128/64 batch/ubatch。在目标电脑上先用相同样本比较正确性、整卡峰值、进程专用显存和总耗时，再决定保存哪一组参数。达到启动或推理日志中的缓冲区阈值，或发生 OOM 时，允许一次降低卸载层数和计算批大小的重试。重试使用 CPU 视觉投影，保留图像和视觉 token 设置。没有 CUDA 层卸载时该引擎失败。日志缓冲区估算和整卡采样各自保留，WDDM 下整卡数据包含桌面和其他程序。

### 实际推理验收

从仓库根目录执行。验收读取临时目录中的合成票，核对人工已知的字段，走完扫描 PDF、图片、双模型确认、查重、Excel 导出及安全重命名。测量脚本按配置中的 CUDA PCI 顺序选卡，也可用 `-GpuPciBusId` 明确目标。脚本通过测试报告中 llama.cpp 的实际 PCI 地址核实选卡。整卡和 NVIDIA 进程计数器按 100 ms 采样。Windows WDDM 的 NVIDIA 进程值不可用时，另用 Windows 性能计数器读取该 llama-server PID 的专用显存，采样较慢，读不到时标为 Unavailable。输出 `summary.json` 分别记录实际测试、采样、整卡目标和进程目标的结果。WDDM 的进程专用显存按 PID 汇总其所有适配器，范围标为 `AllAdaptersForOcrProcess`。只有关联到目标显卡的 NVIDIA 进程采样参与该卡的进程目标判定。脚本退出成功要求实际双模型测试通过、目标卡有效采样、整卡峰值严格低于 `-TargetMiB`（未传时使用配置值或 1900 MiB）。报告保留整卡空闲基线和 llama.cpp 日志缓冲区估算。采样峰值可能低于瞬时峰值。 [NVIDIA 监控文档](https://docs.nvidia.com/deploy/nvidia-smi/index.html) · [Windows GPU 内存监控](https://devblogs.microsoft.com/directx/gpus-in-the-task-manager/)

~~~powershell
dotnet restore InvoiceDesk.slnx --locked-mode
.\scripts\Measure-LocalOcr.ps1 -Config "$ocrDir\ocr-Q4_K_M-medium.json" -OutputDirectory D:\ocr-test\q4
.\scripts\Measure-LocalOcr.ps1 -Config "$ocrDir\ocr-Q8_0-medium.json" -OutputDirectory D:\ocr-test\q8
~~~

验证搬移后的完整版可将 `INVOICE_DESK_OCR_INSTALL_DIR` 指向复制后的应用目录，把 `-Config` 指向仅含 `{}` 的 JSON 文件，再运行同一测量脚本。

扩展测试要求清晰的 EXIF 旋转 JPEG、TIFF、WebP 和短税号样本实际得到正确的一致结果。低清晰度 JPEG 可转复核，任何已确认字段都须匹配人工预期。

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

### PR 2 审查后复测

仍使用 RTX 5070 Laptop、驱动 616.92。同一合成票的 PNG 和扫描 PDF 在以下三种 Q4_K_M 配置均通过实际识别和工作簿、查重、改名验证。测试时长包括启动和验证。

| CUDA 层与视觉投影 | 空闲基线 | 整卡峰值 | Windows 进程专用显存峰值 | 日志缓冲区 | 测试时长 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 20/25 层，投影 CPU | 0 MiB | 911 MiB | 760 MiB | 517 MiB | 32.6 秒 |
| 12/25 层，投影 CUDA | 115 MiB | 1870 MiB | 1756 MiB | 1383 MiB | 20.6 秒 |
| 25/25 层，投影 CUDA | 116 MiB | 2043 MiB | 1928 MiB | 1568 MiB | 16.9 秒 |

三个配置的 Xiaomi / PP 峰值工作集分别约为 2093 / 2213 MiB、1110 / 2211 MiB、1068 / 2213 MiB。12 层和全层配置都把视觉计算移到 GPU，全层超过了 1900 MiB 的实测目标。背景显存占用较高的一轮中，CPU 投影的 Q4_K_M 和 Q8_0 分别通过识别，整卡峰值为 3608 MiB 和 3808 MiB，空闲基线均为 2849 MiB。这些测量仅代表两个合成文件。把应用缓冲区阈值设为 700 MiB 另测了一次降载，应用主动重试为 10/25 层加 CPU 投影，保留原始图像与视觉 token。两份发票通过，日志缓冲区约 360 MiB，整卡采样峰值 962 MiB，说明这次配置的整卡目标超限。该试验触发的是配置阈值。

已从 Windows CUDA 12.4 发布 DLL 中列出 `sm_61` PTX。MX150 实机 CUDA 核函数执行、峰值显存、吞吐量、准确率及物理 OOM 恢复仍待验收。

## 缓存与后续仲裁

模型进程同一批次按需启动，默认复用。高级设置支持关闭复用和控制 CPU 线程数及文本识别批大小。批次逐文件保存，CPU 和 GPU 仅在同一张票的独立识别阶段并行。Xiaomi 使用随机回环端口、一次性认证密钥和连接四元组 PID 校验。Paddle 通过私有标准流接收图像。暂停、退出和超时清理应用启动的进程。

双 OCR 的缓存键包含原始内容哈希、原生解析版本、OCR 流程版本、权重与字典文件、运行组件内容指纹、提示词、模板和推理参数。运行环境按批次校验，包括 Python 源文件和实际的扩展库。缺组件、引擎或局部补读失败和取消不会命中有效缓存。降载后的结果保存实际配置，可用于当前任务确认后的业务处理，下一轮扫描会重新尝试既定配置。更换目标购买方税号只重跑业务校验，留空是正常用法。稳定争议保留原生可信字段及两个模型的候选值。与 OCR 直接冲突的原生证据仍可拦截同一标识的其他发票，争议字段保持未确认。旧版 OCR 记录如果携带会影响输出资格的证据，导出或改名前会提示恢复原任务，再重新计算查重和资格。对于内容未变化的历史图片，恢复任务时可重用两个模型已经取得的一致身份和金额，无需重新识别。这些值只用于拦截查重冲突，争议金额保持未确认。对同一内容的文件，重识别失败、组件不可用或关闭 OCR 时会保留已有查重冲突和多票证据，并显示本轮失败原因。原已可靠确认的发票身份、开票日期、金额、购买方税号和购买方名称会与最终字段分开保存，供查重使用。重跑即使正常完成，仍会保留本次无法重新确认的冲突字段和多票风险。查重使用保留的可靠证据，识别详情显示本轮模型结果。可靠的新字段确认只更新对应证据，核对整份原件后可人工解决疑似多票。可靠的双模型金额与同一标识的原生金额冲突时，同组发票转人工核对。任一模型报告多票都要求核实整个原件，明确多页或多票的文件须先拆分。历史数据库无需迁移。

PR 3 可从 `InvoiceRow` 取得原始路径、当前路径和快照哈希，从 `Recognition.Local` 的 `LocalOcrDetails` 读取两模型独立候选、差异、字段证据、页码与输入几何以及原生证据。 `ConfirmedFields` 表达已确认字段，`InvoiceRules` 继续负责可信结果的统一业务校验。
