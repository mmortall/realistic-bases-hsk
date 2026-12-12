using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace LiveTests;

// Realistic Bases' actions. The harness compiles this test mod without a reference to the mod under test, so they reach
// its code by reflection, and each fails with the member it misses when a rename breaks it.
public static partial class Actions
{
    private const string DebugActionsType = "RealisticBases.Diagnostics.P0DebugActions";
    private const string MapStateType = "RealisticBases.Persistence.P0MapState";
    private const string GeneratorDef = "RB_P0_Base_Faction";
    private const string PlannerType = "RealisticBases.Integration.P4AMapPlanner";
    private const string StageType = "RealisticBases.Planning.SettlementTechStageLevel";

    /// <summary>
    /// Generates a hostile settlement of the first hostile humanlike faction on a new temperate forest tile, through the
    /// same path as the mod's "Generate isolated ... settlement" debug actions, and reports it. Request: "terrain", one
    /// of flat, foothill or mountainous (default flat); "stage", a SettlementTechStageLevel name, to plan this settlement
    /// at that tech stage instead of its faction's; "visit", true to move the first colonist of the player's home to the
    /// settlement's edge, as a caravan arrives, which keeps the map: without a colonist on it the game removes the map and
    /// the mod archives the settlement a tick later; "keep", true to keep the map with no colonist on it, for a case whose
    /// colonist would be a threat to the garrison (see <see cref="KeptMaps"/>); "providers", true to arm the test sizing
    /// provider and post-spawn hook for this generation, with "residents" for the sizing provider to ask for. The event
    /// then also has "post_spawn_hook", what the hook saw, or null when it was not called. Emits rb_generated with the map, the settlement, the generator,
    /// whether the mod's map state is active, counts of the faction's residents and buildings, and the residents'
    /// weapons with the highest tech level among them.
    /// </summary>
    [DebugAction(Category, "Live: rb generate", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void RbGenerate()
    {
        var request = Request();
        GenerateSettlement(Str(request, "terrain") ?? "flat", Str(request, "stage") ?? "", Flag(request, "visit"),
            Flag(request, "keep"), Flag(request, "providers") ? Math.Max(0, Int(request, "residents", 0)) : -1);
    }

    /// <summary>
    /// The generation rb generate asks for, with its request's values: "stage" empty for the faction's, "providers" -1
    /// for none armed and 0 for armed without a resident count. In a Multiplayer game it runs as a synchronized command
    /// (<see cref="RegisterSyncedActions"/>), so both peers generate, and each emits rb_generated.
    /// </summary>
    public static void GenerateSettlement(string terrain, string stage, bool visit, bool keep, int providers)
    {
        Require(terrain is "flat" or "foothill" or "mountainous", $"Unknown terrain {terrain}; use flat, foothill or mountainous");

        // The overload with the terrain flags; the parameterless one is the debug action itself.
        var generate = ModType(DebugActionsType).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m => m.Name == "GenerateIsolatedHostileSettlement" && m.GetParameters().Length == 6);
        Require(generate != null, $"No {DebugActionsType}.GenerateIsolatedHostileSettlement; was it renamed?");

        if (stage.Length > 0)
        {
            var stageType = ModType(StageType);
            Require(Enum.GetNames(stageType).Contains(stage), $"Unknown stage {stage}; use one of {string.Join(", ", Enum.GetNames(stageType))}");
            var next = ModType(PlannerType).GetField("DebugStageNext", BindingFlags.Static | BindingFlags.Public);
            Require(next != null, $"No {PlannerType}.DebugStageNext; was it renamed?");
            next.SetValue(null, Enum.Parse(stageType, stage));
        }

        var armed = providers >= 0;
        if (armed) ArmProviders(providers > 0 ? providers : null);
        var before = Find.Maps.Select(m => m.uniqueID).ToHashSet();
        try
        {
            generate.Invoke(null, new object[]
            {
                visit, terrain == "mountainous", terrain == "foothill", terrain == "flat", null, 0,
            });
        }
        finally
        {
            if (armed) DisarmProviders();
        }
        var map = Find.Maps.FirstOrDefault(m => !before.Contains(m.uniqueID));
        Require(map != null, "No new map after generation; see the log for the reason");
        if (keep) KeptMaps.Add(map.uniqueID);

        var settlement = map.Parent as Settlement;
        var faction = settlement?.Faction;
        var residents = faction == null
            ? new List<Pawn>()
            : map.mapPawns.SpawnedPawnsInFaction(faction).Where(p => p.RaceProps.Humanlike).ToList();
        var weapons = residents.Select(p => p.equipment?.Primary?.def).Where(d => d != null).ToList();
        Emit("rb_generated", new Dictionary<string, object>
        {
            ["map"] = map.uniqueID,
            ["settlement"] = settlement?.ID ?? -1,
            ["faction"] = faction?.def.defName,
            ["generator"] = map.generatorDef?.defName,
            ["ours"] = map.generatorDef?.defName == GeneratorDef,
            ["map_state_active"] = MapStateActive(map),
            ["residents"] = residents.Count,
            ["resident_ids"] = residents.Select(p => p.thingIDNumber).OrderBy(n => n).ToList(),
            ["weapons"] = weapons.GroupBy(d => d.defName).OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count()),
            ["max_weapon_tech"] = weapons.Count == 0 ? null : weapons.Max(d => d.techLevel).ToString(),
            ["buildings"] = faction == null ? 0 : map.listerThings.AllThings.Count(t => t is Building && t.Faction == faction),
            ["hilliness"] = Find.WorldGrid[map.Tile].hilliness.ToString(),
            ["wiped_on_load"] = WipedOnLoad(map),
            ["size"] = map.Size.x,
            ["post_spawn_hook"] = armed ? HookSaw : null,
        });
    }

    /// <summary>
    /// Opens the map of a settlement again, as a caravan's arrival does, after the game removed its earlier map.
    /// Request: "settlement", its world object ID; "size", the side of the map, as when it was generated. Emits
    /// rb_reopened with the map and the faction's humanlike residents by thing ID.
    /// </summary>
    [DebugAction(Category, "Live: rb reopen", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void RbReopen()
    {
        var request = Request();
        var id = Int(request, "settlement", -1);
        var size = Int(request, "size", 0);
        Require(size > 0, "Give the map's \"size\", as when it was generated");
        var settlement = Find.WorldObjects.Settlements.FirstOrDefault(s => s.ID == id);
        Require(settlement != null, $"No settlement {id}");
        Require(!settlement.HasMap, $"Settlement {id} still has its map {settlement.Map?.uniqueID}");
        var map = GetOrGenerateMapUtility.GetOrGenerateMap(settlement.Tile, new IntVec3(size, 1, size), null);
        var faction = settlement.Faction;
        Emit("rb_reopened", new Dictionary<string, object>
        {
            ["map"] = map.uniqueID,
            ["settlement"] = settlement.ID,
            ["map_state_active"] = MapStateActive(map),
            ["residents"] = map.mapPawns.SpawnedPawnsInFaction(faction).Where(p => p.RaceProps.Humanlike)
                .Select(p => p.thingIDNumber).OrderBy(n => n).ToList(),
        });
    }

    /// <summary>
    /// Things that share a cell with a thing vanilla removes them for when it spawns that thing there, by def and the
    /// def that removes them: a load spawns every thing again, so these can be gone after the first save and load, such
    /// as filth under a wall or a stone chunk.
    /// </summary>
    internal static Dictionary<string, int> WipedOnLoad(Map map)
    {
        var wiped = new Dictionary<Thing, ThingDef>();
        foreach (var thing in map.listerThings.AllThings)
            foreach (var cell in thing.OccupiedRect())
                foreach (var other in cell.GetThingList(map))
                    if (other != thing && !wiped.ContainsKey(other) && GenSpawn.SpawningWipes(thing.def, other.def))
                        wiped[other] = thing.def;
        return wiped.GroupBy(p => $"{p.Key.def.defName} under {p.Value.defName}").OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count());
    }

    private static Type ModType(string name)
    {
        var type = GenTypes.GetTypeInAnyAssembly(name);
        Require(type != null, $"No type {name}; is Realistic Bases loaded, and was the type renamed?");
        return type;
    }

    private static bool MapStateActive(Map map)
    {
        var type = ModType(MapStateType);
        var component = map.components.FirstOrDefault(c => type.IsInstanceOfType(c));
        Require(component != null, $"Map {map.uniqueID} has no {type.Name}");
        var active = type.GetProperty("Active");
        Require(active != null, $"No {type.Name}.Active; was it renamed?");
        return (bool)active.GetValue(component);
    }
}
