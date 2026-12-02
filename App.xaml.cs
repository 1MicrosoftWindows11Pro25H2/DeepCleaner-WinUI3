using Microsoft.UI.Xaml;

namespace DeepCleaner
{
    /// <summary>
    /// 应用入口。
    ///
    /// 这里不设置全局异常“吞掉”逻辑：
    /// 文件访问异常必须在 CleanerService 内部就地捕获并跳过，
    /// 这样即使某个文件被占用或权限不足，整个程序也不会崩溃。
    /// </summary>
    public partial class App : Application
    {
        // 保存主窗口引用，避免窗口被垃圾回收。
        private Window? _mainWindow;

        public App()
        {
            InitializeComponent();
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            _mainWindow = new MainWindow();
            _mainWindow.Activate();
        }
    }
}
