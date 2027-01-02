# Changelog

All notable changes to QuickTranslate are documented here.

## [Unreleased]

## [1.3.6] - 2027-01-02

### Fixed

- Use installed system fonts for characters missing from the math fonts, including Chinese text inside LaTeX formulas. Preserve the original formula source when a required glyph is unavailable.

## [1.3.5] - 2027-01-02

### Fixed

- Render all four explicit LaTeX delimiter sizes, named absolute-value and norm delimiters, and display- and text-style fractions.
- Scale formula images with the answer width during and after streaming so long equations fit when the window narrows.

## [1.3.4] - 2026-12-30

### Added

- Paste a screenshot into Quick Ask with Ctrl+V or the image button. Preview, replace or remove it before sending it with an optional question.
- Keep the latest screenshot available for follow-up questions and retries, with support for streaming and non-streaming vision models.

## [1.3.3] - 2026-12-30

### Added

- Offer an optional Windows x64 launcher that checks this repository for stable releases at startup, verifies the lite package against GitHub's SHA-256 digest and uses an installed version if the check or download fails.

### Fixed

- Keep normal logon and unlock entries pointed at the installed launcher and repair stale unlock tasks independently of the logon entry.
- Render boxed equations and LaTeX commands immediately followed by an equals sign. Keep the full width of aligned equations when a continuation row starts with an empty cell.

## [1.3.2] - 2026-12-27

### Changed

- Defer loading the workbench on tray startup. After 40 seconds in the tray, release hidden translation windows, rendered results and saved history and cache data from memory. Keep quick question drafts and conversations.
- Send screenshots in small Base64 chunks and limit preview decoding to 1024 pixels on the longest edge. Model input quality stays unchanged.
- Reuse history snapshots when searching and reduce temporary text allocations during long streaming responses.
- Reuse translations completed while another request was queued, and keep cache hits responsive during other requests.
- Save history and cache data directly as UTF-8 JSON. History previews and labels are generated only when needed.
- Report incomplete or failed model responses and keep partial results out of the cache, history and follow-up prompts.
- When retrying a question, include only earlier successful turns in the conversation.

## [1.3.0] - 2026-12-12

### Added

- Multi-monitor PerMonitorV2 screenshot region capture and vision translation (`Ctrl+Shift+S` by default), with streaming output, LaTeX/Markdown rendering, popup screenshot preview/zoom, follow-up Q&A about the screenshot, tray menu entry, and workbench quick buttons.
- Local LaTeX formula rendering in quick questions, selection results, follow-up answers, manual results, and history details, without a WebView/browser process.
- Bounded formula-image caching, background typesetting, theme-aware colors, and literal fallback for unsupported or incomplete formulas.

### Fixed

- Persisted `AskHotkey`, `ScreenshotHotkey`, `UseAdministratorMode`, and `AutoElevateForProtectedApps` properly in `SettingsService.Load`/`Save`, and supported atomic swapping across all three global hotkeys.
- Disposed cloned clipboard snapshot streams safely in `SelectionCaptureService` and timestamped screenshot history entries so consecutive same-size screenshots do not overwrite each other.
- Reduced screenshot overlay peak memory by dimming directly in GDI (`AlphaBlend`) and cropping only the selected region instead of copying full-screen managed arrays.
- Optimized streaming Markdown/LaTeX updates (`MathMarkdownTextBlock` fast path + adaptive throttling), added thread-safe memory caching in `SettingsService`, and stopped `QuickAskWindow` pointer clicks from stealing focus back to the input box.
- Excluded unused `WindowsAppSDK` AI/ML/ONNX/DirectML/Search/Widgets subpackages and unused MUI locale folders from portable builds, cutting portable zip size from ~93 MB to ~68 MB (~240 MB → ~178 MB unpacked).
- Intercepted Enter before the native multiline text box inserts a line break; Shift+Enter still inserts a newline, and IME candidate confirmation remains protected.

## [1.2.0] - 2026-11-05

### Added

- Free-form assistant window opened by its own global shortcut (default `Ctrl+Shift+Z`), with multi-turn context, streaming answers, cancellation, Markdown rendering, and automatic input focus.
- Independent hotkey settings for selection capture and free-form questions, with duplicate/conflict validation and rollback.
- `QuickTranslate.exe --ask` starts directly in the free-form assistant window.
- "改为自由提问" action when the selection cannot be read, so the failed capture can be replaced by a typed question.
- Model selection and model-list refresh directly inside the free-form assistant.

### Changed

- Redesigned the settings page around compact, clearly grouped rows with more prominent labels and actions.
- Added an animated selection pill to the main-window navigation.
- Reworked both popup composers with a unified rounded input surface, equal-height circular send button, soft focus ring, and vertically centered text.
- Improved foreground activation when reopening the main window from the tray or a second process.

### Fixed

- Cleared stale answer text when retrying a free-form conversation turn.
- Prevented the popup input focus style from drawing a bright native underline.
- Preserved the selection hotkey when the optional free-form hotkey cannot be registered.

## [1.1.0] - 2026-11-02

### Added

- Task presets directly in the selection popup, synchronized with the settings page.
- Streaming model output, request cancellation, and Markdown rendering.
- Local translation cache, searchable history, favorites, and history export-friendly entries.
- Technical-document translation mode and expanded prompt presets.
- Admin mode for capturing text from windows running with higher integrity.
- Automatic UAC handoff when an elevated target window is detected, with a manual retry action.
- Optional highest-privilege startup task for logon and unlock, restricted to protected installation paths.
- Startup registration repair and atomic local settings/cache/history writes.

### Changed

- Reworked the settings page, assistant popup, and navigation styling.
- Added a compact task selector, model/reasoning controls, and configurable global hotkey.
- Improved clipboard capture cancellation and single-request concurrency handling.

### Fixed

- Explained and handled Windows UIPI failures when translating elevated VS Code or terminal windows.
- Prevented stale task-selection and navigation-highlight state.
- Improved selection capture errors without using stale clipboard contents.

### Security

- Admin mode never bypasses UAC and does not install a resident privilege service.
- Elevated network traffic is limited to loopback Magpie endpoints.
- Highest-privilege startup tasks are not created from user-writable program directories.

## [1.0.0] - 2026-11-01

### Added

- Global selection translation through a local Magpie OpenAI-compatible API.
- Always-on-top assistant window with configurable task prompts and follow-up questions.
- Shared target-language selector and dynamically loaded model list.
- Configurable global hotkey and prompt presets.
- System tray integration, close-to-tray behavior, and optional startup at sign-in.
- Single-instance behavior and x64 self-contained publishing.
