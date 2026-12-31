using Aar.PluginSdk;
using Aar.Daemon;
using Aar.Contracts;
using HarnessDsh;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

public sealed class ProviderTests : IAsyncLifetime
{
    const string Main = "aar.harness.daemon/main/";
    const string Dsh = "aar.harness.dsh/main/provider";
    const string Other = "sample.harness.alpha/main/provider";
    readonly string root = Directory.CreateTempSubdirectory("dsh fixture ").FullName;
    readonly Dictionary<string, string?> saved = [];
    PluginHost host = null!;
    HostPaths Paths => new(root, Path.Combine(root, "plugins"));
    string Package => Path.Combine(root, "node_modules", "@deepseek-ai", "dsh");
    readonly TcpListener calls = new(IPAddress.Loopback, 0);
    void Mode(string mode) => File.WriteAllText(Path.Combine(Package, "mode"), mode);

    void Set(string key, string value)
    {
        saved.Add(key, Environment.GetEnvironmentVariable(key));
        Environment.SetEnvironmentVariable(key, value);
    }

    static void Write(string folder, string name, string data)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, name), data);
    }

    void Manifest(string version) => Write(Package, "package.json",
        JsonSerializer.Serialize(new { name = "@deepseek-ai/dsh", version }));

    public Task InitializeAsync()
    {
        const string version = "0.2.1-rc.5";
        var launcher = Path.Combine(root, OperatingSystem.IsWindows() ? "dsh.cmd" : "dsh");
        File.WriteAllText(launcher, "exit 1");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Write(Path.Combine(Package, "lib"), "bin.js", "throw Error()");
        Manifest(version);
        foreach (var name in new[] { "cordis", "dsh-llm", "dsh-credentials-local", "dsh-authorization",
            "dsh-deepseek-account-platform", "dsh-llm-deepseek-account", "dsh-llm-deepseek-api-key", "dsh-llm-deepseek" })
        {
            var dir = Path.Combine(Package, "node_modules", "@deepseek-ai", name);
            Write(dir, "package.json", JsonSerializer.Serialize(new
            {
                name = "@deepseek-ai/" + name, version = name == "cordis" ? "4.0.5" : version, type = "module"
            }));
            Write(Path.Combine(dir, "lib"), "index.js", name == "cordis"
                ? File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixture.mjs"))
                : "export const parseModelListing = x => x");
        }
        calls.Start();
        Write(Package, "port", ((IPEndPoint)calls.LocalEndpoint).Port.ToString());
        Mode("normal");
        Set("PATH", root + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
        Set("DSH_HOME", root);
        foreach (var key in new[] { "AAR_ADMIN_TOKEN", "TEST_API_KEY", "TEST_TOKEN", "TEST_SECRET_VALUE", "NODE_OPTIONS" })
            Set(key, "synthetic");
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        try { if (host != null) await host.StopAsync(); }
        finally
        {
            calls.Stop();
            foreach (var pair in saved) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            Directory.Delete(root, true);
        }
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
        var graph = JsonSerializer.SerializeToElement(host.Graph(), JsonSerializerOptions.Web);
        host.Edit(new(graph.GetProperty("subjectId").GetGuid(), graph.GetProperty("revision").GetInt64(),
            Guid.NewGuid(), actions), false);
    }

    async Task Install(bool both = false)
    {
        var dirs = new List<string> { "harness-daemon", "harness-dsh" };
        if (both) dirs.Add("synthetic-harness-alpha");
        foreach (var dir in dirs)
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

    async Task<JsonNode> Call(string op, object? payload = null)
    {
        var write = op is "runs.start" or "runs.cancel" or "providers.probe";
        var response = await host.DispatchAsync(write ? "Host.Management.Command" : "Host.Management.Query",
            new(Main + (write ? "write" : "read"), op, JsonSerializer.SerializeToElement(payload ?? new { })), default);
        Assert.Equal(200, response.Status);
        return JsonSerializer.SerializeToNode(response.Body)!;
    }

    Task<JsonNode> Start(string key = Dsh, string? model = null, int timeoutMs = 8000) =>
        Call("runs.start", new { providerKey = key, sessionId = "session", requestId = Guid.NewGuid().ToString(),
            input = "你好\n--patch x", model, timeoutMs, scenario = key == Other ? "slow" : null });

    async Task<JsonNode> Wait(JsonNode run, bool started = false)
    {
        var runId = run["runId"]!.ToString();
        var seq = 0;
        for (int i = 0; i < 20; i++)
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

    [Fact]
    public async Task ListPreservesLocalStoreAndRecoversAfterUserUpgrade()
    {
        await Install();
        Mode("store");
        var file = Path.Combine(root, ".credentials.yaml");
        const string legacy = "SYNTHETIC_REF: placeholder\n";
        File.WriteAllText(file, legacy);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var originalTime = File.GetLastWriteTimeUtc(file);
        var listed = Assert.Single((await Call("providers.list"))["providers"]!.AsArray())!;
        Assert.Equal(legacy, File.ReadAllText(file));
        var probed = await Call("providers.probe", new { providerKey = Dsh });
        direct.Initialize(new Context());
        var run = await Invoke("provider.run", Request());
        Assert.Equal(legacy, File.ReadAllText(file));
        Assert.Equal(originalTime, File.GetLastWriteTimeUtc(file));
        foreach (var result in new[] { listed, probed, JsonSerializer.SerializeToNode(run.Body)! })
        {
            Assert.Equal("failed", result["status"]!.ToString());
            Assert.Equal("credential_store_read_only", result["diagnostics"]![0]!.ToString());
            Assert.DoesNotContain("placeholder", result.ToString());
            Assert.DoesNotContain(root, result.ToString());
        }
        Assert.False(calls.Pending());

        const string current = "version: 1\nrefs:\n  SYNTHETIC_REF: placeholder\n";
        File.WriteAllText(file, current);
        Assert.Equal("available", (await Call("providers.probe", new { providerKey = Dsh }))["availability"]!.ToString());
        Assert.Equal("completed", (await Wait(await Start()))["status"]!.ToString());
        Assert.Equal(current, File.ReadAllText(file));
    }

    [Fact]
    public async Task SingleProviderAndFreshModelCheck()
    {
        await Install();
        var item = Assert.Single((await Call("providers.list"))["providers"]!.AsArray())!;
        Assert.Equal(Dsh, item["providerKey"]!.ToString());
        Assert.Equal("available", item["availability"]!.ToString());
        Assert.Equal(new[] { "fixture", "second" }, item["models"]!.Deserialize<string[]>());
        Assert.Equal("model_unavailable", (await Start(model: "fallback"))["errorCode"]!.ToString());
        Assert.False(calls.Pending());
        var done = await Wait(await Start(model: "second"));
        Assert.Equal("completed", done["status"]!.ToString());
        var frames = done["frames"]!.AsArray();
        Assert.Equal(new[] { "started", "delta", "delta", "completed" }, frames.Select(f => f!["type"]!.ToString()));
        Assert.Equal("second:", frames[1]!["text"]!.ToString());
        Assert.Equal("你好\n--patch x", frames[2]!["text"]!.ToString());
        Assert.True(calls.Pending());
        using var signal = await calls.AcceptTcpClientAsync();
        Assert.False(calls.Pending());
        Assert.DoesNotContain("PRIVATE", done.ToString());
        Assert.DoesNotContain(root, done.ToString());
    }

    [Theory]
    [InlineData("tools", "unsupported_runtime", "unknown", "restricted")]
    [InlineData("old", "incompatible_version", "unknown", "restricted")]
    [InlineData("missing", "bridge_missing", "unknown", "restricted")]
    [InlineData("signedout", "signed_out", "signed_out", "unavailable")]
    [InlineData("expired", "signed_out", "signed_out", "unavailable")]
    [InlineData("outage", "listing_failed", "unknown", "unavailable")]
    [InlineData("slowprobe", "probe_timeout", "unknown", "unavailable")]
    public async Task RefuseAndRecover(string mode, string diagnostic, string auth, string availability)
    {
        await Install(true);
        Mode(mode);
        if (mode == "old") Manifest("0.1.0");
        var module = Path.Combine(Package, "node_modules", "@deepseek-ai", "dsh-llm");
        if (mode == "missing") Directory.Move(module, module + ".moved");
        var item = await Call("providers.probe", new { providerKey = Dsh });
        Assert.Equal(diagnostic, item["diagnostics"]![0]!.ToString());
        Assert.Equal("installed", item["installState"]!.ToString());
        Assert.Equal(auth, item["authState"]!.ToString());
        Assert.Equal(availability, item["availability"]!.ToString());
        if (availability == "restricted")
        {
            Assert.Equal("unsupported", item["toolPolicyState"]!.ToString());
            Assert.Equal("cannot_enforce_restriction", item["errorCode"]!.ToString());
        }
        Assert.Equal(availability == "restricted" ? "restricted" : "failed", (await Start())["status"]!.ToString());
        Assert.False(calls.Pending());
        Assert.Equal("available", (await Call("providers.probe", new { providerKey = Other }))["availability"]!.ToString());
        Mode("normal");
        Manifest("0.2.1-rc.5");
        if (mode == "missing") Directory.Move(module + ".moved", module);
        Assert.Equal("completed", (await Wait(await Start()))["status"]!.ToString());
    }

    [Theory]
    [InlineData("crash", "worker_crashed")]
    [InlineData("tool-call", "cannot_enforce_restriction")]
    [InlineData("external", "cannot_enforce_restriction")]
    [InlineData("injected", "cannot_enforce_restriction")]
    [InlineData("partial", "invalid_stream")]
    [InlineData("late", "invalid_stream")]
    [InlineData("hang", "timeout")]
    public async Task NoFalseCompletion(string mode, string code)
    {
        await Install();
        Mode(mode);
        var done = await Wait(await Start(timeoutMs: 1400));
        Assert.Equal(code, done["errorCode"]?.ToString());
        Assert.DoesNotContain("LATE", done.ToString());
        AssertGone((int)done["frames"]![0]!["pid"]!);
    }

    static void AssertGone(int pid)
    {
        try
        {
            using var child = Process.GetProcessById(pid);
            Assert.True(child.WaitForExit(2000));
        }
        catch (ArgumentException) { }
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("disconnect")]
    [InlineData("disable")]
    [InlineData("revoke")]
    [InlineData("restart")]
    public async Task OnlyOwnChild(string action)
    {
        await Install(true);
        Mode("hang");
        var a = await Start();
        var b = await Start(Other);
        var pid = (int)(await Wait(a, true))["pid"]!;
        var other = (int)(await Wait(b, true))["pid"]!;
        if (action == "restart")
        {
            await host.StopAsync();
            AssertGone(pid);
            AssertGone(other);
            Boot();
            Assert.Empty((await Call("runs.list"))["runs"]!.AsArray());
            Mode("normal");
            Assert.Equal("completed", (await Wait(await Start()))["status"]!.ToString());
            return;
        }
        if (action == "cancel") await Call("runs.cancel", new { runId = a["runId"]!.ToString() });
        else Edit(action == "disconnect" ? new PluginAction(action, From: Main + "providers", To: Dsh)
            : new PluginAction(action, "aar.harness.dsh"));
        Assert.Equal("cancelled", (await Wait(a))["status"]!.ToString());
        AssertGone(pid);
        using var live = Process.GetProcessById(other);
        Assert.False(live.HasExited);
        await Call("runs.cancel", new { runId = b["runId"]!.ToString() });
        AssertGone(other);
    }

    internal sealed class Context : IPluginContext
    {
        public string PluginId => "aar.harness.dsh";
        public string PartId => "main";
        public IPortClient Ports => throw new NotSupportedException();
        public CancellationToken Stopping => default;
        public event Action? TopologyChanged { add { } remove { } }
    }

    readonly Provider direct = new();

    Task<PortResult> Invoke(string op, object args, IPortStreamWriter? writer = null, string caller = Main + "providers") =>
        direct.HandleAsync(new("provider", op, JsonSerializer.SerializeToElement(args), caller), writer, default);

    static object Request(params string[] allowedTools) => new
    {
        providerKey = Dsh, caller = "management", sessionId = "s", requestId = "r",
        runId = "run", input = "test", timeoutMs = 5000, allowedTools
    };

    [Fact]
    public async Task NoAuthorityOrToolOverrides()
    {
        direct.Initialize(new Context());
        Assert.Equal(403, (await Invoke("provider.run", Request(), caller: "other/main/output")).Status);
        Assert.Equal(400, (await Invoke("provider.probe", new { providerKey = Dsh, command = "extra" })).Status);
        Assert.Equal(400, (await Invoke("provider.probe", new { providerKey = Other })).Status);
        Assert.Equal(400, (await Invoke("provider.probe", new { providerKey = Dsh, scenario = "normal" })).Status);
        Assert.Equal("restricted", (await Invoke("provider.run", Request("bash"))).Body.GetProperty("status").GetString());
        Assert.False(calls.Pending());
    }

    [Theory]
    [InlineData("tools", "restricted")]
    [InlineData("signedout", "failed")]
    [InlineData("outage", "failed")]
    public async Task RecheckBeforeSendingInput(string mode, string expected)
    {
        direct.Initialize(new Context());
        var probe = await Invoke("provider.probe", new { providerKey = Dsh });
        Assert.Equal("available", probe.Body.GetProperty("availability").GetString());
        Mode(mode);
        Assert.Equal(expected, (await Invoke("provider.run", Request())).Body.GetProperty("status").GetString());
        Assert.False(calls.Pending());
    }

    sealed class Writer : IPortStreamWriter
    {
        public TaskCompletionSource<int> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask WriteAsync(JsonElement item, CancellationToken token)
        {
            Started.TrySetResult(item.GetProperty("pid").GetInt32());
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelOrDeactivateWithoutHostToken(bool cancel)
    {
        direct.Initialize(new Context());
        Mode("hang");
        var writer = new Writer();
        var running = Invoke("provider.run", Request(), writer);
        var pid = await writer.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (cancel)
        {
            for (var i = 0; i < 2; i++)
                Assert.Equal(200, (await Invoke("provider.cancel", new { runId = "run" })).Status);
        }
        else await direct.DeactivateAsync(default);
        Assert.Equal("cancelled", (await running).Body.GetProperty("status").GetString());
        AssertGone(pid);
    }
}
