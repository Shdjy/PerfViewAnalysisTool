# CHANGENOTE

## 2026-06-30

- 简化 PerfViewAnalysisTool 使用方式。
- 支持双击 exe 后在控制台输入 `.etl` 或 `.etl.zip` 文件路径。
- 支持将 `.etl` 或 `.etl.zip` 文件直接拖到 exe 上运行。
- 支持从 PerfView 压缩包内 `LogFile.txt` 自动识别 `/FocusProcess` PID。
- 分析结束后窗口保留，按 Enter 退出，避免拖拽运行时窗口一闪而过。
- 更新中文使用说明。

- 将 TraceEvent 运行依赖移动到 bin\Debug\net5.0 可执行目录，项目引用路径同步改为 exe 目录下的 DLL，打包时不再需要根目录 PerfViewLibs。
