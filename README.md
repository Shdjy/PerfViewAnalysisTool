# PerfViewAnalysisTool

PerfView 内存辅助分析工具，用于分析 `.etl` 或 `.etl.zip` 文件。

## 最简单用法

1. 双击：

```text
E:\shd\统一\PerfViewAnalysisTool\bin\Debug\net5.0\PerfViewAnalysisTool.exe
```

然后粘贴采集文件路径。

2. 拖拽：

把 `.etl` 或 `.etl.zip` 文件直接拖到：

```text
E:\shd\统一\PerfViewAnalysisTool\bin\Debug\net5.0\PerfViewAnalysisTool.exe
```

如果压缩包内包含 `LogFile.txt`，工具会自动识别 PerfView `/FocusProcess` PID；识别不到时再手动输入 PID。

详细说明见 `使用说明.md`。
