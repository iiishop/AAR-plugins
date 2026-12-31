using Aar.PluginSdk;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Synthetic;

public sealed class Plugin : IPlugin
{
    public IPluginPart? Create(string partId) => partId == "main" ? new Provider() : null;
}

internal sealed class Provider : IPluginLifecycle, IPortRequestHandler
{
    sealed class Job(CancellationTokenSource stop)
    {
        public CancellationTokenSource Stop => stop;
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    readonly Dictionary<string, Job> jobs = [];
    IPluginContext context = null!;
    bool closing;

    public void Initialize(IPluginContext value)
    {
        lock (jobs)
        {
            context = value;
            closing = false;
        }
    }

    public async ValueTask DeactivateAsync(CancellationToken cancellationToken)
    {
        Job[] active;
        lock (jobs)
        {
            closing = true;
            active = jobs.Values.ToArray();
        }
        await Task.WhenAll(active.Select(j => j.Done.Task)).WaitAsync(cancellationToken);
    }

    static PortResult Result(object data, int status = 200) => new(status, JsonSerializer.SerializeToElement(data));

    public async Task<PortResult> HandleAsync(PortInvocation call, IPortStreamWriter? stream, CancellationToken token)
    {
        if (call.Payload is not { ValueKind: JsonValueKind.Object } body)
            return Result(new { error = "invalid_request" }, 400);
        var scenario = body.TryGetProperty("scenario", out var s) ? s.GetString() : null;
        bool restricted = scenario == "cannot_enforce_restriction";
        if (scenario == "probe_fault" && call.Operation == "provider.probe")
            return Result(new { error = "synthetic_probe_failure" }, 503);
        if (call.Operation is "provider.describe" or "provider.probe")
            return Result(new
            {
                name = context.PluginId, installState = "installed", authState = "not_required",
                toolPolicyState = restricted ? "unsupported" : "enforced",
                availability = restricted ? "restricted" : "available", models = new[] { "synthetic" },
                userContext = "synthetic", status = restricted ? "restricted" : "ok",
                errorCode = restricted ? "cannot_enforce_restriction" : null,
                diagnostics = restricted ? new[] { "cannot_enforce_restriction" } : Array.Empty<string>()
            });
        if (!body.TryGetProperty("runId", out var id) || id.GetString() is not { Length: > 0 } runId)
            return Result(new { error = "invalid_request" }, 400);
        if (call.Operation == "provider.cancel")
        {
            lock (jobs)
                if (jobs.TryGetValue(runId, out var active)) _ = active.Stop.CancelAsync();
            return Result(new { status = "ok", runId });
        }
        if (call.Operation != "provider.run") return Result(new { error = "unknown_operation" }, 400);
        if (restricted || !body.TryGetProperty("allowedTools", out var tools) ||
            tools.ValueKind != JsonValueKind.Array || tools.GetArrayLength() != 0)
            return End(runId, "restricted", "cannot_enforce_restriction");
        if (body.GetProperty("model").GetString() is not (null or "synthetic"))
            return End(runId, "failed", "model_unavailable");

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, context.Stopping);
        var job = new Job(stop);
        lock (jobs)
        {
            if (closing || !jobs.TryAdd(runId, job)) return End(runId, "failed", "run_unavailable");
        }
        try
        {
            stop.CancelAfter(body.GetProperty("timeoutMs").GetInt32());
            return await Execute(runId, body.GetProperty("input").GetString()!, scenario, stream, stop.Token);
        }
        catch (OperationCanceledException) { return End(runId, "cancelled", "cancelled"); }
        catch (Exception) { return End(runId, "failed", "worker_failed"); }
        finally
        {
            lock (jobs) jobs.Remove(runId);
            job.Done.TrySetResult();
        }
    }

    static PortResult End(string runId, string type, string? errorCode = null) =>
        Result(new { runId, type, status = type, errorCode, diagnostics = errorCode == null ? [] : new[] { errorCode } });

    async Task<PortResult> Execute(string runId, string input, string? scenario, IPortStreamWriter? stream, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var folder = Directory.CreateTempSubdirectory("aar-worker-");
        try
        {
            foreach (var file in new[] { "Worker.dll", "Worker.runtimeconfig.json" })
            {
                using var resource = typeof(Provider).Assembly.GetManifestResourceStream(file)!;
                using var output = new FileStream(Path.Combine(folder.FullName, file), FileMode.CreateNew, FileAccess.Write);
                resource.CopyTo(output);
            }
            var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
            var dotnet = Path.Combine(runtime.Parent!.Parent!.Parent!.FullName, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            var info = new ProcessStartInfo(dotnet)
            {
                WorkingDirectory = folder.FullName, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true
            };
            info.ArgumentList.Add(Path.Combine(folder.FullName, "Worker.dll"));
            info.Environment.Clear();
            if (OperatingSystem.IsWindows()) info.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
            token.ThrowIfCancellationRequested();
            using var child = Process.Start(info)!;
            try
            {
                var message = JsonSerializer.Serialize(new { provider = context.PluginId, input, scenario });
                await child.StandardInput.WriteLineAsync(message.AsMemory(), token);
                if (stream != null)
                    await stream.WriteAsync(JsonSerializer.SerializeToElement(new { runId, type = "started", pid = child.Id }), token);
                bool complete = false;
                while (await child.StandardOutput.ReadLineAsync(token) is { } line)
                {
                    using var frame = JsonDocument.Parse(line);
                    var type = frame.RootElement.GetProperty("type").GetString();
                    if (type == "completed") complete = true;
                    if (stream != null)
                        await stream.WriteAsync(JsonSerializer.SerializeToElement(new
                        {
                            runId, type, text = frame.RootElement.GetProperty("text").GetString()
                        }), token);
                }
                await child.WaitForExitAsync(token);
                return complete && child.ExitCode == 0 ? End(runId, "completed") : End(runId, "failed", "worker_crashed");
            }
            finally
            {
                if (!child.HasExited)
                {
                    try { child.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (child.HasExited) { }
                }
                await child.WaitForExitAsync();
            }
        }
        finally { folder.Delete(recursive: true); }
    }
}
