using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace HarnessDsh;

internal static class Child
{
    public static ProcessStartInfo StartInfo(string executable, string home)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = home,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false, true)
        };
        info.Environment.Clear();
        info.Environment["HOME"] = home;
        if (OperatingSystem.IsWindows())
        {
            info.Environment["USERPROFILE"] = home;
            info.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
        }
        return info;
    }

    public static async Task Reap(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) when (process.HasExited) { }
        await process.WaitForExitAsync();
    }
}

internal sealed record Outcome(string? Error, string[] Models)
{
    public bool Restricted => Error is "bridge_missing" or "incompatible_version" or "unsupported_runtime" or "node_missing";
    public static Outcome Fail(string error) => new(error, []);
}

internal static class Bridge
{
    // Node 25 introduced a separate network permission. Check the selected
    // binary before loading DSH so an unsupported flag never retries a run.
    static async Task<bool?> NetworkFlag(string node, string folder, CancellationToken token)
    {
        var info = Child.StartInfo(node, folder);
        info.ArgumentList.Add("--permission");
        info.ArgumentList.Add("--print");
        info.ArgumentList.Add("process.allowedNodeEnvironmentFlags.has('--allow-net')");
        using var process = Process.Start(info)!;
        try
        {
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            var answer = await process.StandardOutput.ReadLineAsync(token);
            await process.WaitForExitAsync(token);
            await drain;
            return process.ExitCode == 0 && bool.TryParse(answer, out var needed) ? needed : null;
        }
        finally { await Child.Reap(process); }
    }

    internal static async Task<Outcome> Invoke(Installation install, string? model, string? input, Func<int, Task> started,
        Func<string, Task> delta, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (install.Launcher == null) return Outcome.Fail("dsh_missing");
        if (install.Node == null) return Outcome.Fail("node_missing");
        if (install.Package() is not { } root) return Outcome.Fail("bridge_missing");
        if (install.Home.Length == 0) return Outcome.Fail("home_missing");

        var folder = Directory.CreateTempSubdirectory("aar-dsh-");
        try
        {
            if (await NetworkFlag(install.Node, folder.FullName, token) is not bool needsNet)
                return Outcome.Fail("unsupported_runtime");
            var path = Path.Combine(folder.FullName, "bridge.mjs");
            using (var source = typeof(Bridge).Assembly.GetManifestResourceStream("bridge.mjs")!)
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                await source.CopyToAsync(file, token);

            var info = Child.StartInfo(install.Node, folder.FullName);
            info.Environment["DSH_HOME"] = folder.FullName;
            // No filesystem writes, including lock creation and atomic replacement.
            info.ArgumentList.Add("--permission");
            if (needsNet) info.ArgumentList.Add("--allow-net");
            info.ArgumentList.Add("--allow-fs-read=" + root);
            info.ArgumentList.Add("--allow-fs-read=" + folder.FullName);
            info.ArgumentList.Add("--allow-fs-read=" + Path.Combine(install.Home, ".credentials.yaml"));
            foreach (var arg in new[] { "--no-global-search-paths", path, root, install.Home, input == null ? "probe" : "run" })
                info.ArgumentList.Add(arg);
            token.ThrowIfCancellationRequested();
            using var process = Process.Start(info)!;
            try
            {
                // Never retain or forward SDK diagnostics, which may include private paths.
                var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
                var result = await Exchange(process, model, input, started, delta, token);
                await process.WaitForExitAsync(token);
                await drain;
                return process.ExitCode == 0 ? result : Outcome.Fail("worker_crashed");
            }
            finally { await Child.Reap(process); }
        }
        finally { folder.Delete(true); }
    }

    static async Task<Outcome> Exchange(Process process, string? model, string? input,
        Func<int, Task> started, Func<string, Task> delta, CancellationToken token)
    {
        string[]? models = null;
        bool complete = false, visible = false;
        while (await process.StandardOutput.ReadLineAsync(token) is { } line)
        {
            token.ThrowIfCancellationRequested();
            using var frame = JsonDocument.Parse(line);
            var body = frame.RootElement;
            if (complete || body.GetProperty("v").GetInt32() != 1) throw new JsonException();
            switch (body.GetProperty("type").GetString())
            {
                case "error":
                    return Outcome.Fail(body.GetProperty("code").GetString() switch
                    {
                        "signed_out" or "credential_store_read_only" or "incompatible_version" or "bridge_missing" or "unsupported_runtime" or
                        "listing_failed" or "no_models" or "inference_failed" or "truncated" or "invalid_stream"
                            => body.GetProperty("code").GetString()!,
                        _ => "invalid_stream"
                    });
                case "ready" when models == null:
                    if (body.GetProperty("policy").GetString() != "text-only") throw new JsonException();
                    models = body.GetProperty("models").Deserialize<string[]>();
                    if (models is not { Length: > 0 and <= 256 } || models.Any(m => m is not { Length: > 0 and <= 128 } ||
                        m.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))) throw new JsonException();
                    if (input == null) break;
                    model ??= models[0];
                    if (!models.Contains(model))
                    {
                        process.StandardInput.Close();
                        return new("model_unavailable", models);
                    }
                    await started(process.Id);
                    token.ThrowIfCancellationRequested();
                    var request = JsonSerializer.Serialize(new { model, input });
                    await process.StandardInput.WriteLineAsync(request.AsMemory(), token);
                    process.StandardInput.Close();
                    break;
                case "delta" when models != null && input != null:
                    if (body.GetProperty("text").GetString() is not { Length: > 0 } text) throw new JsonException();
                    await delta(text);
                    visible = true;
                    break;
                case "completed" when visible:
                    complete = true;
                    break;
                default: throw new JsonException();
            }
        }
        if (models == null || (input != null && !complete)) return Outcome.Fail("worker_crashed");
        return new(model != null && !models.Contains(model) ? "model_unavailable" : null, models);
    }
}
