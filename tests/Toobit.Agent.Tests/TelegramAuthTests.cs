using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Toobit.Agent.Core.Configuration;
using Toobit.Agent.Web;
using Xunit;

namespace Toobit.Agent.Tests;

public class TelegramAuthTests
{
    private const string BotToken = "123456:TEST-token";

    private static string InitData(long userId, long authDate, string token = BotToken)
    {
        var user = $"{{\"id\":{userId},\"first_name\":\"Ali\"}}";
        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_date"] = authDate.ToString(),
            ["query_id"] = "AAE",
            ["user"] = user
        };
        var check = string.Join("\n", fields.Select(kv => $"{kv.Key}={kv.Value}"));
        var secret = HMACSHA256.HashData(Encoding.UTF8.GetBytes("WebAppData"), Encoding.UTF8.GetBytes(token));
        var hash = Convert.ToHexString(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(check))).ToLowerInvariant();
        return string.Join("&", fields.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}")) + "&hash=" + hash;
    }

    private static TelegramAuthService Service(string allowed)
    {
        var o = new AgentOptions();
        o.Telegram.BotToken = BotToken;
        o.Telegram.AllowedUserIds = allowed;
        return new TelegramAuthService(Options.Create(o));
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    [Fact]
    public void AuthRequired_WheneverBotTokenSet()
    {
        Assert.True(Service("").RequireAuth);
        Assert.False(new TelegramAuthService(Options.Create(new AgentOptions())).RequireAuth);
    }

    [Fact]
    public void AllowListedUser_Passes()
    {
        Assert.True(Service("42").TryValidateInitData(InitData(42, Now), out var id, out var name, out var error), error);
        Assert.Equal(42, id);
        Assert.Equal("Ali", name);
    }

    [Fact]
    public void OtherUser_Rejected()
    {
        Assert.False(Service("42").TryValidateInitData(InitData(7, Now), out _, out _, out _));
    }

    [Fact]
    public void EmptyAllowList_Rejected()
    {
        Assert.False(Service("").TryValidateInitData(InitData(42, Now), out _, out _, out var error));
        Assert.Contains("TELEGRAM_ALLOWED_USER_IDS=42", error);
    }

    [Fact]
    public void WrongSignature_And_BadHash_Rejected()
    {
        var svc = Service("42");
        Assert.False(svc.TryValidateInitData(InitData(42, Now, "999:other"), out _, out _, out _));
        Assert.False(svc.TryValidateInitData("auth_date=1&user=%7B%7D&hash=zz", out _, out _, out _));
    }

    [Fact]
    public void StaleInitData_Rejected()
    {
        Assert.False(Service("42").TryValidateInitData(InitData(42, Now - 7200), out _, out _, out _));
    }
}
