# QuickTranslate

基于 **.NET 8 + WinUI 3 (Windows App SDK)** 的 Windows 桌面划词翻译、截图翻译与 AI 文本助手（非打包独立运行，无需 MSIX 或开发者模式）。

## 核心功能

- **全局划词处理（默认 `Ctrl+Shift+T`）**：在任意应用中选中文字并按下快捷键，自动无感读取选区并还原原剪贴板内容（完整保留文本、HTML、RTF、图片、文件等格式），在当前显示器右上角置顶弹窗显示结果。
- **多屏框选截图翻译（默认 `Ctrl+Shift+S`）**：支持 `PerMonitorV2` 多显示器 1:1 物理像素冻结抓屏、暗色遮罩与实时像素尺寸提示；通过 Magpie 多模态视觉接口识别并执行当前任务，弹窗内支持截图缩略图预览与放大查看。
- **围绕原文/截图多轮追问**：支持在弹窗底部继续提问，切换目标语言或提示词时自动重置并重新计算结果。
- **自定义任务提示词**：内置「翻译」「解释文字」「总结要点」预设及自定义提示词（支持 `{language}` 占位符）。
- **翡翠青 Fluent 界面**：统一浅色 / 深色 / 高对比度三套主题，Windows 11 `MicaBackdrop (BaseAlt)` 透亮层次，响应式左右分栏工作台与固定保存栏设置页。
- **系统托盘与开机自启**：支持关闭主窗口最小化到托盘、托盘右键快速截图翻译、Explorer 重启后自动恢复图标以及开机静默后台启动。

## 环境要求

- Windows 10 (1809+) 或 Windows 11 (x64)
- 本地运行兼容 OpenAI API 的 **Magpie** 服务（默认地址 `http://127.0.0.1:3425/v1`）
- 截图翻译需在工作台选择支持视觉（多模态）的模型

## 本地构建与打包

```powershell
# 编译 Debug / Release
dotnet build .\QuickTranslate.csproj -c Debug -p:Platform=x64
dotnet build .\QuickTranslate.csproj -c Release -p:Platform=x64

# 打包便携版（生成 artifacts\publish\win-x64 与 .zip 压缩包）
.\scripts\publish-win-x64.ps1
```
