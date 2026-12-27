using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using ModelContextProtocol.Server;
using Toobit.Agent.Brain;
using Toobit.Agent.Core.Configuration;
using Toobit.Agent.Core.Services;
using Toobit.Agent.Exchange;
using Toobit.Agent.Mcp;
using Toobit.Agent.Web;

// ─────────────────────────────────────────────────────────────
// Toobit.Agent Host
// Hybrid: MCP Server + Autonomous Background Agent + Telegram/CLI chat
// Built on Toobit.Net (full REST + WebSocket)
// ─────────────────────────────────────────────────────────────

var cliMode = args.Any(a => a is "--cli" or "--chat" or "-i");
var hostArgs = args.Where(a => a is not ("--cli" or "--chat" or "-i")).ToArray();

var builder = Host.CreateApplicationBuilder(hostArgs);

// Configuration
builder.Configuration
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
    .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true)
    .AddEnvironmentVariables();

// Accept the classic LLM_/TELEGRAM_/AUTONOMOUS_/TOOBIT_/MCP_/CHAT_ environment
// names as fallbacks so existing container panels (Railway, Enzonic, …) work
// without renaming variables. Explicit Agent__* environment variables always
// take precedence over these aliases.
var legacyOverrides = new Dictionary<string, string?>();
string ToEnvName(string configKey) => configKey.Replace(":", "__");
bool HasExplicitAgentEnv(string configKey) =>
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ToEnvName(configKey))) ||
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ToEnvName(configKey) + "__0"));
void MapLegacy(string envName, string configKey)
{
    if (HasExplicitAgentEnv(configKey))
        return;
    var value = Environment.GetEnvironmentVariable(envName);
    if (!string.IsNullOrWhiteSpace(value))
        legacyOverrides[configKey] = value;
}
// True when running inside a container (Docker/Podman/Railway/Altare).
// Used to keep the MCP stdio transport off in containers: with no MCP
// client attached, stdin is at EOF and the transport's completion shuts
// the whole host down seconds after startup (observed on Railway).
bool IsRunningInContainer()
{
    if (string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase))
        return true;
    if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RAILWAY_ENVIRONMENT")) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RAILWAY_PROJECT_ID")))
        return true;
    if (File.Exists("/.dockerenv") || File.Exists("/run/.containerenv"))
        return true;
    try
    {
        var cgroup = File.ReadAllText("/proc/1/cgroup");
        return cgroup.Contains("docker") || cgroup.Contains("kubepods") ||
               cgroup.Contains("containerd") || cgroup.Contains("libpod");
    }
    catch
    {
        return false;
    }
}
MapLegacy("TOOBIT_API_KEY", "Agent:Toobit:ApiKey");
MapLegacy("TOOBIT_API_SECRET", "Agent:Toobit:ApiSecret");
MapLegacy("TOOBIT_BASE_URL", "Agent:Toobit:BaseUrl");
MapLegacy("TOOBIT_SOCKET_URL", "Agent:Toobit:SocketUrl");
MapLegacy("LLM_PROVIDER", "Agent:Llm:Provider");
MapLegacy("LLM_MODEL", "Agent:Llm:Model");
MapLegacy("LLM_API_KEY", "Agent:Llm:ApiKey");
MapLegacy("LLM_ENDPOINT", "Agent:Llm:Endpoint");
MapLegacy("LLM_ORGANIZATION", "Agent:Llm:Organization");
MapLegacy("LLM_TEMPERATURE", "Agent:Llm:Temperature");
MapLegacy("LLM_MAX_TOKENS", "Agent:Llm:MaxTokens");
MapLegacy("LLM_ENABLE_TOOL_CALLS", "Agent:Llm:EnableToolCalls");
MapLegacy("LLM_MAX_TOOL_ROUNDS", "Agent:Llm:MaxToolRounds");
MapLegacy("AUTONOMOUS_ENABLED", "Agent:Autonomous:Enabled");
MapLegacy("AUTONOMOUS_INTERVAL_SECONDS", "Agent:Autonomous:IntervalSeconds");
MapLegacy("AUTONOMOUS_WATCH_SYMBOLS", "Agent:Autonomous:WatchSymbols");
MapLegacy("AUTONOMOUS_SYSTEM_PROMPT", "Agent:Autonomous:SystemPrompt");
MapLegacy("AUTONOMOUS_MIN_INTERVAL_SECONDS", "Agent:Autonomous:MinIntervalSeconds");
MapLegacy("AUTONOMOUS_ALLOW_TRADING", "Agent:Autonomous:AllowTrading");
MapLegacy("AUTONOMOUS_MAX_SNAPSHOT_CHARS", "Agent:Autonomous:MaxSnapshotChars");
MapLegacy("DRY_RUN", "Agent:Trading:DryRun");
MapLegacy("TRADING_DRY_RUN", "Agent:Trading:DryRun");
MapLegacy("TRADING_REQUIRE_CONFIRMATION", "Agent:Trading:RequireConfirmation");
MapLegacy("TRADING_CONFIRMATION_TTL_SECONDS", "Agent:Trading:ConfirmationTtlSeconds");
MapLegacy("MCP_ENABLED", "Agent:Mcp:Enabled");
MapLegacy("MCP_READ_ONLY", "Agent:Mcp:ReadOnly");
MapLegacy("CHAT_MAX_HISTORY_MESSAGES", "Agent:Chat:MaxHistoryMessages");
MapLegacy("CHAT_TIMEOUT_SECONDS", "Agent:Chat:TimeoutSeconds");
MapLegacy("TELEGRAM_ENABLED", "Agent:Telegram:Enabled");
MapLegacy("TELEGRAM_BOT_TOKEN", "Agent:Telegram:BotToken");
MapLegacy("TELEGRAM_ALLOWED_USER_IDS", "Agent:Telegram:AllowedUserIds");
MapLegacy("TELEGRAM_API_URL", "Agent:Telegram:ApiUrl");
MapLegacy("TELEGRAM_PROXY", "Agent:Telegram:Proxy");
MapLegacy("TELEGRAM_POLL_TIMEOUT_SECONDS", "Agent:Telegram:PollTimeoutSeconds");
MapLegacy("TELEGRAM_ALLOW_FIRST_USER_OWNER", "Agent:Telegram:AllowFirstUserAsOwner");
MapLegacy("WEB_ENABLED", "Agent:Web:Enabled");
MapLegacy("WEB_PORT", "Agent:Web:Port");
MapLegacy("WEB_PUBLIC_URL", "Agent:Web:PublicUrl");
MapLegacy("WEB_TRADING_ENABLED", "Agent:Web:TradingEnabled");
MapLegacy("WEB_REQUIRE_TELEGRAM_AUTH", "Agent:Web:RequireTelegramAuth");
MapLegacy("WEB_DATA_DIR", "Agent:Web:DataDir");
MapLegacy("WEB_MAX_AUTH_AGE_SECONDS", "Agent:Web:MaxAuthAgeSeconds");
if (legacyOverrides.Count > 0)
    builder.Configuration.AddInMemoryCollection(legacyOverrides);

builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection(AgentOptions.SectionName));

// A comma/semicolon-separated WatchSymbols value (e.g. the classic
// AUTONOMOUS_WATCH_SYMBOLS env var) does not bind to List<string> directly.
var watchSymbolsRaw = builder.Configuration["Agent:Autonomous:WatchSymbols"];
if (!string.IsNullOrWhiteSpace(watchSymbolsRaw))
{
    var parsedWatchSymbols = watchSymbolsRaw
        .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToList();
    if (parsedWatchSymbols.Count > 0)
        builder.Services.PostConfigure<AgentOptions>(options => options.Autonomous.WatchSymbols = parsedWatchSymbols);
}

// Logging. With MCP stdio, stdout belongs to the MCP protocol, so logs go to
// stderr. In a container (Railway) stdio MCP is off; there, only warnings and
// errors go to stderr so the log viewer stops painting every info line red.
var stdioMcpPossible = !IsRunningInContainer() || IsTruthy(Environment.GetEnvironmentVariable("MCP_STDIO"));
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold =
    stdioMcpPossible ? LogLevel.Trace : LogLevel.Warning);
builder.Logging.SetMinimumLevel(LogLevel.Information);

// Core services
builder.Services.AddToobitExchange();
builder.Services.AddToobitBrain(registerBackgroundServices: !cliMode);

// MCP Server (stdio)
var agentOptions = builder.Configuration.GetSection(AgentOptions.SectionName).Get<AgentOptions>() ?? new();

// Telegram Mini App web host (chart + live trading UI). The drawing store is
// registered regardless so the agent/MCP chart tools work in every mode.
builder.Services.AddToobitWeb(registerHostedService: !cliMode && agentOptions.Web.Enabled);

// In a container there is no MCP client on stdin: the stdio transport sees
// EOF and its completion stops the host right after startup. Skip it there
// unless MCP was explicitly enabled through the environment.
// MCP_ENABLED alone is NOT enough in a container any more: a leftover
// MCP_ENABLED=true on Railway kept the stdio transport on, stdin hit EOF and
// the host shut down ("Server (stream) shutting down" -> "Stopping VM").
// Only MCP_STDIO=true forces it inside a container.
var runMcpStdio = !cliMode && agentOptions.Mcp.Enabled && stdioMcpPossible;
if (runMcpStdio)
{
    builder.Services.AddToobitMcpTools();
    builder.Services
        .AddMcpServer()
        .WithStdioServerTransport()
        .WithToolsFromAssembly(typeof(Toobit.Agent.Mcp.Tools.MarketTools).Assembly);
}

var host = builder.Build();

if (cliMode)
{
    await RunCliAsync(host.Services);
    return;
}

var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Toobit.Agent");
logger.LogInformation("Toobit.Agent starting...");
if (agentOptions.Mcp.Enabled && !runMcpStdio)
{
    logger.LogWarning(
        "MCP stdio transport disabled because this process is running in a container " +
        "(stdin EOF would shut the host down right after startup). " +
        "Set MCP_STDIO=true to force it.");
}
logger.LogInformation("MCP Server: {McpEnabled}", runMcpStdio);
logger.LogInformation("Autonomous Agent: {AutoEnabled}", agentOptions.Autonomous.Enabled);
logger.LogInformation(
    "Agent order safety: {Mode}; autonomous trading {AutoTrading}",
    agentOptions.Mcp.ReadOnly ? "READ-ONLY" :
    agentOptions.Trading.DryRun ? "DRY-RUN (set TRADING_DRY_RUN=false for live orders)" :
    agentOptions.Trading.RequireConfirmation ? "LIVE, chat orders need /confirm" : "LIVE, no confirmation",
    agentOptions.Autonomous.AllowTrading ? "allowed" : "off");
logger.LogInformation(
    "Telegram Bot: {TelegramEnabled}",
    agentOptions.Telegram.Enabled && !string.IsNullOrWhiteSpace(agentOptions.Telegram.BotToken));
logger.LogInformation(
    "Mini App Web: {WebEnabled} (port {Port}, public URL: {PublicUrl})",
    agentOptions.Web.Enabled && !cliMode,
    int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var envPort) && envPort > 0 ? envPort : agentOptions.Web.Port,
    string.IsNullOrWhiteSpace(agentOptions.Web.PublicUrl) ? "(not set)" : agentOptions.Web.PublicUrl);

await host.RunAsync();

static async Task RunCliAsync(IServiceProvider services)
{
    var kernel = services.GetRequiredService<Kernel>();
    if (kernel.Services.GetService(typeof(IChatCompletionService)) is null)
    {
        Console.Error.WriteLine(
            "No chat completion service is configured. Set Agent:Llm (Provider/Model/Endpoint/ApiKey) " +
            "or the matching Agent__Llm__* environment variables, then run again.");
        Environment.ExitCode = 1;
        return;
    }

    var chat = services.GetRequiredService<ChatService>();
    Console.WriteLine("Toobit Agent interactive chat. Type /help, /reset or /exit.");
    Console.WriteLine();

    while (true)
    {
        Console.Write("You> ");
        var line = await Console.In.ReadLineAsync();
        if (line is null)
            break;

        line = line.Trim();
        if (line.Length == 0)
            continue;

        if (line is "/exit" or "/quit")
            break;

        if (line == "/help")
        {
            Console.WriteLine("Talk in plain language, e.g. \"analyze BTC-SWAP-USDT on 4h\" or \"show my balances and positions\".");
            Console.WriteLine("Commands: /reset (clear conversation), /pending, /confirm <id>, /cancel [id], /exit (quit).");
            Console.WriteLine();
            continue;
        }

        if (line.StartsWith("/confirm", StringComparison.OrdinalIgnoreCase))
        {
            var id = line.Length > 8 ? line[8..].Trim() : null;
            Console.WriteLine(await chat.ConfirmAsync("cli", id));
            Console.WriteLine();
            continue;
        }

        if (line.StartsWith("/cancel", StringComparison.OrdinalIgnoreCase))
        {
            var id = line.Length > 7 ? line[7..].Trim() : null;
            Console.WriteLine(chat.CancelPending("cli", id));
            Console.WriteLine();
            continue;
        }

        if (line is "/pending" or "/mode")
        {
            Console.WriteLine(chat.DescribePending("cli"));
            Console.WriteLine();
            continue;
        }

        if (line == "/reset")
        {
            chat.Reset("cli");
            Console.WriteLine("Conversation reset.");
            Console.WriteLine();
            continue;
        }

        try
        {
            var reply = await chat.SendAsync("cli", line);
            Console.WriteLine();
            Console.WriteLine($"Agent> {reply}");
            Console.WriteLine();
        }
        catch (Exception ex)
        {
            var info = LlmErrorInfo.From(ex);
            Console.Error.WriteLine(info.Kind == LlmErrorKind.Other
                ? $"Error: {ex.Message}"
                : $"LLM error ({info.Describe()}) - {info.Hint()}");
        }
    }
}


static bool IsTruthy(string? v) =>
    v is not null && (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1" || v.Equals("yes", StringComparison.OrdinalIgnoreCase));
