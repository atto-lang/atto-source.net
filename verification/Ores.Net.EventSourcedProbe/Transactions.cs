// Runs transactions over several accounts for ci/event-sourced-transactions.mjs.
//   host open                           opens the store in each line of its input, and prints "ok" or why not
//   host stuck DATABASE,...             opens three accounts, and stops for good in the middle of a transfer
//   host idle DATABASE,...              opens no account, and ends with its input
//   host steps DATABASE VECTORS         does the steps of transaction-vectors-v1.json
//   host move DATABASE ACCOUNTS RUN     opens the accounts, and prints "open ACCOUNT BALANCE" for each.
//                                       Then it moves money between them until it is killed, and prints
//                                       "ack t-RUN-NUMBER-FROM-TO-AMOUNT STATUS"
using System.Text.Json;
using Ores.Net.Runtime;
using Ores.Net.Runtime.EventSourcing;
using static Atto.Generated.EventSourced_BankAccount;
using Bank = Ores.Net.Runtime.EventSourcing.EventSourcedAsyncActorV1<
    Atto.Generated.EventSourced_BankAccount.Account, Atto.Generated.EventSourced_BankAccount.AccountCommand>;

if (args[0] == "open")
{
    Console.WriteLine("ready");
    while (Console.ReadLine() is { } file)
    {
        try
        {
            using var opened = Open(file);
            Console.WriteLine("ok");
        }
        catch (EventSourcedExceptionV1 error) { Console.WriteLine(error.Code); }
    }
    return 0;
}

await using var runtime = new ActorRuntime(new() { Dispatcher = new() { SharedWorkers = 2, PrivateWorkers = 1, UntrustedWorkers = 1 } });
using var store = Open(args[1]);
await using var service = new EventSourcedServiceV1(runtime, store);
switch (args[0])
{
    case "steps": await StepsAsync(args[2]); return 0;
    case "move": await MoveAsync(int.Parse(args[2]), args[3]); return 0;
    case "stuck": await StuckAsync(); return 1;
    case "idle": Console.WriteLine("ready"); Console.ReadLine(); return 0;
    default: return 64;
}

static EventSourcedStoreV1 Open(string files) =>
    files.Contains(',') ? EventSourcedStoreV1.OpenSeveral(files.Split(','), "tenant-a") : new EventSourcedStoreV1(files, "tenant-a");

async Task StuckAsync()
{
    var accounts = await Task.WhenAll(Enumerable.Range(0, 3).Select(i => OpenAsync(service, $"account-{i}")));
    foreach (var account in accounts)
        if ((await account.SubmitAsync("first", new AccountCommand.Deposit { amount = 1000 })).Status != EventSourcedStatusV1.Committed) throw new InvalidOperationException("first");
    Test.Hold("after-prepare"); // The library says when it is there.
    await service.CommitAsync("stuck", [accounts[0].Command(new AccountCommand.Withdraw { amount = 2 }), .. accounts.Skip(1).Select(account => account.Command(new AccountCommand.Deposit { amount = 1 }))]);
}

async Task StepsAsync(string file)
{
    using var vectors = JsonDocument.Parse(await File.ReadAllBytesAsync(file));
    Bank[] accounts = [];
    foreach (var step in vectors.RootElement.GetProperty("steps").EnumerateArray())
    {
        if (step.TryGetProperty("take", out var keys))
        {
            foreach (var account in accounts) await account.DisposeAsync();
            accounts = await Task.WhenAll(keys.EnumerateArray().Select(key => OpenAsync(service, key.GetString()!)));
            continue;
        }
        var operation = step.GetProperty("operation").GetString()!;
        var commands = step.GetProperty("commands").EnumerateArray()
            .Select(command => (Account: accounts[command[0].GetInt32()], Value: Atto.Generated.EventSourced_BankAccount.Program.Command.Decode(Convert.FromHexString(command[1].GetString()!)))).ToArray();
        var status = step.TryGetProperty("alone", out _)
            ? (await commands[0].Account.SubmitAsync(operation, commands[0].Value)).Status
            : (await service.CommitAsync(operation, [.. commands.Select(command => command.Account.Command(command.Value))])).Status;
        var expected = step.GetProperty("status").GetString()!;
        if (!status.ToString().Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"{operation}: {status}, not {expected}");
    }
}

async Task MoveAsync(int count, string run)
{
    var accounts = await Task.WhenAll(Enumerable.Range(0, count).Select(i => OpenAsync(service, $"account-{i}")));
    for (var i = 0; i < count; i++)
    {
        await accounts[i].SubmitAsync("open", new AccountCommand.Open { owner = $"account-{i}" });
        await accounts[i].SubmitAsync("first", new AccountCommand.Deposit { amount = 1000 });
        Console.WriteLine($"open {i} {accounts[i].State.balance}");
    }
    var last = 0;
    await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
    {
        while (true)
        {
            var (from, to) = (Random.Shared.Next(count), Random.Shared.Next(count - 1));
            if (to >= from) to++;
            // Some of these are refused.
            var amount = Random.Shared.Next(1, 600);
            var operation = $"t-{run}-{Interlocked.Increment(ref last)}-{from}-{to}-{amount}";
            var reply = await service.CommitAsync(operation,
                accounts[to].Command(new AccountCommand.Deposit { amount = amount }), accounts[from].Command(new AccountCommand.Withdraw { amount = amount }));
            if (reply.Status is not (EventSourcedStatusV1.Committed or EventSourcedStatusV1.Refused) || reply.Replies.Count != 2 || reply.Replies.Any(one => one.Duplicate))
                throw new InvalidOperationException($"{operation}: {reply}");
            Console.WriteLine($"ack {operation} {reply.Status}");
        }
    }));
}

internal static partial class Test
{
    /// <summary>Only in the library for tests.</summary>
    [System.Runtime.InteropServices.LibraryImport("atto_event_sourced", EntryPoint = "atto_event_sourced_test_hold", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf8)]
    internal static partial void Hold(string when);
}
