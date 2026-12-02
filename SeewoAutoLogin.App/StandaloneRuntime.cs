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
        private bool _ownsUcHostOverride;
        private bool _disposed;

        public PluginConfig Config { get; private set; } = new PluginConfig();
        public SeewoAuthService Auth => _auth;
        public QrLoginCoordinator Qr { get; }
        public bool GatewayRunning => _gateway?.IsRunning == true;
        public int GatewayPort => _gateway?.Port ?? SeewoSsoGateway.SeewoExpectedPort;
        public event Action<string> LogMessage;
        public event Action AccountsChanged;
        public Func<string, bool> ConfirmStopEasiAgent { get; set; }

        public StandaloneRuntime()
        {
            _configDirectory = AppContext.BaseDirectory;
            _configPath = Path.Combine(_configDirectory, "config.json");
            Qr = new QrLoginCoordinator(_qrClient);
            _auth.DiagnosticMessage += Log;
            _qrClient.LogMessage += Log;
            Qr.LogMessage += Log;
            _rotation.RotationChanged += (index, withinWindow) => Log($"账号列表轮换至第 {index + 1} 组");
            MigrateLegacyConfigDirectory();
            LoadConfig();
        }

        private void MigrateLegacyConfigDirectory()
        {
            var legacyDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SeewoAutoLogin");
            if (string.Equals(Path.GetFullPath(legacyDirectory).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(_configDirectory).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase) || !Directory.Exists(legacyDirectory))
                return;

            try
            {
                foreach (var sourcePath in Directory.GetFiles(legacyDirectory))
                {
                    var destinationPath = Path.Combine(_configDirectory, Path.GetFileName(sourcePath));
                    // Never overwrite files already present beside the executable.
                    if (!File.Exists(destinationPath))
                        File.Copy(sourcePath, destinationPath);
                }
                if (File.Exists(Path.Combine(_configDirectory, "config.json")))
                    Log("已将旧版 AppData 配置迁移到软件目录。");
            }
            catch (Exception ex)
            {
                Log("迁移旧版配置到软件目录失败：" + ex.Message);
            }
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
            // The desktop host must explicitly approve terminating EasiAgent before taking over TCP 24300.
            _gateway.ConfirmStopEasiAgent = (processId, executablePath) =>
            {
                var message = "检测到希沃 EasiAgent 正在占用 SSO 端口 24300。\n\n" +
                              $"进程 ID：{processId}\n程序路径：{executablePath ?? "未知"}\n\n" +
                              "停止该进程可能中断正在使用的希沃白板功能。是否继续停止并接管端口？";
                try { return ConfirmStopEasiAgent?.Invoke(message) == true; }
                catch (Exception ex)
                {
                    Log("无法显示 EasiAgent 停止确认窗口，已取消端口接管：" + ex.Message);
                    return false;
                }
            };
            try
            {
                _gateway.Start();
                Log($"SSO 网关已启动：127.0.0.1:{_gateway.Port}");
                _refreshTimer = new Timer(async _ => await RefreshTokensAsync().ConfigureAwait(false),
                    null, TimeSpan.FromDays(1), TimeSpan.FromDays(1));
            }
            catch (Exception ex)
            {
                Log("SSO 网关启动失败。请检查 TCP 24300 是否被 EasiAgent 或 ICC-CE 插件占用：" + ex.Message);
            }

            if (Config.TakeOverLoginQr && GatewayRunning)
                ApplyUcHostOverride();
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
            var existing = FindMatchingAccount(outcome.UserInfo);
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
            if (enabled)
            {
                var error = ApplyUcHostOverride();
                if (error.Length != 0) return error;
            }
            else
            {
                var localHost = $"http://127.0.0.1:{GatewayPort}";
                if (!_ownsUcHostOverride && EasiNoteUcHostOverride.IsApplied(localHost))
                    return "当前 UcHost 接管不是由独立应用创建的。为避免覆盖 ICC-CE 插件的备份，请先在原宿主中关闭接管。";
                var error = _ownsUcHostOverride ? EasiNoteUcHostOverride.Remove(_configDirectory) : "";
                if (error.Length != 0) return error;
                _ownsUcHostOverride = false;
            }
            _gateway?.SetUcHostProxyEnabled(enabled);
            Config.TakeOverLoginQr = enabled;
            SaveConfig();
            return "";
        }

        private string ApplyUcHostOverride()
        {
            var localHost = $"http://127.0.0.1:{GatewayPort}";
            var wasAlreadyApplied = EasiNoteUcHostOverride.IsApplied(localHost);
            var hasAppBackup = File.Exists(Path.Combine(_configDirectory, "easinote5_configs.fkv.backup"));
            var error = EasiNoteUcHostOverride.Apply(localHost, _configDirectory);
            if (error.Length == 0)
            {
                // An existing override without our backup may belong to the ICC-CE plugin.
                // Do not claim ownership or delete another host's UcHost configuration on exit.
                _ownsUcHostOverride = hasAppBackup || !wasAlreadyApplied;
                if (!_ownsUcHostOverride)
                    Log("UcHost 已由其它宿主管理；独立应用不会在退出时删除该覆盖或其备份。");
                _gateway?.SetUcHostProxyEnabled(true);
            }
            return error;
        }

        public void ImportConfig(string path)
        {
            var content = File.ReadAllText(path);
            var json = PluginConfigStore.IsEncrypted(content)
                ? (PluginConfigStore.TryDecrypt(content, out var decrypted) ? decrypted : throw new InvalidDataException("配置文件解密失败。"))
                : content;
            var importedConfig = JsonSerializer.Deserialize<PluginConfig>(json) ?? new PluginConfig();

            // Reconcile the machine-level IFEO state in both directions before committing
            // the imported config, so a failed registry operation cannot silently desync UI and OS.
            var blockError = importedConfig.BlockEasiAgentStartup
                ? EasiAgentStartupBlocker.ApplyBlock()
                : EasiAgentStartupBlocker.RemoveBlock();
            if (!string.IsNullOrEmpty(blockError))
                throw new InvalidOperationException("导入配置时同步 EasiAgent 启动阻止状态失败：" + blockError);

            Config = importedConfig;
            SaveConfig();
            if (Config.TakeOverLoginQr && GatewayRunning)
            {
                var takeoverError = ApplyUcHostOverride();
                if (!string.IsNullOrEmpty(takeoverError)) Log("导入后恢复 UcHost 接管失败：" + takeoverError);
            }
            AccountsChanged?.Invoke();
        }

        public void SaveSettings() => SaveConfig();

        private SeewoAccount FindMatchingAccount(SeewoUserInfo userInfo)
        {
            if (userInfo == null) return null;
            return Config.Accounts.FirstOrDefault(account =>
                (!string.IsNullOrWhiteSpace(userInfo.AccountId) && account.UserInfo?.AccountId == userInfo.AccountId) ||
                (!string.IsNullOrWhiteSpace(userInfo.UserName) && account.UserInfo?.UserName == userInfo.UserName));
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
            try
            {
                var outcome = ParseCheckTokenOutcome(json, token);
                if (outcome?.UserInfo == null || string.IsNullOrWhiteSpace(outcome.Token)) return;
                AddQrAccount(outcome);
                Log("已从白板登录代理自动捕获并保存扫码账号。");
            }
            catch (Exception ex) { Log("解析白板扫码登录结果失败：" + ex.GetType().Name); }
        }

        private static QrLoginOutcome ParseCheckTokenOutcome(string json, string fallbackToken)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            using (var document = JsonDocument.Parse(json))
            {
                var root = document.RootElement;
                var payload = TryGetProperty(root, "data", out var data) && data.ValueKind == JsonValueKind.Object ? data : root;
                var user = FindObject(payload, "UserInfo") ?? FindObject(payload, "userInfo") ??
                           FindObject(root, "UserInfo") ?? FindObject(root, "userInfo");
                if (!user.HasValue) return null;
                var value = user.Value;
                var tokenId = GetString(value, "tokenId") ?? fallbackToken;
                if (string.IsNullOrWhiteSpace(tokenId)) return null;
                var resourceId = GetString(value, "resourceid") ?? "";
                var name = GetString(value, "cnName") ?? "";
                return new QrLoginOutcome
                {
                    Token = tokenId,
                    UserInfo = new SeewoUserInfo
                    {
                        AccountId = resourceId,
                        Uid = resourceId,
                        UserName = GetString(value, "userName") ?? "",
                        NickName = name,
                        RealName = name,
                        PhotoUrl = GetString(value, "photoUrl") ?? "",
                        Phone = GetString(value, "phone") ?? ""
                    }
                };
            }
        }

        private static JsonElement? FindObject(JsonElement element, string name)
        {
            if (TryGetProperty(element, name, out var direct) && direct.ValueKind == JsonValueKind.Object) return direct;
            if (TryGetProperty(element, "data", out var data) && data.ValueKind == JsonValueKind.Object &&
                TryGetProperty(data, name, out var nested) && nested.ValueKind == JsonValueKind.Object) return nested;
            return null;
        }

        private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
        {
            if (element.ValueKind == JsonValueKind.Object)
                foreach (var property in element.EnumerateObject())
                    if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    { value = property.Value; return true; }
            value = default;
            return false;
        }

        private static string GetString(JsonElement element, string name) =>
            TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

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
                string json;
                string loadedMode = null;
                if (StandaloneConfigProtection.IsProtected(content))
                {
                    if (!StandaloneConfigProtection.TryDecrypt(content, _configDirectory, out json, out loadedMode))
                        throw new InvalidDataException("配置解密失败。请确认当前 Windows 用户和应用加密密钥文件未发生变化。");
                }
                else if (PluginConfigStore.IsEncrypted(content))
                {
                    if (!PluginConfigStore.TryDecrypt(content, out json))
                        throw new InvalidDataException("旧版配置解密失败。");
                    loadedMode = "Dpapi";
                }
                else
                {
                    json = content;
                    loadedMode = "Dpapi";
                }

                Config = JsonSerializer.Deserialize<PluginConfig>(json) ?? new PluginConfig();
                if (!string.IsNullOrWhiteSpace(loadedMode))
                    Config.ConfigEncryptionMode = loadedMode;
                if (!StandaloneConfigProtection.IsProtected(content))
                    SaveConfig();
            }
            catch (Exception ex) { Log("读取配置失败，已使用空配置：" + ex.Message); Config = new PluginConfig(); }
        }

        private bool SaveConfig()
        {
            try
            {
                Directory.CreateDirectory(_configDirectory);
                var json = JsonSerializer.Serialize(Config, new JsonSerializerOptions { WriteIndented = true });
                var encrypted = StandaloneConfigProtection.Encrypt(json, Config.ConfigEncryptionMode, _configDirectory);
                var temporaryPath = _configPath + ".tmp";
                File.WriteAllText(temporaryPath, encrypted, new System.Text.UTF8Encoding(false));
                if (File.Exists(_configPath))
                    File.Move(temporaryPath, _configPath, true);
                else
                    File.Move(temporaryPath, _configPath);
                return true;
            }
            catch (Exception ex)
            {
                Log("保存配置失败：" + ex.Message);
                return false;
            }
        }

        public string SetConfigEncryptionMode(string mode)
        {
            if (!string.Equals(mode, "Dpapi", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(mode, "Aes", StringComparison.OrdinalIgnoreCase))
                return "不支持的配置加密方式。";

            var previousMode = Config.ConfigEncryptionMode;
            Config.ConfigEncryptionMode = mode;
            if (SaveConfig()) return "";
            Config.ConfigEncryptionMode = previousMode;
            return "切换配置加密方式失败，请检查配置目录权限及磁盘空间。";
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
            if (_ownsUcHostOverride)
            {
                var error = EasiNoteUcHostOverride.Remove(_configDirectory);
                if (!string.IsNullOrEmpty(error)) Log("退出时恢复 UcHost 失败：" + error);
            }
        }
    }
}