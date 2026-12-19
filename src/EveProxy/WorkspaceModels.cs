using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using EveProxy.Core;
using EveProxy.Gateway;

namespace EveProxy;

// One row of the channel list (§3, §5.3). Position is the row's place in the user's order; the chip colour
// belongs to the channel, so it moves with the row.
public sealed record ProviderChannelItem(string Provider, string Name, int EnabledCount, bool IsActive)
{
    public int Position { get; init; } = 1;
    public bool HasAccounts { get; init; } = true;
    public string Subtitle { get; init; } = "";
    // The active channel after a failed start, and the active channel while the service runs.
    public bool IsFault { get; init; }
    public bool IsLive { get; init; }
    public string Number => Position.ToString("00", CultureInfo.InvariantCulture);
    public Brush ChipBrush => ThemePalette.ChipBrush(Provider);
    // One light per enabled account, at most four.
    public Visibility Led1 => Led(1);
    public Visibility Led2 => Led(2);
    public Visibility Led3 => Led(3);
    public Visibility Led4 => Led(4);
    private Visibility Led(int n) => EnabledCount >= n ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ActiveDotVisibility => IsActive ? Visibility.Visible : Visibility.Collapsed;
    public override string ToString() => Name;
}

public static class AccountDisplay
{
    public static Dictionary<string, string> SessionQuotas { get; } = new(StringComparer.Ordinal);
    public static int CurrentHourlyQuota { get; set; } = 10;

    public static string SafeMetadata(Account account) => account.Provider switch
    {
        Providers.DeepAi => account.AccessToken.Length >= 16
            ? (account.Login.Length > 0 ? $"{MaskIdentity(account.Login)} · Api-Key 已保存" : "Api-Key 已加密保存")
            : "尚未配置 Api-Key",
        Providers.CodeBuddy or Providers.WorkBuddy => account.RefreshToken.Length >= 16
            ? $"{(account.BuddyDomain.Length > 0 ? account.BuddyDomain : "官方网页")} · OAuth 已授权"
            : "尚未完成浏览器授权",
        Providers.Grok => account.RefreshToken.Length >= 16 ? "auth.x.ai · OAuth 已授权" : "尚未登录 Grok",
        Providers.Qingyan => account.RefreshToken.Length >= 16 ? "refresh_token 已加密保存" : "尚未填写登录态",
        _ => account.Login.Length > 0 ? $"{MaskIdentity(account.Login)} · 独立 device_id" : "尚未填写登录信息"
    };

    // Account card, first line: who the account is, never any part of a secret. Token-only accounts show a short
    // fingerprint (the start of the token's SHA-256) so two of them can be told apart.
    public static string MaskedIdentity(Account account) => account.Provider switch
    {
        Providers.DeepAi => account.Login.Length > 0 ? MaskIdentity(account.Login) : account.AccessToken.Length >= 16 ? "Api-Key " + Fingerprint(account.AccessToken) : "未配置 Api-Key",
        Providers.CodeBuddy or Providers.WorkBuddy => account.BuddyUserId.Length > 0 ? "用户 " + MaskIdentity(account.BuddyUserId)
            : account.RefreshToken.Length >= 16 ? "令牌 " + Fingerprint(account.RefreshToken) : "尚未授权",
        Providers.Grok => account.RefreshToken.Length >= 16 ? "xAI " + Fingerprint(account.RefreshToken) : "尚未登录",
        Providers.Qingyan => account.RefreshToken.Length >= 16 ? "token " + Fingerprint(account.RefreshToken) : "尚未填写 token",
        _ => account.Login.Length > 0 ? MaskIdentity(account.Login) : "尚未填写登录名"
    };

    // Account card, start of the second line: what kind of credential is saved.
    public static string CredentialLabel(Account account) => account.Provider switch
    {
        Providers.DeepAi => account.AccessToken.Length >= 16 ? "Api-Key 已保存" : "尚未配置 Api-Key",
        Providers.CodeBuddy or Providers.WorkBuddy => account.RefreshToken.Length >= 16
            ? $"{(account.BuddyDomain.Length > 0 ? account.BuddyDomain : "官方网页")} · OAuth 已授权"
            : "尚未完成浏览器授权",
        Providers.Grok => account.RefreshToken.Length >= 16 ? "auth.x.ai · OAuth 已授权" : "尚未登录 Grok",
        Providers.Qingyan => account.RefreshToken.Length >= 16 ? "refresh_token 已加密保存" : "尚未填写登录态",
        _ => account.Login.Length > 0 ? "独立 device_id" : "尚未填写登录信息"
    };

    // CodeBuddy / WorkBuddy pool state while the service runs (account id → 可用 / 冷却到 HH:MM（模型） / 授权失效),
    // filled from the gateway on each status poll and cleared when the service stops.
    public static Dictionary<string, string> PoolStates { get; } = new(StringComparer.Ordinal);

    public static string CardSubtitle(Account account) => CredentialLabel(account) + " · " + StateLabel(account);

    public static string StateLabel(Account account)
    {
        if (Providers.IsBuddy(account.Provider) && account.BuddyRestricted && !account.Enabled) return "受限需申诉";
        if (account.Enabled && Providers.IsBuddy(account.Provider) && PoolStates.TryGetValue(account.Id, out var live)) return live;
        return account.Enabled ? "已启用" : "已停用";
    }

    // One account's line for the list: the soonest-ending cooldown, with how many other models also cool.
    public static string PoolStateText(BuddyAccountStatus status, DateTimeOffset? pausedUntil) => status.State switch
    {
        BuddyAccountState.Restricted => "受限需申诉",
        BuddyAccountState.Invalid => "授权失效",
        BuddyAccountState.Cooling => $"冷却到 {BuddyGateway.FormatLocal(status.Cooldowns[0].Until)}（{status.Cooldowns[0].Model}{(status.Cooldowns.Count > 1 ? $" 等 {status.Cooldowns.Count} 个模型" : "")}）",
        _ => pausedUntil is { } until ? $"号池暂停到 {BuddyGateway.FormatLocal(until)}" : "可用"
    };

    // The quota tag is DeepAI Code's (§3); other channels show one only after a balance query returned a value.
    public static bool ShowsQuota(Account account) =>
        account.Provider == Providers.DeepAi || SessionQuotas.TryGetValue(account.Id, out var cached) && cached.Length > 0;

    private static string Fingerprint(string secret) =>
        "••••" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)))[..4].ToLowerInvariant();

    public static string QuotaLabel(Account account, int hourlyQuota)
    {
        if (SessionQuotas.TryGetValue(account.Id, out var cached) && cached.Length > 0)
            return cached;
        return account.Provider switch
        {
            Providers.DeepAi => "Theos 按需查询",
            Providers.CodeBuddy or Providers.WorkBuddy => "积分按需查询",
            Providers.Grok => "官方订阅额度",
            _ => $"上限 {hourlyQuota} 次/时"
        };
    }

    private static string MaskIdentity(string raw)
    {
        string text = raw.Trim();
        if (text.Length <= 4) return text;
        int at = text.IndexOf('@');
        if (at > 2) return text[..2] + "•••" + text[at..];
        if (text.Length == 11) return text[..3] + "••••" + text[7..];
        return text[..Math.Min(3, text.Length)] + "•••";
    }
}

public sealed class AccountMetadataConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Account a ? AccountDisplay.SafeMetadata(a) : "";
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class AccountQuotaVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Account a && (Providers.IsBuddy(a.Provider) || a.Provider == Providers.DeepAi)
            ? Visibility.Visible
            : Visibility.Collapsed;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class AccountQuotaActionLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Account a && a.Provider == Providers.DeepAi ? "查额度" : "查积分";
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class AccountQuotaBadgeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Account a ? AccountDisplay.QuotaLabel(a, AccountDisplay.CurrentHourlyQuota) : "";
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class AccountIdentityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Account a ? AccountDisplay.MaskedIdentity(a) : "";
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class AccountSubtitleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Account a ? AccountDisplay.CardSubtitle(a) : "";
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class AccountQuotaBadgeVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Account a && AccountDisplay.ShowsQuota(a) ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}