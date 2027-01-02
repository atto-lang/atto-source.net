using Ores.Net.Runtime;
using Ores.Net.Runtime.Http;

internal static class SourceHttpShutdownProbe
{
    private enum Stop { Drain, Expire, Dispose }
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    internal static async Task Run()
    {
        foreach (Stop mode in Enum.GetValues<Stop>())
            await SourceHttpEnvironment.RunAsync(() => AfterResponse(mode)).WaitAsync(Limit);
        Console.WriteLine("ATTO_NET_SOURCE_HTTP_SHUTDOWN_GRACE_PASS");
    }

    private static async Task AfterResponse(Stop mode)
    {
        await using var server = SourceHttpEnvironment.Listen("127.0.0.1", 0, 8, 1024, 30000);
        foreach (long invalid in new[] { -1L, long.MaxValue })
        {
            try
            {
                await server.ShutdownAsync(invalid);
                throw new Exception("invalid shutdown grace accepted");
            }
            catch (ArgumentOutOfRangeException) { }
        }

        var responded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reported = 0;
        var handler = new SourceHttpHandler(new ActorHttpEndpoint(ActorKind.Shared, (context, exchange) =>
        {
            var mail = new SourceHttpMail(context, exchange);
            mail.BeginLogicalReceive(async () =>
            {
                var request = mail.Claim();
                await mail.Await(request.Respond(200, "text/plain", "ok"));
                responded.SetResult();
                await mail.Await(resume.Task);
                Interlocked.Increment(ref reported);
            });
        }) { SourceGeneralAsync = true }).Pooled(1);
        using var client = new HttpClient { Timeout = Limit };
        Task<string> reply = client.GetStringAsync($"http://127.0.0.1:{server.Port}/profile");
        try
        {
            handler.Dispatch(await server.AcceptAsync().WaitAsync(Limit));
            await responded.Task.WaitAsync(Limit);
            if (await reply != "ok") throw new Exception("unexpected pooled response");
            // Keep an incomplete HTTP request open. It has no actor and
            // should retire immediately, even while a pooled turn drains.
            using var idle = new System.Net.Sockets.TcpClient();
            await idle.ConnectAsync(System.Net.IPAddress.Loopback, checked((int)server.Port));
            await idle.GetStream().WriteAsync("GET /partial HTTP/1.1\r\n"u8.ToArray());
            while (server.Accepted < 2) await SourceHttpEnvironment.SleepAsync(1);
            Task stopping = server.ShutdownAsync(mode == Stop.Expire ? 100 : 5000);
            if (!ReferenceEquals(stopping, server.ShutdownAsync(0)))
                throw new Exception("second shutdown did not join the first drain");
            if (mode == Stop.Expire)
            {
                try
                {
                    await stopping;
                    throw new Exception("shutdown reported success with a suspended actor");
                }
                catch (TimeoutException) { }
                if (!ReferenceEquals(stopping, server.ShutdownAsync(5000)))
                    throw new Exception("shutdown retry lost the timeout receipt");
                await server.DisposeAsync();
            }
            else if (mode == Stop.Dispose)
            {
                await server.DisposeAsync();
                try
                {
                    await stopping;
                    throw new Exception("forced disposal certified a graceful drain");
                }
                catch (OperationCanceledException) { }
            }
            else
            {
                if (stopping.IsCompleted) throw new Exception("response was mistaken for actor retirement");
                resume.SetResult();
                await stopping;
            }
            if (reported != (mode == Stop.Drain ? 1 : 0) || server.Active != 0 || server.Completed != 2)
                throw new Exception($"retirement after response: reports={reported}, active={server.Active}, completed={server.Completed}");
        }
        finally { resume.TrySetResult(); }
    }
}
