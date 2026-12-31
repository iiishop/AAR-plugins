using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;

var pin = JsonDocument.Parse(File.ReadAllText("sdk-version.json")).RootElement;
string Read(string key) => pin.GetProperty(key).GetString()!;
string? Env(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } s ? Path.GetFullPath(s) : null;
var version = Read("sdkVersion");
var sha = Read("aarRef");
var feed = Env("AAR_SDK_FEED");
var repo = Env("AAR_REPO_DIR");
Directory.CreateDirectory(".aar");
File.WriteAllText(".aar/Directory.Build.props", "<Project />");
if (repo == null && (feed == null || args.Contains("--host")))
{
    repo = Path.GetFullPath(".aar/" + sha);
    if (!Directory.Exists(Path.Combine(repo, ".git")))
        Run("git", "init", repo);
    if (!File.Exists(Path.Combine(repo, "backend/AAR.slnx")))
    {
        Run("git", "-C", repo, "fetch", "--depth=1", Read("aarRepo"), sha);
        Run("git", "-C", repo, "checkout", "--detach", sha);
    }
}
if (repo != null && (feed == null || args.Contains("--host")) && Run("git", "-C", repo, "rev-parse", "HEAD") != sha)
    throw new InvalidOperationException("Expected AAR checkout at " + sha);
string[] packages = ["Aar.Contracts", "Aar.PluginSdk"];
if (feed == null)
{
    feed = Path.GetFullPath(".aar/feed/" + sha);
    foreach (var package in packages)
        Run("dotnet", "pack", Path.Combine(repo!, "backend/src", package), "-c", "Release", "-o", feed);
}
foreach (var package in packages)
    if (!File.Exists(Path.Combine(feed, $"{package}.{version}.nupkg")))
        throw new InvalidOperationException($"Missing {package} {version} in local feed");
new XElement("Project", new XElement("PropertyGroup",
    new XElement("AarFeed", feed), new XElement("AarRepo", repo),
    new XElement("AarFramework", Read("targetFramework")), new XElement("AarSdkVersion", version))).Save(".aar/sdk.props");

static string Run(string command, params string[] args)
{
    var info = new ProcessStartInfo(command) { RedirectStandardOutput = true };
    foreach (var arg in args) info.ArgumentList.Add(arg);
    using var process = Process.Start(info)!;
    var output = process.StandardOutput.ReadToEnd().Trim();
    process.WaitForExit();
    Console.WriteLine(output);
    if (process.ExitCode != 0) throw new InvalidOperationException(command + " failed");
    return output;
}
