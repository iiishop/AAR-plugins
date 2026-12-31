using Aar.PluginSdk;
using System.Text.Json;

namespace Harness;

internal sealed record Request(string ProviderKey, string SessionId, string RequestId,
    string Input, string? Model = null, int TimeoutMs = 30000, string? Scenario = null);

internal sealed class Run(string owner, Request request) : IPortStreamWriter
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Owner => owner;
    public Request Request => request;
    public CancellationTokenSource Stop { get; } = new();
    public TaskCompletionSource Accepted { get; } = Signal();
    readonly List<JsonElement> frames = [];
    TaskCompletionSource changed = Signal();
    static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    string status = "starting";
    string? code;
    string[] diagnostics = [];
    bool terminal;
    int characters;

    public bool Terminal { get { lock (frames) return terminal; } }

    public void Finish(string type, string? error = null, string[]? details = null)
    {
        lock (frames)
        {
            if (terminal) return;
            terminal = true;
            status = type;
            code = error;
            diagnostics = details ?? (error == null ? [] : [error]);
            Append(type);
            Accepted.TrySetResult();
        }
    }

    public void Cancel(string reason)
    {
        Finish("cancelled", reason);
        _ = Stop.CancelAsync();
    }

    void Append(string type, string? text = null, int? pid = null)
    {
        frames.Add(JsonSerializer.SerializeToElement(new
        {
            runId = Id, seq = frames.Count + 1, type, text, pid, errorCode = code, diagnostics
        }));
        changed.TrySetResult();
        changed = Signal();
    }

    public ValueTask WriteAsync(JsonElement item, CancellationToken cancellationToken)
    {
        lock (frames)
        {
            if (terminal) return ValueTask.CompletedTask;
            cancellationToken.ThrowIfCancellationRequested();
            if (item.GetProperty("runId").GetString() != Id) throw new JsonException();
            var type = item.GetProperty("type").GetString();
            if (type is "completed" or "cancelled" or "failed" or "restricted" or "timed_out")
            {
                Finish(type, item.TryGetProperty("errorCode", out var e) ? e.GetString() : null,
                    item.TryGetProperty("diagnostics", out var d) ? d.Deserialize<string[]>() : null);
                return ValueTask.CompletedTask;
            }
            if (type is not ("started" or "delta" or "status")) throw new JsonException();
            var text = item.TryGetProperty("text", out var t) ? t.GetString() : null;
            if (frames.Count >= 2048 || (characters += text?.Length ?? 0) > 262144)
            {
                Finish("failed", "output_limit");
                _ = Stop.CancelAsync();
                return ValueTask.CompletedTask;
            }
            status = "running";
            Append(type, text, item.TryGetProperty("pid", out var p) ? p.GetInt32() : null);
        }
        return ValueTask.CompletedTask;
    }

    public JsonElement Snapshot(int? after = null)
    {
        lock (frames)
            return JsonSerializer.SerializeToElement(new
            {
                runId = Id, providerKey = request.ProviderKey, sessionId = request.SessionId,
                requestId = request.RequestId, status, terminal, errorCode = code, diagnostics,
                lastSeq = frames.Count, frames = after is int cursor ? frames.Skip(cursor).ToArray() : []
            });
    }

    public async Task<JsonElement> Poll(int after, int wait, CancellationToken token)
    {
        Task signal;
        lock (frames)
        {
            if (terminal || frames.Count > after || wait == 0) return Snapshot(after);
            signal = changed.Task;
        }
        try { await signal.WaitAsync(TimeSpan.FromMilliseconds(wait), token); }
        catch (TimeoutException) { }
        return Snapshot(after);
    }

    public async Task Push(IPortStreamWriter writer, CancellationToken token)
    {
        var cursor = 0;
        while (true)
        {
            var page = await Poll(cursor, 1500, token);
            foreach (var frame in page.GetProperty("frames").EnumerateArray())
            {
                await writer.WriteAsync(frame, token);
                cursor++;
            }
            if (page.GetProperty("terminal").GetBoolean()) return;
        }
    }
}
