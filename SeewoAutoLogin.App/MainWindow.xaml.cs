using Microsoft.Win32;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace SeewoAutoLogin.App
{
    public partial class MainWindow : FluentWindow
    {
        private readonly StandaloneRuntime _runtime = new StandaloneRuntime();
        private CancellationTokenSource _qrCancellation;
        private bool _initializing = true;
        private bool _exitRequested;
        private bool _runtimeDisposed;
        private bool _closeBalloonShown;
        private readonly bool _startHidden;
        private Forms.NotifyIcon _notifyIcon;
        private readonly ContentDialogService _contentDialogService = new ContentDialogService();

        public MainWindow(bool startHidden = false)
        {
            _startHidden = startHidden;
            InitializeComponent();
            if (_startHidden)
            {
                Opacity = 0;
                ShowInTaskbar = false;
            }
            InitializeTrayIcon();
            StateChanged += Window_StateChanged;
            _contentDialogService.SetDialogHost(RootContentDialog);
            _runtime.ConfirmStopEasiAgent = message => Dispatcher.InvokeAsync(async () => await ShowConfirmAsync("确认接管 SSO 端口", message, "停止并接管", "取消")).Task.Unwrap().GetAwaiter().GetResult();
            _runtime.LogMessage += AppendLog;
            _runtime.AccountsChanged += RefreshAccounts;
            _runtime.Qr.StateChanged += Qr_StateChanged;
            RefreshAccounts();
            SetPage("账号管理", "管理已保存的希沃账号，并选择当前用于 SSO 登录的账号。", "accounts");
            GatewayStatus.Text = "正在启动 SSO 网关…";
            BlockAgentCheck.IsChecked = _runtime.Config.BlockEasiAgentStartup;
            TakeoverCheck.IsChecked = _runtime.Config.TakeOverLoginQr;
            RotationCheck.IsChecked = _runtime.Config.UserListRotationEnabled;
            RotationSizeCombo.SelectedIndex = SeewoUserListRotationService.NormalizeGroupSize(_runtime.Config.UserListRotationGroupSize) == 4 ? 0 : 1;
            PasswordProtectCheck.IsChecked = _runtime.Config.UsePluginPassword;
            ConfigEncryptionCombo.SelectedIndex = string.Equals(_runtime.Config.ConfigEncryptionMode, "Aes", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            StartupCheck.IsChecked = StartupRegistration.IsEnabled();
            SilentStartupCheck.IsChecked = StartupRegistration.IsSilent();
            SilentStartupCheck.IsEnabled = StartupCheck.IsChecked == true;
            PasswordStatus.Text = string.IsNullOrEmpty(_runtime.Config.PluginPasswordHash) ? "尚未设置应用密码" : "已设置应用密码";
            _initializing = false;
            if (_runtime.Config.UsePluginPassword && !string.IsNullOrEmpty(_runtime.Config.PluginPasswordHash))
            {
                MainContent.IsEnabled = false;
                LockOverlay.Visibility = Visibility.Visible;
                UnlockPasswordBox.Focus();
            }
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                await Task.Run(() => _runtime.Start());
                GatewayStatus.Text = _runtime.GatewayRunning
                    ? $"SSO 网关运行中 · 127.0.0.1:{_runtime.GatewayPort}"
                    : "SSO 网关未启动（端口可能被占用）";
                if (_startHidden)
                {
                    Opacity = 1;
                    HideToTray(false);
                }
            }
            catch (Exception ex)
            {
                GatewayStatus.Text = "SSO 网关启动失败：" + ex.Message;
                AppendLog("后台初始化失败：" + ex);
            }
        }

        private void NavigateAccounts_Click(object sender, RoutedEventArgs e) =>
            SetPage("账号管理", "管理已保存的希沃账号，并选择当前用于 SSO 登录的账号。", "accounts");

        private void NavigateLogin_Click(object sender, RoutedEventArgs e) =>
            SetPage("登录与扫码", "通过希沃账号密码或官方二维码安全添加账号。", "login");

        private void NavigateIntegration_Click(object sender, RoutedEventArgs e) =>
            SetPage("SSO 与系统集成", "配置本地 SSO 网关、账号轮换以及希沃白板系统接管。", "integration");

        private void NavigateSecurity_Click(object sender, RoutedEventArgs e) =>
            SetPage("安全设置", "管理独立应用访问密码。", "security");

        private void SetPage(string title, string subtitle, string page)
        {
            PageTitle.Text = title;
            PageSubtitle.Text = subtitle;

            AccountsCard.Visibility = page == "accounts" ? Visibility.Visible : Visibility.Collapsed;
            IntegrationCard.Visibility = page == "integration" ? Visibility.Visible : Visibility.Collapsed;
            PasswordLoginCard.Visibility = page == "login" ? Visibility.Visible : Visibility.Collapsed;
            QrLoginCard.Visibility = page == "login" ? Visibility.Visible : Visibility.Collapsed;
            SecurityCard.Visibility = page == "security" ? Visibility.Visible : Visibility.Collapsed;

            var isLoginPage = page == "login";
            var showLeft = page == "accounts" || page == "integration";
            var showRight = isLoginPage || page == "security";

            // 登录页将右侧登录卡片容器放到第一列并横跨两列；
            // 第一列必须保留可用宽度，第二列收起，避免两列同时为 0。
            ContentLeftColumn.Width = showLeft || isLoginPage
                ? new GridLength(1, GridUnitType.Star)
                : new GridLength(0);
            ContentRightColumn.Width = showRight && !isLoginPage
                ? new GridLength(1, GridUnitType.Star)
                : new GridLength(0);
            LeftPageContent.Visibility = showLeft ? Visibility.Visible : Visibility.Collapsed;
            LeftPageContent.Margin = new Thickness(0);
            Grid.SetColumn(RightPageContent, isLoginPage ? 0 : 1);
            Grid.SetColumnSpan(RightPageContent, isLoginPage ? 2 : 1);
            RightPageContent.Visibility = showRight ? Visibility.Visible : Visibility.Collapsed;

            var target = page == "accounts" ? (FrameworkElement)AccountsList
                : page == "login" ? UsernameBox
                : page == "integration" ? BlockAgentCheck
                : PasswordProtectCheck;
            target?.BringIntoView();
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
            catch (Exception ex) { QrStatus.Text = "扫码登录失败：" + ex.Message; }
            finally { QrStartButton.IsEnabled = true; }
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

        private void AccountsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (AccountsList.SelectedItem is SeewoAccount account && account.Id != _runtime.Config.ActiveAccountId)
                _runtime.SetActiveAccount(account.Id);
        }

        private async void RemoveAccount_Click(object sender, RoutedEventArgs e)
        {
            if (AccountsList.SelectedItem is not SeewoAccount account) return;
            if (!await ShowConfirmAsync("删除账号", $"确定删除账号“{account.DisplayName}”吗？", "删除", "取消")) return;
            _runtime.RemoveAccount(account.Id);
        }

        private async void BlockAgent_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            var error = _runtime.SetBlockEasiAgent(BlockAgentCheck.IsChecked == true);
            if (error.Length != 0)
            {
                await ShowMessageAsync("设置失败", error, "知道了");
                _initializing = true; BlockAgentCheck.IsChecked = _runtime.Config.BlockEasiAgentStartup; _initializing = false;
            }
        }

        private async void Takeover_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            var error = _runtime.SetTakeOverQr(TakeoverCheck.IsChecked == true);
            if (error.Length != 0)
            {
                await ShowMessageAsync("设置失败", error, "知道了");
                _initializing = true; TakeoverCheck.IsChecked = _runtime.Config.TakeOverLoginQr; _initializing = false;
            }
        }

        private void Rotation_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            _runtime.Config.UserListRotationEnabled = RotationCheck.IsChecked == true;
            _runtime.SaveSettings();
        }

        private void RotationSize_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing || RotationSizeCombo?.SelectedItem is not ComboBoxItem item ||
                !int.TryParse(item.Tag?.ToString(), out var size)) return;
            _runtime.Config.UserListRotationGroupSize = SeewoUserListRotationService.NormalizeGroupSize(size);
            _runtime.SaveSettings();
        }

        private async void Startup_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            var enabled = StartupCheck.IsChecked == true;
            var silent = SilentStartupCheck.IsChecked == true;
            try
            {
                StartupRegistration.SetEnabled(enabled, silent);
                SilentStartupCheck.IsEnabled = enabled;
            }
            catch (Exception ex)
            {
                _initializing = true;
                StartupCheck.IsChecked = StartupRegistration.IsEnabled();
                SilentStartupCheck.IsChecked = StartupRegistration.IsSilent();
                SilentStartupCheck.IsEnabled = StartupCheck.IsChecked == true;
                _initializing = false;
                await ShowMessageAsync("设置失败", "无法修改当前用户的开机启动项：" + ex.Message, "知道了");
            }
        }

        private async void SilentStartup_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing || StartupCheck.IsChecked != true) return;
            try
            {
                StartupRegistration.SetEnabled(true, SilentStartupCheck.IsChecked == true);
            }
            catch (Exception ex)
            {
                _initializing = true;
                SilentStartupCheck.IsChecked = StartupRegistration.IsSilent();
                _initializing = false;
                await ShowMessageAsync("设置失败", "无法更新静默启动参数：" + ex.Message, "知道了");
            }
        }

        private async void ConfigEncryption_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing || ConfigEncryptionCombo?.SelectedItem is not ComboBoxItem item)
                return;

            var mode = item.Tag?.ToString();
            var error = _runtime.SetConfigEncryptionMode(mode);
            if (error.Length == 0)
            {
                AppendLog(mode == "Dpapi" ? "配置加密方式已切换为 Windows DPAPI。" : "配置加密方式已切换为应用 AES-GCM。");
                return;
            }

            await ShowMessageAsync("切换失败", error, "知道了");
            _initializing = true;
            ConfigEncryptionCombo.SelectedIndex =
                string.Equals(_runtime.Config.ConfigEncryptionMode, "Aes", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            _initializing = false;
        }

        private void PasswordProtect_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            _runtime.Config.UsePluginPassword = PasswordProtectCheck.IsChecked == true;
            _runtime.SaveSettings();
            if (_runtime.Config.UsePluginPassword && string.IsNullOrEmpty(_runtime.Config.PluginPasswordHash))
                PasswordStatus.Text = "请设置密码以启用保护。";
        }

        private void SetAppPassword_Click(object sender, RoutedEventArgs e)
        {
            var password = NewAppPasswordBox.Password;
            if (string.IsNullOrEmpty(password)) { PasswordStatus.Text = "请输入新密码。"; return; }
            var saltBytes = RandomNumberGenerator.GetBytes(32);
            var salt = Convert.ToBase64String(saltBytes);
            _runtime.Config.PluginPasswordSalt = salt;
            _runtime.Config.PluginPasswordHash = ComputePasswordHash(password, salt);
            _runtime.Config.UsePluginPassword = true;
            _runtime.SaveSettings();
            _initializing = true;
            PasswordProtectCheck.IsChecked = true;
            _initializing = false;
            NewAppPasswordBox.Clear();
            PasswordStatus.Text = "应用密码已设置。";
        }

        private void ClearAppPassword_Click(object sender, RoutedEventArgs e)
        {
            _runtime.Config.PluginPasswordHash = "";
            _runtime.Config.PluginPasswordSalt = "";
            _runtime.Config.UsePluginPassword = false;
            _runtime.SaveSettings();
            _initializing = true;
            PasswordProtectCheck.IsChecked = false;
            _initializing = false;
            NewAppPasswordBox.Clear();
            PasswordStatus.Text = "应用密码已清除。";
        }

        private void Unlock_Click(object sender, RoutedEventArgs e)
        {
            var password = UnlockPasswordBox.Password;
            if (VerifyPassword(password, _runtime.Config.PluginPasswordHash, _runtime.Config.PluginPasswordSalt))
            {
                LockOverlay.Visibility = Visibility.Collapsed;
                MainContent.IsEnabled = true;
                UnlockPasswordBox.Clear();
                UnlockStatus.Text = "";
            }
            else
            {
                UnlockPasswordBox.Clear();
                UnlockStatus.Text = "密码错误。";
            }
        }

        private static string ComputePasswordHash(string password, string salt)
        {
            using (var sha = SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(password + salt)));
        }

        private static bool VerifyPassword(string password, string expectedHash, string salt)
        {
            if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(expectedHash) || string.IsNullOrEmpty(salt)) return false;
            try
            {
                var actual = Convert.FromBase64String(ComputePasswordHash(password, salt));
                var expected = Convert.FromBase64String(expectedHash);
                return actual.Length == expected.Length && CryptographicOperations.FixedTimeEquals(actual, expected);
            }
            catch (FormatException) { return false; }
        }

        private async void ImportConfig_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Title = "选择现有插件 config.json", Filter = "JSON 配置|*.json|所有文件|*.*" };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                _runtime.ImportConfig(dialog.FileName);
                _initializing = true;
                BlockAgentCheck.IsChecked = _runtime.Config.BlockEasiAgentStartup;
                TakeoverCheck.IsChecked = _runtime.Config.TakeOverLoginQr;
                RotationCheck.IsChecked = _runtime.Config.UserListRotationEnabled;
                RotationSizeCombo.SelectedIndex = SeewoUserListRotationService.NormalizeGroupSize(_runtime.Config.UserListRotationGroupSize) == 4 ? 0 : 1;
                PasswordProtectCheck.IsChecked = _runtime.Config.UsePluginPassword;
                _initializing = false;
                PasswordStatus.Text = string.IsNullOrEmpty(_runtime.Config.PluginPasswordHash) ? "尚未设置应用密码" : "已设置应用密码";
                if (_runtime.Config.UsePluginPassword && !string.IsNullOrEmpty(_runtime.Config.PluginPasswordHash))
                {
                    MainContent.IsEnabled = false;
                    LockOverlay.Visibility = Visibility.Visible;
                    UnlockPasswordBox.Clear();
                    UnlockPasswordBox.Focus();
                }
            }
            catch (Exception ex) { await ShowMessageAsync("导入失败", ex.Message, "知道了"); }
        }

        private async Task ShowMessageAsync(string title, string message, string closeText)
        {
            await _contentDialogService.ShowAsync(new ContentDialog
            {
                Title = title,
                Content = message,
                CloseButtonText = closeText
            }, CancellationToken.None);
        }

        private async Task<bool> ShowConfirmAsync(string title, string message, string primaryText, string closeText)
        {
            var result = await _contentDialogService.ShowAsync(new ContentDialog
            {
                Title = title,
                Content = message,
                PrimaryButtonText = primaryText,
                CloseButtonText = closeText,
                DefaultButton = ContentDialogButton.Close
            }, CancellationToken.None);
            return result == ContentDialogResult.Primary;
        }
        private void AppendLog(string message)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
                LogBox.ScrollToEnd();
            }));
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativePoint point);

        private void InitializeTrayIcon()
        {
            _notifyIcon = new Forms.NotifyIcon
            {
                Icon = Drawing.SystemIcons.Application,
                Text = "希沃自动登录正在后台运行",
                Visible = true
            };
            _notifyIcon.DoubleClick += (sender, args) =>
                Dispatcher.BeginInvoke(new Action(RestoreFromTray));
            _notifyIcon.MouseUp += TrayIcon_MouseUp;
        }

        private void TrayIcon_MouseUp(object sender, Forms.MouseEventArgs e)
        {
            if (e.Button != Forms.MouseButtons.Right || !GetCursorPos(out var point))
                return;

            // 在托盘消息回调中立即捕获鼠标位置，避免 Dispatcher 调度期间位置变化。
            var screenPoint = new Point(point.X, point.Y);
            Dispatcher.BeginInvoke(new Action(() => ShowTrayContextMenu(screenPoint)));
        }

        private void ShowTrayContextMenu(Point screenPoint)
        {
            if (_exitRequested || _runtimeDisposed)
                return;

            // GetCursorPos 返回物理像素；WPF Popup 的偏移量使用 DIP。
            // 使用当前 WPF 窗口的 DPI 转换矩阵，避免系统缩放导致菜单错位。
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget == null)
                return;

            var dipPoint = source.CompositionTarget.TransformFromDevice.Transform(screenPoint);

            var menu = new ContextMenu();
            menu.SetResourceReference(Control.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
            menu.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
            menu.SetResourceReference(Control.BorderBrushProperty, "ControlStrokeColorDefaultBrush");

            var openItem = new System.Windows.Controls.MenuItem { Header = "打开主界面" };
            openItem.Click += TrayOpen_Click;

            var exitItem = new System.Windows.Controls.MenuItem { Header = "退出程序" };
            exitItem.Click += TrayExit_Click;

            menu.Items.Add(openItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(exitItem);

            menu.PlacementTarget = this;
            menu.Placement = PlacementMode.AbsolutePoint;
            menu.HorizontalOffset = dipPoint.X;
            menu.VerticalOffset = dipPoint.Y;
            menu.IsOpen = true;
        }

        private void TrayOpen_Click(object sender, RoutedEventArgs e) =>
            RestoreFromTray();

        private void TrayExit_Click(object sender, RoutedEventArgs e) =>
            ExitApplication();

        private void Window_StateChanged(object sender, EventArgs e)
        {
            if (WindowState == WindowState.Minimized)
                HideToTray();
        }

        private void HideToTray(bool showBalloon = true)
        {
            if (_exitRequested || _runtimeDisposed)
                return;

            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;

            ShowInTaskbar = false;
            Hide();

            if (showBalloon && !_closeBalloonShown && _notifyIcon != null)
            {
                _closeBalloonShown = true;
                _notifyIcon.ShowBalloonTip(
                    2500,
                    "希沃自动登录仍在运行",
                    "应用已隐藏到系统托盘，SSO 网关会继续运行。双击托盘图标可重新打开。",
                    Forms.ToolTipIcon.Info);
            }
        }

        private void RestoreFromTray()
        {
            if (_exitRequested || _runtimeDisposed)
                return;

            ShowInTaskbar = true;
            Show();
            WindowState = WindowState.Normal;
            Activate();

            if (LockOverlay.Visibility == Visibility.Visible)
                UnlockPasswordBox.Focus();
        }

        private void ExitApplication()
        {
            if (_exitRequested)
                return;

            _exitRequested = true;
            Application.Current.Shutdown();
        }

        private void DisposeTrayIcon()
        {
            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }

        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!_exitRequested)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }

            if (_runtimeDisposed)
                return;

            _runtimeDisposed = true;
            _qrCancellation?.Cancel();
            _runtime.Dispose();
            DisposeTrayIcon();
        }
    }
}