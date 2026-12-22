# AwAUI Perf Studio (`AwaDemo`)

基于 **AwAUI 0.3.5 + .NET 11 (C# 15)** 构建的桌面 UI 性能演示解决方案，已完整下载并接入 AwAUI 官方的 AI Skills 与编码规则。

## 已下载 / 安装的 AI Skills 与工具

| 内容 | 位置 / 命令 | 说明 |
|---|---|---|
| `AwAUI.Cli` 0.3.5 | 全局 dotnet tool (`awaui`) | 脚手架、`.awaui`/CSS 检查、热重载 `awaui dev --agent`、`awaui debug` |
| `AwAUI.Templates` 0.3.5 | `dotnet new awaui-*` | 官方 10 个项目模板（桌面 / Shadcn / MVVM / 纯 C# / 跨端 / 移动端） |
| `awaui-debug` Skill | [`.agents/skills/awaui-debug/SKILL.md`](.agents/skills/awaui-debug/SKILL.md)（及 `.claude/skills/awaui-debug/SKILL.md`） | 由 `awaui agent init` 安装，用于实时窗口快照、样式检查、热重载验证 |
| `csharp-15` Skill | [`.agents/skills/csharp-15/SKILL.md`](.agents/skills/csharp-15/SKILL.md)（含 8 篇 `references/*.md`） | 来自 `AwAUI/AwAUI` 仓库 `.agents/skills/csharp-15` |
| AI 规则入口 | [`AGENTS.md`](AGENTS.md)、[`CLAUDE.md`](CLAUDE.md) | 含 `<!-- awaui-debug -->` 与 `<!-- awaui-rules -->` 性能护栏 |
| 完整 AI 文档备份 | [`docs/awaui-ai/`](docs/awaui-ai/) | `llms.txt`、`rules.txt`、`rules.zh-CN.txt`、`high-performance-components.md` |

## 解决方案结构

- [`AwaDemo.slnx`](AwaDemo.slnx)
  - [`src/AwaDemo.App`](src/AwaDemo.App)：桌面演示应用（`AwAUI.Desktop.App` + `AwAUI.Shadcn` + `AwAUI.Tailwind` v4 + `AwAUI.Icons.Lucide` + `AwAUI.Charts`）
    - **Canvas Stress**：实时 `DrawingSurface`（`FillCircles` 4K/16K/32K 螺旋粒子、`FillRects` 2,048 柱图、Heatmap `DrawTile` 局部脏区重录 vs 全量重录），指标使用 `Text.BindFormatted` + `contain: layout size`，动画期间 **0 次额外 VDOM 重建**。
    - **Zero-Rebuild Motion**：24 条合成动画轨通过 `Element.SetVisualOverride(in VisualProps)` 直写合成槽位，加 `+10,000 Batch Updates` 按钮验证 `Reactive.Batch` 期间 **0 次 VDOM 重建**。
    - **100K Virtual List**：`AwAUI.Controls.ItemsRepeater` 虚拟化 100,000 条日志，固定 `ItemHeight = 36`、缓存 `ItemKey`/`ItemTemplate` 委托，支持实时搜索与 Top/Mid/Bottom 跳转。
    - **Benchmark Runner**：应用内一键运行本机 D3D11 GPU vs Software CPU 离屏基准并渲染 `BarChart` 对比。
  - [`benches/AwaDemo.Bench`](benches/AwaDemo.Bench)：独立 Release 命令行基准（1536×1024、DPI 1、32 帧预热、120 帧采样、SHA-256 像素校验 + `DisplayList` 录制与 `Reactive.Batch` 微基准）。
  - [`tests/AwaDemo.Tests`](tests/AwaDemo.Tests)：xUnit + `ManualUIClock` 无窗口测试，断言动画与 10K 批量更新期间 **0 次额外 VDOM 重建**。
- [`repro/MouseMoveRepro`](repro/MouseMoveRepro)：对应 [AwAUI/AwAUI#165](https://github.com/AwAUI/AwAUI/issues/165) 的最小复现探针（对比 `Idle` / `WM_NULL` / `WM_MOUSEMOVE`）。

## 已知问题复现

- **高频 `WM_MOUSEMOVE` 下连续动画掉帧（& `Enter` → `Move` 重复派发 `pointermove`）**：见 [AwAUI/AwAUI#165](https://github.com/AwAUI/AwAUI/issues/165)，可运行：
  ```powershell
  dotnet run -c Release --project repro/MouseMoveRepro
  ```

## 常用命令

```powershell
# 运行桌面应用（默认 GPU D3D11；加 -- --software 强制软件光栅器）
dotnet run -c Release --project src/AwaDemo.App
dotnet run -c Release --project src/AwaDemo.App -- --software

# 启动热重载 + Agent 调试会话
awaui dev --agent src/AwaDemo.App
awaui debug snapshot --project src/AwaDemo.App --screenshot
awaui debug metrics --project src/AwaDemo.App --json

# 运行无窗口测试
dotnet test tests/AwaDemo.Tests/AwaDemo.Tests.csproj -c Release

# 运行独立 Release 渲染与响应微基准（关闭分层编译）
$env:DOTNET_TieredCompilation='0'
dotnet build benches/AwaDemo.Bench/AwaDemo.Bench.csproj -c Release
dotnet benches/AwaDemo.Bench/bin/Release/net11.0/AwaDemo.Bench.dll 120
```

## 本机实测结果（Windows 11 / .NET 11.0.0 / 16 核 CPU / Intel(R) Arc(TM) B390 GPU）

`1536×1024`、`DPI=1`、`Warmup=32`、`Frames=120`、`DOTNET_TieredCompilation=0`：

| 后端 | 场景 | 平均 ms | P95 ms | FPS | 托管分配 B/帧 | GPU 上传 B/帧 | SHA-256 (10) |
|---|---|---:|---:|---:|---:|---:|---|
| D3D11 | scatter (16,384 圆) | 4.2694 | 6.1275 | 234.2 | 133,120 | 2,883,760 | `97486008E2` |
| D3D11 | bars (2,048 柱) | 1.2075 | 2.0392 | **828.2** | 34,816 | 360,624 | `7E05C6FD56` |
| D3D11 | heatmap-full (24,576 格) | 14.9250 | 20.3003 | 67.0 | 1,083,699 | 4,325,552 | `BCFE498FB7` |
| D3D11 | heatmap-tiled (局部 1 块) | 13.8134 | 17.1459 | 72.4 | **15,160** | 4,325,552 | `BCFE498FB7` |
| CPU | scatter (16,384 圆) | 7.0122 | 10.2533 | 142.6 | 132,672 | 0 | `7DE6460239` |
| CPU | bars (2,048 柱) | 2.7248 | 4.1107 | 367.0 | 34,473 | 0 | `C4AC751432` |
| CPU | heatmap-full (24,576 格) | 8.5913 | 11.1065 | 116.4 | 1,083,088 | 0 | `BCFE498FB7` |
| CPU | heatmap-tiled (局部 1 块) | 3.0662 | 4.5838 | **326.1** | **14,536** | 0 | `BCFE498FB7` |

微基准与体积指标：
- `DisplayList` 纯录制（16,384 圆，复用 buffer）：**0.1462 ms/次** | **88.0 B/次**
- `Reactive.Batch`（100,000 次写入 → 1 次 effect 执行）：**3.011 ms（30.1 ns/次）**
- 实时 1280×820 Debug 窗口（`awaui debug metrics`，16,384 粒子动画帧）：`totalMs = 3.69 ms`（`buildMs = 0.016 ms`、`styleMs = 0.0007 ms`、`layoutMs = 0.022 ms`、`paintMs = 0.736 ms`、`rasterMs = 2.915 ms`），`droppedFrames = 0`，`managedBytes = 27.99 MB`
- 框架依赖 Release 发布体积（含 Shadcn + Tailwind v4 + Charts + D3D11，不含 DevTools 与任何 WebView）：**8.97 MB**（29 个文件，主程序 `AwaDemo.App.dll` **72 KB**）
