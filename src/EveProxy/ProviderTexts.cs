using System.Collections.Generic;
using EveProxy.Core;

namespace EveProxy;

internal static class ProviderTexts
{
    // Default channel order; the list on screen follows Settings.ProviderOrder.
    public static IReadOnlyList<string> OrderedProviders => Providers.DefaultOrder;

    // Second line of a channel row: how its accounts sign in.
    public static string LoginSummary(string provider) => provider switch
    {
        Providers.Qingyan => "refresh_token · 多账号并行",
        Providers.Grok => "xAI 官方页 PKCE 登录",
        Providers.CodeBuddy => "微信 / 手机号登录",
        Providers.WorkBuddy => "Google 账号登录",
        Providers.DeepAi => "OAuth / PKCE 或 Api-Key",
        _ => "邮箱 / 手机号 + 密码"
    };

    // Second line of a row: the sign-in method, or for the active channel what the service is doing with it (§5.3).
    // A failed start in this program is an automatic start, whose reason varies, so the row points to the status bar.
    public static string ChannelSubtitle(string provider, bool hasAccounts, bool active, ServiceVisual visual) =>
        !active ? LoginSummary(provider) + (hasAccounts ? "" : " · 尚无账号")
        : visual switch
        {
            ServiceVisual.Running => "当前服务通道 · 运行中",
            ServiceVisual.Starting => "正在启动…",
            ServiceVisual.Stopping => "正在停止…",
            ServiceVisual.Error => "启动未成功 · 原因见状态栏",
            _ => "已选中 · 启动后使用此通道"
        };
    // The sign-in method inside a sentence, for the empty-account card.
    public static string LoginShort(string provider) => provider switch
    {
        Providers.Qingyan => "浏览器提取的 refresh_token",
        Providers.Grok => "xAI 官方页登录",
        Providers.CodeBuddy => "微信或手机号",
        Providers.WorkBuddy => "Google 账号",
        Providers.DeepAi => "浏览器 OAuth 或 Api-Key",
        _ => "邮箱或手机号与密码"
    };

    public static string ProtocolSummary(string provider) => provider switch
    {
        Providers.DeepAi => "Chat Completions · Responses · Function Tools · 按需查额度",
        Providers.CodeBuddy or Providers.WorkBuddy => "Chat Completions · Responses · Function Tools · 积分查询",
        Providers.Grok => "Chat Completions · 原生 Responses · Function Tools",
        Providers.Qingyan => "Chat Completions · 提示词工具适配 · 多账号并行调度",
        _ => "Chat Completions · Responses · Anthropic 兼容 · 多账号轮询"
    };

    public static string BuddyLoginHelp(string provider) => provider == Providers.CodeBuddy
        ? "使用微信或手机号在国内官方网页授权。默认每次启用一个国内账号（打开号池后可启用多个）；无需安装 CodeBuddy 或 WorkBuddy，授权后可关闭浏览器。"
        : "在国际版官方网页通过 Google 等方式授权。默认每次启用一个国际账号（打开号池后可启用多个）；无需安装 WorkBuddy，授权后可关闭浏览器。";

    public static string CredentialHelpButtonLabel(string provider) => provider switch
    {
        Providers.DeepAi => "DeepAI 登录说明",
        Providers.CodeBuddy or Providers.WorkBuddy => "Buddy 登录说明",
        Providers.Grok => "Grok 登录说明",
        Providers.Qingyan => "如何获取登录态",
        _ => "如何获取 device_id"
    };

    public static string ModelHint(Settings settings) => settings.Provider switch
    {
        Providers.DeepAi => $"默认测试模型：{settings.Model}；客户端请使用 /v1/models 返回的 ID（仅 Responses 模型请走 /v1/responses）。",
        Providers.CodeBuddy or Providers.WorkBuddy => $"默认测试模型：{settings.Model}；客户端请使用当前账号目录中的 ID。",
        Providers.Grok => $"默认测试模型：{settings.Model}；预设目录仅供参考，实际可用性取决于账号订阅资格。",
        _ => $"模型：{settings.Model}（网页端当前默认模式）"
    };

    public static string StartupHint(string provider) => provider switch
    {
        Providers.DeepAi => "启动仅读取模型目录，不发送对话或自动签到；仅手动点击查额度时访问 /theos。",
        Providers.CodeBuddy or Providers.WorkBuddy => "启动仅刷新授权并读取模型目录，不发送对话；同一区域默认启用一个账号，打开号池后可启用多个。",
        Providers.Grok => "回调固定监听 127.0.0.1:56121/callback；启动不发送对话，工具会话依赖 30 分钟内存加密思考缓存。",
        Providers.Qingyan => "支持同时启用多个清言账号并发响应；45 秒首包超时保护避免繁忙时积压旧消息。",
        _ => "固定校验 ds-free-api v0.5.1 SHA-256；启动时后端引擎会登录启用账号并发送一条健康检查消息。"
    };

    public static string InitialModelCatalogStatus(string provider) => provider == Providers.DeepAi
        ? "登录或保存 Api-Key 后可获取 DeepAI Code 模型目录；此操作不发送对话或签到。"
        : "登录后可获取当前地区的模型目录；此操作不发送对话。";

    public static string GuideSteps(string provider) => provider switch
    {
        Providers.DeepAi =>
            "1. 点击“浏览器登录 DeepAI Code”在官方页面完成授权，本机回环回调会自动换取并加密保存 Api-Key；也可直接在表单中手动填写自有 Api-Key。\n" +
            "2. 本程序不依赖官方客户端或 Node，也不读取 ~/.deepai-code。每次启用 1 个账号，仅使用本机真实硬件 UUID 的 SHA-256 哈希作为指纹。\n" +
            "3. 启动与目录刷新不发送对话、不在后台签到；若上游返回 426（车道版本升级）或 not_available（出口网络受限），请查看日志并调整代理或更新程序。",
        Providers.CodeBuddy or Providers.WorkBuddy =>
            "1. 点击登录按钮在官方网页完成授权（国内版支持微信或手机号，国际版支持 Google 等方式），成功后即可关闭浏览器。\n" +
            "2. 国内版与国际版凭据分别通过 DPAPI 加密保存，不可互换；令牌过期自动静默续期，同一区域每次启用 1 个账号。\n" +
            "3. 模型列表与积分查询不发送对话、不领取奖励；标有套餐限制（如 Pro Only）的模型在免费账号调用会返回 11158。",
        Providers.Grok =>
            "1. 点击“登录 / 重新登录 Grok”在 xAI 官方页面授权；若网页显示授权码，也可粘贴到手动授权码输入框完成绑定，无需安装 Grok CLI。\n" +
            "2. 自动回调仅监听 127.0.0.1:56121/callback（5 分钟超时）；若端口被其他程序占用，请先完成或取消其登录。\n" +
            "3. Chat Completions 工具多轮对话依赖内存缓存（最多 128 项 / 30 分钟），重启服务或修改历史后请新建工具会话。",
        Providers.Qingyan =>
            "1. 在浏览器登录 https://chatglm.cn，按 F12 → Application → Cookies 或 Local Storage，复制 chatglm_refresh_token（切勿复制短期 chatglm_token）。\n" +
            "2. 上游轮换令牌时会自动通过 DPAPI 加密更新保存；支持同时启用多个清言账号并行回复。\n" +
            "3. 外部 MCP 工具由客户端执行，本程序仅将清言输出解析转换为标准 tool_calls；切勿将 Token 发到聊天或公开截图。",
        _ =>
            "1. 在浏览器登录 https://chat.deepseek.com，开发者工具 → Network 查看 /api/v0/users/login 请求体中的真实 device_id，请勿填随机字符串。\n" +
            "2. 编辑已有账号时密码与 device_id 留空表示保留原值；更换登录名时需同时重新填写两者。\n" +
            "3. 若上游请求体已加密或出现验证码，本版本暂无法自动绕过，请勿反复重试密码以免触发风控。"
    };

    public static (string Title, string Body) CredentialHelpDialog(string provider) =>
        (CredentialHelpButtonLabel(provider), GuideSteps(provider));
}
