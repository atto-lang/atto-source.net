namespace Ores.Net.Runtime.Deploy;

/// <summary>
/// `upgrade_restore` of atto-common-source, stdlib/core/deploy_upgrade.atto: what one
/// actor does when all actors of its type get their state from before an upgrade back
/// (atto-spec chapter 27, rule 23). upgrade-restore-vectors-v1.txt is normative.
/// </summary>
public static class AttoUpgradeRestoreV1
{
    public const int Stay = 0, Exact = 1, Carry = 2, Refuse = 3, Busy = 4;

    /// <param name="kept">It has a state from before.</param>
    /// <param name="changes">How often it has changed its state since.</param>
    /// <param name="lose">How many changes the operator gives up.</param>
    /// <param name="switching">It is changing its code, and the host cannot redirect it.</param>
    /// <param name="onStable">It runs the version that it would go back to.</param>
    /// <param name="canReturn">Its present state can be carried back.</param>
    /// <returns>If it is <see cref="Refuse"/> or <see cref="Busy"/> for one actor, none goes back.</returns>
    public static int Decide(bool kept, long changes, long lose, bool switching, bool onStable, bool canReturn)
    {
        if (changes < 0 || lose < 0) return Refuse;
        if (switching) return Busy;
        if (kept && (changes > 0 || !onStable)) return changes <= lose ? Exact : Refuse;
        if (onStable) return Stay;
        return canReturn ? Carry : Refuse;
    }
}
