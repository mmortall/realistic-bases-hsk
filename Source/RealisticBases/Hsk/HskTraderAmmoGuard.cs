using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace RealisticBases.Hsk
{
    /// <summary>
    /// HSK's SK.StockGenerator_WithAppropriateAmmo adds a random ammo type of each stocked gun,
    /// ignoring tradeability. When it picks a type traders may not sell (e.g. Ammo_ChargedLaser_Stable),
    /// ThingSetMaker_TraderStock logs "generated carrying ... which can't be sold by traders".
    /// Swap such ammo for a sellable type of the same def family, or drop it.
    /// </summary>
    [HarmonyPatch]
    internal static class HskTraderAmmoGuard
    {
        private static MethodBase Target()
        {
            Type type = AccessTools.TypeByName("SK.StockGenerator_WithAppropriateAmmo");
            return type == null ? null : AccessTools.DeclaredMethod(type, "GenerateThings");
        }

        private static bool loggedSwap;
        private static bool loggedPrepare;

        private static bool Prepare()
        {
            bool found = Target() != null;
            if (loggedPrepare)
                return found;
            loggedPrepare = true;
            Log.Message($"[RealisticBasesHSK] Trader ammo guard: SK.StockGenerator_WithAppropriateAmmo {(found ? "patched" : "not found, skipped")}.");
            return found;
        }

        private static MethodBase TargetMethod() => Target();

        private static IEnumerable<Thing> Postfix(IEnumerable<Thing> __result)
        {
            Thing lastWeapon = null;
            foreach (Thing thing in __result)
            {
                if (thing.def.IsWeapon)
                {
                    lastWeapon = thing;
                    yield return thing;
                    continue;
                }

                if (thing.def.tradeability.TraderCanSell())
                {
                    yield return thing;
                    continue;
                }

                ThingDef sellable = SellableAmmoFor(lastWeapon, thing.def);
                if (!loggedSwap)
                {
                    loggedSwap = true;
                    Log.Message($"[RealisticBasesHSK] Trader ammo guard: {thing.def.defName} is not trader-sellable; {(sellable == null ? "dropped" : "replaced with " + sellable.defName)} (further swaps not logged).");
                }
                if (sellable == null)
                    continue;

                Thing replacement = ThingMaker.MakeThing(sellable);
                replacement.stackCount = Math.Min(thing.stackCount, sellable.stackLimit);
                yield return replacement;
            }
        }

        private static ThingDef SellableAmmoFor(Thing weapon, ThingDef rejected)
        {
            object props = weapon?.def?.comps?.FirstOrDefault(c => c.GetType().Name == "CompProperties_AmmoUser");
            object ammoSet = props == null ? null : AccessTools.Field(props.GetType(), "ammoSet")?.GetValue(props);
            if (ammoSet == null || !(AccessTools.Field(ammoSet.GetType(), "ammoTypes")?.GetValue(ammoSet) is System.Collections.IEnumerable links))
                return null;

            List<ThingDef> options = new List<ThingDef>();
            foreach (object link in links)
            {
                if (AccessTools.Field(link.GetType(), "ammo")?.GetValue(link) is ThingDef ammo
                    && ammo != rejected && ammo.tradeability.TraderCanSell())
                    options.Add(ammo);
            }
            return options.Count == 0 ? null : options.RandomElement();
        }
    }
}
