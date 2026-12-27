using System.ComponentModel;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.SemanticKernel;
using Toobit.Agent.Brain;
using Toobit.Agent.Core.Configuration;
using Xunit;

namespace Toobit.Agent.Tests;

public class TradeGuardTests
{
    public sealed class FakeTrading
    {
        public int Orders;

        [KernelFunction, Description("place")]
        public string PlaceFuturesOrder(string symbol, decimal quantity)
        {
            Orders++;
            return $"order-accepted {symbol} {quantity}";
        }

        [KernelFunction, Description("ticker")]
        public string GetTicker(string symbol) => $"ticker {symbol}";
    }

    private static (Kernel Kernel, TradeGuard Guard, FakeTrading Fake) Build(Action<AgentOptions> configure)
    {
        var options = new AgentOptions();
        configure(options);
        var guard = new TradeGuard(Options.Create(options), NullLogger<TradeGuard>.Instance);
        var kernel = Kernel.CreateBuilder().Build();
        kernel.FunctionInvocationFilters.Add(guard);
        var fake = new FakeTrading();
        kernel.Plugins.AddFromObject(fake, TradeGuard.TradingPluginName);
        return (kernel, guard, fake);
    }

    private static Task<FunctionResult> Place(Kernel kernel) =>
        kernel.InvokeAsync(TradeGuard.TradingPluginName, "PlaceFuturesOrder",
            new KernelArguments { ["symbol"] = "BTC-SWAP-USDT", ["quantity"] = 0.01m });

    [Fact]
    public async Task DryRun_IsDefault_AndSimulates()
    {
        var (kernel, _, fake) = Build(_ => { });
        using (TradeGuard.BeginScope(TradeSource.Chat, "s1"))
        {
            var result = await Place(kernel);
            Assert.StartsWith("DRY_RUN", result.ToString());
        }
        Assert.Equal(0, fake.Orders);
    }

    [Fact]
    public async Task ReadFunctions_PassThrough()
    {
        var (kernel, _, _) = Build(_ => { });
        var result = await kernel.InvokeAsync(TradeGuard.TradingPluginName, "GetTicker", new KernelArguments { ["symbol"] = "BTCUSDT" });
        Assert.Equal("ticker BTCUSDT", result.ToString());
    }

    [Fact]
    public async Task Live_Chat_NeedsConfirm_ThenSends()
    {
        var (kernel, guard, fake) = Build(o => { o.Trading.DryRun = false; o.Trading.RequireConfirmation = true; });
        string text;
        using (TradeGuard.BeginScope(TradeSource.Chat, "tg:1"))
            text = (await Place(kernel)).ToString();

        Assert.StartsWith("PENDING_CONFIRMATION", text);
        Assert.Equal(0, fake.Orders);

        var pending = guard.ListPending("tg:1");
        Assert.Single(pending);
        Assert.Empty(guard.ListPending("tg:2"));

        // Another session cannot confirm it.
        var other = await guard.ConfirmAsync(kernel, "tg:2", pending[0].Id, CancellationToken.None);
        Assert.Equal(0, fake.Orders);
        Assert.Contains("No pending order", other);

        var sent = await guard.ConfirmAsync(kernel, "tg:1", pending[0].Id, CancellationToken.None);
        Assert.Equal(1, fake.Orders);
        Assert.Contains("order-accepted", sent);
        Assert.Empty(guard.ListPending("tg:1"));
    }

    [Fact]
    public async Task Live_Chat_Cancel_DropsOrder()
    {
        var (kernel, guard, fake) = Build(o => { o.Trading.DryRun = false; o.Trading.RequireConfirmation = true; });
        using (TradeGuard.BeginScope(TradeSource.Chat, "tg:1"))
            await Place(kernel);
        Assert.Equal(1, guard.Cancel("tg:1", null));
        var reply = await guard.ConfirmAsync(kernel, "tg:1", null, CancellationToken.None);
        Assert.Contains("Nothing is waiting", reply);
        Assert.Equal(0, fake.Orders);
    }

    [Fact]
    public async Task Autonomous_Blocked_UnlessAllowed()
    {
        var (kernel, _, fake) = Build(o => o.Trading.DryRun = false);
        using (TradeGuard.BeginScope(TradeSource.Autonomous, "autonomous"))
        {
            var text = (await Place(kernel)).ToString();
            Assert.StartsWith("BLOCKED", text);
        }
        Assert.Equal(0, fake.Orders);
    }

    [Fact]
    public async Task Autonomous_Live_WhenAllowed()
    {
        var (kernel, _, fake) = Build(o => { o.Trading.DryRun = false; o.Autonomous.AllowTrading = true; });
        using (TradeGuard.BeginScope(TradeSource.Autonomous, "autonomous"))
            await Place(kernel);
        Assert.Equal(1, fake.Orders);
    }

    [Fact]
    public async Task ReadOnly_BlocksEverything()
    {
        var (kernel, _, fake) = Build(o => { o.Trading.DryRun = false; o.Trading.RequireConfirmation = false; o.Mcp.ReadOnly = true; });
        using (TradeGuard.BeginScope(TradeSource.Chat, "x"))
        {
            var text = (await Place(kernel)).ToString();
            Assert.StartsWith("BLOCKED", text);
        }
        Assert.Equal(0, fake.Orders);
    }

    [Fact]
    public async Task Live_Chat_DefaultNoConfirm_SendsDirectly()
    {
        var (kernel, _, fake) = Build(o => o.Trading.DryRun = false);
        string text;
        using (TradeGuard.BeginScope(TradeSource.Chat, "tg:1"))
            text = (await Place(kernel)).ToString();
        Assert.Contains("order-accepted", text);
        Assert.Equal(1, fake.Orders);
    }
}
