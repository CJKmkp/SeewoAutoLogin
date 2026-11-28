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
            _instanceMutex = new Mutex(true, @"Local\SeewoAutoLogin.Desktop", out _ownsMutex);
            if (!_ownsMutex)
            {
                MessageBox.Show("希沃自动登录已经在运行。", "希沃自动登录", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
            base.OnStartup(e);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_ownsMutex) _instanceMutex?.ReleaseMutex();
            _instanceMutex?.Dispose();
            base.OnExit(e);
        }
    }
}