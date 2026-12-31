using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Aar.Plugins.HarnessCodex;

internal static class LocalCli
{
    // Built-in provider IDs cannot be overridden. Keep the CLI-managed auth
    // and default OpenAI endpoint, but use one HTTP attempt for this thread.
    internal const string ProviderId = "aar_codex";
    const string Transport = "model_providers." + ProviderId +
        "={name=\"OpenAI\",wire_api=\"responses\",requires_openai_auth=true," +
        "supports_websockets=false,request_max_retries=0,stream_max_retries=0}";

    internal static string Context(bool windows, bool wsl, bool isolated)
    {
        var platform = windows ? "windows" : wsl ? "wsl" : "linux";
        return isolated ? platform + "_isolated" : platform;
    }

    internal static string Executable(bool windows) => windows ? "codex.exe" : "codex";

    internal static bool LocalDirectory(bool windows, string path) => windows
        ? path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '/' or '\\'
        : path.StartsWith('/');

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool CreateHardLink(string link, string source, IntPtr security);

    internal static void LinkAuth(string source, string link)
    {
        try { File.CreateSymbolicLink(link, source); }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
        {
            // CreateHardLinkW rejects cross-volume links. Never copy or open the file.
            if (new DriveInfo(Path.GetPathRoot(link)!).DriveFormat != "NTFS" ||
                !CreateHardLink(link, source, IntPtr.Zero)) throw;
        }
    }

    internal static ProcessStartInfo Discover(DirectoryInfo root, out string context)
    {
        var windows = OperatingSystem.IsWindows();
        string? Env(string key) => Environment.GetEnvironmentVariable(key);
        var custom = Env("CODEX_HOME");
        context = Context(windows, Env("WSL_DISTRO_NAME") != null || Env("WSL_INTEROP") != null,
            !string.IsNullOrEmpty(custom));
        if (!windows && !OperatingSystem.IsLinux()) throw new ProbeException("unsupported_platform");
        var source = string.IsNullOrEmpty(custom)
            ? Path.Combine(Env(windows ? "USERPROFILE" : "HOME") ?? "", ".codex") : custom;
        if (!LocalDirectory(windows, source)) throw new ProbeException("codex_home_invalid");

        var dirs = (Env("PATH") ?? "").Split(Path.PathSeparator)
            .Where(d => LocalDirectory(windows, d)).ToArray();
        var binary = dirs.Select(d => Path.Combine(d, Executable(windows))).FirstOrDefault(File.Exists)
            ?? throw new ProbeException("codex_install_required");
        // Machine configuration cannot be masked with HOME or CLI table overrides.
        var system = windows ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "OpenAI", "Codex") : "/etc/codex";
        if (Directory.Exists(system) && Directory.EnumerateFileSystemEntries(system).Any())
            throw new ProbeException("cannot_enforce_restriction");

        var home = root.CreateSubdirectory("home").FullName;
        var codex = root.CreateSubdirectory("codex").FullName;
        var work = root.CreateSubdirectory("work").FullName;
        var temp = root.CreateSubdirectory("tmp").FullName;
        var auth = Path.Combine(source, "auth.json");
        if (!File.Exists(auth)) throw new ProbeException("codex_auth_file_missing");
        try { LinkAuth(auth, Path.Combine(codex, "auth.json")); }
        catch (Exception) { throw new ProbeException("codex_auth_link_failed"); }

        var info = new ProcessStartInfo(binary)
        {
            WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        ConfigureEnvironment(info.Environment, windows, dirs, root, home, codex, temp);
        foreach (var arg in new[] { "app-server", "--stdio", "--enable", "skip_host_skill_discovery",
            "-c", "mcp_servers={}", "-c", "web_search=\"disabled\"", "-c", "cli_auth_credentials_store=\"file\"",
            "-c", "project_root_markers=[]", "-c", Transport }) info.ArgumentList.Add(arg);
        foreach (var feature in new[] { "hooks", "shell_tool", "plugins", "remote_plugin", "mcp_connection_sharing",
            "shell_snapshot", "unified_exec", "sleep_tool", "view_image", "goals", "multi_agent",
            "multi_agent_v2", "image_generation", "tool_search", "apps", "enable_mcp_apps", "skill_mcp_dependency_install" })
        {
            info.ArgumentList.Add("--disable");
            info.ArgumentList.Add(feature);
        }
        return info;
    }

    internal static void ConfigureEnvironment(IDictionary<string, string?> env, bool windows, string[] dirs,
        DirectoryInfo root, string home, string codex, string temp)
    {
        env.Clear();
        env["PATH"] = string.Join(Path.PathSeparator, dirs);
        env["HOME"] = home;
        env["CODEX_HOME"] = codex;
        env["TMPDIR"] = temp;
        if (windows)
        {
            env["USERPROFILE"] = home;
            env["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
            env["LOCALAPPDATA"] = root.CreateSubdirectory("local").FullName;
            env["APPDATA"] = root.CreateSubdirectory("roaming").FullName;
            env["TEMP"] = env["TMP"] = temp;
        }
    }
}
