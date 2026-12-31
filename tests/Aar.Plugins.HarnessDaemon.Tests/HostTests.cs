using Aar.PluginSdk;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aar.Contracts;
using Aar.Daemon;

public class HostTests : IAsyncLifetime
{
    const string Main = "aar.harness.daemon/main/";
    const string Alpha = "sample.harness.alpha/main/provider";
    const string Beta = "sample.harness.beta/main/provider";
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    PluginHost host = null!;
    HostPaths Paths => new(root, Path.Combine(root, "plugins"));
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync()
    {
        if (host != null) await host.StopAsync();
        Directory.Delete(root, true);
    }

    void Boot()
    {
        var store = new HostStore(Paths);
        store.Start();
        host = new(Paths, store);
        host.Start();
    }

    void Edit(params PluginAction[] actions)
    {
        var g = JsonSerializer.SerializeToElement(host.Graph(), JsonSerializerOptions.Web);
        host.Edit(new(g.GetProperty("subjectId").GetGuid(), g.GetProperty("revision").GetInt64(),
            Guid.NewGuid(), actions), false);
    }

    async Task Install(params string[] engines)
    {
        foreach (var dir in engines.Select(x => "synthetic-harness-" + x).Prepend("harness-daemon"))
        {
            string source = Path.Combine(AppContext.BaseDirectory, "packages", dir);
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(Paths.Plugins, dir, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
        }
        Boot();
        var packages = Packages.Scan(Paths.Plugins);
        Assert.Empty(packages.Errors);
        Edit(packages.Found.Select(p => new PluginAction("activate", p.Id, p.Digest, p.Manifest.Permissions)).ToArray());
        await host.StopAsync();
        Boot();
    }

    async Task<JsonNode> Call(string op, object? payload = null, int status = 200)
    {
        var write = op is "runs.start" or "runs.cancel" or "providers.probe";
        var response = await host.DispatchAsync(write ? "Host.Management.Command" : "Host.Management.Query",
            new(Main + (write ? "write" : "read"), op, JsonSerializer.SerializeToElement(payload ?? new { })), default);
        Assert.Equal(status, response.Status);
        return JsonSerializer.SerializeToNode(response.Body)!;
    }

    Task<JsonNode> Start(string providerKey = Alpha, string scenario = "normal", string requestId = "one",
        string sessionId = "session", int timeoutMs = 10000) =>
        Call("runs.start", new { providerKey, scenario, requestId, sessionId, timeoutMs, input = sessionId });

    async Task<JsonNode> Wait(JsonNode run, bool started = false)
    {
        var runId = run["runId"]!.ToString();
        var seq = 0;
        for (int i = 0; i < 16; i++)
        {
            var page = await Call("runs.poll", new { runId, afterSeq = seq, waitMs = 500 });
            foreach (var frame in page["frames"]!.AsArray())
            {
                Assert.Equal(++seq, (int)frame!["seq"]!);
                if (started && frame["type"]!.ToString() == "started") return frame;
            }
            if ((bool)page["terminal"]!) return await Call("runs.get", new { runId });
        }
        throw new TimeoutException();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Discovery(int count)
    {
        await Install(new[] { "alpha", "beta" }.Take(count).ToArray());
        Assert.Equal("ok", (await Call("daemon.status"))["status"]!.ToString());
        Assert.Equal(count, (await Call("providers.list"))["providers"]!.AsArray().Count);
        Assert.Equal("provider_unavailable", (await Start("absent"))["errorCode"]!.ToString());
        if (count > 0)
            Assert.Equal("available", (await Call("providers.probe", new { providerKey = Alpha }))["availability"]!.ToString());
    }

    [Theory]
    [InlineData("crash", "failed")]
    [InlineData("slow", "timed_out")]
    [InlineData("late", "completed")]
    [InlineData("cannot_enforce_restriction", "restricted")]
    public async Task Terminal(string scenario, string status)
    {
        await Install("alpha");
        var run = await Start(scenario: scenario, timeoutMs: 1000);
        if (status == "restricted") Assert.Equal(status, run["status"]!.ToString());
        var done = await Wait(run);
        Assert.Equal(status, done["status"]!.ToString());
        await Task.Delay(150);
        var frames = (await Call("runs.get", new { runId = run["runId"]!.ToString() }))["frames"]!.AsArray();
        Assert.Equal(status, frames.Last()!["type"]!.ToString());
        Assert.DoesNotContain("LATE", frames.ToString());
        if (status == "restricted") Assert.Single(frames);
        else AssertGone((int)frames.First()!["pid"]!);
    }

    static void AssertGone(int pid)
    {
        try
        {
            using var child = Process.GetProcessById(pid);
            Assert.True(child.WaitForExit(2000));
        }
        catch (ArgumentException) { /* Already reaped. */ }
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("disable")]
    [InlineData("revoke")]
    [InlineData("cancel")]
    [InlineData("restart")]
    public async Task ReapOnlyOwned(string action)
    {
        await Install("alpha", "beta");
        var a = await Start(Alpha, "slow");
        var b = await Start(Beta, "slow", "two");
        var pid = (int)(await Wait(a, true))["pid"]!;
        var other = (int)(await Wait(b, true))["pid"]!;
        if (action == "restart")
        {
            await host.StopAsync();
            AssertGone(pid);
            AssertGone(other);
            Boot();
            Assert.Equal(2, (await Call("providers.list"))["providers"]!.AsArray().Count);
            Assert.Empty((await Call("runs.list"))["runs"]!.AsArray());
            Assert.Equal("completed", (await Wait(await Start()))["status"]!.ToString());
            return;
        }
        if (action == "cancel") await Call("runs.cancel", new { runId = a["runId"]!.ToString() });
        else Edit(action == "disconnect" ? new PluginAction(action, From: Main + "providers", To: Alpha)
            : new PluginAction(action, "sample.harness.alpha"));
        Assert.Equal("cancelled", (await Wait(a))["status"]!.ToString());
        AssertGone(pid);
        if (action != "cancel")
        {
            var remaining = Assert.Single((await Call("providers.list"))["providers"]!.AsArray());
            Assert.Equal(Beta, remaining!["providerKey"]!.ToString());
            Assert.Equal("provider_unavailable", (await Start(Alpha, requestId: "absent"))["errorCode"]!.ToString());
        }
        using var live = Process.GetProcessById(other);
        Assert.False(live.HasExited);
        await Call("runs.cancel", new { runId = b["runId"]!.ToString() });
        AssertGone(other);
    }

    [Fact]
    public async Task ReplayAndIsolation()
    {
        await Install("alpha", "beta");
        var same = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Start())));
        Assert.Single(same.Select(x => x["runId"]!.ToString()).Distinct());
        Assert.Equal("request_conflict", (await Start(Beta))["errorCode"]!.ToString());
        var second = await Start(Beta, requestId: "two", sessionId: "separate");
        var a = await Wait(same[0]);
        var b = await Wait(second);
        Assert.Contains("sample.harness.alpha", a["frames"]!.ToString());
        Assert.DoesNotContain("separate", a.ToString());
        Assert.Contains("sample.harness.beta", b["frames"]!.ToString());
        Assert.Contains("separate", b["frames"]!.ToString());
        Assert.Equal(2, (await Call("runs.list"))["runs"]!.AsArray().Count);
        await Call("runs.poll", new { runId = a["runId"]!.ToString(), waitMs = 1501 }, 400);
    }

    sealed class Frames : IPortStreamWriter
    {
        internal readonly List<JsonElement> Items = [];
        public ValueTask WriteAsync(JsonElement item, CancellationToken cancellationToken)
        {
            Items.Add(item.Clone());
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task NativeStreamIsOrderedAndPrivate()
    {
        var path = Directory.CreateDirectory(Path.Combine(Paths.Plugins, "client")).FullName;
        File.Copy(typeof(Client).Assembly.Location, Path.Combine(path, "Client.dll"));
        var port = new PluginPort("invoke", "output", "Harness.Runtime", "1.0.0", "command", "local", "use", StartupDependency: true);
        var manifest = new PluginManifest("test.client", "Client", "1.0.0", "tests", "dotnet-assembly",
            ["use"], [new("main", [port])], Assembly: "Client.dll");
        File.WriteAllText(Path.Combine(path, "aar-plugin.json"), JsonSerializer.Serialize(manifest, JsonSerializerOptions.Web));
        await Install("alpha");
        var ports = Assert.IsAssignableFrom<IPortClient>(AppDomain.CurrentDomain.GetData(nameof(Client)));
        var frames = new Frames();
        var request = JsonSerializer.SerializeToElement(new
        {
            providerKey = Alpha, requestId = "native", sessionId = "n", input = "synthetic"
        });
        var result = await ports.InvokeAsync("invoke", Main + "runtime", "runs.start", request, frames);
        Assert.Equal(200, result.Status);
        Assert.Equal("completed", result.Body.GetProperty("status").GetString());
        Assert.Equal(["started", "status", "delta", "delta", "completed"],
            frames.Items.Select(i => i.GetProperty("type").GetString()));
        Assert.Equal(Enumerable.Range(1, 5), frames.Items.Select(i => i.GetProperty("seq").GetInt32()));
        var runId = result.Body.GetProperty("runId").GetString();
        Assert.Equal("run_not_found", (await Call("runs.get", new { runId }))["errorCode"]!.ToString());
    }

    [Fact]
    public async Task EnvironmentIsolated()
    {
        await Install("beta");
        string[] keys = ["AAR_ADMIN_TOKEN", "SAMPLE_API_KEY", "SAMPLE_TOKEN", "TEST_SECRET_VALUE"];
        try
        {
            foreach (var key in keys) Environment.SetEnvironmentVariable(key, "synthetic-sentinel");
            var done = await Wait(await Start(Beta));
            Assert.Equal("completed", done["status"]!.ToString());
            Assert.Contains("environment_clean", done.ToString());
            Assert.DoesNotContain("synthetic-sentinel", done.ToString());
        }
        finally
        {
            foreach (var key in keys) Environment.SetEnvironmentVariable(key, null);
        }
    }

    [Fact]
    public async Task FailedProbeNeverStartsWorker()
    {
        await Install("alpha");
        var run = await Start(scenario: "probe_fault");
        Assert.Equal("failed", run["status"]!.ToString());
        Assert.Equal("probe_failed", run["errorCode"]!.ToString());
        Assert.Single((await Wait(run))["frames"]!.AsArray());
    }

    [Fact]
    public async Task PolicyAndProtocol()
    {
        await Install("alpha");
        var probe = await Call("providers.probe", new { providerKey = Alpha, scenario = "cannot_enforce_restriction" });
        Assert.Equal("installed", probe["installState"]!.ToString());
        Assert.Equal("not_required", probe["authState"]!.ToString());
        Assert.Equal("unsupported", probe["toolPolicyState"]!.ToString());
        Assert.Equal("restricted", probe["availability"]!.ToString());
        await Call("runs.start", new { providerKey = Alpha, requestId = "bad", sessionId = "s", input = "x", allowedTools = new[] { "shell" } }, 400);
        Assert.Empty((await Call("runs.list"))["runs"]!.AsArray());
    }

    [Theory]
    [InlineData(128, 64, 200)]
    [InlineData(129, 0, 400)]
    [InlineData(0, 65, 400)]
    public async Task ProbeAndStartShareLimits(int modelLength, int scenarioLength, int expected)
    {
        await Install("alpha");
        var model = modelLength == 0 ? null : new string('m', modelLength);
        var scenario = scenarioLength == 0 ? null : new string('s', scenarioLength);
        var start = await Call("runs.start", new { providerKey = Alpha, model, scenario,
            requestId = "limits", sessionId = "session", input = "test" }, expected);
        var probe = await Call("providers.probe", new { providerKey = Alpha, model, scenario }, expected);
        if (expected == 400)
        {
            Assert.Equal("invalid_request", probe["errorCode"]!.ToString());
            Assert.Equal("invalid_request", start["errorCode"]!.ToString());
            Assert.Empty((await Call("runs.list"))["runs"]!.AsArray());
        }
        else
        {
            Assert.Equal("ok", probe["status"]!.ToString());
            Assert.NotNull(start["runId"]);
        }
    }
}

public sealed class Client : IPlugin, IPluginLifecycle
{
    public IPluginPart Create(string id) => this;
    public void Initialize(IPluginContext context) => AppDomain.CurrentDomain.SetData(nameof(Client), context.Ports);
    public ValueTask DeactivateAsync(CancellationToken cancellationToken)
    {
        AppDomain.CurrentDomain.SetData(nameof(Client), null);
        return ValueTask.CompletedTask;
    }
}
