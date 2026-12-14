using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenConnect.Client.Cloud;

namespace OpenConnect.Docs.AssistantHost.Execution;

// A client instance is created for one already-authorized task. Its Cloud client
// must be bound by the host to the same tenant and application as that task.
internal sealed class CloudGatewayChatClient(
    IOpenConnectCloudClient cloud,
    string modelId,
    DateTimeOffset deadline,
    TimeProvider clock) : IChatClient
{
    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        cancellationToken.ThrowIfCancellationRequested();
        if (deadline <= clock.GetUtcNow())
            throw new OperationCanceledException("The execution deadline has elapsed.");
        var input = CreateInput(messages, options);
        var now = clock.GetUtcNow();
        var expiresAt = deadline < now.AddMinutes(5) ? deadline : now.AddMinutes(5);
        if (expiresAt <= now)
            throw new OperationCanceledException("The execution deadline has elapsed.");
        using var deadlineCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadlineCancellation.CancelAfter(expiresAt - now);
        var result = await cloud.ChatAsync(new CloudChatRequest(modelId, input, ExpiresAtUtc: expiresAt), deadlineCancellation.Token).ConfigureAwait(false);
        var contents = new List<AIContent>();
        if (!string.IsNullOrEmpty(result.Output))
            contents.Add(new TextContent(result.Output));
        if (result.ToolCalls is not null)
        {
            foreach (var call in result.ToolCalls)
            {
                var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(call.Function.Arguments)
                    ?? throw new InvalidDataException("Tool arguments are invalid.");
                contents.Add(new FunctionCallContent(call.Id, call.Function.Name, arguments));
            }
        }
        if (contents.Count == 0)
            throw new InvalidDataException("The inference response is empty.");
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            ModelId = result.ModelId,
            ResponseId = result.RequestId,
            FinishReason = result.FinishReason switch
            {
                "stop" => ChatFinishReason.Stop,
                "length" => ChatFinishReason.Length,
                "tool_calls" => ChatFinishReason.ToolCalls,
                null => null,
                _ => throw new InvalidDataException("The inference finish reason is invalid.")
            },
            Usage = new UsageDetails { InputTokenCount = result.Usage.InputTokens, OutputTokenCount = result.Usage.OutputTokens }
        };
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        cancellationToken.ThrowIfCancellationRequested();
        var input = CreateInput(messages, options);
        var now = clock.GetUtcNow();
        var expiresAt = deadline < now.AddMinutes(5) ? deadline : now.AddMinutes(5);
        if (expiresAt <= now)
            throw new OperationCanceledException("The execution deadline has elapsed.");
        using var deadlineCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadlineCancellation.CancelAfter(expiresAt - now);
        var hasOutput = false;
        await foreach (var item in cloud.StreamChatAsync(new CloudChatRequest(modelId, input, ExpiresAtUtc: expiresAt), deadlineCancellation.Token)
            .WithCancellation(deadlineCancellation.Token).ConfigureAwait(false))
        {
            deadlineCancellation.Token.ThrowIfCancellationRequested();
            switch (item.Kind)
            {
                case CloudChatStreamEventKind.Started:
                    yield return new ChatResponseUpdate(ChatRole.Assistant, []) { ResponseId = item.RequestId, ModelId = item.ModelId };
                    break;
                case CloudChatStreamEventKind.Delta:
                    if (!string.IsNullOrEmpty(item.Delta))
                    {
                        hasOutput = true;
                        yield return new ChatResponseUpdate(ChatRole.Assistant, item.Delta) { ResponseId = item.RequestId, ModelId = item.ModelId };
                    }
                    break;
                case CloudChatStreamEventKind.Completed:
                    var contents = new List<AIContent>();
                    if (item.ToolCalls is not null)
                    {
                        foreach (var call in item.ToolCalls)
                        {
                            var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(call.Function.Arguments)
                                ?? throw new InvalidDataException("Tool arguments are invalid.");
                            contents.Add(new FunctionCallContent(call.Id, call.Function.Name, arguments));
                            hasOutput = true;
                        }
                    }
                    if (!hasOutput)
                        throw new InvalidDataException("The inference response is empty.");
                    if (item.Usage is { } usage)
                        contents.Add(new UsageContent(new UsageDetails { InputTokenCount = usage.InputTokens, OutputTokenCount = usage.OutputTokens }));
                    yield return new ChatResponseUpdate(ChatRole.Assistant, contents)
                    {
                        ResponseId = item.RequestId,
                        ModelId = item.ModelId,
                        FinishReason = item.FinishReason switch
                        {
                            "stop" => ChatFinishReason.Stop,
                            "length" => ChatFinishReason.Length,
                            "tool_calls" => ChatFinishReason.ToolCalls,
                            null => null,
                            _ => throw new InvalidDataException("The inference finish reason is invalid.")
                        }
                    };
                    break;
                case CloudChatStreamEventKind.Canceled:
                    throw new OperationCanceledException("The inference stream was canceled.", deadlineCancellation.Token);
                default:
                    throw new InvalidOperationException("The inference stream is unavailable.");
            }
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType == typeof(IChatClient) ? this : null;

    public void Dispose() { }

    private CloudChatInput CreateInput(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        if (options is not null && (options.Temperature is not null || options.TopP is not null || options.TopK is not null ||
            options.FrequencyPenalty is not null || options.PresencePenalty is not null || options.Seed is not null ||
            options.Reasoning is not null || options.ConversationId is not null || options.ContinuationToken is not null ||
            options.StopSequences is { Count: > 0 } || options.AdditionalProperties is { Count: > 0 } ||
            options.RawRepresentationFactory is not null || options.AllowBackgroundResponses == true ||
            options.AllowMultipleToolCalls == false || options.ResponseFormat is not null and not ChatResponseFormatText ||
            options.ModelId is not null && !StringComparer.Ordinal.Equals(options.ModelId, modelId)))
            throw new NotSupportedException("The requested inference options are not supported by the cloud gateway.");
        var converted = new List<CloudChatMessage>();
        if (!string.IsNullOrEmpty(options?.Instructions))
            converted.Add(new CloudChatMessage("system", options.Instructions));
        foreach (var message in messages)
        {
            var role = message.Role == ChatRole.System ? "system" : message.Role == ChatRole.User ? "user" :
                message.Role == ChatRole.Assistant ? "assistant" : message.Role == ChatRole.Tool ? "tool" :
                throw new NotSupportedException("The chat role is not supported.");
            if (role == "tool")
            {
                if (message.Contents.Count == 0)
                    throw new NotSupportedException("The tool result is empty.");
                foreach (var item in message.Contents)
                {
                    if (item is not FunctionResultContent result)
                        throw new NotSupportedException("The tool result is not supported.");
                    var value = result.Result switch
                    {
                        string text => text,
                        JsonElement { ValueKind: JsonValueKind.String } json => json.GetString() ?? string.Empty,
                        _ => JsonSerializer.Serialize(result.Result)
                    };
                    converted.Add(new CloudChatMessage("tool", value) { ToolCallId = result.CallId });
                }
                continue;
            }
            var textParts = new List<string>();
            var calls = new List<CloudChatToolCall>();
            foreach (var item in message.Contents)
            {
                if (item is TextContent text)
                    textParts.Add(text.Text ?? string.Empty);
                else if (item is FunctionCallContent call && role == "assistant" && call.Exception is null)
                    calls.Add(new CloudChatToolCall(call.CallId, "function", new CloudChatFunctionCall(call.Name,
                        JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>()))));
                else
                    throw new NotSupportedException($"The chat content type '{item.GetType().Name}' is not supported.");
            }
            converted.Add(new CloudChatMessage(role, string.Concat(textParts)) { ToolCalls = calls.Count == 0 ? null : calls });
        }
        IReadOnlyList<CloudChatTool>? tools = null;
        if (options?.Tools is { Count: > 0 })
        {
            var result = new List<CloudChatTool>();
            foreach (var tool in options.Tools)
            {
                if (tool is not AIFunctionDeclaration function || tool.AdditionalProperties is { Count: > 0 })
                    throw new NotSupportedException("The tool definition is not supported.");
                result.Add(new CloudChatTool("function", new CloudChatFunction(function.Name, function.JsonSchema, function.Description)));
            }
            tools = result;
        }
        var choice = options?.ToolMode switch
        {
            null => null,
            AutoChatToolMode => "auto",
            NoneChatToolMode => "none",
            RequiredChatToolMode required when required.RequiredFunctionName is null => "required",
            _ => throw new NotSupportedException("The requested tool mode is not supported.")
        };
        if (tools is null && choice is "auto" or "none")
            choice = null;
        return new CloudChatInput(converted, options?.MaxOutputTokens ?? 1024) { Tools = tools, ToolChoice = choice };
    }
}
