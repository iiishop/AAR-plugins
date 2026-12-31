using HarnessDsh;
using System.Text.Json;

public class DiscoveryTests
{
    sealed class Fake(Platform os, params string[] paths) : Machine
    {
        public readonly Dictionary<string, string> Vars = [];
        public readonly Dictionary<string, (string Path, long Modified)[]> Dirs = [];
        public int Calls;
        public long Time;
        public override Platform OS => os;
        public override long Now => Time;
        public override string? Env(string name) => Vars.GetValueOrDefault(name);
        public override bool Executable(string path) => paths.Contains(path);
        public override IEnumerable<(string Path, long Modified)> Children(string root) => Dirs.GetValueOrDefault(root) ?? [];
        public override Task<string[]> Login(string shell, string home, string path, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new[] { "/login" });
        }
    }

    [Fact]
    public async Task MissingLauncherAndMissingNodeAreDistinct()
    {
        foreach (var present in new[] { false, true })
        {
            var fs = new Fake(Platform.Linux, present ? "/bin/dsh" : "/bin/node");
            fs.Vars["PATH"] = "/bin";
            var provider = new Provider(fs);
            provider.Initialize(new ProviderTests.Context());
            var payload = JsonSerializer.SerializeToElement(new { providerKey = "aar.harness.dsh/main/provider" });
            var result = await provider.HandleAsync(new("provider", "provider.probe", payload,
                "aar.harness.daemon/main/providers"), null, default);
            Assert.Equal(present ? "installed" : "missing", result.Body.GetProperty("installState").GetString());
            Assert.Equal(present ? "node_missing" : "dsh_missing", result.Body.GetProperty("diagnostics")[0].GetString());
        }
    }

    [Fact]
    public async Task PathAndLoginExpiry()
    {
        var fs = new Fake(Platform.Linux, "/login/dsh", "/bin/node", "/first/dsh", "./dsh");
        fs.Vars["HOME"] = "/home/a";
        fs.Vars["PATH"] = ".:/first:/bin";
        var d = new Discovery(fs);
        Assert.Equal("/first/dsh", (await d.Find(default)).Launcher);
        Assert.Equal(0, fs.Calls);
        fs.Vars["PATH"] = ".:/bin";
        Assert.Equal("/login/dsh", (await d.Find(default)).Launcher);
        await d.Find(default);
        Assert.Equal(1, fs.Calls);
        fs.Time += 1800001;
        await d.Find(default);
        fs.Vars["SHELL"] = "/bin/zsh";
        await d.Find(default);
        Assert.Equal(3, fs.Calls);
    }

    [Fact]
    public async Task WindowsNewestAcrossProfilesBeatsCli()
    {
        const string app = @"D:\Roaming\DSH Desktop";
        const string one = app + @"\host-commands\x";
        const string two = app + @"\host-commands\y";
        const string older = one + @"\generations\old";
        const string newer = two + @"\generations\new";
        var fs = new Fake(Platform.Windows, app + @"\cli\bin\dsh.exe", older + @"\bin\dsh.exe", newer + @"\bin\dsh.cmd");
        fs.Vars["APPDATA"] = @"D:\Roaming";
        fs.Dirs[app + @"\host-commands"] = [(one, 2), (two, 1)];
        fs.Dirs[one + @"\generations"] = [(older, 2)];
        fs.Dirs[two + @"\generations"] = [(newer, 3)];
        Assert.Equal(newer + @"\bin\dsh.cmd", (await new Discovery(fs).Find(default)).Launcher);
        Assert.Equal(0, fs.Calls);
    }

    [Theory]
    [InlineData("Windows", @"C:\Home", @"C:\Home\AppData\Roaming\DSH Desktop\cli\bin\dsh.bat")]
    [InlineData("Windows", @"C:\Home", @"C:\Home\AppData\Roaming\npm\dsh.cmd")]
    [InlineData("Mac", "/Users/a", "/Applications/DeepSeek Harness.app/Contents/Resources/runtime/cli/bin/dsh")]
    [InlineData("Mac", "/Users/a", "/Users/a/Applications/DSH Desktop.app/Contents/Resources/app.asar.unpacked/node_modules/@deepseek-ai/dsh/lib/bin.js")]
    [InlineData("Linux", "/home/a", "/home/a/.config/DSH Desktop/cli/bin/dsh")]
    public async Task Desktop(string platform, string home, string path)
    {
        var fs = new Fake(Enum.Parse<Platform>(platform), path);
        fs.Vars["USERPROFILE"] = fs.Vars["HOME"] = home;
        Assert.Equal(path, (await new Discovery(fs).Find(default)).Launcher);
    }
}
