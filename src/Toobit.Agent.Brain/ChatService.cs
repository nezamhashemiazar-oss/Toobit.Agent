using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;
using Toobit.Agent.Core.Configuration;
using Toobit.Agent.Core.Services;

namespace Toobit.Agent.Brain;

/// <summary>
/// Interactive chat with the same Semantic Kernel + Trading plugin used by the
/// autonomous loop. Conversations are kept per session (Telegram chat or CLI)
/// and persisted under ~/.toobit-agent/chats.
/// </summary>
public sealed class ChatService
{
    private readonly ILogger<ChatService> _logger;
    private readonly IOptions<AgentOptions> _options;
    private readonly Kernel _kernel;
    private readonly MemoryStore _memory;
    private readonly ChatHistoryStore _store;
    private readonly TradeGuard _guard;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();

    public ChatService(
        ILogger<ChatService> logger,
        IOptions<AgentOptions> options,
        Kernel kernel,
        MemoryStore memory,
        ChatHistoryStore store,
        TradeGuard guard)
    {
        _guard = guard;
        _logger = logger;
        _options = options;
        _kernel = kernel;
        _memory = memory;
        _store = store;
    }

    public async Task<string> SendAsync(string sessionId, string userMessage, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userMessage))
            throw new ArgumentException("Message cannot be empty.", nameof(userMessage));

        var gate = _gates.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!_kernel.HasChatCompletion())
                throw new InvalidOperationException(
                    "No LLM is configured on the server. Set LLM_PROVIDER, LLM_MODEL, LLM_API_KEY and LLM_ENDPOINT, then redeploy.");
            var chat = _kernel.GetRequiredService<IChatCompletionService>();
            var opts = _options.Value;
            var auto = opts.Autonomous;

            var notes = _memory.FormatNotes();
            var basePrompt = auto.SystemPrompt.Contains("{notes}")
                ? auto.SystemPrompt.Replace("{notes}", notes)
                : auto.SystemPrompt + $"\n\nUSER NOTES (long-term memory):\n{notes}";

            var history = new ChatHistory();
            history.AddSystemMessage(basePrompt + $"""

DIRECT CHAT MODE
- You are also talking directly with the user now (Telegram bot / CLI interactive chat), in addition to the MCP server and the autonomous loop.
- Answer the user's message. Use the Trading plugin functions whenever you need live market data, account data or to execute an action.
- Current UTC time: {DateTime.UtcNow:O}
- Do not answer with only HOLD in direct chat; always respond to what the user asked.
- Order safety mode right now: {_guard.DescribeMode()}.
""");

            foreach (var turn in _store.Load(sessionId))
            {
                if (turn.Role == "assistant")
                    history.AddAssistantMessage(turn.Content);
                else
                    history.AddUserMessage(turn.Content);
            }

            history.AddUserMessage(userMessage);

            var settings = new OpenAIPromptExecutionSettings
            {
                Temperature = opts.Llm.Temperature,
                MaxTokens = opts.Llm.MaxTokens
            };
            if (opts.Llm.EnableToolCalls)
                settings.FunctionChoiceBehavior = FunctionChoiceBehavior.Auto(autoInvoke: true);

            ChatMessageContent response;
            using (TradeGuard.BeginScope(TradeSource.Chat, sessionId))
            {
                response = await chat.GetChatMessageContentAsync(history, settings, _kernel, ct);
            }
            var answer = response.Content?.Trim();
            if (string.IsNullOrWhiteSpace(answer))
                throw new InvalidOperationException("The LLM returned an empty response.");

            _store.Append(sessionId, userMessage, answer, Math.Max(2, opts.Chat.MaxHistoryMessages));
            _logger.LogInformation(
                "Chat reply for session {SessionId} ({Length} chars)",
                sessionId,
                answer.Length);
            return answer;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Reset(string sessionId)
    {
        _store.Clear(sessionId);
        _guard.Cancel(sessionId, null);
    }

    /// <summary>Sends a parked order after the user typed /confirm [id].</summary>
    public Task<string> ConfirmAsync(string sessionId, string? id, CancellationToken ct = default)
        => _guard.ConfirmAsync(_kernel, sessionId, id, ct);

    /// <summary>Drops a parked order (all of them when id is empty).</summary>
    public string CancelPending(string sessionId, string? id)
    {
        var removed = _guard.Cancel(sessionId, id);
        return removed == 0 ? "Nothing was waiting for confirmation." : $"Cancelled {removed} pending order(s). Nothing was sent.";
    }

    /// <summary>Lists parked orders for the session.</summary>
    public string DescribePending(string sessionId)
    {
        var pending = _guard.ListPending(sessionId);
        if (pending.Count == 0)
            return $"No orders waiting for confirmation.\nMode: {_guard.DescribeMode()}";
        return "Waiting for confirmation:\n" +
               string.Join('\n', pending.Select(p => $"• {p.Id}: {p.Summary} (expires {p.Expires:HH:mm} UTC)")) +
               "\nSend /confirm <id> or /cancel <id>.";
    }

    public string DescribeMode() => _guard.DescribeMode();
}
