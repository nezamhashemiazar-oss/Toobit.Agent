using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.SemanticKernel;
using Toobit.Agent.Core.Configuration;

namespace Toobit.Agent.Brain;

/// <summary>Where an LLM request came from.</summary>
public enum TradeSource
{
    Chat,
    Autonomous
}

/// <summary>
/// Single choke point for every write the LLM can trigger through the
/// Trading plugin (orders, cancels, leverage, margin, TP/SL, closes).
/// <list type="bullet">
/// <item>Agent:Mcp:ReadOnly blocks writes outright.</item>
/// <item>Agent:Trading:DryRun (default true) simulates them and logs what would be sent.</item>
/// <item>Autonomous loop writes need Agent:Autonomous:AllowTrading=true.</item>
/// <item>Chat writes are parked until the user sends /confirm &lt;id&gt; when
/// Agent:Trading:RequireConfirmation is true (default).</item>
/// </list>
/// Implemented as a Semantic Kernel function-invocation filter, so it also
/// covers functions the model auto-invokes.
/// </summary>
public sealed class TradeGuard : IFunctionInvocationFilter, IAutoFunctionInvocationFilter
{
    public const string TradingPluginName = "Trading";

    /// <summary>Trading plugin functions that change exchange state.</summary>
    public static readonly IReadOnlySet<string> WriteFunctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "PlaceSpotOrder", "CancelSpotOrder", "PlaceFuturesOrder", "SetTradingStop",
        "CancelAllFuturesOrders", "CancelFuturesOrder", "SetLeverage", "SetMarginType", "ClosePosition"
    };

    private sealed record Scope(TradeSource Source, string SessionId);

    private sealed record PendingAction(
        string Id,
        string SessionId,
        KernelFunction Function,
        KernelArguments Arguments,
        string Summary,
        DateTimeOffset Expires);

    private static readonly AsyncLocal<Scope?> CurrentScope = new();
    private static readonly AsyncLocal<bool> Bypass = new();

    private readonly IOptions<AgentOptions> _options;
    private readonly ILogger<TradeGuard> _logger;
    private readonly ConcurrentDictionary<string, PendingAction> _pending = new(StringComparer.OrdinalIgnoreCase);

    public TradeGuard(IOptions<AgentOptions> options, ILogger<TradeGuard> logger)
    {
        _options = options;
        _logger = logger;
    }

    /// <summary>Marks the current async flow as a chat or autonomous request.</summary>
    public static IDisposable BeginScope(TradeSource source, string sessionId)
    {
        var previous = CurrentScope.Value;
        CurrentScope.Value = new Scope(source, sessionId);
        return new Restore(() => CurrentScope.Value = previous);
    }

    public static bool IsWriteFunction(KernelFunction function) =>
        string.Equals(function.PluginName, TradingPluginName, StringComparison.Ordinal) &&
        WriteFunctions.Contains(function.Name);

    /// <summary>Human-readable one-liner of the current safety mode.</summary>
    public string DescribeMode()
    {
        var o = _options.Value;
        if (o.Mcp.ReadOnly)
            return "READ-ONLY (all agent writes blocked)";
        if (o.Trading.DryRun)
            return "DRY-RUN (agent orders are simulated, nothing is sent to Toobit)";
        return o.Trading.RequireConfirmation
            ? "LIVE with confirmation (chat orders need /confirm <id>)"
            : "LIVE without confirmation (chat orders are sent immediately)";
    }

    // ----- Semantic Kernel filters -----

    public async Task OnFunctionInvocationAsync(FunctionInvocationContext context, Func<FunctionInvocationContext, Task> next)
    {
        if (!IsWriteFunction(context.Function) || Bypass.Value)
        {
            await next(context);
            return;
        }

        var opts = _options.Value;
        var scope = CurrentScope.Value ?? new Scope(TradeSource.Chat, "unknown");
        var summary = Summarize(context.Function, context.Arguments);

        if (opts.Mcp.ReadOnly)
        {
            _logger.LogWarning("Blocked {Source} write (read-only mode): {Summary}", scope.Source, summary);
            context.Result = new FunctionResult(context.Function,
                "BLOCKED: the server is in read-only mode (MCP_READ_ONLY=true). Nothing was sent to Toobit.");
            return;
        }

        if (scope.Source == TradeSource.Autonomous && !opts.Autonomous.AllowTrading)
        {
            _logger.LogInformation("Autonomous loop wanted to trade but AUTONOMOUS_ALLOW_TRADING=false: {Summary}", summary);
            context.Result = new FunctionResult(context.Function,
                "BLOCKED: autonomous trading is disabled (AUTONOMOUS_ALLOW_TRADING=false). Nothing was sent. " +
                "Describe the trade you recommend instead.");
            return;
        }

        if (opts.Trading.DryRun)
        {
            _logger.LogWarning("DRY-RUN {Source} write (not sent to Toobit): {Summary}", scope.Source, summary);
            context.Result = new FunctionResult(context.Function,
                $"DRY_RUN: simulated only, nothing was sent to Toobit ({summary}). " +
                "Live trading is off (TRADING_DRY_RUN=true). Tell the user it was a simulation.");
            return;
        }

        if (scope.Source == TradeSource.Chat && opts.Trading.RequireConfirmation)
        {
            PurgeExpired();
            var id = NewId();
            var ttl = TimeSpan.FromSeconds(Math.Clamp(opts.Trading.ConfirmationTtlSeconds, 30, 3600));
            _pending[id] = new PendingAction(
                id, scope.SessionId, context.Function,
                new KernelArguments(context.Arguments),
                summary, DateTimeOffset.UtcNow + ttl);
            _logger.LogInformation("Parked chat write {Id} for confirmation: {Summary}", id, summary);
            context.Result = new FunctionResult(context.Function,
                $"PENDING_CONFIRMATION id={id}: NOT sent yet ({summary}). " +
                $"Tell the user to reply /confirm {id} within {(int)ttl.TotalMinutes} minutes to send it, or /cancel to drop it.");
            return;
        }

        _logger.LogWarning("LIVE {Source} write sent to Toobit: {Summary}", scope.Source, summary);
        await next(context);
    }

    public async Task OnAutoFunctionInvocationAsync(AutoFunctionInvocationContext context, Func<AutoFunctionInvocationContext, Task> next)
    {
        await next(context);

        // Each request index is one model round-trip; stop the tool loop
        // after the configured number of rounds to cap cost and 429s.
        var max = Math.Max(1, _options.Value.Llm.MaxToolRounds);
        if (context.RequestSequenceIndex + 1 >= max)
        {
            _logger.LogInformation("Stopping tool calls after {Rounds} round(s) (LLM_MAX_TOOL_ROUNDS).", max);
            context.Terminate = true;
        }
    }

    // ----- Confirmation flow -----

    public IReadOnlyList<(string Id, string Summary, DateTimeOffset Expires)> ListPending(string sessionId)
    {
        PurgeExpired();
        return _pending.Values
            .Where(p => p.SessionId == sessionId)
            .OrderBy(p => p.Expires)
            .Select(p => (p.Id, p.Summary, p.Expires))
            .ToList();
    }

    /// <summary>Cancels one parked action (or all of the session's when id is empty).</summary>
    public int Cancel(string sessionId, string? id)
    {
        var removed = 0;
        foreach (var p in _pending.Values.Where(p => p.SessionId == sessionId &&
                     (string.IsNullOrWhiteSpace(id) || string.Equals(p.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))).ToList())
        {
            if (_pending.TryRemove(p.Id, out _))
                removed++;
        }
        return removed;
    }

    /// <summary>
    /// Executes a parked action for this session. When id is empty and exactly
    /// one action is pending, that one is confirmed.
    /// </summary>
    public async Task<string> ConfirmAsync(Kernel kernel, string sessionId, string? id, CancellationToken ct)
    {
        PurgeExpired();
        var mine = _pending.Values.Where(p => p.SessionId == sessionId).ToList();
        PendingAction? action;
        if (string.IsNullOrWhiteSpace(id))
        {
            if (mine.Count == 0)
                return "Nothing is waiting for confirmation.";
            if (mine.Count > 1)
                return "Several orders are waiting; send /confirm <id>:\n" +
                       string.Join('\n', mine.Select(p => $"• {p.Id}: {p.Summary}"));
            action = mine[0];
        }
        else
        {
            action = mine.FirstOrDefault(p => string.Equals(p.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (action is null)
                return $"No pending order with id {id.Trim()} (it may have expired). Ask again to create a new one.";
        }

        if (!_pending.TryRemove(action.Id, out _))
            return "That order was already confirmed or cancelled.";

        var opts = _options.Value;
        if (opts.Mcp.ReadOnly)
            return "Blocked: the server switched to read-only mode. Nothing was sent.";
        if (opts.Trading.DryRun)
            return "Blocked: the server is in dry-run mode now. Nothing was sent.";

        _logger.LogWarning("User confirmed {Id}; sending LIVE write to Toobit: {Summary}", action.Id, action.Summary);
        Bypass.Value = true;
        try
        {
            var result = await action.Function.InvokeAsync(kernel, action.Arguments, ct);
            var text = result.GetValue<object>()?.ToString() ?? "(no response)";
            return $"Sent: {action.Summary}\nExchange response: {Truncate(text, 1500)}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Confirmed order {Id} failed: {Error}", action.Id, ex.Message);
            return $"The exchange call failed: {ex.Message}";
        }
        finally
        {
            Bypass.Value = false;
        }
    }

    private void PurgeExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var p in _pending.Values.Where(p => p.Expires < now).ToList())
            _pending.TryRemove(p.Id, out _);
    }

    private static string NewId()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        Span<byte> bytes = stackalloc byte[5];
        RandomNumberGenerator.Fill(bytes);
        var sb = new StringBuilder(5);
        foreach (var b in bytes)
            sb.Append(alphabet[b % alphabet.Length]);
        return sb.ToString();
    }

    private static string Summarize(KernelFunction function, KernelArguments arguments)
    {
        var parts = arguments
            .Where(kv => kv.Value is not null && !string.IsNullOrWhiteSpace(Convert.ToString(kv.Value, CultureInfo.InvariantCulture)))
            .Select(kv => $"{kv.Key}={FormatValue(kv.Value)}");
        return $"{function.Name}({string.Join(", ", parts)})";
    }

    private static string FormatValue(object? value) => value switch
    {
        null => "null",
        JsonElement je => je.ToString(),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private sealed class Restore(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
