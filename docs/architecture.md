# 架构与维护

## 模块与数据流

```text
EveProxy 桌面壳层 (WPF / .NET 10 / WPF-UI)
  │
  ├─ %LOCALAPPDATA%\DeepSeekDesktop\settings.dpapi (当前用户 DPAPI + 私有 ACL)
  │
  ├─ 进程内 C# 本地网关 (DeepSeekDesktop.Gateway / ILocalGateway)
  │    ├─ 127.0.0.1:22217/v1 ──► 接入客户端 (独立本地 API Key)
  │    └─ 智谱清言 / Grok OAuth / CodeBuddy / WorkBuddy / DeepAI Code 上游
  │
  └─ Windows Job Object 托管子进程 + 私有临时 TOML (runtime/<随机ID>/)
       └─ ds-free-api v0.5.1 (固定 SHA-256 校验)
            ├─ 127.0.0.1:22217/v1 ──► 接入客户端
            └─ DeepSeek 网页接口
```

工程分层：

- `src/DeepSeekDesktop.Core`：设置模型与校验、TOML 生成、内部管理 JWT、日志脱敏、更新包计划与校验；不依赖 Windows UI，可在 Linux 运行核心检查。
- `src/DeepSeekDesktop.Gateway`：通用回环监听与 SSE/OAuth 基础设施（`GatewayInfrastructure`、`OpenAiSse`、`LoopbackOAuth`），以及清言、Grok、CodeBuddy/WorkBuddy、DeepAI Code 四套协议实现。
- `src/DeepSeekDesktop`：Fluent 桌面窗口、托盘托管、Windows DPAPI/ACL 私有存储、`EngineHost` 后端生命周期管理与软件内更新调度。
- `src/DeepSeekDesktop.Updater`：无第三方 UI 框架依赖的独立自包含更新器，在主进程退出后执行目录校验、替换、失败回滚与重启。

发布包布局：`DeepSeekDesktop.exe` 是依赖框架的单文件程序（本项目代码与 WPF-UI，约 7 MB），其应用程序主机只在同级 `runtime\` 中查找 .NET（`AppHostDotNetSearch=AppRelative`、`AppHostRelativeDotNet=runtime`），不使用系统安装的 .NET 或 `DOTNET_ROOT`，用户无需另装运行时。`runtime\` 由 `tools/prepare-runtime.ps1` 将 `vendor/runtime-lock.json` 固定版本的官方 Windows Desktop 与 ASP.NET Core 运行时压缩包（SHA-512 校验）合并为标准 .NET 安装布局。`DeepSeekDesktop.Updater.exe` 仍是裁剪后的自包含单文件，不加载它要替换的 `runtime\`。注意它与数据目录下存放引擎临时配置的 `runtime\<随机ID>\` 是两个不同的目录。

桌面端不使用外部网页控制台。读取 Rust 引擎账号池与统计时，每次启动生成一次性随机内部管理凭据；供外部客户端调用的本地 API Key 与内部管理凭据严格分离。运行时产生的临时 TOML 配置与引擎日志保存在 `runtime/<随机ID>/`，停止服务时删除；若进程被强制终止，Windows Job Object 会一并结束子进程，残留临时目录在下次启动时清理。

## 回归检查边界

- `tests/DeepSeekDesktop.Checks`：设置序列化、TOML 转义、JWT、脱敏与更新校验逻辑。
- `tests/DeepSeekDesktop.WindowsChecks`：Windows DPAPI 往返、私有目录 ACL、损坏配置保护与 Job Object 联动退出。
- `tests/engine_contract.py`：启动真实的固定版本 `ds-free-api` 连接本地模拟上游，验证接口契约（不使用真实账号）。
- `tests/DeepSeekDesktop.GatewayChecks` / `GrokChecks` / `BuddyChecks` / `DeepAiChecks`：各 C# 通道的本地回环鉴权、OAuth PKCE、流式转换与函数工具闭环（全部连接模拟上游）。
- `tests/DeepSeekDesktop.UiChecks`：WPF 视觉树布局、双主题资源绑定、剪贴板占用重试与状态机约束。
- `tests/DeepSeekDesktop.UpdateChecks` 与 `tests/release-workflow-checks.ps1`：临时目录更新替换、占用回滚、运行时补丁更新后清理旧版本文件、组件包与完整包一致，以及 GitHub Release 工作流（含组件包与清单）防覆盖逻辑。清单解析、按已安装文件选择组件、组件包逐文件校验由核心检查覆盖。
- `tests/DeepSeekDesktop.E2E`：通过 UI 自动化驱动打包后的真实程序，覆盖首次运行、读屏方式导航、账号与设置校验、通道切换、最小宽度布局、托盘与单实例、服务启停与记忆、`--tray` / `--start-service`、本地 API 鉴权与仅回环监听，以及控件无障碍名称（临时数据目录、虚构凭据、伪造 `gh`）。
- `verification/`：Lean 证明分层与依赖、本地 API 信任边界、更新路径不触及 `settings.dpapi`、安装目录与更新会话不重叠、ZIP 条目不逃逸；事实由脚本从工程与源码提取。TLA+ 模型检查服务启停与 `ServiceDesired` 记忆、三进程更新与回滚（含把删除旧运行时多余文件纳入替换事务）、清言调度与会话续接。详见 [形式化验证](../verification/README.md)。
- 真实 Win11 多显示器 DPI、托盘交互及真实上游账号登录、验证码与额度表现仍须人工验收。

## 发布维护

升级 .NET 补丁时，按 [.NET 10 发布元数据](https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json) 同步修改 `vendor/runtime-lock.json` 的版本、两个 `win-x64` 运行时压缩包地址与 SHA-512。

1. 同步更新 `src/DeepSeekDesktop/DeepSeekDesktop.csproj` 与 `src/DeepSeekDesktop.Updater/DeepSeekDesktop.Updater.csproj` 的 `<Version>`、`CHANGELOG.md` 以及 `docs/releases/v版本.md`。
2. 合并至 `main`，等待 `Windows build and checks` 工作流通过。
3. 创建并推送同名版本 tag（如 `v0.7.0`）。
4. `Release` 工作流重新执行全部检查与打包，上传完整压缩包 `DeepSeekDesktop-{version}-win-x64.zip` 与 `.sha256`，以及软件内更新使用的三个组件包（`-app.zip`、`-runtime.zip`、`-engine.zip`）和更新清单 `.manifest.json`，并创建正式版 Release。打包脚本用客户端自身的代码确认三个组件包合起来与完整压缩包逐文件一致。补传缺失资产时不覆盖已发布文件：缺少组件包时，只在其文件与已发布清单一致时补传；缺少清单时，只在已发布的组件包与重建结果一致时补传，且清单最后上传。

发布资产附带桌面端源码、锁定的引擎源码归档（`vendor/*-source.tar.gz`）与第三方许可证声明。已发布的 tag 和资产不可覆盖；修复问题时递增版本号。
