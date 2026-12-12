using System;
using System.Collections.Generic;
using System.Linq;
using RealisticBases.Planning;

internal static class P5EncounterArchiveTests
{
    // Live test RBG07: the next settlement of a faction took residents another
    // settlement had just archived.
    public static void ResidentHold()
    {
        const int archived = 120000;
        Check(P5ResidentHold.Held(archived, archived, 7));
        Check(P5ResidentHold.Held(archived, archived + P5ResidentHold.Ticks - 1, 7));
        Check(!P5ResidentHold.Held(archived, archived + P5ResidentHold.Ticks, 7));
        // The last resident an archive lists stays, however long ago.
        Check(P5ResidentHold.Held(archived, archived + 10 * P5ResidentHold.Ticks, 1));
        // No archive, nothing held.
        Check(!P5ResidentHold.Held(-1, archived, 7));
    }

    // The 2026-10-13 live failure: same-tick re-entry substituted residents and
    // native generation added personal meals (46 -> 57 -> 52).
    public static void Roster()
    {
        var world = new Dictionary<int, P5ResidentStatus>
        {
            [94775] = new P5ResidentStatus(true, false, true, false),
            [94786] = new P5ResidentStatus(true, true, true, false),     // killed
            [94798] = new P5ResidentStatus(true, false, true, true),     // captured by the player
            [94807] = new P5ResidentStatus(true, false, false, false),   // left the faction
            [94817] = new P5ResidentStatus(true, false, true, false),
        };
        var fates = P5RosterRestore.Resolve(new[] { 94775, 94786, 94798, 94807, 94817, 94817, 99999 },
            id => world.TryGetValue(id, out var s) ? s : new P5ResidentStatus(false, false, false, false));
        Check(fates.Select(f => f.Key).SequenceEqual(new[] { 94775, 94786, 94798, 94807, 94817, 99999 }));
        Check(fates.Where(f => f.Value == P5ResidentFate.Restored).Select(f => f.Key).SequenceEqual(new[] { 94775, 94817 }));
        Check(fates.Single(f => f.Key == 94786).Value == P5ResidentFate.Dead);
        Check(fates.Single(f => f.Key == 94798).Value == P5ResidentFate.Captured);
        Check(fates.Single(f => f.Key == 94807).Value == P5ResidentFate.Departed);
        Check(fates.Single(f => f.Key == 99999).Value == P5ResidentFate.Missing);
        Check(P5RosterRestore.Resolve(null, id => default).Count == 0);

        // Carried goods return with their residents, so the loose ledger only
        // records loose stock. Two same-tick revisits keep the total constant.
        int loose = 46, carried = 11, total = loose + carried;
        for (int visit = 0; visit < 2; visit++)
        {
            var ledger = P5ReserveLedger.Observe(new[] { new KeyValuePair<string, int>("MealSimple", 46) }, k => loose);
            loose = ledger.Grant("MealSimple", 46, new Dictionary<string, int>());
            Check(loose + carried == total);
        }
    }

    public static void Assets()
    {
        string key = P5AssetSnapshot.KeyFor("Battery", 12, 34);
        Check(key == "Battery@12,34");
        var battery = new P5AssetSnapshot(key, -1, -1, 300, null, 0);
        Check(battery.RestoredHitPoints(100) == 100);                   // undamaged stays full
        Check(battery.RestoredEnergy(600) == 300 && battery.RestoredEnergy(200) == 200);
        Check(battery.RestoredFuel(75) == -1);                          // not a fuelled device
        var generator = new P5AssetSnapshot("WoodFiredGenerator@1,1", 40, 75.4f, -1, null, 0);
        Check(Math.Abs(generator.RestoredFuel(75) - 75) < 1e-6);        // capped at capacity
        Check(Math.Abs(new P5AssetSnapshot("G@1,1", -1, 60.4f, -1, null, 0).RestoredFuel(75) - 60.4f) < 1e-4);
        Check(generator.RestoredHitPoints(300) == 40 && generator.RestoredHitPoints(20) == 20);
        Check(new P5AssetSnapshot("Wall@0,0", 0, -1, -1, null, 0).RestoredHitPoints(300) == 1);
        var mortar = new P5AssetSnapshot("Turret_Mortar@5,5", -1, 80, -1, "Shell_HighExplosive", 1);
        Check(mortar.ShellDef == "Shell_HighExplosive" && mortar.ShellCount == 1);
        var empty = new P5AssetSnapshot("Turret_Mortar@6,6", -1, 80, -1, "Shell_HighExplosive", 0);
        Check(empty.ShellDef == null && empty.ShellCount == 0);         // nothing loaded, nothing granted
        bool threw = false;
        try { new P5AssetSnapshot("", -1, -1, -1, null, 0); } catch (ArgumentException) { threw = true; }
        Check(threw);
    }

    // A changed layout transfers consumables by definition only; the same
    // layout matches exact buildings with their damage.
    public static void Matching()
    {
        Check(P5RevisitDemand.Stacks(40, -1) == 40 && P5RevisitDemand.Stacks(30, 40) == 40 && P5RevisitDemand.Stacks(55, 40) == 55);
        var archived = new[]
        {
            new P5AssetSnapshot("WoodFiredGenerator@10,10", 120, 60.5f, -1, null, 0),
            new P5AssetSnapshot("WoodFiredGenerator@14,10", -1, 20f, -1, null, 0),
            new P5AssetSnapshot("Battery@12,12", -1, -1, 450f, null, 0),
            new P5AssetSnapshot("Turret_Mortar@30,30", 200, 70f, -1, "Shell_HighExplosive", 1),
            new P5AssetSnapshot("Wall@1,1", 50, -1, -1, null, 0),
        };
        var same = P5AssetSnapshot.Match(archived, new[] { "WoodFiredGenerator@10,10", "WoodFiredGenerator@14,10", "Battery@12,12",
            "Turret_Mortar@30,30", "Wall@1,1", "Wall@1,2" }, exact: true);
        Check(same.Count == 5 && same.Single(p => p.Key == "Wall@1,1").Value.HitPoints == 50);
        var moved = P5AssetSnapshot.Match(archived, new[] { "WoodFiredGenerator@40,8", "WoodFiredGenerator@44,8",
            "WoodFiredGenerator@48,8", "Battery@41,12", "Turret_Mortar@60,60", "Wall@9,9" }, exact: false);
        Check(moved.Count(p => p.Key.StartsWith("WoodFiredGenerator@")) == 2);   // a third new generator gets no archived tank
        Check(Math.Abs(moved.Where(p => p.Key.StartsWith("WoodFiredGenerator@")).Sum(p => p.Value.Fuel) - 80.5f) < 1e-4);
        Check(moved.Single(p => p.Key == "Battery@41,12").Value.StoredEnergy == 450f);
        Check(moved.Single(p => p.Key == "Turret_Mortar@60,60").Value.ShellCount == 1);
        Check(moved.All(p => p.Value.HitPoints < 0));                          // damage is not moved to another building
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("P5.4 archive check failed");
    }
}
