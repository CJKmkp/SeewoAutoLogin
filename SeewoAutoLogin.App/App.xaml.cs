using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;

namespace SeewoAutoLogin.App
{
    public partial class App : Application
    {
        private Mutex _instanceMutex;
        private bool _ownsMutex;

        protected override void OnStartup(StartupEventArgs e)
        {
            _instanceMutex = new Mutex(true, @"Local\\SeewoAutoLogin.Desktop", out _ownsMutex);
            if (!_ownsMutex)
            {
                MessageBox.Show("希沃自动登录已经在运行。", "希沃自动登录", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }

            base.OnStartup(e);
            var startSilently = Array.Exists(e.Args, arg =>
                string.Equals(arg, "--silent", StringComparison.OrdinalIgnoreCase));
            var window = new MainWindow(startSilently);
            MainWindow = window;
            window.Show();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_ownsMutex) _instanceMutex?.ReleaseMutex();
            _instanceMutex?.Dispose();
            base.OnExit(e);
        }
    }

    internal static class StartupRegistration
    {
        private const string RunKeyPath = @"Software\\Microsoft\\Windows\\CurrentVersion\\Run";
        private const string ValueName = "SeewoAutoLogin";

        public static bool IsEnabled()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                return !string.IsNullOrWhiteSpace(key?.GetValue(ValueName) as string);
        }

        public static bool IsSilent()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
            {
                var command = key?.GetValue(ValueName) as string;
                return !string.IsNullOrWhiteSpace(command) &&
                    command.IndexOf("--silent", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }

        public static void SetEnabled(bool enabled, bool silent)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, true))
            {
                if (key == null) throw new InvalidOperationException("无法打开当前用户启动项注册表。");
                if (!enabled)
                {
                    key.DeleteValue(ValueName, false);
                    return;
                }

                var executablePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(executablePath))
                    executablePath = Process.GetCurrentProcess().MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(executablePath))
                    throw new InvalidOperationException("无法确定应用程序路径。");

                key.SetValue(ValueName, "\"" + executablePath + "\"" + (silent ? " --silent" : ""));
            }
        }
    }
}
