using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;

namespace SeewoAutoLogin
{
    /// <summary>
    /// 应用内的一次性 SSO 权限配置。只提升这个短生命周期的 cmd/netsh 配置进程，
    /// 不提升 ICC-CE，也不改变当前插件进程的完整性级别。
    /// </summary>
    internal static class SsoGatewayPermissionSetup
    {
        internal static bool TryRunElevated(int port, bool configureHosts, out string error)
        {
            error = null;
            string hostsTempPath = null;

            try
            {
                // hosts 冲突只阻止修改 hosts，不应阻止 localhost/127.0.0.1 的网关监听。
                // 其他 hosts 准备错误也单独报告，URL ACL 仍可独立配置。
                string hostsWarning = null;
                if (configureHosts && !TryPrepareHostsPayload(out hostsTempPath, out hostsWarning))
                {
                    hostsTempPath = null;
                }

                var userName = WindowsIdentity.GetCurrent().Name;
                if (string.IsNullOrWhiteSpace(userName) || userName.IndexOf('"') >= 0)
                {
                    error = "无法安全确定当前 Windows 用户身份";
                    return false;
                }

                // netsh add 不会覆盖已存在的 URL ACL。已存在的正确 ACL 会在后续
                // 普通权限 HttpListener 重试时验证；冲突 ACL 则保持原样并导致重试失败。
                var urlPrefixes = new[]
                {
                    "http://localhost:" + port + "/",
                    "http://127.0.0.1:" + port + "/",
                    "http://local.id.seewo.com:" + port + "/"
                };
                var commands = urlPrefixes.Select(prefix =>
                    "netsh.exe http add urlacl url=" + prefix +
                    " user=\"" + userName + "\" listen=yes delegate=no >nul 2>&1").ToList();

                if (!string.IsNullOrEmpty(hostsTempPath))
                {
                    var hostsPath = HostsFileService.HostsPath;
                    var backupPath = hostsPath + ".seewoautologin.bak";
                    commands.Add("if not exist \"" + backupPath + "\" copy /Y \"" + hostsPath + "\" \"" + backupPath + "\" >nul");
                    commands.Add("if not exist \"" + backupPath + "\" exit /b 20");
                    commands.Add("copy /Y \"" + hostsTempPath + "\" \"" + hostsPath + "\" >nul");
                    commands.Add("if errorlevel 1 exit /b 21");
                }

                commands.Add("exit /b 0");
                var commandLine = string.Join(" & ", commands);

                var cmdPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");

                var startInfo = new ProcessStartInfo
                {
                    FileName = cmdPath,
                    Arguments = "/d /s /c \"" + commandLine + "\"",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                    CreateNoWindow = true
                };

                using (var process = Process.Start(startInfo))
                {
                    if (process == null)
                    {
                        error = "无法启动管理员权限配置进程";
                        return false;
                    }

                    if (!process.WaitForExit(60000))
                    {
                        try { process.Kill(); } catch { }
                        error = "管理员权限配置进程超时";
                        return false;
                    }

                    if (process.ExitCode != 0)
                    {
                        error = process.ExitCode == 20
                            ? "无法备份 hosts 文件，未修改 hosts"
                            : process.ExitCode == 21
                                ? "写入 hosts 文件失败"
                                : "管理员权限配置进程失败，退出代码：" + process.ExitCode;
                        return false;
                    }
                }

                error = hostsWarning;
                return true;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                error = "用户取消了 UAC 权限确认";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (!string.IsNullOrEmpty(hostsTempPath))
                {
                    try { File.Delete(hostsTempPath); } catch { }
                }
            }
        }

        private static bool TryPrepareHostsPayload(out string tempPath, out string error)
        {
            tempPath = null;
            error = null;

            try
            {
                var hostsPath = HostsFileService.HostsPath;
                if (!File.Exists(hostsPath))
                {
                    error = "hosts 文件不存在：" + hostsPath;
                    return false;
                }

                var bytes = File.ReadAllBytes(hostsPath);
                var (text, encoding) = DecodeHosts(bytes);
                var hasLoopback = false;
                var hasConflict = false;

                foreach (var rawLine in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                        continue;

                    var commentIndex = line.IndexOf('#');
                    var effective = commentIndex >= 0 ? line.Substring(0, commentIndex) : line;
                    var tokens = effective.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                    if (tokens.Length < 2 ||
                        !tokens.Skip(1).Any(token => string.Equals(token, HostsFileService.HostName, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    if (string.Equals(tokens[0], HostsFileService.LoopbackIp, StringComparison.Ordinal))
                        hasLoopback = true;
                    else
                        hasConflict = true;
                }

                if (hasConflict)
                {
                    error = "hosts 中存在指向非回环地址的 local.id.seewo.com 映射。为避免覆盖现有配置，已停止自动配置。";
                    return false;
                }

                if (hasLoopback)
                    return true;

                var append = encoding.GetBytes(
                    "\r\n" + HostsFileService.LoopbackIp + " " +
                    HostsFileService.HostName + " " + HostsFileService.Marker + "\r\n");

                var updated = new byte[bytes.Length + append.Length];
                Buffer.BlockCopy(bytes, 0, updated, 0, bytes.Length);
                Buffer.BlockCopy(append, 0, updated, bytes.Length, append.Length);

                // 使用公共文档目录作为短暂中转文件，确保用户通过 UAC 输入另一管理员账户时，
                // 提权进程也能读取该文件；完成后立即删除。
                var sharedTempDirectory = Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments);
                if (string.IsNullOrWhiteSpace(sharedTempDirectory) || !Directory.Exists(sharedTempDirectory))
                    sharedTempDirectory = Path.GetTempPath();
                tempPath = Path.Combine(sharedTempDirectory,
                    "SeewoAutoLogin-hosts-" + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllBytes(tempPath, updated);
                return true;
            }
            catch (Exception ex)
            {
                error = "准备 hosts 配置失败：" + ex.Message;
                return false;
            }
        }

        private static (string Text, Encoding Encoding) DecodeHosts(byte[] bytes)
        {
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return (Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3), new UTF8Encoding(false));

            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return (Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), new UnicodeEncoding(false, false));

            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return (Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), new UnicodeEncoding(true, false));

            try
            {
                var strictUtf8 = new UTF8Encoding(false, true);
                return (strictUtf8.GetString(bytes), new UTF8Encoding(false));
            }
            catch
            {
                return (Encoding.Latin1.GetString(bytes), Encoding.Latin1);
            }
        }
    }
}
