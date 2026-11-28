# SeewoAutoLogin 独立桌面应用

此项目生成可独立运行的 Windows WPF 程序，不加载 InkCanvas Plugin SDK。

## 构建

```powershell
dotnet build SeewoAutoLogin.App.csproj -c Release
dotnet publish SeewoAutoLogin.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

GitHub Actions 会构建插件和桌面应用，并发布一个可下载的 `win-x64` 自包含构建产物（保留 14 天）。

## 功能

- 希沃账号密码登录与账号列表管理
- 希沃官方二维码登录、扫码凭据 DPAPI 保护及自动令牌刷新
- 本地 SSO 网关（TCP 24300）
- 账号列表轮换（4 / 6 个账号一组）
- EasiAgent 启动阻止与 EasiNote UcHost 登录代理
- 导入原 ICC-CE 插件配置
- 独立应用密码保护

## 运行约束

- 仅支持 Windows；当前目标框架为 `.NET 6 Windows 10.0.19041`。
- 配置保存在 `%AppData%\SeewoAutoLogin\config.json`。
- 扫码凭据继续使用 `%LocalAppData%\ICC-CE\SeewoAutoLogin\Sessions` 中的当前用户 DPAPI 数据，以兼容插件已有扫码会话。
- SSO 网关固定监听 TCP 24300。插件宿主与桌面应用不能同时监听该端口；需要使用独立版时，请先停止 ICC-CE 插件提供的 SSO 服务。
- 若启用了 UcHost 接管，正常退出应用时会恢复接管前的配置；异常断电或强制结束进程时应重新启动应用或手动关闭接管以恢复。


## UI 技术栈

独立桌面应用界面使用 [WPF UI](https://github.com/lepoco/wpfui) 3.0.5（Fluent Design），包含 FluentWindow、Fluent 主题资源、图标控件与卡片式布局。该版本支持当前 .NET 6 Windows 目标框架。
