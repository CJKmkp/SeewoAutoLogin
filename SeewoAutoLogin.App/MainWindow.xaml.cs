using Microsoft.Win32;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;

namespace SeewoAutoLogin.App
{
    public partial class MainWindow : Window
    {
        private readonly StandaloneRuntime _runtime = new StandaloneRuntime();
        private CancellationTokenSource _qrCancellation;
        private bool _initializing = true;
        private bool _closing;

        public MainWindow()
        {
            InitializeComponent();
            _runtime.LogMessage += AppendLog;
            _runtime.AccountsChanged += RefreshAccounts;
            _runtime.Qr.StateChanged += Qr_StateChanged;
            _runtime.Start();
            RefreshAccounts();
            GatewayStatus.Text = _runtime.GatewayRunning ? $"SSO 网关运行中 · 127.0.0.1:{_runtime.GatewayPort}" : "SSO 网关未启动（端口可能被占用）";
            BlockAgentCheck.IsChecked = _runtime.Config.BlockEasiAgentStartup;
            TakeoverCheck.IsChecked = _runtime.Config.TakeOverLoginQr;
            RotationCheck.IsChecked = _runtime.Config.UserListRotationEnabled;
            _initializing = false;
        }

        private async void Login_Click(object sender, RoutedEventArgs e)
        {
            var username = UsernameBox.Text.Trim();
            var password = PasswordBox.Password;
            if (username.Length == 0 || password.Length == 0) { LoginStatus.Text = "请输入账号和密码。"; return; }
            LoginButton.IsEnabled = false;
            LoginStatus.Text = "正在登录希沃账号中心…";
            try
            {
                var result = await _runtime.LoginAsync(username, password, DisplayNameBox.Text.Trim(), CancellationToken.None);
                LoginStatus.Text = result.Success ? "登录成功，账号已保存。" : "登录失败：" + result.ErrorMessage;
                if (result.Success) PasswordBox.Clear();
            }
            catch (Exception ex) { LoginStatus.Text = "登录失败：" + ex.Message; }
            finally { LoginButton.IsEnabled = true; }
        }

        private async void QrStart_Click(object sender, RoutedEventArgs e)
        {
            _qrCancellation?.Cancel();
            _qrCancellation?.Dispose();
            _qrCancellation = new CancellationTokenSource();
            QrImage.Source = null;
            QrStartButton.IsEnabled = false;
            try
            {
                var outcome = await _runtime.Qr.StartAsync(_qrCancellation.Token);
                if (outcome != null && !_qrCancellation.IsCancellationRequested)
                {
                    _runtime.AddQrAccount(outcome);
                    QrStatus.Text = "扫码登录成功，账号已保存。";
                }
            }
            finally
            {
                QrStartButton.IsEnabled = true;
            }
        }

        private void QrCancel_Click(object sender, RoutedEventArgs e)
        {
            _qrCancellation?.Cancel();
            _runtime.Qr.Cancel();
        }

        private void Qr_StateChanged(object sender, QrLoginStateChangedEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                QrStatus.Text = e.State.ToString() + (string.IsNullOrWhiteSpace(e.Message) ? "" : "：" + e.Message);
                if (e.Session?.ImageBytes?.Length > 0)
                {
                    using (var stream = new MemoryStream(e.Session.ImageBytes))
                    {
                        var bitmap = new BitmapImage();
                        bitmap.BeginInit();
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.StreamSource = stream;
                        bitmap.EndInit();
                        bitmap.Freeze();
                        QrImage.Source = bitmap;
                    }
                }
            }));
        }

        private void RefreshAccounts()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                AccountsList.ItemsSource = null;
                AccountsList.ItemsSource = _runtime.Config.Accounts.ToList();
                AccountsList.SelectedItem = _runtime.Config.Accounts.FirstOrDefault(a => a.Id == _runtime.Config.ActiveAccountId);
            }));
        }

        private void AccountsList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (AccountsList.SelectedItem is SeewoAccount account && account.Id != _runtime.Config.ActiveAccountId)
                _runtime.SetActiveAccount(account.Id);
        }

        private void RemoveAccount_Click(object sender, RoutedEventArgs e)
        {
            if (AccountsList.SelectedItem is not SeewoAccount account) return;
            if (MessageBox.Show($"确定删除账号“{account.DisplayName}”吗？", "删除账号", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            _runtime.RemoveAccount(account.Id);
        }

        private void BlockAgent_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            var error = _runtime.SetBlockEasiAgent(BlockAgentCheck.IsChecked == true);
            if (error.Length != 0) { MessageBox.Show(error, "设置失败", MessageBoxButton.OK, MessageBoxImage.Warning); _initializing = true; BlockAgentCheck.IsChecked = _runtime.Config.BlockEasiAgentStartup; _initializing = false; }
        }

        private void Takeover_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            var error = _runtime.SetTakeOverQr(TakeoverCheck.IsChecked == true);
            if (error.Length != 0) { MessageBox.Show(error, "设置失败", MessageBoxButton.OK, MessageBoxImage.Warning); _initializing = true; TakeoverCheck.IsChecked = _runtime.Config.TakeOverLoginQr; _initializing = false; }
        }

        private void Rotation_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            _runtime.Config.UserListRotationEnabled = RotationCheck.IsChecked == true;
            _runtime.SaveSettings();
        }

        private void ImportConfig_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Title = "选择现有插件 config.json", Filter = "JSON 或加密配置|config.json;*.json|所有文件|*.*" };
            if (dialog.ShowDialog(this) != true) return;
            try { _runtime.ImportConfig(dialog.FileName); BlockAgentCheck.IsChecked = _runtime.Config.BlockEasiAgentStartup; TakeoverCheck.IsChecked = _runtime.Config.TakeOverLoginQr; RotationCheck.IsChecked = _runtime.Config.UserListRotationEnabled; }
            catch (Exception ex) { MessageBox.Show("导入失败：" + ex.Message, "导入配置", MessageBoxButton.OK, MessageBoxImage.Error); }
        }

        private void AppendLog(string message)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
                LogBox.ScrollToEnd();
            }));
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_closing) return;
            _closing = true;
            _qrCancellation?.Cancel();
            _runtime.Dispose();
        }
    }
}