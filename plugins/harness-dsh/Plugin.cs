using Aar.PluginSdk;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HarnessDsh;

public sealed class Plugin : IPlugin
{
    public IPluginPart? Create(string partId) => partId == "main" ? new Provider() : null;
}

internal sealed class Provider : IPluginLifecycle, IPortRequestHandler
{
    const string Endpoint = "aar.harness.dsh/main/provider";
    const string Daemon = "aar.harness.daemon/main/providers";
    readonly Discovery discovery;
    readonly Dictionary<string, Job> active = [];
    CancellationToken stopping;
    bool closing = true;

    public Provider(Machine? machine = null) => discovery = new(machine ?? new Machine());

    sealed record Job(CancellationTokenSource Stop)
    {
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Initialize(IPluginContext context)
    {
        lock (active)
        {
            stopping = context.Stopping;
            closing = false;
        }
    }

    public async ValueTask DeactivateAsync(CancellationToken cancellationToken)
    {
        Job[] jobs;
        lock (active)
        {
            closing = true;
            jobs = active.Values.ToArray();
            foreach (var job in jobs) _ = job.Stop.CancelAsync();
        }
        await Task.WhenAll(jobs.Select(j => j.Done.Task)).WaitAsync(cancellationToken);
    }

    sealed record Probe(string ProviderKey, string? Model = null, string? Scenario = null);
    sealed record Cancel(string RunId);
    sealed record Request(string ProviderKey, string RunId, string Caller, string SessionId, string RequestId,
        string Input, int TimeoutMs, JsonElement AllowedTools, string? Model = null, string? Scenario = null);

    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true
    };
    static PortResult Result(object data, int status = 200) => new(status, JsonSerializer.SerializeToElement(data));
    static PortResult Invalid() => Result(new { error = "invalid_request" }, 400);
    static bool Valid(string id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 320;

    public async Task<PortResult> HandleAsync(PortInvocation call, IPortStreamWriter? stream, CancellationToken token)
    {
        if (call.PortId != "provider" || call.CallerEndpoint != Daemon)
            return Result(new { error = "permission" }, 403);
        if (call.Payload is not { ValueKind: JsonValueKind.Object } body) return Invalid();
        Request? request = null;
        string? model;
        try
        {
            switch (call.Operation)
            {
                case "provider.cancel":
                    var id = body.Deserialize<Cancel>(Json)!.RunId;
                    if (!Valid(id)) return Invalid();
                    lock (active)
                        if (active.TryGetValue(id, out var job)) _ = job.Stop.CancelAsync();
                    return Result(new { runId = id, status = "ok" });
                case "provider.describe" or "provider.probe":
                    var probe = body.Deserialize<Probe>(Json)!;
                    if (probe.ProviderKey != Endpoint || probe.Scenario != null) return Invalid();
                    model = probe.Model;
                    break;
                case "provider.run":
                    request = body.Deserialize<Request>(Json)!;
                    if (request.ProviderKey != Endpoint || request.Scenario != null || !Valid(request.RunId) ||
                        !Valid(request.Caller) || !Valid(request.RequestId) || !Valid(request.SessionId) ||
                        request.Input.Length > 8192 || request.TimeoutMs is < 100 or > 300000) return Invalid();
                    if (request.AllowedTools.ValueKind != JsonValueKind.Array || request.AllowedTools.GetArrayLength() != 0)
                        return End(request.RunId, "restricted", "cannot_enforce_restriction");
                    model = request.Model;
                    break;
                default: return Invalid();
            }
        }
        catch (JsonException) { return Invalid(); }
        if (model is { Length: > 128 }) return Invalid();
        return await Execute(request, model, stream, token);
    }

    async Task<PortResult> Execute(Request? request, string? model, IPortStreamWriter? stream, CancellationToken token)
    {
        var runId = request?.RunId ?? Guid.NewGuid().ToString("N");
        using var limit = new CancellationTokenSource(request?.TimeoutMs ?? 1650);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, stopping, limit.Token);
        var job = new Job(stop);
        lock (active)
        {
            if (closing || !active.TryAdd(runId, job)) return Result(new { error = "port_unavailable" }, 503);
        }
        async Task Push(object frame)
        {
            if (stream != null) await stream.WriteAsync(JsonSerializer.SerializeToElement(frame), stop.Token);
        }
        Outcome outcome;
        Installation? install = null;
        try
        {
            install = await discovery.Find(stop.Token);
            outcome = await Bridge.Invoke(install, model, request?.Input, pid => Push(new { runId, type = "started", pid }),
                text => Push(new { runId, type = "delta", text }), stop.Token);
            stop.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            if (request != null) return limit.IsCancellationRequested ? End(runId, "timed_out", "timeout") :
                End(runId, "cancelled", "cancelled");
            outcome = Outcome.Fail("probe_timeout");
        }
        catch (JsonException) { outcome = Outcome.Fail("unsupported_runtime"); }
        catch (Exception) { outcome = Outcome.Fail("worker_failed"); }
        finally
        {
            lock (active) active.Remove(runId);
            job.Done.TrySetResult();
        }
        if (request == null) return Describe(outcome, install);
        if (outcome.Restricted) return End(runId, "restricted", "cannot_enforce_restriction");
        return End(runId, outcome.Error == null ? "completed" : "failed", outcome.Error);
    }

    static PortResult Describe(Outcome outcome, Installation? install)
    {
        var reason = outcome.Error;
        var policy = outcome.Restricted ? "unsupported" : reason is null or "model_unavailable" or "signed_out"
            or "listing_failed" or "no_models" ? "enforced" : "unknown";
        return Result(new
        {
            name = "DeepSeek Harness", userContext = "current_user", models = outcome.Models,
            installState = install == null ? "unknown" : install.Launcher == null ? "missing" : "installed",
            authState = reason switch
            {
                null or "model_unavailable" or "no_models" => "authenticated",
                "signed_out" => "signed_out",
                _ => "unknown"
            },
            toolPolicyState = policy,
            status = outcome.Restricted ? "restricted" : reason == null ? "ok" : "failed",
            availability = outcome.Restricted ? "restricted" : reason == null ? "available" : "unavailable",
            errorCode = outcome.Restricted ? "cannot_enforce_restriction" : reason is null or "model_unavailable" ? reason : "probe_failed",
            diagnostics = reason == null ? [] : new[] { reason }
        });
    }

    static PortResult End(string runId, string type, string? errorCode = null) =>
        Result(new { runId, type, status = type, errorCode, diagnostics = errorCode == null ? [] : new[] { errorCode } });
}
