using Aar.PluginSdk;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aar.Contracts;
using Aar.Daemon;

public class CodexHostTests : IAsyncLifetime
{
    sealed class Context(CancellationToken token) : IPluginContext
    {
        public string PluginId => "aar.harness.codex";
        public string PartId => "main";
        public IPortClient Ports => throw new NotSupportedException();
        public CancellationToken Stopping => token;
        public event Action? TopologyChanged { add { } remove { } }
    }

    [LinuxTheory]
    [InlineData("deactivate")]
    [InlineData("cancel-deactivate")]
    [InlineData("stop")]
    [InlineData("caller")]
    public async Task ReapProbe(string action)
    {
        File.WriteAllText(Path.Combine(root, "mode"), "timeout");
        var marker = Path.Combine(root, "started");
        var provider = new Aar.Plugins.HarnessCodex.Provider();
        using var stop = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        provider.Initialize(new Context(stop.Token));
        var pending = provider.HandleAsync(new("provider", "provider.probe",
            JsonSerializer.SerializeToElement(new { }), "test"), null, caller.Token);
        using var deadline = new CancellationTokenSource(1000);
        int pid;
        while (!File.Exists(marker) || !int.TryParse(File.ReadAllText(marker), out pid))
            await Task.Delay(10, deadline.Token);
        using var process = Process.GetProcessById(pid);
        if (action == "stop") stop.Cancel();
        if (action == "caller") caller.Cancel();
        if (action == "deactivate") await provider.DeactivateAsync(default);
        if (action == "cancel-deactivate")
        {
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                provider.DeactivateAsync(cancelled.Token).AsTask());
            Assert.Equal(cancelled.Token, error.CancellationToken);
        }
        var result = await pending.WaitAsync(deadline.Token);
        Assert.True(process.HasExited);
        Assert.Equal("failed", result.Body.GetProperty("status").GetString());
        await provider.DeactivateAsync(default);
    }

    const string Main = "aar.harness.daemon/main/";
    [LinuxFact]
    public async Task UnboundWithoutRuntimeAndRecoversAfterInstall()
    {
        await Install("harness-codex");
        var graph = JsonSerializer.SerializeToNode(host.Graph(), JsonSerializerOptions.Web)!;
        Assert.Contains(graph["gaps"]!.AsArray(), gap => gap!["port"]!.ToString() == Codex &&
            gap["reason"]!.ToString() == "unbound");
        Assert.False((bool)Assert.Single(graph["packages"]!.AsArray())!["effective"]!);
        await host.StopAsync();
        await Install("harness-daemon");
        var provider = Assert.Single((await Call("providers.list"))["providers"]!.AsArray());
        Assert.Equal(Codex, provider!["providerKey"]!.ToString());
    }
    const string Alpha = "sample.harness.alpha/main/provider";
    const string Codex = "aar.harness.codex/main/provider";
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    PluginHost host = null!;
    HostPaths Paths => new(root, Path.Combine(root, "plugins"));
    readonly Dictionary<string, string?> saved = [];
    public Task InitializeAsync()
    {
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "codex")));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "mode"), "ok");
        void Set(string key, string value)
        {
            saved[key] = Environment.GetEnvironmentVariable(key);
            Environment.SetEnvironmentVariable(key, value);
        }
        Set("PATH", AppContext.BaseDirectory + ":" + Environment.GetEnvironmentVariable("PATH"));
        Set("CODEX_HOME", root);
        Set("AAR_ADMIN_TOKEN", "PRIVATE");
        Set("EXAMPLE_API_KEY", "PRIVATE");
        Set("SERVICE_SECRET_X", "PRIVATE");
        return Task.CompletedTask;
    }
    public async Task DisposeAsync()
    {
        if (host != null) await host.StopAsync();
        foreach (var pair in saved) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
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
        foreach (var dir in engines)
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

    [LinuxFact]
    public async Task RestrictedProviderDoesNotInterceptOtherRuns()
    {
        await Install("harness-daemon", "harness-codex", "synthetic-harness-alpha");
        Assert.Equal(2, (await Call("providers.list"))["providers"]!.AsArray().Count);
        var blocked = await Start(Codex);
        Assert.Equal("restricted", blocked["status"]!.ToString());
        Assert.Equal("cannot_enforce_restriction", blocked["errorCode"]!.ToString());
        Assert.Single((await Wait(blocked))["frames"]!.AsArray());
        var other = await Start(Alpha, "slow", "other");
        await Wait(other, true);
        Edit(new PluginAction("disconnect", From: Main + "providers", To: Codex));
        Assert.Equal("provider_unavailable", (await Start(Codex, requestId: "missing"))["errorCode"]!.ToString());
        var cancelled = await Call("runs.cancel", new { runId = other["runId"]!.ToString() });
        Assert.Equal("cancelled", cancelled["status"]!.ToString());
        await host.StopAsync();
        Boot();
        Assert.Empty((await Call("runs.list"))["runs"]!.AsArray());
        var done = await Wait(await Start(Alpha, "late"));
        Assert.Equal("completed", done["status"]!.ToString());
        Assert.DoesNotContain("LATE", done.ToString());
    }

    [LinuxTheory]
    [InlineData("logout:model/list", "signed_out", true)]
    [InlineData("apiKey:model/list", "unknown", true)]
    [InlineData("ok:account/read", "unknown", false)]
    [InlineData("ok:model/list", "authenticated", false)]
    public async Task LoginAdviceRequiresAnAccountResult(string mode, string auth, bool needsLogin)
    {
        await Install("harness-daemon", "harness-codex");
        var path = Path.Combine(root, "mode");
        async Task<JsonNode> Read(bool describe) => describe
            ? Assert.Single((await Call("providers.list"))["providers"]!.AsArray())!
            : await Call("providers.probe", new { providerKey = Codex });

        foreach (var describe in new[] { true, false })
        {
            File.WriteAllText(path, mode);
            var failed = await Read(describe);
            Assert.Equal("failed", failed["status"]!.ToString());
            Assert.Equal("probe_failed", failed["errorCode"]!.ToString());
            Assert.Equal("unavailable", failed["availability"]!.ToString());
            Assert.Equal(auth, failed["authState"]!.ToString());
            Assert.DoesNotContain("PRIVATE", failed.ToString());
            Assert.DoesNotContain(root, failed.ToString());
            var messages = failed["diagnostics"]!.Deserialize<string[]>()!;
            Assert.Equal("codex_rpc_error", messages.First());
            if (needsLogin)
            {
                Assert.Equal(3, messages.Length);
                Assert.Equal("codex_login_required", messages[1]);
                Assert.Contains("同一环境", messages[2]);
                Assert.Contains("同一用户", messages[2]);
                Assert.Contains("codex login status", messages[2]);
                Assert.Contains("探测能力", messages[2]);
                Assert.Contains("登录不能解除工具限制", messages[2]);
            }
            else Assert.Single(messages);

            File.WriteAllText(path, "ok");
            var recovered = await Read(describe);
            Assert.Equal("authenticated", recovered["authState"]!.ToString());
            Assert.Equal("restricted", recovered["availability"]!.ToString());
            Assert.Equal(new[] { "cannot_enforce_restriction" }, recovered["diagnostics"]!.Deserialize<string[]>());
        }
        var provider = new Aar.Plugins.HarnessCodex.Provider();
        provider.Initialize(new Context(default));
        try
        {
            var payload = JsonSerializer.SerializeToElement(new { runId = "one", allowedTools = Array.Empty<string>() });
            var reply = await provider.HandleAsync(new("provider", "provider.run", payload, "test"), null, default);
            Assert.Equal("restricted", reply.Body.GetProperty("type").GetString());
            Assert.Equal("cannot_enforce_restriction", reply.Body.GetProperty("errorCode").GetString());
        }
        finally { await provider.DeactivateAsync(default); }
    }

    [LinuxTheory]
    [InlineData("home", "unknown", "codex_home_invalid")]
    [InlineData("missing", "unknown", "codex_install_required")]
    [InlineData("logout", "signed_out", "codex_login_required")]
    [InlineData("old", "unknown", "codex_version_incompatible")]
    [InlineData("fault", "unknown", "codex_rpc_error")]
    [InlineData("timeout", "unknown", "codex_timeout")]
    [InlineData("crash", "unknown", "codex_disconnected")]
    public async Task RecheckAfterFailure(string mode, string auth, string diagnostic)
    {
        await Install("harness-daemon", "harness-codex");
        var path = Path.Combine(root, "mode");
        File.WriteAllText(path, mode);
        Task<JsonNode> Probe() => Call("providers.probe", new { providerKey = Codex });
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        if (mode == "missing") Environment.SetEnvironmentVariable("PATH", root);
        if (mode == "home") Environment.SetEnvironmentVariable("CODEX_HOME", "PRIVATE");
        var failed = await Probe();
        Environment.SetEnvironmentVariable("CODEX_HOME", root);
        Environment.SetEnvironmentVariable("PATH", originalPath);
        Assert.Equal(auth, failed["authState"]!.ToString());
        var messages = failed["diagnostics"]!.Deserialize<string[]>()!;
        Assert.Contains(diagnostic, messages);
        Assert.DoesNotContain(root, failed.ToString());
        if (mode != "logout") Assert.DoesNotContain("codex_login_required", messages);
        if (mode is "home" or "missing" or "old" or "logout")
        {
            var hint = Assert.Single(messages, message => message.Contains("探测能力"));
            if (mode == "home") Assert.Contains("CODEX_HOME", hint);
            if (mode == "missing")
            {
                Assert.Equal("missing", failed["installState"]!.ToString());
                Assert.Contains("宿主", hint);
                Assert.Contains("PATH", hint);
            }
            if (mode == "old")
            {
                Assert.Contains("codex --version", hint);
                Assert.Contains("0.177.3", hint);
            }
            if (mode == "logout")
            {
                Assert.Contains("同一环境", hint);
                Assert.Contains("codex login status", hint);
                Assert.Contains("登录不能解除工具限制", hint);
            }
        }
        Assert.DoesNotContain("PRIVATE", failed.ToString());
        File.WriteAllText(path, "ok");
        var result = await Probe();
        Assert.Equal(new[] { "cannot_enforce_restriction" }, result["diagnostics"]!.Deserialize<string[]>());
        Assert.Equal("authenticated", result["authState"]!.ToString());
        Assert.Equal("unsupported", result["toolPolicyState"]!.ToString());
        Assert.Equal("restricted", result["availability"]!.ToString());
        Assert.Equal("demo", Assert.Single(result["models"]!.AsArray())!.ToString());
        Assert.DoesNotContain(root, result.ToString());
    }
}

sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "Requires the Linux stdio fixture";
    }
}

sealed class LinuxTheoryAttribute : TheoryAttribute
{
    public LinuxTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "Requires the Linux stdio fixture";
    }
}
