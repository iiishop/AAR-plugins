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

    // The host may abandon its wait while probes still own registrations.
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

        if (call.Operation is "provider.probe" or "provider.describe")
        {
            Task<Report> task;
            lock (active)
            {
                if (lifetime == null || lifetime.IsCancellationRequested)
                    return Reply(new { error = "stopping" }, 503);
                task = Probe.ReadAsync(lifetime.Token, token);
                active.Add(task);
            }
            try { return Reply(await task); }
            finally { lock (active) active.Remove(task); }
        }

        if (!body.TryGetProperty("runId", out var id) || id.ValueKind != JsonValueKind.String ||
            id.GetString() is not { Length: > 0 and <= 320 } runId)
            return Reply(new { error = "invalid_request" }, 400);

        // No v2 reply attests to an empty native tool set. Never start a thread, even
        // when a caller bypasses the daemon's preflight or supplies its own policy.
        return call.Operation switch
        {
            "provider.run" => Reply(new { runId, type = "restricted", status = "restricted",
                errorCode = Restriction, diagnostics = new[] { Restriction } }),
            "provider.cancel" => Reply(new { runId, status = "ok" }),
            _ => Reply(new { error = "unknown_operation" }, 400)
        };
    }
}
