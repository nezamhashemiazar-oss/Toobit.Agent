using System.ClientModel;
using System.Net;
using System.Text.Json;
using Microsoft.SemanticKernel;

namespace Toobit.Agent.Brain;

/// <summary>What kind of failure an LLM provider call ended with.</summary>
public enum LlmErrorKind
{
    /// <summary>401 / 403: bad or missing API key, or no access to the model.</summary>
    Auth,
    /// <summary>402: out of credit / quota.</summary>
    Payment,
    /// <summary>404: unknown model or wrong endpoint path.</summary>
    NotFound,
    /// <summary>429: rate limited.</summary>
    RateLimit,
    /// <summary>5xx, 408, timeouts and network errors: worth retrying later.</summary>
    Transient,
    /// <summary>400 / 413 / 422: the request itself was rejected.</summary>
    BadRequest,
    /// <summary>Anything else (not an HTTP failure from the provider).</summary>
    Other
}

/// <summary>
/// Turns the deep Semantic Kernel / OpenAI SDK exception chain into one short,
/// loggable line: HTTP status + the provider's own error message. Never
/// includes request headers, so API keys cannot leak into logs.
/// </summary>
public sealed record LlmErrorInfo(LlmErrorKind Kind, int? StatusCode, string Message, TimeSpan? RetryAfter)
{
    public bool IsFatal => Kind is LlmErrorKind.Auth or LlmErrorKind.Payment or LlmErrorKind.NotFound;

    public bool IsRetryable => Kind is LlmErrorKind.RateLimit or LlmErrorKind.Transient;

    /// <summary>True when a 400 looks like the provider/model does not accept tool definitions.</summary>
    public bool LooksLikeToolsUnsupported =>
        Kind == LlmErrorKind.BadRequest &&
        (Message.Contains("tool", StringComparison.OrdinalIgnoreCase) ||
         Message.Contains("function", StringComparison.OrdinalIgnoreCase));

    /// <summary>True when a 400/413 says the prompt is too long for the model.</summary>
    public bool LooksLikeContextTooLong =>
        StatusCode == 413 ||
        Message.Contains("context length", StringComparison.OrdinalIgnoreCase) ||
        Message.Contains("context_length", StringComparison.OrdinalIgnoreCase) ||
        Message.Contains("maximum context", StringComparison.OrdinalIgnoreCase) ||
        Message.Contains("too many tokens", StringComparison.OrdinalIgnoreCase) ||
        Message.Contains("too long", StringComparison.OrdinalIgnoreCase);

    public string Describe() =>
        StatusCode is { } code ? $"HTTP {code}: {Message}" : Message;

    /// <summary>A short hint for the owner on how to fix this failure.</summary>
    public string Hint() => Kind switch
    {
        LlmErrorKind.Auth => "check LLM_API_KEY (and that the key may use this model).",
        LlmErrorKind.Payment => "the provider account has no credit/quota left; top up or switch LLM_MODEL/LLM_ENDPOINT.",
        LlmErrorKind.NotFound => "check LLM_MODEL (exact model id for this provider) and LLM_ENDPOINT (base URL ending in /v1, without /chat/completions).",
        LlmErrorKind.RateLimit => "rate limited; backing off. Raise AUTONOMOUS_INTERVAL_SECONDS or use a higher-tier key.",
        LlmErrorKind.Transient => "provider/network problem; will retry.",
        LlmErrorKind.BadRequest when LooksLikeToolsUnsupported => "this model/provider seems to reject tool calls; set LLM_ENABLE_TOOL_CALLS=false or pick a model with function calling.",
        LlmErrorKind.BadRequest when LooksLikeContextTooLong => "prompt too long for the model; reduce AUTONOMOUS_WATCH_SYMBOLS / CHAT_MAX_HISTORY_MESSAGES or use a larger-context model.",
        LlmErrorKind.BadRequest => "the provider rejected the request; check LLM_MODEL and LLM_MAX_TOKENS.",
        _ => "see the debug log for details."
    };

    public static LlmErrorInfo From(Exception exception)
    {
        int? status = null;
        string? body = null;
        TimeSpan? retryAfter = null;
        string? fallbackMessage = null;

        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            switch (ex)
            {
                case HttpOperationException http:
                    status ??= http.StatusCode is { } sc ? (int)sc : null;
                    body ??= http.ResponseContent;
                    fallbackMessage ??= http.Message;
                    break;
                case ClientResultException client:
                    if (client.Status > 0)
                        status ??= client.Status;
                    try
                    {
                        var raw = client.GetRawResponse();
                        if (raw is not null)
                        {
                            body ??= raw.Content?.ToString();
                            if (raw.Headers.TryGetValue("retry-after", out var ra) && ra is not null && TryParseRetryAfter(ra, out var parsed))
                                retryAfter ??= parsed;
                        }
                    }
                    catch
                    {
                        // Raw response is best effort only.
                    }
                    fallbackMessage ??= client.Message;
                    break;
                case HttpRequestException hre:
                    status ??= hre.StatusCode is { } hsc ? (int)hsc : null;
                    fallbackMessage ??= hre.Message;
                    break;
                case TimeoutException or TaskCanceledException:
                    fallbackMessage ??= "request timed out";
                    break;
            }
        }

        var message = ExtractProviderMessage(body) ?? FirstLine(fallbackMessage ?? exception.Message);
        message = Truncate(message, 300);

        var kind = status switch
        {
            401 or 403 => LlmErrorKind.Auth,
            402 => LlmErrorKind.Payment,
            404 => LlmErrorKind.NotFound,
            429 => LlmErrorKind.RateLimit,
            408 or >= 500 => LlmErrorKind.Transient,
            400 or 413 or 422 => LlmErrorKind.BadRequest,
            null when IsNetworkOrTimeout(exception) => LlmErrorKind.Transient,
            _ => LlmErrorKind.Other
        };

        // Some gateways answer 400 for exhausted quota / rate limits.
        if (kind == LlmErrorKind.BadRequest &&
            (message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("quota", StringComparison.OrdinalIgnoreCase)))
            kind = LlmErrorKind.RateLimit;

        return new LlmErrorInfo(kind, status, message, retryAfter);
    }

    private static bool IsNetworkOrTimeout(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is HttpRequestException or TimeoutException or TaskCanceledException or System.Net.Sockets.SocketException or IOException)
                return true;
            if (ex is HttpOperationException { StatusCode: null } && ex.InnerException is null)
                return true;
        }
        return false;
    }

    private static bool TryParseRetryAfter(string value, out TimeSpan retryAfter)
    {
        retryAfter = default;
        if (double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
        {
            retryAfter = TimeSpan.FromSeconds(Math.Min(seconds, 3600));
            return true;
        }
        if (DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var when))
        {
            var delta = when - DateTimeOffset.UtcNow;
            if (delta > TimeSpan.Zero)
            {
                retryAfter = delta > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : delta;
                return true;
            }
        }
        return false;
    }

    /// <summary>Reads {"error":{"message":..}}, {"error":".."}, {"message":..} or {"detail":..}.</summary>
    private static string? ExtractProviderMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
                root = root[0];
            if (root.ValueKind != JsonValueKind.Object)
                return FirstLine(body);

            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String)
                    return error.GetString();
                if (error.ValueKind == JsonValueKind.Object)
                {
                    var msg = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                    var code = error.TryGetProperty("code", out var c) && c.ValueKind is JsonValueKind.String or JsonValueKind.Number ? c.ToString() : null;
                    if (msg is not null)
                        return code is null ? msg : $"{msg} (code {code})";
                }
            }

            foreach (var name in new[] { "message", "detail", "error_description" })
            {
                if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                    return value.GetString();
            }
        }
        catch (JsonException)
        {
            // Not JSON (e.g. an HTML error page from a proxy).
        }

        return FirstLine(body);
    }

    private static string FirstLine(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith('<'))
            return "non-JSON error page from the endpoint (wrong LLM_ENDPOINT?)";
        var newline = trimmed.IndexOfAny(['\r', '\n']);
        return newline > 0 ? trimmed[..newline] : trimmed;
    }

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text[..max] + "…";
}
