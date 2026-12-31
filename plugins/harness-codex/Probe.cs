using System.Diagnostics;
using System.Text.Json;

namespace Aar.Plugins.HarnessCodex;

internal sealed class ProbeException(string code) : Exception(code);

internal sealed record Report(string userContext, string installState, string authState,
    string toolPolicyState, string availability, string status, string? errorCode,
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
        List<string> messages = failureReason == null ? [] : [failureReason];
        var hint = failureReason switch
        {
            "codex_install_required" => "请安装本机 Codex，确认宿主 PATH 包含其可执行文件所在目录，重启宿主后点击“探测能力”。",
            "codex_version_incompatible" => $"请在宿主环境运行 codex --version，确认本机 Codex 版本为 {SupportedVersion} 后点击“探测能力”。",
            "codex_home_invalid" => "请将宿主环境中的 CODEX_HOME 设为当前用户的本机 Codex 目录绝对路径，重启宿主后点击“探测能力”。",
            "codex_auth_file_missing" => "未找到文件登录。请在宿主同一环境用 codex login status 检查本机登录。仅支持文件认证，不支持仅存于系统钥匙串的凭据。",
            "codex_auth_link_failed" => "无法隔离登录。请检查文件链接权限，Windows 可使用同卷 NTFS 临时目录，然后点击“探测能力”。",
            "codex_isolation_failed" => "无法创建隔离目录，请检查本机临时目录权限后重新探测。",
            Restriction => "请检查系统级 Codex 配置和工具限制后重新探测。",
            "codex_stream_interrupted" => "本轮输出中断，已保留收到的文本，未自动重发。",
            "codex_timeout" => "本机 Codex 响应超时，请检查连接后点击“探测能力”。",
            "codex_cleanup_failed" => "隔离清理失败，请检查本机临时目录权限。",
            "model_unavailable" => "请选择当前模型列表中的模型。",
            _ => null
        };
        if (hint != null) messages.Add(hint);
        if (failureReason == "codex_login_required" || (authChecked && authState != "authenticated"))
        {
            if (failureReason != "codex_login_required") messages.Add("codex_login_required");
            messages.Add("请在与宿主同一环境中以同一用户身份运行 codex login status，在本机 Codex 完成登录后点击“探测能力”。");
        }
        return messages.ToArray();
    }

    // A run always rechecks the account and model in the same process that will
    // receive the input. No cached capability or process crosses a request.
    internal static async Task<Report> ExecuteAsync(string? model, Turn? turn, CancellationToken token)
    {
        string context = "unknown", install = "unknown", auth = "unknown";
        bool authChecked = false;
        DirectoryInfo? root = null;
        string? failure = null;
        string[] models = [];
        try
        {
            token.ThrowIfCancellationRequested();
            ProcessStartInfo info;
            try
            {
                root = Directory.CreateTempSubdirectory("aar-codex-");
                info = LocalCli.Discover(root, out context);
            }
            catch (ProbeException) { throw; }
            catch (Exception) { throw new ProbeException("codex_isolation_failed"); }

            install = "installed";
            using var process = new Process { StartInfo = info };
            token.ThrowIfCancellationRequested();
            process.Start();
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            var rpc = new Stdio(process);
            try
            {
                var hello = await rpc.Call("initialize", new
                {
                    clientInfo = new { name = "aar_codex", version = "1.0.0" },
                    capabilities = new { experimentalApi = true }
                }, token);
                if (hello.GetProperty("userAgent").GetString()?.Split(' ')[0] != "aar_codex/" + SupportedVersion)
                    throw new ProbeException("codex_version_incompatible");
                await rpc.Send(new { method = "initialized" }, token);
                var account = (await rpc.Call("account/read", new { refreshToken = false }, token)).GetProperty("account");
                auth = account.ValueKind == JsonValueKind.Null ? "signed_out" :
                    account.GetProperty("type").GetString() switch
                    {
                        "chatgpt" => "authenticated",
                        null or "" => throw new ProbeException("codex_rpc_error"),
                        _ => "unknown"
                    };
                authChecked = true;
                models = await rpc.Models(token);
                if (auth != "authenticated") failure = "codex_login_required";
                else if (models.Length == 0 || (model != null && !models.Contains(model))) failure = "model_unavailable";
                else if (turn != null) await turn.ExecuteAsync(rpc, process.Id, model, token);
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
        catch (ProbeException ex) { failure = ex.Message; }
        catch (OperationCanceledException) { failure = "codex_timeout"; }
        catch (Exception) { failure = turn == null ? "codex_probe_failed" : "worker_failed"; }
        finally
        {
            if (root != null)
            {
                try
                {
                    // Unlink first. No recursive operation on a user's login file.
                    var codex = Path.Combine(root.FullName, "codex");
                    if (Directory.Exists(codex)) File.Delete(Path.Combine(codex, "auth.json"));
                    root.Delete(recursive: true);
                }
                catch (Exception) { failure = "codex_cleanup_failed"; }
            }
        }

        if (failure == "codex_install_required") install = "missing";
        if (failure is "codex_auth_file_missing" or "codex_auth_link_failed" or Restriction) install = "installed";
        var diagnostics = BuildDiagnostics(failure, authChecked, auth);
        bool restricted = failure == Restriction;
        bool unavailable = failure != null && !restricted;
        var code = failure is "codex_login_required" or "model_unavailable" or Restriction || failure == null
            ? failure : "probe_failed";
        return new(context, install, auth, restricted ? "unsupported" : unavailable ? "unknown" : "enforced",
            restricted ? "restricted" : unavailable ? "unavailable" : "available",
            restricted ? "restricted" : unavailable ? "failed" : "ok", code, diagnostics, models);
    }
}
