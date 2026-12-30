# QuickTranslate

QuickTranslate 是一个面向 Windows 10/11 的划词翻译与文字处理工具。选中网页、Word 或其他应用中的文字，按下快捷键，即可在屏幕右上角打开一个始终置顶的助手窗口，完成翻译、解释、总结或自定义任务。

应用通过本机的 Magpie 代理调用已配置的 AI 模型，不内置 API Key，也不会把凭据写入源码。

[![build](https://github.com/goodwei567/quicktranslate/actions/workflows/build.yml/badge.svg)](https://github.com/goodwei567/quicktranslate/actions/workflows/build.yml)

## 功能

- 按 `Ctrl+Shift+T` 读取选区，按 `Ctrl+Shift+Z` 自由提问，按 `Ctrl+Shift+S` 框选截图。三个快捷键均可自定义。
- 通过 `Ctrl+C` 获取选区，并尽量恢复剪贴板中的原内容。
- 结果窗口立即显示、始终置顶，默认位于当前屏幕右上角。
- 支持继续追问选区和翻译结果，而不只显示一次性译文。
- 自由提问窗口支持多轮对话、流式输出、取消、Markdown 和 Enter 发送，打开后光标已在输入框中。
- 可切换翻译、解释、总结预设，也可以完全自定义提示词。
- 支持流式输出、取消请求、Markdown 结果、本地缓存和历史收藏。
- 支持本地 LaTeX 公式渲染：行内使用 `\(...\)`，独立公式使用 `$$...$$`；也兼容常见的其他数学分隔符。无需浏览器进程，公式缓存有大小上限。
- 主界面与划词助手共享目标语言和任务提示词。
- 支持修改快捷键和提示词，保存后立即生效。
- 支持关闭到系统托盘、托盘重新打开/设置/退出，以及可选的开机后台启动。
- 可选管理员模式，用于读取管理员权限窗口中的选区。
- 单实例运行：再次启动程序会唤回已运行的窗口。

## 系统要求

### 使用发布包

- Windows 10 1809（build 17763）或更高版本，推荐 Windows 10 22H2 / Windows 11。
- x64 处理器。
- 可运行的本机 Magpie 服务，默认 API 地址为 `http://127.0.0.1:3425/v1`，且实现 OpenAI 兼容的 `GET /models` 与 `POST /chat/completions` 接口。

[GitHub Releases](https://github.com/goodwei567/quicktranslate/releases/latest) 提供两种免安装包。

- **精简版**的文件名以 `-win-x64-lite.zip` 结尾，适合已安装 .NET 8 和 Windows App Runtime 2.6 或兼容版本的电脑。
- **完整版**的文件名以 `-win-x64.zip` 结尾，自带运行库。如果不确定电脑上有哪些运行库，建议使用完整版。

### 可选的自动更新启动器

如果电脑已具备精简版所需的运行库，可以从上面的 Releases 页面下载 `QuickTranslate.Launcher.exe`。启动器使用普通用户权限，首次运行需要联网。

1. 从托盘退出旧版，将启动器放到 `%LOCALAPPDATA%\Programs\QuickTranslate\QuickTranslate.Launcher.exe`。如果目录不存在，请先创建。
2. 运行启动器，将桌面和开始菜单的快捷方式指向它。已有的普通权限开机启动设置会沿用，并同步更新登录和解锁入口。
3. 每次程序完全退出后，通过启动器再打开时，会检查本仓库的 GitHub 最新正式版。新版精简包下载后会核对大小、GitHub 提供的 SHA-256 和程序版本，通过后才会启用。断网、超时或校验失败时，继续使用已安装的正式版。正在运行的托盘实例会保留对话，退出后再启动才更新。

正式版分别保存在启动器旁的 `versions` 子目录。启动器不会自动更新自身。直接运行其他目录中的 `QuickTranslate.exe` 会跳过更新检查。要停用自动更新，请在退出后移走启动器，改用所需版本的程序并调整快捷方式。启动错误可查看启动器旁的 `last-launch-error.log`。

### 从源码构建

- .NET 8 SDK。
- Windows 10/11 SDK 或项目引用的 Windows SDK BuildTools NuGet 包。
- Visual Studio 2022 的“使用 C++ 的桌面开发”与 Windows App SDK 组件是可选的；命令行构建更直接。

本项目只支持 unpackaged 桌面运行，不需要开启 Windows 开发者模式。

## 快速开始

1. 启动并配置 Magpie，确认本机 OpenAI 兼容接口可以访问。
2. 从 [Releases](https://github.com/goodwei567/quicktranslate/releases/latest) 下载所需的 ZIP 并完整解压。升级时请先从托盘退出旧版。
3. 运行 `QuickTranslate.exe`。
4. 在工作台确认 Magpie 地址和模型，然后保存设置。
5. 在浏览器或 Word 中选中文字，按 `Ctrl+Shift+T`。
6. 按 `Ctrl+Shift+Z` 直接向模型提问，或选择支持图片输入的模型后按 `Ctrl+Shift+S` 进行截图翻译。

首次运行如出现 Windows SmartScreen 提示，是因为发布包未做代码签名。请只从本仓库的 Releases 页面下载，并在核对来源后选择运行。

## 在快速提问中粘贴截图

1. 用 `Win+Shift+S` 截图或复制图片，按 `Ctrl+Shift+Z` 打开快速提问。
2. 在输入框按 `Ctrl+V` 或点击图片按钮。一次可附一张截图，再次粘贴可替换，点击预览旁的 × 可移除。普通文字仍按原样粘贴。
3. 选择支持图片输入的模型，输入问题并按 `Enter`。只发图片时，默认请模型解读截图。

粘贴时只在本机预览，发送后才会将截图交给所选模型。继续追问时，会附上最近十轮成功对话中的最新一张截图。点击“新对话”可清除上下文和待发图片。快速提问的截图不会写入翻译历史或缓存。

## 设置说明

配置文件位于：

```text
%LOCALAPPDATA%\QuickTranslate\settings.json
```

“开机启动”和“关闭到托盘”可以在应用的设置页面调整：

- **开机启动**默认关闭。开启并保存后，会在当前用户的 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 下写入 `QuickTranslate` 启动项。
- **关闭后缩小到托盘**默认开启。关闭后，点击主窗口的 X 会直接退出。
- **管理员模式**默认关闭。开启后，遇到管理员权限窗口时会请求 UAC 并重启到管理员模式。
- 普通权限下启用开机启动后，应用会在启动时检查登录和解锁路径。未安装启动器时，移动目录后请先运行新位置的程序。

管理员模式不会绕过 UAC。程序位于用户可写目录时，不会创建最高权限的开机启动任务；如需免 UAC 开机启动，请将程序安装到 `C:\Program Files\QuickTranslate` 等受保护目录。管理员模式下只允许连接本机 Magpie 地址。

## 构建

安装 .NET 8 SDK 后，在仓库根目录运行：

```powershell
dotnet restore .\QuickTranslate.csproj -r win-x64
dotnet build .\QuickTranslate.csproj -c Release -p:Platform=x64 -p:RuntimeIdentifier=win-x64
```

生成免安装发布包：

```powershell
.\scripts\publish-win-x64.ps1 -Mode Both
```

脚本在 `artifacts` 下生成两个 ZIP。使用 `-Mode Lite` 或 `-Mode Portable` 可以单独生成精简版或完整版。

运行离线回归测试时无需启动 Magpie。

```powershell
dotnet run --project .\tests\Translation.Regression -c Release
dotnet run --project .\tests\Formula.Regression -c Release
dotnet run --project .\tests\Launcher.Regression -c Release
```

## 隐私与限制

- QuickTranslate 不直接保存 AI API Key；请求由 Magpie 及其上游模型服务处理。
- 选中文字、主动框选的截图和问题会发送到你配置的 Magpie 地址。Magpie 上游如何处理数据，取决于你的 Magpie 配置与模型供应商条款。
- 选区读取依赖 `Ctrl+C`。如果目标应用禁止复制、选区位于受保护区域，或文字只存在于图片中，应用无法提取文字。
- 当前版本不含 OCR、普通离线翻译或云同步。
- 公式渲染支持常见的分数、根号、上下标、求和、积分与矩阵；不支持的 LaTeX 命令保留为可读原文。代码块和行内代码中的公式源码不渲染。
- 剪贴板恢复是尽力而为；复杂格式、图片和文件型剪贴板内容可能无法完全原样恢复。

## 故障排查

### 提示无法连接 Magpie

确认 Magpie 正在运行，并在工作台刷新模型。默认地址是：

```text
http://127.0.0.1:3425/v1
```

### 按快捷键后没有选中文字

先确认目标文字可以被 `Ctrl+C` 复制。PDF、图片、受保护文档或远程桌面窗口可能需要使用 OCR 或专门工具。

如果目标程序以管理员权限运行（例如 VS Code 标题栏带 `[Administrator]`），普通权限的 QuickTranslate 无法向它发送 `Ctrl+C`。请按设置页提示切换到管理员模式，或让目标程序以普通权限重新打开。

### 快捷键没有反应或被占用

在设置页面选择其他组合并保存。保存失败时，应用会保留原先可用的快捷键。

### 关闭窗口后找不到程序

单击 Windows 系统托盘中的 QuickTranslate 图标可以重新打开主窗口。右键该图标可选择“设置”或“退出”。

## 许可

本项目使用 [MIT License](LICENSE)。
