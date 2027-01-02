// Runs transactions over several accounts for ci/event-sourced-transactions.mjs.
//   host open                           opens the store in each line of its input, and prints "ok" or why not
//   host stuck DATABASE,...             opens three accounts, and stops for good in the middle of a transfer
//   host idle DATABASE,...              opens no account, and ends with its input
//   host steps DATABASE VECTORS         does the steps of transaction-vectors-v1.json
//   host move DATABASE ACCOUNTS RUN     opens the accounts, and prints "open ACCOUNT BALANCE" for each.
//                                       Then it moves money between them until it is killed, and prints
//                                       "ack t-RUN-NUMBER-FROM-TO-AMOUNT STATUS"
//   host transfers --journal DIRECTORY --journal ...   does what transfers.atto of atto-source.llvm does
//   host waits --journal DIRECTORY --journal ...       does what waits.atto there does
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

// The event log's own tests start these two, and expect this code without a journal.
var journals = args.Zip(args.Skip(1)).Where(pair => pair.First == "--journal").Select(pair => pair.Second).ToArray();
if (args[0] is "transfers" or "waits")
{
    if (journals.Length == 0) return 1;
    // For those tests, a program that crashes looks like one that was killed.
    AppDomain.CurrentDomain.UnhandledException += (_, error) =>
    {
        Console.Error.WriteLine(error.ExceptionObject);
        Environment.Exit(3);
    };
}

await using var runtime = new ActorRuntime(new() { Dispatcher = new() { SharedWorkers = 2, PrivateWorkers = 1, UntrustedWorkers = 1 } });
using var store = journals.Length switch { 0 => Open(args[1]), 1 => EventSourcedStoreV1.OpenNodes(journals[0]), _ => EventSourcedStoreV1.OpenSeveralNodes(journals) };
await using var service = new EventSourcedServiceV1(runtime, store);
switch (args[0])
{
    case "steps": await StepsAsync(args[2]); return 0;
    case "move": await MoveAsync(int.Parse(args[2]), args[3]); return 0;
    case "transfers": await TransfersAsync(); return 0;
    case "waits":
        Console.WriteLine(await DoAsync([], "open", ("watcher", new AccountCommand.Open { owner = "Watcher" })) == "committed" ? "ready" : "not open");
        await Task.Delay(TimeSpan.FromSeconds(30));
        return 0;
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

async Task TransfersAsync()
{
    Dictionary<string, Bank> open = [];
    for (var i = 0; i < 4; i++)
    {
        Console.WriteLine($"open {i} {await DoAsync(open, "open", ($"account-{i}", new AccountCommand.Open { owner = $"Zoë {i}" }))}");
        Console.WriteLine($"first {i} {await DoAsync(open, "first", ($"account-{i}", new AccountCommand.Deposit { amount = 100 }))}");
    }
    for (var i = 0; i < 40; i++)
    {
        var (from, amount) = (i % 4, i * 37 % 90 + 1);
        var to = (from + 1 + i % 3) % 4;
        Console.WriteLine($"transfer {i} {await DoAsync(open, $"transfer-{i}",
            ($"account-{from}", new AccountCommand.Withdraw { amount = amount }), ($"account-{to}", new AccountCommand.Deposit { amount = amount }))}");
    }
}

// Repeats a command until it is known what it did. An account that has stopped is opened again.
async Task<string> DoAsync(Dictionary<string, Bank> open, string operation, params (string Account, AccountCommand Command)[] commands)
{
    while (true)
    {
        foreach (var (account, _) in commands)
            if (!open.ContainsKey(account))
                try { open[account] = await OpenAsync(service, account); }
                catch (EventSourcedExceptionV1 error) { Console.Error.WriteLine($"{operation}: {account}: {error.Code}"); }
        if (commands.All(one => open.ContainsKey(one.Account)))
        {
            var (status, part, detail) = (default(EventSourcedStatusV1), 0, "");
            if (commands.Length == 1)
            {
                var reply = await open[commands[0].Account].SubmitAsync(operation, commands[0].Command);
                (status, detail) = (reply.Status, reply.Detail);
            }
            else
            {
                var reply = await service.CommitAsync(operation, [.. commands.Select(one => open[one.Account].Command(one.Command))]);
                (status, part, detail) = (reply.Status, reply.Part ?? 0, reply.Detail);
            }
            switch (status)
            {
                case EventSourcedStatusV1.Committed: return "committed";
                case EventSourcedStatusV1.Refused: return $"refused {part} {detail}";
                case EventSourcedStatusV1.Conflict or EventSourcedStatusV1.Fault: throw new InvalidOperationException($"{operation}: {status} {detail}");
            }
            Console.Error.WriteLine($"{operation}: {status} {detail}");
        }
        foreach (var (account, _) in commands)
            if (open.Remove(account, out var old)) await old.DisposeAsync();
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
