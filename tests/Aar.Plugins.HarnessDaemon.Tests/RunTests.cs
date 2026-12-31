using System.Text.Json;
using Harness;

public class RunTests
{
    readonly Run run = new("caller", new("peer", "session", "key", "input"));
    ValueTask Send(string type, string? id = null) =>
        run.WriteAsync(JsonSerializer.SerializeToElement(new { type, runId = id ?? run.Id }), default);

    [Fact]
    public async Task PollReturnsOnlyNewFramesAndFirstTerminalWins()
    {
        await Send("started");
        var pending = run.Poll(1, 1500, default);
        Assert.False(pending.IsCompleted);
        await Send("completed");
        await Send("delta");
        run.Cancel("late");
        Assert.Equal("completed", (await pending).GetProperty("status").GetString());
        Assert.Single((await pending).GetProperty("frames").EnumerateArray());
        Assert.Empty((await run.Poll(2, 1500, default)).GetProperty("frames").EnumerateArray());
    }

    [Fact]
    public async Task RejectForeignRun()
    {
        await Assert.ThrowsAsync<JsonException>(() => Send("completed", "someone-else").AsTask());
        Assert.False(run.Terminal);
    }
}
