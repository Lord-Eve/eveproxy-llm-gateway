# 形式化验证

本目录用 **Lean 4** 证明架构设计的关键性质，用 **TLA+**（TLC 模型检查）穷举检查业务流程的并发与失败路径。用户界面与交互由 `tests/EveProxy.E2E` 的端到端检查覆盖（见文末）。

## 运行

```powershell
python verification/run.py           # 事实一致性 + Lean 证明 + TLC 模型检查
python verification/run.py --lean    # 只检查事实与 Lean
python verification/run.py --tla     # 只运行 TLC
```

- Lean 固定为 4.36.0（`lean/lean-toolchain`）。PATH 中已有匹配版本的 `lake`（例如安装了 elan）时直接使用；否则在 Linux x64 上下载 `toolchain.json` 固定的发布包到 `verification/.tools/` 并校验 SHA-256。Windows 与 macOS 请先安装 [elan](https://lean-lang.org/install)。
- TLC 需要 Java 11 及以上，`tla2tools.jar` 固定为稳定版 1.7.4，同样按 `toolchain.json` 的版本与校验和下载，也可用环境变量 `TLA2TOOLS` 指向本地副本。不使用 1.8.0：它是预发布版，上游会在同一标签下重新发布，文件一变校验就会失败。
- 全部检查只读取仓库文件，不连接任何上游服务、不读取凭据；Lean 构建开启“警告即失败”，源码中不允许出现 `sorry`、`admit` 或 `native_decide`。
- CI：`Windows build and checks` 与 `Release Windows desktop` 工作流的 `formal` 任务在 Ubuntu 上运行同一命令，发布任务依赖其通过。

## Lean：架构设计

### 代码事实

`extract_architecture.py` 读取全部 `.csproj`、`src/` 下的 C# 源码与 `tools/publish-windows.ps1` 中的 `dotnet publish` 命令，生成 `lean/EveProxy/Extracted.lean`（已提交，便于在评审中看到架构变化）。脚本只转录事实，不做判断；找不到的守卫记录为“不存在”。`Conformance.lean` 逐条用 `decide` 检查事实是否符合设计，违反时构建失败并给出规则名。修改项目引用、发布参数、监听地址、鉴权顺序、更新守卫或压缩包校验后：

```powershell
python verification/extract_architecture.py          # 重新生成事实
python verification/extract_architecture.py --check  # CI 用：确认已提交的事实与代码一致
```

### 证明了什么

| 设计 | 文件 | 结论 |
| --- | --- | --- |
| 工程分层：Core → Gateway / Updater → 桌面壳层 → 测试 | `Architecture/Rules.lean` | 依赖图无环；产品代码不依赖测试；更新器只依赖 Core，永远不会加载它要替换的网关或桌面程序；Core、Gateway 及其全部依赖可在 Linux 运行；只有桌面壳层使用 UI 框架、只有 Gateway 托管 HTTP；产品 NuGet 依赖限于白名单（桌面 `WPF-UI`）；桌面与更新器版本一致 |
| 发布方式 | `Architecture/Rules.lean`、`Conformance.lean` | 主程序以依赖框架的单文件发布，应用程序主机只在相对路径 `runtime`（由不含分隔符、冒号和 `..` 的路径段组成）中查找 .NET，从不使用系统或 `DOTNET_ROOT` 中的 .NET；更新器以自包含单文件发布，替换 `runtime\` 不影响执行替换的程序；私有运行时位于安装目录之内，安装、回滚或清理其中任何文件都属于安装目录内的操作，因而被下文的 `settings.dpapi` 安全定理覆盖 |
| 本地 API 信任边界 | `Security/Model.lean` | 所有监听（Kestrel、端口探测、引擎 TOML）都绑定回环；四个 C# 网关在读取请求或写回响应前都先调用 `CheckLocalAccessAsync`；在“本地 Key → 跨源 → 就绪”的检查顺序下，被放行的请求必然携带正确的本地 Key、不来自网页、且服务已就绪，缺少 Key 的调用方无论服务是否就绪都只得到同一个 401；管理 JWT 只发往 `/admin/`，本地 Key 只发往 `/v1/`；引擎 CORS 为空、网页登录被禁用、管理密钥 256 位、本地 Key 192 位 |
| 更新路径 | `Update/Paths.lean`、`Update/Guards.lean` | `UpdatePackage.Within` 的字符串前缀判断（追加分隔符、忽略大小写）恰好等价于“按路径分段严格位于其内”，并给出不追加分隔符时把 `C:\app2` 误判为位于 `C:\app` 之内的反例；从代码实际执行的判断出发证明：`PrepareAsync` 守卫通过后，更新的任何写入、替换、删除以及运行目录清理都不会触及 `settings.dpapi`；`ValidateInstall` 通过后安装目录与更新会话互不重叠 |
| 更新包解压 | `Update/Zip.lean` | 完整包与三个组件包的每个条目、更新清单列出的每个路径都经过同一个逐段校验（提取脚本确认这些调用都存在）；通过校验的 ZIP 条目都解压到暂存目录内且名称不变（`..`、盘符、尾随点与空格、分隔符替换均无法逃逸），并给出未校验条目逃逸的反例；Microsoft 文档列出的全部设备名（含 `COM¹²³`、`LPT¹²³`，任意大小写与扩展名）都会被拒绝 |
| 通道、OAuth、隔离、脱敏与号池隐含不变式 | `Domain/Invariants.lean`、`Conformance.lean` | 切换通道只改 `Provider` 且不丢账号并清除前通道 `startFailure`/重试；`EngineConfig.Render` 只写入 DeepSeek 账号；6 通道排序移动保持长度与成员守恒；网关 HTTP 客户端禁用重定向与 Cookie、清除日志并隐藏 `Server` 头、常量时间校验 Bearer 与 OAuth `state`、OAuth 回调零请求体与 `no-store`/`frame-ancestors 'none'`；CodeBuddy 国内域与 WorkBuddy 国际域严格不交；`LogRedactor` 覆盖全部 10 类敏感字段并按长度降序替换；`UpdateLookup` 资产下载跳转防 SSRF 与 HTTPS 降级；Buddy 号池关闭时双平台单账号与关闭轮询、同 `BuddyUserId` 拒启、无遗留 `X-DeepSeekDesktop-Version` 头、Grok/清言 32 MB 请求体上限及 4 项并发/轮换/信封/有界重试守卫存在 |

## TLA+：业务逻辑

每个模型都按 C# 代码的 await 点划分原子步骤（同一线程上两次 await 之间的代码是一步），用户、操作系统与上游的动作可在任意时刻发生。

| 模型 | 对应代码 | 检查的性质 |
| --- | --- | --- |
| `QingyanScheduler.tla` | `QingyanGateway.HandleAsync` | 同一账号不重叠；排队数不超过上限；任意时间窗口内不超过本机每小时上限；排队超时的请求不会被发送（不回复过时消息）；账号释放或另一账号每小时额度恢复时不会漏唤醒排队请求（`NoMissedWakeup`）；续接的网页会话只发往所属账号；被保留用于续接的网页会话不会变成无人负责删除的孤儿 |
| `ServiceLifecycle.tla` | `MainWindow.Service.cs`、`Initialize`、`QuitAsync`、`EngineHost`、`ServiceLaunch` | 引擎启动/停止互斥；点击停止后始终记住“停止”，与之重叠的启动、`--start-service`、更新恢复与重新启动都不会覆盖；退出不算停止，且程序退出时引擎已停止；自动启动失败不弹窗；只有失败的自动启动才安排重试且次数有上限，停止或退出后不会再有重试拉起服务；每次启动、停止、退出与等待中的重试都会结束 |
| `UpdateInstall.tla` | 更新器 `Program.cs`、`UpdatePackage.InstallAsync`、`UpdateService.ConfirmRestart` | 只替换需要下载的组件中的文件，未变化的组件不受影响；安装运行时组件时，旧运行时中新运行时没有的文件在替换阶段一并删除并纳入备份与回滚；旧程序可能仍在运行时不触碰任何文件；确认完成前被覆盖或删除的原文件始终在备份中；只在一致的安装上启动程序（新版恰好由新文件组成、没有残留的旧补丁，回滚后重启的旧版全部为原文件且运行时完整）；`complete` 意味着新版本已确认运行；更新器必然结束，结果为全部新版、全部原版，或回滚失败时原文件仍在备份中 |
| `GatewaySlot.tla` | `GrokGateway.HandleAsync`、`BuddyGateway`、`DeepAiGateway` | 槽位一旦因 401/403 进入认证失效（`state == 3`），任何此前已在 `gate.WaitAsync` 排队的并发请求拿锁后也不再触达上游、不再扣减本地每小时额度，也不得将 `state` 覆盖回空闲或普通错误 |
| `TokenRotation.tla` | `QingyanClient.CheckAsync`、`GrokClient`、`BuddyClient` | 刷新令牌轮换但本机加密保存失败时，先暂存待落盘凭据并返回 503；后续请求在再次调用上游前必须优先重试保存原旧值到新值的映射，永不静默使用未落盘的轮换令牌 |
| `BuddyPool.tla` | `BuddyGateway.HandleAsync`、`Take`、`React` | 号池因 `11140` 暂停期间绝不派发请求；受限或授权失效账号永不再被调用；冷却中的 `(账号, 模型)` 在重置时刻前不被该模型调用；SSE 流开始后不重发半截流；`14003` 重试固定原账号且不重复扣减配额；单次请求在任意时钟推进下至多尝试 `|Accounts| + 1` 次 |

首行带 `EXPECT:` 的配置必须违反指定性质，用来证明这些性质能发现问题而不是空洞成立：

- `QingyanSchedulerUnfixed.cfg`：修复前的代码，TLC 找到 8 步的会话泄漏反例。
- `QingyanSchedulerNoQuotaWake.cfg`：改为事件唤醒后若不按最早每小时额度恢复时刻唤醒，TLC 违背 `NoMissedWakeup`（`QingyanSchedulerQuotaWake.cfg` 在相同参数下开启定时唤醒并全部通过）。
- `ServiceLifecycleNoStopGuard.cfg`、`ServiceLifecycleNoQuitGuard.cfg`：分别去掉代码中的 `stops == stopRequests` 与 `!quitting` 守卫后，“记住停止”和“退出不改变记忆状态”被违反。
- `ServiceLifecycleNoRetryGuard.cfg`：停止服务时不取消等待中的重试、重试触发时也不核对 `stops` 时，停止之后重试仍会拉起服务，“停止或退出后不再重试”被违反。
- `UpdateInstallLatePrune.cfg`：若等新版确认启动后才删除旧运行时的多余文件，新版启动时旧补丁仍在，补丁号更高时应用程序主机会优先加载它，确认的就不是新运行时，“只在一致的安装上启动”被违反。
- `UpdateInstallUserLaunch.cfg`：已知限制，见下文。
- `GatewaySlotGrok.cfg`：修复前的 `GrokGateway` 仅在 `gate.WaitAsync` 前检查 `state == 3`，并发排队请求穿透认证锁死，违背 `NoUpstreamAfterInvalid`。
- `TokenRotationQingyan.cfg`：修复前的 `QingyanClient` 先改内存且无 `unsaved` 重试，瞬时保存失败后静默使用未落盘令牌，违背 `NoUseOfUnsavedToken`。
- `BuddyPoolNoPauseGuard.cfg`、`BuddyPoolStaleReset.cfg`：分别去掉 `pausedUntil > now` 守卫与单次请求 `tried` 集合后，按预期违背 `NoCallWhilePaused` 和 `BoundedPerRequestAttempts`。

## 本次验证发现并已修复的问题

1. **清言续接会话泄漏**（TLA+）：开启“复用网页会话”时，续接请求会把保留的网页会话从保留表中取出；若客户端在等待账号期间断开，或两次相同请求得到相同回复而覆盖同一保留键，该会话既不在保留表中也不会被删除，永久留在用户的网页历史里。现于请求结束时删除未发送的会话，覆盖保留键时删除被替换的会话；`GatewayChecks` 新增对应回归检查。
2. **更新包设备名校验不完整**（Lean）：校验正则只拒绝 `COM1–9`、`LPT1–9`，未覆盖 Windows 同样保留的 `COM¹²³`、`LPT¹²³`。现已补齐，`UpdateChecks` 新增用例。
3. **读屏软件读不到主内容区**（E2E）：WPF 的 `TabControl` 只经由标签栏中生成的标签项向 UI 自动化暴露页面内容，而主窗口的无边框模板没有标签栏，CI 打印的 UI 自动化树中整个页面区域是一个空的 `Tab` 元素，账号、接入与测试、日志、设置四个页面的全部控件对读屏软件都不存在。现改用 `PageHost`（样式、模板与切页逻辑不变的 `TabControl` 子类）以普通窗格向 UI 自动化直接呈现当前页面；端到端检查首先断言页面内容可达。同一棵树还显示 WPF-UI 的最小化、最大化、关闭按钮没有名称，现于窗口加载后补齐。
4. **读屏软件无法通过 UI 自动化切换页面和清言开关**（E2E）：WPF 的自动化“选择/切换”只改变选中状态而不触发 `Click`，侧栏导航与两个清言开关只响应 `Click`。现同时响应 `Checked`/`Unchecked`，并为仅含图标或布局内容的按钮、输入框补充无障碍名称。
5. **`GrokGateway` 拿锁后漏检 `state == 3` 与启动失败端口泄漏**（TLA+）：修复前仅在 `gate.WaitAsync` 前检查一次 `state == 3`，并发排队请求在首请求返回 401/403 后仍穿透访问上游并覆盖 `state`，且 `StartAsync` 失败未调用 `DisposeAsync()`。现于拿锁后二次核验 `state == 3` 并在 `StartAsync` 失败时清理端口；`GrokChecks` 与 `GatewaySlot.tla` 覆盖回归。
6. **`QingyanClient` 刷新令牌轮换瞬时保存失败后静默使用未落盘令牌**（TLA+）：修复前先改 `account.RefreshToken` 且无 `unsaved` 重试，落盘失败后下次请求直接跳过保存继续使用未落盘令牌或因旧值失配永久失败。现记录 `unsaved`（保留磁盘原值）并在每次 `CheckAsync` 入口优先重试落盘；`GatewayChecks` 与 `TokenRotation.tla` 覆盖回归。
7. **`BuddyClient` HTTP 200 JSON 信封漏解析嵌套 `error.code`**（代码审查）：修复前先用 `BuddyHttp.Code` 只读顶层 `code`，嵌套 `{"error":{"code":"6004"/"11140"}}` 会退化为 502 而不触发冷却或停号。现直接通过 `BuddyErrorDetail.Parse` 读取信封错误码；`BuddyPoolChecks` 覆盖回归。
8. **`BuddyGateway` 单次请求 `6004` 循环在时钟推进下回选已试账号**（TLA+）：修复前仅依赖冷却时刻，B 请求期间若时钟越过 A 的 `resetAt` 且 B 也报 `6004`，同一次请求会回选 A。现于 `HandleAsync`/`Take` 维护单次请求的 `tried` 集合，确保每次请求严格受 `|Accounts| + 1` 次约束；`BuddyPoolChecks` 与 `BuddyPool.tla` 覆盖回归。

## 边界

- Lean 证明针对模型。代码与模型通过提取的事实对应：分层、监听地址、鉴权调用与顺序、凭据路由、更新守卫与解压规则由脚本从源码读取；守卫内部语义（如 `GetFullPath` 产生规范化路径、大小写映射不会把字符映射成 `\`）作为显式前提写在定理中。它不等于对 C# 编译产物的完整验证。
- TLC 在有限参数下穷举（例如 3 个请求、2 个账号、3 次启动），能覆盖这些参数内的全部交错；更大的规模由模型的对称性与归纳论证支持，未做机器证明。
- `UpdateInstallUserLaunch.cfg` 展示了一个设计上未防护的窗口：旧程序退出后、更新器重启新程序前，用户手动双击启动程序，会运行在半新半旧的文件上（文件占用通常会导致更新回滚或提示手动恢复）。窗口通常只有几秒。
- 真实网络、上游协议与账号风控、Windows 文件系统的全部语义、多显示器 DPI 不在形式化范围内。

## 端到端界面检查

`tests/EveProxy.E2E` 只在 Windows 运行，通过 UI Automation 驱动真实的 `EveProxy.exe`，按用户与读屏软件的方式操作。打包脚本在压缩前直接检查待发布的程序目录，并确认检查前后目录内容不变。

```powershell
dotnet run --project tests/EveProxy.E2E -c Release                                  # 驱动编译输出
dotnet run --project tests/EveProxy.E2E -c Release -- --app dist\...\EveProxy.exe
```

每次启动都使用临时数据目录与 DPAPI 加密的虚构设置、空闲回环端口、去掉代理变量，以及一个只报告“发现 99.0.0”且拒绝下载的伪造 `gh`，不连接任何上游、不读取用户设置。剪贴板只在传入 `--clipboard`（CI）时写入。失败时截图与 UI 自动化树保存在 `artifacts/e2e/`，CI 失败时作为工作流产物上传。

覆盖：打包程序只从自身 `runtime\` 加载 .NET 与 WPF、窗口适配屏幕、版本显示、空账号引导、DPAPI 加密落盘、启动时发现新版并跳转、读屏方式切换页面、Key 默认掩码与显示、主题切换与保存、账号校验提示与保存后不显示密码和 device_id、切换通道保留账号、清言开关保存、端口校验与连接提示同步、复制反馈（CI）、最小宽度顶栏不溢出、退出后重开保留设置且不自动启动、关闭到托盘与单实例提示；记住的服务随程序启动、本地 Key / 跨源 / 仅回环监听、探测接口不发对话、停止与手动启动的记忆、退出不算停止、`--tray`、`--start-service` 唤起已运行实例且不改记忆状态、强制结束释放端口；以及每个页面上可交互控件都有无障碍名称。
