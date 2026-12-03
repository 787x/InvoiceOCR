# 本地 OCR 整改与验收记录

这是 PR #4 初次整改的历史记录。当前实现及后续 BF16 结果见 [第二轮审查整改](ocr-review-2.md)。

## 原因与源码修改

| 问题及原因 | 源码和实际修改 |
| --- | --- |
| 2 GiB 测试设备的配置被当成所有设备的条件。启动时比较日志估算、估算加 128 MiB 与空闲量，推理成功后还比较缓冲区目标。 | `src/Invoice.Core/LocalInvoiceOcr.cs` 和 `OcrProcess.cs` 移除 2047 MiB 上限及所有显存估算拒绝路径。默认参考值 0。保存的参考值只进入诊断，不参与推理和缓存判定。 |
| 启动器采用调试时固定的资源参数，覆盖框架默认并清理全部 LLAMA/GGML 变量。 | `src/Invoice.Core/OcrProcess.cs` 移除强制 fit 关闭、Flash Attention 关闭、单槽、缓存与检查点关闭、禁止上下文移位、固定视觉下限、跳过预热、默认固定 CUDA0、请求禁用缓存、请求固定流式开关及固定思考参数。使用 `ArgumentList`。保留回环服务认证、连接 PID 校验、离线与 JSON Schema。继承性能环境项并报告主要显式冲突。 |
| 将日志超限等同于 OOM，对任何故障以两次为单位停止引擎。 | `src/Invoice.Core/OcrProcess.cs` 和 `LocalInvoiceOcr.cs` 只在请求失败且后端报告分配失败时考虑一次重试，优先分别处理已观察到的 GPU 投影或卸载层数。部署缺项阻止对应引擎，单文件错误及超时仍可继续。保留成功引擎候选，继续执行双模型及财务校验。 |
| 设置与执行各自限制图片、线程、批次、上下文、设备及卸载层数。 | `src/Invoice.Core/LocalInvoiceOcr.cs` 统一参数校验。去除任意的 GPU 0～15、卸载 1～99、CPU 32、上下文 16384、视觉 8192、检测长边 4096、预留 512 token 和 900 秒超时上限。保留数值域、相互关系、必要的证据概率及 .NET 计时器支持范围。固定的 Batch 等保留为初始值，可填写自动值。 |
| 空路径隐含内置模型，目录依赖命名且旧组件覆盖优先。 | `src/Invoice.App/OcrInstallation.cs` 和 `src/Invoice.Core/GgufModel.cs` 提供内置、整套、专家来源。整套目录读取 GGUF 架构分类候选，歧义提示自行配对。允许应用目录相对路径及 UNC 写法。实际加载由 llama.cpp 判定。PP-OCRv6 检测和识别目录可分开设置，模型名优先来自 ONNX 配置元数据。 |
| Python 运行时仅接受完全匹配的包版本和预期目录。 | `src/Invoice.App/Ocr/paddle_worker.py` 和 `src/Invoice.Core/LocalInvoiceOcr.cs` 改为真实导入、CPU 提供程序检查和模型初始化。可通过 Python 自身的 `sysconfig` 发现其他环境布局。发行打包仍固定并校验版本，应用无自动下载。 |
| 旧像素/PNG 限制与响应文本框数量限制拒绝合法大图和检测输出。 | `src/Invoice.App/OcrImageReader.cs`、`src/Invoice.Core/Pdfium.cs` 和 `src/Invoice.Core/OcrProcess.cs` 去除原图 20,000 单边、4800 万像素、48 MiB PNG、PDF 4096 长边、1024 文本框及单框 2048 字符的限制。按目标尺寸缩放，能直接使用缩放后的 PNG 时省掉解码与第二次编码。单框格式或坐标非法时跳过。增加按页和按帧独立读取，保留源几何。生成明确截断可以按配置提升预算重试。 |
| 高级设置堆叠、测试仅可选一份样本、报告配置和资源语义不清。 | `src/Invoice.App/OcrSettingsDialog.cs`、`WorkspaceView.cs`、`MainWindow.xaml.cs` 和 `scripts/Measure-LocalOcr.ps1` 提供分组、恢复、导入导出、设备枚举、环境测试、单/双引擎测试、批量输入和配置快照。显示预处理、冷启动、实际推理、进程 CPU 时间及工作集。采样脚本分别报告 NVIDIA 整卡、进程独立显存和 WDDM 共享量，日志缓冲区单列。参考值超出也不会成为 OCR 失败原因。 |
| 模型把兜底类别的文字说明当成票面证据。 | `src/Invoice.Core/Classification.cs` 检查没有独立项目引用的兜底预测。模型原样复述类别说明时转待分类，保留已有证据支持的分类。 |
| 规则变化后旧识别缓存会混用，分页面中的失败也可能被复用。 | `src/Invoice.Core/LocalInvoiceOcr.cs`、`OcrFields.cs`、`Domain.cs` 和 `Batch.cs` 更新 OCR 规则版本，把环境和运行设置纳入指纹，去掉仅作显示的显存参考值。分页面要全部符合既有缓存资格才可复用。保留组件内容 SHA-256、模型进程复用、原件内容核验和多票保护。 |

相关回归用例在 `tests/Invoice.Tests/OcrRuntimeTests.cs`、`OcrImageTests.cs`、`RealOcrTests.cs`、`WpfWorkflowTests.cs` 和 `ClassificationReliabilityTests.cs`。普通用户设置、默认配置与迁移细节见 [本地 OCR 说明](local-ocr.md)。

## 当前默认与保留边界

新配置启用 OCR，使用内置双模型，设备和卸载层数自动，CUDA 缓冲区参考值 0。主模型和 PP-OCRv6 自动分配 CPU 线程，CPU 投影，两个引擎按顺序识别，同批次复用进程。启动和推理各 180 秒，真实分配失败允许一次重试，生成截断重试默认为关闭。上下文 4096，Batch/UBatch 256/128，视觉 token 默认上限 1024、下限由模型决定，输入长边 2560，检测长边 2048。旧配置中显式线程、路径、采样和推理参数保留。无法区分来源的旧 1900 MiB 继续显示为参考，可恢复为 0。

生效参数接受后端可用的取值、语义及字长限制。文件快照仍受 128 MiB 单文件上限保护，PDF 栅格受 .NET 的像素数组容量约束。Paddle 流消息按 64 Mi 字符限制，llama HTTP 消息按 64 MiB 限制，作为异常 IPC/HTTP 消息的分配界限。外部自定义执行文件及网络路径需要系统与运行账户可访问。双模型一致、关键字段校验、单票条件和改名前哈希检查保留。

## 如何复现 BF16 验收

从仓库根目录执行。环境变量用于测试进程，不改变用户保存的 OCR 配置。

```powershell
$env:INVOICE_DESK_OCR_INSTALL_DIR = (Resolve-Path 'artifacts/win-x64-ocr').Path
$env:INVOICE_DESK_OCR_WORKER = (Resolve-Path 'src/Invoice.App/Ocr/paddle_worker.py').Path
$env:INVOICE_DESK_OCR_TEST_CONFIG = Join-Path $env:TEMP 'invoice-ocr-bf16.json'
@{
    Model = 'D:\Projects\xiaomi-ocr-0\Xiaomi-OCR-0.BF16.gguf'
    Projector = 'D:\Projects\xiaomi-ocr-0\Xiaomi-OCR-0.mmproj-bf16.gguf'
} | ConvertTo-Json | Set-Content -LiteralPath $env:INVOICE_DESK_OCR_TEST_CONFIG
$env:INVOICE_DESK_OCR_TEST_EXTENDED = '1'
dotnet test InvoiceDesk.slnx -c Release --filter 'Category=RealOcr|Category=RealOcrExtended|Category=RealClassification|Category=RealOcrResource'
dotnet test InvoiceDesk.slnx -c Release --filter 'Category=SimulatedOcrWorker'
```

本机为 NVIDIA GeForce RTX 5070 Laptop GPU，驱动 616.92，nvidia-smi 报告 8151 MiB。资源专项验证中 BF16 主模型和 BF16 投影器在 GPU 卸载 25/25 层，日志缓冲区约 1938 MiB，参考值 3072 MiB，生成正常结束。冷启动约 2.0 秒、推理约 1.9 秒。纯 CPU 0/25 层也生成正常结束，冷启动约 1.8 秒、推理约 12.5 秒。这项验证检查候选返回与实际执行设备，字段准确性由独立验收判定。

## 测试结果

| 类型 | 结果 |
| --- | --- |
| 锁定还原和 Release 构建 | 成功，0 警告、0 错误。 |
| 常规回归及 WPF 桌面集成 | 160 通过，7 个选择性测试在该次运行中跳过。覆盖多页 PDF、高分辨率 PDF、EXIF、TIFF 拆帧、业务冲突、缓存、原件和设置分组。 |
| BF16 真实 WPF 暂停 | 1 通过。并行启动 llama-server 和 Python 后发起暂停，两个进程退出，未完成的文件没有合格状态。 |
| 模拟工作进程 | 1 通过。前两个文件的 PP 工作进程返回错误，第三个照常返回证据。主模型文件缺失期间无双模型确认。 |
| 合成日志 | 模拟缓冲区 2200 MiB、驱动可用 300 MiB 和参考值 1900 MiB 并存，解析仍保留成功候选。实际 25 层的日志计算出 12 层重试请求。 |
| BF16 真实资源验证 | 2 通过。覆盖 3072 MiB 参考值的实际 CUDA 请求及纯 CPU 请求。另以 8 token 触发真实截断，按配置提高到 384 token 后正常结束。 |
| BF16 真实准确性 | 3 项失败。PNG/扫描 PDF 的金额分歧、扩展图片金额分歧、分类 2/12 不符合预期。未修改基线的 3 项也失败，分类同样为 2/12。另一次整改中间态曾有 4/12 分类失败，修复类别说明冒充项目证据后回到 2/12。 |
| BF16 独立资源采样 | 无应用参考目标。NVIDIA 整卡 183 个样本，峰值 1814 MiB。WDDM 进程专用峰值 1813.5 MiB、共享峰值 84 MiB。框架日志缓冲区 1578.66 MiB。该次字段断言仍失败。WDDM 共享使用量没有用于证明 CUDA 回退。 |

本机验收日志输出到 `artifacts/ocr-overhaul-verification`。可选私有票样验收未启用。

## 已知缺口

- BF16 在合成 PNG、扫描 PDF 和扩展样本的金额验收中仍有错误。主模型可把 65.00 元不含税合计读成价税合计，Paddle 读出 68.90 元，业务层正确要求复核。原版本 `fb478b6` 使用同一 BF16 权重与投影器也复现该分歧。当前没有通过完整的准确性验收。分类断言另有剩余模型误判。
- 逐页结果独立保存于父文件的 OCR 明细。多页原文件的自动导出、逐票独立文件操作、人工逐页入账仍待实现。动画 APNG/WebP 仍转人工。当前支持 EXIF/PDF 方向归一化和配置追加旋转，未实现内容方向分类、单文件持久化旋转和图像分块识别。
- 界面支持查看、编辑和另存提示词及模板，并通过实际推理检查。独立的模板预渲染、模型层数滑块、多套经过多机验证的性能预设和跨应用重启的最近测试文件记录仍待实现。整套目录无法证明所有社区 GGUF 的模型来源匹配，多个候选仍须手动配对。可信 UNC、自定义非打包构建和未发布的 PP-OCRv6 型号需按实际运行验证。
- 诊断窗口报告测试区间平均 CPU 与系统物理内存快照，连续 GPU 曲线仍待实现。CPU 采样在多个处理器组的系统上以当前组为范围。 [Windows GetSystemTimes](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-getsystemtimes)当前监测脚本可采样部分 Windows/NVIDIA 指标。大型组件的内容 SHA-256 在同一 OCR 实例内复用，跨任务持久化指纹缓存仍待实现。
- 未实测 MX150、无 CUDA 驱动的纯 CPU 机器、物理 CUDA OOM 和 WDDM 驱动系统内存回退。日志模拟只验证估算值不作拦截、以及按真实报告层数计算降载目标。目标设备复验方法见 [本地 OCR 说明](local-ocr.md)。此次没有使用私有发票，无法得出生产准确率。
