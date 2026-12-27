using System.Net;
using System.Text.Json;
using CryptoExchange.Net.Objects.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;
using Toobit.Agent.Brain.Plugins;
using Toobit.Agent.Core.Configuration;
using Toobit.Agent.Core.Services;
using Toobit.Net.Objects.Models;

namespace Toobit.Agent.Brain;

/// <summary>
/// Background autonomous agent with real function-calling.
/// Uses Semantic Kernel + TradingPlugin so the LLM can call the documented
/// Toobit.Net endpoints directly.
/// </summary>
public sealed class AutonomousAgentService : BackgroundService
{
    private readonly ILogger<AutonomousAgentService> _logger;
    private readonly IOptions<AgentOptions> _options;
    private readonly IExchangeService _exchange;
    private readonly MemoryStore _memory;
    private readonly Kernel _kernel;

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
        var auto = _options.Value.Autonomous;

        if (!auto.Enabled)
        {
            _logger.LogInformation("Autonomous agent is disabled in configuration.");
            return;
        }

        _logger.LogInformation(
            "Autonomous agent started with function-calling. Interval: {Interval}s | Symbols: {Symbols}",
            auto.IntervalSeconds,
            string.Join(", ", auto.WatchSymbols));

        if (!_kernel.Plugins.Contains("Trading"))
        {
            _kernel.Plugins.AddFromObject(new TradingPlugin(_exchange, _memory), "Trading");
            _logger.LogInformation("TradingPlugin registered for function-calling.");
        }

        using var streamLifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var subscriptions = await StartUserStreamsAsync(streamLifetime.Token);
        // LLM errors that will not fix themselves within one interval (quota,
        // bad key, unknown model) pause the loop instead of retrying and
        // logging a full stack trace every few seconds.
        var configErrorCooldown = TimeSpan.FromMinutes(15);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var delay = TimeSpan.FromSeconds(Math.Max(5, auto.IntervalSeconds));
                try
                {
                    await RunDecisionCycleAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (HttpOperationException ex) when (ex.StatusCode == HttpStatusCode.PaymentRequired)
                {
                    delay = configErrorCooldown;
                    _logger.LogError(
                        "LLM quota exhausted (HTTP 402): {Reason} Autonomous cycle paused for {Minutes} minutes. " +
                        "Point Agent__Llm__ApiKey / Agent__Llm__Model / Agent__Llm__Endpoint at a funded provider and restart.",
                        SummarizeProviderError(ex), configErrorCooldown.TotalMinutes);
                }
                catch (HttpOperationException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    delay = configErrorCooldown;
                    _logger.LogError(
                        "LLM rejected the API key (HTTP {StatusCode}): {Reason} Autonomous cycle paused for {Minutes} minutes. " +
                        "Check Agent__Llm__ApiKey (and Agent__Llm__Endpoint / Agent__Llm__Model), then restart.",
                        (int?)ex.StatusCode, SummarizeProviderError(ex), configErrorCooldown.TotalMinutes);
                }
                catch (HttpOperationException ex) when ((int?)ex.StatusCode == 429)
                {
                    delay = TimeSpan.FromSeconds(Math.Max(60, auto.IntervalSeconds * 2));
                    _logger.LogWarning(
                        "LLM rate limited (HTTP 429): {Reason} Retrying in {Delay}s.",
                        SummarizeProviderError(ex), delay.TotalSeconds);
                }
                catch (HttpOperationException ex) when ((int?)ex.StatusCode is 400 or 404)
                {
                    delay = configErrorCooldown;
                    _logger.LogError(
                        "LLM rejected the request (HTTP {StatusCode}): {Reason} Autonomous cycle paused for {Minutes} minutes. " +
                        "Check Agent__Llm__Model / Agent__Llm__Endpoint / Agent__Llm__Provider.",
                        (int?)ex.StatusCode, SummarizeProviderError(ex), configErrorCooldown.TotalMinutes);
                }
                catch (HttpOperationException ex)
                {
                    _logger.LogWarning(
                        "LLM call failed (HTTP {StatusCode}): {Reason} Retrying next cycle.",
                        (int?)ex.StatusCode, SummarizeProviderError(ex));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in autonomous decision cycle");
                }

                await Task.Delay(delay, stoppingToken);
            }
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
            _logger.LogWarning(ex, "Spot user data stream failed (continuing without it)");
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
            _logger.LogWarning(ex, "Futures user data stream failed (continuing without it)");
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
        var auto = _options.Value.Autonomous;
        var chat = _kernel.GetRequiredService<IChatCompletionService>();
        var marketSnapshot = new System.Text.StringBuilder();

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

        var accountJson = await BuildAccountSummaryAsync(ct);
        var history = new ChatHistory();

        var notes = _memory.FormatNotes();
        var systemPrompt = auto.SystemPrompt.Contains("{notes}")
            ? auto.SystemPrompt.Replace("{notes}", notes)
            : auto.SystemPrompt + $"\n\nUSER NOTES (long-term memory):\n{notes}";

        history.AddSystemMessage(systemPrompt + """

You have access to the Trading plugin functions. Use them when you need more data or want to execute trades.
Always prefer calling tools rather than guessing prices or positions.
If no action is required, respond with exactly: HOLD
""");

        history.AddUserMessage($"""
Current UTC time: {DateTime.UtcNow:O}

=== Market Snapshot ===
{marketSnapshot}

=== Account Summary ===
{accountJson}

Analyze the situation. Call any Trading.* functions you need, then decide and execute the best actions (or HOLD).
""");

        var settings = new OpenAIPromptExecutionSettings
        {
            Temperature = _options.Value.Llm.Temperature,
            MaxTokens = _options.Value.Llm.MaxTokens,
            ToolCallBehavior = ToolCallBehavior.AutoInvokeKernelFunctions
        };

        var response = await chat.GetChatMessageContentAsync(history, settings, _kernel, ct);
        var content = response.Content?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(content) || content.Equals("HOLD", StringComparison.OrdinalIgnoreCase))
            _logger.LogInformation("Autonomous cycle -> HOLD");
        else
            _logger.LogInformation("Autonomous cycle decision:\n{Decision}", content);
    }

    private static string SummarizeProviderError(HttpOperationException ex)
    {
        var text = ex.ResponseContent;
        if (string.IsNullOrWhiteSpace(text))
            text = ex.Message;
        if (string.IsNullOrWhiteSpace(text))
            return "(no provider message)";

        // OpenAI-compatible errors are JSON: {"error":{"message":"...","type":"..."}}.
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.String)
                    return OneLine(err.GetString());
                if (err.ValueKind == JsonValueKind.Object &&
                    err.TryGetProperty("message", out var msg) &&
                    msg.ValueKind == JsonValueKind.String)
                {
                    return OneLine(msg.GetString());
                }
            }
        }
        catch (JsonException)
        {
            // not JSON — fall through to the raw body
        }

        return OneLine(text);
    }

    private static string OneLine(string? value, int maxLength = 300)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "(no provider message)";
        var line = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= maxLength ? line : line[..maxLength] + "…";
    }

    private static void AppendTicker(
        System.Text.StringBuilder builder,
        string symbol,
        ToobitTicker? ticker,
        string? error)
    {
        if (ticker is null)
        {
            builder.AppendLine($"- {symbol}: unavailable ({error})");
            return;
        }

        builder.AppendLine(
            $"- {symbol}: Last={ticker.LastPrice} | 24h Change={ticker.PriceChangePercentage:F2}% | " +
            $"Vol={ticker.QuoteVolume:N0}");
    }

    private async Task<string> BuildAccountSummaryAsync(CancellationToken ct)
    {
        var spot = await _exchange.GetSpotBalancesAsync(ct);
        var futures = await _exchange.GetFuturesBalancesAsync(ct);
        var positions = await _exchange.GetPositionsAsync(ct: ct);

        if (!spot.Success && !futures.Success)
            return ToobitResultFormatter.FormatError(spot.Error ?? futures.Error);

        return ToobitResultFormatter.Serialize(new
        {
            spotBalances = spot.Data,
            futuresBalances = futures.Data,
            positions = positions.Data
        });
    }
}
