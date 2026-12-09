<div align="center">
  <img src="docs/assets/icon.png" width="72" height="72" alt="EveProxy Icon" />
  <h1>EveProxy</h1>
  <p>面向 Windows 11 x64 的本地多通道 AI 接口网关，在 <code>127.0.0.1</code> 提供统一的 OpenAI 兼容 API</p>
  <p>
    <a href="https://github.com/Lord-Eve/eveproxy-llm-gateway/actions/workflows/windows.yml"><img src="https://github.com/Lord-Eve/eveproxy-llm-gateway/actions/workflows/windows.yml/badge.svg" alt="Windows build and checks" /></a>
    <a href="https://github.com/Lord-Eve/eveproxy-llm-gateway/releases"><img src="https://img.shields.io/github/v/release/Lord-Eve/eveproxy-llm-gateway?label=release" alt="Release" /></a>
    <img src="https://img.shields.io/badge/platform-Windows%2011%20x64-4263EB" alt="Windows 11 x64" />
    <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPL--3.0-blue" alt="GPL-3.0" /></a>
  </p>
</div>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/preview-dark.png" />
    <source media="(prefers-color-scheme: light)" srcset="docs/assets/preview-light.png" />
    <img src="docs/assets/preview-light.png" width="960" alt="EveProxy 主界面预览" />
  </picture>
</p>

<details>
  <summary>展开同时查看「晴空浅色」与「夜空深色」双主题界面</summary>
  <br />
  <table>
    <tr>
      <th width="50%">晴空浅色（Clear Sky）</th>
      <th width="50%">夜空深色（Night Sky）</th>
    </tr>
    <tr>
      <td><img src="docs/assets/preview-light.png" alt="EveProxy 晴空浅色主题" /></td>
      <td><img src="docs/assets/preview-dark.png" alt="EveProxy 夜空深色主题" /></td>
    </tr>
  </table>
</details>

## 简介

EveProxy（原 DeepSeek Desktop）是一个自包含的 Windows 11 桌面网关程序，集中管理多个上游通道的登录凭据与会话调度，在本机 `127.0.0.1` 暴露标准 OpenAI 兼容端点，可直接填入 Cherry Studio、AstrBot、Eve pet、tibo watch 等客户端使用。

完成首次网页授权或填入账号凭据后，日常使用只需运行本程序，不需要一直开着浏览器，也无需安装 Node、Python、官方 CLI 或 .NET 运行时。账号令牌、本地 API Key 与界面配置均通过当前 Windows 用户的 DPAPI 加密保存在本机私有目录。

## 支持通道一览

同一时刻运行选定的一个通道，切换通道时其余平台的账号与配置自动保留：

| 服务通道 | 登录与凭据 | 默认模型 | 本地支持接口 | 工具调用与额度说明 | 接入文档 |
| --- | --- | --- | --- | --- | --- |
| `DeepAI Code` | 浏览器 OAuth / PKCE 或手动 `Api-Key` | `glm-5.3-flash` | `/v1/models`<br>`/v1/chat/completions`<br>`/v1/responses` | 协议车道 9（对应官方 0.3.58）；支持思考归一化、函数工具与图片输入；仅手动点按钮时查 Theos 额度，不自动签到 | [DeepAI Code 说明](docs/deepai.md) |
| `CodeBuddy（国内版）` | 浏览器微信 / 手机号登录 | `deepseek-v4.1-flash` | `/v1/models`<br>`/v1/chat/completions`<br>`/v1/responses` | 动态模型目录（带套餐标注）、思考、函数工具与图片输入；手动查积分 | [Buddy 说明](docs/buddy.md) |
| `WorkBuddy（国际版）` | 浏览器 Google 账号登录 | `deepseek-v4.1-flash` | `/v1/models`<br>`/v1/chat/completions`<br>`/v1/responses` | 与国内版分别保存令牌与区域端点；手动查积分 | [Buddy 说明](docs/buddy.md) |
| `Grok OAuth` | xAI 官方页 PKCE 登录（兼容粘贴授权码） | `grok-build` | `/v1/models`<br>`/v1/chat/completions`<br>`/v1/responses` | 原生函数工具；内存缓存加密思考（最多 128 条 / 30 分钟） | [Grok 说明](docs/grok.md) |
| `智谱清言` | 浏览器提取 `chatglm_refresh_token` | `qingyan-default` | `/v1/models`<br>`/v1/chat/completions` | 多账号并行、防积压超时、提示词桥接外部 MCP 工具、可选会话续接 | [清言说明](docs/qingyan.md) |
| `DeepSeek` | 邮箱/大陆手机号 + 密码 + 真实 `device_id` | `deepseek-default` | `/v1/models`<br>`/v1/chat/completions`<br>`/v1/responses` · Anthropic | 托管固定版 `ds-free-api v0.5.1`，多账号轮询，启动时发送健康检查消息 | [DeepSeek 说明](docs/deepseek.md) |

Exa MCP 等外部工具统一由接入客户端自身托管和执行；EveProxy 只负责转发标准函数工具声明与 `tool_calls`，不读取客户端工具密钥。

### 免费模型标注

各网关 `GET /v1/models` 返回的每个模型都带 `free` 字段：`true` 表示调用不消耗付费额度，`false` 表示目录明确标价或有套餐限制，`null` 表示上游没有说明。只有上游给出明确依据时才标为免费，未标明的模型不会被当成免费：

| 服务通道 | `free` 的依据 |
| --- | --- |
| `DeepAI Code` | 目录价格 `theosPerRequest` 为 0 时为 `true`；有价格或标记 `premier` 时为 `false`；两者都没有时为 `null` |
| `CodeBuddy` / `WorkBuddy` | 目录不给价格。带“Pro Only”等套餐层级的为 `false`（免费账号调用会报 11158）；国内版“订阅优先”只影响排队，与无标注的模型一样为 `null` |
| `Grok OAuth` | 预设目录，能否调用取决于 xAI 订阅，均为 `null` |
| `智谱清言` / `DeepSeek` | 网页版本身免费，按 `true` 计；DeepSeek 引擎的模型列表不带该字段，由程序内探测按免费汇总 |

`接入与测试`页的`探测 /v1/models（不发对话）`会汇总免费、付费与未标明的数量并列出免费模型；`模型与通道参数`中可打开`隐藏付费模型`，下拉列表只隐藏明确付费的模型，未标明的仍会列出。以上判断都来自模型目录，不发送对话、不消耗额度；免费模型实际能否调用（例如 DeepAI Code 的出口网络限制、账号状态）仍以真实请求为准。

## 快速上手

1. 前往 [Releases](https://github.com/Lord-Eve/eveproxy-llm-gateway/releases) 下载最新的 `EveProxy-{版本}-win-x64.zip`，完整解压到当前用户可写的固定目录，运行 `EveProxy.exe`（不要单独移走主程序，同级 `engine/` 与 `runtime/` 目录需保留在原位）。
2. 在左侧`通道与账号`选择要使用的服务通道，点击`+ 添加账号`完成官方浏览器授权或填入凭据。各通道取凭据的具体步骤与上游限制可直接展开界面底部的`凭据获取方式与协议边界`查看。
3. 点击右上角`启动服务`。状态变为运行中后，点击顶栏的`复制地址`与`复制 Key`填入客户端；也可切到`接入与测试`页先点`探测 /v1/models（不发对话）`，再按需点`发送测试消息`实测真实回复。

默认连接参数：

| 配置项 | 默认值与填写提示 |
| --- | --- |
| 接口协议 | OpenAI 兼容 |
| Base URL | `http://127.0.0.1:22217/v1`（若客户端会自动补 `/v1`，请填 `http://127.0.0.1:22217`，避免拼成 `/v1/v1`） |
| API Key | 首次启动随机生成，在顶栏点击`复制 Key`获取；在`设置与更新`重新生成后需同步更新客户端 |
| 监听范围 | 仅监听本机 `127.0.0.1`；WSL、Docker 容器或局域网其他机器中的 `127.0.0.1` 指向其自身，未开放局域网直连 |

终端自检示例（会向当前启用账号发送一条真实对话，请在本地终端填入自己的 Key）：

```powershell
$headers = @{ Authorization = 'Bearer <从顶栏复制的 Key>' }
$body = @{
    model = 'glm-5.3-flash'
    messages = @(@{ role = 'user'; content = '你好' })
    stream = $false
} | ConvertTo-Json -Depth 5
Invoke-RestMethod 'http://127.0.0.1:22217/v1/chat/completions' `
    -Method Post -Headers $headers -ContentType 'application/json; charset=utf-8' `
    -Body ([Text.Encoding]::UTF8.GetBytes($body))
```

## 状态记忆、静默启动与软件内更新

关闭窗口时程序静默收起到系统托盘，双击托盘图标恢复主界面；点击左下角`退出程序`会一并停止本地网关与后端引擎。

程序会记住上次的服务运行意愿（`ServiceDesired`）：点击`启动服务`成功后，下次打开程序或重启电脑后拉起程序会自动恢复当前通道；主动点击`停止服务`后下次不再自动拉起。自动恢复（包括开机启动和 `--start-service`）失败时不弹窗打断，错误信息留在顶栏与`运行日志`中：

- 连接不上上游（网络或本机代理还没就绪），或 DeepAI Code 判定当前出口不可用时，依次在 10、20、30、60、60 秒后自动重试，最多 5 次、共约 3 分钟。等待期间顶栏显示`等待自动重试`，可点`重新启动`立即重试，或点`取消重试`（托盘菜单的`停止服务`同样有效）放弃并记住为停止；切换通道或退出程序也会取消。
- 端口被占用、授权失效或被拒、设置有误、DeepSeek 引擎退出（重复登录可能触发账号风控）以及等满 3 分钟的启动超时不会重试，修正后点`重新启动`即可。

### 开机自动启动

`设置与更新` → `版本更新与本机数据`中的`开机自动启动`开关默认关闭，打开后立即生效，不需要点`保存设置`：

- 打开时在当前用户的启动项（注册表 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`，值名 `EveProxy`）写入 `"<软件目录>\EveProxy.exe" --tray`，登录 Windows 后程序在系统托盘静默启动，本地服务按上面的运行意愿恢复：退出前在运行就自动拉起，主动停止过就保持停止。只写当前用户的启动项，不需要管理员权限，不创建任务计划。
- 关闭时只删除这一项；启动项本来就不存在也视为已关闭。
- 开关显示的是 Windows 中启动项的实际状态，不是程序自己记的设置，每次切回窗口时重新读取。在任务管理器或系统设置的“启动应用”中禁用后，开关显示为关闭并注明原因，再打开会重新启用。软件目录移动过或另一份副本登记过时，会显示启动项实际指向的位置（文件不存在时一并注明），打开开关即改为当前程序。
- 只有在默认数据目录下运行 `EveProxy.exe` 时才能使用此开关；设置了 `EVEPROXY_DATA_DIR` 等自定义数据目录时，开机启动无法带上该环境变量，开关不可用，请用下面的参数配合任务计划自行配置。
- 删除软件目录前请先关闭此开关，否则会留下一条指向已删除程序的启动项。软件内更新保持文件名和目录不变，启动项无需改动。

开机时网络或代理晚于本程序就绪的情况由上面的自动重试处理；需要更长的等待、以其他参数启动，或使用自定义数据目录时，可以不用上面的开关，改用系统任务计划或开机脚本，传入以下启动参数：

| 参数 | 行为说明 |
| --- | --- |
| `--start-service` | 本次启动立即拉起服务，不改写原保存的意愿状态；若实例已在运行，则通过本机命名事件信号通知运行中的实例启动服务（已在运行则不做任何事），不弹窗、不显示窗口，新进程立即退出。 |
| `--tray` | 启动时不弹出主窗口，仅驻留系统托盘；若实例已在运行则静默退出。 |

```powershell
EveProxy.exe --start-service --tray
```

开机瞬间系统网络可能尚未就绪，脚本可等待网络连通后再启动，或在首次失败后再次执行 `--start-service` 让运行中的实例重试一次。新进程的退出码不代表本地服务状态，脚本判断就绪请以 `http://127.0.0.1:22217/v1/models`（或所改端口）是否正常响应为准。

软件内更新位于`设置与更新` → `版本更新与本机数据`（0.4.0 及以上版本可用）。程序直接读取 GitHub 发布页的跳转来检查新版（不调用 GitHub API，失败时自动重试，仍不成功再改用本机已登录的 GitHub CLI `gh`），下载更新包仍通过 `gh`。发布页除完整压缩包外，还提供程序、运行时、引擎三个组件包和一份列出每个文件 SHA-256 的更新清单：程序先下载清单，比对本机 `runtime/` 与 `engine/` 中的文件，只下载有变化的组件（平时只有约 9 MB 的程序包；升级 .NET 补丁时另需约 83 MB 的运行时包，升级引擎时另需约 12 MB 的引擎包），逐文件校验后退出主进程，由独立的 `EveProxy.Updater.exe` 替换文件并重新启动，失败时自动尝试回滚备份。安装运行时组件时，旧运行时中新运行时没有的文件会在替换阶段一并删除（同样先备份，失败时随回滚恢复），新版因此只会在新的运行时上启动和确认。发布页缺少组件包时，退回下载完整压缩包与 `.sha256` 校验文件。从 1.0.3 及更早版本更新时仍会下载一次完整压缩包，此后改为按组件更新。若在 Clash TUN 等透明代理下遇到下载停在 0%，可在`设置与更新`填入本地 HTTP 代理端口（例如 `http://127.0.0.1:7897`）后重试。程序、发布包和数据目录自 1.3.0 起统一使用 EveProxy 名称（数据目录自 1.2.3 起）：1.2.2 及更早版本在软件内先更新到 1.2.3 过渡版，再从过渡版更新到最新版，全程保留全部加密账号；更新后软件目录中的 `DeepSeekDesktop.exe` 会换成 `EveProxy.exe`，需要把自己的快捷方式和开机启动脚本改指向新文件名。

## 凭据安全与本地存储边界

- 默认数据目录为 `%LOCALAPPDATA%\EveProxy`（1.2.2 及更早版本使用 `%LOCALAPPDATA%\DeepSeekDesktop`，1.2.3 起在首次正常启动时整体移动过去，账号无需重新登录），目录关闭权限继承，仅授予当前 Windows 用户访问权限。需要多开隔离测试时，可在启动前设置环境变量 `EVEPROXY_DATA_DIR`（旧名 `DEEPSEEK_DESKTOP_DATA_DIR` 仍然有效）指向独立路径。
- 全部账号凭据、本地 API Key 与设置保存在 `settings.dpapi` 中，使用当前 Windows 用户的 DPAPI 加密，不含硬编码密钥；配置文件损坏或无法解密时直接报错退出，不会静默清空已有账号。
- 不读取 `~/.deepai-code`、Cherry Studio、Grok CLI 或浏览器配置目录中的凭据，不捆绑自动签到、批量注册或设备指纹伪造逻辑。
- 本地 API 仅绑定 `127.0.0.1`，客户端调用 Key 与读取 Rust 引擎状态的一次性内部管理凭据分离，并锁死上游引擎自带的网页控制台入口。
- DeepSeek 通道运行时所需的临时 TOML 配置与原始引擎日志写在私有子目录 `runtime/<随机ID>/`，停止服务时删除；Windows Job Object 确保主程序异常退出时同步终止后端子进程（该机制不防御同一 Windows 用户权限下的恶意进程）。
- `engine/ds-free-api.exe` 每次启动前核对固定 SHA-256。预编译发布包未做商业代码签名，首次运行可能触发 Windows SmartScreen 未知发布者提示。

## 从源码构建与验证

在 Windows 11 x64 安装 .NET 10 SDK 与 Python 3.11+（仅本地协议契约检查使用）后，在仓库根目录执行完整检查与打包：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\publish-windows.ps1
```

日常开发可按模块单独运行回归检查（全部使用虚构凭据、临时目录与本地模拟上游，不连接真实账号、不消耗额度）：

```powershell
dotnet run --project tests/EveProxy.Checks -c Release
dotnet run --project tests/EveProxy.WindowsChecks -c Release
dotnet run --project tests/EveProxy.GatewayChecks -c Release
dotnet run --project tests/EveProxy.GrokChecks -c Release
dotnet run --project tests/EveProxy.BuddyChecks -c Release
dotnet run --project tests/EveProxy.DeepAiChecks -c Release
dotnet run --project tests/EveProxy.UiChecks -c Release
dotnet run --project tests/EveProxy.UpdateChecks -c Release
dotnet run --project tests/EveProxy.E2E -c Release
```

形式化验证（Lean 证明架构设计，TLA+ 模型检查服务启停、软件内更新与清言调度；需要 Python 与 Java 11+，Lean 由 elan 或脚本按固定版本获取），详见 [形式化验证](verification/README.md)：

```powershell
python verification/run.py
```

DeepSeek 固定引擎契约检查：

```powershell
dotnet run --project tests/EveProxy.Checks -c Release -- --fixture fixture.toml
python tests/engine_contract.py --engine engine/ds-free-api.exe --config fixture.toml
```

工程分层与发布流程详见 [架构与维护](docs/architecture.md)，历次版本的自动检查与本机实测边界详见 [验证记录](docs/validation.md)。自动检查与 CI 通过不替代真实 Win11 多显示器交互验收，也不代表上游网页登录风控、验证码或免费额度长期不变。

## 许可证与致谢

本项目按 [GPL-3.0](LICENSE) 开源发布。界面组件（WPF-UI，MIT）、各通道参考的开源协议实现以及固定版 `ds-free-api` 引擎的版权声明、锁文件与完整对应源码见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) 与 `vendor/engine-lock.json`（安装包根目录为 `engine-lock.json`）。
