using System;
using System.Threading;
using System.Windows;

namespace SeewoAutoLogin.App
{
    public partial class App : Application
    {
        private Mutex _instanceMutex;

        protected override void OnStartup(StartupEventArgs e)
        {
            _instanceMutex = new Mutex(true, @"Local\SeewoAutoLogin.Desktop", out var createdNew);
            if (!createdNew)
            {
                MessageBox.Show("希沃自动登录已经在运行。", "希沃自动登录", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
            base.OnStartup(e);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _instanceMutex?.ReleaseMutex();
            _instanceMutex?.Dispose();
            base.OnExit(e);
        }
    }
}