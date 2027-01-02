// Upgrades of an actor whose receive can wait before it answers a request. Every caller
// gets one outcome, whichever version handles its request. LLVM tests the same situations.
internal static class RequestScenarios
{
    private static void Same<T>(T actual, T expected, string what) => Scenarios.Same(actual, expected, what);
    private static async Task Ask(App app, string number, string outcome)
    {
        int times = app.Lines.Count(line => line == $"{number} {outcome}");
        app.Send(number);
        await app.Line($"{number} {outcome}", times + 1);
    }

    internal static readonly (string Name, string Program, Func<App, Func<string, string>, Task> Run)[] Each =
    [
        ("an upgrade while a request waits for its answer", "teller", async (app, image) =>
        {
            await Ask(app, "1", "gives 1");
            string next = await app.Load(image("teller-next"));
            long teller = (await app.Actor("Teller")).Id;
            app.Send("9"); await app.Line("waits");
            app.Send("2", "1");
            await app.Queued("Teller", 2);
            // The receive that waits ends on the old code. The requests behind it get the new code,
            // whose answers the callers read although their own program was compiled before it.
            Same(await app.Publish(teller, next, 0), "Committed 1", "upgrade");
            await app.Line("9 gives 10");
            await app.Until("two more answers", () => app.Lines.Count(line => line.Contains(" gives ", StringComparison.Ordinal)) == 4);
            Same(string.Join(' ', app.Lines[^2..].Select(line => line.Split(' ')[2]).Order()), "1012 1013", "answers of the new code");
            Same(await app.Publish(teller, "1", 1), "Committed 2", "back");
            await Ask(app, "2", "gives 15");
            await app.Finish();
            Same(app.Errors.Length, 0, "reports");
        }),
        ("a request that fails after an upgrade", "teller", async (app, image) =>
        {
            string next = await app.Load(image("teller-next"));
            Same(await app.Publish((await app.Actor("Teller")).Id, next, 0), "Committed 1", "upgrade");
            await Ask(app, "13", "has no answer");
            await Ask(app, "2", "gives 1002");
            await app.Finish();
            Same(string.Join('|', app.Errors), "actor Teller restarted after a failure: refused", "reports");
        }),
        ("another type of answer is refused", "teller", async (app, image) =>
        {
            string other = await app.Load(image("teller-other"));
            Same(await app.Publish((await app.Actor("Teller")).Id, other, 0),
                "Refused 0 E_UPGRADE_SEAM_INCOMPATIBLE: actor Teller: Put is answered with another type", "upgrade");
            await Ask(app, "1", "gives 1");
            await app.Finish();
        }),
        ("the caller of a receive that is cancelled for an upgrade", "teller", async (app, image) =>
        {
            string next = await app.Load(image("teller-next"));
            app.Send("99"); await app.Line("waits");
            Same(await app.Publish((await app.Actor("Teller")).Id, next, 0, 200, cancel: true), "Committed 1", "upgrade");
            await app.Line("99 has no answer");
            await Ask(app, "2", "gives 1002");
            await app.Finish();
            Same(string.Join('|', app.Errors), DrainScenarios.Late("Teller", 1, 0), "reports");
        }),
    ];
}
