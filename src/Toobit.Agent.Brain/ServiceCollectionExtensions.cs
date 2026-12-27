using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Toobit.Agent.Brain.Plugins;
using Toobit.Agent.Core.Configuration;
using Toobit.Agent.Core.Services;

namespace Toobit.Agent.Brain;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Well-known OpenAI-compatible base URLs used when LLM_PROVIDER names the
    /// service and LLM_ENDPOINT is left empty.
    /// </summary>
    private static readonly Dictionary<string, string> ProviderEndpoints = new(StringComparer.OrdinalIgnoreCase)
    {
        ["openrouter"] = "https://openrouter.ai/api/v1",
        ["groq"] = "https://api.groq.com/openai/v1",
        ["deepseek"] = "https://api.deepseek.com/v1",
        ["together"] = "https://api.together.xyz/v1",
        ["mistral"] = "https://api.mistral.ai/v1",
        ["xai"] = "https://api.x.ai/v1",
        ["gemini"] = "https://generativelanguage.googleapis.com/v1beta/openai/",
        ["google"] = "https://generativelanguage.googleapis.com/v1beta/openai/",
        ["anthropic"] = "https://api.anthropic.com/v1/",
    };

    /// <summary>
    /// Registers the autonomous agent + Kernel with TradingPlugin (real function-calling).
    /// A missing or invalid LLM configuration no longer crashes the host: it is
    /// logged once with a clear message, chat replies explain it, and the
    /// autonomous loop stays off, while the Mini App keeps working.
    /// </summary>
    public static IServiceCollection AddToobitBrain(this IServiceCollection services, bool registerBackgroundServices = true)
    {
        services.AddSingleton<MemoryStore>();
        services.AddSingleton<ChatHistoryStore>();
        services.AddSingleton<ChatService>();
        services.AddSingleton<TradeGuard>();
        services.AddSingleton<Kernel>(sp =>
        {
            var agentOptions = sp.GetRequiredService<IOptions<AgentOptions>>().Value;
            var logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Toobit.Agent.Llm") ?? NullLogger.Instance;
            var builder = Kernel.CreateBuilder();

            var problem = TryAddChatCompletion(builder, agentOptions.Llm, logger);
            var kernel = builder.Build();

            var chatWanted = agentOptions.Autonomous.Enabled ||
                             (agentOptions.Telegram.Enabled && !string.IsNullOrWhiteSpace(agentOptions.Telegram.BotToken));
            if (problem is not null && chatWanted && registerBackgroundServices)
                logger.LogError("LLM is not configured, chat and the autonomous loop are off: {Problem}", problem);

            // Order-safety guard + tool-round cap for every function the model invokes.
            var guard = sp.GetRequiredService<TradeGuard>();
            kernel.FunctionInvocationFilters.Add(guard);
            kernel.AutoFunctionInvocationFilters.Add(guard);

            var exchange = sp.GetService<IExchangeService>();
            if (exchange is not null && !kernel.Plugins.Contains(TradeGuard.TradingPluginName))
                kernel.Plugins.AddFromObject(new TradingPlugin(exchange, sp.GetRequiredService<MemoryStore>()), TradeGuard.TradingPluginName);

            var drawings = sp.GetService<IDrawingStore>();
            if (drawings is not null && !kernel.Plugins.Contains("Chart"))
                kernel.Plugins.AddFromObject(new ChartPlugin(drawings, agentOptions.Telegram), "Chart");

            return kernel;
        });

        if (registerBackgroundServices)
        {
            services.AddHostedService<AutonomousAgentService>();
            services.AddHostedService<TelegramBotService>();
        }
        return services;
    }

    /// <summary>True when the kernel has a chat completion service.</summary>
    public static bool HasChatCompletion(this Kernel kernel) =>
        kernel.Services.GetService(typeof(IChatCompletionService)) is not null;

    /// <summary>
    /// Registers the configured chat completion service. Returns a
    /// human-readable problem description when nothing could be registered.
    /// </summary>
    private static string? TryAddChatCompletion(IKernelBuilder builder, LlmOptions opts, ILogger logger)
    {
        var provider = (opts.Provider ?? "custom").Trim().ToLowerInvariant();
        if (provider.Length == 0)
            provider = "custom";
        var model = opts.Model?.Trim() ?? string.Empty;
        var apiKey = string.IsNullOrWhiteSpace(opts.ApiKey) ? null : opts.ApiKey.Trim();
        var endpointRaw = string.IsNullOrWhiteSpace(opts.Endpoint) ? null : opts.Endpoint.Trim();

        if (endpointRaw is null && ProviderEndpoints.TryGetValue(provider, out var preset))
            endpointRaw = preset;

        switch (provider)
        {
            case "azure":
            {
                if (model.Length == 0) return "LLM_MODEL (Azure deployment name) is empty.";
                if (endpointRaw is null) return "LLM_ENDPOINT (https://<resource>.openai.azure.com) is empty.";
                if (apiKey is null) return "LLM_API_KEY is empty.";
                if (!TryNormalizeEndpoint(endpointRaw, false, out var azureEndpoint, out var error)) return error;
                builder.AddAzureOpenAIChatCompletion(deploymentName: model, endpoint: azureEndpoint, apiKey: apiKey);
                Log(logger, "azure", model, azureEndpoint, apiKey);
                return null;
            }

            case "ollama":
            {
                if (model.Length == 0) return "LLM_MODEL is empty (e.g. llama3.1).";
                var baseUrl = endpointRaw ?? "http://localhost:11434";
                if (!TryNormalizeEndpoint(baseUrl, true, out var ollama, out var error)) return error;
                if (!ollama.TrimEnd('/').EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                    ollama = ollama.TrimEnd('/') + "/v1";
                AddOpenAICompatible(builder, model, ollama, apiKey ?? "ollama", null);
                Log(logger, "ollama", model, ollama, apiKey);
                return null;
            }

            case "openai" when endpointRaw is null:
            {
                if (apiKey is null) return "LLM_API_KEY is empty.";
                if (model.Length == 0)
                {
                    model = "gpt-4o-mini";
                    logger.LogWarning("LLM_MODEL is empty; using {Model} for the OpenAI API.", model);
                }
                builder.AddOpenAIChatCompletion(modelId: model, apiKey: apiKey, orgId: opts.Organization);
                Log(logger, "openai", model, "https://api.openai.com/v1", apiKey);
                return null;
            }

            default:
            {
                // Any OpenAI-compatible endpoint (OpenRouter, LM Studio, vLLM, DeepSeek, Groq, ...).
                if (endpointRaw is null)
                {
                    if (apiKey is null)
                        return $"LLM_PROVIDER '{opts.Provider}' needs LLM_ENDPOINT (OpenAI-compatible base URL) and LLM_API_KEY.";
                    // A bare key with no endpoint: assume the OpenAI API.
                    if (model.Length == 0) return "LLM_MODEL is empty.";
                    builder.AddOpenAIChatCompletion(modelId: model, apiKey: apiKey, orgId: opts.Organization);
                    Log(logger, provider, model, "https://api.openai.com/v1", apiKey);
                    return null;
                }

                // A wrong default model id against a third-party endpoint is the
                // classic 404/400 in production, so require it explicitly.
                if (model.Length == 0)
                    return $"LLM_MODEL is empty. Set the exact model id your endpoint expects (e.g. openai/gpt-4o-mini on OpenRouter).";
                if (!TryNormalizeEndpoint(endpointRaw, true, out var endpoint, out var error)) return error;
                if (apiKey is null)
                    logger.LogWarning("LLM_API_KEY is empty; requests to {Host} are sent without a key.", SafeHost(endpoint));
                AddOpenAICompatible(builder, model, endpoint, apiKey, opts.Organization);
                Log(logger, provider, model, endpoint, apiKey);
                return null;
            }
        }
    }

    /// <summary>
    /// Validates the URL and strips a trailing /chat/completions (the SDK
    /// appends it itself; leaving it in produces a 404).
    /// </summary>
    private static bool TryNormalizeEndpoint(string raw, bool stripChatPath, out string endpoint, out string? error)
    {
        endpoint = raw.Trim();
        error = null;
        if (stripChatPath)
        {
            foreach (var suffix in new[] { "/chat/completions", "/chat/completions/", "/completions" })
            {
                if (endpoint.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    endpoint = endpoint[..^suffix.Length];
                    break;
                }
            }
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            error = $"LLM_ENDPOINT '{raw}' is not a valid http(s) URL (example: https://openrouter.ai/api/v1).";
            return false;
        }
        return true;
    }

    private static void Log(ILogger logger, string provider, string model, string endpoint, string? apiKey) =>
        logger.LogInformation(
            "LLM configured: provider={Provider} model={Model} endpoint={Host} apiKey={KeyState}",
            provider, model, SafeHost(endpoint), string.IsNullOrEmpty(apiKey) ? "missing" : "set");

    private static string SafeHost(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ? $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}" : "(invalid)";

#pragma warning disable SKEXP0010 // custom OpenAI endpoint overload is marked experimental
    private static void AddOpenAICompatible(IKernelBuilder builder, string model, string endpoint, string? apiKey, string? organization)
        => builder.AddOpenAIChatCompletion(
            modelId: model,
            endpoint: new Uri(endpoint),
            apiKey: string.IsNullOrWhiteSpace(apiKey) ? "none" : apiKey,
            orgId: organization);
#pragma warning restore SKEXP0010
}
