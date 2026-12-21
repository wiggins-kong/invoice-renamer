# 发票识别重命名

Windows 原生桌面工具。用 C#、.NET 10、WinUI 3 和 PdfPig 读取文字型 PDF，核对后在原目录批量改名。应用不启动浏览器、Node 或后台服务。面向 Windows 10 22H2 和 Windows 11 x64，建议使用最新系统更新。

## 快速使用

解压 `InvoiceRenamer-win-x64.zip` 到普通文件夹，保留全部文件，双击 `InvoiceRenamer.exe`。发布目录自带 .NET 与 Windows App SDK，首次解压后可直接启动。若系统缺少 VC++ 运行库，请安装微软的 [Visual C++ x64 运行库](https://aka.ms/vs/17/release/vc_redist.x64.exe)。

1. 若发票不能出本机，先选「仅本地正则」。把 PDF 或整个文件夹拖进窗口，也可以用文件选择器。文件夹最多下钻 12 层，跳过无权访问的目录和重解析点。重复路径不会重复添加。
2. 在命名模板中添加字段、分隔符或应用预设，拖动或选中后上下移动。模板自动保存，缺失字段会跳过。折叠模板可腾出列表空间。
3. 在结果行点新文件名直接改，行尾 `⋯` 里可以查看 / 编辑字段、LLM 重识别或移除此行。新文件名不用填 `.pdf`。请先核对缺失字段和合计，尤其是非标准版式。没有可提取文字的扫描件需要先做 OCR。
4. 「全部重命名」会直接修改原文件名。号码、日期、价税合计全部缺失的行自动跳过。已有文件不会被覆盖，重名时追加 `_1`、`_2`，也可在设置中改为跳过。点击「撤销上次重命名」可逆序还原，冲突项保留供处理后重试。请勿在撤销前替换已改名文件，日志按路径定位。

支持发票号码、日期、销售方、购买方、金额、税额、价税合计、金额大写、票种、双方税号。双栏专票按字形坐标分列，重复水印按行还原。窗口分两栏：左栏是识别模式、命名模板和三个小计，右栏是「原文件名 → 新文件名」对照表和主操作。设置里可选亮色、暗色或跟随系统，取消会恢复原主题。

## LLM 与数据

默认混合模式在号码、日期、价税合计、销售方或购买方缺失时请求补全。LLM 模式每份都请求，非空返回值覆盖本地结果。「仅本地正则」不自动请求。主动点击某行「LLM 重识别」也会发送该份发票的文字，最多 8000 字符。状态区显示进度、请求次数及服务返回的 token 用量，未提供用量时记为 0。

设置支持 DeepSeek、OpenCode Go、自定义 OpenAI 兼容服务。填写 HTTPS Base URL（本机可用 HTTP）、模型和 API Key，可从 `/models` 刷新列表或手动输入。密钥按提供商隔离，输入留空保留，清除后需保存。改变已存密钥的服务地址需重新输入或清除密钥。

数据目录为 `%APPDATA%\invoice-renamer\data\`。

- 新版读取 `config.winui.json`。首次使用时从旧 `config.json` 读取模式、模板、主题和 LLM 选项，保存时写入新文件。旧文件保持原样，若曾使用极早版本，旧文件自身可能仍含明文，请妥善保管。
- 新 Key 和导入的旧明文仅以 Windows 当前用户 DPAPI 密文保存到新版配置。旧 Electron `enc:` 封装原样保留，不用作 API Key，**需在设置中重新输入**。换机器、换账户或密文损坏时也要重填。
- 继续使用 `undo_log.json`，支持旧版的同目录 PDF 撤销记录。请避免同时运行新旧版操作同一批文件。

## 开发与发布

Windows x64，安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10) 和 Windows SDK。使用 Visual Studio 时可选择 WinUI 应用开发工作负载。首次构建需要访问 NuGet。在仓库根目录运行 PowerShell 命令。

```powershell
dotnet run --project tests -c Release
dotnet run --project Desktop -c Release
```

`Core/` 实现解析、配置、LLM 和文件操作。`Desktop/` 是 WinUI 3 应用。`tests/` 对 `samples/` 与 `tests/fixtures/` 下 5 份合成票逐字段回归，使用临时目录验证改名、撤销和 DPAPI，使用模拟服务验证 LLM。应用与测试不需要 Python，只有重新生成样例时才需要 Python 和 ReportLab。

```powershell
dotnet publish Desktop -c Release -o artifacts/win-x64
& .\artifacts\win-x64\InvoiceRenamer.exe
Compress-Archive -Path artifacts/win-x64/* -DestinationPath artifacts/InvoiceRenamer-win-x64.zip
```

发版工作流 `.github/workflows/release.yml` 在推送 `v*` 标签时执行回归、发布并上传 ZIP。WinUI 的 NuGet 依赖图包含 WebView2 SDK，项目显式排除其资产，发布检查拒绝包含 WebView2 的文件。
