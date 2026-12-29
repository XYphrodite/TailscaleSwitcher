using TailscaleSwitcher;
using TailscaleSwitcher.Routing;
using Xunit;

namespace TailscaleSwitcher.Tests;

public class RelayUiArgumentsTests
{
    [Fact]
    public void RelaySettingsFromUiParseAsSeparateOptions()
    {
        var args = MainWindow.BuildRelayInitArguments("1081", " club ", " 127.0.0.1:10809 ");
        var parsed = CliArgs.Parse(args.Skip(1));
        Assert.Null(parsed.Error);
        Assert.Equal("init", Assert.Single(parsed.Positional));
        Assert.Equal("1081", parsed.Get("--port"));
        Assert.Equal("club", parsed.Get("--user"));
        Assert.Equal("127.0.0.1:10809", parsed.Get("--upstream"));
    }
}
