using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.BaseGen;
using Verse;

namespace RealisticBasesHSK
{
    // HSK makes TorchLamp stuffable, but vanilla SymbolResolver_OutdoorLighting spawns the lamp with
    // GenSpawn.Spawn(ThingDef, ...), which passes no stuff. Every vanilla settlement (including the RB
    // vanilla fallback) then logs "TorchLamp is madeFromStuff but stuff=null". Swap that call for one
    // that gives stuffable lamps their default stuff, which is what vanilla assigns after the error.
    [HarmonyPatch(typeof(SymbolResolver_OutdoorLighting), nameof(SymbolResolver_OutdoorLighting.Resolve))]
    internal static class HskStuffSafeOutdoorLightingPatch
    {
        private static readonly MethodInfo SpawnByDef = AccessTools.Method(typeof(GenSpawn), nameof(GenSpawn.Spawn),
            new[] { typeof(ThingDef), typeof(IntVec3), typeof(Map), typeof(WipeMode) });

        private static readonly MethodInfo SpawnWithStuff = AccessTools.Method(typeof(HskStuffSafeOutdoorLightingPatch), nameof(Spawn));

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int replaced = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                if (SpawnByDef != null && instruction.Calls(SpawnByDef))
                {
                    instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                    instruction.operand = SpawnWithStuff;
                    replaced++;
                }
                yield return instruction;
            }
            if (replaced == 0)
                Log.Warning("[RealisticBasesHSK] OutdoorLighting stuff patch found no GenSpawn.Spawn(ThingDef) call; lamps may log stuff=null.");
        }

        // Non-stuffable defs and cells the def rejects go through the original overload, so its location
        // check (def.CanSpawnAt) and any other mod's patch on it still apply.
        internal static Thing Spawn(ThingDef def, IntVec3 loc, Map map, WipeMode wipeMode)
        {
            if (def == null || !def.MadeFromStuff || !def.CanSpawnAt(loc, Rot4.North, map))
                return GenSpawn.Spawn(def, loc, map, wipeMode);
            return GenSpawn.Spawn(ThingMaker.MakeThing(def, GenStuff.DefaultStuffFor(def)), loc, map, wipeMode);
        }
    }

    // Same gap in vanilla GenStep_Power: HSK makes Battery and SolarGenerator stuffable, but the step
    // builds them with ThingMaker.MakeThing(def) and no stuff.
    [HarmonyPatch(typeof(GenStep_Power), "TrySpawnPowerTransmittingBuildingNear")]
    internal static class HskStuffSafePowerPatch
    {
        private static readonly MethodInfo MakeThing = AccessTools.Method(typeof(ThingMaker), nameof(ThingMaker.MakeThing),
            new[] { typeof(ThingDef), typeof(ThingDef) });

        private static readonly MethodInfo MakeWithStuff = AccessTools.Method(typeof(HskStuffSafePowerPatch), nameof(Make));

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int replaced = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                if (MakeThing != null && instruction.Calls(MakeThing))
                {
                    instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                    instruction.operand = MakeWithStuff;
                    replaced++;
                }
                yield return instruction;
            }
            if (replaced == 0)
                Log.Warning("[RealisticBasesHSK] GenStep_Power stuff patch found no ThingMaker.MakeThing call; power buildings may log stuff=null.");
        }

        internal static Thing Make(ThingDef def, ThingDef stuff)
        {
            if (stuff == null && def != null && def.MadeFromStuff) stuff = GenStuff.DefaultStuffFor(def);
            return ThingMaker.MakeThing(def, stuff);
        }
    }

    // Odyssey prefabs (orbital platforms of Empire settlements, ancient structures) list buildings
    // such as HydroponicsBasin and ElectricStove without stuff, because they are not stuffable in
    // vanilla. HSK makes them stuffable, so PrefabUtility.SpawnThing logs stuff=null for each one.
    [HarmonyPatch]
    internal static class HskStuffSafePrefabPatch
    {
        private static readonly MethodInfo MakeThing = AccessTools.Method(typeof(ThingMaker), nameof(ThingMaker.MakeThing),
            new[] { typeof(ThingDef), typeof(ThingDef) });

        private static readonly MethodInfo MakeWithStuff = AccessTools.Method(typeof(HskStuffSafePowerPatch), nameof(HskStuffSafePowerPatch.Make));

        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (MethodInfo method in AccessTools.GetDeclaredMethods(typeof(PrefabUtility)))
                if (method.Name == "SpawnThing" && !method.IsAbstract)
                    yield return method;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            int replaced = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                if (MakeThing != null && instruction.Calls(MakeThing))
                {
                    instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                    instruction.operand = MakeWithStuff;
                    replaced++;
                }
                yield return instruction;
            }
            if (replaced == 0)
                Log.Warning($"[RealisticBasesHSK] prefab stuff patch found no ThingMaker.MakeThing call in {original?.Name}; prefab buildings may log stuff=null.");
        }
    }
}
