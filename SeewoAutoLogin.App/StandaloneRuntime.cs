using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SeewoAutoLogin.App
{
    public sealed class StandaloneRuntime : IDisposable
    {
        private readonly string _configDirectory;
        private readonly string _configPath;
        private readonly SeewoAuthService _auth = new SeewoAuthService();
        private readonly SeewoQrLoginClient _qrClient = new SeewoQrLoginClient();
        private readonly QrSessionStore _qrStore = new QrSessionStore();
        private readonly SeewoUserListRotationService _rotation = new SeewoUserListRotationService();
        private SeewoSsoGateway _gateway;
        private Timer _refreshTimer;
        private bool _disposed;

        public PluginConfig Config { get; private set; } = new PluginConfig();
        public SeewoAuthService Auth => _auth;
        public QrLoginCoordinator Qr { get; }
        public bool GatewayRunning => _gateway?.IsRunning == true;
        public int GatewayPort => _gateway?.Port ?? SeewoSsoGateway.SeewoExpectedPort;
        public event Action<string> LogMessage;
        public event Action AccountsChanged;

        public StandaloneRuntime()
        {
            _configDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SeewoAutoLogin");
            _configPath = Path.Combine(_configDirectory, "config.json");
            Qr = new QrLoginCoordinator(_qrClient);
            _auth.DiagnosticMessage += Log;
            _qrClient.LogMessage += Log;
            Qr.LogMessage += Log;
            _rotation.RotationChanged += (index, withinWindow) => Log($"账号列表轮换至第 {index + 1} 组");
            LoadConfig();
        }

        public void Start()
        {
            if (Config.BlockEasiAgentStartup)
            {
                var error = EasiAgentStartupBlocker.ApplyBlock();
                if (!string.IsNullOrEmpty(error)) Log("阻止 EasiAgent 启动失败：" + error);
            }

            _gateway = new SeewoSsoGateway(_auth, () => Config, TryRestoreQrSession, GetVisibleAccounts,
                account => { account.UserInfo = _auth.UserInfo; SaveConfig(); },
                OnQrTokenValidated, _rotation);
            _gateway.LogMessage += Log;
            _gateway.ScanLoginCaptured += OnScanLoginCaptured;
            try
            {
                _gateway.Start();
                Log($"SSO 网关已启动：127.0.0.1:{_gateway.Port}");
                _refreshTimer = new Timer(async _ => await RefreshTokensAsync().ConfigureAwait(false),
                    null, TimeSpan.FromDays(1), TimeSpan.FromDays(1));
            }
            catch (Exception ex)
            {
                Log("SSO 网关启动失败。请检查 24300 端口是否被希沃服务或 ICC-CE 插件占用：" + ex.Message);
            }

            if (Config.TakeOverLoginQr && GatewayRunning)
            {
                var error = EasiNoteUcHostOverride.Apply($"http://127.0.0.1:{GatewayPort}", _configDirectory);
                if (!string.IsNullOrEmpty(error)) Log("恢复 UcHost 接管失败：" + error);
                else _gateway.SetUcHostProxyEnabled(true);
            }
        }

        public IReadOnlyList<SeewoAccount> GetVisibleAccounts() => Config.Accounts;

        public async Task<SeewoLoginResult> LoginAsync(string username, string password, string displayName, CancellationToken token)
        {
            var result = await _auth.LoginAsync(username, password, token).ConfigureAwait(false);
            if (!result.Success) return result;
            AddAccount(new SeewoAccount
            {
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? result.UserInfo?.NickName ?? username : displayName,
                Username = username,
                Password = password,
                UserInfo = result.UserInfo
            });
            return result;
        }

        public void AddQrAccount(QrLoginOutcome outcome)
        {
            if (outcome?.UserInfo == null || string.IsNullOrWhiteSpace(outcome.Token))
                throw new ArgumentException("扫码登录结果无效。", nameof(outcome));
            _auth.AcceptQrLogin(outcome);
            var existing = Config.Accounts.FirstOrDefault(a =>
                (!string.IsNullOrWhiteSpace(outcome.UserInfo.AccountId) && a.UserInfo?.AccountId == outcome.UserInfo.AccountId) ||
                (!string.IsNullOrWhiteSpace(outcome.UserInfo.UserName) && a.UserInfo?.UserName == outcome.UserInfo.UserName));
            var credentialId = existing?.QrCredentialId;
            if (string.IsNullOrWhiteSpace(credentialId)) credentialId = _qrStore.CreateCredentialId();
            _qrStore.Save(credentialId, outcome.Token, DateTimeOffset.UtcNow);
            if (existing == null)
            {
                existing = new SeewoAccount();
                Config.Accounts.Add(existing);
            }
            existing.DisplayName = outcome.UserInfo.NickName ?? outcome.UserInfo.RealName ?? outcome.UserInfo.UserName ?? "希沃账号";
            existing.Username = !string.IsNullOrWhiteSpace(outcome.UserInfo.Phone) ? outcome.UserInfo.Phone : outcome.UserInfo.UserName ?? "";
            existing.Password = "";
            existing.UserInfo = outcome.UserInfo;
            existing.QrCredentialId = credentialId;
            if (string.IsNullOrWhiteSpace(Config.ActiveAccountId)) Config.ActiveAccountId = existing.Id;
            SaveConfig();
            AccountsChanged?.Invoke();
        }

        public void AddAccount(SeewoAccount account)
        {
            Config.Accounts.Add(account);
            if (Config.Accounts.Count == 1) Config.ActiveAccountId = account.Id;
            SaveConfig();
            AccountsChanged?.Invoke();
        }

        public void RemoveAccount(string id)
        {
            var account = Config.Accounts.FirstOrDefault(a => a.Id == id);
            if (!string.IsNullOrWhiteSpace(account?.QrCredentialId))
                try { _qrStore.Delete(account.QrCredentialId); } catch (Exception ex) { Log("删除扫码凭据失败：" + ex.Message); }
            Config.Accounts.RemoveAll(a => a.Id == id);
            if (Config.ActiveAccountId == id) Config.ActiveAccountId = Config.Accounts.FirstOrDefault()?.Id ?? "";
            SaveConfig();
            AccountsChanged?.Invoke();
        }

        public void SetActiveAccount(string id)
        {
            Config.ActiveAccountId = id;
            _auth.Logout();
            var account = Config.Accounts.FirstOrDefault(a => a.Id == id);
            if (account != null && !string.IsNullOrWhiteSpace(account.QrCredentialId)) TryRestoreQrSession(account);
            SaveConfig();
            AccountsChanged?.Invoke();
        }

        public string SetBlockEasiAgent(bool enabled)
        {
            var error = enabled ? EasiAgentStartupBlocker.ApplyBlock() : EasiAgentStartupBlocker.RemoveBlock();
            if (error.Length != 0) return error;
            Config.BlockEasiAgentStartup = enabled;
            SaveConfig();
            if (enabled) _gateway?.StopTrustedEasiAgent();
            return "";
        }

        public string SetTakeOverQr(bool enabled)
        {
            if (enabled && !GatewayRunning) return "SSO 网关未运行，无法接管登录二维码。";
            var error = enabled
                ? EasiNoteUcHostOverride.Apply($"http://127.0.0.1:{GatewayPort}", _configDirectory)
                : EasiNoteUcHostOverride.Remove(_configDirectory);
            if (error.Length != 0) return error;
            _gateway?.SetUcHostProxyEnabled(enabled);
            Config.TakeOverLoginQr = enabled;
            SaveConfig();
            return "";
        }

        public void ImportConfig(string path)
        {
            var content = File.ReadAllText(path);
            var json = PluginConfigStore.IsEncrypted(content)
                ? (PluginConfigStore.TryDecrypt(content, out var decrypted) ? decrypted : throw new InvalidDataException("配置文件解密失败。"))
                : content;
            Config = JsonSerializer.Deserialize<PluginConfig>(json) ?? new PluginConfig();
            SaveConfig();
            AccountsChanged?.Invoke();
        }

        private bool TryRestoreQrSession(SeewoAccount account)
        {
            if (account == null || string.IsNullOrWhiteSpace(account.QrCredentialId) ||
                !_qrStore.TryLoad(account.QrCredentialId, out var session)) return false;
            _auth.RestoreQrSession(session.Token, account.UserInfo);
            return _auth.IsSessionFor(account);
        }

        private void OnQrTokenValidated(SeewoAccount account, string token)
        {
            if (account == null || string.IsNullOrWhiteSpace(account.QrCredentialId) || string.IsNullOrWhiteSpace(token)) return;
            try { _qrStore.Save(account.QrCredentialId, token, DateTimeOffset.UtcNow); }
            catch (Exception ex) { Log("更新扫码凭据失败：" + ex.Message); }
        }

        private void OnScanLoginCaptured(string token, string json)
        {
            Log("检测到 UcHost 代理扫码登录回调；当前版本将在后续界面流程中提供扫码账号自动导入。");
        }

        private async Task RefreshTokensAsync()
        {
            foreach (var account in Config.Accounts.Where(a => string.IsNullOrEmpty(a.Password) && !string.IsNullOrWhiteSpace(a.QrCredentialId)).ToList())
            {
                try
                {
                    if (!TryRestoreQrSession(account)) continue;
                    var result = await _auth.ExchangeCurrentTokenAsync().ConfigureAwait(false);
                    if (result.Success) OnQrTokenValidated(account, result.Token);
                }
                catch (Exception ex) { Log("自动刷新令牌失败：" + ex.GetType().Name); }
            }
        }

        private void LoadConfig()
        {
            try
            {
                if (!File.Exists(_configPath)) return;
                var content = File.ReadAllText(_configPath);
                var json = PluginConfigStore.IsEncrypted(content)
                    ? (PluginConfigStore.TryDecrypt(content, out var plain) ? plain : throw new InvalidDataException("配置解密失败。"))
                    : content;
                Config = JsonSerializer.Deserialize<PluginConfig>(json) ?? new PluginConfig();
                if (!PluginConfigStore.IsEncrypted(content)) SaveConfig();
            }
            catch (Exception ex) { Log("读取配置失败，已使用空配置：" + ex.Message); Config = new PluginConfig(); }
        }

        private void SaveConfig()
        {
            try
            {
                Directory.CreateDirectory(_configDirectory);
                PluginConfigStore.WriteEncrypted(_configPath, JsonSerializer.Serialize(Config, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex) { Log("保存配置失败：" + ex.Message); }
        }

        private void Log(string message) => LogMessage?.Invoke(message);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _refreshTimer?.Dispose();
            Qr.Dispose();
            _gateway?.Dispose();
            _auth.Dispose();
            _qrClient.Dispose();
            _rotation.Dispose();
            if (Config.TakeOverLoginQr)
            {
                var error = EasiNoteUcHostOverride.Remove(_configDirectory);
                if (!string.IsNullOrEmpty(error)) Log("退出时恢复 UcHost 失败：" + error);
            }
        }
    }
}