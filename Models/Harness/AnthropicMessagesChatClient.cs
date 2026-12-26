using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Liunium.Models.Harness;

/// <summary>
/// Dependency-free Anthropic Messages API <see cref="IChatClient"/> over <see cref="HttpClient"/>.
/// Replaces Anthropic.SDK 5.10.0 which throws MissingMethodException for HostedMcpServerTool.get_AuthorizationToken()
/// under Microsoft.Extensions.AI 11.0.0. Supports JSON + SSE streaming, tool_use/tool_result, thinking blocks,
/// custom headers, and provider timeout, and surfaces non-2xx responses as HttpRequestException with StatusCode
/// so ModelHealthRegistry classifies 429/500/503 reliably.
/// </summary>
internal sealed class AnthropicMessagesChatClient : IChatClient
{
    private const string AnthropicVersion = "2023-06-01";
    private const int DefaultMaxTokens = 4096;

    private readonly HttpClient _http;
    private readonly string _messagesUrl;
    private readonly string _apiKey;
    private readonly string _defaultModel;
    private readonly ChatClientMetadata _metadata;

    public AnthropicMessagesChatClient(HttpClient http, string messagesUrl, string apiKey, string defaultModel)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _messagesUrl = messagesUrl ?? throw new ArgumentNullException(nameof(messagesUrl));
        _apiKey = apiKey ?? string.Empty;
        _defaultModel = defaultModel ?? string.Empty;
        _metadata = new ChatClientMetadata(
            "anthropic",
            Uri.TryCreate(_messagesUrl, UriKind.Absolute, out var uri) ? uri : null,
            _defaultModel);
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var model = ResolveModel(options);
        var payload = BuildRequestBody(messages, options, model, stream: false);
        using var request = BuildHttpRequest(payload, stream: false);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Anthropic Messages API returned HTTP {(int)response.StatusCode}: {Truncate(body, 600)}",
                null,
                response.StatusCode);
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var contents = new List<AIContent>();

        if (root.TryGetProperty("content", out var contentArr) && contentArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in contentArr.EnumerateArray())
            {
                var type = block.TryGetProperty("type", out var t) ? t.GetString() : null;
                switch (type)
                {
                    case "text":
                        contents.Add(new TextContent(block.TryGetProperty("text", out var txt) ? txt.GetString() ?? string.Empty : string.Empty));
                        break;
                    case "thinking":
                        contents.Add(new TextReasoningContent(block.TryGetProperty("thinking", out var th) ? th.GetString() ?? string.Empty : string.Empty));
                        break;
                    case "tool_use":
                        var callId = block.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                        var name = block.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                        var args = ParseArguments(block.TryGetProperty("input", out var inEl) ? inEl : default);
                        contents.Add(new FunctionCallContent(callId, name, args));
                        break;
                }
            }
        }

        var responseMessage = new ChatMessage(ChatRole.Assistant, contents);
        var chatResponse = new ChatResponse(responseMessage)
        {
            ResponseId = root.TryGetProperty("id", out var rid) ? rid.GetString() : null,
            ModelId = root.TryGetProperty("model", out var mid) ? mid.GetString() : model,
            FinishReason = MapFinishReason(root.TryGetProperty("stop_reason", out var sr) ? sr.GetString() : null)
        };

        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            var inputTokens = usage.TryGetProperty("input_tokens", out var it) && it.TryGetInt64(out var itv) ? itv : 0L;
            var outputTokens = usage.TryGetProperty("output_tokens", out var ot) && ot.TryGetInt64(out var otv) ? otv : 0L;
            chatResponse.Usage = new UsageDetails
            {
                InputTokenCount = inputTokens,
                OutputTokenCount = outputTokens,
                TotalTokenCount = inputTokens + outputTokens
            };
        }

        return chatResponse;
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var model = ResolveModel(options);
        var payload = BuildRequestBody(messages, options, model, stream: true);
        using var request = BuildHttpRequest(payload, stream: true);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var errBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new HttpRequestException(
                $"Anthropic Messages API returned HTTP {(int)response.StatusCode}: {Truncate(errBody, 600)}",
                null,
                response.StatusCode);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string? currentEvent = null;
        string? responseId = null;
        string? responseModel = model;
        long inputTokens = 0;
        long outputTokens = 0;
        ChatFinishReason? finishReason = null;

        var pendingTools = new Dictionary<int, (string Id, string Name, StringBuilder Json)>();
        var dataLines = new List<string>();

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                break;

            if (line.Length == 0)
            {
                if (dataLines.Count > 0)
                {
                    var data = string.Join("\n", dataLines);
                    dataLines.Clear();
                    var evName = currentEvent;
                    currentEvent = null;

                    if (string.Equals(data, "[DONE]", StringComparison.OrdinalIgnoreCase))
                        break;

                    foreach (var update in ProcessSseEvent(evName, data, pendingTools, ref responseId, ref responseModel, ref inputTokens, ref outputTokens, ref finishReason))
                        yield return update;
                }
                else
                {
                    currentEvent = null;
                }
                continue;
            }

            if (line.StartsWith("event:", StringComparison.OrdinalIgnoreCase))
            {
                currentEvent = line["event:".Length..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                dataLines.Add(line["data:".Length..].TrimStart());
            }
        }

        if (inputTokens > 0 || outputTokens > 0 || finishReason is not null)
        {
            var trailing = new List<AIContent>();
            if (inputTokens > 0 || outputTokens > 0)
            {
                trailing.Add(new UsageContent(new UsageDetails
                {
                    InputTokenCount = inputTokens,
                    OutputTokenCount = outputTokens,
                    TotalTokenCount = inputTokens + outputTokens
                }));
            }
            yield return new ChatResponseUpdate(ChatRole.Assistant, trailing)
            {
                ResponseId = responseId,
                ModelId = responseModel,
                FinishReason = finishReason
            };
        }
    }

    private static List<ChatResponseUpdate> ProcessSseEvent(
        string? eventName,
        string data,
        Dictionary<int, (string Id, string Name, StringBuilder Json)> pendingTools,
        ref string? responseId,
        ref string? responseModel,
        ref long inputTokens,
        ref long outputTokens,
        ref ChatFinishReason? finishReason)
    {
        var results = new List<ChatResponseUpdate>();
        using var doc = JsonDocument.Parse(data);
        var root = doc.RootElement;
        var type = eventName ?? (root.TryGetProperty("type", out var tEl) ? tEl.GetString() : null);

        switch (type)
        {
            case "message_start":
                if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
                {
                    if (msg.TryGetProperty("id", out var idEl)) responseId = idEl.GetString();
                    if (msg.TryGetProperty("model", out var mEl)) responseModel = mEl.GetString();
                    if (msg.TryGetProperty("usage", out var uEl) && uEl.TryGetProperty("input_tokens", out var it) && it.TryGetInt64(out var itv))
                        inputTokens = itv;
                }
                break;

            case "content_block_start":
                if (root.TryGetProperty("content_block", out var cb) && cb.ValueKind == JsonValueKind.Object)
                {
                    var cbType = cb.TryGetProperty("type", out var ct) ? ct.GetString() : null;
                    if (cbType == "tool_use")
                    {
                        var idx = root.TryGetProperty("index", out var ix) && ix.TryGetInt32(out var ixv) ? ixv : 0;
                        var id = cb.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                        var name = cb.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                        var sb = new StringBuilder();
                        if (cb.TryGetProperty("input", out var inEl) && inEl.ValueKind == JsonValueKind.Object && inEl.EnumerateObject().Any())
                            sb.Append(inEl.GetRawText());
                        pendingTools[idx] = (id, name, sb);
                    }
                    else if (cbType == "text" && cb.TryGetProperty("text", out var t) && !string.IsNullOrEmpty(t.GetString()))
                    {
                        results.Add(new ChatResponseUpdate(ChatRole.Assistant, [new TextContent(t.GetString()!)])
                        {
                            ResponseId = responseId,
                            ModelId = responseModel
                        });
                    }
                }
                break;

            case "content_block_delta":
                if (root.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                {
                    var dType = delta.TryGetProperty("type", out var dt) ? dt.GetString() : null;
                    if (dType == "text_delta" && delta.TryGetProperty("text", out var txt))
                    {
                        results.Add(new ChatResponseUpdate(ChatRole.Assistant, [new TextContent(txt.GetString() ?? string.Empty)])
                        {
                            ResponseId = responseId,
                            ModelId = responseModel
                        });
                    }
                    else if (dType == "thinking_delta" && delta.TryGetProperty("thinking", out var th))
                    {
                        results.Add(new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(th.GetString() ?? string.Empty)])
                        {
                            ResponseId = responseId,
                            ModelId = responseModel
                        });
                    }
                    else if (dType == "input_json_delta" && delta.TryGetProperty("partial_json", out var pj))
                    {
                        var idx = root.TryGetProperty("index", out var ix) && ix.TryGetInt32(out var ixv) ? ixv : 0;
                        if (pendingTools.TryGetValue(idx, out var entry))
                            entry.Json.Append(pj.GetString());
                    }
                }
                break;

            case "content_block_stop":
            {
                var idx = root.TryGetProperty("index", out var ix) && ix.TryGetInt32(out var ixv) ? ixv : 0;
                if (pendingTools.Remove(idx, out var tool))
                {
                    IDictionary<string, object?>? args = null;
                    var raw = tool.Json.ToString().Trim();
                    if (raw.Length > 0)
                    {
                        using var argDoc = JsonDocument.Parse(raw);
                        args = ParseArguments(argDoc.RootElement);
                    }
                    results.Add(new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent(tool.Id, tool.Name, args)])
                    {
                        ResponseId = responseId,
                        ModelId = responseModel
                    });
                }
                break;
            }

            case "message_delta":
                if (root.TryGetProperty("delta", out var md) && md.ValueKind == JsonValueKind.Object
                    && md.TryGetProperty("stop_reason", out var sr))
                {
                    finishReason = MapFinishReason(sr.GetString());
                }
                if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object
                    && u.TryGetProperty("output_tokens", out var ot) && ot.TryGetInt64(out var otv))
                {
                    outputTokens = otv;
                }
                break;

            case "error":
                var errMsg = root.TryGetProperty("error", out var errObj) ? errObj.GetRawText() : data;
                throw new HttpRequestException($"Anthropic SSE error: {Truncate(errMsg, 600)}");
        }

        return results;
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is not null) return null;
        if (serviceType == typeof(ChatClientMetadata)) return _metadata;
        if (serviceType.IsInstanceOfType(this)) return this;
        return null;
    }

    public void Dispose()
    {
        // HttpClient lifetime matches the client instance created by AgentChatClientFactory.
        _http.Dispose();
    }

    private string ResolveModel(ChatOptions? options) =>
        !string.IsNullOrWhiteSpace(options?.ModelId) ? options.ModelId! : _defaultModel;

    private HttpRequestMessage BuildHttpRequest(string jsonPayload, bool stream)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, _messagesUrl)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrEmpty(_apiKey))
            req.Headers.TryAddWithoutValidation("x-api-key", _apiKey);
        req.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        if (stream)
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        return req;
    }

    private static string BuildRequestBody(IEnumerable<ChatMessage> messages, ChatOptions? options, string model, bool stream)
    {
        var systemParts = new List<string>();
        var apiMessages = new List<object>();

        foreach (var msg in messages)
        {
            if (msg.Role == ChatRole.System)
            {
                var txt = msg.Text;
                if (!string.IsNullOrEmpty(txt)) systemParts.Add(txt);
                continue;
            }

            if (msg.Role == ChatRole.Tool)
            {
                var toolBlocks = new List<object>();
                foreach (var item in msg.Contents)
                {
                    if (item is FunctionResultContent frc)
                    {
                        var resultText = frc.Result switch
                        {
                            null => string.Empty,
                            string s => s,
                            JsonElement je => je.GetRawText(),
                            _ => JsonSerializer.Serialize(frc.Result)
                        };
                        toolBlocks.Add(new
                        {
                            type = "tool_result",
                            tool_use_id = frc.CallId,
                            content = resultText
                        });
                    }
                }
                if (toolBlocks.Count > 0)
                    apiMessages.Add(new { role = "user", content = toolBlocks });
                continue;
            }

            var role = msg.Role == ChatRole.Assistant ? "assistant" : "user";
            var blocks = new List<object>();
            foreach (var item in msg.Contents)
            {
                switch (item)
                {
                    case TextContent tc when tc.Text is not null:
                        blocks.Add(new { type = "text", text = tc.Text });
                        break;
                    case FunctionCallContent fcc:
                        blocks.Add(new
                        {
                            type = "tool_use",
                            id = fcc.CallId,
                            name = fcc.Name,
                            input = fcc.Arguments ?? new Dictionary<string, object?>()
                        });
                        break;
                    case DataContent dc when dc.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase):
                        blocks.Add(new
                        {
                            type = "image",
                            source = new
                            {
                                type = "base64",
                                media_type = dc.MediaType,
                                data = Convert.ToBase64String(dc.Data.ToArray())
                            }
                        });
                        break;
                }
            }

            if (blocks.Count == 0 && !string.IsNullOrEmpty(msg.Text))
                blocks.Add(new { type = "text", text = msg.Text });
            if (blocks.Count > 0)
                apiMessages.Add(new { role, content = blocks });
        }

        if (apiMessages.Count == 0)
            apiMessages.Add(new { role = "user", content = new[] { new { type = "text", text = string.Empty } } });

        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["max_tokens"] = options?.MaxOutputTokens is > 0 ? options.MaxOutputTokens.Value : DefaultMaxTokens,
            ["messages"] = apiMessages,
            ["stream"] = stream
        };

        if (systemParts.Count > 0)
            body["system"] = string.Join("\n\n", systemParts);
        if (options?.Temperature is { } temp)
            body["temperature"] = temp;
        if (options?.TopP is { } topP)
            body["top_p"] = topP;
        if (options?.StopSequences is { Count: > 0 } stops)
            body["stop_sequences"] = stops;

        if (options?.Tools is { Count: > 0 } tools)
        {
            var mapped = new List<object>();
            foreach (var tool in tools)
            {
                if (tool is AIFunction fn)
                {
                    object schema = fn.JsonSchema.ValueKind == JsonValueKind.Object
                        ? fn.JsonSchema
                        : new { type = "object", properties = new Dictionary<string, object>() };
                    mapped.Add(new
                    {
                        name = fn.Name,
                        description = fn.Description ?? string.Empty,
                        input_schema = schema
                    });
                }
            }
            if (mapped.Count > 0)
                body["tools"] = mapped;
        }

        return JsonSerializer.Serialize(body, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });
    }

    private static IDictionary<string, object?>? ParseArguments(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in input.EnumerateObject())
            dict[prop.Name] = prop.Value.Clone();
        return dict;
    }

    private static ChatFinishReason? MapFinishReason(string? stopReason) => stopReason switch
    {
        "end_turn" or "stop_sequence" => ChatFinishReason.Stop,
        "max_tokens" => ChatFinishReason.Length,
        "tool_use" => ChatFinishReason.ToolCalls,
        _ => null
    };

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max];
}
