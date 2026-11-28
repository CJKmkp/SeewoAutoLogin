# 希沃自动登录独立桌面版

独立桌面应用项目位于 `SeewoAutoLogin.App`，不引用 InkCanvas Plugin SDK；认证、二维码、SSO 网关、DPAPI 会话和配置模型由 `SeewoAutoLogin.Core` 提供。原 ICC-CE 插件仍保留。

## 构建

需要 Windows、.NET 6 SDK 和 WPF Desktop targeting pack：

```powershell
dotnet build SeewoAutoLogin.App/SeewoAutoLogin.App.csproj -c Release
```

## 数据与兼容

- 独立应用配置：`%AppData%\SeewoAutoLogin\config.json`
- 扫码会话凭据：继续使用当前 Windows 用户 DPAPI 保护，并与插件共享既有凭据目录。
- 使用主界面的“导入插件配置”可导入原插件的明文或加密 `config.json`。
- 应用退出时会恢复 UcHost 备份，避免本地网关停止后白板仍指向本机代理。
- 本地 SSO 固定监听端口为 TCP 24300；若 ICC-CE 插件或 EasiAgent 已占用，独立应用会记录启动失败，不能与另一宿主同时提供该网关。

## 项目边界

- `SeewoAutoLogin.Core`：复用的认证、扫码、会话保护、SSO 和系统集成代码。
- `SeewoAutoLogin.App`：独立 WPF 可执行程序。
- 根目录 `SeewoAutoLogin.csproj`：原 ICC-CE 插件入口，继续由宿主加载。
