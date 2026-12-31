using Aar.PluginSdk;
using System.Text.Json;

namespace Aar.Plugins.HarnessCodex;

internal sealed class Turn(string runId, string input, IPortStreamWriter? stream)
{
    static bool IsUnauthorized(JsonElement payload) =>
        payload.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
        error.TryGetProperty("codexErrorInfo", out var info) && info.ValueKind == JsonValueKind.String &&
        info.GetString() == "unauthorized";

    async Task Write(object frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (stream != null) await stream.WriteAsync(JsonSerializer.SerializeToElement(frame), token);
    }

    public async Task ExecuteAsync(Stdio rpc, int pid, string? model, CancellationToken token)
    {
        var thread = await rpc.Call("thread/start", new
        {
            ephemeral = true, environments = Array.Empty<object>(), dynamicTools = Array.Empty<object>(),
            sandbox = "read-only", approvalPolicy = "never", modelProvider = LocalCli.ProviderId, model
        }, token);
        if (!thread.TryGetProperty("modelProvider", out var provider) || provider.GetString() != LocalCli.ProviderId ||
            !thread.TryGetProperty("sandbox", out var sandbox) ||
            !sandbox.TryGetProperty("type", out var kind) || kind.GetString() != "readOnly" ||
            !sandbox.TryGetProperty("networkAccess", out var network) || network.ValueKind != JsonValueKind.False ||
            !thread.TryGetProperty("approvalPolicy", out var approval) || approval.GetString() != "never" ||
            !thread.GetProperty("thread").GetProperty("ephemeral").GetBoolean())
            throw new ProbeException("cannot_enforce_restriction");
        if (model != null && thread.GetProperty("model").GetString() != model)
            throw new ProbeException("model_unavailable");
        var threadId = thread.GetProperty("thread").GetProperty("id").GetString();
        if (string.IsNullOrEmpty(threadId)) throw new ProbeException("codex_rpc_error");
        // Verify the live thread, not just the launch flags, before sending input.
        var inventory = await rpc.Call("mcpServerStatus/list", new { threadId, limit = 1 }, token);
        if (!inventory.TryGetProperty("data", out var servers) || servers.ValueKind != JsonValueKind.Array ||
            servers.GetArrayLength() != 0 || !inventory.TryGetProperty("nextCursor", out var next) ||
            next.ValueKind != JsonValueKind.Null) throw new ProbeException("cannot_enforce_restriction");
        token.ThrowIfCancellationRequested();
        var started = await rpc.Call("turn/start", new
        {
            threadId, environments = Array.Empty<object>(), input = new[] { new { type = "text", text = input } }
        }, token);
        var turnId = started.GetProperty("turn").GetProperty("id").GetString();
        if (string.IsNullOrEmpty(turnId)) throw new ProbeException("codex_rpc_error");
        bool finished = false;
        try
        {
            await Write(new { runId, type = "started", pid }, token);
            while (true)
            {
                var message = await rpc.Read(token);
                if (!message.TryGetProperty("method", out var method) ||
                    method.GetString() is not ("error" or "item/agentMessage/delta" or "turn/completed")) continue;
                var data = message.GetProperty("params");
                if (data.GetProperty("threadId").GetString() != threadId) continue;
                if (method.GetString() == "error")
                {
                    if (data.GetProperty("turnId").GetString() == turnId)
                        throw new ProbeException(IsUnauthorized(data) ? "codex_login_required" : "codex_stream_interrupted");
                    continue;
                }
                if (method.GetString() == "item/agentMessage/delta")
                {
                    if (data.GetProperty("turnId").GetString() == turnId)
                        await Write(new { runId, type = "delta", text = data.GetProperty("delta").GetString() }, token);
                    continue;
                }
                var turn = data.GetProperty("turn");
                if (turn.GetProperty("id").GetString() != turnId) continue;
                if (turn.TryGetProperty("items", out var items))
                    foreach (var item in items.EnumerateArray()) Stdio.CheckItem(item);
                finished = true;
                switch (turn.GetProperty("status").GetString())
                {
                    case "completed": return;
                    case "interrupted": throw new ProbeException("cancelled");
                    case "failed" when IsUnauthorized(turn): throw new ProbeException("codex_login_required");
                    default: throw new ProbeException("codex_turn_failed");
                }
            }
        }
        finally
        {
            if (!finished)
            {
                using var limit = new CancellationTokenSource(120);
                try { await rpc.Call("turn/interrupt", new { threadId, turnId }, limit.Token); }
                catch (Exception) { /* Process teardown is unconditional. */ }
            }
        }
    }
}
