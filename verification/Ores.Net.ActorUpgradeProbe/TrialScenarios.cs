// What an actor keeps of its past while an upgrade is on trial, and how it goes
// back (atto-spec chapter 27, section 3.5). LLVM tests the same situations.
using System.Text.RegularExpressions;

internal static class TrialScenarios
{
    private const string Back = "actor Store went back to its code and state from before the upgrade";
    private static void Same<T>(T actual, T expected, string what) => Scenarios.Same(actual, expected, what);
    private static Task Error(App app, string line) => app.Until("no report: " + line, () => app.Errors.Contains(line));
    private static int Count(App app, string part) => app.Errors.Count(line => line.Contains(part, StringComparison.Ordinal));
    private static void Silent(App app, string part) => Same(Count(app, part), 0, $"reports with '{part}'\n{string.Join('\n', app.Errors)}\nnumber");

    /// <summary>Sends a line and returns what the store prints next.</summary>
    private static async Task<string> Show(App app, string line = "show")
    {
        int from = app.Lines.Length;
        app.Send(line);
        string? Next() => app.Lines.Skip(from).FirstOrDefault(each => Regex.IsMatch(each, "^v[0-9] "));
        await app.Until("the store says nothing", () => Next() is not null);
        return Next()!;
    }
    private static void Send(App app, int times, string line) => app.Send([.. Enumerable.Repeat(line, times)]);
    private static async Task Seven(App app) { Send(app, 7, "add"); await app.Line("v1 none 7 shut added1"); }

    /// <summary>Seven adds, and then this version in place of version 1.</summary>
    private static async Task<(string Image, long Store)> Moved(App app, string path)
    {
        await Seven(app);
        string next = await app.Load(path);
        long store = (await app.Actor("Store")).Id;
        Same(await app.Publish(store, next, 0), "Committed 1", "upgrade");
        return (next, store);
    }

    // A store that fails on its next four messages, of which the newer version reads none,
    // and then has a fifth of them left.
    private static async Task FailsFor(App app, long store, string newer)
    {
        app.Send("fail"); await Error(app, "actor Store restarted after a failure: asked to fail");
        Send(app, 4, "fail");
        app.Send("show"); await app.Queued("Store", 5);
        _ = app.Publish(store, newer, 1);
        while (!(await app.Actor("Store")).Upgrading) { }
    }

    internal static readonly (string Name, string Program, string Trial, Func<App, Func<string, string>, Task> Run)[] Each =
    [
        // The blocks turn "none" into "none+"; the kept state is exactly the old one.
        ("trial: a rollback before any change is exact", "store1", "100,60000", async (app, image) =>
        {
            var (next, store) = await Moved(app, image("store2"));
            Same(await app.Kept("Store"), "1 0", "kept");
            Same(await Show(app), "v2 none+ 70 shut loud1 added1 new 40", "version 2");
            Same(await app.Publish(store, "1", 1), "Committed 2", "rollback");
            Same(await app.Kept("Store"), "- 0", "nothing is kept any more");
            Same(await Show(app), "v1 none 7 shut added1", "version 1");
            await app.Ask("unload " + next);
            Same(await app.Ask("collected " + next), "yes", "nothing of the new version is left");
            await app.Finish();
            Silent(app, "actor Store");
        }),
        ("trial: a rollback carries later changes back", "store1", "100,60000", async (app, image) =>
        {
            var (_, store) = await Moved(app, image("store2"));
            Same(await Show(app, "add13"), "v2 none+ 83 shut loud1 added1 new 41", "version 2");
            Same(await app.Publish(store, "1", 1), "Committed 2", "rollback");
            Same(await app.Kept("Store"), "1 1", "kept until version 1 has proven itself again");
            Same(await Show(app), "v1 none+ 8 shut added1", "version 1");
            // That may have been wrong too, and the operator can still give it up.
            Same(await app.Ask($"restore {store} 2 1"), "Committed 3", "restore");
            Same(await Show(app), "v1 none 7 shut added1", "version 1 again");
            await app.Finish();
            Same(Count(app, Back + ", and 1 later change of its state is lost"), 1, "reports");
        }),
        ("trial: a turn that writes the old values changes nothing", "store1", "100,60000", async (app, image) =>
        {
            app.Send("none"); await app.Line("v1 none 0 open low");
            var (_, store) = await Moved(app, image("store2"));
            await Show(app, "none+"); // that is its label already
            Same(await app.Kept("Store"), "1 0", "kept");
            await Show(app, "nine+");
            Same(await app.Kept("Store"), "1 1", "another text of the same length");
            await app.Finish();
        }),
        ("trial: a wrong migration is undone by a rollback", "store1", "100,60000", async (app, image) =>
        {
            var (_, store) = await Moved(app, image("trial-wrong"));
            app.Send("show"); await app.Line("on_start v2");
            Same(await app.Publish(store, "1", 1), "Committed 2", "rollback");
            Same(await Show(app), "v1 none 7 shut added1", "version 1");
            await app.Finish();
        }),
        // Nobody takes the version back. Then version 1 has to live on its own merits:
        // it fails four times as well, and that is the end.
        ("trial: code that fails for good goes back by itself", "store1", "100,60000", async (app, image) =>
        {
            await Moved(app, image("trial-wrong"));
            Send(app, 4, "show");
            await Error(app, Back + ": bad state");
            string Starts() => string.Join(' ', app.Lines.Where(line => line.StartsWith("on_start", StringComparison.Ordinal)).Select(line => line[9..]));
            await app.Until("version 1 does not start", () => Starts() == "v1 v2 v2 v2 v1");
            Same((await app.Actor("Store")).Generation, 2, "generation");
            Same(await app.Kept("Store"), "- 0", "kept");
            Same(await Show(app, "add"), "v1 none 8 open added1", "version 1");
            Send(app, 4, "fail");
            await Error(app, "actor Store ended after a failure: asked to fail");
            app.Send("end");
            if (await app.Ended() == 0) throw new Failed("the failure was lost");
            Same(Count(app, "went back"), 1, "reports");
        }),
        ("trial: failing code first carries its changes back", "store1", "100,60000", async (app, image) =>
        {
            await Moved(app, image("trial-until73"));
            Send(app, 3, "add"); Send(app, 4, "show");
            await Error(app, "actor Store goes back to its code from before the upgrade: bad state");
            await app.Line("v2 none+ 73 shut loud1 added1 new 43");
            Same(await Show(app), "v1 none+ 7 shut added1", "version 1");
            Same(await app.Kept("Store"), "1 3", "kept");
            await app.Finish();
            Silent(app, "lost");
        }),
        ("trial: changes that cannot be carried back are lost aloud", "store1", "100,60000", async (app, image) =>
        {
            await Moved(app, image("trial-until77"));
            Send(app, 7, "add"); Send(app, 4, "show");
            await Error(app, Back + ", and 7 later changes of its state are lost: bad state");
            await app.Line("v2 none+ 77 shut loud1 added1 new 47");
            Same(await Show(app), "v1 none 7 shut added1", "version 1");
            await app.Finish();
        }),
        // Version 1 is strict here. It gets a count that it cannot run on, and then its own.
        ("trial: a state that was carried back wrongly gives way to the kept one", "store1", "100,60000", async (app, image) =>
        {
            string strict = await app.Load(image("trial-strict")), next = await app.Load(image("trial-wrong-back"));
            long store = (await app.Actor("Store")).Id;
            Same(await app.Publish(store, strict, 0), "Committed 1", "first upgrade");
            Same(await app.Ask($"accept {store} 0"), "StaleGeneration", "accept what it does not run any more");
            Same(await app.Ask($"accept {store} 1"), "Committed", "accept");
            await Seven(app);
            Same(await app.Publish(store, next, 1), "Committed 2", "second upgrade");
            Send(app, 3, "add"); Send(app, 8, "show");
            await Error(app, Back + ", and 3 later changes of its state are lost: bad state");
            await app.Line("v2 none+ 73 shut loud1 added1 new 43");
            Same(await Show(app), "v1 none 7 shut added1", "version 1");
            Same((await app.Actor("Store")).Generation, 4, "generation");
            await app.Finish();
        }),
        ("trial: a start hook that fails goes back", "store1", "100,60000", async (app, image) =>
        {
            await Moved(app, image("trial-bad-start"));
            app.Send("fail");
            await Error(app, Back + ": no start");
            Same(await Show(app), "v1 none 7 shut added1", "version 1");
            await app.Finish();
            Same(Count(app, "actor Store failed to start: no start"), 1, "reports");
        }),
        // What the hook wrote is no change: that start never happened.
        ("trial: a start hook that fails takes its writes along", "store1", "100,60000", async (app, image) =>
        {
            await Moved(app, image("trial-start-writes"));
            Send(app, 1, "add"); await app.Line("v2 none+ 71 shut loud1 added1 new 41");
            app.Send("fail");
            await Error(app, "actor Store goes back to its code from before the upgrade: no start");
            Same(await Show(app), "v1 none+ 7 shut added1", "version 1");
            Same(await app.Kept("Store"), "1 1", "kept");
            await app.Finish();
        }),
        ("trial: a start hook that fails with a task goes back", "store1", "100,60000", async (app, image) =>
        {
            await Moved(app, image("trial-start-waits"));
            app.Send("fail");
            await Error(app, Back + ": no start");
            await app.Line("cleaned up");
            Same(await Show(app), "v1 none 7 shut added1", "version 1");
            await app.Finish();
        }),
        // The version that an operator has chosen meanwhile comes before the earlier one.
        ("trial: failing code makes way for a newer version", "store1", "100,60000", async (app, image) =>
        {
            var (_, store) = await Moved(app, image("trial-slow-start"));
            string newer = await app.Load(image("trial-newer"));
            app.Send("fail"); await Error(app, "actor Store restarted after a failure: asked to fail");
            Same(await app.Publish(store, newer, 1), "Committed 2", "second upgrade");
            Same(await app.Kept("Store"), "1 0", "kept");
            Same(await Show(app), "v3 none+ 70 shut loud1 added1 new 40", "version 3");
            await app.Finish();
            Same(Count(app, "actor Store goes on with the version that was published meanwhile, because its code failed: no start"), 1, "reports");
            Silent(app, "went back");
        }),
        ("trial: failing code makes way for a newer version with other state", "store1", "100,60000", async (app, image) =>
        {
            var (_, store) = await Moved(app, image("trial-slow-start"));
            string newer = await app.Load(image("trial-spoils"));
            app.Send("fail"); await Error(app, "actor Store restarted after a failure: asked to fail");
            Same(await app.Publish(store, newer, 1), "Committed 2", "second upgrade");
            Same(await Show(app), "v3 none+ 7 shut added1", "version 3");
            await app.Finish();
        }),
        ("trial: a newer version that cannot take the state does not stop the way back", "store1", "100,60000", async (app, image) =>
        {
            var (_, store) = await Moved(app, image("trial-slow-start"));
            string newer = await app.Load(image("trial-spoils"));
            Send(app, 7, "add"); await app.Line("v2 none+ 77 shut loud1 added1 new 47");
            app.Send("fail"); await Error(app, "actor Store restarted after a failure: asked to fail");
            string answer = await app.Publish(store, newer, 1);
            if (!answer.StartsWith("MigrationFailed 1", StringComparison.Ordinal)) throw new Failed("second upgrade: " + answer);
            await Error(app, Back + ", and 7 later changes of its state are lost: no start");
            Same(await Show(app), "v1 none 7 shut added1", "version 1");
            await app.Finish();
        }),
        ("trial: a newer version loses only the mail that it cannot read", "store1", "100,60000", async (app, image) =>
        {
            var (_, store) = await Moved(app, image("trial-rests-first"));
            await FailsFor(app, store, await app.Load(image("trial-newer-no-fail")));
            await app.Line("v3 none+ 70 shut loud1 added1 new 40");
            await app.Finish();
            Same(Count(app, "actor Store lost 1 message that its newer code cannot read"), 1, "reports\n" + string.Join('\n', app.Errors) + "\n");
            Same(Count(app, "restarted after a failure"), 3, "restarts");
            Silent(app, "went back");
        }),
        ("trial: a newer version that cannot take the state costs no mail", "store1", "100,60000", async (app, image) =>
        {
            var (_, store) = await Moved(app, image("trial-rests-first"));
            string newer = await app.Load(image("trial-spoils-no-fail"));
            Send(app, 7, "add"); await app.Line("v2 none+ 77 shut loud1 added1 new 47");
            await FailsFor(app, store, newer);
            await Error(app, Back + ", and 7 later changes of its state are lost: asked to fail");
            await app.Line("v1 none 7 shut added1", 2); // the first time was before the upgrade
            await app.Finish();
            Silent(app, "cannot read");
        }),
        ("trial: cleanup runs before failing code goes back", "store1", "100,60000", async (app, image) =>
        {
            await Moved(app, image("trial-cleans"));
            for (int i = 0; i < 4; i++) app.Send("slow", "fail");
            await Error(app, "actor Store goes back to its code from before the upgrade: asked to fail");
            Same(await Show(app), "v1 none+ 11 shut added1", "version 1");
            await app.Finish();
            Same(Count(app, "restarted after a failure"), 3, "restarts");
            Silent(app, "lost");
        }),
        ("trial: without a declared way back the state must be the old one", "store1", "100,60000", async (app, image) =>
        {
            var (_, store) = await Moved(app, image("trial-one-way"));
            Same(await app.Publish(store, "1", 1), "Committed 2", "rollback before a change");
            Same(await Show(app), "v1 none 7 shut added1", "version 1");
            string next = await app.Load(image("trial-one-way"));
            Same(await app.Publish(store, next, 2), "Committed 3", "upgrade");
            Same(await Show(app, "add"), "v2 none+ 71 shut loud1 added1 new 41", "version 2");
            string answer = await app.Publish(store, "1", 3);
            if (!answer.StartsWith("Refused 3 E_UPGRADE_MIGRATE_MISSING", StringComparison.Ordinal)) throw new Failed("rollback after a change: " + answer);
            Same(await app.Ask($"restore {store} 3 1"), "Committed 4", "restore");
            Same(await Show(app), "v1 none 7 shut added1", "version 1 again");
            await app.Finish();
        }),
        ("trial: there is no way back after an accept", "store1", "100,60000", async (app, image) =>
        {
            var (_, store) = await Moved(app, image("trial-one-way"));
            Same(await app.Ask($"accept {store} 1"), "Committed", "accept");
            string answer = await app.Publish(store, "1", 1);
            if (!answer.StartsWith("Refused 1 E_UPGRADE_MIGRATE_MISSING", StringComparison.Ordinal)) throw new Failed("rollback: " + answer);
            Same(await Show(app), "v2 none+ 70 shut loud1 added1 new 40", "version 2");
            await app.Finish();
        }),
        // An operator loses changes only by name: healthy code keeps running otherwise.
        ("trial: an operator must accept a loss", "store1", "100,60000", async (app, image) =>
        {
            var (_, store) = await Moved(app, image("store2"));
            Send(app, 7, "add"); await app.Line("v2 none+ 77 shut loud1 added1 new 47");
            string answer = await app.Publish(store, "1", 1);
            if (!answer.StartsWith("MigrationFailed 1", StringComparison.Ordinal)) throw new Failed("rollback: " + answer);
            Same(await app.Kept("Store"), "1 7", "kept");
            Same(await app.Ask($"restore {store} 1 6"), "Refused 1 E_UPGRADE_NO_WAY_BACK: actor Store has changed its state 7 times since the upgrade", "too few");
            Same(await app.Ask($"restore {store} 0 7"), "StaleGeneration 1", "another generation");
            Same(await Show(app), "v2 none+ 77 shut loud1 added1 new 47", "version 2");
            Same(await app.Ask($"restore {store} 1 7"), "Committed 2", "restore");
            Same(await Show(app), "v1 none 7 shut added1", "version 1");
            Same(await app.Ask($"restore {store} 2 7"), "Refused 2 E_UPGRADE_NO_WAY_BACK: the actor keeps no earlier state", "nothing is left");
            await app.Finish();
            Same(Count(app, Back + ", and 7 later changes of its state are lost"), 1, "reports");
        }),
        ("trial: an upgrade of the code alone keeps a copy", "store1", "100,60000", async (app, image) =>
        {
            var (_, store) = await Moved(app, image("trial-spoils"));
            Same(await app.Kept("Store"), "1 0", "kept");
            Same(await Show(app, "add"), "v3 none -5 open added1", "version 3");
            Same(await app.Ask($"restore {store} 1 1"), "Committed 2", "restore");
            Same(await Show(app), "v1 none 7 shut added1", "version 1");
            await app.Finish();
        }),
        // A second upgrade does not replace what is kept.
        ("trial: two upgrades in a row keep the first state", "store1", "100,60000", async (app, image) =>
        {
            var (_, store) = await Moved(app, image("store2"));
            string newer = await app.Load(image("trial-newer"));
            Same(await app.Publish(store, newer, 1), "Committed 2", "second upgrade");
            Same(await app.Kept("Store"), "1 0", "kept");
            Same(await app.Publish(store, "1", 2), "Committed 3", "rollback");
            Same(await Show(app), "v1 none 7 shut added1", "version 1");
            await app.Finish();
        }),
        ("trial: arrays are kept too", "lists", "100,60000", async (app, image) =>
        {
            app.Send("add", "add"); await app.Line("one 1 2 -11 +20");
            string next = await app.Load(image("trial-lists"));
            long lists = (await app.Actor("Lists")).Id;
            Same(await app.Publish(lists, next, 0), "Committed 1", "upgrade");
            app.Send("add"); await app.Line("two 1 2 3 -111 +20 -30");
            // The text is out before the turn has ended.
            for (int i = 0; await app.Kept("Lists") != "1 1"; i++)
            {
                if (i == 100) throw new Failed("the change of an array does not count");
                await Task.Delay(50);
            }
            Same(await app.Ask($"restore {lists} 1 1"), "Committed 2", "restore");
            app.Send("add"); await app.Line("one 1 2 3 -12 +20 -30");
            await app.Finish();
        }),
        // The first sale waits, so that the others are queued. Four fail.
        ("trial: mail that only failed code reads is lost aloud", "desk", "100,60000", async (app, image) =>
        {
            string next = await app.Load(image("trial-tills"));
            foreach (string type in new[] { "Till", "Desk" }) Same(await app.Publish((await app.Actor(type)).Id, next, 0), "Committed 1", type);
            app.Send("slow sale"); Send(app, 5, "sale");
            await app.Until("the till does not go back", () => Count(app, "actor Till went back to its code and state from before the upgrade") == 1);
            await app.Finish();
            Same(Count(app, "actor Till lost 2 messages that its earlier code cannot read"), 1, "reports\n" + string.Join('\n', app.Errors) + "\n");
        }),
        ("trial: a trial ends after enough receives", "store1", "3,0", async (app, image) =>
        {
            var (_, store) = await Moved(app, image("store2"));
            foreach (string expected in new[] { "1 0", "1 0", "- 0" })
            {
                await Show(app);
                // The store prints through the log, maybe before its own receive has ended.
                if (expected != "1 0") await Task.Delay(200);
                Same(await app.Kept("Store"), expected, "kept");
            }
            Same(await app.Publish(store, "1", 1), "Committed 2", "rollback");
            Same(await Show(app), "v1 none+ 7 shut added1", "version 1");
            await app.Finish();
        }),
        // After its receives nothing else happens to the actor.
        ("trial: a trial ends when its time has passed", "store1", "1,700", async (app, image) =>
        {
            await Moved(app, image("store2"));
            await Show(app);
            Same(await app.Kept("Store"), "1 0", "kept");
            for (int i = 0; await app.Kept("Store") != "- 0"; i++)
            {
                if (i == 100) throw new Failed("the trial does not end");
                await Task.Delay(50);
            }
            await app.Finish();
        }),
        ("trial: nothing is kept without a trial", "store1", "0,0", async (app, image) =>
        {
            var (_, store) = await Moved(app, image("store2"));
            Same(await app.Kept("Store"), "- 0", "kept");
            Same(await app.Publish(store, "1", 1), "Committed 2", "rollback");
            Same(await Show(app), "v1 none+ 7 shut added1", "version 1");
            await app.Finish();
        }),
    ];

    private static async Task Stage(Operator app, string version, string cohort = "Store") => await app.Stage(0, version, cohort);

    /// <summary>The same through `atto-deploy`.</summary>
    internal static readonly (string Name, string Program, Func<Operator, Task> Run)[] Deploys =
    [
        ("trial: a wrong migration is undone by a canary", "store1", async app =>
        {
            await Seven(app.App);
            await Stage(app, "trial-wrong");
            Task canary = app.Deploy(1, "canary", "Store", "--steps", "100", "--samples", "1000", "--step-timeout", "60");
            await app.Until("the store does not change", async () => (await app.App.Actor("Store")).Generation == 1);
            app.App.Send("show");
            await canary;
            await app.Until("the store does not go back", async () => (await app.App.Actor("Store")).Generation == 2);
            Same(await Show(app.App), "v1 none 7 shut added1", "version 1");
            await app.App.Finish();
        }),
        // Its way back fails for a total of 77, so a canary that failed has only the kept state.
        ("trial: a failed canary gives up changes", "store1", async app =>
        {
            await Seven(app.App);
            await Stage(app, "trial-until77");
            Task canary = app.Deploy(1, "canary", "Store", "--steps", "100", "--samples", "1000", "--step-timeout", "60");
            await app.Until("the store does not change", async () => (await app.App.Actor("Store")).Generation == 1);
            Send(app.App, 7, "add"); app.App.Send("show");
            await canary;
            await Error(app.App, Back + ", and 7 later changes of its state are lost");
            Same(await Show(app.App), "v1 none 7 shut added1", "version 1");
            await app.App.Finish();
        }),
        ("trial: a promotion ends it", "store1", async app =>
        {
            await Seven(app.App);
            await Stage(app, "store2");
            await app.Traffic(0, "100", "Store");
            await app.Until("the store does not change", async () => await app.App.Kept("Store") == "1 0");
            await app.Deploy(0, "promote", "Store");
            Same(await app.App.Kept("Store"), "- 0", "kept");
            await app.App.Finish();
        }),
        ("trial: all actors get their state from before", "crew", async app =>
        {
            await app.Work();
            await app.Stage(0, "crew-one-way");
            Same((await app.Ask("inspect")).Get("restore"), "1", "restore is offered");
            await app.Traffic(0, "100");
            Same(await app.Work(), string.Join(' ', Enumerable.Repeat("v2", 8)), "version 2");
            await app.Worker(1, "rollback"); // there is no way back for what they have now
            await app.Worker(1, "rollback", "--lose-changes", "0");
            Same((await app.Inspect())["on_candidate"], "8", "none has moved");
            int before = app.App.Lines.Length;
            await app.Worker(0, "rollback", "--lose-changes", "1");
            await app.Until("they do not go back", async () => (await app.Inspect())["draining"] == "0");
            app.App.Send("all");
            // They did two jobs before, and the second one is undone.
            string[] Done() => [.. app.App.Lines.Skip(before).Where(line => line.StartsWith("v1 worker ", StringComparison.Ordinal))];
            await app.Until("no work", () => Task.FromResult(Done().Length == 8));
            Same(Done().All(line => line.EndsWith(" job 2", StringComparison.Ordinal)), true, string.Join('|', Done()));
            Same(app.App.Errors.Count(line => line == "actor Worker went back to its code and state from before the upgrade, and 1 later change of its state is lost"), 8, "reports");
            var cohort = await app.Inspect();
            Same((cohort["candidate_bps"], cohort["candidate"]), ("0", app.Digests("crew-one-way")), "it is still staged");
            await app.Worker(0, "abort");
            await app.App.Finish();
        }),
        // One that started on the new version has nothing from before.
        ("trial: an actor without an earlier state decides for all", "crew", async app =>
        {
            await app.Work();
            await app.Stage(0, "crew-one-way");
            await app.Traffic(0, "100");
            await app.Work();
            app.App.Send("new"); await app.App.Line("v2 worker 8 job 1");
            await app.Worker(1, "rollback", "--lose-changes", "9");
            Same((await app.Inspect())["on_candidate"], "9", "none has moved");
            await app.App.Finish();
        }),
        ("trial: a restore is done once", "crew", async app =>
        {
            await app.Stage(0, "crew-state");
            await app.Traffic(0, "100");
            await app.Work();
            string epoch = (await app.Inspect())["epoch"];
            var (space, sequence) = await app.Issue("Worker");
            foreach (string bad in new[] { "", "-1", "1x" }) Same((await app.Ask("restore", "Worker", space, sequence, epoch, bad)).Status, "INVALID_ARGUMENT", "changes: " + bad);
            foreach (string replayed in new[] { "0", "1" })
            {
                Reply reply = await app.Ask("restore", "Worker", space, sequence, epoch, "1");
                Same((reply.Status, reply.Get("replayed"), reply.Get("restored"), reply.Get("carried"), reply.Get("moved_to_stable")), ("OK", replayed, "8", "0", "8"), "the same request");
            }
            Same((await app.Ask("restore", "Worker", space, sequence, epoch, "2")).Status, "OPERATION_CONFLICT", "another number with the same ID");
            await app.Until("they do not go back", async () => (await app.Inspect())["draining"] == "0");
            await app.App.Finish();
        }),
    ];
}
