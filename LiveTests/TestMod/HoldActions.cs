using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using LudeonTK;
using RealisticBases.Persistence;
using RimWorld;
using Verse;

namespace LiveTests;

// The hold on archived residents: whether vanilla may reuse them, and game time passing for it.
public static partial class Actions
{
    private static readonly System.Func<Pawn, PawnGenerationRequest, bool> IsValidCandidateToRedress =
        AccessTools.MethodDelegate<System.Func<Pawn, PawnGenerationRequest, bool>>(
            AccessTools.Method(typeof(PawnGenerator), "IsValidCandidateToRedress"));

    /// <summary>
    /// Whether vanilla pawn generation may reuse each resident a settlement's archive lists, asked as a generation of
    /// the resident's own kind and faction would. Request: "settlement", its world object ID. Emits rb_redress with
    /// "candidates", by thing ID: true, false, or "absent" for a pawn the world no longer has, and the archive's tick.
    /// </summary>
    [DebugAction(Category, "Live: rb redress", allowedGameStates = AllowedGameStates.Playing)]
    public static void RbRedress()
    {
        var id = Int(Request(), "settlement", -1);
        var state = Current.Game.GetComponent<P0WorldState>()?.FindExisting(id);
        Require(state != null && state.residentArchiveTick >= 0, $"Settlement {id} has no resident archive");
        var world = Find.WorldPawns.AllPawnsAliveOrDead.Where(p => state.residentArchive.Contains(p.thingIDNumber))
            .ToDictionary(p => p.thingIDNumber.ToString());
        Emit("rb_redress", new Dictionary<string, object>
        {
            ["settlement"] = id,
            ["archived_tick"] = state.residentArchiveTick,
            ["tick"] = Find.TickManager.TicksGame,
            ["candidates"] = state.residentArchive.ToDictionary(n => n.ToString(), n => world.TryGetValue(n.ToString(), out var pawn)
                ? (object)IsValidCandidateToRedress(pawn, new PawnGenerationRequest(pawn.kindDef, pawn.Faction))
                : "absent"),
        });
    }

    /// <summary>
    /// Moves the game clock forward by whole days, as time passing between visits. Request: "days". Emits rb_advanced
    /// with the ticks before and after. Only the clock moves: nothing is simulated in between.
    /// </summary>
    [DebugAction(Category, "Live: rb advance", allowedGameStates = AllowedGameStates.Playing)]
    public static void RbAdvance()
    {
        var days = Int(Request(), "days", 0);
        Require(days > 0, "Give \"days\" to advance");
        var before = Find.TickManager.TicksGame;
        Find.TickManager.DebugSetTicksGame(before + days * GenDate.TicksPerDay);
        Emit("rb_advanced", new { before, after = Find.TickManager.TicksGame });
    }
}
