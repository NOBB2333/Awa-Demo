# AwaDemo.App

现代 SaaS / AI 应用模板：内置 `AwAUI.Shadcn`（New York v4）、`AwAUI.Tailwind` v4、`AwAUI.Icons.Lucide` 与 `awaui.json`。

```bash
dotnet run
# 热重载开发
awaui dev
# 安装更多 Shadcn 组件
awaui add dialog sheet tabs
```

## DevTools（仅 Debug 构建）

`Program.cs` 在 `#if DEBUG` 里调用 `UseDevToolsPanel()`，项目文件只在 Debug 引用 `AwAUI.DevTools`，Release 构建与 `dotnet publish` 的输出里没有它。F12 进入元素拾取，`Ctrl+Shift+I`（macOS 为 `Cmd+Option+I`）开关面板，`dotnet run -- --devtools` 启动时打开面板。
