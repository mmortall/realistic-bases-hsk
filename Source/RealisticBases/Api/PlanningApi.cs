using System;
using System.Collections.Generic;
using System.Linq;
using RealisticBases.Planning;

namespace RealisticBases.Api
{
    // Public settlement stage identifier decoupled from internal planner types.
    public enum SettlementStage
    {
        Neolithic,
        Medieval,
        IndustrialEarly,
        IndustrialMid,
        IndustrialLate,
        Spacer
    }

    internal static class SettlementStageMap
    {
        internal static SettlementStage ToApi(SettlementTechStageLevel level)
        {
            switch (level)
            {
                case SettlementTechStageLevel.Neolithic: return SettlementStage.Neolithic;
                case SettlementTechStageLevel.Medieval: return SettlementStage.Medieval;
                case SettlementTechStageLevel.IndustrialEarly: return SettlementStage.IndustrialEarly;
                case SettlementTechStageLevel.IndustrialMid: return SettlementStage.IndustrialMid;
                case SettlementTechStageLevel.IndustrialLate: return SettlementStage.IndustrialLate;
                case SettlementTechStageLevel.Spacer: return SettlementStage.Spacer;
                default: return SettlementStage.Neolithic;
            }
        }

        internal static SettlementTechStageLevel ToPlanner(SettlementStage stage)
        {
            switch (stage)
            {
                case SettlementStage.Neolithic: return SettlementTechStageLevel.Neolithic;
                case SettlementStage.Medieval: return SettlementTechStageLevel.Medieval;
                case SettlementStage.IndustrialEarly: return SettlementTechStageLevel.IndustrialEarly;
                case SettlementStage.IndustrialMid: return SettlementTechStageLevel.IndustrialMid;
                case SettlementStage.IndustrialLate: return SettlementTechStageLevel.IndustrialLate;
                case SettlementStage.Spacer: return SettlementTechStageLevel.Spacer;
                default: return SettlementTechStageLevel.Neolithic;
            }
        }
    }

    // Context passed to IStageResearchProvider. Providers must be deterministic
    // from the supplied Seed and must not read Rand or the system clock.
    public sealed class ResearchStageContext
    {
        public ResearchStageContext(SettlementStage stage, string researchDefName, ulong seed)
        {
            Stage = stage;
            ResearchDefName = researchDefName ?? string.Empty;
            Seed = seed;
        }

        public SettlementStage Stage { get; }
        public string ResearchDefName { get; }
        public ulong Seed { get; }
    }

    // Allows an addon to mark mod-specific research projects as done at a settlement
    // stage without altering vanilla's fixed research tables. Return null to pass.
    public interface IStageResearchProvider
    {
        int Priority { get; }
        bool? IsResearchDone(ResearchStageContext context);
    }

    // Context passed to IResidentNutritionProvider. Providers must be deterministic
    // from the supplied Seed and must not read Rand or the system clock.
    public sealed class ResidentNutritionContext
    {
        public ResidentNutritionContext(SettlementStage stage, double defaultDailyNutrition, ulong seed)
        {
            Stage = stage;
            DefaultDailyNutrition = defaultDailyNutrition;
            Seed = seed;
        }

        public SettlementStage Stage { get; }
        public double DefaultDailyNutrition { get; }
        public ulong Seed { get; }
    }

    // Allows an addon to report the actual daily nutrition consumed per resident so
    // startup food and crop acreage are budgeted from the active modpack's hunger rate.
    // Return null to pass to the next provider or the built-in default.
    public interface IResidentNutritionProvider
    {
        int Priority { get; }
        double? GetDailyNutritionPerResident(ResidentNutritionContext context);
    }

    // Context passed to IWeaponDowngradePolicy. Providers must be deterministic
    // from the supplied Seed and must not read Rand or the system clock.
    public sealed class WeaponDowngradeContext
    {
        public WeaponDowngradeContext(SettlementStage stage, int residentIndex, string roleName,
            string currentWeaponDefName, int budgetShortfall, ulong seed)
        {
            Stage = stage;
            ResidentIndex = residentIndex;
            RoleName = roleName ?? string.Empty;
            CurrentWeaponDefName = currentWeaponDefName ?? string.Empty;
            BudgetShortfall = budgetShortfall;
            Seed = seed;
        }

        public SettlementStage Stage { get; }
        public int ResidentIndex { get; }
        public string RoleName { get; }
        public string CurrentWeaponDefName { get; }
        public int BudgetShortfall { get; }
        public ulong Seed { get; }
    }

    // Allows an addon to opt into role-preserving weapon downgrades when modded weapon
    // prices exceed the settlement equipment budget after quality/armoury/utility steps.
    // Return null to pass to the next policy or the default (false).
    public interface IWeaponDowngradePolicy
    {
        int Priority { get; }
        bool? AllowWeaponDowngrade(WeaponDowngradeContext context);
    }

    public static partial class RealisticBasesApi
    {
        private const double MinDailyNutrition = 0.1;
        private const double MaxDailyNutrition = 20.0;

        private static readonly object PlanningLock = new object();
        private static readonly List<IStageResearchProvider> ResearchProviders = new List<IStageResearchProvider>();
        private static readonly List<IResidentNutritionProvider> NutritionProviders = new List<IResidentNutritionProvider>();
        private static readonly List<IWeaponDowngradePolicy> WeaponDowngradePolicies = new List<IWeaponDowngradePolicy>();

        // Wired to Verse.Log.Warning in runtime builds; tests may capture warnings directly.
        internal static Action<string> DiagnosticLog;

        internal static void LogDropped(string message)
        {
            DiagnosticLog?.Invoke("[RealisticBases.Api] " + message);
        }

        private static void InsertOrdered<T>(List<T> list, T item, Func<T, int> priority) where T : class
        {
            if (item == null) throw new ArgumentNullException(nameof(item));
            if (list.Contains(item)) return;
            int p = priority(item);
            int idx = list.FindIndex(existing => priority(existing) < p);
            if (idx < 0) list.Add(item);
            else list.Insert(idx, item);
        }

        public static void RegisterResearchProvider(IStageResearchProvider provider)
        {
            lock (PlanningLock) InsertOrdered(ResearchProviders, provider, p => p.Priority);
        }

        public static void UnregisterResearchProvider(IStageResearchProvider provider)
        {
            if (provider == null) return;
            lock (PlanningLock) ResearchProviders.Remove(provider);
        }

        public static void RegisterNutritionProvider(IResidentNutritionProvider provider)
        {
            lock (PlanningLock) InsertOrdered(NutritionProviders, provider, p => p.Priority);
        }

        public static void UnregisterNutritionProvider(IResidentNutritionProvider provider)
        {
            if (provider == null) return;
            lock (PlanningLock) NutritionProviders.Remove(provider);
        }

        public static void RegisterWeaponDowngradePolicy(IWeaponDowngradePolicy policy)
        {
            lock (PlanningLock) InsertOrdered(WeaponDowngradePolicies, policy, p => p.Priority);
        }

        public static void UnregisterWeaponDowngradePolicy(IWeaponDowngradePolicy policy)
        {
            if (policy == null) return;
            lock (PlanningLock) WeaponDowngradePolicies.Remove(policy);
        }

        internal static IReadOnlyList<IStageResearchProvider> SnapshotResearchProviders()
        {
            lock (PlanningLock) return ResearchProviders.ToArray();
        }

        internal static bool ResolveResearchDone(SettlementTechStageLevel stage, string researchDefName, ulong seed,
            IEnumerable<IStageResearchProvider> explicitProviders = null)
        {
            IReadOnlyList<IStageResearchProvider> active = explicitProviders != null
                ? explicitProviders.Where(p => p != null).OrderByDescending(p => p.Priority).ToArray()
                : SnapshotResearchProviders();
            if (active.Count == 0 || string.IsNullOrEmpty(researchDefName)) return false;

            ResearchStageContext context = new ResearchStageContext(SettlementStageMap.ToApi(stage), researchDefName, seed);
            for (int i = 0; i < active.Count; i++)
            {
                bool? answer = active[i].IsResearchDone(context);
                if (answer.HasValue) return answer.Value;
            }
            return false;
        }

        internal static double ResolveDailyNutrition(SettlementTechStageLevel stage, double defaultDailyNutrition, ulong seed,
            IEnumerable<IResidentNutritionProvider> explicitProviders = null)
        {
            IReadOnlyList<IResidentNutritionProvider> active;
            if (explicitProviders != null)
                active = explicitProviders.Where(p => p != null).OrderByDescending(p => p.Priority).ToArray();
            else
                lock (PlanningLock) active = NutritionProviders.ToArray();

            if (active.Count == 0) return defaultDailyNutrition;

            ResidentNutritionContext context = new ResidentNutritionContext(SettlementStageMap.ToApi(stage), defaultDailyNutrition, seed);
            for (int i = 0; i < active.Count; i++)
            {
                double? raw = active[i].GetDailyNutritionPerResident(context);
                if (!raw.HasValue) continue;
                double value = raw.Value;
                if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0)
                {
                    LogDropped($"Dropped invalid daily nutrition {value} from {active[i].GetType().FullName}; continuing.");
                    continue;
                }
                if (value < MinDailyNutrition || value > MaxDailyNutrition)
                {
                    double clamped = Math.Max(MinDailyNutrition, Math.Min(MaxDailyNutrition, value));
                    LogDropped($"Clamped daily nutrition {value} -> {clamped} from {active[i].GetType().FullName}.");
                    return clamped;
                }
                return value;
            }
            return defaultDailyNutrition;
        }

        internal static bool ResolveWeaponDowngrade(SettlementTechStageLevel stage, int residentIndex, LoadoutRole role,
            string currentWeaponDefName, int budgetShortfall, ulong seed,
            IEnumerable<IWeaponDowngradePolicy> explicitPolicies = null)
        {
            IReadOnlyList<IWeaponDowngradePolicy> active;
            if (explicitPolicies != null)
                active = explicitPolicies.Where(p => p != null).OrderByDescending(p => p.Priority).ToArray();
            else
                lock (PlanningLock) active = WeaponDowngradePolicies.ToArray();

            if (active.Count == 0) return false;

            WeaponDowngradeContext context = new WeaponDowngradeContext(
                SettlementStageMap.ToApi(stage), residentIndex, role.ToString(),
                currentWeaponDefName, budgetShortfall, seed);
            for (int i = 0; i < active.Count; i++)
            {
                bool? answer = active[i].AllowWeaponDowngrade(context);
                if (answer.HasValue) return answer.Value;
            }
            return false;
        }
    }
}
