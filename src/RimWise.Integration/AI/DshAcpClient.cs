using System.Diagnostics;
using System.ComponentModel;
using System.Text;
using System.Text.Json;

namespace RimWise.Integration.AI;

/// <summary>
/// One-shot DSH ACP transport. It starts only the installed DSH CLI child, disables
/// tool providers at the DSH profile layer, supplies an empty MCP server list, and
/// tears the child tree down before returning. No DSH process or API key is retained.
/// </summary>
public sealed class DshAcpClient : IAiClient, IDisposable
{
    private const int MaxLineLength = 2 * 1024 * 1024;
    private const int MaxAnswerLength = 1024 * 1024;
    private static readonly string[] DisabledPlugins =
    [
        // Keep the native executor: DSH uses it as the agent/model execution loop,
        // not just as a tool provider. All tool providers remain disabled below.
        // PromptAsync also rejects any unexpected tool-call update, and the ACP
        // transport denies permission requests and supplies no MCP servers.
        "tool-executor-ptc", "ptc-runtime",
        "session-projection-cache",
        "plugin-manager", "plan-mode", "timeout-policy", "spill-policy", "session-checkpoint-policy",
        "tool-working-directory",
        "tool-bash", "tool-pwsh", "tool-jobs", "tool-fs", "tool-fs-search", "tool-skill", "tool-web",
        "tool-agent-team", "tool-subagent", "tool-subagent-fork", "tool-subagent-control", "tool-workflow",
        "tool-todo", "tool-goal", "tool-plugin-manager", "mcp-resources",
        "web", "web-deepseek-api", "web-fetch-http", "web-search-deepseek",
        "subagent", "subagent-fork-in-process", "subagent-spawn-in-process", "agent-team",
        "shell-env", "repeat-tool-reminder"
    ];

    internal static string BuildRestrictedProfilePatch(string sessionStorageRoot) =>
        string.Join("\n", DisabledPlugins.Select(id => $"- id: {id}\n  disabled: true"))
        + "\n- id: acp\n  name: '@deepseek-ai/dsh-acp'\n  config:\n    provider: deepseek-account\n    model: deepseek-flash\n"
        + "\n- id: session-persistence-jsonl\n  config:\n    root: "
        + JsonSerializer.Serialize(sessionStorageRoot) + "\n";

    public async Task<AiConnectionResult> TestConnectionAsync(AiSettings settings, string? apiKey, CancellationToken cancellationToken)
    {
        var problem = ConfigurationProblem(settings, false);
        if (problem is not null) return new(false, problem);
        try
        {
            await using var connection = await AcpConnection.StartAsync(settings.DshExecutablePath, cancellationToken).ConfigureAwait(false);
            await connection.InitializeAsync(cancellationToken).ConfigureAwait(false);
            var session = await connection.NewSessionAsync(cancellationToken).ConfigureAwait(false);
            var sessionId = session.GetProperty("sessionId").GetString()!;
            var options = ReadModels(session);
            var selected = ReadSelectedModelValue(session);
            await connection.CloseSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            return new(true, options.Count > 0
                ? "已连接 DSH。这里只读取 ACP 提供的模型选项，没有调用模型生成。"
                : "已连接 DSH，但 ACP 未提供可选模型；没有调用模型生成。")
            { Models = options.Select(o => o.Value).ToArray(), ModelOptions = options, SelectedModelValue = selected };
        }
        catch (OperationCanceledException) { throw; }
        catch (AcpRequestException ex)
        { return new(false, DescribeAcpFailure(ex)); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception or JsonException or InvalidOperationException)
        { return new(false, "无法连接 DeepSeek Harness ACP。请确认 DSH 已安装且 ACP 配置可用。" + "（" + ex.GetType().Name + "）"); }
    }

    public async Task<AiClientResult> ProbeModelAsync(AiRequest request, CancellationToken cancellationToken)
    {
        var settings = request.Settings.Normalize();
        var problem = ConfigurationProblem(settings);
        if (problem is not null) return Failed(problem, AiReplyFailure.ServiceFailure);
        var stage = "启动 DSH ACP";
        try
        {
            await using var connection = await AcpConnection.StartAsync(settings.DshExecutablePath, cancellationToken).ConfigureAwait(false);
            await connection.InitializeAsync(cancellationToken).ConfigureAwait(false);
            var session = await connection.NewSessionAsync(cancellationToken).ConfigureAwait(false);
            var sessionId = session.GetProperty("sessionId").GetString()!;
            // ACP labels can fall back to the raw model id when its provider catalog
            // is temporarily unavailable. The opaque route value is the stable identity.
            var model = ReadModels(session).FirstOrDefault(option => option.Value == settings.DshModelValue);
            var optionId = FindModelOptionId(session);
            if (model is null || optionId is null) return Failed("所选 DSH 模型当前不可用；未执行排序。", AiReplyFailure.ServiceFailure);
            stage = "设置所选模型";
            var activeModel = ReadSelectedModelValue(session);
            if (!string.Equals(activeModel, model.Value, StringComparison.Ordinal)
                && !await connection.SetModelAsync(sessionId, optionId, model.Value, cancellationToken).ConfigureAwait(false))
                return Failed("DSH 未确认已切换到所选模型，未发送模型请求或执行排序。请重新获取模型列表后再试。", AiReplyFailure.ServiceFailure);
            stage = "调用所选模型";
            var probe = await connection.PromptAsync(sessionId, "Reply with the JSON object {\"ok\":true}.", cancellationToken).ConfigureAwait(false);
            if (probe.ToolCallObserved) return Failed("DSH 模型校验出现工具调用，已拒绝并终止会话。", AiReplyFailure.InvalidStructure);
            if (probe.StopReason != "end_turn" || string.IsNullOrWhiteSpace(probe.Text))
                return new(false, "DSH 模型未正常完成最小回复校验。", null, null)
                { Failure = probe.StopReason is "max_tokens" or "length" ? AiReplyFailure.OutputLimit : AiReplyFailure.IncompleteResponse };
            return new(true, "DSH 所选模型调用校验通过。", null, null)
            {
                // ACP did not provide confirmed provider token counts; metering keeps the
                // pre-existing reservation as unknown instead of inventing a zero usage.
                Usage = null
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (AcpRequestException ex)
        { return Failed(DescribeAcpFailure(ex) + " 未执行排序。", AiReplyFailure.ServiceFailure); }
        catch (InvalidDataException)
        { return Failed($"DSH 在{stage}阶段返回的数据不符合 ACP 协议，未执行排序。请重试连接测试并确认 DSH 仍可正常使用。", AiReplyFailure.ServiceFailure); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or JsonException or InvalidOperationException)
        { return Failed($"DSH 在{stage}阶段失败，未执行排序。（{ex.GetType().Name}）", AiReplyFailure.ServiceFailure); }
    }

    public async Task<AiClientResult> GetSuggestionAsync(AiRequest request, CancellationToken cancellationToken)
    {
        var settings = request.Settings.Normalize();
        var problem = ConfigurationProblem(settings);
        if (problem is not null) return Failed(problem, AiReplyFailure.ServiceFailure);
        string prompt;
        try
        {
            prompt = string.Join("\n\n", AiPrompt.Messages(request).Select(m =>
                (m.Role == "system" ? "[RimWise 受控规则]" : "[排序任务内容]") + "\n" + m.Content));
        }
        catch (ArgumentException)
        { return Failed("AI 上下文未通过信息边界检查，未发送请求。", AiReplyFailure.InvalidStructure); }

        try
        {
            await using var connection = await AcpConnection.StartAsync(settings.DshExecutablePath, cancellationToken).ConfigureAwait(false);
            await connection.InitializeAsync(cancellationToken).ConfigureAwait(false);
            var session = await connection.NewSessionAsync(cancellationToken).ConfigureAwait(false);
            var sessionId = session.GetProperty("sessionId").GetString()!;
            // Display names are presentation only; DSH may return a raw id label
            // for the same opaque route when its model catalog is not refreshed.
            var model = ReadModels(session).FirstOrDefault(option =>
                option.Value.Equals(settings.DshModelValue, StringComparison.Ordinal));
            if (model is null) return Failed("所选 DSH 模型不在当前 ACP 可用选项中；未发送排序任务。", AiReplyFailure.ServiceFailure);

            var modelOptionId = FindModelOptionId(session);
            if (modelOptionId is null) return Failed("DSH ACP 未提供可安全设置的模型选项；未发送排序任务。", AiReplyFailure.InvalidStructure);
            var activeModel = ReadSelectedModelValue(session);
            if (!string.Equals(activeModel, model.Value, StringComparison.Ordinal)
                && !await connection.SetModelAsync(sessionId, modelOptionId, model.Value, cancellationToken).ConfigureAwait(false))
                return Failed("DSH 未确认已切换到所选模型，未发送排序任务。请重新获取模型列表后再试。", AiReplyFailure.ServiceFailure);
            var reply = await connection.PromptAsync(sessionId, prompt, cancellationToken).ConfigureAwait(false);
            if (reply.ToolCallObserved)
                return Failed("DSH ACP 返回了工具调用，已拒绝该响应并终止本次会话；未接受排序方案。", AiReplyFailure.InvalidStructure);
            if (reply.StopReason != "end_turn")
                return Failed("DSH 未正常完成回复，未接受部分排序方案。", AiReplyFailure.IncompleteResponse);
            if (string.IsNullOrWhiteSpace(reply.Text)) return Failed("DSH 未返回文本排序方案。", AiReplyFailure.InvalidStructure);
            try
            {
                var parsed = StructuredAiResponse.Parse(reply.Text);
                return new(true, parsed.Summary, parsed, reply.Text)
                {
                    PublicContent = parsed.Summary,
                    // ACP has no confirmed provider-usage report here. Keep it unknown;
                    // existing task accounting retains its reservation and never records zero.
                    Usage = null
                };
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            { return Failed("DSH 回复未通过 RimWise 结构校验，未接受其中的操作。", AiReplyFailure.InvalidStructure, reply.Text); }
            finally { await connection.CloseSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false); }
        }
        catch (OperationCanceledException) { throw; }
        catch (AcpRequestException ex)
        { return Failed(DescribeAcpFailure(ex) + " 未应用任何排序动作。", AiReplyFailure.ServiceFailure); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception or JsonException or InvalidOperationException)
        { return Failed("DeepSeek Harness ACP 请求失败，未应用任何排序动作。（" + ex.GetType().Name + "）", AiReplyFailure.ServiceFailure); }
    }

    private static string DescribeAcpFailure(AcpRequestException error)
    {
        var message = error.RemoteMessage.ToLowerInvariant();
        if (message.Contains("no api key") || message.Contains("missing api key")
            || message.Contains("no credentials") || message.Contains("credential is required")
            || message.Contains("unauthorized") || message.Contains("authentication")
            || message.Contains("invalid api key") || error.RemoteMessage.Contains("401", StringComparison.Ordinal))
            return "DSH 已找到模型，但当前服务商没有可用凭据。请在 DSH 内为该服务商登录或配置密钥后重试。";
        if (error.RemoteMessage.Contains("403", StringComparison.Ordinal) || message.Contains("forbidden")
            || message.Contains("permission denied"))
            return "DSH 当前账户没有调用所选模型的权限。";
        if (error.RemoteMessage.Contains("429", StringComparison.Ordinal) || message.Contains("rate limit")
            || message.Contains("quota") || message.Contains("too many requests"))
            return "DSH 模型服务暂时限流或额度不足，请检查 DSH 服务状态。";
        if (error.RemoteMessage.Contains("404", StringComparison.Ordinal) || message.Contains("model not found"))
            return "DSH 当前服务找不到所选模型，请在 DSH 内确认模型可用。";
        if (message.Contains("fetch failed") || message.Contains("econnreset") || message.Contains("enotfound")
            || message.Contains("timed out") || message.Contains("timeout"))
            return "DSH 无法连接所选模型服务，请检查 DSH 内的网络、代理和服务状态。";
        if (message.Contains("provider") && (message.Contains("not found") || message.Contains("unavailable")))
            return "DSH 找不到所选模型对应的服务商，请在 DSH 中切换到可用服务商和模型。";
        if (error.Code == -32603)
            return error.Method == "session/prompt"
                ? "DSH ACP 返回内部错误（-32603），但没有提供模型服务的具体失败原因，暂时无法区分登录、额度或网络问题。请先在 DSH 内确认此模型能正常对话，再回 RimWise 重试。"
                : $"DSH ACP 在 {error.Method} 阶段发生内部错误。请重新测试连接。";
        return $"DSH ACP 在 {error.Method} 阶段返回错误码 {error.Code?.ToString() ?? "未知"}。";
    }

    private static string? ConfigurationProblem(AiSettings settings, bool requireModel = true)
    {
        if (string.IsNullOrWhiteSpace(settings.DshExecutablePath) || !File.Exists(settings.DshExecutablePath))
            return "请选择已安装的 DeepSeek Harness 程序。";
        if (requireModel && (string.IsNullOrWhiteSpace(settings.Model) || string.IsNullOrWhiteSpace(settings.DshModelValue)))
            return "请连接 DSH 并选择一个可用模型。";
        return null;
    }

    private static string? FindModelOptionId(JsonElement session)
    {
        if (!session.TryGetProperty("configOptions", out var options) || options.ValueKind != JsonValueKind.Array) return null;
        foreach (var option in options.EnumerateArray())
            if (option.ValueKind == JsonValueKind.Object
                && option.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                && (id.GetString() == "model" || option.TryGetProperty("category", out var category)
                    && category.ValueKind == JsonValueKind.String && category.GetString() == "model"))
                return id.GetString();
        return null;
    }

    private static IReadOnlyList<AiModelOption> ReadModels(JsonElement session)
    {
        if (!session.TryGetProperty("configOptions", out var options) || options.ValueKind != JsonValueKind.Array) return [];
        foreach (var option in options.EnumerateArray())
        {
            if (option.ValueKind != JsonValueKind.Object || !option.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.String || !(id.GetString() == "model"
                    || option.TryGetProperty("category", out var category) && category.ValueKind == JsonValueKind.String && category.GetString() == "model")
                || !option.TryGetProperty("options", out var values) || values.ValueKind != JsonValueKind.Array) continue;
            var result = new List<AiModelOption>();
            CollectModelOptions(values, result, 0);
            return result;
        }
        return [];
    }

    private static void CollectModelOptions(JsonElement nodes, List<AiModelOption> result, int depth)
    {
        if (depth > 8 || result.Count >= 100) return;
        if (nodes.ValueKind == JsonValueKind.Array)
        {
            foreach (var node in nodes.EnumerateArray()) CollectModelOptions(node, result, depth + 1);
            return;
        }
        if (nodes.ValueKind != JsonValueKind.Object) return;
        if (nodes.TryGetProperty("value", out var value) && nodes.TryGetProperty("name", out var name)
            && name.ValueKind == JsonValueKind.String)
        {
            var serialized = value.GetRawText();
            var display = NormalizeModelDisplayName(serialized, name.GetString() ?? "");
            if (serialized.Length <= 2048 && display.Length is > 0 and <= 200 && !display.Any(char.IsControl)
                && result.All(existing => existing.Value != serialized))
                result.Add(new(serialized, display));
            return;
        }
        if (nodes.TryGetProperty("options", out var children)) CollectModelOptions(children, result, depth + 1);
    }

    private static string NormalizeModelDisplayName(string serializedValue, string fallback)
    {
        try
        {
            using var encoded = JsonDocument.Parse(serializedValue, new JsonDocumentOptions { MaxDepth = 8 });
            var routeText = encoded.RootElement.ValueKind == JsonValueKind.String
                ? encoded.RootElement.GetString() : serializedValue;
            if (string.IsNullOrWhiteSpace(routeText)) return fallback;
            using var route = JsonDocument.Parse(routeText, new JsonDocumentOptions { MaxDepth = 8 });
            if (route.RootElement.ValueKind != JsonValueKind.Array || route.RootElement.GetArrayLength() != 2
                || route.RootElement[0].GetString() != "deepseek-account") return fallback;
            return route.RootElement[1].GetString() switch
            {
                "deepseek-flash" => "DeepSeek-V4.1-Flash",
                "deepseek-v4-pro" => "DeepSeek-V4-Pro",
                _ => fallback
            };
        }
        catch (JsonException) { return fallback; }
        catch (InvalidOperationException) { return fallback; }
    }

    private static string? ReadSelectedModelValue(JsonElement session)
    {
        if (!session.TryGetProperty("configOptions", out var options) || options.ValueKind != JsonValueKind.Array) return null;
        foreach (var option in options.EnumerateArray())
            if (option.ValueKind == JsonValueKind.Object && option.TryGetProperty("id", out var id)
                && id.ValueKind == JsonValueKind.String && id.GetString() == "model"
                && option.TryGetProperty("currentValue", out var value)) return value.GetRawText();
        return null;
    }

    private static AiClientResult Failed(string message, AiReplyFailure failure, string? raw = null) =>
        new(false, message, null, raw) { Failure = failure };

    public void Dispose() { }

    private sealed class AcpConnection : IAsyncDisposable
    {
        private readonly Process process;
        private readonly string temporaryRoot;
        private int requestId;
        private string? sessionId;
        private bool disposed;

        private AcpConnection(Process process, string temporaryRoot) { this.process = process; this.temporaryRoot = temporaryRoot; }

        internal static Task<AcpConnection> StartAsync(string executable, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var fullPath = Path.GetFullPath(executable);
            var root = Path.GetDirectoryName(fullPath) ?? throw new InvalidDataException("DSH 安装路径无效。");
            var resources = Path.Combine(root, "resources");
            var asar = Path.Combine(resources, "app.asar");
            var launcher = Path.Combine(resources, "runtime", "cli", "bin", "dsh.cmd");
            if (!File.Exists(asar) || !File.Exists(launcher)) throw new InvalidDataException("所选程序不是包含 ACP CLI 的 DeepSeek Harness 安装。");
            var cli = Path.Combine(asar, "dsh", "node_modules", "@deepseek-ai", "dsh-desktop-host", "lib", "cli.js");
            var temp = Path.Combine(Path.GetTempPath(), "RimWise-DshAcp-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            var patch = Path.Combine(temp, "deny-tools.yml");
            var patchText = BuildRestrictedProfilePatch(Path.Combine(temp, "sessions"));
            File.WriteAllText(patch, patchText, new UTF8Encoding(false));
            try
            {
                var start = new ProcessStartInfo
                {
                    FileName = fullPath,
                    WorkingDirectory = temp,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                start.ArgumentList.Add("--expose-internals");
                start.ArgumentList.Add(cli);
                start.ArgumentList.Add("--profile");
                start.ArgumentList.Add("acp");
                start.ArgumentList.Add("--patch");
                start.ArgumentList.Add(patch);
                start.Environment["ELECTRON_RUN_AS_NODE"] = "1";
                start.Environment["DSH_PERMISSION_MODE"] = "read-only";
                var process = new Process { StartInfo = start, EnableRaisingEvents = true };
                if (!process.Start()) throw new IOException("DSH ACP 子进程未启动。");
                process.StandardInput.AutoFlush = true;
                // Never surface stderr: it can contain prompt/provider diagnostics.
                _ = process.StandardError.ReadToEndAsync();
                return Task.FromResult(new AcpConnection(process, temp));
            }
            catch { try { Directory.Delete(temp, true); } catch (IOException) { } throw; }
        }

        internal async Task InitializeAsync(CancellationToken token)
        {
            using var response = await RequestAsync("initialize", new
            {
                protocolVersion = 1,
                clientInfo = new { name = "RimWise", version = "1.1.0" },
                clientCapabilities = new { }
            }, token).ConfigureAwait(false);
            if (!response.RootElement.TryGetProperty("protocolVersion", out var version) || version.ValueKind != JsonValueKind.Number || version.GetInt32() != 1)
                throw new InvalidDataException("DSH ACP 协议版本不兼容。");
        }

        internal async Task<JsonElement> NewSessionAsync(CancellationToken token)
        {
            using var response = await RequestAsync("session/new", new { cwd = temporaryRoot, mcpServers = Array.Empty<object>() }, token).ConfigureAwait(false);
            var root = response.RootElement;
            if (!root.TryGetProperty("sessionId", out var id) || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()))
                throw new InvalidDataException("DSH ACP 未返回会话标识。");
            sessionId = id.GetString();
            return root.Clone();
        }

        internal async Task<bool> SetModelAsync(string id, string option, string serializedValue, CancellationToken token)
        {
            using var value = JsonDocument.Parse(serializedValue, new JsonDocumentOptions { MaxDepth = 8 });
            using var response = await RequestAsync("session/set_config_option", new { sessionId = id, configId = option, value = value.RootElement }, token).ConfigureAwait(false);
            return string.Equals(ReadSelectedModelValue(response.RootElement), serializedValue, StringComparison.Ordinal);
        }

        internal async Task<AcpReply> PromptAsync(string id, string prompt, CancellationToken token)
        {
            if (prompt.Length > MaxAnswerLength) throw new InvalidDataException("AI 提示过大，已停止发送。");
            var answer = new StringBuilder();
            var toolCall = false;
            var stop = "";
            using var response = await RequestAsync("session/prompt", new { sessionId = id, prompt = new[] { new { type = "text", text = prompt } } },
                token, (method, parameters) =>
                {
                    if (method != "session/update" || parameters.ValueKind != JsonValueKind.Object
                        || !parameters.TryGetProperty("update", out var update) || update.ValueKind != JsonValueKind.Object
                        || !update.TryGetProperty("sessionUpdate", out var kind) || kind.ValueKind != JsonValueKind.String) return;
                    if (kind.GetString() == "tool_call" || kind.GetString() == "tool_call_update") toolCall = true;
                    if (kind.GetString() == "agent_message_chunk" && update.TryGetProperty("content", out var content)
                        && content.ValueKind == JsonValueKind.Object && content.TryGetProperty("text", out var text)
                        && text.ValueKind == JsonValueKind.String)
                    {
                        var chunk = text.GetString() ?? "";
                        if (answer.Length > MaxAnswerLength - chunk.Length) throw new InvalidDataException("DSH ACP 回复过大。");
                        answer.Append(chunk);
                    }
                }).ConfigureAwait(false);
            if (response.RootElement.TryGetProperty("stopReason", out var reason) && reason.ValueKind == JsonValueKind.String) stop = reason.GetString() ?? "";
            return new(answer.ToString(), stop, toolCall);
        }

        internal async Task CloseSessionAsync(string id, CancellationToken token)
        {
            if (sessionId is null || process.HasExited) return;
            sessionId = null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            try { using var _ = await RequestAsync("session/close", new { sessionId = id }, deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or InvalidOperationException) { }
        }

        private async Task<JsonDocument> RequestAsync(string method, object parameters, CancellationToken token,
            Action<string, JsonElement>? notification = null)
        {
            var id = Interlocked.Increment(ref requestId);
            var line = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
            if (line.Length > MaxLineLength) throw new InvalidDataException("ACP 请求过大。");
            await process.StandardInput.WriteLineAsync(line.AsMemory(), token).ConfigureAwait(false);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (process.HasExited) throw new IOException("DSH ACP 子进程已退出。");
                var responseLine = await process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false)
                    ?? throw new EndOfStreamException("DSH ACP 标准输出提前关闭。");
                if (responseLine.Length > MaxLineLength) throw new InvalidDataException("DSH ACP 消息过大。");
                using var message = JsonDocument.Parse(responseLine, new JsonDocumentOptions { MaxDepth = 32 });
                var root = message.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("DSH ACP 消息格式无效。");
                if (root.TryGetProperty("method", out var incomingMethod) && incomingMethod.ValueKind == JsonValueKind.String)
                {
                    var name = incomingMethod.GetString()!;
                    if (root.TryGetProperty("id", out var incomingId))
                    {
                        // Permission prompts are always denied. DSH tools are disabled and
                        // RimWise never grants process, file, network, or MCP permissions.
                        var reply = name == "session/request_permission"
                            ? JsonSerializer.Serialize(new { jsonrpc = "2.0", id = incomingId, result = new { outcome = new { outcome = "cancelled" } } })
                            : JsonSerializer.Serialize(new { jsonrpc = "2.0", id = incomingId,
                                error = new { code = -32601, message = "RimWise ACP client does not provide this capability." } });
                        await process.StandardInput.WriteLineAsync(reply.AsMemory(), token).ConfigureAwait(false);
                    }
                    else notification?.Invoke(name, root.TryGetProperty("params", out var p) ? p : default);
                    continue;
                }
                if (!root.TryGetProperty("id", out var responseId) || responseId.ValueKind != JsonValueKind.Number || responseId.GetInt32() != id) continue;
                if (root.TryGetProperty("error", out var error))
                {
                    var code = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var errorCode)
                        && errorCode.ValueKind == JsonValueKind.Number && errorCode.TryGetInt32(out var numericCode) ? numericCode : (int?)null;
                    var remoteMessage = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var msg)
                        && msg.ValueKind == JsonValueKind.String ? msg.GetString() ?? "" : "";
                    throw new AcpRequestException(method, code, remoteMessage);
                }
                if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("DSH ACP 未返回有效结果。");
                return JsonDocument.Parse(result.GetRawText(), new JsonDocumentOptions { MaxDepth = 32 });
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            try { if (!process.HasExited) process.StandardInput.Close(); } catch (InvalidOperationException) { }
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch (TimeoutException) { }
            }
            finally
            {
                process.Dispose();
                try { Directory.Delete(temporaryRoot, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        internal sealed record AcpReply(string Text, string StopReason, bool ToolCallObserved);
    }

    private sealed class AcpRequestException(string method, int? code, string remoteMessage) : Exception
    {
        internal string Method { get; } = method;
        internal int? Code { get; } = code;
        internal string RemoteMessage { get; } = remoteMessage;
    }
}
