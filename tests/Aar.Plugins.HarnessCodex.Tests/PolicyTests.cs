using Aar.PluginSdk;
using Aar.Plugins.HarnessCodex;
using System.Diagnostics;
using System.Text.Json;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

public class PolicyTests
{
    [Theory]
    [InlineData(true, false, false, "windows", "codex.exe")]
    [InlineData(false, true, false, "wsl", "codex")]
    [InlineData(false, false, true, "linux_isolated", "codex")]
    [InlineData(true, false, true, "windows_isolated", "codex.exe")]
    [InlineData(false, true, true, "wsl_isolated", "codex")]
    public void LocalContext(bool windows, bool wsl, bool isolated, string context, string binary)
    {
        Assert.Equal(context, LocalCli.Context(windows, wsl, isolated));
        Assert.Equal(binary, LocalCli.Executable(windows));
    }

    [Theory]
    [InlineData(true, @"C:\bin", true)]
    [InlineData(true, @"C:bin", false)]
    [InlineData(true, @"\\server\bin", false)]
    [InlineData(true, "//server/bin", false)]
    [InlineData(false, "/usr/bin", true)]
    [InlineData(false, ".", false)]
    [InlineData(false, "relative", false)]
    public void OnlyAbsoluteLocalPaths(bool windows, string path, bool allowed) =>
        Assert.Equal(allowed, LocalCli.LocalDirectory(windows, path));

    [Fact]
    public async Task NoDirectRunOrScenarioBypass()
    {
        var handler = Assert.IsAssignableFrom<IPortRequestHandler>(new Plugin().Create("main"));
        foreach (var allowedTools in new[] { Array.Empty<string>(), new[] { "shell" } })
        {
            var payload = JsonSerializer.SerializeToElement(new { runId = "one", allowedTools,
                model = "demo", scenario = "normal", command = "PRIVATE", input = "PRIVATE" });
            var reply = await handler.HandleAsync(new("provider", "provider.run", payload, "test"), null, default);
            Assert.Equal("restricted", reply.Body.GetProperty("type").GetString());
            Assert.DoesNotContain("PRIVATE", reply.Body.ToString());
            var cancelled = await handler.HandleAsync(new("provider", "provider.cancel", payload, "test"), null, default);
            Assert.Equal("ok", cancelled.Body.GetProperty("status").GetString());
        }
    }
}
