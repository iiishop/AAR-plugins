using Aar.PluginSdk;
using Aar.Plugins.HarnessCodex;
using System.Diagnostics;
using System.Text.Json;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

public class PolicyTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyPrivateDirectoriesReachTheChild(bool windows)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var env = new Dictionary<string, string?>();
            foreach (var key in new[] { "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "XDG_CONFIG_HOME",
                         "AAR_ADMIN_TOKEN", "OPENAI_API_KEY", "CODEX_HOME", "SOME_SECRET" })
                env[key] = "PRIVATE";
            LocalCli.ConfigureEnvironment(env, windows, ["bin"], root,
                Path.Combine(root.FullName, "home"), Path.Combine(root.FullName, "codex"), Path.Combine(root.FullName, "tmp"));
            Assert.DoesNotContain("PRIVATE", env.Values);
            Assert.NotEqual(env["HOME"], env["CODEX_HOME"]);
            Assert.Equal(windows, env.ContainsKey("USERPROFILE"));
            foreach (var pair in env.Where(p => p.Key is not ("PATH" or "SystemRoot")))
                Assert.StartsWith(root.FullName + Path.DirectorySeparatorChar, pair.Value);
        }
        finally { root.Delete(true); }
    }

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
    public void AuthLinkTracksOnlyTheSyntheticFile()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var source = Path.Combine(root.FullName, "fixture");
            var link = Path.Combine(root.CreateSubdirectory("isolated").FullName, "auth.json");
            File.WriteAllText(source, "first");
            LocalCli.LinkAuth(source, link);
            File.WriteAllText(source, "updated");
            Assert.Equal("updated", File.ReadAllText(link));
            File.Delete(link);
            Assert.Equal("updated", File.ReadAllText(source));
        }
        finally { root.Delete(true); }
    }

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
