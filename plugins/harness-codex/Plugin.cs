using Aar.PluginSdk;
using System.Text.Json;

namespace Aar.Plugins.HarnessCodex;

public sealed class Plugin : IPlugin
{
    public IPluginPart? Create(string partId) => partId == "main" ? new Provider() : null;
}

internal sealed class Provider : IPluginLifecycle, IPortRequestHandler
{
    const string Restriction = "cannot_enforce_restriction";
    readonly HashSet<Task> active = [];
    readonly Dictionary<string, CancellationTokenSource> runs = [];
    CancellationTokenSource? lifetime;

    public void Initialize(IPluginContext context)
    {
        lock (active) lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.Stopping);
    }

    public async ValueTask DeactivateAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource? stop;
        Task[] pending;
        lock (active)
        {
            stop = lifetime;
            lifetime = null;
            pending = active.ToArray();
        }
        if (stop == null) return;
        var cleanup = DrainAsync(stop, pending);
        cancellationToken.ThrowIfCancellationRequested();
        await cleanup.WaitAsync(cancellationToken);
    }

    // The host may abandon its wait while calls still own registrations.
    static async Task DrainAsync(CancellationTokenSource stop, Task[] pending)
    {
        try
        {
            await Task.WhenAll(pending.Append(stop.CancelAsync()));
        }
        finally { stop.Dispose(); }
    }

    static PortResult Reply(object body, int status = 200) => new(status, JsonSerializer.SerializeToElement(body));

    public async Task<PortResult> HandleAsync(PortInvocation call, IPortStreamWriter? stream, CancellationToken token)
    {
        if (call.Payload is not { ValueKind: JsonValueKind.Object } body)
            return Reply(new { error = "invalid_request" }, 400);

        string? Id(string key) => body.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        var runId = Id("runId");
        var model = Id("model");
        if (model == "") model = null;
        PortResult End(string type, string? errorCode = null, string[]? diagnostics = null) => Reply(new
        {
            runId, type, status = type, errorCode,
            diagnostics = diagnostics ?? (errorCode == null ? [] : new[] { errorCode })
        });

        Turn? turn = null;
        int timeout = 1700;
        if (call.Operation is not ("provider.probe" or "provider.describe"))
        {
            if (runId is not { Length: > 0 and <= 320 }) return Reply(new { error = "invalid_request" }, 400);
            if (call.Operation == "provider.cancel")
            {
                lock (active)
                    if (runs.TryGetValue(runId, out var job)) _ = job.CancelAsync();
                return Reply(new { runId, status = "ok" });
            }
            if (call.Operation != "provider.run") return Reply(new { error = "unknown_operation" }, 400);
            if (!body.TryGetProperty("allowedTools", out var tools) || tools.ValueKind != JsonValueKind.Array ||
                tools.GetArrayLength() != 0 || body.EnumerateObject().Any(p => p.Name is not
                    ("runId" or "caller" or "providerKey" or "sessionId" or "requestId" or "input" or
                     "model" or "timeoutMs" or "scenario" or "allowedTools")))
                return End("restricted", Restriction);
            if (Id("input") is not { Length: <= 8192 } input || !body.TryGetProperty("timeoutMs", out var ms) ||
                ms.ValueKind != JsonValueKind.Number || !ms.TryGetInt32(out timeout) || timeout is < 100 or > 300000 ||
                (body.TryGetProperty("model", out var m) && m.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)))
                return Reply(new { error = "invalid_request" }, 400);
            turn = new(runId, input, stream);
        }

        using var deadline = new CancellationTokenSource(timeout);
        CancellationTokenSource stop;
        Task<Report> task;
        lock (active)
        {
            if (lifetime == null || lifetime.IsCancellationRequested) return Reply(new { error = "stopping" }, 503);
            if (turn != null && runs.ContainsKey(runId!)) return End("failed", "run_unavailable");
            stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token, deadline.Token);
            if (turn != null) runs.Add(runId!, stop);
            task = Probe.ExecuteAsync(model, turn, stop.Token);
            active.Add(task);
        }
        try
        {
            var report = await task;
            if (turn == null) return Reply(report);
            if (report.status == "restricted") return End("restricted", Restriction, report.diagnostics);
            if (report.diagnostics.Contains("codex_cleanup_failed")) return End("failed", "codex_cleanup_failed");
            if (deadline.IsCancellationRequested) return End("timed_out", "timeout");
            if (stop.IsCancellationRequested || report.diagnostics.Contains("cancelled")) return End("cancelled", "cancelled");
            return report.status == "ok" ? End("completed") :
                End("failed", report.diagnostics.FirstOrDefault() ?? "worker_failed", report.diagnostics);
        }
        finally
        {
            lock (active)
            {
                active.Remove(task);
                if (turn != null) runs.Remove(runId!);
            }
            stop.Dispose();
        }
    }
}
