using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Principal;
using System.Threading.Tasks;
using DeepCleaner.Models;
using Microsoft.Win32;

namespace DeepCleaner.Models
{
    /// <summary>
    /// 一条可清理记录，以“硬编码白名单目录”为清理单元。
    ///
    /// 为什么不按单个文件建项：
    /// 临时目录可能包含数万文件，逐文件建项会拖慢 UI，也更容易误操作。
    /// 以白名单目录为单元，路径固定、可审计，清理时只删文件、保留目录结构。
    /// </summary>
    public sealed class CleanItem : INotifyPropertyChanged
    {
        private bool? _isSelected = true;

        /// <summary>类别名称，例如“用户临时文件”。</summary>
        // 注意：WinUI 的 XamlTypeInfo 生成器不支持 init-only 属性，
        // 因此这里使用普通 set；这些属性只在扫描创建对象时赋值。
        public string Category { get; set; } = string.Empty;

        /// <summary>白名单根目录的规范化路径，用于展示。</summary>
        public string Path { get; set; } = string.Empty;

        /// <summary>用于清理前二次白名单校验的根路径。</summary>
        public string RootPath { get; set; } = string.Empty;

        public bool IsDirectory { get; set; }

        /// <summary>扫描时统计的总大小。</summary>
        public long SizeBytes { get; set; }

        /// <summary>扫描时统计的文件数量。</summary>
        public int FileCount { get; set; }

        /// <summary>本次清理实际释放的字节数，由 CleanerService 回填。</summary>
        public long FreedBytes { get; set; }

        /// <summary>
        /// 是否遇到权限不足。
        /// UI 根据此标记提示“需管理员权限”，而不是尝试自行提权。
        /// </summary>
        public bool AccessDenied { get; set; }

        /// <summary>
        /// 是否为高风险清理项（例如 Windows.old）。
        /// UI 会在清理确认框中额外提示用户，避免误删回滚数据。
        /// </summary>
        public bool IsHighRisk { get; set; }

        /// <summary>
        /// 是否为“注册表识别 + 文件夹枚举”发现的软件缓存目录。
        /// 清理前会再次校验该路径必须存在于本次扫描产生的动态白名单中。
        /// </summary>
        public bool IsDiscoveredRoot { get; set; }

        /// <summary>本次清理中遇到的文件占用数量。</summary>
        public int LockedFileCount { get; set; }

        /// <summary>
        /// 与该缓存关联、允许在用户确认后正常关闭的进程名（不含 .exe）。
        /// 系统关键进程绝不在此列表中。
        /// </summary>
        public string[] AssociatedProcessNames { get; set; } = Array.Empty<string>();

        public string SizeText => FormatSize(SizeBytes);

        public string FileCountText => FileCount > 0 ? $"{FileCount} 个文件" : "空目录";

        /// <summary>
        /// CheckBox.IsChecked 的类型是 bool?。
        /// 这里直接使用 bool?，避免 x:Bind 在 bool 与 bool? 之间做转换时出错。
        /// </summary>
        public bool? IsSelected
        {
            get => _isSelected;
            set
            {
                var normalized = value ?? false;
                if (_isSelected != normalized)
                {
                    _isSelected = normalized;
                    OnPropertyChanged();
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        /// <summary>把字节数格式化为人类可读文本。</summary>
        public static string FormatSize(long bytes)
        {
            if (bytes <= 0)
            {
                return "0 B";
            }

            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = bytes;
            int unitIndex = 0;

            while (value >= 1024 && unitIndex < units.Length - 1)
            {
                value /= 1024;
                unitIndex++;
            }

            return $"{value:0.##} {units[unitIndex]}";
        }
    }
}

namespace DeepCleaner.Services
{
    /// <summary>扫描结果汇总。</summary>
    public sealed class ScanResult
    {
        public List<CleanItem> Items { get; } = new();

        public long TotalBytes { get; set; }

        /// <summary>
        /// 扫描过程中是否出现过 UnauthorizedAccessException。
        /// UI 据此提示“需管理员权限”。
        /// </summary>
        public bool AccessDenied { get; set; }
    }

    /// <summary>硬编码的安全清理目标，运行时不会从配置读取其他路径。</summary>
    internal sealed class SafeTarget
    {
        public SafeTarget(
            string category,
            string rootPath,
            bool selectedByDefault = true,
            bool isHighRisk = false,
            string[]? associatedProcessNames = null)
        {
            Category = category;
            RootPath = rootPath;
            SelectedByDefault = selectedByDefault;
            IsHighRisk = isHighRisk;
            AssociatedProcessNames = associatedProcessNames ?? Array.Empty<string>();
        }

        public string Category { get; }

        public string RootPath { get; }

        /// <summary>扫描后是否默认勾选。高风险项默认不勾选。</summary>
        public bool SelectedByDefault { get; }

        /// <summary>是否为高风险项，UI 会额外警告。</summary>
        public bool IsHighRisk { get; }

        /// <summary>允许在用户确认后正常关闭的关联进程。</summary>
        public string[] AssociatedProcessNames { get; }
    }

    /// <summary>
    /// 安全清理服务。
    ///
    /// 严格遵守项目红线：
    /// 1. 不使用 SetNamedSecurityInfo / AdjustTokenPrivileges 等 API 抢夺权限；
    /// 2. 不停止 wuauserv、bits 等系统服务；
    /// 3. 不扫描、不清理 C:\Windows\SoftwareDistribution；
    /// 4. 只删除文件，绝不删除缓存目录本身（不调用 Directory.Delete）；
    /// 5. 所有文件操作使用 System.IO，异常一律捕获、跳过并记录；
    /// 6. 不使用 MoveFileEx 注册重启删除；
    /// 7. 不跟随 junction/symlink，防止越界访问白名单之外的目录。
    /// </summary>
    public sealed class CleanerService
    {
        /// <summary>
        /// 唯一允许扫描/清理的硬编码白名单。
        /// 新增路径必须经过安全评审，绝不能把 AppData 根目录或 SoftwareDistribution 加进来。
        /// </summary>
        private static readonly SafeTarget[] SafeTargets = BuildSafeTargets();

        /// <summary>
        /// 本次扫描发现的动态软件缓存根目录。
        /// 清理时必须命中该集合，防止 UI 数据被篡改后越界删除。
        /// </summary>
        private readonly HashSet<string> _discoveredCacheRoots = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>限制动态发现的缓存项数量，避免一次扫描生成过多 UI 项。</summary>
        private const int MaxDiscoveredCacheItems = 200;

        private static SafeTarget[] BuildSafeTargets()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

            // Windows.old 与当前 Windows 目录同级，兼容系统盘不是 C: 的情况。
            string windowsParent = Path.GetDirectoryName(windowsDir) ?? @"C:\";
            string windowsOldPath = Path.Combine(windowsParent, "Windows.old");

            return new[]
            {
                // Windows 系统临时目录
                new SafeTarget("Windows 临时文件", @"C:\Windows\Temp"),

                // Windows 错误报告目录：只清理报告存档/队列，不触碰 WER 服务本身
                new SafeTarget(
                    "Windows 错误报告（存档）",
                    @"C:\ProgramData\Microsoft\Windows\WER\ReportArchive"),

                new SafeTarget(
                    "Windows 错误报告（队列）",
                    @"C:\ProgramData\Microsoft\Windows\WER\ReportQueue"),

                // WER 临时文件与内核实时报告：只清文件，保留目录；被占用就跳过。
                new SafeTarget(
                    "Windows 错误报告（临时）",
                    @"C:\ProgramData\Microsoft\Windows\WER\Temp"),

                new SafeTarget(
                    "Windows 内核错误报告",
                    @"C:\Windows\LiveKernelReports"),

                // 当前用户临时目录
                new SafeTarget(
                    "用户临时文件",
                    Path.GetTempPath()),

                // 明确已知的软件缓存目录。
                // 只清空 Cache 内部文件，绝不删除 Cache 目录本身。
                new SafeTarget(
                    "Chrome 缓存",
                    Path.Combine(localAppData, "Google", "Chrome", "User Data", "Default", "Cache"),
                    associatedProcessNames: new[] { "chrome" }),

                new SafeTarget(
                    "Edge 缓存",
                    Path.Combine(localAppData, "Microsoft", "Edge", "User Data", "Default", "Cache"),
                    associatedProcessNames: new[] { "msedge" }),

                new SafeTarget(
                    "Discord 缓存",
                    Path.Combine(roamingAppData, "discord", "Cache"),
                    associatedProcessNames: new[] { "Discord" }),

                // 以前的 Windows 安装：
                // - 默认不勾选，避免用户误删回滚数据；
                // - 只删除文件、保留目录结构；
                // - 绝不抢夺所有权，遇到权限不足/占用就跳过。
                new SafeTarget(
                    "以前的 Windows 安装（高风险）",
                    windowsOldPath,
                    selectedByDefault: false,
                    isHighRisk: true),

                // Windows 安全中心（SecHealthUI）的 UI 缓存。
                // 刻意不触碰 Defender 的扫描历史、隔离区、定义更新或受保护的服务数据。
                new SafeTarget(
                    "Windows 安全中心缓存",
                    Path.Combine(
                        localAppData,
                        "Packages",
                        "Microsoft.Windows.SecHealthUI_cw5n1h2txyewy",
                        "LocalCache")),

                // 传递优化缓存：可重建，且不在 SoftwareDistribution 内。
                // 绝对不清理 C:\Windows\SoftwareDistribution 下的任何内容。
                new SafeTarget(
                    "Windows 更新缓存（传递优化）",
                    Path.Combine(
                        windowsDir,
                        "ServiceProfiles",
                        "NetworkService",
                        "AppData",
                        "Local",
                        "Microsoft",
                        "Windows",
                        "DeliveryOptimization",
                        "Cache")),

                // 只清理更新/升级日志，不触碰 SoftwareDistribution、DataStore、WinSxS。
                new SafeTarget(
                    "Windows 更新日志",
                    Path.Combine(windowsDir, "Logs", "WindowsUpdate")),

                new SafeTarget(
                    "Windows 升级日志",
                    Path.Combine(windowsDir, "Logs", "MoSetup")),

                // 以下均为明确的 AppData 子目录。
                // 只清空这些目录内部的文件，绝不删除 AppData 根目录或缓存目录本身。
                new SafeTarget(
                    "AppData 缓存 · Internet 临时文件",
                    Path.Combine(localAppData, "Microsoft", "Windows", "INetCache")),

                new SafeTarget(
                    "AppData 缓存 · 缩略图/图标缓存",
                    Path.Combine(localAppData, "Microsoft", "Windows", "Explorer")),

                new SafeTarget(
                    "AppData 缓存 · 崩溃转储",
                    Path.Combine(localAppData, "CrashDumps")),

                new SafeTarget(
                    "AppData 缓存 · DirectX 着色器缓存",
                    Path.Combine(localAppData, "D3DSCache")),

                new SafeTarget(
                    "AppData 缓存 · 用户错误报告",
                    Path.Combine(localAppData, "Microsoft", "Windows", "WER")),
            };
        }

        /// <summary>
        /// 扫描白名单目录。
        /// 必须放到 Task.Run 中执行，避免枚举大量文件时冻结 UI。
        /// </summary>
        public Task<ScanResult> ScanAsync(IProgress<string> log)
        {
            return Task.Run(() => ScanCore(log));
        }

        /// <summary>
        /// 清理单个白名单目标。
        /// 返回值严格为 (success, errorMsg)；所有可预期异常都在内部消化。
        /// </summary>
        public Task<(bool Success, string ErrorMsg)> CleanItemAsync(
            CleanItem item,
            IProgress<string> log)
        {
            return Task.Run(() => CleanItemCore(item, log));
        }

        /// <summary>
        /// 在用户确认后，正常关闭与该缓存关联的软件进程。
        ///
        /// 绝对安全限制：
        /// - 只调用 CloseMainWindow（等价于正常关闭请求）；
        /// - 绝不调用 Kill / 强制结束；
        /// - 不关闭系统关键进程；
        /// - 不跨会话关闭其他用户的进程；
        /// - 没有主窗口的进程只记录，不做强制处理。
        /// </summary>
        public int TryCloseAssociatedProcesses(CleanItem item, IProgress<string> log)
        {
            string[] processNames = item.AssociatedProcessNames ?? Array.Empty<string>();
            if (processNames.Length == 0)
            {
                return 0;
            }

            var blockedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "system", "idle", "csrss", "wininit", "winlogon", "services", "lsass", "smss",
                "svchost", "dwm", "explorer", "sihost", "fontdrvhost", "taskhostw",
                "searchhost", "shellexperiencehost", "startmenuexperiencehost",
                "runtimebroker", "lockapp", "applicationframehost", "systemsettings",
            };

            int currentPid = Environment.ProcessId;
            int currentSessionId;

            try
            {
                using var currentProcess = Process.GetCurrentProcess();
                currentSessionId = currentProcess.SessionId;
            }
            catch (Exception ex)
            {
                log.Report($"[占用] 无法读取当前进程会话：{ex.Message}");
                return 0;
            }

            int closedCount = 0;

            foreach (string processName in processNames)
            {
                Process[] processes;

                try
                {
                    processes = Process.GetProcessesByName(processName);
                }
                catch (Exception ex)
                {
                    log.Report($"[占用] 无法枚举进程 {processName}：{ex.Message}");
                    continue;
                }

                foreach (Process process in processes)
                {
                    using (process)
                    {
                        try
                        {
                            if (process.Id == currentPid)
                            {
                                continue;
                            }

                            if (process.SessionId != currentSessionId)
                            {
                                continue;
                            }

                            string actualName = process.ProcessName;

                            if (blockedProcesses.Contains(actualName))
                            {
                                log.Report($"[占用] 拒绝关闭系统关键进程：{actualName}");
                                continue;
                            }

                            if (process.HasExited)
                            {
                                continue;
                            }

                            bool closeRequested = process.CloseMainWindow();

                            if (!closeRequested)
                            {
                                log.Report($"[占用] {actualName} 没有可关闭的主窗口，请手动关闭后重试。");
                                continue;
                            }

                            if (process.WaitForExit(3000))
                            {
                                closedCount++;
                                log.Report($"[占用] 已正常关闭 {actualName}。");
                            }
                            else
                            {
                                log.Report($"[占用] {actualName} 未在 3 秒内退出，未强制结束。");
                            }
                        }
                        catch (Exception ex)
                        {
                            log.Report($"[占用] 关闭进程 {processName} 失败：{ex.Message}");
                        }
                    }
                }
            }

            return closedCount;
        }

        /// <summary>
        /// 使用微软官方 DISM 清理 WinSxS 中被取代的过期组件。
        ///
        /// 重要：
        /// - 绝不直接删除 WinSxS 文件；
        /// - 不使用 /ResetBase（保留卸载更新的能力）；
        /// - 通过 UAC 启动 DISM，让微软自己的组件服务判断哪些内容可清理；
        /// - 不停止 wuauserv、bits 或 TrustedInstaller 服务。
        /// </summary>
        public Task<(bool Success, string Message)> RunDismComponentCleanupAsync(
            IProgress<string> log)
        {
            return Task.Run(() => RunDismComponentCleanupCore(log));
        }

        private static (bool Success, string Message) RunDismComponentCleanupCore(
            IProgress<string> log)
        {
            string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string dismPath = Path.Combine(windowsDir, "System32", "Dism.exe");
            string comSpec = Environment.GetEnvironmentVariable("ComSpec")
                             ?? Path.Combine(windowsDir, "System32", "cmd.exe");
            string logPath = Path.Combine(
                Path.GetTempPath(),
                $"DeepCleaner_Dism_{Guid.NewGuid():N}.log");

            if (!File.Exists(dismPath))
            {
                return (false, "未找到 Dism.exe，无法执行组件存储清理。");
            }

            const string dismArguments =
                "/Online /Cleanup-Image /StartComponentCleanup /English";

            string arguments =
                $"/c \"\"{dismPath}\" {dismArguments} > \"{logPath}\" 2>&1\"";

            log.Report("========== WinSxS 组件存储清理 ==========");
            log.Report("使用微软官方 DISM，不直接删除 WinSxS 文件。");
            log.Report($"命令：Dism.exe {dismArguments}");
            log.Report("未使用 /ResetBase，仍可卸载已安装更新。");
            log.Report("正在请求管理员权限，请确认 UAC...");

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = comSpec,
                    Arguments = arguments,
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                };

                using var process = Process.Start(startInfo);

                if (process == null)
                {
                    return (false, "无法启动 DISM 清理进程。");
                }

                // 当前方法运行在 Task.Run 中，不会阻塞 UI 线程。
                process.WaitForExit();

                int exitCode = process.ExitCode;

                if (File.Exists(logPath))
                {
                    try
                    {
                        foreach (string line in File.ReadLines(logPath).TakeLast(80))
                        {
                            if (!string.IsNullOrWhiteSpace(line))
                            {
                                log.Report(line);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        log.Report($"[DISM] 读取日志失败：{ex.Message}");
                    }
                }

                log.Report($"[DISM] 退出码：{exitCode}；日志：{logPath}");

                if (exitCode == 0)
                {
                    return (true, "WinSxS 组件存储清理完成。");
                }

                if (exitCode == 3010)
                {
                    return (true, "WinSxS 组件存储清理完成，需要重启系统。");
                }

                return (false, $"DISM 返回退出码 {exitCode}，请查看日志：{logPath}");
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return (false, "用户取消了管理员授权，未执行 WinSxS 清理。");
            }
            catch (Exception ex)
            {
                return (false, $"WinSxS 组件清理失败：{ex.Message}");
            }
        }

        private ScanResult ScanCore(IProgress<string> log)
        {
            var result = new ScanResult();
            var processedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 每次重新扫描都重建动态白名单，避免旧路径残留。
            _discoveredCacheRoots.Clear();

            log.Report("仅扫描硬编码白名单目录，绝不触碰系统更新组件。");

            foreach (var target in SafeTargets)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(target.RootPath) ||
                        !Directory.Exists(target.RootPath))
                    {
                        log.Report($"[跳过] {target.Category}：目录不存在（可能未安装）。");
                        continue;
                    }

                    // 防止白名单目录被替换成 junction/symlink 后把扫描带到系统其他位置。
                    var rootAttributes = File.GetAttributes(target.RootPath);
                    if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
                    {
                        log.Report($"[跳过] {target.Category}：目录是链接/联接点，出于安全考虑不扫描。");
                        continue;
                    }

                    var normalizedRoot = NormalizePath(target.RootPath);
                    if (!processedRoots.Add(normalizedRoot))
                    {
                        log.Report($"[跳过] {target.Category}：与已处理目录重复。");
                        continue;
                    }

                    var (size, fileCount, denied) = MeasureDirectory(target.RootPath, log);

                    if (denied)
                    {
                        result.AccessDenied = true;
                    }

                    if (fileCount == 0)
                    {
                        log.Report($"[空] {target.Category}：没有可清理文件。");
                        continue;
                    }

                    var item = new CleanItem
                    {
                        Category = target.Category,
                        Path = normalizedRoot,
                        RootPath = normalizedRoot,
                        IsDirectory = true,
                        SizeBytes = size,
                        FileCount = fileCount,
                        IsHighRisk = target.IsHighRisk,
                        AssociatedProcessNames = target.AssociatedProcessNames,

                        // Windows.old 等高风险项默认不勾选，必须由用户主动选择。
                        IsSelected = target.SelectedByDefault,
                    };

                    result.Items.Add(item);
                    result.TotalBytes += size;

                    log.Report(
                        $"[发现] {target.Category}：{fileCount} 个文件，" +
                        $"{CleanItem.FormatSize(size)}。");
                }
                catch (UnauthorizedAccessException)
                {
                    result.AccessDenied = true;
                    log.Report($"[权限] {target.Category}：需要管理员权限，已安全跳过。");
                }
                catch (IOException ex)
                {
                    log.Report($"[跳过] {target.Category}：读取失败（{ex.Message}）。");
                }
                catch (Exception ex)
                {
                    log.Report($"[跳过] {target.Category}：未知错误（{ex.Message}），已安全跳过。");
                }
            }

            // 注册表只读识别已安装软件，再对其已知缓存子目录做有界枚举。
            ScanSoftwareCaches(result, processedRoots, log);

            result.Items.Sort((a, b) => b.SizeBytes.CompareTo(a.SizeBytes));

            log.Report(
                $"扫描汇总：{result.Items.Count} 项，合计 " +
                $"{CleanItem.FormatSize(result.TotalBytes)}。");

            return result;
        }

        /// <summary>
        /// 递归统计目录大小和文件数量。
        /// 遇到被占用/无权限的文件只跳过，绝不抛出异常中断扫描。
        /// 不跟随任何重解析点（junction/symlink），防止越界读取。
        /// </summary>
        private static (long Size, int FileCount, bool Denied) MeasureDirectory(
            string root,
            IProgress<string> log)
        {
            long totalSize = 0;
            int fileCount = 0;
            bool denied = false;
            bool permissionLogged = false;

            var pendingDirectories = new Stack<string>();
            pendingDirectories.Push(root);

            while (pendingDirectories.Count > 0)
            {
                string currentDirectory = pendingDirectories.Pop();

                try
                {
                    foreach (string filePath in Directory.EnumerateFiles(currentDirectory))
                    {
                        try
                        {
                            var fileInfo = new FileInfo(filePath);

                            if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                            {
                                continue;
                            }

                            totalSize += fileInfo.Length;
                            fileCount++;
                        }
                        catch (UnauthorizedAccessException)
                        {
                            denied = true;
                        }
                        catch (IOException)
                        {
                            // 文件可能刚好被占用、删除或正在写入，跳过大小统计即可。
                        }
                        catch (Exception)
                        {
                            // 单个文件异常不能影响整体扫描。
                        }
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    denied = true;
                    if (!permissionLogged)
                    {
                        permissionLogged = true;
                        log.Report($"[权限] 无法读取：{currentDirectory}（同类目录将静默跳过）。");
                    }
                }
                catch (IOException ex)
                {
                    log.Report($"[跳过] 无法枚举目录：{currentDirectory}（{ex.Message}）。");
                }
                catch (Exception ex)
                {
                    log.Report($"[跳过] 枚举目录失败：{currentDirectory}（{ex.Message}）。");
                }

                try
                {
                    foreach (string subDirectory in Directory.EnumerateDirectories(currentDirectory))
                    {
                        try
                        {
                            var attributes = File.GetAttributes(subDirectory);
                            if ((attributes & FileAttributes.ReparsePoint) != 0)
                            {
                                // 不跟随链接/联接点，避免扫描到白名单之外。
                                continue;
                            }

                            pendingDirectories.Push(subDirectory);
                        }
                        catch (UnauthorizedAccessException)
                        {
                            denied = true;
                        }
                        catch (IOException)
                        {
                            // 子目录可能刚好被删除，跳过。
                        }
                        catch (Exception)
                        {
                            // 保持扫描继续。
                        }
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    denied = true;
                    if (!permissionLogged)
                    {
                        permissionLogged = true;
                        log.Report($"[权限] 无法读取子目录列表：{currentDirectory}。");
                    }
                }
                catch (IOException ex)
                {
                    log.Report($"[跳过] 无法枚举子目录：{currentDirectory}（{ex.Message}）。");
                }
                catch (Exception ex)
                {
                    log.Report($"[跳过] 子目录枚举失败：{currentDirectory}（{ex.Message}）。");
                }
            }

            return (totalSize, fileCount, denied);
        }

        /// <summary>注册表识别后用于定位已知软件缓存目录的规则。</summary>
        private sealed class SoftwareCacheRule
        {
            public SoftwareCacheRule(
                string displayName,
                string rootPath,
                string[] appNameKeywords,
                string[] cacheFolderNames,
                string[] processNames)
            {
                DisplayName = displayName;
                RootPath = rootPath;
                AppNameKeywords = appNameKeywords;
                CacheFolderNames = cacheFolderNames;
                ProcessNames = processNames;
            }

            public string DisplayName { get; }

            public string RootPath { get; }

            public string[] AppNameKeywords { get; }

            public string[] CacheFolderNames { get; }

            public string[] ProcessNames { get; }
        }

        /// <summary>
        /// 通过“注册表只读识别 + 有界文件夹枚举”发现已知软件的缓存目录。
        ///
        /// 安全限制：
        /// - 注册表只读，绝不写/删注册表；
        /// - 只枚举已知软件自己的数据根目录，不扫描整个 AppData；
        /// - 只接受明确的缓存子目录名；
        /// - 只删除文件，保留目录结构；
        /// - 动态路径必须加入本次扫描的动态白名单后，才允许清理。
        /// </summary>
        private void ScanSoftwareCaches(
            ScanResult result,
            HashSet<string> processedRoots,
            IProgress<string> log)
        {
            HashSet<string> installedNames;

            try
            {
                installedNames = ReadInstalledAppNames(log);
            }
            catch (Exception ex)
            {
                log.Report($"[注册表] 读取已安装软件失败，已跳过软件缓存发现：{ex.Message}");
                return;
            }

            if (installedNames.Count == 0)
            {
                log.Report("[注册表] 未读取到软件列表，跳过软件缓存发现。");
                return;
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

            var rules = new[]
            {
                new SoftwareCacheRule(
                    "Microsoft Teams",
                    Path.Combine(roamingAppData, "Microsoft", "Teams"),
                    new[] { "Microsoft Teams" },
                    new[] { "Cache", "GPUCache", "Code Cache", "logs" },
                    new[] { "Teams", "ms-teams" }),

                new SoftwareCacheRule(
                    "Microsoft Teams（新版）",
                    Path.Combine(localAppData, "Packages", "MSTeams_8wekyb3d8bbwe"),
                    new[] { "Microsoft Teams" },
                    new[] { "LocalCache", "TempState" },
                    new[] { "ms-teams" }),

                new SoftwareCacheRule(
                    "Slack",
                    Path.Combine(roamingAppData, "Slack"),
                    new[] { "Slack" },
                    new[] { "Cache", "GPUCache", "Code Cache", "logs" },
                    new[] { "slack" }),

                new SoftwareCacheRule(
                    "Visual Studio Code",
                    Path.Combine(roamingAppData, "Code"),
                    new[] { "Visual Studio Code" },
                    new[] { "Cache", "CachedData", "GPUCache", "logs" },
                    new[] { "Code" }),

                new SoftwareCacheRule(
                    "Discord",
                    Path.Combine(roamingAppData, "discord"),
                    new[] { "Discord" },
                    new[] { "Cache", "GPUCache", "Code Cache" },
                    new[] { "Discord" }),

                new SoftwareCacheRule(
                    "Google Chrome",
                    Path.Combine(localAppData, "Google", "Chrome", "User Data", "Default"),
                    new[] { "Google Chrome" },
                    new[] { "Cache", "Code Cache", "GPUCache" },
                    new[] { "chrome" }),

                new SoftwareCacheRule(
                    "Microsoft Edge",
                    Path.Combine(localAppData, "Microsoft", "Edge", "User Data", "Default"),
                    new[] { "Microsoft Edge" },
                    new[] { "Cache", "Code Cache", "GPUCache" },
                    new[] { "msedge" }),

                new SoftwareCacheRule(
                    "Adobe 媒体缓存",
                    Path.Combine(localAppData, "Adobe", "Common"),
                    new[] { "Adobe" },
                    new[] { "Media Cache", "Media Cache Files" },
                    new[] { "Adobe Premiere Pro", "After Effects", "Adobe Media Encoder" }),
            };

            int discoveredCount = 0;

            foreach (var rule in rules)
            {
                try
                {
                    if (!IsInstalled(installedNames, rule.AppNameKeywords))
                    {
                        log.Report($"[软件缓存] 未检测到 {rule.DisplayName}，跳过。");
                        continue;
                    }

                    if (!Directory.Exists(rule.RootPath))
                    {
                        log.Report($"[软件缓存] {rule.DisplayName}：缓存根目录不存在。");
                        continue;
                    }

                    if ((File.GetAttributes(rule.RootPath) & FileAttributes.ReparsePoint) != 0)
                    {
                        log.Report($"[软件缓存] {rule.DisplayName}：根目录是链接/联接点，跳过。");
                        continue;
                    }

                    foreach (string childDirectory in Directory.EnumerateDirectories(rule.RootPath))
                    {
                        if (discoveredCount >= MaxDiscoveredCacheItems)
                        {
                            log.Report("[软件缓存] 已达到发现上限，停止继续枚举。");
                            break;
                        }

                        string folderName = Path.GetFileName(childDirectory);
                        if (!rule.CacheFolderNames.Any(name =>
                                string.Equals(name, folderName, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        if (!IsUnderBaseDirectory(childDirectory, localAppData) &&
                            !IsUnderBaseDirectory(childDirectory, roamingAppData))
                        {
                            log.Report($"[软件缓存] 拒绝越界路径：{childDirectory}");
                            continue;
                        }

                        if (AddDiscoveredCache(
                                result,
                                childDirectory,
                                $"软件缓存 · {rule.DisplayName}",
                                rule.ProcessNames,
                                processedRoots,
                                log))
                        {
                            discoveredCount++;
                        }
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    result.AccessDenied = true;
                    log.Report($"[软件缓存] 权限不足，跳过 {rule.DisplayName}。");
                }
                catch (Exception ex)
                {
                    log.Report($"[软件缓存] 枚举 {rule.DisplayName} 失败，已跳过：{ex.Message}");
                }
            }

            log.Report($"[软件缓存] 共发现 {discoveredCount} 个可清理缓存目录。");
        }

        /// <summary>
        /// 只读读取已安装软件名称。
        /// 绝不写、删、改任何注册表键。
        /// </summary>
        private static HashSet<string> ReadInstalledAppNames(IProgress<string> log)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string[] uninstallPaths =
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
            };

            // 注意：Registry.LocalMachine / CurrentUser 是共享根键，不能 Dispose。
            RegistryKey[] hives = { Registry.LocalMachine, Registry.CurrentUser };

            foreach (RegistryKey hive in hives)
            {
                foreach (string uninstallPath in uninstallPaths)
                {
                    try
                    {
                        using RegistryKey? uninstallKey = hive.OpenSubKey(uninstallPath, writable: false);
                        if (uninstallKey == null)
                        {
                            continue;
                        }

                        foreach (string subKeyName in uninstallKey.GetSubKeyNames())
                        {
                            try
                            {
                                using RegistryKey? appKey = uninstallKey.OpenSubKey(subKeyName, writable: false);
                                if (appKey?.GetValue("DisplayName") is string displayName &&
                                    !string.IsNullOrWhiteSpace(displayName))
                                {
                                    names.Add(displayName.Trim());
                                }
                            }
                            catch (Exception ex)
                            {
                                log.Report($"[注册表] 跳过 {uninstallPath}\\{subKeyName}：{ex.Message}");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        log.Report($"[注册表] 无法读取 {uninstallPath}：{ex.Message}");
                    }
                }
            }

            log.Report($"[注册表] 只读识别到 {names.Count} 个已安装软件名称。");
            return names;
        }

        private static bool IsInstalled(HashSet<string> installedNames, string[] keywords)
        {
            if (keywords.Length == 0)
            {
                return true;
            }

            foreach (string name in installedNames)
            {
                foreach (string keyword in keywords)
                {
                    if (name.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// 把一个通过规则发现的缓存目录加入结果。
        /// 返回 true 表示成功加入动态白名单。
        /// </summary>
        private bool AddDiscoveredCache(
            ScanResult result,
            string path,
            string category,
            string[] associatedProcessNames,
            HashSet<string> processedRoots,
            IProgress<string> log)
        {
            string normalized;

            try
            {
                normalized = NormalizePath(path);
            }
            catch (Exception ex)
            {
                log.Report($"[软件缓存] 路径无效，跳过：{path}（{ex.Message}）");
                return false;
            }

            if (IsForbiddenSystemPath(normalized))
            {
                log.Report($"[软件缓存] 拒绝受保护路径：{normalized}");
                return false;
            }

            if (processedRoots.Contains(normalized))
            {
                return false;
            }

            if (IsUnderAnyRoot(normalized, processedRoots))
            {
                // 已经被某个静态清理项覆盖，避免重复统计。
                return false;
            }

            try
            {
                var attributes = File.GetAttributes(normalized);
                if ((attributes & FileAttributes.Directory) == 0 ||
                    (attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }
            }
            catch (Exception ex)
            {
                log.Report($"[软件缓存] 无法读取目录属性，跳过：{normalized}（{ex.Message}）");
                return false;
            }

            var (size, fileCount, denied) = MeasureDirectory(normalized, log);

            if (denied)
            {
                result.AccessDenied = true;
            }

            if (fileCount == 0)
            {
                return false;
            }

            processedRoots.Add(normalized);
            _discoveredCacheRoots.Add(normalized);

            result.Items.Add(new CleanItem
            {
                Category = category,
                Path = normalized,
                RootPath = normalized,
                IsDirectory = true,
                SizeBytes = size,
                FileCount = fileCount,
                IsSelected = true,
                IsHighRisk = false,
                IsDiscoveredRoot = true,
                AssociatedProcessNames = associatedProcessNames,
            });

            result.TotalBytes += size;
            log.Report($"[软件缓存] {category}：{fileCount} 个文件，{CleanItem.FormatSize(size)}。");
            return true;
        }

        private static bool IsUnderBaseDirectory(string path, string baseDirectory)
        {
            try
            {
                string normalizedPath = NormalizePath(path);
                string normalizedBase = NormalizePath(baseDirectory);

                return normalizedPath.StartsWith(
                    normalizedBase + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsUnderAnyRoot(string path, HashSet<string> roots)
        {
            foreach (string root in roots)
            {
                if (IsUnderBaseDirectory(path, root))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 运行时硬拦截：
        /// 即使白名单或 UI 数据被误改，也绝不允许触碰 Windows 更新数据库、
        /// System32、WinSxS 或 AppData/ProgramData 根目录。
        /// </summary>
        private static bool IsForbiddenSystemPath(string path)
        {
            try
            {
                string normalized = NormalizePath(path);
                string windowsDir = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
                string localAppData = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
                string roamingAppData = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
                string programData = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));

                if (IsSameOrUnder(normalized, Path.Combine(windowsDir, "SoftwareDistribution")) ||
                    IsSameOrUnder(normalized, Path.Combine(windowsDir, "System32")) ||
                    IsSameOrUnder(normalized, Path.Combine(windowsDir, "WinSxS")))
                {
                    return true;
                }

                return IsSamePath(normalized, windowsDir) ||
                       IsSamePath(normalized, localAppData) ||
                       IsSamePath(normalized, roamingAppData) ||
                       IsSamePath(normalized, programData);
            }
            catch
            {
                // 校验失败一律按受保护路径处理，宁可拒绝清理。
                return true;
            }
        }

        private static bool IsSameOrUnder(string path, string root)
        {
            try
            {
                string normalizedPath = NormalizePath(path);
                string normalizedRoot = NormalizePath(root);

                return string.Equals(normalizedPath, normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                       normalizedPath.StartsWith(
                           normalizedRoot + Path.DirectorySeparatorChar,
                           StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// 递归删除白名单目录内的文件，但保留所有目录结构。
        /// 绝不调用 Directory.Delete，确保 Cache 等目录本身始终存在。
        /// </summary>
        private (bool Success, string ErrorMsg) CleanItemCore(
            CleanItem item,
            IProgress<string> log)
        {
            // 每次清理前重置统计，避免重试时把上一次的释放量重复累加。
            item.FreedBytes = 0;
            item.AccessDenied = false;
            item.LockedFileCount = 0;

            // 运行时硬拦截：SoftwareDistribution / System32 / WinSxS / AppData 根目录等。
            if (IsForbiddenSystemPath(item.Path))
            {
                return (false, "目标属于受保护的系统组件目录，已拒绝清理。");
            }

            // 二次白名单校验：
            // 1. 静态白名单目录必须完全匹配；
            // 2. 动态发现的软件缓存必须存在于本次扫描生成的动态白名单中。
            bool isStaticTarget = IsExactSafeTarget(item.RootPath) &&
                                  IsSamePath(item.Path, item.RootPath);
            bool isDiscoveredTarget = false;

            if (!isStaticTarget && item.IsDiscoveredRoot)
            {
                try
                {
                    isDiscoveredTarget =
                        _discoveredCacheRoots.Contains(NormalizePath(item.Path)) &&
                        IsSamePath(item.Path, item.RootPath);
                }
                catch
                {
                    isDiscoveredTarget = false;
                }
            }

            if (!isStaticTarget && !isDiscoveredTarget)
            {
                return (false, "目标不在本次扫描的安全白名单内，已拒绝操作。");
            }

            if (!Directory.Exists(item.Path))
            {
                return (true, "目录已不存在，无需清理。");
            }

            try
            {
                if ((File.GetAttributes(item.Path) & FileAttributes.ReparsePoint) != 0)
                {
                    return (false, "目标目录是链接/联接点，出于安全考虑拒绝清理。");
                }
            }
            catch (UnauthorizedAccessException)
            {
                item.AccessDenied = true;
                return (false, "没有权限读取目标目录，请以管理员身份运行。");
            }
            catch (Exception ex)
            {
                return (false, $"读取目标目录属性失败：{ex.Message}");
            }

            long freedBytes = 0;
            int deletedFiles = 0;
            int skippedFiles = 0;
            int lockedFiles = 0;
            bool accessDenied = false;

            var pendingDirectories = new Stack<string>();
            pendingDirectories.Push(item.Path);

            while (pendingDirectories.Count > 0)
            {
                string currentDirectory = pendingDirectories.Pop();

                List<string> files;
                try
                {
                    // ToList() 提前物化：EnumerateFiles 是延迟枚举，
                    // 异常可能发生在 foreach 的 MoveNext 中，提前物化可把异常限制在当前 try-catch 内。
                    files = Directory.EnumerateFiles(currentDirectory).ToList();
                }
                catch (UnauthorizedAccessException)
                {
                    accessDenied = true;
                    skippedFiles++;
                    log.Report($"[跳过] 权限不足，无法列出文件：{currentDirectory}");
                    continue;
                }
                catch (IOException ex)
                {
                    skippedFiles++;
                    log.Report($"[跳过] 无法读取目录：{currentDirectory}（{ex.Message}）");
                    continue;
                }
                catch (Exception ex)
                {
                    skippedFiles++;
                    log.Report($"[跳过] 目录读取异常：{currentDirectory}（{ex.Message}）");
                    continue;
                }

                foreach (string filePath in files)
                {
                    if (TryDeleteFile(filePath, log, ref freedBytes, ref accessDenied, ref lockedFiles))
                    {
                        deletedFiles++;
                    }
                    else
                    {
                        skippedFiles++;
                    }
                }

                List<string> subDirectories;
                try
                {
                    subDirectories = Directory.EnumerateDirectories(currentDirectory).ToList();
                }
                catch (UnauthorizedAccessException)
                {
                    accessDenied = true;
                    skippedFiles++;
                    log.Report($"[跳过] 权限不足，无法列出子目录：{currentDirectory}");
                    continue;
                }
                catch (IOException ex)
                {
                    skippedFiles++;
                    log.Report($"[跳过] 无法读取子目录：{currentDirectory}（{ex.Message}）");
                    continue;
                }
                catch (Exception ex)
                {
                    skippedFiles++;
                    log.Report($"[跳过] 子目录读取异常：{currentDirectory}（{ex.Message}）");
                    continue;
                }

                foreach (string subDirectory in subDirectories)
                {
                    try
                    {
                        var attributes = File.GetAttributes(subDirectory);

                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            log.Report($"[跳过] 不跟随链接/联接点：{subDirectory}");
                            continue;
                        }

                        pendingDirectories.Push(subDirectory);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        accessDenied = true;
                        skippedFiles++;
                        log.Report($"[跳过] 权限不足，无法访问子目录：{subDirectory}");
                    }
                    catch (IOException ex)
                    {
                        skippedFiles++;
                        log.Report($"[跳过] 子目录访问失败：{subDirectory}（{ex.Message}）");
                    }
                    catch (Exception ex)
                    {
                        skippedFiles++;
                        log.Report($"[跳过] 子目录访问异常：{subDirectory}（{ex.Message}）");
                    }
                }

                // 关键安全点：这里绝不调用 Directory.Delete(currentDirectory)。
                // 只删文件、保留目录，防止应用因缓存目录缺失而启动崩溃。
            }

            item.FreedBytes = freedBytes;
            item.AccessDenied = accessDenied;
            item.LockedFileCount = lockedFiles;

            if (deletedFiles > 0)
            {
                return (
                    true,
                    skippedFiles > 0
                        ? $"已删除 {deletedFiles} 个文件；{skippedFiles} 个文件或目录因占用/权限被跳过。"
                        : string.Empty);
            }

            if (skippedFiles > 0)
            {
                return (false, "没有文件被删除：全部内容均被占用或权限不足，已安全跳过。");
            }

            return (true, "没有需要删除的文件。");
        }

        /// <summary>
        /// 删除单个文件。
        /// 只使用标准 File.Delete：
        /// - 不修改 ACL / 所有者；
        /// - 不清除只读属性；
        /// - 不注册重启删除；
        /// - 任何 IOException / UnauthorizedAccessException 都只记录并跳过。
        /// </summary>
        private static bool TryDeleteFile(
            string filePath,
            IProgress<string> log,
            ref long freedBytes,
            ref bool accessDenied,
            ref int lockedFiles)
        {
            FileInfo fileInfo;

            try
            {
                fileInfo = new FileInfo(filePath);

                if (!fileInfo.Exists)
                {
                    return true;
                }

                if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    log.Report($"[跳过] 不删除链接文件：{filePath}");
                    return false;
                }

                if (fileInfo.IsReadOnly)
                {
                    // 按安全策略不修改文件属性，只读文件直接跳过。
                    log.Report($"[跳过] 只读文件，按策略不修改属性：{filePath}");
                    return false;
                }
            }
            catch (UnauthorizedAccessException)
            {
                accessDenied = true;
                log.Report($"[跳过] 权限不足，无法读取文件属性：{filePath}");
                return false;
            }
            catch (IOException ex)
            {
                if (IsSharingOrLockViolation(ex))
                {
                    lockedFiles++;
                }

                log.Report($"[跳过] 无法读取文件属性：{filePath}（{ex.Message}）");
                return false;
            }
            catch (Exception ex)
            {
                log.Report($"[跳过] 文件属性读取异常：{filePath}（{ex.Message}）");
                return false;
            }

            long fileLength = 0;
            try
            {
                fileLength = fileInfo.Length;
            }
            catch (IOException)
            {
                // 文件被占用时长度可能读取失败；按 0 记录，但删除仍可尝试。
            }
            catch (UnauthorizedAccessException)
            {
                // 同上，大小统计失败不影响后面的安全删除尝试。
            }

            try
            {
                File.Delete(filePath);
                freedBytes += fileLength;
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                accessDenied = true;
                log.Report($"[跳过] 权限不足，无法删除：{filePath}");
                return false;
            }
            catch (IOException ex)
            {
                if (IsSharingOrLockViolation(ex))
                {
                    lockedFiles++;
                }

                log.Report($"[跳过] 文件被占用，已跳过：{filePath}（{ex.Message}）");
                return false;
            }
            catch (Exception ex)
            {
                log.Report($"[跳过] 删除文件失败：{filePath}（{ex.Message}）");
                return false;
            }
        }

        private static bool IsSharingOrLockViolation(IOException ex)
        {
            // Win32: ERROR_SHARING_VIOLATION = 32, ERROR_LOCK_VIOLATION = 33
            int win32Code = ex.HResult & 0xFFFF;
            return win32Code == 32 || win32Code == 33;
        }

        private static string NormalizePath(string path)
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }

        private static bool IsSamePath(string first, string second)
        {
            try
            {
                return string.Equals(
                    NormalizePath(first),
                    NormalizePath(second),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                // 路径非法视为校验失败，直接拒绝操作。
                return false;
            }
        }

        private static bool IsExactSafeTarget(string path)
        {
            try
            {
                string normalized = NormalizePath(path);

                return SafeTargets.Any(t =>
                    string.Equals(
                        NormalizePath(t.RootPath),
                        normalized,
                        StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 提权辅助。
    /// 只用于通过 UAC 重启当前程序，不修改任何安全策略、ACL 或所有者。
    /// </summary>
    public static class ElevationService
    {
        /// <summary>当前进程是否以管理员身份运行。</summary>
        public static bool IsElevated
        {
            get
            {
                try
                {
                    using var identity = WindowsIdentity.GetCurrent();
                    var principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// 当前进程是否具有 MSIX 包标识。
        /// 打包应用不能直接以同一包标识自我提权。
        /// </summary>
        public static bool IsPackaged
        {
            get
            {
                try
                {
                    _ = Windows.ApplicationModel.Package.Current;
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// 通过 UAC 重启当前 exe。
        /// 返回 true 表示已启动新进程；false 表示用户取消或启动失败。
        /// </summary>
        public static bool TryRestartElevated()
        {
            try
            {
                string? executablePath = Environment.ProcessPath;

                if (string.IsNullOrWhiteSpace(executablePath))
                {
                    return false;
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = executablePath,
                    UseShellExecute = true,
                    Verb = "runas",
                };

                Process.Start(startInfo);
                return true;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // 用户在 UAC 对话框中点击“否”。
                return false;
            }
            catch
            {
                return false;
            }
        }
    }
}
