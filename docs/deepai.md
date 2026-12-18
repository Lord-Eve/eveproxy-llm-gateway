# DeepAI Code 原生接入

## 登录和运行

本程序直接通过 C# 访问 DeepAI Code 的认证与模型服务（`https://api.deepai.org/deepai_code/*`）。安装后不依赖 DeepAI Code 官方桌面端、Node 或浏览器常驻，也不读取 `~/.deepai-code` 等其他软件的本地凭据文件。

支持两种登录方式：

1. 浏览器 OAuth / PKCE 登录（推荐）：停止本地服务，在`通道与账号`选择 `DeepAI Code`，点击`+ 添加账号`填写名称，再点击`浏览器登录 DeepAI Code`。程序会在本机回环地址（`127.0.0.1` 随机端口）启动临时回调服务，在官方登录页完成授权后自动通过 `/deepai_code/desktop_auth/exchange/v2/`（若 404 则回退 `/exchange/`）换取并加密保存 `Api-Key`。如浏览器未自动跳回，可直接粘贴完整回调地址或其中的 `code` 到临时授权码框点击`完成登录`。
2. 手动填写 Api-Key：在账号编辑面板下方直接填入自己的 DeepAI Code `Api-Key`，点击`保存账号`即可。修改其他字段时留空表示保留原值。

每次启用一个 DeepAI Code 账号；凭据使用 Windows DPAPI 加密保存。

## 接口与能力

本地服务仅监听 `127.0.0.1`，继续使用本程序独立生成的本地 API Key；上游 `Api-Key` 不会透传给调用本地 API 的客户端。

- `GET /v1/models`：返回上游 `/deepai_code/models` 下发的动态模型目录，并标注免费（`0` Theos）与付费（`N Theos/次`；目录只给 `premier` 不给价格时显示“付费”）、接口类型（`chat` 或 `responses`）、`supports_images`（目录 `input` 含 `image` 为 `true`，只含文本为 `false`，未给出为 `null`）以及 `free`（价格为 `0` 时为 `true`，有价格或 `premier` 时为 `false`，两者都没有时为 `null`）。启动时仅读取模型目录，不发送对话，也不调用 `/theos`。
- `POST /v1/chat/completions`：文本流式与非流式、思考内容（自动归一化上游 `reasoning` / `reasoning_content`）、函数工具声明与结果回传，以及 `user` 消息中的图片（见下文）。仅支持 `/v1/responses` 的模型（如 `gpt-6.2-astra`）在此接口会明确返回 400 提示。
- `POST /v1/responses`：常规对话模型自动桥接至 `/deepai_code/chat/completions` 并输出标准 Responses 事件；标记为 `api=openai-responses` 的模型直接转发至上游 `/deepai_code/responses`（流式模式下先完成工具调用与参数校验再下发事件）。客户端需使用 `store: false` 并回传完整 `input`，不支持 `previous_response_id`；缺少 `encrypted_content` 的历史 `reasoning` 项会在发往无存储上游前自动剔除。
- MCP / Exa 等外部工具继续由原客户端执行；本程序仅转发函数工具调用。音频、文件与结构化输出约束会明确拒绝。

## 图片输入

上游模型目录中大多数模型声明 `input: ["text", "image"]`，官方桌面端与参考实现都按 OpenAI 的 `image_url` 内容块发送 base64 data URL。本程序按与 CodeBuddy / WorkBuddy 相同的规则支持：

- Chat Completions 的 `image_url` 与 Responses 的 `input_image` 内容块，只能放在 `user` 消息中，只接受 base64 data URL（PNG、JPEG、WebP）。桥接 Responses 时 `input_image` 转为 `image_url`；原生 Responses 模型（如 `gpt-6.2-astra`）原样转发 `input_image` 与 `detail`。
- 图片在本机解码检查后才发送：base64 不合法或文件头与声明格式不符时返回 400，不调用上游、不消耗 Theos。本机不限制图片张数和大小，只受 32 MB 请求体约束。目录明确标注只支持文本的模型（如 `glm-5.3`）在本机拒绝图片。网络图片链接与 `file_id` 引用明确拒绝。
- 本地请求体上限由 1 MB 提高到 32 MB，以容纳 base64 图片；排队名额在读取请求体之前占用，最多 8 个请求排队，已满时直接返回 429。
- 本机不限制对话历史条数、工具数量与定义长度、图片张数与大小，客户端发来的内容原样转发；是否超过模型上下文或上游限制由上游判断，超限时返回上游的错误，这种请求可能已经扣了 Theos（未实测）。需要控制长度的客户端应自行截断历史。唯一的本机总量限制是 32 MB 请求体。

## 额度查询与协议边界

- 按需手动查额度：与 WorkBuddy 一致，程序不做自动签到、后台保活、批量注册或号池轮询。仅在你手动点击账号行`查额度`（或编辑面板`查询 Theos 额度`）时访问一次 `GET /deepai_code/theos`，显示当前余额、单次发放额度与刷新时间；若 `/theos` 返回的 `lane_version` 与本程序发送的车道不同，同时提示上游车道已变化。
- 真实机器指纹：`X-DeepAI-Code-Machine` 使用本机真实设备标识（Windows 通过 Win32 API 直接读取 SMBIOS Type 1 UUID，占位值时回落到注册表 `MachineGuid`，不拉起外部 PowerShell 进程）的 lowercase SHA-256 哈希，原始硬件 UUID 不上传也不落盘；不伪造多设备指纹绕过每日设备配额。
- 已知上游限制与风险：
  - 车道版本（`426`）：当前发送 `X-DeepAI-Code-Theos: 9`，对应官方桌面端 0.3.58（2026-12-06 发布）。参考实现记录，上游同日起只接受车道 9，车道 7、8、10 均返回 `426 lane_version_unsupported`，因此 1.2.0 及更早版本的 DeepAI Code 通道已无法使用。上游再次抬升车道时仍会返回 `426`，需更新本程序；本程序不自动试探其他车道。
  - 自证头 `X-DeepAI-Code-Proof`：官方桌面端 0.3.52+ 引入了由随包原生二进制结合私有构建密钥生成的自证头，0.3.58 的实现与调用点未变。参考实现 2026-11-25 实测上游不校验该头，此后没有公开资料表明上游已强制校验。本程序不捆绑也不复制官方专有 helper，不发送该头；如果未来上游强制校验，原生接入可能会被拒绝或受限。
  - 出口网络 / VPN 判定（`not_available`）：上游会对部分机房或 VPN 出口返回 `401 not_available`（按出口 IP 判定，不属于 Api-Key 失效），此时需切换网络或调整`设置与更新`中的上游代理地址。界面状态显示「出口网络被拒」，账号不会被标为失效，「发送测试消息」仍可用于换节点后重新测试。使用 Clash 等工具的 TUN（虚拟网卡）模式时，本程序的直连流量同样会经代理节点发出；机房 IP 的节点通常都会被拒，需在代理工具里为 `deepai.org` 指定上游接受的节点。
  - 社交账号与上下文上限：上游历史上曾收紧非 Google/Apple 社交账号推理（`social_login_required`）。参考实现实测请求体超过约 196 KB（196,608 字节）时，上游会不报错地丢掉开头的系统提示与最早几轮；本程序照常转发，但在运行日志中记录请求体大小（不记录内容）。带图片的请求很容易超过这一阈值，上游对图片是否同样截断尚未验证；长会话请在客户端压缩历史。
  - 请求体形状拒绝：上游以 `400` 拒绝请求体形状（两种已知文案，或只带 `invalid_request_error` 代码）时，本程序去掉扩展字段后重试一次；仍失败则返回上游的错误。

## 来源与验证

协议参考 [2951461586/DeepAICode2API](https://github.com/2951461586/DeepAICode2API)（固定提交 `7cf36e0d57aa281d5ed81254bdc85f64677763ec`，v0.2.6，对应官方桌面端 0.3.58，MIT）与 [REALOIYO/dsh-deepai-connector](https://github.com/REALOIYO/dsh-deepai-connector)（固定提交 `6642f1e6fdc82e071ae80fab89f3c49fbb5b70e4`，MIT），以及官方更新源 `https://downloads.deepai.org/deepai-code/releases/latest.yml` 公布的版本号与更新说明。仅参考其公开的端点、请求头、PKCE 登录与错误语义，在 C# 中独立实现，未引入其运行时、号池、批量注册或自动签到功能。版权与许可证见根目录 `THIRD-PARTY-NOTICES.md`。

`dotnet run --project tests/EveProxy.DeepAiChecks -c Release` 使用模拟 HTTP 响应与本地回环服务验证 OAuth/PKCE、机器指纹过滤、车道 9 请求头与车道漂移提示、错误映射与请求体形状重试、模型目录（图片三态与 `premier`）、手动额度查询、Chat/Responses 流式与非流式、函数工具闭环，以及 Chat、桥接 Responses 与原生 Responses 的图片输入和本地拒绝，不读取真实凭据、不访问真实上游、不消耗额度。真实网页登录、出口网络可用性、车道 9 在真实上游的可用性、图片实际被模型识别的效果、模型权限与额度消耗仍需用户在本机登录后确认。
