using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using DeepCleaner.Models;
using DeepCleaner.Services;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DeepCleaner
{
    /// <summary>
    /// 主窗口：Code-Behind + 简单 MVVM 变体。
    ///
    /// 职责边界：
    /// 1. 扫描/清理耗时操作全部由 CleanerService 中的 Task.Run 执行；
    /// 2. 本类只在 UI 线程更新 ObservableCollection 和控件状态；
    /// 3. 后台日志通过 DispatcherQueue.TryEnqueue 安全写回 UI。
    /// </summary>
    public sealed partial class MainWindow : Window
    {
        private readonly CleanerService _cleanerService = new();

        /// <summary>防止扫描和清理重入。</summary>
        private bool _isBusy;

        /// <summary>
        /// 批量修改勾选状态时，抑制“全选”表头重复刷新。
        /// </summary>
        private bool _isBulkSelecting;

        /// <summary>背景材质是否已经初始化完成，避免初始化期间的事件重入。</summary>
        private bool _isBackdropReady;

        /// <summary>程序内部切换背景材质下拉框时，抑制 SelectionChanged。</summary>
        private bool _suppressBackdropSelection;

        /// <summary>确保启动时只自动弹出一次提权询问。</summary>
        private bool _elevationPromptShown;

        /// <summary>
        /// 绑定到 ListView 的清理项集合。
        /// ObservableCollection 会自动通知列表刷新。
        /// 此集合只允许在 UI 线程修改。
        /// </summary>
        public ObservableCollection<CleanItem> Items { get; } = new();

        public MainWindow()
        {
            InitializeComponent();
            Title = "DeepCleaner · 安全深度清理";

            // 自定义标题栏：内容延伸到标题栏，SystemBackdrop 才能覆盖整个窗口。
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);

            try
            {
                var titleBar = AppWindow.TitleBar;
                var transparent = Color.FromArgb(0, 0, 0, 0);

                // 避免系统默认应用图标与标题栏中的自定义圆角图标重复。
                titleBar.IconShowOptions = IconShowOptions.HideIconAndSystemMenu;

                titleBar.ButtonBackgroundColor = transparent;
                titleBar.ButtonInactiveBackgroundColor = transparent;
                titleBar.ButtonHoverBackgroundColor = Color.FromArgb(36, 255, 255, 255);
                titleBar.ButtonPressedBackgroundColor = Color.FromArgb(60, 255, 255, 255);
            }
            catch (Exception ex)
            {
                // 标题栏颜色属于视觉细节，失败不影响主程序。
                System.Diagnostics.Debug.WriteLine($"标题栏材质配置失败：{ex.Message}");
            }

            // 初始化背景材质：
            // Windows 10 不支持云母时，默认切到亚克力，保证显示与实际一致。
            _isBackdropReady = false;
            try
            {
                if (!MicaController.IsSupported() && DesktopAcrylicController.IsSupported())
                {
                    BackdropComboBox.SelectedIndex = 1;
                }
            }
            catch (Exception ex)
            {
                // 材质能力探测失败不影响主功能。
                System.Diagnostics.Debug.WriteLine($"背景材质探测失败：{ex.Message}");
            }
            _isBackdropReady = true;
            ApplyBackdrop(GetSelectedBackdropTag());

            // 设置初始窗口尺寸。
            // 某些远程桌面或特殊显卡驱动下可能失败；失败不影响核心功能，因此捕获并忽略。
            try
            {
                AppWindow.Resize(new Windows.Graphics.SizeInt32(1320, 820));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"调整窗口尺寸失败：{ex.Message}");
            }

            // 窗口加载完成后自动询问是否以管理员身份重启。
            RootGrid.Loaded += RootGrid_Loaded;

            AppendLog("DeepCleaner 已启动。");
            AppendLog("安全策略：不抢权限、不停服务、不删除 SoftwareDistribution、不删除缓存目录本身。");
            AppendLog("提示：遇到文件占用或权限不足时会自动跳过并记录，不会中断程序。");
        }

        private async void RootGrid_Loaded(object sender, RoutedEventArgs e)
        {
            RootGrid.Loaded -= RootGrid_Loaded;

            if (_elevationPromptShown)
            {
                return;
            }

            _elevationPromptShown = true;
            await PromptForElevationAsync();
        }

        /// <summary>
        /// 启动后自动提示提权。
        /// - 非打包 exe：可通过 UAC 自动重启为管理员进程；
        /// - MSIX 打包应用：Windows 不允许同一打包应用直接自我提权，只能提示用户从管理员 VS 启动。
        /// </summary>
        private async Task PromptForElevationAsync()
        {
            if (ElevationService.IsElevated)
            {
                AppendLog("当前已以管理员权限运行。");
                return;
            }

            if (ElevationService.IsPackaged)
            {
                StatusText.Text = "普通权限运行";
                AdminInfoBar.IsOpen = true;
                AdminInfoBar.Title = "需管理员权限";
                AdminInfoBar.Message = "当前是 MSIX 打包应用，Windows 不允许同一打包应用直接自我提权。请以管理员身份启动 Visual Studio，或改用非打包 exe。";
                AppendLog("提示：打包应用无法自我提权；系统目录可能需要管理员权限才能清理。");
                return;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = "需要管理员权限",
                Content = "清理 Windows 更新日志、WER、Windows.old 等系统目录需要管理员权限。\n\n" +
                          "是否以管理员身份重启 DeepCleaner？会弹出 Windows UAC 确认。\n\n" +
                          "只会重启本程序，不会修改系统安全策略。",
                PrimaryButtonText = "以管理员身份重启",
                CloseButtonText = "稍后",
                DefaultButton = ContentDialogButton.Close
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                StatusText.Text = "普通权限运行";
                AppendLog("已选择稍后提权；系统目录可能被跳过。");
                return;
            }

            if (ElevationService.TryRestartElevated())
            {
                AppendLog("已启动管理员进程，正在退出当前实例...");
                Application.Current.Exit();
            }
            else
            {
                StatusText.Text = "自动提权失败 · 请以管理员身份运行";
                AdminInfoBar.IsOpen = true;
                AdminInfoBar.Title = "自动提权失败";
                AdminInfoBar.Message = "UAC 被取消或无法重启。请右键以管理员身份运行 exe，或以管理员身份启动 Visual Studio。";
                AppendLog("自动提权失败或被取消，程序将继续以普通权限运行。");
            }
        }

        // ================================================================
        // 扫描
        // ================================================================

        private async void ScanButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await ScanAsync();
            }
            catch (Exception ex)
            {
                // async void 事件处理器最外层兜底：任何异常都不能让进程崩溃。
                StatusText.Text = "扫描发生异常，已安全停止";
                AppendLog($"[异常] 扫描中止：{ex.Message}");
                SetBusy(false);
            }
        }

        /// <summary>
        /// 执行扫描：
        /// - 清空上一次结果；
        /// - 调用 CleanerService.ScanAsync（内部 Task.Run）；
        /// - 回到 UI 线程填充 ListView；
        /// - 根据权限结果更新状态栏与 InfoBar。
        /// </summary>
        private async Task ScanAsync()
        {
            if (_isBusy)
            {
                return;
            }

            SetBusy(true, "正在扫描...");
            AdminInfoBar.IsOpen = false;
            SummaryText.Text = "正在扫描硬编码白名单目录，请稍候...";
            AppendLog("========== 开始安全扫描 ==========");

            // 清空旧结果。
            Items.Clear();
            SelectAllCheckBox.IsChecked = false;

            try
            {
                // ScanAsync 内部使用 Task.Run，不会阻塞 UI 线程。
                // 日志通过 UiProgress 回调，AppendLog 负责 DispatcherQueue 切换。
                var result = await _cleanerService.ScanAsync(new UiProgress(AppendLog));

                // await 后已回到 UI 线程，可以安全修改 Items。
                _isBulkSelecting = true;
                try
                {
                    foreach (var item in result.Items.OrderByDescending(i => i.SizeBytes))
                    {
                        item.PropertyChanged += Item_PropertyChanged;
                        Items.Add(item);
                    }
                }
                finally
                {
                    _isBulkSelecting = false;
                }

                SummaryText.Text = result.Items.Count == 0
                    ? "未发现可安全清理的内容。"
                    : $"共发现 {result.Items.Count} 个可清理位置，合计 {CleanItem.FormatSize(result.TotalBytes)}。";

                if (result.AccessDenied)
                {
                    // 扫描遇到权限不足：只提示，不尝试提权。
                    StatusText.Text = "扫描完成 · 需管理员权限";
                    AdminInfoBar.IsOpen = true;
                    AppendLog("提示：部分目录因权限不足被跳过。请以管理员身份运行后重试（程序不会自行提权）。");
                }
                else
                {
                    StatusText.Text = "扫描完成";
                }

                AppendLog($"扫描结束：{result.Items.Count} 项，合计 {CleanItem.FormatSize(result.TotalBytes)}。");
                UpdateSelectAllState();
            }
            catch (Exception ex)
            {
                StatusText.Text = "扫描失败，已安全停止";
                SummaryText.Text = "扫描失败，详情见日志。";
                AppendLog($"[异常] 扫描失败：{ex.Message}");
            }
            finally
            {
                _isBulkSelecting = false;
                SetBusy(false);
                UpdateSelectAllState();
            }
        }

        // ================================================================
        // 清理
        // ================================================================

        private async void CleanButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await CleanSelectedAsync();
            }
            catch (Exception ex)
            {
                StatusText.Text = "清理发生异常，已安全停止";
                AppendLog($"[异常] 清理中止：{ex.Message}");
                SetBusy(false);
            }
        }

        /// <summary>
        /// 清理用户勾选的项：
        /// - 弹出 ContentDialog 二次确认；
        /// - 逐项调用 CleanerService.CleanItemAsync；
        /// - 成功后从列表移除，失败则保留并记录原因；
        /// - 汇总释放空间与失败数量。
        /// </summary>
        private async void WinSxSButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await RunWinSxSCleanupAsync();
            }
            catch (Exception ex)
            {
                StatusText.Text = "WinSxS 清理异常";
                AppendLog($"[异常] WinSxS 清理中止：{ex.Message}");
                SetBusy(false);
            }
        }

        /// <summary>
        /// 使用微软官方 DISM 清理 WinSxS 中被取代的过期组件。
        /// 不直接删除 WinSxS 文件，不使用 /ResetBase。
        /// </summary>
        private async Task RunWinSxSCleanupAsync()
        {
            if (_isBusy)
            {
                return;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = NavView.XamlRoot,
                Title = "WinSxS 组件存储清理",
                Content = "将调用微软官方 DISM：\n\n" +
                          "Dism.exe /Online /Cleanup-Image /StartComponentCleanup\n\n" +
                          "只清理被取代的过期组件；不直接删除 WinSxS 文件；" +
                          "不使用 /ResetBase，仍可卸载已安装更新；" +
                          "不停止系统服务、不修改 ACL。\n\n" +
                          "需要管理员权限，可能需要较长时间。是否继续？",
                PrimaryButtonText = "开始清理",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                AppendLog("用户取消了 WinSxS 组件清理。");
                return;
            }

            SetBusy(true, "正在执行 WinSxS 组件清理...");
            SummaryText.Text = "正在使用微软 DISM 清理过期组件，可能需要较长时间...";
            AppendLog("========== 开始 WinSxS 组件清理 ==========");

            try
            {
                var (success, message) = await _cleanerService.RunDismComponentCleanupAsync(
                    new UiProgress(AppendLog));

                StatusText.Text = success ? "WinSxS 清理完成" : "WinSxS 清理未完成";
                SummaryText.Text = message;
                AppendLog(success ? $"[DISM] {message}" : $"[DISM] 未完成：{message}");
            }
            catch (Exception ex)
            {
                StatusText.Text = "WinSxS 清理失败";
                SummaryText.Text = "WinSxS 清理失败，详情见日志。";
                AppendLog($"[异常] WinSxS 清理失败：{ex.Message}");
            }
            finally
            {
                SetBusy(false);
            }
        }

        private async Task CleanSelectedAsync()
        {
            if (_isBusy)
            {
                return;
            }

            var selected = Items.Where(i => i.IsSelected == true).ToList();

            if (selected.Count == 0)
            {
                StatusText.Text = "请先勾选要清理的项目";
                AppendLog("未勾选任何项目，已取消清理。");
                return;
            }

            long estimatedBytes = selected.Sum(i => i.SizeBytes);

            // 高风险项默认不勾选；如果用户主动勾选，在确认框中再次明确警告。
            var highRiskCategories = selected
                .Where(i => i.IsHighRisk)
                .Select(i => i.Category)
                .Distinct()
                .ToList();

            string highRiskWarning = highRiskCategories.Count == 0
                ? string.Empty
                : $"\n\n高风险提示：{string.Join("、", highRiskCategories)}。" +
                  "删除后可能无法回滚到旧版 Windows，请确认你不再需要回滚功能。";

            var dialog = new ContentDialog
            {
                XamlRoot = NavView.XamlRoot,
                Title = "确认清理",
                Content = $"即将清理 {selected.Count} 个白名单位置，预计可释放 {CleanItem.FormatSize(estimatedBytes)}。\n\n" +
                          "只会删除文件并保留目录结构；被占用或权限不足的文件将自动跳过。" +
                          "不会停止系统服务、不会修改 ACL/所有者、不会删除 Windows Update 组件。" +
                          highRiskWarning,
                PrimaryButtonText = "开始清理",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };

            if (highRiskCategories.Count > 0)
            {
                AppendLog($"[警告] 本次包含高风险清理项：{string.Join("、", highRiskCategories)}。");
            }

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                AppendLog("用户取消了本次清理。");
                return;
            }

            SetBusy(true, "正在清理...");
            AppendLog("========== 开始清理 ==========");

            long freedTotal = 0;
            int successCount = 0;
            int failedCount = 0;
            bool accessDenied = false;

            try
            {
                foreach (var item in selected)
                {
                    StatusText.Text = $"正在清理：{item.Category}...";
                    AppendLog($"→ {item.Category}：{item.Path}");

                    // CleanerService 内部 Task.Run，返回严格为 (bool success, string errorMsg)。
                    var (success, errorMsg) = await _cleanerService.CleanItemAsync(
                        item,
                        new UiProgress(AppendLog));

                    long freedForItem = item.FreedBytes;
                    bool deniedForItem = item.AccessDenied;

                    // 如果缓存被已知软件进程占用，先询问用户，再尝试正常关闭并重试。
                    if (item.LockedFileCount > 0 &&
                        (item.AssociatedProcessNames?.Length ?? 0) > 0)
                    {
                        if (await AskCloseLockingProcessesAsync(item))
                        {
                            var (retrySuccess, retryErrorMsg) = await _cleanerService.CleanItemAsync(
                                item,
                                new UiProgress(AppendLog));

                            success = retrySuccess;
                            errorMsg = retryErrorMsg;
                            freedForItem += item.FreedBytes;
                            deniedForItem |= item.AccessDenied;
                        }
                    }

                    freedTotal += freedForItem;
                    accessDenied |= deniedForItem;

                    if (success)
                    {
                        successCount++;

                        if (!string.IsNullOrWhiteSpace(errorMsg))
                        {
                            // 部分文件被占用/权限不足时仍算完成，但把警告写入日志。
                            AppendLog($"[提示] {item.Category}：{errorMsg}");
                        }

                        item.PropertyChanged -= Item_PropertyChanged;
                        Items.Remove(item);
                        UpdateSelectAllState();
                    }
                    else
                    {
                        failedCount++;
                        AppendLog($"[失败] {item.Category}：{errorMsg}");
                    }
                }

                SummaryText.Text = $"本次已释放 {CleanItem.FormatSize(freedTotal)}，成功 {successCount} 项" +
                                   (failedCount > 0 ? $"，{failedCount} 项已安全跳过" : "") + "。";

                if (accessDenied)
                {
                    StatusText.Text = "清理完成 · 需管理员权限";
                    AdminInfoBar.IsOpen = true;
                    AppendLog("提示：部分文件因权限不足未删除。请以管理员身份运行后重试（程序不会自行提权）。");
                }
                else
                {
                    StatusText.Text = "清理完成";
                }

                AppendLog($"清理结束：释放 {CleanItem.FormatSize(freedTotal)}。");
            }
            catch (Exception ex)
            {
                StatusText.Text = "清理失败，已安全停止";
                AppendLog($"[异常] 清理失败：{ex.Message}");
            }
            finally
            {
                SetBusy(false);
            }
        }

        // ================================================================
        // 勾选与 UI 状态
        // ================================================================

        /// <summary>
        /// 清理遇到文件占用时，询问用户是否正常关闭关联软件并重试。
        /// 只调用 CloseMainWindow，不强制 Kill，不关闭系统关键进程。
        /// </summary>
        private async Task<bool> AskCloseLockingProcessesAsync(CleanItem item)
        {
            if (item.LockedFileCount <= 0 ||
                (item.AssociatedProcessNames?.Length ?? 0) == 0)
            {
                return false;
            }

            string processList = string.Join("、", item.AssociatedProcessNames!);

            var dialog = new ContentDialog
            {
                XamlRoot = NavView.XamlRoot,
                Title = "缓存文件被占用",
                Content = $"清理“{item.Category}”时有 {item.LockedFileCount} 个文件被占用。\n\n" +
                          $"可以尝试正常关闭：{processList}\n\n" +
                          "只会发送正常关闭请求，不会强制结束进程；未保存的数据可能丢失。",
                PrimaryButtonText = "关闭并重试",
                CloseButtonText = "跳过",
                DefaultButton = ContentDialogButton.Close
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return false;
            }

            int closed = await Task.Run(() =>
                _cleanerService.TryCloseAssociatedProcesses(item, new UiProgress(AppendLog)));

            if (closed == 0)
            {
                AppendLog("没有程序被正常关闭，未重试清理。");
                return false;
            }

            // 给进程退出和文件句柄释放留一点时间。
            await Task.Delay(1200);
            return true;
        }

        private void SelectAllCheckBox_Click(object sender, RoutedEventArgs e)
        {
            bool selectAll = SelectAllCheckBox.IsChecked == true;

            _isBulkSelecting = true;
            try
            {
                foreach (var item in Items)
                {
                    item.IsSelected = selectAll;
                }
            }
            finally
            {
                _isBulkSelecting = false;
            }

            UpdateSelectAllState();
        }

        private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_isBulkSelecting)
            {
                return;
            }

            if (e.PropertyName == nameof(CleanItem.IsSelected))
            {
                UpdateSelectAllState();
            }
        }

        /// <summary>
        /// 同步表头“全选”复选框。
        /// 程序化设置 IsChecked 不会触发 Click，因此不会递归。
        /// </summary>
        private void UpdateSelectAllState()
        {
            SelectAllCheckBox.IsChecked = Items.Count > 0 && Items.All(i => i.IsSelected == true);
        }

        /// <summary>
        /// 切换忙碌状态，禁用扫描、清理、全选和列表交互，避免并发操作。
        /// </summary>
        private void SetBusy(bool busy, string? status = null)
        {
            _isBusy = busy;
            BusyRing.IsActive = busy;
            ScanButton.IsEnabled = !busy;
            CleanButton.IsEnabled = !busy;
            WinSxSButton.IsEnabled = !busy;
            SelectAllCheckBox.IsEnabled = !busy;
            CleanListView.IsEnabled = !busy;

            if (!string.IsNullOrWhiteSpace(status))
            {
                StatusText.Text = status;
            }
        }

        // ================================================================
        // 背景材质：云母 / 亚克力 / 模糊
        // ================================================================

        private void BackdropComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isBackdropReady || _suppressBackdropSelection)
            {
                return;
            }

            ApplyBackdrop(GetSelectedBackdropTag());
        }

        private string GetSelectedBackdropTag()
        {
            return (BackdropComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "mica";
        }

        /// <summary>
        /// 应用窗口背景材质。
        /// Windows 10 不支持云母时自动回退亚克力；模糊材质使用自定义 Acrylic 控制器。
        /// </summary>
        private void ApplyBackdrop(string tag)
        {
            if (!_isBackdropReady)
            {
                return;
            }

            try
            {
                SystemBackdrop = null;

                switch (tag)
                {
                    case "mica":
                        if (MicaController.IsSupported())
                        {
                            SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
                            AppendLog("背景材质：云母 (Mica)。");
                        }
                        else if (DesktopAcrylicController.IsSupported())
                        {
                            // 系统不支持云母，自动切换到亚克力，并同步下拉框显示。
                            _suppressBackdropSelection = true;
                            try
                            {
                                BackdropComboBox.SelectedIndex = 1;
                            }
                            finally
                            {
                                _suppressBackdropSelection = false;
                            }

                            SystemBackdrop = new TranslucentAcrylicBackdrop(0.06f, 0.55f);
                            AppendLog("当前系统不支持云母，已自动回退为高透亚克力。");
                        }
                        else
                        {
                            AppendLog("当前系统不支持云母或亚克力，保持默认背景。");
                        }
                        break;

                    case "acrylic":
                        if (DesktopAcrylicController.IsSupported())
                        {
                            SystemBackdrop = new TranslucentAcrylicBackdrop(0.05f, 0.52f);
                            AppendLog("背景材质：高透亚克力 (Acrylic)。");
                        }
                        else
                        {
                            AppendLog("当前系统不支持亚克力，保持默认背景。");
                        }
                        break;

                    case "blur":
                        if (DesktopAcrylicController.IsSupported())
                        {
                            SystemBackdrop = new TranslucentAcrylicBackdrop(0.02f, 0.35f);
                            AppendLog("背景材质：高透模糊 (Blur)。");
                        }
                        else
                        {
                            AppendLog("当前系统不支持模糊材质，保持默认背景。");
                        }
                        break;

                    default:
                        AppendLog($"未知背景材质：{tag}");
                        break;
                }
            }
            catch (Exception ex)
            {
                // 背景材质属于视觉效果，失败时绝不能让主程序崩溃。
                SystemBackdrop = null;
                AppendLog($"[背景材质] 应用失败，已回退默认背景：{ex.Message}");
            }
        }

        /// <summary>
        /// 线程安全追加日志。
        /// 后台线程调用时通过 DispatcherQueue.TryEnqueue 切回 UI 线程，不阻塞工作线程。
        /// </summary>
        private void AppendLog(string message)
        {
            if (!DispatcherQueue.HasThreadAccess)
            {
                DispatcherQueue.TryEnqueue(() => AppendLog(message));
                return;
            }

            LogBox.Text += $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";
            LogBox.SelectionStart = LogBox.Text.Length;
        }

        /// <summary>
        /// 自定义高透亚克力背景。
        /// 通过降低 TintOpacity / LuminosityOpacity，让窗口本体更通透。
        /// </summary>
        private sealed class TranslucentAcrylicBackdrop : SystemBackdrop
        {
            private readonly float _tintOpacity;
            private readonly float _luminosityOpacity;
            private DesktopAcrylicController? _controller;

            public TranslucentAcrylicBackdrop(float tintOpacity, float luminosityOpacity)
            {
                _tintOpacity = tintOpacity;
                _luminosityOpacity = luminosityOpacity;
            }

            protected override void OnTargetConnected(
                ICompositionSupportsSystemBackdrop connectedTarget,
                XamlRoot xamlRoot)
            {
                base.OnTargetConnected(connectedTarget, xamlRoot);

                _controller = new DesktopAcrylicController
                {
                    TintColor = Color.FromArgb(255, 20, 20, 24),
                    TintOpacity = _tintOpacity,
                    LuminosityOpacity = _luminosityOpacity,
                    FallbackColor = Color.FromArgb(255, 20, 20, 24)
                };

                _controller.AddSystemBackdropTarget(connectedTarget);
                _controller.SetSystemBackdropConfiguration(
                    GetDefaultSystemBackdropConfiguration(connectedTarget, xamlRoot));
            }

            protected override void OnTargetDisconnected(
                ICompositionSupportsSystemBackdrop disconnectedTarget)
            {
                if (_controller != null)
                {
                    _controller.RemoveSystemBackdropTarget(disconnectedTarget);
                    _controller.Dispose();
                    _controller = null;
                }

                base.OnTargetDisconnected(disconnectedTarget);
            }
        }

        /// <summary>
        /// 把同步日志回调适配为 IProgress&lt;string&gt;。
        /// 真正的线程切换由 AppendLog 内部的 DispatcherQueue 完成。
        /// </summary>
        private sealed class UiProgress : IProgress<string>
        {
            private readonly Action<string> _append;

            public UiProgress(Action<string> append)
            {
                _append = append;
            }

            public void Report(string value)
            {
                _append(value);
            }
        }
    }
}
