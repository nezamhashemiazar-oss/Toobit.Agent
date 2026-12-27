using System.Globalization;
using System.Text;
using CryptoExchange.Net.Objects.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;
using Toobit.Agent.Core.Configuration;
using Toobit.Agent.Core.Services;
using Toobit.Net.Objects.Models;

namespace Toobit.Agent.Brain;

/// <summary>
/// Background autonomous agent with real function-calling.
/// Each cycle snapshots the watched symbols and a compact account summary,
/// then lets the LLM call a curated set of Trading plugin functions.
/// Provider failures are classified (see <see cref="LlmErrorInfo"/>):
/// 429/5xx back off exponentially, 401/402/403/404 pause the loop with one
/// clear log line, and providers that reject tools fall back to a no-tools mode.
/// Writes go through <see cref="TradeGuard"/> (off unless
/// Agent:Autonomous:AllowTrading, simulated while Agent:Trading:DryRun).
/// </summary>
public sealed class AutonomousAgentService : BackgroundService
{
    /// <summary>Read-only Trading functions offered to the loop.</summary>
    private static readonly string[] ReadFunctions =
    {
        "GetTicker", "GetOrderBook", "GetKlines", "GetMarkPrice", "GetFundingRate",
        "GetPositions", "GetFuturesOpenOrders", "GetSpotOpenOrders", "GetLeverage",
        "GetFuturesSymbolInfo", "RememberNote"
    };

    private readonly ILogger<AutonomousAgentService> _logger;
    private readonly IOptions<AgentOptions> _options;
    private readonly IExchangeService _exchange;
    private readonly MemoryStore _memory;
    private readonly Kernel _kernel;
    private bool _toolsDisabled;

    private bool IsAuthenticated =>
        !string.IsNullOrWhiteSpace(_options.Value.Toobit.ApiKey) &&
        !string.IsNullOrWhiteSpace(_options.Value.Toobit.ApiSecret);

    public AutonomousAgentService(
        ILogger<AutonomousAgentService> logger,
        IOptions<AgentOptions> options,
        IExchangeService exchange,
        MemoryStore memory,
        Kernel kernel)
    {
        _logger = logger;
        _options = options;
        _exchange = exchange;
        _memory = memory;
        _kernel = kernel;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting (web host, Telegram) before the first LLM call.
        await Task.Yield();

        var opts = _options.Value;
        var auto = opts.Autonomous;

        if (!auto.Enabled)
        {
            _logger.LogInformation("Autonomous agent is disabled (AUTONOMOUS_ENABLED=false).");
            return;
        }

        if (!_kernel.HasChatCompletion())
        {
            _logger.LogError("Autonomous agent not started: no LLM is configured (set LLM_PROVIDER, LLM_MODEL, LLM_API_KEY and LLM_ENDPOINT).");
            return;
        }

        if (auto.WatchSymbols.Count == 0)
        {
            _logger.LogError("Autonomous agent not started: AUTONOMOUS_WATCH_SYMBOLS is empty.");
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Max(Math.Max(5, auto.MinIntervalSeconds), auto.IntervalSeconds));
        if (auto.IntervalSeconds < auto.MinIntervalSeconds)
            _logger.LogWarning(
                "AUTONOMOUS_INTERVAL_SECONDS={Requested} is below the minimum {Min}s; using {Used}s (lower AUTONOMOUS_MIN_INTERVAL_SECONDS to override).",
                auto.IntervalSeconds, auto.MinIntervalSeconds, (int)interval.TotalSeconds);

        _toolsDisabled = !opts.Llm.EnableToolCalls;
        _logger.LogInformation(
            "Autonomous agent started. Interval: {Interval}s | Symbols: {Symbols} | Tools: {Tools} | Trading: {Trading}",
            (int)interval.TotalSeconds,
            string.Join(", ", auto.WatchSymbols),
            _toolsDisabled ? "off" : "on",
            !auto.AllowTrading ? "off (recommendations only)" : opts.Trading.DryRun ? "DRY-RUN" : "LIVE");
        if (auto.AllowTrading && !opts.Trading.DryRun && !opts.Mcp.ReadOnly)
            _logger.LogWarning("Autonomous LIVE trading is ON: the loop can place real orders without confirmation.");

        using var streamLifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var subscriptions = await StartUserStreamsAsync(streamLifetime.Token);

        var failures = 0;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var delay = interval;
                try
                {
                    await RunDecisionCycleAsync(stoppingToken);
                    if (failures > 0)
                        _logger.LogInformation("Autonomous cycle recovered after {Failures} failed attempt(s).", failures);
                    failures = 0;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    delay = HandleCycleFailure(ex, interval, ++failures);
                }

                await Task.Delay(delay, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // normal shutdown
        }
        finally
        {
            await streamLifetime.CancelAsync();
            foreach (var subscription in subscriptions)
            {
                try
                {
                    await subscription.CloseAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to close user data subscription");
                }
            }

            _logger.LogInformation("Autonomous agent stopped.");
        }
    }

    /// <summary>
    /// Logs one concise line for the failure and returns how long to wait
    /// before the next cycle.
    /// </summary>
    private TimeSpan HandleCycleFailure(Exception ex, TimeSpan interval, int failures)
    {
        var auto = _options.Value.Autonomous;
        var info = LlmErrorInfo.From(ex);
        _logger.LogDebug(ex, "Autonomous cycle failure details");

        if (info.Kind == LlmErrorKind.Other)
        {
            // Not an LLM HTTP failure (exchange, parsing, plugin...).
            _logger.LogWarning("Autonomous cycle failed: {Type}: {Message}", ex.GetType().Name, FirstLine(ex.Message));
            return Backoff(interval, failures, auto.MaxBackoffSeconds);
        }

        if (info.IsFatal)
        {
            var pause = TimeSpan.FromMinutes(Math.Max(1, auto.FatalPauseMinutes));
            _logger.LogError(
                "LLM provider refused the request ({Error}) - {Hint} Autonomous loop paused for {Minutes} min.",
                info.Describe(), info.Hint(), (int)pause.TotalMinutes);
            return pause;
        }

        if (info.Kind == LlmErrorKind.BadRequest && info.LooksLikeToolsUnsupported && !_toolsDisabled)
        {
            _toolsDisabled = true;
            _logger.LogWarning(
                "LLM rejected the tool definitions ({Error}). Continuing WITHOUT tool calls; set LLM_ENABLE_TOOL_CALLS=false to make this permanent or choose a model with function calling.",
                info.Describe());
            return interval;
        }

        var wait = Backoff(interval, failures, auto.MaxBackoffSeconds);
        if (info.RetryAfter is { } retryAfter && retryAfter > wait)
            wait = retryAfter;

        _logger.LogWarning(
            "Autonomous LLM call failed ({Error}) - {Hint} Next attempt in {Seconds}s (failure #{Failures}).",
            info.Describe(), info.Hint(), (int)wait.TotalSeconds, failures);
        return wait;
    }

    private static TimeSpan Backoff(TimeSpan interval, int failures, int maxSeconds)
    {
        var factor = Math.Pow(2, Math.Min(failures - 1, 10));
        var seconds = Math.Min(interval.TotalSeconds * factor, Math.Max(interval.TotalSeconds, maxSeconds));
        return TimeSpan.FromSeconds(seconds);
    }

    private async Task<List<UpdateSubscription>> StartUserStreamsAsync(CancellationToken ct)
    {
        var subscriptions = new List<UpdateSubscription>();
        var auto = _options.Value.Autonomous;
        var needsFutures = auto.WatchSymbols.Any(ToobitSymbols.IsFutures) ||
            auto.WatchSymbols.Any(s => s.Contains("SWAP", StringComparison.OrdinalIgnoreCase));

        if (!IsAuthenticated)
        {
            _logger.LogInformation("Toobit API credentials are not configured; user data streams are disabled.");
            return subscriptions;
        }

        try
        {
            var subscription = await _exchange.SubscribeSpotUserDataAsync(
                listenKey: null,
                onAccountMessage: e => LogUpdate("spot account", e.Data),
                onOrderMessage: e => LogUpdate("spot orders", e.Data),
                onUserTradeMessage: e => LogUpdate("spot trades", e.Data),
                ct: ct);

            if (subscription.Success && subscription.Data is not null)
                subscriptions.Add(subscription.Data);
            else
                _logger.LogWarning("Could not subscribe to spot user data: {Error}", subscription.Error?.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Spot user data stream failed (continuing without it): {Error}", ex.Message);
        }

        if (!needsFutures)
            return subscriptions;

        try
        {
            var subscription = await _exchange.SubscribeFuturesUserDataAsync(
                listenKey: null,
                onAccountMessage: e => LogUpdate("futures account", e.Data),
                onOrderMessage: e => LogUpdate("futures orders", e.Data),
                onPositionMessage: e => LogUpdate("futures positions", e.Data),
                onUserTradeMessage: e => LogUpdate("futures trades", e.Data),
                ct: ct);

            if (subscription.Success && subscription.Data is not null)
                subscriptions.Add(subscription.Data);
            else
                _logger.LogWarning("Could not subscribe to futures user data: {Error}", subscription.Error?.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Futures user data stream failed (continuing without it): {Error}", ex.Message);
        }

        return subscriptions;
    }

    private void LogUpdate<T>(string channel, T data)
    {
        if (!_logger.IsEnabled(LogLevel.Debug))
            return;

        _logger.LogDebug("User data update on {Channel}: {Data}",
            channel,
            ToobitResultFormatter.Serialize(data));
    }

    private async Task RunDecisionCycleAsync(CancellationToken ct)
    {
        var opts = _options.Value;
        var auto = opts.Autonomous;
        var chat = _kernel.GetRequiredService<IChatCompletionService>();
        var marketSnapshot = new StringBuilder();

        foreach (var symbol in auto.WatchSymbols)
        {
            if (ToobitSymbols.IsFutures(symbol))
            {
                var ticker = await _exchange.GetFuturesTickersAsync(symbol, ct: ct);
                AppendTicker(marketSnapshot, symbol, ticker.Success ? ticker.Data?.FirstOrDefault() : null, ticker.Error?.Message);
            }
            else
            {
                var ticker = await _exchange.GetSpotTickersAsync(symbol, ct);
                AppendTicker(marketSnapshot, symbol, ticker.Success ? ticker.Data?.FirstOrDefault() : null, ticker.Error?.Message);
            }
        }

        var account = IsAuthenticated
            ? await BuildAccountSummaryAsync(ct)
            : "(Toobit API keys not configured: account data unavailable)";
        var snapshot = Cap(marketSnapshot.ToString(), auto.MaxSnapshotChars / 3) ;
        account = Cap(account, Math.Max(500, auto.MaxSnapshotChars - snapshot.Length));

        var notes = _memory.FormatNotes();
        var systemPrompt = auto.SystemPrompt.Contains("{notes}")
            ? auto.SystemPrompt.Replace("{notes}", notes)
            : auto.SystemPrompt + $"\n\nUSER NOTES (long-term memory):\n{notes}";

        var tradingNote = !auto.AllowTrading
            ? "Trading is DISABLED for this loop: do not try to place orders. Recommend actions in text instead."
            : opts.Trading.DryRun
                ? "Trading runs in DRY-RUN mode: write calls are simulated and nothing reaches the exchange."
                : "Trading is LIVE: write calls place real orders. Be conservative.";

        var history = new ChatHistory();
        history.AddSystemMessage(systemPrompt + $"""


AUTONOMOUS CYCLE
- {tradingNote}
- {(_toolsDisabled ? "No tools are available this cycle; decide from the snapshot." : "Use the Trading functions only when the snapshot is not enough. Keep tool calls few.")}
- If no action is required, respond with exactly: HOLD
- Otherwise reply in at most 8 short lines: bias, key levels, action (or recommendation), invalidation.
""");

        history.AddUserMessage($"""
Current UTC time: {DateTime.UtcNow:O}

=== Market Snapshot ===
{snapshot}
=== Account Summary ===
{account}

Analyze the situation and decide (or HOLD).
""");

        var settings = new OpenAIPromptExecutionSettings
        {
            Temperature = opts.Llm.Temperature,
            MaxTokens = Math.Clamp(opts.Llm.MaxTokens, 64, 4096)
        };
        if (!_toolsDisabled)
        {
            var functions = SelectFunctions(auto.AllowTrading);
            if (functions.Count > 0)
                settings.FunctionChoiceBehavior = FunctionChoiceBehavior.Auto(functions, autoInvoke: true);
        }

        ChatMessageContent response;
        using (TradeGuard.BeginScope(TradeSource.Autonomous, "autonomous"))
        {
            response = await chat.GetChatMessageContentAsync(history, settings, _kernel, ct);
        }

        var content = response.Content?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(content) || content.Equals("HOLD", StringComparison.OrdinalIgnoreCase))
            _logger.LogInformation("Autonomous cycle -> HOLD");
        else
            _logger.LogInformation("Autonomous cycle decision:\n{Decision}", Cap(content, 2000));
    }

    private List<KernelFunction> SelectFunctions(bool allowTrading)
    {
        if (!_kernel.Plugins.TryGetPlugin(TradeGuard.TradingPluginName, out var plugin))
            return new List<KernelFunction>();

        return plugin
            .Where(f => ReadFunctions.Contains(f.Name, StringComparer.OrdinalIgnoreCase) ||
                        (allowTrading && TradeGuard.WriteFunctions.Contains(f.Name)))
            .ToList();
    }

    private static void AppendTicker(StringBuilder builder, string symbol, ToobitTicker? ticker, string? error)
    {
        if (ticker is null)
        {
            builder.AppendLine($"- {symbol}: unavailable ({error ?? "no data"})");
            return;
        }

        builder.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"- {symbol}: last={ticker.LastPrice} high={ticker.HighPrice} low={ticker.LowPrice} chg24h={ticker.PriceChangePercentage:F2}% qvol={ticker.QuoteVolume:F0}"));
    }

    /// <summary>
    /// Compact text summary: only non-zero balances and open positions, so the
    /// prompt stays small no matter how many assets the account lists.
    /// </summary>
    private async Task<string> BuildAccountSummaryAsync(CancellationToken ct)
    {
        var spot = await _exchange.GetSpotBalancesAsync(ct);
        var futures = await _exchange.GetFuturesBalancesAsync(ct);
        var positions = await _exchange.GetPositionsAsync(ct: ct);
        var sb = new StringBuilder();

        if (futures.Success && futures.Data is not null)
        {
            foreach (var b in futures.Data.Where(b => b.TotalBalance != 0 || b.AvailableBalance != 0))
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"futures {b.Asset}: total={b.TotalBalance} avail={b.AvailableBalance} posMargin={b.PositionMargin} uPnL={b.CrossUnrealizedPnl}"));
        }
        else
        {
            sb.AppendLine($"futures balances: error {futures.Error?.Message}");
        }

        if (positions.Success && positions.Data is not null)
        {
            var open = positions.Data.Where(p => p.Position != 0).ToList();
            if (open.Count == 0)
                sb.AppendLine("positions: none");
            foreach (var p in open)
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"position {p.Symbol} {p.PositionSide}: qty={p.Position} entry={p.AveragePrice} last={p.LastPrice} lev={p.Leverage} liq={p.LiquidationPrice} uPnL={p.UnrealizedPnl}"));
        }
        else
        {
            sb.AppendLine($"positions: error {positions.Error?.Message}");
        }

        if (spot.Success && spot.Data?.Balances is not null)
        {
            var rows = spot.Data.Balances
                .Where(b => b.Total != 0)
                .OrderByDescending(b => b.Total)
                .Take(15)
                .Select(b => string.Create(CultureInfo.InvariantCulture, $"{b.Asset}={b.Total}"))
                .ToList();
            sb.AppendLine(rows.Count == 0 ? "spot: empty" : "spot: " + string.Join(", ", rows));
        }
        else
        {
            sb.AppendLine($"spot balances: error {spot.Error?.Message}");
        }

        return sb.ToString();
    }

    private static string Cap(string text, int max)
    {
        max = Math.Max(200, max);
        return text.Length <= max ? text : text[..max] + "\n…(truncated)";
    }

    private static string FirstLine(string text)
    {
        var i = text.IndexOfAny(['\r', '\n']);
        var line = i > 0 ? text[..i] : text;
        return line.Length > 300 ? line[..300] + "…" : line;
    }
}
