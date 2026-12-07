using System.Text.Json;

namespace DeepSeekDesktop.Core;

// Blocked counts accounts whose last request was refused for the exit network (for example
// DeepAI Code not_available): the account itself still works, so a retry after changing the
// proxy node stays possible, but the pool is not reported as ready.
public sealed record PoolStatus(int Idle, int Busy, int Error, int Invalid, int Blocked = 0)
{
    public bool HasUsableAccount => Idle > 0 || Busy > 0 || Blocked > 0;
    public bool HasFailures => Error > 0 || Invalid > 0 || Blocked > 0;
    private bool OnlyBlocked => Idle == 0 && Busy == 0 && Blocked > 0;
    public string Title => OnlyBlocked ? "出口网络被拒" : !HasUsableAccount ? "无可用账号" : HasFailures ? "部分账号异常" : "账号已就绪";
    public string Detail => $"账号池：空闲 {Idle} · 忙碌 {Busy} · 错误 {Error} · 不可用 {Invalid}" + (Blocked > 0 ? $" · 出口被拒 {Blocked}。" : "。") +
        (OnlyBlocked ? "本地端口已启动，但上游拒绝了当前出口网络（判定为 VPN 或地区不可用），账号本身未失效；请更换代理节点或出口后重新测试。" :
        !HasUsableAccount ? "本地端口已启动，但当前无法提供对话；请查看登录错误。" :
        "本地端口已启动；真实对话请单独测试。");

    public static PoolStatus Parse(JsonElement value)
    {
        int Read(string name) => value.GetProperty(name).TryGetInt32(out var count) && count >= 0
            ? count : throw new FormatException("账号池状态无效。");
        // Engines and gateways that never report an exit-network refusal omit "blocked".
        int blocked = value.TryGetProperty("blocked", out _) ? Read("blocked") : 0;
        return new(Read("idle"), Read("busy"), Read("error"), Read("invalid"), blocked);
    }
}
