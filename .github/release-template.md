## 发票整理台 {version} · Windows x64

**主要整理能选中并复制文字的 PDF，选轻量版。经常处理扫描件、手机照片，想直接在本机离线识别，选完整版。** 如果已有 Xiaomi 模型，或准备自行配置模型，选标准版。

| 版本 | 离线安装版 | 便携版 | 适用场景 | 随包提供的识别能力 |
| --- | --- | --- | --- | --- |
| 轻量版 · Lite | [EXE · {lite_setup_size}]({lite_setup_url}) | [ZIP · {lite_size}]({lite_url}){lite_parts} | 主要收电子发票 PDF，偶尔用云端识别图片 | 直接解析原生 PDF。识别扫描件和照片需自行配置云端服务，包内不含本地 OCR 引擎和模型。 |
| 标准版 · Standard | [EXE · {standard_setup_size}]({standard_setup_url}) | [ZIP · {standard_size}]({standard_url}){standard_parts} | 已有 Xiaomi 模型，想复用本地文件，或先测试 PP-OCRv6 | 内置 PP-OCRv6 和两套引擎的运行环境。未附 Xiaomi 主模型和视觉投影器，补齐后才能使用本地双引擎自动确认和 Xiaomi 本地分类。 |
| 完整版 · Full | [EXE · {full_setup_size}]({full_setup_url}) | [ZIP · {full_size}]({full_url}){full_parts} | 经常批量处理扫描 PDF、拍照发票或图片，希望离线完成识别 | 已配齐 PP-OCRv6、Xiaomi-OCR-0 Q4_K_M 和 F16 视觉投影器。安装或解压即可使用本地双引擎，识别结果有分歧时可人工复核。 |

三个版本都支持原生 PDF 解析、购买方税号核对、查重、人工复核、分类、Excel 导出和按金额改名。云端识别均需自行配置。**如果发票不能上传到外部服务，请使用完整版并保持云端服务未配置。**

{split_help}## 下载后如何使用

1. 确认电脑运行支持 .NET 10 的 Windows x64 桌面系统。三个版本均自带 .NET 运行环境，无需另行安装。
2. 每行任选一种格式。运行 **…-Setup.exe** 按向导安装，或将 **ZIP** 完整解压到独立文件夹后双击 **InvoiceDesk.exe**。请保留同目录的文件和子文件夹。页面下方的 **Source code** 是源码，无需下载。
3. 点击 **选择文件夹 → 开始整理**。如需检查本地模型，打开 **设置 → 本地 OCR 设置**，选择一张样本测试。

### 标准版如何补齐模型

已有匹配的主模型和视觉投影器时，可在 **设置 → 本地 OCR 设置** 中指定文件。也可以从[项目模型下载页]({repo}/releases/tag/models-xiaomi-ocr-0-v1)下载以下两个文件，放到程序目录的 `Ocr\models` 下，然后重启程序。

- 将 `Xiaomi-OCR-0.Q4_K_M.gguf` 重命名为 `Xiaomi-OCR-0.gguf`。
- 保留 `mmproj-f16.gguf` 的文件名。

[下载 SHA-256 校验清单]({repo}/releases/download/{tag}/SHA256SUMS.txt) · [使用说明]({repo}/blob/{tag}/README.md) · [本地 OCR 配置]({repo}/blob/{tag}/docs/local-ocr.md)
