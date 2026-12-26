# Windows 本地双 OCR

初次整改见 [本地 OCR 整改与验收记录](ocr-overhaul.md)。当前行为和复验见 [PR #4 第二轮审查整改](ocr-review-2.md)。

可靠原生 PDF 继续直接解析。扫描 PDF、TIFF 和普通图片可用双本地 OCR。多页 PDF 和多帧 TIFF 分页保留证据，整份多页文件继续按多票保护处理。两个引擎各自读取同一哈希对应的文件快照，然后比较发票号码、开票日期、价税合计和购买方税号。填写一个或多个目标税号时，真实税号未匹配清单中的任何一项会进入税号异常。留空时跳过此项核对。模型意见不一致、缺少字段、版式或单票条件不明时，可在原件旁查看证据并人工复核。

## 安装

日常使用请使用 **带本地 OCR 的 Windows x64 完整版**。复制完整目录并打开 **InvoiceDesk.exe** 即可整理发票。完整版自带两个 OCR 运行环境和一套默认模型。**设置 → 本地 OCR 设置** 可手动选择主识别模型、配套视觉模型或整套模型目录，也可选择一张样本检查识别结果。

维护者可在联网 Windows x64 构建机上生成完整版。需要 .NET 10 SDK 和 uv。构建脚本将可搬移的 Python、固定版本的 PaddleOCR 组件、CUDA 12.4 运行组件及默认模型放在应用目录中，并验证下载的 CUDA 组件和模型文件。将完整目录复制到目标机即可离线使用。使用 CUDA 卸载时需要兼容的 NVIDIA 显卡驱动。硬件设置中的 0 层使用 CPU，按本机发布组件的实际测试确认可用性。

~~~powershell
.\scripts\Publish-InvoiceDeskOcr.ps1 -OutputDirectory artifacts\win-x64-ocr -ComponentCache D:\InvoiceOCR-components
~~~

已有 `Xiaomi-OCR-0.Q4_K_M.gguf` 可以向发布脚本传入 `-ExistingXiaomiQ4 D:\Projects\xiaomi-ocr-0\Xiaomi-OCR-0.Q4_K_M.gguf`。脚本会验证权重并配上匹配的 F16 视觉模型。可以使用 `-Quantization Q8_0` 构建相应模型版本的完整版。用于开发和测量的 `Prepare-LocalOcrModels.ps1` 仍支持 `-MatchedGguf` 同源量化对照和 `-Variant small`。

## 设置和迁移

- **使用内置模型**解析发行目录下的模型。**使用自定义整套目录**从 GGUF 元数据识别主模型及 CLIP 投影器，按已安装 ONNX 目录提供复核规格。多个候选请用**专家模式**选择配对文件。专家模式只覆盖填入的组件，其他组件取默认目录。启动时由 llama.cpp 验证权重、投影器和模板。模型文件不存在或一套目录有歧义时，诊断指出具体问题。
- 相对路径以应用目录解析。完整目录可搬移。可信 UNC 组件路径可填写，能否运行取决于账户权限、系统和推理组件。程序运行时使用已有组件。发布脚本仍校验并固定发行基线，独立安装的 Python 通过实际导入、ONNX Runtime CPU 提供程序及模型初始化判断兼容性。
- 旧配置无模型来源字段时，显式组件路径推断为专家模式，仅有目录推断为整套目录，其余为内置。切换模式会切换实际优先级，保留专家字段供切回时使用。旧 `GpuMemoryMiB` 原样迁移为诊断参考，包括无法区分来源的 1900 MiB，随时可以清为 0。旧 CPU 线程数在主模型选择 -1 时继续沿用，新配置的 0 线程交给框架。
- 可在设置中单项、按组或全部恢复默认，导入导出 JSON，保存后再测试实际推理。测试报告关联当时的配置，参数修改后会提示旧报告失效。环境检测无需发票，测试支持主模型、复核模型、双模型、多文件和文件夹。窗口显示字段证据，导出诊断只包含配置、引擎状态和运行指标，不含模型原始票面输出。

开发或测试使用 `Prepare-LocalOcrModels.ps1` 时，先安装 .NET 10 SDK、uv，并使用有兼容驱动的 Windows x64 电脑。脚本同时安装 Python 3.12.14、创建并同步组件目录内的 `.venv`、验证 PP-OCRv6 可以导入 CPU 提供程序。输出 JSON 指向该环境和已校验的模型。发布要指定新目录或空目录，脚本会验证完整包组件和许可证；可以复制整个目录到已有兼容驱动的电脑。

### 固定版本

| 组件 | 固定版本 |
| --- | --- |
| llama.cpp | `b10568`，Windows 官方构建提交 `873e5d8e39feb34a376e0efd01bf3f665dfffeb5`，CUDA 12.4 x64 |
| 默认 Q4_K_M（[项目镜像](https://github.com/787x/InvoiceOCR/releases/tag/models-xiaomi-ocr-0-v1)） | prithivMLmods 修订 `7bbfa072e0f3d70ac722e26fbccef5b9f64b7121`，配合 xzl01 `v1.0.0` F16 投影器 |
| Q8_0 及同源 Q4_K_M 对照 | richardyoung 修订 `a0cb6d2813d1bf778f06d22bb7a78e35bc4287b8`，配合同一修订的 F16 投影器 |
| PP-OCRv6 medium 检测和识别 | PaddlePaddle 官方 ONNX，检测 `61323801669c338b7891481ec7bac61ce31b576a`，识别 `50c7eacafc52fa7bcf4194e8cd08e46f8558504b` |
| PP-OCRv6 small 检测和识别 | PaddlePaddle 官方 ONNX，检测 `28fe5895c24fd108c19eb3e8479f4ab385fbfc62`，识别 `b8f84f0b80c529de40b4fbb3544b84fa7233a513` |
| OCR 工作进程 | Python 3.12.14 x64、PaddleOCR 3.7.0、PaddleX 3.7.0、ONNX Runtime 1.26.0 CPU |

PP-OCRv6 工作进程直接复用官方检测、裁剪、识别、字典和解码，强制使用 `CPUExecutionProvider`。识别字典位于识别模型的 `inference.yml`。发布基线为 medium。切换 small 时，在准备脚本中使用 `-Variant small`，并在界面选择 small 和对应的两个模型目录。

Xiaomi 模型使用 Qwen3.5 多模态 GGUF、匹配的视觉投影器和 llama.cpp 图像预处理。KIE 提示词和 JSON 协议在 `src/Invoice.Core/Ocr/invoice-kie.txt`。模型按票面中文标签返回金额和其他字段，解析到原有业务字段后继续独立核验。自定义内容会与内置协议一起提交，可在设置中预览。默认使用 GGUF 的 Jinja 模板，发送单图和单条用户消息，并用 JSON Schema 约束响应。C# 验证生成是否正常结束，并独立检查 JSON、字段类型、字段证据及业务约束。PP-OCRv6 的文本框坐标为处理后图像的像素坐标，原点在左上。关联记录含输出尺寸、原件尺寸、EXIF 方向、追加旋转及 PDF 页框和旋转。Xiaomi 的 KIE 返回文本证据。全页复核读不到票头而关键字段已有证据时，PP-OCRv6 会对原页上方局部降低亮色印章干扰，再单独读取票头。仍需两边确认一致的票种与单票条件。主引擎在大写栏重复小写金额时，只在复核引擎读到的中文大写与两边小写金额精确一致的情况下完成金额核对。

[llama.cpp b10568](https://github.com/ggml-org/llama.cpp/releases/tag/b10568) · [Xiaomi-OCR-0](https://github.com/xiaomi-research/Xiaomi-OCR-0) · [prithivMLmods 权重](https://huggingface.co/prithivMLmods/Xiaomi-OCR-0-GGUF) · [xzl01 F16 投影器](https://github.com/xzl01/Xiaomi-OCR-0-GGUF/releases/tag/v1.0.0) · [richardyoung 量化](https://huggingface.co/richardyoung/Xiaomi-OCR-0-GGUF/tree/a0cb6d2813d1bf778f06d22bb7a78e35bc4287b8) · [PaddleOCR 文档](https://www.paddleocr.ai/latest/en/version3.x/algorithm/PP-OCRv6/PP-OCRv6.html)

## 消费分类

规则根据完整项目名称或星号标注的税收分类简称精确匹配。可靠原生 PDF 使用 PDFium 字形位置区分购销方、项目表头和合计区域。扫描 PDF 和图片复用已取得的 PP-OCRv6 文字框。只有可靠项目都归入同一类别时，规则才给出结果，例如「手机充电器」不会命中车辆充电服务。配置较宽的类别时，可在关键词或说明中列明能覆盖的商品与服务项目。

确认项目栏为空时直接保留待分类。项目区域无法定位、被图形覆盖或文字不完整时仍可使用图像分类。已经独立核对的引用与仅由模型读到的引用会分别标示。扫描件使用可靠的购销方区域和文字框补充采购方、销售方及备注，同一行或相邻文字框的标签和值可以合并。仅引用这些非项目文字会转为待分类。

规则关键词提供快速匹配，模型根据类别说明和实际用途判断语义。税收分类简称可与报销类别不同，例如会议茶歇可归入会议费。模型须考虑全部项目。已有多条独立明细时，响应需为每条明细附上可核对的摘录；程序核对引用和已配置的排除项，类别说明可使用自然语言。兜底可指定任意名称，用于消费性质明确且无具体候选类别适用的情况。

Xiaomi 分类使用本地单页图像和定位到的项目摘录。它复用 KIE 的 llama-server、设备设置、超时、取消和资源诊断，以独立请求提交候选名称、说明及明确排除项。命中已知完整项目名的关键词可作为参考示例。分类响应最多生成 256 token，沿用既有上下文和图像参数。完整请求超过预算或上下文容量时会提示缩减分类设置或人工确认。规则命中的原生 PDF 可直接完成分类。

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

把 `build-mx150\bin` 内的服务器及依赖与 CUDA 12.4 运行库一起保留。历史 MX150 调试起点为 Q4_K_M、F16 CPU 投影、20 层卸载、4096 上下文、256/128 批大小和 1024 视觉 token。这组参数也可手动试用。实际可用值以目标设备实测为准。

### 当前启动行为与真实约束

| 设置 | 当前行为与限制来源 |
| --- | --- |
| 设备和卸载 | 新配置自动枚举和卸载。层数 -1 交给框架，-2 对应 all，0 使用 `--device none` 与 CPU 投影。手动值是允许卸载的最大层数，实际层数依模型和后端报告。旧设备编号读取为 CUDA 编号。 |
| 显存 | 默认参考值为 0。用户的参考值进入诊断。独立显存、驱动报告可用量、框架日志缓冲区、实际进程独立显存和共享 GPU 内存是不同指标。分配由后端和驱动决定。应用不调整系统驱动设置。 |
| 模型、图像与采样默认 | 内置 Q4_K_M/F16、PP-OCRv6 medium，CPU 投影，输入长边 2560，检测长边 2048，视觉上限 1024、下限由模型决定，上下文 4096，Batch/UBatch 256/128，生成预算 384，温度 0、Top P 1、Top K 40。尺寸和批大小是初始设置。0 上下文、Batch、UBatch 和视觉 token 项可用各自框架默认。 |
| 参数关系 | 手动 UBatch 不得超过手动 Batch，手动视觉下限不得超过手动上限。实际模板、视觉输入和输出可用上下文由服务检查。概率域、正图像尺寸、90° 像素旋转步长和发票证据置信度要求保留。 |
| llama.cpp 默认 | 打包 b10568 支持已移除的 `--fit off`、`--flash-attn off`、`--parallel 1`、`--cache-ram 0`、`--ctx-checkpoints 0`、`--no-context-shift`、`--image-min-tokens 1024`、`--no-warmup`。该版本默认 fit 开启、Flash Attention 自动、并发槽自动、缓存 8192 MiB、检查点 32、上下文移位关闭、视觉下限由模型决定、预热开启。默认请求由聊天接口选择非流式和提示缓存行为，推理输出采用模板的思考格式。Flash Attention 和 KV 类型可手动指定。 |
| 进程隔离 | llama-server 保留随机回环端口、一次性密钥、连接 PID 校验、限制跨源、离线模式及关闭 Web UI。仅移除可能改变服务路由、来源和暴露面的环境项。继承其他 llama/ggml/CUDA 环境参数并计入缓存指纹。实际生效值依后端可提供的信息展示。 |
| OOM 和超时 | 已识别的 GPU 分配失败才触发降载，尝试一次。已有实际卸载数据时使用实测层数，早期失败可参考 GGUF 层数，无法获得层数时尝试纯 CPU。成功的临时降载在当前实例内保留。启动和推理分别默认 180 秒，0 停用应用层计时器。明确截断最多使用配置的更高预算重试一次，与资源重试独立。每页最多三次尝试，均可取消。 |
| 图像及输入保护 | EXIF/PDF 旋转和追加旋转使用共同坐标几何。PDF 按页、TIFF 按帧处理，单引擎测试也可逐页诊断。原件预览可另存单页图像供独立核对。可为一个文件追加旋转，也可开启仅在双模型一致时采用的内容方向复识。动画 APNG/WebP 延续多图保护。保留 128 MiB 文件快照上限、PDF 的 .NET 缓冲区容量及每条 OCR 响应的 64 MiB 级协议边界，用于控制分配和异常响应，原有像素和框数/长度上限已移除。个别非法文本框会跳过。 |

Genuine CUDA OOM、共享内存使用及后端日志缓冲区可同时存在。Windows 共享 GPU 内存与独立显存的性能和适用条件由驱动决定。检查 **NVIDIA 控制面板** 当前策略时，在不更改应用配置的情况下用同一样本记录处理结果和 WDDM 计数器。测试真实 OOM 应使用实际分配失败的日志，并分别用 `RetryOom=true` 和 `false` 重跑，保留原始请求、重试请求及最终证据。 [固定版本 llama.cpp 服务文档](https://github.com/ggml-org/llama.cpp/blob/873e5d8e39feb34a376e0efd01bf3f665dfffeb5/tools/server/README.md) · [Windows GPU 内存监控](https://devblogs.microsoft.com/directx/gpus-in-the-task-manager/)

### 实际推理验收

从仓库根目录执行。实模验收读取合成票，核对预先已知的字段，走过扫描 PDF、图片、查重、Excel 导出和安全重命名。测量脚本在运行测试时采样整卡，并按 llama.cpp 报告的 PCI 地址关联设备。多卡时可显式传 `-GpuPciBusId`。NVIDIA 进程计数器不可用时，记录 WDDM 进程专用和共享内存，范围为该 PID 的全部适配器。不可获取的指标标记为 Unavailable。可选 `-TargetMiB` 只比较实测峰值，量测结果与测试退出状态独立。WDDM 有共享用量并不能直接证明 CUDA 系统内存回退。 [NVIDIA 监控文档](https://docs.nvidia.com/deploy/nvidia-smi/index.html)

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

在 MX150 上先保存空闲基线，并关闭其他 GPU 密集程序。用相同原件副本、相同 F16 投影器和同一人工预期表对照 Q4_K_M 与 Q8_0，记录 GPU 驱动、编译和模型版本、PDF/图片尺寸、各字段读数、整卡峰值、任务管理器按 PID 的专用显存及两引擎工作集、耗时和批量吞吐量。WDDM 未提供进程级显存时明确记录缺失。用多张票连续运行以观察内存，分别测试低清晰度、红字金额、短税号、分栏版式、方向异常、实际占满显存、暂停、恢复及退出。报告分别记录 CUDA 实际推理、PP-OCRv6 CPU 日志、字段正确性和可用资源监测。模型刚启动能枚举 GPU 只是前置检查。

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

模型进程同一批次按需启动，默认复用。高级设置支持关闭复用和控制 CPU 线程数及文本识别批大小。批次逐文件保存，双引擎默认按顺序运行，可按需开启同页并行。单文件异常和超时不停止后续文件，缺组件按实际引擎分别报告。Xiaomi 使用随机回环端口、一次性认证密钥和连接四元组 PID 校验。Paddle 通过私有标准流接收图像。暂停、退出和超时清理应用启动的进程。

双 OCR 的缓存键包含原始内容哈希、原生解析版本、OCR 流程版本、权重与字典文件、运行组件内容指纹、提示词、模板和推理参数。运行环境按批次校验，包括 Python 源文件和实际的扩展库。缺组件、引擎或局部补读失败和取消不会命中有效缓存。降载后的结果保存实际配置，可用于当前任务确认后的业务处理，下一轮扫描会重新尝试既定配置。更换目标购买方税号只重跑业务校验，留空是正常用法。稳定争议保留原生可信字段及两个模型的候选值。与 OCR 直接冲突的原生证据仍可拦截同一标识的其他发票，争议字段保持未确认。旧版 OCR 记录如果携带会影响输出资格的证据，导出或改名前会提示恢复原任务，再重新计算查重和资格。对于内容未变化的历史图片，恢复任务时可重用两个模型已经取得的一致身份和金额，无需重新识别。这些值只用于拦截查重冲突，争议金额保持未确认。对同一内容的文件，重识别失败、组件不可用或关闭 OCR 时会保留已有查重冲突和多票证据，并显示本轮失败原因。原已可靠确认的发票身份、开票日期、金额、购买方税号和购买方名称会与最终字段分开保存，供查重使用。重跑即使正常完成，仍会保留本次无法重新确认的冲突字段和多票风险。查重使用保留的可靠证据，识别详情显示本轮模型结果。可靠的新字段确认只更新对应证据，核对整份原件后可人工解决疑似多票。可靠的双模型金额与同一标识的原生金额冲突时，同组发票转人工核对。任一模型报告多票都要求核实整个原件，明确多页或多票的文件须先拆分才能进入自动导出及安全改名。历史数据库无需迁移。

PR 3 可从 `InvoiceRow` 取得原始路径、当前路径和快照哈希，从 `Recognition.Local` 的 `LocalOcrDetails` 读取两模型独立候选、差异、字段证据、页码与输入几何以及原生证据。 `ConfirmedFields` 表达已确认字段，`InvoiceRules` 继续负责可信结果的统一业务校验。
