# 希沃自动登录独立桌面版

独立桌面应用项目位于 `SeewoAutoLogin.App`，不引用 InkCanvas Plugin SDK；认证、二维码、SSO 网关、DPAPI 会话和配置模型由 `SeewoAutoLogin.Core` 提供。原 ICC-CE 插件仍保留。

## 构建

需要 Windows、.NET 6 SDK 和 WPF Desktop targeting pack：

```powershell
dotnet build SeewoAutoLogin.App/SeewoAutoLogin.App.csproj -c Release
```

## 数据与兼容

- 独立应用配置：软件可执行文件所在目录下的 `config.json`；AES-GCM 密钥文件 `config.key` 也保存在同一目录。首次启动时会将旧版 `%AppData%\\SeewoAutoLogin` 中尚未迁移的文件复制到软件目录，不覆盖软件目录中已有文件。
- 扫码会话凭据：继续使用当前 Windows 用户 DPAPI 保护，并与插件共享既有凭据目录。
- 使用主界面的“导入插件配置”可导入原插件的明文或加密 `config.json`。
- 应用退出时会恢复 UcHost 备份，避免本地网关停止后白板仍指向本机代理。
- 本地 SSO 固定监听端口为 TCP 24300；若 ICC-CE 插件或 EasiAgent 已占用，独立应用会记录启动失败，不能与另一宿主同时提供该网关。

## 项目边界

- `SeewoAutoLogin.Core`：复用的认证、扫码、会话保护、SSO 和系统集成代码。
- `SeewoAutoLogin.App`：独立 WPF 可执行程序。
- 根目录 `SeewoAutoLogin.csproj`：原 ICC-CE 插件入口，继续由宿主加载。
## 后台运行与系统托盘

- 点击窗口右上角关闭按钮或按 Alt+F4：隐藏到系统托盘，不会停止 SSO 网关。
- 点击最小化按钮：自动隐藏到系统托盘，避免占用任务栏。
- 双击托盘图标，或在托盘右键菜单选择“打开主界面”：恢复窗口。
- 在托盘右键菜单选择“退出程序”：真正退出应用，停止 SSO 网关并释放托盘资源。
- 应用隐藏后仍由当前用户会话维持运行；注销用户或关闭 Windows 时，进程随会话结束。
## 开机启动

- 在“安全设置”中启用“开机时自动启动”，会为当前 Windows 用户创建启动项，无需管理员权限。
- 同时启用“开机时静默启动”后，登录 Windows 时应用会在后台启动并隐藏到系统托盘；手动启动应用仍会正常显示主界面。
- 关闭“开机时自动启动”会移除该启动项。
## 配置文件加密

在“安全设置”中可以切换独立应用的配置文件加密方式：

- **Windows DPAPI（默认）**：使用当前 Windows 用户的 DPAPI 保护配置，配置文件无法直接迁移到其他 Windows 用户下解密。
- **应用 AES-GCM**：应用生成随机 AES 密钥并保存在软件目录的 `config.key` 中。使用此方式备份或迁移配置时，必须同时备份该密钥文件；丢失密钥将无法解密配置。该方式主要提供配置文件加密与完整性校验，不等同于 DPAPI 的用户绑定保护。
- 从旧版加密配置升级时，应用会先读取旧格式，再按默认 DPAPI 方式保存，不需要手动转换。
- Release 构建关闭调试符号生成，不输出 PDB 文件。
