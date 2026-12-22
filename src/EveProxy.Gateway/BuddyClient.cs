namespace EveProxy.Gateway;

public sealed class BuddyClient
{
    public Account Account { get; }
    private readonly HttpClient http; private readonly BuddyProduct product; private readonly TokenGate<BuddyTokens> tokens;

    public BuddyClient(HttpClient http, Account account, Action<string, BuddyTokens>? persist = null)
    {
        this.http = http; Account = account; product = BuddyProduct.ForProvider(account.Provider); var oauth = new BuddyOAuth(http, account.Provider);
        tokens = new(() => account.AccessToken.Length >= 16 && account.TokenExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60, ct => oauth.RefreshAsync(account, ct), t => t.Apply(account), persist == null ? null : t => persist(account.Id, t), product.Name + "授权已刷新，但本机保存失败。请停止服务后重新保存授权。");
    }

    public Task EnsureAccessAsync(CancellationToken cancellation, bool force = false) => tokens.EnsureAsync(cancellation, force);

    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> create, CancellationToken ct)
    {
        for (int i = 0; i < 2; i++)
        {
            await EnsureAccessAsync(ct, i == 1); using var req = create(); HttpResponseMessage resp;
            try { resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); } catch (HttpRequestException ex) { throw new UpstreamException(502, product.Name + "上游连接失败，请检查网络。", inner: ex); }
            // A rejected authorization header precedes any response stream. Never replay
            // a chat after a transport failure, 403, 429, or after receiving SSE data.
            if (resp.StatusCode == HttpStatusCode.Unauthorized && i == 0) { resp.Dispose(); continue; }
            return resp;
        }
        throw new UpstreamException(401, product.Name + "授权已失效，请重新登录。");
    }

    public async Task<IReadOnlyList<BuddyModel>> FetchModelsAsync(CancellationToken ct)
    {
        var models = new Dictionary<string, BuddyModel>(StringComparer.Ordinal); UpstreamException? failure = null;
        // The catalogs are complementary. The scoped catalog has more complete
        // metadata; /v3/config also contains active model variants absent there.
        foreach (string path in new[] { "/console/enterprises/personal/models", "/v3/config" })
            try
            {
                using var resp = await SendAsync(() => product.Request(HttpMethod.Get, path, Account), ct); if (!resp.IsSuccessStatusCode) throw await BuddyHttp.ErrorAsync(product, resp, ct);
                using var json = await BuddyHttp.ReadJsonAsync(resp, ct); int code = BuddyHttp.Code(json.RootElement); if (code != 0) throw BuddyHttp.Failure(product, (int)resp.StatusCode, code);
                // Only /v3/config carries plan tiers; keep the richer first entry but adopt
                // its tier and any image capability the first catalog left unstated.
                foreach (var m in ParseModels(json.RootElement)) if (!models.TryAdd(m.Id, m)) { var k = models[m.Id]; models[m.Id] = k with { Tier = k.Tier ?? m.Tier, SupportsImages = k.SupportsImages ?? m.SupportsImages }; }
            }
            catch (UpstreamException ex) when (ex.Status is not (401 or 503)) { failure = ex; }
            catch (HttpRequestException ex) { failure = new UpstreamException(502, product.Name + "模型目录连接失败，请检查网络。", inner: ex); }
        return models.Count > 0 ? models.Values.ToArray() : throw failure ?? new UpstreamException(502, product.Name + "没有返回可识别的对话模型，请确认账号权限后重试。");
    }

    private static IReadOnlyList<BuddyModel> ParseModels(JsonElement body)
    {
        var data = BuddyHttp.Data(body); if (data.ValueKind != JsonValueKind.Object) return [];
        var meta = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (Prop(data, "models", JsonValueKind.Array, out var dec)) foreach (var e in dec.EnumerateArray()) if (ValidModelId(Text(e, "id"))) meta.TryAdd(Text(e, "id"), e);
        var ordered = new List<string>();
        if (Prop(data, "agents", JsonValueKind.Array, out var agents)) foreach (string pref in new[] { "cli", "craft" }) if (Prop(agents.EnumerateArray().FirstOrDefault(a => Text(a, "name") == pref), "models", JsonValueKind.Array, out var refs)) { ordered.AddRange(refs.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)); break; }
        ordered.AddRange(meta.Keys);
        if (Prop(data, "productFeaturesConfig", JsonValueKind.Object, out var feat) && Prop(feat, "ModelTrialBanner", JsonValueKind.Object, out var tr) && Prop(tr, "banners", JsonValueKind.Array, out var bs)) ordered.AddRange(bs.EnumerateArray().Select(v => Text(v, "targetModelId")));
        // The catalog is not filtered by plan: modelTiers labels the models a plan gates
        // ("Pro Only" internationally, refused with 11158 on free accounts).
        var tiers = new Dictionary<string, (int P, string L)>(StringComparer.Ordinal);
        if (Prop(data, "modelTiers", JsonValueKind.Array, out var tl)) foreach (var t in tl.EnumerateArray())
        {
            if (!Prop(t, "enabled", JsonValueKind.True, out _) || !Prop(t, "modelIds", JsonValueKind.Array, out var ids)) continue;
            string lbl = t.TryGetProperty("badge", out var b) ? Text(b, "label").Trim() : ""; if (lbl.Length is 0 or > 40 || lbl.Any(char.IsControl)) continue;
            int prio = int.TryParse(Text(t, "priority"), out int pv) ? pv : 0;
            foreach (var mid in ids.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)) if (!tiers.TryGetValue(mid, out var k) || prio > k.P) tiers[mid] = (prio, lbl);
        }
        var result = new List<BuddyModel>();
        foreach (string id in ordered.Distinct(StringComparer.Ordinal))
        {
            if (!ValidModelId(id) || id is "auto" or "default" || id.StartsWith("nes-", StringComparison.Ordinal) || id.StartsWith("completion-", StringComparison.Ordinal) || id.StartsWith("codewise-", StringComparison.Ordinal)) continue;
            meta.TryGetValue(id, out var e);
            if (e.ValueKind == JsonValueKind.Object && (Prop(e, "supportsExtra", JsonValueKind.True, out _) || PositiveInt(e, "maxOutputTokens") is > 0 and <= 256 || Prop(e, "tags", JsonValueKind.Array, out var tgs) && tgs.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && v.GetString() == "text-to-image"))) continue;
            string name = Text(e, "name"); string[]? efforts = null; string? def = null;
            if (Prop(e, "reasoning", JsonValueKind.Object, out var r)) { if (Prop(r, "supportedEfforts", JsonValueKind.Array, out var vals)) efforts = vals.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String && OpenAiProtocol.KnownEffort(v.GetString()!)).Select(v => v.GetString()!).Distinct().ToArray(); if (OpenAiProtocol.KnownEffort(Text(r, "defaultEffort"))) def = Text(r, "defaultEffort"); }
            bool? imgs = e.ValueKind == JsonValueKind.Object && e.TryGetProperty("supportsImages", out var iv) ? iv.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;
            result.Add(new(id, name.Length is > 0 and <= 160 && !name.Any(char.IsControl) ? name : id, PositiveInt(e, "maxInputTokens"), PositiveInt(e, "maxOutputTokens"), imgs, efforts, def, tiers.TryGetValue(id, out var g) ? g.L : null));
        }
        return result;
    }

    public async Task<BuddyBalance> FetchBalanceAsync(CancellationToken ct)
    {
        using var resp = await SendAsync(() => { var req = product.Request(HttpMethod.Post, "/v2/billing/meter/get-user-resource", Account); req.Content = new StringContent("{}", Encoding.UTF8, "application/json"); if (Account.BuddyUserId.Length > 0) req.Headers.TryAddWithoutValidation("X-User-Id", Account.BuddyUserId); return req; }, ct);
        if (!resp.IsSuccessStatusCode) throw await BuddyHttp.ErrorAsync(product, resp, ct);
        using var json = await BuddyHttp.ReadJsonAsync(resp, ct); int code = BuddyHttp.Code(json.RootElement); if (code != 0) throw BuddyHttp.Failure(product, (int)resp.StatusCode, code);
        if (!Prop(BuddyHttp.Data(json.RootElement), "Response", JsonValueKind.Object, out var outer) || !Prop(outer, "Data", JsonValueKind.Object, out var inner) || !Prop(inner, "Accounts", JsonValueKind.Array, out var pkgs)) throw new UpstreamException(502, product.Name + "积分响应格式无效，余额未知。");
        decimal credits = 0; int active = 0; var now = DateTimeOffset.UtcNow;
        foreach (var pkg in pkgs.EnumerateArray())
        {
            if (pkg.ValueKind != JsonValueKind.Object) throw new UpstreamException(502, "Buddy 积分资源包格式无效，余额未知。");
            string unit = Text(pkg, "CapacityUnit") is { Length: > 0 } u ? u : Text(pkg, "OriginUnit");
            if (!unit.Equals("credit", StringComparison.OrdinalIgnoreCase) && !unit.Equals("credits", StringComparison.OrdinalIgnoreCase) || Text(pkg, "Status") == "3") continue;
            if (long.TryParse(Text(pkg, "DeductionEndTime"), out long end) && end > 0 && (end > 1_000_000_000_000 ? end / 1000 : end) <= now.ToUnixTimeSeconds()) continue;
            if (pkg.TryGetProperty("ExpiredTime", out var ev) && ev.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null)) throw new UpstreamException(502, product.Name + "积分资源包的到期时间无法识别，余额未知。");
            string exp = Text(pkg, "ExpiredTime"); if (exp.Length > 0) { if (!TryPackageDate(exp, out var dt)) throw new UpstreamException(502, product.Name + "积分资源包的到期时间无法识别，余额未知。"); if (dt <= now) continue; }
            string rem = Text(pkg, "CycleCapacityRemainPrecise") is { Length: > 0 } r ? r : Text(pkg, "CycleCapacityRemain");
            if (!decimal.TryParse(rem, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal amt) || amt < 0) throw new UpstreamException(502, product.Name + "积分资源包缺少本周期余额，余额未知。");
            try { credits = checked(credits + amt); } catch (OverflowException) { throw new UpstreamException(502, "Buddy 积分数值无效。"); }
            active++;
        }
        return new(decimal.Round(credits, 2, MidpointRounding.AwayFromZero), active, now);
    }

    private static bool TryPackageDate(string text, out DateTimeOffset value) => TryParseBeijingDate(text, out value);

    private async Task<HttpResponseMessage> OpenChatAsync(JsonObject request, int sizeHint, CancellationToken ct)
    {
        // The upstream body is written once as UTF-8 and reused if a 401 forces a retry.
        var body = StreamBody(request); var content = SerializeJson(body, sizeHint); string? model = Str(body["model"]); string conv = Guid.NewGuid().ToString("N");
        var resp = await SendAsync(() => { var m = product.Request(HttpMethod.Post, "/v2/chat/completions", Account, false, model); m.Headers.Accept.Add(SseAccept); m.Headers.TryAddWithoutValidation("X-Agent-Purpose", "conversation"); m.Headers.TryAddWithoutValidation("X-Conversation-ID", conv); m.Headers.TryAddWithoutValidation("X-Conversation-Request-ID", conv); m.Headers.TryAddWithoutValidation("X-Conversation-Message-ID", Guid.NewGuid().ToString("N")); m.Content = JsonBody(content); return m; }, ct);
        if (!resp.IsSuccessStatusCode) { using (resp) throw await BuddyHttp.ErrorAsync(product, resp, ct); }
        return resp;
    }

    private void CheckFrame(JsonElement root) { int fc = BuddyHttp.FrameCode(root); if (fc == BuddyHttp.ModelNotInPlan) throw BuddyHttp.PlanRestricted(product); if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out _) || fc != 0) { var d = BuddyErrorDetail.Parse(root); if (d.Code is BuddyHttp.RateLimited or BuddyHttp.ModelBusy or BuddyHttp.AccountRestricted or BuddyHttp.ChannelRejected) throw BuddyHttp.Failure(product, 200, d.Code, detail: d); throw new UpstreamException(502, product.Name + "对话被上游中止，请检查模型权限、内容或账号额度。"); } }

    private async Task<HttpResponseMessage> OpenStreamAsync(JsonObject request, int sizeHint, CancellationToken ct)
    {
        var response = await OpenChatAsync(request, sizeHint, ct);
        try
        {
            // Some refusals (6004, 14003, 11140, 11128) arrive as an HTTP 200 JSON envelope instead of a stream,
            // with the code either at the top level or nested under "error".
            if (string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)) { using var envelope = await BuddyHttp.ReadJsonAsync(response, ct); var detail = BuddyErrorDetail.Parse(envelope.RootElement); if (detail.Code != 0) throw BuddyHttp.Failure(product, (int)response.StatusCode, detail.Code, detail: detail); }
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)) throw new UpstreamException(502, product.Name + "未返回预期的对话事件流。");
            return response;
        }
        catch { response.Dispose(); throw; }
    }

    public async IAsyncEnumerable<JsonObject> EventsAsync(JsonObject request, [EnumeratorCancellation] CancellationToken cancellation)
    {
        using var response = await OpenStreamAsync(request, 512, cancellation);
        await foreach (var f in GatewaySse.ReadChatObjectsAsync(response, "Buddy", product.Name, CheckFrame, cancellation)) yield return f;
    }

    internal async Task StreamIntoAsync(JsonObject request, int sizeHint, OpenAiStreamResult result, Action<string, string> onDelta, Func<ValueTask>? flush, CancellationToken ct)
    {
        using var resp = await OpenStreamAsync(request, sizeHint, ct);
        await GatewaySse.PumpChatAsync(resp, "Buddy", product.Name, true, CheckFrame, result, onDelta, flush, ct);
    }
}
