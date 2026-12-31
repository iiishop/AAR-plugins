using System.Diagnostics;

namespace HarnessDsh;

internal enum Platform { Windows, Mac, Linux }

internal class Machine
{
    public virtual Platform OS => OperatingSystem.IsWindows() ? Platform.Windows :
        OperatingSystem.IsMacOS() ? Platform.Mac : Platform.Linux;
    public virtual string? Env(string name) => Environment.GetEnvironmentVariable(name);
    public virtual long Now => Environment.TickCount64;

    public virtual bool Executable(string path)
    {
        try
        {
            return File.Exists(path) && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(path) &
                (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public virtual IEnumerable<(string Path, long Modified)> Children(string root)
    {
        try
        {
            return new DirectoryInfo(root).EnumerateDirectories()
                .Where(d => !d.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .Select(d => (d.FullName, d.LastWriteTimeUtc.Ticks)).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    public virtual async Task<string[]> Login(string shell, string home, string path, CancellationToken token)
    {
        if (Path.GetDirectoryName(shell) is not ("/bin" or "/usr/bin") ||
            Path.GetFileName(shell) is not ("bash" or "zsh" or "sh" or "dash" or "ksh")) return [];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(450);
        var info = Child.StartInfo(shell, home);
        info.Environment["PATH"] = path;
        info.Environment["HISTFILE"] = "/dev/null";
        info.ArgumentList.Add("-ilc");
        // Only discovery, never interpolate a path, model or prompt into shell code.
        info.ArgumentList.Add("printf '\\nAAR_PATH=%s\\n' \"$PATH\"");
        try
        {
            using var child = Process.Start(info)!;
            try
            {
                child.StandardInput.Close();
                var drain = child.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
                var output = new char[16384];
                var count = await child.StandardOutput.ReadBlockAsync(output.AsMemory(), limit.Token);
                await child.WaitForExitAsync(limit.Token);
                await drain;
                var line = new string(output, 0, count).Split('\n').LastOrDefault(s => s.StartsWith("AAR_PATH=", StringComparison.Ordinal));
                return child.ExitCode == 0 && count < output.Length && line != null ? line[9..].Split(':') : [];
            }
            finally { await Child.Reap(child); }
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is OperationCanceledException or IOException or System.ComponentModel.Win32Exception) { return []; }
    }
}

internal sealed record Installation(string? Launcher, string? Node, string Home)
{
    // Never execute a batch file, guessed launcher or desktop shim. Locate an
    // adjacent npm distribution or follow the installed dsh -> lib/bin.js link.
    public string? Package()
    {
        if (Launcher == null) return null;
        var bin = new FileInfo(Launcher);
        var target = bin.ResolveLinkTarget(true) as FileInfo ?? bin;
        if (!target.Exists) return null;
        if (target.Name == "bin.js" && target.Directory is { Name: "lib", Parent.Name: "dsh" } lib)
            return lib.Parent.FullName;
        var directory = bin.DirectoryName!;
        foreach (var modules in new[] { Path.Combine(directory, "node_modules"), Path.Combine(directory, "..", "lib", "node_modules") })
        {
            var root = Path.GetFullPath(Path.Combine(modules, "@deepseek-ai", "dsh"));
            if (File.Exists(Path.Combine(root, "lib", "bin.js"))) return root;
        }
        return null;
    }
}

internal sealed class Discovery(Machine machine)
{
    readonly SemaphoreSlim loginLock = new(1);
    (string Shell, string Home, string Path) key;
    long expires;
    string[] cached = [];
    bool Windows => machine.OS == Platform.Windows;

    string Join(string dir, string rel) => Windows ? dir.TrimEnd('\\') + "\\" + rel.Replace('/', '\\') :
        dir.TrimEnd('/') + "/" + rel;
    bool Absolute(string? path) => !string.IsNullOrWhiteSpace(path) &&
        (Windows ? path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/'
            : path.StartsWith('/'));
    string[] Names => Windows ? ["dsh.exe", "dsh.cmd", "dsh.bat"] : ["dsh"];

    async Task<string[]> Login(string home, string path, CancellationToken token)
    {
        var shell = machine.Env("SHELL") ?? "/bin/sh";
        await loginLock.WaitAsync(token);
        try
        {
            if (key != (shell, home, path) || expires <= machine.Now)
            {
                cached = await machine.Login(shell, home, path, token);
                key = (shell, home, path);
                expires = machine.Now + 30 * 60 * 1000;
            }
            return cached;
        }
        finally { loginLock.Release(); }
    }

    public async Task<Installation> Find(CancellationToken token)
    {
        var home = machine.Env(Windows ? "USERPROFILE" : "HOME") ?? "";
        var dshHome = machine.Env("DSH_HOME");
        var path = machine.Env("PATH") ?? "";
        var dirs = path.Split(Windows ? ';' : ':').Select(d => d.Trim('"')).Where(Absolute).ToArray();
        string? First(IEnumerable<string> paths) => paths.FirstOrDefault(machine.Executable);
        string? Launcher(IEnumerable<string> paths) => First(paths.SelectMany(dir => Names.Select(name => Join(dir, name))));
        string? Node(IEnumerable<string> paths) => First(paths.Select(dir => Join(dir, Windows ? "node.exe" : "node")));
        var launcher = Launcher(dirs);
        var node = Node(dirs);
        if (!Windows && Absolute(home) && (launcher == null || node == null))
        {
            var fallback = (await Login(home, path, token)).Where(Absolute);
            launcher ??= Launcher(fallback);
            node ??= Node(fallback);
        }
        launcher ??= First(Desktop(home));
        if (string.IsNullOrWhiteSpace(dshHome) && Absolute(home)) dshHome = Join(home, ".dsh");
        return new(launcher, node, Absolute(dshHome) ? dshHome! : "");
    }

    IEnumerable<string> Desktop(string home)
    {
        var appData = machine.Env("APPDATA");
        var xdg = machine.Env("XDG_CONFIG_HOME");
        var data = machine.OS switch
        {
            Platform.Windows when Absolute(appData) => appData!,
            Platform.Linux when Absolute(xdg) => xdg!,
            _ when !Absolute(home) => "",
            Platform.Windows => Join(home, "AppData/Roaming"),
            Platform.Mac => Join(home, "Library/Application Support"),
            _ => Join(home, ".config")
        };
        if (data.Length > 0)
        {
            var app = Join(data, "DSH Desktop");
            var generations = machine.Children(Join(app, "host-commands")).Select(p => Join(p.Path, "generations")).ToArray();
            foreach (var tier in new[] { generations, [Join(app, "cli")] })
            {
                var ordered = tier.SelectMany(machine.Children).OrderByDescending(d => d.Modified)
                    .ThenBy(d => d.Path, StringComparer.Ordinal).Select(d => d.Path);
                foreach (var dir in ordered.Concat(tier))
                    foreach (var name in Names) yield return Join(dir, "bin/" + name);
            }
        }
        if (machine.OS == Platform.Mac)
        {
            foreach (var suffix in new[] {
                "Applications/DSH Desktop.app/Contents/Resources/app.asar.unpacked/node_modules/@deepseek-ai/dsh/lib/bin.js",
                "Applications/DeepSeek Harness.app/Contents/Resources/runtime/cli/bin/dsh" })
            {
                yield return "/" + suffix;
                if (Absolute(home)) yield return Join(home, suffix);
            }
        }
        if (Windows)
        {
            if (data.Length > 0) yield return Join(data, "npm/dsh.cmd");
            foreach (var root in new[] { machine.Env("LOCALAPPDATA"), machine.Env("ProgramFiles") })
                if (Absolute(root))
                    foreach (var name in Names)
                        yield return Join(root!, (root == machine.Env("LOCALAPPDATA") ? "Programs/" : "") +
                            "DeepSeek Harness/resources/runtime/cli/bin/" + name);
        }
        if (machine.OS == Platform.Linux)
        {
            if (Absolute(home)) yield return Join(home, ".local/bin/dsh");
            yield return "/opt/DeepSeek Harness/resources/runtime/cli/bin/dsh";
            yield return "/usr/local/bin/dsh";
        }
    }
}
