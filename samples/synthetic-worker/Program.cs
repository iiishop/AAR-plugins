using System.Text.Json;

using var input = Console.OpenStandardInput();
using var reader = new StreamReader(input);
var request = JsonDocument.Parse(await reader.ReadLineAsync() ?? "{}").RootElement;
var scenario = request.GetProperty("scenario").GetString();
var text = request.GetProperty("input").GetString();
var provider = request.GetProperty("provider").GetString();
// EOF when the host disappears, including an ungraceful shutdown.
_ = Task.Run(async () => { await reader.ReadLineAsync(); Environment.Exit(2); });
var isolated = Environment.GetEnvironmentVariables().Keys.Cast<string>().All(name =>
    !name.Equals("AAR_ADMIN_TOKEN", StringComparison.OrdinalIgnoreCase) &&
    !name.EndsWith("_TOKEN", StringComparison.OrdinalIgnoreCase) &&
    !name.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase) &&
    !name.Contains("SECRET", StringComparison.OrdinalIgnoreCase));
if (!isolated) return 3;
void Send(string type, string? text = null) =>
    Console.WriteLine(JsonSerializer.Serialize(new { type, text }));
Send("status", "environment_clean");
if (scenario == "crash") return 7;
Send("delta", provider + " · ");
await Task.Delay(scenario == "slow" ? 60000 : 180);
Send("delta", text);
await Task.Delay(100);
Send("completed");
if (scenario == "late")
{
    await Task.Delay(50);
    Send("delta", "LATE");
}
return 0;
