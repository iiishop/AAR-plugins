using System.Diagnostics;
using System.Text;

namespace Aar.Plugins.HarnessCodex;

internal static class LocalCli
{
    internal static string Context(bool windows, bool wsl, bool isolated)
    {
        var platform = windows ? "windows" : wsl ? "wsl" : "linux";
        return isolated ? platform + "_isolated" : platform;
    }

    internal static string Executable(bool windows) => windows ? "codex.exe" : "codex";

    internal static bool LocalDirectory(bool windows, string path) => windows
        ? path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '/' or '\\'
        : path.StartsWith('/');

    internal static ProcessStartInfo? Discover(string cwd, out string context)
    {
        var windows = OperatingSystem.IsWindows();
        string? Env(string key) => Environment.GetEnvironmentVariable(key);
        var custom = Env("CODEX_HOME");
        context = Context(windows, Env("WSL_DISTRO_NAME") != null || Env("WSL_INTEROP") != null,
            !string.IsNullOrEmpty(custom));
        if (!windows && !OperatingSystem.IsLinux()) throw new ProbeException("unsupported_platform");
        if (!string.IsNullOrEmpty(custom) && !LocalDirectory(windows, custom))
            throw new ProbeException("codex_home_invalid");

        // Resolve only a native executable or Unix launcher. Never invoke cmd,
        // accept a payload path, or search relative to the daemon's working tree.
        var dirs = (Env("PATH") ?? "").Split(Path.PathSeparator)
            .Where(d => LocalDirectory(windows, d))
            .ToArray();
        var binary = dirs.Select(d => Path.Combine(d, Executable(windows))).FirstOrDefault(File.Exists);
        if (binary == null) return null;
        var info = new ProcessStartInfo(binary)
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        info.Environment.Clear();
        info.Environment["PATH"] = string.Join(Path.PathSeparator, dirs);
        string[] keys = windows
            ? ["USERPROFILE", "SystemRoot", "LOCALAPPDATA", "APPDATA", "TEMP", "TMP", "CODEX_HOME"]
            : ["HOME", "CODEX_HOME"];
        foreach (var key in keys)
            if (Env(key) is { Length: > 0 } value) info.Environment[key] = value;
        foreach (var arg in new[] { "app-server", "--stdio", "--disable", "hooks", "--disable", "shell_tool",
            "--disable", "plugins", "--disable", "remote_plugin", "--disable", "mcp_connection_sharing",
            "--disable", "shell_snapshot", "-c", "mcp_servers={}" }) info.ArgumentList.Add(arg);
        return info;
    }
}
