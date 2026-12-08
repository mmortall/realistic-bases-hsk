using System;
using System.Collections.Generic;
using System.Linq;
using RealisticBases.Planning;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RealisticBases.Api
{
    // XML-patchable turret and mortar pool for a tech stage range and optional faction list.
    // Modpacks can define or patch these defs without writing C#.
    public sealed class DefensePoolDef : Def
    {
        public int priority = 0;
        public string minStage = nameof(SettlementTechStageLevel.Neolithic);
        public string maxStage = nameof(SettlementTechStageLevel.Spacer);
        public List<string> factionDefs = new List<string>();
        public List<string> turrets = new List<string>();
        public List<string> mortars = new List<string>();

        public override IEnumerable<string> ConfigErrors()
        {
            foreach (string err in base.ConfigErrors()) yield return err;
            if (!string.IsNullOrEmpty(minStage) && !Enum.TryParse(minStage, true, out SettlementTechStageLevel _))
                yield return $"DefensePoolDef '{defName}' has invalid minStage '{minStage}'.";
            if (!string.IsNullOrEmpty(maxStage) && !Enum.TryParse(maxStage, true, out SettlementTechStageLevel _))
                yield return $"DefensePoolDef '{defName}' has invalid maxStage '{maxStage}'.";
        }

        public bool Matches(Settlement settlement, SettlementTechStageLevel stage)
        {
            if (!string.IsNullOrEmpty(minStage))
            {
                if (!Enum.TryParse(minStage, true, out SettlementTechStageLevel min) || stage < min) return false;
            }
            if (!string.IsNullOrEmpty(maxStage))
            {
                if (!Enum.TryParse(maxStage, true, out SettlementTechStageLevel max) || stage > max) return false;
            }
            if (factionDefs != null && factionDefs.Count > 0)
            {
                string f = settlement?.Faction?.def?.defName;
                if (string.IsNullOrEmpty(f) || !factionDefs.Contains(f)) return false;
            }
            return true;
        }
    }

    public sealed class SettlementSizingContext
    {
        public SettlementSizingContext(Settlement settlement, SettlementTechStageLevel stage,
            int defaultResidents, int defaultEquipmentBudget, int defaultDefenseAllowancePercent, float threatPoints)
        {
            Settlement = settlement;
            Faction = settlement?.Faction;
            Stage = stage;
            DefaultResidents = defaultResidents;
            DefaultEquipmentBudget = defaultEquipmentBudget;
            DefaultDefenseAllowancePercent = defaultDefenseAllowancePercent;
            ThreatPoints = threatPoints;
        }

        public Settlement Settlement { get; }
        public Faction Faction { get; }
        public SettlementTechStageLevel Stage { get; }
        public int DefaultResidents { get; }
        public int DefaultEquipmentBudget { get; }
        public int DefaultDefenseAllowancePercent { get; }
        public float ThreatPoints { get; }
    }

    public struct SettlementSizingOverride
    {
        public int? Residents;
        public int? EquipmentBudget;
        public int? DefenseAllowancePercent;
    }

    public interface ISettlementSizingProvider
    {
        int Priority { get; }
        bool TrySize(SettlementSizingContext context, ref SettlementSizingOverride result);
    }

    public interface ISettlementDefenseProvider
    {
        int Priority { get; }
        IEnumerable<string> GetTurretPool(Settlement settlement, SettlementTechStageLevel stage, TechCatalog catalog);
        string GetMortarDefName(Settlement settlement, SettlementTechStageLevel stage, TechCatalog catalog);
    }

    public interface ISettlementAmmoProvider
    {
        int Priority { get; }
        bool TrySupplyTurret(Thing turret, Map map, Settlement settlement, IReadOnlyList<IntVec3> storageCells, Action<Thing> trackOwned);
        bool TrySupplyPawn(Pawn pawn, Map map, Settlement settlement);
    }

    // Invoked once after settlement generation and power-net refresh complete (both procedural and vanilla fallback).
    public interface ISettlementPostSpawnHook
    {
        int Priority { get; }
        void OnSettlementGenerated(Map map, Settlement settlement, SettlementTechStageLevel stage, bool usedProceduralLayout);
    }

    public static class RealisticBasesApi
    {
        private static readonly List<ISettlementSizingProvider> SizingProviders = new List<ISettlementSizingProvider>();
        private static readonly List<ISettlementDefenseProvider> DefenseProviders = new List<ISettlementDefenseProvider>();
        private static readonly List<ISettlementAmmoProvider> AmmoProviders = new List<ISettlementAmmoProvider>();
        private static readonly List<ISettlementPostSpawnHook> PostSpawnHooks = new List<ISettlementPostSpawnHook>();

        public static void RegisterSizingProvider(ISettlementSizingProvider provider)
        {
            if (provider == null || SizingProviders.Contains(provider)) return;
            SizingProviders.Add(provider);
            SizingProviders.Sort((a, b) => b.Priority.CompareTo(a.Priority));
        }

        public static void RegisterDefenseProvider(ISettlementDefenseProvider provider)
        {
            if (provider == null || DefenseProviders.Contains(provider)) return;
            DefenseProviders.Add(provider);
            DefenseProviders.Sort((a, b) => b.Priority.CompareTo(a.Priority));
        }

        public static void RegisterAmmoProvider(ISettlementAmmoProvider provider)
        {
            if (provider == null || AmmoProviders.Contains(provider)) return;
            AmmoProviders.Add(provider);
            AmmoProviders.Sort((a, b) => b.Priority.CompareTo(a.Priority));
        }

        public static void RegisterPostSpawnHook(ISettlementPostSpawnHook hook)
        {
            if (hook == null || PostSpawnHooks.Contains(hook)) return;
            PostSpawnHooks.Add(hook);
            PostSpawnHooks.Sort((a, b) => b.Priority.CompareTo(a.Priority));
        }

        internal static bool TryApplySizing(SettlementSizingContext context, out SettlementSizingOverride result)
        {
            result = default(SettlementSizingOverride);
            foreach (ISettlementSizingProvider provider in SizingProviders)
            {
                if (provider.TrySize(context, ref result)) return true;
            }
            return false;
        }

        internal static IReadOnlyList<string> ResolveTurretPool(Settlement settlement, SettlementTechStageLevel stage, TechCatalog catalog)
        {
            List<string> result = new List<string>();
            foreach (ISettlementDefenseProvider provider in DefenseProviders)
            {
                IEnumerable<string> pool = provider.GetTurretPool(settlement, stage, catalog);
                if (pool == null) continue;
                foreach (string name in pool)
                    if (!string.IsNullOrEmpty(name) && !result.Contains(name)) result.Add(name);
            }
            foreach (DefensePoolDef def in DefDatabase<DefensePoolDef>.AllDefsListForReading
                .Where(d => d != null && d.Matches(settlement, stage))
                .OrderByDescending(d => d.priority).ThenBy(d => d.defName, StringComparer.Ordinal))
            {
                if (def.turrets == null) continue;
                foreach (string name in def.turrets)
                    if (!string.IsNullOrEmpty(name) && !result.Contains(name)) result.Add(name);
            }
            return result;
        }

        internal static string ResolveMortarDefName(Settlement settlement, SettlementTechStageLevel stage, TechCatalog catalog)
        {
            foreach (ISettlementDefenseProvider provider in DefenseProviders)
            {
                string mortar = provider.GetMortarDefName(settlement, stage, catalog);
                if (!string.IsNullOrEmpty(mortar)) return mortar;
            }
            foreach (DefensePoolDef def in DefDatabase<DefensePoolDef>.AllDefsListForReading
                .Where(d => d != null && d.Matches(settlement, stage))
                .OrderByDescending(d => d.priority).ThenBy(d => d.defName, StringComparer.Ordinal))
            {
                if (def.mortars == null) continue;
                foreach (string name in def.mortars)
                {
                    if (string.IsNullOrEmpty(name)) continue;
                    ThingDef td = DefDatabase<ThingDef>.GetNamedSilentFail(name);
                    if (td == null || td.building?.IsMortar != true) continue;
                    if (catalog != null && !catalog.IsLegal(name, new SettlementTechStage(stage, null))) continue;
                    return name;
                }
            }
            return null;
        }

        internal static void SupplyTurret(Thing turret, Map map, Settlement settlement, IReadOnlyList<IntVec3> storageCells, Action<Thing> trackOwned)
        {
            if (turret == null) return;
            foreach (ISettlementAmmoProvider provider in AmmoProviders)
                if (provider.TrySupplyTurret(turret, map, settlement, storageCells, trackOwned)) return;
        }

        internal static void SupplyPawn(Pawn pawn, Map map, Settlement settlement)
        {
            if (pawn == null) return;
            foreach (ISettlementAmmoProvider provider in AmmoProviders)
                if (provider.TrySupplyPawn(pawn, map, settlement)) return;
        }

        internal static void NotifyPostSpawn(Map map, Settlement settlement, SettlementTechStageLevel stage, bool usedProceduralLayout)
        {
            if (map == null || settlement == null) return;
            foreach (ISettlementPostSpawnHook hook in PostSpawnHooks)
            {
                try
                {
                    hook.OnSettlementGenerated(map, settlement, stage, usedProceduralLayout);
                }
                catch (Exception ex)
                {
                    Log.Error("[RealisticBases] Post-spawn hook " + hook.GetType().FullName + " threw: " + ex);
                }
            }
        }
    }
}
