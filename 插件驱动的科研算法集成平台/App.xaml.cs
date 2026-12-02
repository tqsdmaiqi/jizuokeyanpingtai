using System.Configuration;
using System.Data;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using 插件驱动的科研算法集成平台.Infrastructure;

namespace 插件驱动的科研算法集成平台
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            AppPaths.EnsureDirectories();
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
            base.OnStartup(e);
        }

        private static void WriteCrash(Exception? exception, string source)
        {
            try
            {
                var path = Path.Combine(AppPaths.Temp, "ui-crash.log");
                var text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}";
                File.AppendAllText(path, text);
            }
            catch
            {
                // 崩溃日志本身不能再引发新的崩溃。
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            // 软件退出时兜底：只终止本程序登记过、且启动时间对得上的 Python 进程，
            // 不会误杀其他软件启动的 python.exe。
            try
            {
                PythonProcessRegistry.KillAllOwned();
            }
            catch
            {
                // 退出阶段任何异常都不应阻止进程结束。
            }
            base.OnExit(e);
        }

        private static void SweepOwnedProcesses()
        {
            try
            {
                PythonProcessRegistry.KillAllOwned();
            }
            catch
            {
                // 忽略清理阶段的异常。
            }
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            WriteCrash(e.Exception, "DispatcherUnhandledException");
            SweepOwnedProcesses();
        }

        private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            WriteCrash(e.ExceptionObject as Exception, "AppDomain.UnhandledException");
            SweepOwnedProcesses();
        }

        private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            WriteCrash(e.Exception, "TaskScheduler.UnobservedTaskException");
        }
    }

}
