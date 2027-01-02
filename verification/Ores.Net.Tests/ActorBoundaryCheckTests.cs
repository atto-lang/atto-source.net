using Ores.Net.Runtime.Http;

/// <summary>The check of actors itself (docs/ACTOR_BOUNDARY_CHECK_V1.md): lives that the
/// shared table allows, and steps that it does not. `ci/test-general-actor-upgrade.sh`
/// runs live actors with it.</summary>
internal static class ActorBoundaryCheckTests
{
    private static int s_stopped;

    private static AttoActorBoundaryCheckV1 Serving()
    {
        var actor = new AttoActorBoundaryCheckV1("test", _ => ++s_stopped);
        actor.Spawn(false);
        actor.Started();
        return actor;
    }

    private static void Refused(string what, Action step)
    {
        int before = s_stopped;
        try { step(); }
        catch (InvalidOperationException failure) when (failure.Message.Contains("`" + what + "` cannot happen here", StringComparison.Ordinal) && s_stopped == before + 1)
        {
            return;
        }
        throw new InvalidOperationException("the check did not refuse " + what);
    }

    internal static void Run()
    {
        var ordinary = Serving();
        ordinary.Mail(2);
        ordinary.Suspend();
        ordinary.Mail(2); // another receive while the first one waits
        ordinary.Ended();
        ordinary.Ended();
        ordinary.Stop();
        ordinary.Shut();
        ordinary.Over(false);
        new AttoActorBoundaryCheckV1("reserved").Over(false);

        var restarts = Serving();
        restarts.Mail(1);
        restarts.Failed();
        restarts.Stop();
        restarts.Restarted(stopping: true); // `stop!` does not prevent it
        restarts.Failed(); // the start fails too
        restarts.Restarted(stopping: false);
        restarts.Started();
        restarts.Over(failed: true);

        var upgrades = Serving();
        upgrades.Mail(1);
        upgrades.Route(due: false); // mail for the present code is left
        upgrades.Route(due: true);
        upgrades.Suspend();
        upgrades.Late(cancel: true);
        upgrades.Ended();
        upgrades.Switched(true);
        upgrades.Mail(1);
        upgrades.Route(due: true);
        upgrades.Late(cancel: false);
        upgrades.Ended();
        upgrades.Route(due: true);
        upgrades.Switched(false);
        upgrades.Route(due: true);
        upgrades.Route(due: false);
        upgrades.Shut();
        upgrades.Over(false);

        if (s_stopped != 0) throw new InvalidOperationException("the check refused an allowed life");

        var early = new AttoActorBoundaryCheckV1("test", _ => ++s_stopped);
        early.Spawn(false);
        Refused("a message was taken", () => early.Mail(1));
        Refused("Child.InitOk", Serving().Started);
        var two = Serving();
        two.Mail(1);
        Refused("a message was taken", () => two.Mail(1));
        var full = Serving();
        full.Mail(1);
        full.Suspend();
        Refused("a message was taken", () => full.Mail(1));
        Refused("Child.SwitchOk", () => Serving().Switched(true));
        var frozen = Serving();
        frozen.Route(due: true);
        Refused("a message was taken", () => frozen.Mail(1));
        var given = Serving();
        given.Shut();
        given.Failed();
        Refused("Slot.BackoffElapsed", () => given.Restarted(false));
        var gone = Serving();
        gone.Shut();
        gone.Over(false);
        Refused("Child.Panic", gone.Failed);
        Console.WriteLine($"PASS ActorBoundaryCheckTests refused={s_stopped}");
    }
}
