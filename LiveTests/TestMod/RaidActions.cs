using System.Collections.Generic;
using System.Linq;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace LiveTests;

// Raids on a generated settlement, for the garrison's response.
public static partial class Actions
{
    /// <summary>
    /// Spawns a combat group of the first faction hostile to a settlement's faction at the edge cell of its map nearest
    /// the settlement, with an assault lord, as a raid arrives. Request: "map", the settlement's map ID; "points", the
    /// group's raid points (default 300). Emits rb_raided with the faction, the raiders by thing ID and the cell.
    /// </summary>
    [DebugAction(Category, "Live: rb raid", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void RbRaid()
    {
        var request = Request();
        RaidSettlement(Int(request, "map", -1), Int(request, "points", 300));
    }

    /// <summary>The raid rb raid asks for; a synchronized command in a Multiplayer game, so both peers spawn it.</summary>
    public static void RaidSettlement(int mapId, int points)
    {
        var map = Find.Maps.FirstOrDefault(m => m.uniqueID == mapId);
        Require(map?.Parent is Settlement, $"No settlement map {mapId}");
        var owner = map.Parent.Faction;
        var raiders = Find.FactionManager.AllFactionsListForReading
            .Where(f => !f.IsPlayer && !f.defeated && !f.Hidden && f != owner && f.def.humanlikeFaction && f.HostileTo(owner)
                && f.def.pawnGroupMakers?.Any(g => g.kindDef == PawnGroupKindDefOf.Combat) == true)
            .OrderBy(f => f.loadID).FirstOrDefault();
        Require(raiders != null, $"No faction hostile to {owner.Name} makes combat groups");

        // The edge cell nearest the settlement's centre from which a walker reaches it, doors aside.
        var target = map.listerThings.AllThings.Where(t => t is Building && t.Faction == owner)
            .Select(t => t.Position).DefaultIfEmpty(map.Center).Aggregate((a, b) => a.DistanceToSquared(map.Center) <= b.DistanceToSquared(map.Center) ? a : b);
        var edge = CellRect.WholeMap(map).EdgeCells
            .Where(c => c.Standable(map) && map.reachability.CanReach(c, target, PathEndMode.Touch, TraverseParms.For(TraverseMode.PassDoors)))
            .OrderBy(c => c.DistanceToSquared(target)).FirstOrDefault();
        Require(edge.IsValid && edge != IntVec3.Zero, $"No edge cell of map {mapId} reaches the settlement");

        var pawns = PawnGroupMakerUtility.GeneratePawns(new PawnGroupMakerParms
        {
            groupKind = PawnGroupKindDefOf.Combat, tile = map.Tile, faction = raiders,
            points = points,
        }).ToList();
        Require(pawns.Count > 0, $"{raiders.Name} made no raiders");
        foreach (var pawn in pawns)
            GenSpawn.Spawn(pawn, CellFinder.RandomClosewalkCellNear(edge, map, 4), map);
        LordMaker.MakeNewLord(raiders, new LordJob_AssaultColony(raiders, canKidnap: false, canTimeoutOrFlee: false), map, pawns);
        Emit("rb_raided", new Dictionary<string, object>
        {
            ["map"] = mapId,
            ["faction"] = raiders.def.defName,
            ["raiders"] = pawns.Select(p => p.thingIDNumber).ToList(),
            ["cell"] = edge.ToString(),
        });
    }
}
