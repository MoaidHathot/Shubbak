using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Shubbak.Ipc.Tests;

public sealed class ReceiveCompatibilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LargeRepliesAreNotLimitedLikeRequests(bool subscribed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string payload = new('x', IpcProtocol.MaxMessageBytes + 42);
        await using var server = new IpcServer { PipeName = $"large-reply-{Guid.NewGuid():N}" };
        server.Start(r => Task.FromResult(new IpcResponse(r.Id, true, r.Method == "big" ? payload : "small")));
        await using var client = new IpcClient { PipeName = server.PipeName };
        await client.ConnectAsync(TimeSpan.FromSeconds(5), limit.Token);
        if (subscribed) await client.BeginSubscriptionAsync("*", limit.Token);
        Assert.Equal(payload, (await client.SendAsync("big", token: limit.Token)).Data);
        Assert.Equal("small", (await client.SendAsync("small", token: limit.Token)).Data);
    }

    [Theory]
    [InlineData(65001)]
    [InlineData(1200)]
    [InlineData(1201)]
    [InlineData(12000)]
    [InlineData(12001)]
    public async Task LegacyReplyEncodingsAndCarriageReturnTerminators(int codePage)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        string pipe = $"legacy-reply-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Task accept = server.WaitForConnectionAsync(limit.Token);
        await using var client = new IpcClient { PipeName = pipe };
        await client.ConnectAsync(TimeSpan.FromSeconds(5), limit.Token);
        await accept;
        Task<IpcResponse> pending = client.SendAsync("ping", token: limit.Token);
        using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
        var request = JsonSerializer.Deserialize((await reader.ReadLineAsync(limit.Token))!, IpcJsonContext.Default.IpcRequest)!;
        Encoding encoding = Encoding.GetEncoding(codePage);
        string lines = "bad json\r" + $$"""{"id":{{request.Id}},"ok":true,"data":"نافذة🙂"}""" + "\r\n";
        byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(lines)];
        await server.WriteAsync(bytes, limit.Token);
        Assert.Equal("نافذة🙂", (await pending.WaitAsync(limit.Token)).Data);
    }
}
