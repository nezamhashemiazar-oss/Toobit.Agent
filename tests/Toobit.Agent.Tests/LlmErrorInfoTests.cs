using System.Net;
using Microsoft.SemanticKernel;
using Toobit.Agent.Brain;
using Xunit;

namespace Toobit.Agent.Tests;

public class LlmErrorInfoTests
{
    private static Exception Wrap(HttpStatusCode code, string body) =>
        new KernelException("outer", new HttpOperationException(code, body, "Service request failed.", null));

    [Fact]
    public void RateLimit_IsRetryable_WithProviderMessage()
    {
        var info = LlmErrorInfo.From(Wrap(HttpStatusCode.TooManyRequests, """{"error":{"message":"Rate limit reached for gpt-4o","code":"rate_limit_exceeded"}}"""));
        Assert.Equal(LlmErrorKind.RateLimit, info.Kind);
        Assert.Equal(429, info.StatusCode);
        Assert.True(info.IsRetryable);
        Assert.Contains("Rate limit reached", info.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, LlmErrorKind.Auth)]
    [InlineData(HttpStatusCode.Forbidden, LlmErrorKind.Auth)]
    [InlineData(HttpStatusCode.PaymentRequired, LlmErrorKind.Payment)]
    [InlineData(HttpStatusCode.NotFound, LlmErrorKind.NotFound)]
    public void FatalStatuses(HttpStatusCode code, LlmErrorKind kind)
    {
        var info = LlmErrorInfo.From(Wrap(code, """{"error":"nope"}"""));
        Assert.Equal(kind, info.Kind);
        Assert.True(info.IsFatal);
        Assert.Equal("nope", info.Message);
    }

    [Fact]
    public void ToolsRejected_IsDetected()
    {
        var info = LlmErrorInfo.From(Wrap(HttpStatusCode.BadRequest, """{"error":{"message":"This model does not support tools"}}"""));
        Assert.Equal(LlmErrorKind.BadRequest, info.Kind);
        Assert.True(info.LooksLikeToolsUnsupported);
    }

    [Fact]
    public void ServerError_AndHtmlBody_AreShort()
    {
        var info = LlmErrorInfo.From(Wrap(HttpStatusCode.BadGateway, "<html><body>bad gateway</body></html>"));
        Assert.Equal(LlmErrorKind.Transient, info.Kind);
        Assert.DoesNotContain("<html>", info.Message);
    }

    [Fact]
    public void NonHttpException_IsOther()
    {
        var info = LlmErrorInfo.From(new InvalidOperationException("boom"));
        Assert.Equal(LlmErrorKind.Other, info.Kind);
    }
}
