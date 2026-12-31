using Aar.PluginSdk;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Harness;

public sealed class Plugin : IPlugin
{
    public IPluginPart? Create(string partId) => partId == "main" ? new Daemon() : null;
}

internal sealed class Daemon : IPluginLifecycle, IPortRequestHandler
{
    Runtime runtime = null!;
    public void Initialize(IPluginContext context) => runtime = new(context);
    public ValueTask DeactivateAsync(CancellationToken cancellationToken) => runtime.Close();
    public Task<PortResult> HandleAsync(PortInvocation invocation, IPortStreamWriter? stream, CancellationToken cancellationToken)
        => runtime.Dispatch(invocation, stream, cancellationToken);
}

internal sealed class Runtime
{
    readonly IPluginContext context;
    readonly Dictionary<string, Run> runs = [];
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true, AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public Runtime(IPluginContext context)
    {
        this.context = context;
        context.TopologyChanged += Refresh;
    }

    IReadOnlyList<PeerPort> Peers() => context.Ports.ListPeers("providers");

    void Refresh()
    {
        lock (runs)
        {
            var live = Peers().Select(p => p.Endpoint).ToHashSet();
            var callers = context.Ports.ListPeers("runtime").Select(p => p.Endpoint).ToHashSet();
            foreach (var run in runs.Values)
            {
                if (run.Terminal) continue;
                if (!live.Contains(run.Request.ProviderKey)) run.Cancel("provider_disconnected");
                else if (run.Owner != "management" && !callers.Contains(run.Owner)) run.Cancel("caller_disconnected");
            }
        }
    }

    public ValueTask Close()
    {
        context.TopologyChanged -= Refresh;
        lock (runs)
            foreach (var run in runs.Values)
                if (!run.Terminal) run.Cancel("daemon_stopped");
        return ValueTask.CompletedTask;
    }

    static PortResult Ok(object body) => new(200, JsonSerializer.SerializeToElement(body));
    static PortResult Error(string errorCode, int http = 200) =>
        new(http, JsonSerializer.SerializeToElement(new { status = "rejected", errorCode, diagnostics = new[] { errorCode } }));
    static bool Valid(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 320;
    static bool ValidTarget(string providerKey, string? model, string? scenario) =>
        Valid(providerKey) && model is not { Length: > 128 } && scenario is not { Length: > 64 };
    sealed record Probe(string ProviderKey, string? Scenario = null, string? Model = null);
    sealed record Cursor(string RunId, int AfterSeq = 0, int WaitMs = 0);

    public async Task<PortResult> Dispatch(PortInvocation call, IPortStreamWriter? stream, CancellationToken token)
    {
        var op = call.Operation;
        var write = op is "runs.start" or "runs.cancel" or "providers.probe";
        if (call.PortId != "runtime" && call.PortId != (write ? "write" : "read")) return Error("permission", 403);
        var owner = call.PortId == "runtime" ? call.CallerEndpoint : "management";
        var body = call.Payload ?? JsonSerializer.SerializeToElement(new { });
        if (body.ValueKind != JsonValueKind.Object) return Error("invalid_request", 400);
        try
        {
            switch (op)
            {
                case "daemon.status":
                    return Ok(new { status = "ok", version = "1.0.0", providerCount = Peers().Count });
                case "providers.list":
                    var providers = await Task.WhenAll(Peers().Select(p => Describe(new(p.Endpoint), "provider.describe", token)));
                    return Ok(new { status = "ok", providers });
                case "providers.probe":
                    var probe = body.Deserialize<Probe>(Json)!;
                    if (!ValidTarget(probe.ProviderKey, probe.Model, probe.Scenario)) return Error("invalid_request", 400);
                    if (!Peers().Any(p => p.Endpoint == probe.ProviderKey)) return Error("provider_unavailable");
                    return new(200, await Describe(probe, "provider.probe", token));
                case "runs.start":
                    return await Start(owner, body.Deserialize<Request>(Json)!, stream, token);
                case "runs.list":
                    lock (runs)
                        return Ok(new { status = "ok", runs = runs.Values.Where(r => r.Owner == owner).Select(r => r.Snapshot()).ToArray() });
                case "runs.get" or "runs.cancel" or "runs.poll":
                    var c = body.Deserialize<Cursor>(Json)!;
                    if (!Valid(c.RunId) || c.AfterSeq < 0 || c.WaitMs is < 0 or > 1500) return Error("invalid_request", 400);
                    Run? run;
                    lock (runs) run = runs.GetValueOrDefault(c.RunId);
                    if (run == null || run.Owner != owner) return Error("run_not_found");
                    if (op == "runs.cancel") run.Cancel("user_cancelled");
                    return new(200, op == "runs.poll" ? await run.Poll(c.AfterSeq, c.WaitMs, token) : run.Snapshot(0));
                default: return Error("unknown_operation", 400);
            }
        }
        catch (JsonException) { return Error("invalid_request", 400); }
    }

    async Task<JsonElement> Describe(Probe probe, string op, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(2000);
        try
        {
            var result = await context.Ports.InvokeAsync("providers", probe.ProviderKey, op,
                JsonSerializer.SerializeToElement(probe, Json), cancellationToken: limit.Token);
            if (result.Status == 200)
            {
                var data = result.Body;
                string? Field(string name) => data.GetProperty(name).GetString();
                return JsonSerializer.SerializeToElement(new
                {
                    providerKey = probe.ProviderKey, name = Field("name"), installState = Field("installState"),
                    authState = Field("authState"), toolPolicyState = Field("toolPolicyState"), availability = Field("availability"),
                    models = data.GetProperty("models").Deserialize<string[]>(), userContext = Field("userContext"),
                    diagnostics = data.GetProperty("diagnostics").Deserialize<string[]>(),
                    status = Field("status"), errorCode = Field("errorCode")
                });
            }
        }
        catch (Exception) when (!token.IsCancellationRequested) { }
        return JsonSerializer.SerializeToElement(new
        {
            providerKey = probe.ProviderKey, name = probe.ProviderKey, status = "failed", errorCode = "probe_failed",
            installState = "unknown", authState = "unknown", toolPolicyState = "unknown",
            availability = "unavailable", models = Array.Empty<string>(), userContext = "unknown",
            diagnostics = new[] { "probe_failed" }
        });
    }

    async Task<PortResult> Start(string owner, Request req, IPortStreamWriter? stream, CancellationToken token)
    {
        if (!ValidTarget(req.ProviderKey, req.Model, req.Scenario) || !Valid(req.RequestId) || !Valid(req.SessionId)
            || req.Input.Length > 8192 || req.TimeoutMs is < 100 or > 300000)
            return Error("invalid_request", 400);
        Run run;
        bool created = false;
        lock (runs)
        {
            var prior = runs.Values.FirstOrDefault(r => r.Owner == owner && r.Request.RequestId == req.RequestId);
            if (prior != null)
            {
                if (prior.Request != req) return Error("request_conflict");
                run = prior;
            }
            else
            {
                if (!Peers().Any(p => p.Endpoint == req.ProviderKey)) return Error("provider_unavailable");
                if (runs.Count >= 1024 || runs.Values.Count(r => !r.Terminal) >= 16) return Error("capacity");
                run = new(owner, req);
                runs.Add(run.Id, run);
                created = true;
            }
        }
        if (created) _ = Task.Run(() => Execute(run));
        using var registration = created && owner != "management" ? token.Register(() => run.Cancel("caller_disconnected")) : default;
        await run.Accepted.Task.WaitAsync(token);
        if (stream != null)
        {
            try { await run.Push(stream, token); }
            catch
            {
                if (created) run.Cancel("stream_closed");
                throw;
            }
        }
        return new(200, run.Snapshot());
    }

    async Task Execute(Run run)
    {
        var req = run.Request;
        using var timeout = new CancellationTokenSource(req.TimeoutMs);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, run.Stop.Token, context.Stopping);
        var token = linked.Token;
        try
        {
            var probe = await Describe(new(req.ProviderKey, req.Scenario, req.Model), "provider.probe", token);
            token.ThrowIfCancellationRequested();
            string? Field(string name) => probe.GetProperty(name).GetString();
            if (Field("status") == "failed")
                run.Finish("failed", Field("errorCode") ?? "probe_failed", probe.GetProperty("diagnostics").Deserialize<string[]>());
            else if (Field("toolPolicyState") != "enforced")
                run.Finish("restricted", "cannot_enforce_restriction", probe.GetProperty("diagnostics").Deserialize<string[]>());
            else if (Field("installState") != "installed" || Field("authState") is not ("authenticated" or "not_required")
                || Field("availability") != "available" || Field("status") != "ok")
                run.Finish("failed", Field("errorCode") ?? "unavailable", probe.GetProperty("diagnostics").Deserialize<string[]>());
            else
            {
                run.Accepted.TrySetResult();
                var body = JsonSerializer.SerializeToElement(new
                {
                    runId = run.Id, caller = run.Owner, req.ProviderKey, req.SessionId, req.RequestId, req.Input, req.Model, req.TimeoutMs,
                    req.Scenario, allowedTools = Array.Empty<string>()
                }, Json);
                var result = await context.Ports.InvokeAsync("providers", req.ProviderKey, "provider.run", body, run, token);
                if (result.Status == 503 && result.Body.TryGetProperty("error", out var e) && e.GetString() == "port_unavailable")
                    run.Cancel("provider_disconnected");
                else if (result.Status != 200) run.Finish("failed", "provider_fault");
                else if (!run.Terminal)
                {
                    await run.WriteAsync(result.Body, token);
                    if (!run.Terminal) run.Finish("failed", "missing_terminal");
                }
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { run.Finish("timed_out", "timeout"); }
        catch (OperationCanceledException) { run.Cancel("disconnected"); }
        catch (Exception) { run.Finish("failed", "provider_fault"); }
    }
}
