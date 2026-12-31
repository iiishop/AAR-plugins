using System.Diagnostics;
using System.Text.Json;

namespace Aar.Plugins.HarnessCodex;

internal sealed class ProbeException(string code) : Exception(code);

internal sealed record Report(string userContext, string installState, string authState,
    string toolPolicyState, string availability, string status, string errorCode,
    string[] diagnostics, string[] models)
{
    public string name => "Codex";
}

internal static class Probe
{
    const string SupportedVersion = "0.177.3";

    const string Restriction = "cannot_enforce_restriction";

    static string[] BuildDiagnostics(string? failureReason, bool authChecked, string authState)
    {
        List<string> messages = [failureReason ?? Restriction];
        var hint = failureReason switch
        {
            "codex_install_required" => "请安装本机 Codex，确认宿主 PATH 包含其可执行文件所在目录，重启宿主后点击“探测能力”。",
            "codex_version_incompatible" => $"请在宿主环境运行 codex --version，确认本机 Codex 版本为 {SupportedVersion} 后点击“探测能力”。",
            "codex_home_invalid" => "请将宿主环境中的 CODEX_HOME 设为当前用户的本机 Codex 目录绝对路径，重启宿主后点击“探测能力”。",
            _ => null
        };
        if (hint != null) messages.Add(hint);
        if (authChecked && authState != "authenticated")
        {
            messages.Add("codex_login_required");
            messages.Add("请在与宿主同一环境中以同一用户身份运行 codex login status，在本机 Codex 完成登录后点击“探测能力”。登录不能解除工具限制。");
        }
        return messages.ToArray();
    }

    internal static async Task<Report> ReadAsync(CancellationToken stopping, CancellationToken caller)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping, caller);
        stop.CancelAfter(1700);
        var token = stop.Token;
        string context = "unknown", install = "unknown", auth = "unknown";
        bool authChecked = false;
        Report Failure(string reason) => new(context, install, auth, "unknown", "unavailable",
            "failed", "probe_failed", BuildDiagnostics(reason, authChecked, auth), []);
        DirectoryInfo? cwd = null;
        Report result;
        try
        {
            token.ThrowIfCancellationRequested();
            cwd = Directory.CreateTempSubdirectory("aar-codex-");
            var info = LocalCli.Discover(cwd.FullName, out context);
            if (info == null)
            {
                install = "missing";
                result = Failure("codex_install_required");
            }
            else
            {
                install = "installed";
                using var process = new Process { StartInfo = info };
                process.Start();
                var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
                try
                {
                    var rpc = new Stdio(process);
                    var hello = await rpc.Call("initialize", new { clientInfo = new { name = "aar_codex", version = "1.0.0" } }, token);
                    if (hello.GetProperty("userAgent").GetString()?.Split(' ')[0] != "aar_codex/" + SupportedVersion)
                        throw new ProbeException("codex_version_incompatible");
                    await process.StandardInput.WriteLineAsync("""{"method":"initialized"}""".AsMemory(), token);
                    var account = (await rpc.Call("account/read", new { refreshToken = false }, token)).GetProperty("account");
                    auth = account.ValueKind == JsonValueKind.Null ? "signed_out" :
                        account.GetProperty("type").GetString() switch
                        {
                            "chatgpt" => "authenticated",
                            null or "" => throw new ProbeException("codex_rpc_error"),
                            _ => "unknown"
                        };
                    authChecked = true;
                    var models = await rpc.Models(token);
                    result = new(context, install, auth, "unsupported", "restricted", "restricted", Restriction,
                        BuildDiagnostics(null, authChecked, auth), models);
                }
                finally
                {
                    try
                    {
                        if (!process.HasExited) process.Kill(entireProcessTree: true);
                        using var cleanup = new CancellationTokenSource(220);
                        await process.WaitForExitAsync(cleanup.Token);
                        if (!token.IsCancellationRequested) await drain.WaitAsync(cleanup.Token);
                    }
                    catch (Exception) { throw new ProbeException("codex_cleanup_failed"); }
                }
            }
        }
        catch (ProbeException ex) { result = Failure(ex.Message); }
        catch (OperationCanceledException) { result = Failure("codex_timeout"); }
        catch (Exception) { result = Failure("codex_probe_failed"); }
        try { cwd?.Delete(); }
        catch (Exception) { return Failure("codex_cleanup_failed"); }
        return result;
    }
}

internal sealed class Stdio(Process child)
{
    int sequence;

    public async Task<JsonElement> Call(string method, object parameters, CancellationToken token)
    {
        var request = JsonSerializer.Serialize(new { id = ++sequence, method, @params = parameters });
        await child.StandardInput.WriteLineAsync(request.AsMemory(), token);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var line = await child.StandardOutput.ReadLineAsync(token) ?? throw new ProbeException("codex_disconnected");
            using var document = JsonDocument.Parse(line);
            var message = document.RootElement;
            if (!message.TryGetProperty("id", out var id)) continue;
            if (message.TryGetProperty("method", out _) || id.GetInt32() != sequence ||
                !message.TryGetProperty("result", out var result) || message.TryGetProperty("error", out _))
                throw new ProbeException("codex_rpc_error");
            return result.Clone();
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
