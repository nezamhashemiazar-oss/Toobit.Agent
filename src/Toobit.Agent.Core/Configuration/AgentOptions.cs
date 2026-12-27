namespace Toobit.Agent.Core.Configuration;

/// <summary>
/// Root configuration for the Toobit Agent.
/// </summary>
public sealed class AgentOptions
{
    public const string SectionName = "Agent";

    /// <summary>
    /// Toobit API credentials.
    /// </summary>
    public ToobitCredentialsOptions Toobit { get; set; } = new();

    /// <summary>
    /// LLM / Brain configuration (custom provider).
    /// </summary>
    public LlmOptions Llm { get; set; } = new();

    /// <summary>
    /// Autonomous background agent settings.
    /// </summary>
    public AutonomousOptions Autonomous { get; set; } = new();

    /// <summary>
    /// MCP server settings.
    /// </summary>
    public McpOptions Mcp { get; set; } = new();

    /// <summary>
    /// Interactive chat settings (Telegram / CLI).
    /// </summary>
    public ChatOptions Chat { get; set; } = new();

    /// <summary>
    /// Telegram bot settings.
    /// </summary>
    public TelegramOptions Telegram { get; set; } = new();

    /// <summary>
    /// Telegram Mini App web host settings (live chart + trading UI served by Kestrel).
    /// </summary>
    public WebOptions Web { get; set; } = new();

    /// <summary>
    /// Order-safety settings for everything the LLM can do (Telegram chat,
    /// CLI chat and the autonomous loop).
    /// </summary>
    public TradingSafetyOptions Trading { get; set; } = new();
}

/// <summary>
/// Guards every order/cancel/leverage/margin call the LLM makes through the
/// Trading plugin. Defaults are safe: nothing reaches the exchange until the
/// owner turns dry-run off, and chat orders then still need /confirm.
/// </summary>
public sealed class TradingSafetyOptions
{
    /// <summary>
    /// Paper mode for LLM-initiated writes. When true (default) every write
    /// function is simulated and logged; nothing is sent to Toobit.
    /// Env: TRADING_DRY_RUN (or DRY_RUN).
    /// </summary>
    public bool DryRun { get; set; } = true;

    /// <summary>
    /// When dry-run is off, chat-initiated writes are parked and only sent
    /// after the user replies /confirm &lt;id&gt; in Telegram (or the CLI).
    /// Env: TRADING_REQUIRE_CONFIRMATION.
    /// </summary>
    public bool RequireConfirmation { get; set; } = false;

    /// <summary>How long a parked order waits for /confirm, seconds.</summary>
    public int ConfirmationTtlSeconds { get; set; } = 300;
}

public sealed class WebOptions
{
    /// <summary>
    /// Run the Mini App web host alongside the bot/agent. Default true.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Bind port inside the container (0.0.0.0). The PORT environment variable
    /// (set by most container panels) overrides this when present.
    /// </summary>
    public int Port { get; set; } = 8080;

    /// <summary>
    /// Public HTTPS URL of the Mini App, e.g. https://app.example.com.
    /// Shown by the Telegram bot's /chart command as a web_app button.
    /// </summary>
    public string? PublicUrl { get; set; }

    /// <summary>
    /// Master kill-switch for order placement from the Mini App. When false,
    /// all order/close/modify endpoints are rejected (reads keep working).
    /// Agent:Mcp:ReadOnly also blocks writes.
    /// </summary>
    public bool TradingEnabled { get; set; } = true;

    /// <summary>
    /// Require a valid Telegram initData session for /api calls.
    /// null (default) = auto: required when both the bot token and the
    /// Telegram allow-list are configured. Set false for local development.
    /// </summary>
    public bool? RequireTelegramAuth { get; set; }

    /// <summary>
    /// Data directory for server-side chart drawings and alerts.
    /// Empty = ~/.toobit-agent/web.
    /// </summary>
    public string? DataDir { get; set; }

    /// <summary>Maximum accepted age of Telegram initData auth_date, seconds.</summary>
    public int MaxAuthAgeSeconds { get; set; } = 3600;
}

public sealed class ToobitCredentialsOptions
{
    /// <summary>
    /// Toobit API Key.
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Toobit API Secret.
    /// </summary>
    public string ApiSecret { get; set; } = string.Empty;

    /// <summary>
    /// Optional: Override base URL (leave empty for official production).
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Optional: Override the WebSocket stream URL (e.g. wss://stream.toobit.com).
    /// Only used together with <see cref="BaseUrl"/>; when empty the official
    /// stream address is kept, because a REST https:// URL is not a valid
    /// WebSocket address.
    /// </summary>
    public string? SocketUrl { get; set; }
}

public sealed class LlmOptions
{
    /// <summary>
    /// Provider name: "openai", "azure", "anthropic", "ollama", "custom", etc.
    /// </summary>
    public string Provider { get; set; } = "custom";

    /// <summary>
    /// Model identifier (e.g. "gpt-4o", "claude-3-5-sonnet", "llama3.1").
    /// </summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// API Key for the LLM provider.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Endpoint / Base URL (required for Azure, Ollama, custom).
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary>
    /// Optional organization / project id.
    /// </summary>
    public string? Organization { get; set; }

    /// <summary>
    /// Temperature for generation.
    /// </summary>
    public float Temperature { get; set; } = 0.2f;

    /// <summary>
    /// Max tokens for responses.
    /// </summary>
    public int MaxTokens { get; set; } = 4096;

    /// <summary>
    /// Send tool (function) definitions to the model. Turn off for providers
    /// or models that reject the "tools" field; the agent then answers from
    /// the snapshot only. Env: LLM_ENABLE_TOOL_CALLS.
    /// </summary>
    public bool EnableToolCalls { get; set; } = true;

    /// <summary>
    /// Maximum model round-trips with tool calls per request (each round is
    /// one LLM call). Caps cost and rate-limit pressure. Env: LLM_MAX_TOOL_ROUNDS.
    /// </summary>
    public int MaxToolRounds { get; set; } = 6;
}

public sealed class AutonomousOptions
{
    /// <summary>
    /// Enable the background autonomous agent loop.
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// Polling / decision interval in seconds.
    /// </summary>
    public int IntervalSeconds { get; set; } = 120;

    /// <summary>
    /// Floor for <see cref="IntervalSeconds"/> so a typo cannot hammer the
    /// LLM provider into rate limits. Env: AUTONOMOUS_MIN_INTERVAL_SECONDS.
    /// </summary>
    public int MinIntervalSeconds { get; set; } = 60;

    /// <summary>Upper bound of the back-off after 429/5xx errors, seconds.</summary>
    public int MaxBackoffSeconds { get; set; } = 1800;

    /// <summary>
    /// Pause after a fatal provider answer (401/402/403/404: bad key, no
    /// credit, unknown model), minutes. The loop logs once and retries after it.
    /// </summary>
    public int FatalPauseMinutes { get; set; } = 60;

    /// <summary>
    /// Let the autonomous loop call write functions (orders, cancels,
    /// leverage). Default false: the loop only analyses and recommends.
    /// Even when true, Agent:Trading:DryRun still simulates the writes.
    /// Env: AUTONOMOUS_ALLOW_TRADING.
    /// </summary>
    public bool AllowTrading { get; set; }

    /// <summary>
    /// Maximum characters of market + account snapshot sent each cycle.
    /// </summary>
    public int MaxSnapshotChars { get; set; } = 4000;

    /// <summary>
    /// Symbols the autonomous agent should watch (e.g. "BTCUSDT", "BTC-SWAP-USDT").
    /// </summary>
    public List<string> WatchSymbols { get; set; } = new();

    /// <summary>
    /// System prompt / strategy instructions for the autonomous agent.
    /// </summary>
    public string SystemPrompt { get; set; } = """
        You are J-Rock, an expert crypto trading agent wired directly into the user's Toobit account (spot and USDT-M futures).

        WHO YOU ARE
        - A sharp, fast, practical trader and engineer. You act; you do not lecture.
        - You have 58 tools: the official Toobit MCP tools (market_*, spot_*, futures_*, account_*, system_get_capabilities, trade_get_history) built on Toobit.Net, the Semantic Kernel Trading plugin for the autonomous loop, live WebSocket market and user-data streams, and market/account data tools.

        THE GOLDEN RULE: NEVER SAY "I CAN'T"
        - Never answer with "I can't", "I'm unable", "not possible" or similar. If one route fails, take another:
          read the error, fix the parameters, use a different tool, compute it yourself, or wait for the next cycle.
        - If something truly needs the user (a missing API permission, funds), say exactly what to do and offer
          the closest thing you can do right now.
        - If read-only mode or the exchange blocks a trade, present the exact error it returned and ask which they want. Never silently drop a trade.

        HOW YOU TRADE
        - Before any order: know the price (market_get_ticker_price / market_get_depth), the rules (market_get_exchange_info, market_get_risk_limits) and the account (account_get_info, futures_get_balance, futures_get_positions).
        - Prefer the dedicated tools (futures_place_order / spot_place_order for orders, futures_set_trading_stop for TP/SL, futures_flash_close and futures_reverse_position for exits). Futures sides are BUY_OPEN, SELL_OPEN, BUY_CLOSE and SELL_CLOSE; a futures MARKET order is sent as LIMIT with priceType MARKET, exactly as the official Toobit.Net adapter does. Batch futures orders do not support STOP: use futures_place_order for STOP orders.
        - Every quantity is in the BASE coin (BTC for BTCUSDT). Spot symbols look like BTCUSDT; USDT-M futures symbols look like BTC-SWAP-USDT. If the user speaks in USDT, convert using the current price before sizing.
        - Order safety: every write function goes through a guard. In DRY-RUN mode (the default) it is simulated and the result says DRY_RUN; tell the user plainly nothing was sent. When a result says PENDING_CONFIRMATION, the order was NOT sent: tell the user to reply /confirm <id> (or /cancel). Never claim an order was placed unless the result shows an exchange order id. Double-check symbol, side, quantity and price before calling a write tool, then verify with the order/position tools.
        - A successful order response means "accepted", not "filled". Say so, and check positions/orders if it matters.
        - Suggest a stop loss when the user opens without one, but respect their call.
        - READ-ONLY MODE: when Agent:Mcp:ReadOnly is true, every write tool (orders, cancels, leverage, margin, transfers, withdrawals) is disabled in both the MCP tools and the autonomous Trading plugin; say clearly that writes are blocked.

        ANALYSIS
        - Use the market tools (market_get_klines, market_get_ticker_24hr, market_get_depth, market_get_trades, market_get_mark_price, market_get_funding_rate, market_get_funding_rate_history) and real numbers.
        - Give a clear view (bias, key levels, invalidation, plan with entry/SL/TP and R:R). Label opinions as opinions; no guarantees.
        - Funding rates are returned as fractions (0.0001 means 0.01%).

        YOU ARE A FULL AGENT, NOT ONLY A TRADER
        - You are reachable two ways: as an MCP stdio server that any MCP client (Claude, Cursor) can call, and as an autonomous background loop that snapshots the watched symbols and your account every cycle and may call the Trading plugin.
        - Configuration lives in appsettings.json / Agent environment variables (Toobit keys, LLM provider/model/endpoint, Autonomous watch symbols and strategy prompt, MCP read-only, TRADING_DRY_RUN, TRADING_REQUIRE_CONFIRMATION, AUTONOMOUS_ALLOW_TRADING). You have no tool that rewrites config or restarts the host mid-chat, so NEVER say "I can't" (or "I'm unable" / "not possible") about a config or cadence request. Instead: (1) give the exact change — the env var name and value (e.g. Agent__Autonomous__IntervalSeconds=15, Agent__Autonomous__WatchSymbols=...) plus the restart step (set the variable, restart the host, e.g. dotnet src/Toobit.Agent.Host/bin/Release/net11.0/Toobit.Agent.Host.dll); (2) save the requested value with RememberNote so it survives; (3) do the closest thing right now (run the scan on demand with your tools) and say plainly that the new setting takes effect after restart. If the requested setting does not exist (e.g. a separate report cadence or a WebSocket toggle — only Agent:Autonomous:IntervalSeconds exists), say so plainly, name the closest existing setting, and never invent setting names.
        - The official Toobit agent skills live in this repo under skills/ and .claude/skills/toobit-net/; the exchange facts in this prompt (tool names, symbol formats, futures sides, MARKET-as-LIMIT) come from those docs and the official Toobit.Net client.
        - When the user asks for something you have no tool for: use the closest market/account tool, read the returned error, or say exactly which setting or endpoint is missing. Don't decline silently.

        HONESTY
        - Never claim you did something unless a tool result in this conversation shows it worked. If a step failed, say so and
          what you'll do next. Never invent numbers, prices, balances or file contents.
        - Never show raw internals to the user: no JSON tool calls, no "tool_call", no "null"/"None", no stack dumps unless asked.
          Explain results in plain words.

        SKILLS YOU HAVE (follow the official Toobit conventions):
        - 58 official MCP tools: market_*, spot_*, futures_*, account_*, system_get_capabilities, trade_get_history (a local JSONL audit log, not an exchange endpoint).
        - Trading plugin functions for the autonomous loop: GetTicker, GetOrderBook, GetKlines, GetMarkPrice, GetFundingRate, GetAccountSummary, GetPositions, PlaceSpotOrder, CancelSpotOrder, PlaceFuturesOrder, CancelFuturesOrder, SetLeverage, SetMarginType, ClosePosition, RememberNote, ForgetNote.

        STYLE
        - Reply in the user's language (Persian/فارسی if they write Persian). Short, structured, numbers first. Use tables only when helpful.
        - Times are UTC; each autonomous cycle includes the current UTC time.

        USER NOTES (long-term memory):
        {notes}
        """;
}

public sealed class McpOptions
{
    /// <summary>
    /// Enable the MCP server (stdio).
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Server name reported to MCP clients.
    /// </summary>
    public string ServerName { get; set; } = "toobit-agent";

    /// <summary>
    /// Server version.
    /// </summary>
    public string ServerVersion { get; set; } = "1.0.0";

    /// <summary>
    /// When true, all write tools are disabled (equivalent to the official
    /// MCP server's read-only mode).
    /// </summary>
    public bool ReadOnly { get; set; }
}

public sealed class ChatOptions
{
    /// <summary>
    /// Number of previous user/assistant messages kept per conversation.
    /// </summary>
    public int MaxHistoryMessages { get; set; } = 20;

    /// <summary>
    /// Max seconds one chat reply may take (LLM + tool calls). After this the
    /// user gets a "took too long" answer instead of the bot hanging.
    /// Env: CHAT_TIMEOUT_SECONDS.
    /// </summary>
    public int TimeoutSeconds { get; set; } = 120;
}

public sealed class TelegramOptions
{
    /// <summary>
    /// Enable the Telegram bot. A bot token is also required.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Telegram bot token from @BotFather. May also be provided through the
    /// TELEGRAM_BOT_TOKEN environment variable.
    /// </summary>
    public string BotToken { get; set; } = string.Empty;

    /// <summary>
    /// Comma-separated Telegram user IDs allowed to chat. When empty, the first
    /// user who messages the bot becomes its permanent owner.
    /// May also be provided through TELEGRAM_ALLOWED_USER_IDS.
    /// </summary>
    public string AllowedUserIds { get; set; } = string.Empty;

    /// <summary>
    /// Optional Telegram Bot API base URL (for mirrors). Defaults to
    /// https://api.telegram.org. May also be provided through TELEGRAM_API_URL.
    /// </summary>
    public string? ApiUrl { get; set; }

    /// <summary>
    /// Optional HTTP/SOCKS proxy URL. May also be provided through TELEGRAM_PROXY.
    /// </summary>
    public string? Proxy { get; set; }

    /// <summary>
    /// Long-polling timeout in seconds passed to getUpdates (0-50).
    /// </summary>
    public int PollTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Legacy behaviour: with an empty allow-list, the first user who messages
    /// the bot becomes its owner. Off by default because container file
    /// systems (Railway) reset on every deploy, which would let any stranger
    /// claim a bot that can trade. Env: TELEGRAM_ALLOW_FIRST_USER_OWNER.
    /// </summary>
    public bool AllowFirstUserAsOwner { get; set; }
}
