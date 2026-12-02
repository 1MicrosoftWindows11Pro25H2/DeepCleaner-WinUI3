using Microsoft.Windows.ApplicationModel.DynamicDependency;
using System;
using System.Runtime.InteropServices;

namespace DeepCleaner
{
    public static class Program
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

        [STAThread]
        static void Main(string[] args)
        {
            // 尝试初始化 Windows App SDK
            if (!Bootstrap.TryInitialize(0x00010007, out int hresult))
            {
                MessageBoxW(IntPtr.Zero, $"Windows App SDK 初始化失败！\n错误代码: 0x{hresult:X8}", "启动失败", 0x10); // 0x10 = Error Icon
                return;
            }

            try
            {
                global::Microsoft.UI.Xaml.Application.Start((p) =>
                {
                    var context = new global::Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(
                        global::Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
                    global::System.Threading.SynchronizationContext.SetSynchronizationContext(context);
                    new App();
                });
            }
            catch (Exception ex)
            {
                MessageBoxW(IntPtr.Zero, $"程序发生异常！\n{ex.Message}\n\n{ex.StackTrace}", "崩溃", 0x10);
            }
            finally
            {
                Bootstrap.Shutdown();
            }
        }
    }
}