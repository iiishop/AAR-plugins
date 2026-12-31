using System.Diagnostics;
using System.Text.Json;

namespace Aar.Plugins.HarnessCodex;

internal sealed class Stdio(Process child)
{
    int sequence;

    public Task Send(object message, CancellationToken token) =>
        child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), token);

    public async Task<JsonElement> Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var line = await child.StandardOutput.ReadLineAsync(token) ?? throw new ProbeException("codex_disconnected");
        using var document = JsonDocument.Parse(line);
        var message = document.RootElement;
        if (message.TryGetProperty("method", out var method))
        {
            if (message.TryGetProperty("id", out var id))
            {
                using var reject = new CancellationTokenSource(80);
                try { await Send(new { id, error = new { code = -32601, message = "Denied" } }, reject.Token); }
                catch (Exception) { /* The session is terminated even if the pipe closed. */ }
                throw new ProbeException("cannot_enforce_restriction");
            }
            var name = method.GetString();
            if (name is "item/started" or "item/completed")
                CheckItem(message.GetProperty("params").GetProperty("item"));
            else if (name?.StartsWith("item/", StringComparison.Ordinal) == true &&
                     name is not ("item/agentMessage/delta" or "item/reasoning/textDelta" or
                         "item/reasoning/summaryTextDelta" or "item/reasoning/summaryPartAdded" or "item/plan/delta"))
                throw new ProbeException("cannot_enforce_restriction");
        }
        return message.Clone();
    }

    public static void CheckItem(JsonElement item)
    {
        if (!item.TryGetProperty("type", out var kind) || kind.GetString() is not
            ("agentMessage" or "userMessage" or "reasoning" or "plan" or "contextCompaction"))
            throw new ProbeException("cannot_enforce_restriction");
    }

    public async Task<JsonElement> Call(string method, object parameters, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await Send(new { id = ++sequence, method, @params = parameters }, token);
        while (true)
        {
            var message = await Read(token);
            if (!message.TryGetProperty("id", out var id)) continue;
            if (id.GetInt32() != sequence || !message.TryGetProperty("result", out var result) ||
                message.TryGetProperty("error", out _)) throw new ProbeException("codex_rpc_error");
            return result;
        }
    }

    public async Task<string[]> Models(CancellationToken token)
    {
        HashSet<string> models = [];
        HashSet<string> cursors = [];
        string? cursor = null;
        do
        {
            var page = await Call("model/list", new { cursor, includeHidden = false }, token);
            foreach (var model in page.GetProperty("data").EnumerateArray())
            {
                if (model.GetProperty("hidden").GetBoolean()) continue;
                if (model.GetProperty("id").GetString() is { Length: > 0 and <= 128 } id &&
                    id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'))
                    models.Add(id);
            }
            cursor = page.GetProperty("nextCursor").GetString();
            if (cursor != null && (!cursors.Add(cursor) || cursors.Count > 16))
                throw new ProbeException("codex_pagination_failed");
        } while (cursor != null);
        return models.ToArray();
    }
}
