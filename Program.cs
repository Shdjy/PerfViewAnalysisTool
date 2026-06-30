using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;

namespace PerfViewAnalysisTool
{
    /// <summary>
    /// PerfView ETL 离线分析入口。
    /// 参数说明：
    /// 1. 支持位置参数：PerfViewAnalysisTool.exe <etl或etl.zip路径> <进程PID> [输出目录]
    /// 2. 支持命名参数：PerfViewAnalysisTool.exe -etl <路径> -pid <进程PID> [-out <输出目录>]
    /// 3. 不传参数时进入交互模式，按提示输入即可。
    /// </summary>
    internal sealed class Program
    {
        private static readonly Encoding OutputEncoding = new UTF8Encoding(true);

        private static readonly string[] AllocationNames = new[]
        {
            "GC/AllocationTick",
            "GCAllocationTick",
            "GC/SampledObjectAllocation",
            "GCSampledObjectAllocation"
        };

        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            bool shouldPause = args == null || args.Length <= 1;

            try
            {
                AnalysisOptions options = AnalysisOptions.Parse(args);
                if (options.ShowHelp)
                {
                    PrintHelp();
                    PauseIfNeeded(shouldPause);
                    return 0;
                }

                string inputPath = EnsureInputPath(options.InputPath);
                inputPath = Path.GetFullPath(inputPath);
                if (!File.Exists(inputPath))
                {
                    Console.Error.WriteLine("错误：找不到输入文件。路径：" + inputPath);
                    PauseIfNeeded(shouldPause);
                    return 2;
                }

                string outputDir = string.IsNullOrWhiteSpace(options.OutputDir)
                    ? CreateDefaultOutputDirectory(inputPath)
                    : Path.GetFullPath(options.OutputDir);

                Directory.CreateDirectory(outputDir);

                string etlPath = PrepareEtlFile(inputPath, outputDir);
                int processId = options.ProcessId;
                if (processId <= 0)
                {
                    processId = TryDetectProcessId(inputPath, outputDir);
                }

                if (processId <= 0)
                {
                    processId = PromptProcessId();
                }
                else
                {
                    Console.WriteLine("已识别目标PID：" + processId.ToString(CultureInfo.InvariantCulture));
                }

                Console.WriteLine("开始分析 PerfView 采集文件...");
                Console.WriteLine("输入文件：" + inputPath);
                Console.WriteLine("ETL文件：" + etlPath);
                Console.WriteLine("目标PID：" + processId.ToString(CultureInfo.InvariantCulture));
                Console.WriteLine("输出目录：" + outputDir);
                Console.WriteLine();

                var summary = new AnalysisSummary(processId, inputPath, etlPath, outputDir);

                using (var source = new ETWTraceEventSource(etlPath))
                {
                    var dynamicParser = new DynamicTraceEventParser(source);
                    dynamicParser.All += data => AnalyzeEvent(data, summary);
                    source.Process();
                }

                summary.Write(outputDir);

                Console.WriteLine("分析完成。");
                Console.WriteLine("建议优先查看：" + Path.Combine(outputDir, "分析摘要.txt"));
                PauseIfNeeded(shouldPause);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("分析失败：" + ex.Message);
                Console.Error.WriteLine(ex.ToString());
                PauseIfNeeded(shouldPause);
                return 1;
            }
        }

        private static void PrintHelp()
        {
            Console.WriteLine("PerfView 内存辅助分析工具");
            Console.WriteLine();
            Console.WriteLine("用法一：双击 exe 后粘贴 .etl 或 .etl.zip 路径。");
            Console.WriteLine("用法二：把 .etl 或 .etl.zip 文件直接拖到 exe 上。");
            Console.WriteLine("命令行：PerfViewAnalysisTool.exe <etl或etl.zip路径> [进程PID] [输出目录]");
            Console.WriteLine();
            Console.WriteLine("如果压缩包中包含 PerfView 的 LogFile.txt，工具会自动识别 /FocusProcess PID。");
            Console.WriteLine("输出结果主要包括：分析摘要、托管对象分配排行、GC堆变化、事件统计、Native Heap事件统计。");
        }

        private static string EnsureInputPath(string inputPath)
        {
            while (string.IsNullOrWhiteSpace(inputPath))
            {
                Console.WriteLine("PerfView 内存辅助分析工具");
                Console.WriteLine("可以粘贴 .etl 或 .etl.zip 文件路径，也可以下次直接把文件拖到 exe 上。");
                Console.Write("请输入采集文件路径：");
                inputPath = TrimQuotes(Console.ReadLine());
            }

            return inputPath;
        }

        private static int PromptProcessId()
        {
            int processId = 0;
            while (processId <= 0)
            {
                Console.Write("未能自动识别目标 PID，请输入目标进程 PID：");
                string rawPid = Console.ReadLine();
                if (!int.TryParse(rawPid, NumberStyles.Integer, CultureInfo.InvariantCulture, out processId) || processId <= 0)
                {
                    Console.WriteLine("PID 必须是大于 0 的整数。");
                    processId = 0;
                }
            }

            return processId;
        }

        private static void PauseIfNeeded(bool shouldPause)
        {
            if (!shouldPause)
            {
                return;
            }

            Console.WriteLine();
            Console.Write("按 Enter 退出...");
            Console.ReadLine();
        }

        private static string TrimQuotes(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            return value.Trim().Trim('"');
        }

        private static string CreateDefaultOutputDirectory(string inputPath)
        {
            string inputDirectory = Path.GetDirectoryName(Path.GetFullPath(inputPath));
            string folderName = "PerfView分析结果_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            return Path.Combine(inputDirectory, folderName);
        }

        private static string PrepareEtlFile(string inputPath, string outputDir)
        {
            if (inputPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                string extractDir = Path.Combine(outputDir, "解压文件");
                Directory.CreateDirectory(extractDir);

                ZipFile.ExtractToDirectory(inputPath, extractDir, true);
                string etlPath = Directory.GetFiles(extractDir, "*.etl", SearchOption.AllDirectories)
                    .OrderByDescending(path => new FileInfo(path).Length)
                    .FirstOrDefault();

                if (string.IsNullOrWhiteSpace(etlPath))
                {
                    throw new InvalidOperationException("压缩包内没有找到 .etl 文件。");
                }

                return etlPath;
            }

            return inputPath;
        }

        private static int TryDetectProcessId(string inputPath, string outputDir)
        {
            string logPath = FindLogFile(inputPath, outputDir);
            int processId = TryDetectProcessIdFromLog(logPath);
            if (processId > 0)
            {
                Console.WriteLine("已从 LogFile.txt 自动识别 /FocusProcess PID。");
            }

            return processId;
        }

        private static string FindLogFile(string inputPath, string outputDir)
        {
            string extractedLog = Path.Combine(outputDir, "解压文件", "LogFile.txt");
            if (File.Exists(extractedLog))
            {
                return extractedLog;
            }

            string inputDirectory = Path.GetDirectoryName(inputPath);
            if (!string.IsNullOrWhiteSpace(inputDirectory))
            {
                string sidecarLog = Path.Combine(inputDirectory, "LogFile.txt");
                if (File.Exists(sidecarLog))
                {
                    return sidecarLog;
                }
            }

            return string.Empty;
        }

        private static int TryDetectProcessIdFromLog(string logPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
                {
                    return 0;
                }

                string text = File.ReadAllText(logPath, Encoding.UTF8);
                Match match = Regex.Match(text, @"FocusProcess specified.*?ID\s+(\d+)", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                if (!match.Success)
                {
                    match = Regex.Match(text, @"process\s+(\d+)\s+to\s+:", RegexOptions.IgnoreCase);
                }

                if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int processId))
                {
                    return processId;
                }
            }
            catch
            {
                return 0;
            }

            return 0;
        }

        private static void AnalyzeEvent(TraceEvent data, AnalysisSummary summary)
        {
            summary.TotalEvents++;
            summary.NoteTraceBounds(data.TimeStampRelativeMSec);

            if (data.ProcessID == summary.ProcessId)
            {
                summary.FocusedEvents++;
                summary.Increment(summary.EventCounts, data.EventName);
                summary.Increment(summary.ProviderCounts, data.ProviderName);
            }

            string eventName = data.EventName ?? string.Empty;
            string providerName = data.ProviderName ?? string.Empty;
            bool isTarget = data.ProcessID == summary.ProcessId;

            if (isTarget && AllocationNames.Any(name => eventName.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                string typeName = GetPayloadString(data, "TypeName") ?? GetPayloadString(data, "TypeID") ?? "<未知类型>";
                long amount = GetPayloadLong(data, "AllocationAmount") ?? GetPayloadLong(data, "Amount") ?? GetPayloadLong(data, "ObjectSize") ?? 0;
                if (amount > 0)
                {
                    summary.AddBytes(summary.ManagedAllocationBytesByType, typeName, amount);
                    summary.ManagedAllocationBytes += amount;
                }

                summary.ManagedAllocationEvents++;
            }

            if (isTarget && IsGcHeapStatsEvent(eventName))
            {
                var heap = new GcHeapPoint
                {
                    TimeMSec = data.TimeStampRelativeMSec,
                    GenerationSize0 = GetPayloadLong(data, "GenerationSize0") ?? 0,
                    GenerationSize1 = GetPayloadLong(data, "GenerationSize1") ?? 0,
                    GenerationSize2 = GetPayloadLong(data, "GenerationSize2") ?? 0,
                    GenerationSize3 = GetPayloadLong(data, "GenerationSize3") ?? GetPayloadLong(data, "LOHSize") ?? 0,
                    TotalPromotedSize0 = GetPayloadLong(data, "TotalPromotedSize0") ?? 0,
                    TotalPromotedSize1 = GetPayloadLong(data, "TotalPromotedSize1") ?? 0,
                    TotalPromotedSize2 = GetPayloadLong(data, "TotalPromotedSize2") ?? 0,
                    FinalizationPromotedSize = GetPayloadLong(data, "FinalizationPromotedSize") ?? 0,
                    PinnedObjectCount = GetPayloadLong(data, "PinnedObjectCount") ?? 0,
                    SinkBlockCount = GetPayloadLong(data, "SinkBlockCount") ?? 0,
                    GCHandleCount = GetPayloadLong(data, "GCHandleCount") ?? 0
                };
                summary.GcHeapPoints.Add(heap);
            }

            if (isTarget && IsGcStartEvent(eventName))
            {
                summary.GcStartCount++;
                string reason = GetPayloadString(data, "Reason") ?? "<未知原因>";
                summary.Increment(summary.GcReasons, reason);
            }

            if (isTarget && eventName.IndexOf("Handle", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string objectType = GetPayloadString(data, "ObjectType") ?? GetPayloadString(data, "TypeName") ?? "<未知类型>";
                summary.Increment(summary.HandleEventsByName, eventName);
                summary.Increment(summary.HandleEventsByType, objectType);
            }

            if (isTarget && providerName.IndexOf("HeapTraceProvider", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string lowerName = eventName.ToLowerInvariant();
                long size = GetPayloadLong(data, "Size") ?? GetPayloadLong(data, "AllocSize") ?? 0;
                if (lowerName.Contains("alloc") || lowerName.Contains("realloc"))
                {
                    summary.NativeHeapAllocEvents++;
                    summary.NativeHeapAllocBytes += Math.Max(size, 0);
                }
                else if (lowerName.Contains("free"))
                {
                    summary.NativeHeapFreeEvents++;
                    summary.NativeHeapFreeBytes += Math.Max(size, 0);
                }

                summary.Increment(summary.NativeHeapEventsByName, eventName);
            }

            if (isTarget && eventName.IndexOf("ProcessMemInfo", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                summary.ProcessMemoryPoints.Add(new ProcessMemoryPoint
                {
                    TimeMSec = data.TimeStampRelativeMSec,
                    WorkingSet = GetPayloadLong(data, "WorkingSetSize") ?? GetPayloadLong(data, "WorkingSet") ?? 0,
                    PrivateWorkingSet = GetPayloadLong(data, "PrivateWorkingSetSize") ?? GetPayloadLong(data, "PrivateWorkingSet") ?? 0,
                    Commit = GetPayloadLong(data, "CommitSize") ?? GetPayloadLong(data, "Commit") ?? 0,
                    VirtualSize = GetPayloadLong(data, "VirtualSize") ?? 0
                });
            }
        }

        private static bool IsGcHeapStatsEvent(string eventName)
        {
            return eventName.IndexOf("GC/HeapStats", StringComparison.OrdinalIgnoreCase) >= 0
                || eventName.IndexOf("GarbageCollection/GCHeapStats", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsGcStartEvent(string eventName)
        {
            return eventName.IndexOf("GC/Start", StringComparison.OrdinalIgnoreCase) >= 0
                || eventName.IndexOf("GarbageCollection/Start", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GetPayloadString(TraceEvent data, string name)
        {
            try
            {
                object value = data.PayloadByName(name);
                return value?.ToString();
            }
            catch
            {
                return null;
            }
        }

        private static long? GetPayloadLong(TraceEvent data, string name)
        {
            try
            {
                object value = data.PayloadByName(name);
                if (value == null)
                {
                    return null;
                }

                if (value is long longValue)
                {
                    return longValue;
                }

                if (value is ulong ulongValue)
                {
                    return ulongValue > long.MaxValue ? long.MaxValue : (long)ulongValue;
                }

                return Convert.ToInt64(value, CultureInfo.InvariantCulture);
            }
            catch
            {
                return null;
            }
        }

        private static string FormatBytes(long bytes)
        {
            string[] units = new[] { "B", "KB", "MB", "GB", "TB" };
            double value = bytes;
            int unitIndex = 0;
            while (Math.Abs(value) >= 1024 && unitIndex < units.Length - 1)
            {
                value /= 1024;
                unitIndex++;
            }

            return value.ToString("F2", CultureInfo.InvariantCulture) + " " + units[unitIndex];
        }

        private static IEnumerable<string> ToCsv(Dictionary<string, long> dictionary, string header)
        {
            yield return header;
            foreach (var item in dictionary.OrderByDescending(x => x.Value))
            {
                yield return Escape(item.Key) + "," + item.Value.ToString(CultureInfo.InvariantCulture);
            }
        }

        private static string Escape(string value)
        {
            return "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
        }

        private sealed class AnalysisOptions
        {
            public AnalysisOptions(string inputPath, int processId, string outputDir, bool showHelp)
            {
                InputPath = inputPath;
                ProcessId = processId;
                OutputDir = outputDir;
                ShowHelp = showHelp;
            }

            public string InputPath { get; }
            public int ProcessId { get; }
            public string OutputDir { get; }
            public bool ShowHelp { get; }
            public bool IsComplete => !string.IsNullOrWhiteSpace(InputPath) && ProcessId > 0;

            public static AnalysisOptions Parse(string[] args)
            {
                if (args == null || args.Length == 0)
                {
                    return new AnalysisOptions(string.Empty, 0, string.Empty, false);
                }

                if (args.Any(x => string.Equals(x, "-h", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(x, "--help", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(x, "/?", StringComparison.OrdinalIgnoreCase)))
                {
                    return new AnalysisOptions(string.Empty, 0, string.Empty, true);
                }

                string inputPath = string.Empty;
                string outputDir = string.Empty;
                int processId = 0;

                bool hasNamedArgument = args.Any(x => x.StartsWith("-", StringComparison.OrdinalIgnoreCase) || x.StartsWith("/", StringComparison.OrdinalIgnoreCase));
                if (hasNamedArgument)
                {
                    for (int i = 0; i < args.Length; i++)
                    {
                        string name = args[i];
                        string value = i + 1 < args.Length ? args[i + 1] : string.Empty;
                        if (string.Equals(name, "-etl", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "/etl", StringComparison.OrdinalIgnoreCase))
                        {
                            inputPath = value;
                            i++;
                        }
                        else if (string.Equals(name, "-pid", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "/pid", StringComparison.OrdinalIgnoreCase))
                        {
                            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out processId);
                            i++;
                        }
                        else if (string.Equals(name, "-out", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "/out", StringComparison.OrdinalIgnoreCase))
                        {
                            outputDir = value;
                            i++;
                        }
                    }
                }
                else
                {
                    inputPath = args.Length >= 1 ? args[0] : string.Empty;
                    if (args.Length >= 2)
                    {
                        int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out processId);
                    }

                    outputDir = args.Length >= 3 ? args[2] : string.Empty;
                }

                return new AnalysisOptions(TrimQuotes(inputPath), processId, TrimQuotes(outputDir), false);
            }
        }

        private sealed class AnalysisSummary
        {
            public AnalysisSummary(int processId, string inputPath, string etlPath, string outputDir)
            {
                ProcessId = processId;
                InputPath = inputPath;
                EtlPath = etlPath;
                OutputDir = outputDir;
            }

            public int ProcessId { get; }
            public string InputPath { get; }
            public string EtlPath { get; }
            public string OutputDir { get; }
            public long TotalEvents { get; set; }
            public long FocusedEvents { get; set; }
            public long ManagedAllocationEvents { get; set; }
            public long ManagedAllocationBytes { get; set; }
            public long GcStartCount { get; set; }
            public long NativeHeapAllocEvents { get; set; }
            public long NativeHeapFreeEvents { get; set; }
            public long NativeHeapAllocBytes { get; set; }
            public long NativeHeapFreeBytes { get; set; }
            public double FirstEventMSec { get; private set; } = double.NaN;
            public double LastEventMSec { get; private set; } = double.NaN;
            public Dictionary<string, long> EventCounts { get; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, long> ProviderCounts { get; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, long> ManagedAllocationBytesByType { get; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, long> GcReasons { get; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, long> HandleEventsByName { get; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, long> HandleEventsByType { get; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, long> NativeHeapEventsByName { get; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            public List<GcHeapPoint> GcHeapPoints { get; } = new List<GcHeapPoint>();
            public List<ProcessMemoryPoint> ProcessMemoryPoints { get; } = new List<ProcessMemoryPoint>();

            public void NoteTraceBounds(double timeMSec)
            {
                if (double.IsNaN(FirstEventMSec) || timeMSec < FirstEventMSec)
                {
                    FirstEventMSec = timeMSec;
                }

                if (double.IsNaN(LastEventMSec) || timeMSec > LastEventMSec)
                {
                    LastEventMSec = timeMSec;
                }
            }

            public void Increment(Dictionary<string, long> dictionary, string key)
            {
                key = string.IsNullOrWhiteSpace(key) ? "<未知>" : key;
                dictionary.TryGetValue(key, out long value);
                dictionary[key] = value + 1;
            }

            public void AddBytes(Dictionary<string, long> dictionary, string key, long bytes)
            {
                key = string.IsNullOrWhiteSpace(key) ? "<未知>" : key;
                dictionary.TryGetValue(key, out long value);
                dictionary[key] = value + bytes;
            }

            public void Write(string outputDir)
            {
                File.WriteAllLines(Path.Combine(outputDir, "事件数量统计.csv"), ToCsv(EventCounts, "事件名称,数量"), OutputEncoding);
                File.WriteAllLines(Path.Combine(outputDir, "事件来源统计.csv"), ToCsv(ProviderCounts, "事件来源,数量"), OutputEncoding);
                File.WriteAllLines(Path.Combine(outputDir, "托管对象分配排行.csv"), ToByteCsv(ManagedAllocationBytesByType, "类型名称,字节数,可读大小"), OutputEncoding);
                File.WriteAllLines(Path.Combine(outputDir, "GC触发原因统计.csv"), ToCsv(GcReasons, "触发原因,数量"), OutputEncoding);
                File.WriteAllLines(Path.Combine(outputDir, "句柄事件统计.csv"), ToCsv(HandleEventsByName, "句柄事件,数量"), OutputEncoding);
                File.WriteAllLines(Path.Combine(outputDir, "句柄类型统计.csv"), ToCsv(HandleEventsByType, "句柄类型,数量"), OutputEncoding);
                File.WriteAllLines(Path.Combine(outputDir, "NativeHeap事件统计.csv"), ToCsv(NativeHeapEventsByName, "NativeHeap事件,数量"), OutputEncoding);
                File.WriteAllLines(Path.Combine(outputDir, "GC堆变化.csv"), GcHeapPoints.Select(p => p.ToCsv()).Prepend(GcHeapPoint.Header), OutputEncoding);
                File.WriteAllLines(Path.Combine(outputDir, "进程内存点.csv"), ProcessMemoryPoints.Select(p => p.ToCsv()).Prepend(ProcessMemoryPoint.Header), OutputEncoding);

                File.WriteAllLines(Path.Combine(outputDir, "分析摘要.txt"), BuildSummaryLines(), OutputEncoding);
            }

            private IEnumerable<string> BuildSummaryLines()
            {
                double durationSeconds = double.IsNaN(FirstEventMSec) || double.IsNaN(LastEventMSec)
                    ? 0
                    : (LastEventMSec - FirstEventMSec) / 1000.0;

                yield return "PerfView 内存辅助分析摘要";
                yield return "==========================";
                yield return "";
                yield return "一、基本信息";
                yield return "输入文件：" + InputPath;
                yield return "ETL文件：" + EtlPath;
                yield return "输出目录：" + OutputDir;
                yield return "目标PID：" + ProcessId.ToString(CultureInfo.InvariantCulture);
                yield return "采集时长：" + durationSeconds.ToString("F3", CultureInfo.InvariantCulture) + " 秒";
                yield return "总事件数：" + TotalEvents.ToString(CultureInfo.InvariantCulture);
                yield return "目标进程事件数：" + FocusedEvents.ToString(CultureInfo.InvariantCulture);
                yield return "";
                yield return "二、托管内存分配";
                yield return "托管分配事件数：" + ManagedAllocationEvents.ToString(CultureInfo.InvariantCulture);
                yield return "托管分配总量：" + ManagedAllocationBytes.ToString(CultureInfo.InvariantCulture) + " 字节（" + FormatBytes(ManagedAllocationBytes) + "）";
                yield return "托管分配最高的类型：";

                foreach (var item in ManagedAllocationBytesByType.OrderByDescending(x => x.Value).Take(20))
                {
                    yield return "  " + item.Key + "：" + item.Value.ToString(CultureInfo.InvariantCulture) + " 字节（" + FormatBytes(item.Value) + "）";
                }

                yield return "";
                yield return "三、GC 情况";
                yield return "GC触发次数：" + GcStartCount.ToString(CultureInfo.InvariantCulture);
                yield return "GC堆统计点数：" + GcHeapPoints.Count.ToString(CultureInfo.InvariantCulture);

                foreach (var item in GcReasons.OrderByDescending(x => x.Value))
                {
                    yield return "  触发原因 " + item.Key + "：" + item.Value.ToString(CultureInfo.InvariantCulture) + " 次";
                }

                if (GcHeapPoints.Count > 0)
                {
                    var first = GcHeapPoints.First();
                    var last = GcHeapPoints.Last();
                    long delta = last.ManagedTotalBytes - first.ManagedTotalBytes;
                    yield return "GC堆首尾变化：" + FormatBytes(first.ManagedTotalBytes) + " -> " + FormatBytes(last.ManagedTotalBytes) + "，变化 " + FormatBytes(delta);
                    yield return "GCHandle首尾变化：" + first.GCHandleCount.ToString(CultureInfo.InvariantCulture) + " -> " + last.GCHandleCount.ToString(CultureInfo.InvariantCulture);
                    yield return "PinnedObject首尾变化：" + first.PinnedObjectCount.ToString(CultureInfo.InvariantCulture) + " -> " + last.PinnedObjectCount.ToString(CultureInfo.InvariantCulture);
                }

                yield return "";
                yield return "四、Native Heap 情况";
                yield return "Native Heap分配事件数：" + NativeHeapAllocEvents.ToString(CultureInfo.InvariantCulture);
                yield return "Native Heap释放事件数：" + NativeHeapFreeEvents.ToString(CultureInfo.InvariantCulture);
                yield return "Native Heap可识别分配总量：" + NativeHeapAllocBytes.ToString(CultureInfo.InvariantCulture) + " 字节（" + FormatBytes(NativeHeapAllocBytes) + "）";
                yield return "Native Heap可识别释放总量：" + NativeHeapFreeBytes.ToString(CultureInfo.InvariantCulture) + " 字节（" + FormatBytes(NativeHeapFreeBytes) + "）";
                yield return "说明：部分 Heap/Free 事件不携带释放大小，Native Heap 净增长只能作为参考，不能单独作为泄漏结论。";
                yield return "";
                yield return "五、事件热点";

                foreach (var item in EventCounts.OrderByDescending(x => x.Value).Take(20))
                {
                    yield return "  " + item.Key + "：" + item.Value.ToString(CultureInfo.InvariantCulture);
                }

                yield return "";
                yield return "六、初步判断提示";
                yield return BuildSuggestion(durationSeconds);
            }

            private string BuildSuggestion(double durationSeconds)
            {
                if (GcHeapPoints.Count >= 2)
                {
                    long heapDelta = GcHeapPoints.Last().ManagedTotalBytes - GcHeapPoints.First().ManagedTotalBytes;
                    if (heapDelta > 50 * 1024 * 1024)
                    {
                        return "托管GC堆首尾增长超过50MB，建议进一步查看 GC堆变化.csv 和 托管对象分配排行.csv，重点排查长期持有的对象集合、缓存、队列和事件订阅。";
                    }
                }

                if (ManagedAllocationBytes > 1024L * 1024L * 1024L && GcStartCount > 50)
                {
                    return "托管分配量很高且GC频繁，但GC堆未必持续增长。更像是高频临时对象或大数组分配导致GC压力，建议优先排查 byte[]、图像帧、序列化、日志队列等高频路径。";
                }

                if (durationSeconds < 300)
                {
                    return "采集时间较短，适合看分配热点，但不足以确认慢性泄漏。建议针对慢增长问题采集10到30分钟，并覆盖内存明显上涨阶段。";
                }

                return "未发现单一明确结论，请结合业务操作时间点、GC堆变化、托管分配排行和Native Heap事件继续判断。";
            }

            private static IEnumerable<string> ToByteCsv(Dictionary<string, long> dictionary, string header)
            {
                yield return header;
                foreach (var item in dictionary.OrderByDescending(x => x.Value))
                {
                    yield return Escape(item.Key) + "," + item.Value.ToString(CultureInfo.InvariantCulture) + "," + Escape(FormatBytes(item.Value));
                }
            }
        }

        private sealed class GcHeapPoint
        {
            public const string Header = "时间毫秒,第0代大小,第1代大小,第2代大小,大对象堆大小,托管堆总大小,第0代提升大小,第1代提升大小,第2代提升大小,终结队列提升大小,Pinned对象数量,SinkBlock数量,GCHandle数量";
            public double TimeMSec { get; set; }
            public long GenerationSize0 { get; set; }
            public long GenerationSize1 { get; set; }
            public long GenerationSize2 { get; set; }
            public long GenerationSize3 { get; set; }
            public long TotalPromotedSize0 { get; set; }
            public long TotalPromotedSize1 { get; set; }
            public long TotalPromotedSize2 { get; set; }
            public long FinalizationPromotedSize { get; set; }
            public long PinnedObjectCount { get; set; }
            public long SinkBlockCount { get; set; }
            public long GCHandleCount { get; set; }
            public long ManagedTotalBytes => GenerationSize0 + GenerationSize1 + GenerationSize2 + GenerationSize3;

            public string ToCsv()
            {
                return string.Join(",", TimeMSec.ToString("F3", CultureInfo.InvariantCulture), GenerationSize0, GenerationSize1, GenerationSize2, GenerationSize3, ManagedTotalBytes, TotalPromotedSize0, TotalPromotedSize1, TotalPromotedSize2, FinalizationPromotedSize, PinnedObjectCount, SinkBlockCount, GCHandleCount);
            }
        }

        private sealed class ProcessMemoryPoint
        {
            public const string Header = "时间毫秒,工作集,私有工作集,提交大小,虚拟内存大小";
            public double TimeMSec { get; set; }
            public long WorkingSet { get; set; }
            public long PrivateWorkingSet { get; set; }
            public long Commit { get; set; }
            public long VirtualSize { get; set; }

            public string ToCsv()
            {
                return string.Join(",", TimeMSec.ToString("F3", CultureInfo.InvariantCulture), WorkingSet, PrivateWorkingSet, Commit, VirtualSize);
            }
        }
    }
}



