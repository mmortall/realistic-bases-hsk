using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace RealisticBases.Api
{
    // XML-patchable turret and mortar pool for a tech level range and optional faction list.
    // Registered by Realistic Bases as a low-priority built-in ISettlementDefenseProvider so
    // XML packs and C# providers share one priority rule for turrets and mortars alike.
    public sealed class DefensePoolDef : Def
    {
        public int priority = 0;
        public TechLevel minTechLevel = TechLevel.Neolithic;
        public TechLevel maxTechLevel = TechLevel.Archotech;
        public List<string> factionDefs = new List<string>();
        public List<string> turrets = new List<string>();
        public List<string> mortars = new List<string>();

        public override IEnumerable<string> ConfigErrors()
        {
            foreach (string err in base.ConfigErrors()) yield return err;
            if (minTechLevel > maxTechLevel)
                yield return $"DefensePoolDef '{defName}' has minTechLevel ({minTechLevel}) > maxTechLevel ({maxTechLevel}).";
        }

        public bool Matches(Faction faction, TechLevel techLevel)
        {
            if (techLevel < minTechLevel || techLevel > maxTechLevel) return false;
            if (factionDefs != null && factionDefs.Count > 0)
            {
                string f = faction?.def?.defName;
                if (string.IsNullOrEmpty(f) || !factionDefs.Contains(f)) return false;
            }
            return true;
        }
    }

    // Context passed to ISettlementSizingProvider. Providers must be deterministic from Seed
    // and must not read Rand or the system clock so multiplayer clients generate identical bases.
    public sealed class SettlementSizingContext
    {
        public SettlementSizingContext(Settlement settlement, TechLevel techLevel,
            int defaultResidents, int defaultEquipmentBudget, int defaultDefenseAllowancePercent,
            float threatPoints, ulong seed)
        {
            Settlement = settlement;
            Faction = settlement?.Faction;
            TechLevel = techLevel;
            DefaultResidents = defaultResidents;
            DefaultEquipmentBudget = defaultEquipmentBudget;
            DefaultDefenseAllowancePercent = defaultDefenseAllowancePercent;
            ThreatPoints = threatPoints;
            Seed = seed;
        }

        public Settlement Settlement { get; }
        public Faction Faction { get; }
        public TechLevel TechLevel { get; }
        public int DefaultResidents { get; }
        public int DefaultEquipmentBudget { get; }
        public int DefaultDefenseAllowancePercent { get; }
        public float ThreatPoints { get; }
        public ulong Seed { get; }
    }

    public sealed class SettlementSizingOverride
    {
        public int? Residents { get; set; }
        public int? EquipmentBudget { get; set; }
        public int? DefenseAllowancePercent { get; set; }
    }

    // Return null to pass to the next provider or built-in sizing.
    public interface ISettlementSizingProvider
    {
        int Priority { get; }
        SettlementSizingOverride GetSizing(SettlementSizingContext context);
    }

    // Context passed to ISettlementDefenseProvider. Providers must be deterministic from Seed
    // and must not read Rand or the system clock.
    public sealed class SettlementDefenseContext
    {
        public SettlementDefenseContext(Settlement settlement, TechLevel techLevel, ulong seed)
        {
            Settlement = settlement;
            Faction = settlement?.Faction;
            TechLevel = techLevel;
            Seed = seed;
        }

        public Settlement Settlement { get; }
        public Faction Faction { get; }
        public TechLevel TechLevel { get; }
        public ulong Seed { get; }
    }

    // Return null from either method to pass to the next provider (including built-in DefensePoolDef).
    public interface ISettlementDefenseProvider
    {
        int Priority { get; }
        IReadOnlyList<ThingDef> GetTurretPool(SettlementDefenseContext context);
        ThingDef GetMortarDef(SettlementDefenseContext context);
    }

    // Context passed to ISettlementAmmoProvider.GetTurretAmmo during catalog capture.
    // Ammo facts are per-def and must be deterministic without depending on Rand or the clock.
    public sealed class TurretAmmoContext
    {
        public TurretAmmoContext(ThingDef turretDef, ThingDef gunDef, TechLevel techLevel)
        {
            TurretDef = turretDef;
            GunDef = gunDef;
            TechLevel = techLevel;
        }

        public ThingDef TurretDef { get; }
        public ThingDef GunDef { get; }
        public TechLevel TechLevel { get; }
    }

    // Ammo facts written into the planner catalog so existing legality, budget and reserve checks apply unchanged.
    public sealed class TurretAmmoFacts
    {
        public TurretAmmoFacts(ThingDef ammoDef, int magazineSize, float roundsPerShot = 1f,
            float initialLoadFraction = 1f, IReadOnlyList<ThingDef> mortarShells = null)
        {
            AmmoDef = ammoDef;
            MagazineSize = magazineSize;
            RoundsPerShot = roundsPerShot;
            InitialLoadFraction = initialLoadFraction;
            MortarShells = mortarShells != null
                ? new ReadOnlyCollection<ThingDef>(mortarShells.Where(s => s != null).ToList())
                : new ReadOnlyCollection<ThingDef>(Array.Empty<ThingDef>());
        }

        public ThingDef AmmoDef { get; }
        public int MagazineSize { get; }
        public float RoundsPerShot { get; }
        public float InitialLoadFraction { get; }
        public IReadOnlyList<ThingDef> MortarShells { get; }
    }

    // Context passed to ISettlementAmmoProvider.GetWeaponAmmo during catalog capture.
    // Ammo facts are per-def and must be deterministic without depending on Rand or the clock.
    public sealed class WeaponAmmoContext
    {
        public WeaponAmmoContext(ThingDef weaponDef, TechLevel techLevel)
        {
            WeaponDef = weaponDef;
            TechLevel = techLevel;
        }

        public ThingDef WeaponDef { get; }
        public TechLevel TechLevel { get; }
    }

    // Per-weapon ammo funded through the resident loadout like other gear.
    public sealed class WeaponAmmoFacts
    {
        public WeaponAmmoFacts(ThingDef ammoDef, int rounds)
        {
            AmmoDef = ammoDef;
            Rounds = rounds;
        }

        public ThingDef AmmoDef { get; }
        public int Rounds { get; }
    }

    // Supplies turret/mortar/weapon ammo facts at planning time, loads planned rounds into
    // spawned turrets, and optionally provides ongoing reload checks/jobs for garrison support.
    // Return null from GetTurretAmmo/GetWeaponAmmo/NeedsReload/TryGiveReloadJob to pass to the
    // next provider (or built-in CompRefuelable handling). Returning true or false from
    // NeedsReload claims the turret over lower-priority providers and CompRefuelable.
    public interface ISettlementAmmoProvider
    {
        int Priority { get; }
        TurretAmmoFacts GetTurretAmmo(TurretAmmoContext context);
        WeaponAmmoFacts GetWeaponAmmo(WeaponAmmoContext context);
        bool TryLoad(Thing turret, ThingDef ammoDef, int rounds);
        bool? NeedsReload(Thing turret);
        Job TryGiveReloadJob(Pawn pawn, Thing turret);
    }

    // Context passed to ISettlementPostSpawnHook after plan audits complete.
    // What a post-spawn hook spawns is outside the plan (for faction cosmetics, setup or logging).
    public sealed class SettlementPostSpawnContext
    {
        public SettlementPostSpawnContext(Map map, Settlement settlement, TechLevel techLevel,
            bool usedProceduralLayout, ulong seed)
        {
            Map = map;
            Settlement = settlement;
            Faction = settlement?.Faction;
            TechLevel = techLevel;
            UsedProceduralLayout = usedProceduralLayout;
            Seed = seed;
        }

        public Map Map { get; }
        public Settlement Settlement { get; }
        public Faction Faction { get; }
        public TechLevel TechLevel { get; }
        public bool UsedProceduralLayout { get; }
        public ulong Seed { get; }
    }

    public interface ISettlementPostSpawnHook
    {
        int Priority { get; }
        void OnSettlementGenerated(SettlementPostSpawnContext context);
    }

    internal sealed class DefensePoolDefProvider : ISettlementDefenseProvider
    {
        public const int BuiltInPriority = -1000;
        public int Priority => BuiltInPriority;

        public IReadOnlyList<ThingDef> GetTurretPool(SettlementDefenseContext context)
        {
            if (context == null) return null;
            List<ThingDef> result = null;
            foreach (DefensePoolDef def in MatchingDefs(context.Faction, context.TechLevel))
            {
                if (def.turrets == null) continue;
                foreach (string name in def.turrets)
                {
                    if (string.IsNullOrEmpty(name)) continue;
                    ThingDef td = DefDatabase<ThingDef>.GetNamedSilentFail(name);
                    if (td == null)
                    {
                        RealisticBasesApi.LogDropped($"DefensePoolDef '{def.defName}' references unknown turret '{name}'; skipped.");
                        continue;
                    }
                    if (result == null) result = new List<ThingDef>();
                    if (!result.Contains(td)) result.Add(td);
                }
            }
            return result != null && result.Count > 0 ? result : null;
        }

        public ThingDef GetMortarDef(SettlementDefenseContext context)
        {
            if (context == null) return null;
            foreach (DefensePoolDef def in MatchingDefs(context.Faction, context.TechLevel))
            {
                if (def.mortars == null) continue;
                foreach (string name in def.mortars)
                {
                    if (string.IsNullOrEmpty(name)) continue;
                    ThingDef td = DefDatabase<ThingDef>.GetNamedSilentFail(name);
                    if (td == null)
                    {
                        RealisticBasesApi.LogDropped($"DefensePoolDef '{def.defName}' references unknown mortar '{name}'; skipped.");
                        continue;
                    }
                    return td;
                }
            }
            return null;
        }

        private static IEnumerable<DefensePoolDef> MatchingDefs(Faction faction, TechLevel techLevel)
        {
            return DefDatabase<DefensePoolDef>.AllDefsListForReading
                .Where(d => d != null && d.Matches(faction, techLevel))
                .OrderByDescending(d => d.priority)
                .ThenBy(d => d.defName, StringComparer.Ordinal);
        }
    }

    public static partial class RealisticBasesApi
    {
        private const int MinResidents = Planning.OrdinarySettlementPopulation.Minimum;
        private const int MaxResidents = Planning.OrdinarySettlementPopulation.Maximum;
        private const int MaxDefenseAllowancePercent = 300;
        private const int MaxWeaponAmmoRounds = 1000;
        private const int MaxTurretMagazineSize = 10000;

        private static readonly object RuntimeLock = new object();
        private static readonly List<ISettlementSizingProvider> SizingProviders = new List<ISettlementSizingProvider>();
        private static readonly List<ISettlementDefenseProvider> DefenseProviders = new List<ISettlementDefenseProvider>();
        private static readonly List<ISettlementAmmoProvider> AmmoProviders = new List<ISettlementAmmoProvider>();
        private static readonly List<ISettlementPostSpawnHook> PostSpawnHooks = new List<ISettlementPostSpawnHook>();
        private static readonly DefensePoolDefProvider BuiltInDefensePoolProvider = new DefensePoolDefProvider();
        private static int ammoProviderGeneration;

        static RealisticBasesApi()
        {
            DiagnosticLog = Log.Warning;
            InsertOrdered(DefenseProviders, BuiltInDefensePoolProvider, p => p.Priority);
        }

        internal static int AmmoProviderGeneration
        {
            get { lock (RuntimeLock) return ammoProviderGeneration; }
        }

        public static void RegisterSizingProvider(ISettlementSizingProvider provider)
        {
            lock (RuntimeLock) InsertOrdered(SizingProviders, provider, p => p.Priority);
        }

        public static void UnregisterSizingProvider(ISettlementSizingProvider provider)
        {
            if (provider == null) return;
            lock (RuntimeLock) SizingProviders.Remove(provider);
        }

        public static void RegisterDefenseProvider(ISettlementDefenseProvider provider)
        {
            lock (RuntimeLock) InsertOrdered(DefenseProviders, provider, p => p.Priority);
        }

        public static void UnregisterDefenseProvider(ISettlementDefenseProvider provider)
        {
            if (provider == null || ReferenceEquals(provider, BuiltInDefensePoolProvider)) return;
            lock (RuntimeLock) DefenseProviders.Remove(provider);
        }

        public static void RegisterAmmoProvider(ISettlementAmmoProvider provider)
        {
            lock (RuntimeLock)
            {
                InsertOrdered(AmmoProviders, provider, p => p.Priority);
                ammoProviderGeneration++;
            }
        }

        public static void UnregisterAmmoProvider(ISettlementAmmoProvider provider)
        {
            if (provider == null) return;
            lock (RuntimeLock)
            {
                if (AmmoProviders.Remove(provider)) ammoProviderGeneration++;
            }
        }

        public static void RegisterPostSpawnHook(ISettlementPostSpawnHook hook)
        {
            lock (RuntimeLock) InsertOrdered(PostSpawnHooks, hook, h => h.Priority);
        }

        public static void UnregisterPostSpawnHook(ISettlementPostSpawnHook hook)
        {
            if (hook == null) return;
            lock (RuntimeLock) PostSpawnHooks.Remove(hook);
        }

        internal static SettlementSizingOverride ResolveSizing(SettlementSizingContext context)
        {
            ISettlementSizingProvider[] active;
            lock (RuntimeLock) active = SizingProviders.ToArray();
            for (int i = 0; i < active.Length; i++)
            {
                SettlementSizingOverride raw = active[i].GetSizing(context);
                if (raw == null) continue;
                string providerName = active[i].GetType().FullName;
                SettlementSizingOverride clean = new SettlementSizingOverride();
                if (raw.Residents.HasValue)
                {
                    int r = raw.Residents.Value;
                    if (r < MinResidents || r > MaxResidents)
                    {
                        int clamped = Math.Max(MinResidents, Math.Min(MaxResidents, r));
                        LogDropped($"Clamped Residents {r} -> {clamped} from {providerName}.");
                        r = clamped;
                    }
                    clean.Residents = r;
                }
                if (raw.EquipmentBudget.HasValue)
                {
                    int b = raw.EquipmentBudget.Value;
                    if (b < 0)
                    {
                        LogDropped($"Dropped negative EquipmentBudget {b} from {providerName}.");
                    }
                    else clean.EquipmentBudget = b;
                }
                if (raw.DefenseAllowancePercent.HasValue)
                {
                    int d = raw.DefenseAllowancePercent.Value;
                    if (d < 0 || d > MaxDefenseAllowancePercent)
                    {
                        int clamped = Math.Max(0, Math.Min(MaxDefenseAllowancePercent, d));
                        LogDropped($"Clamped DefenseAllowancePercent {d} -> {clamped} from {providerName}.");
                        d = clamped;
                    }
                    clean.DefenseAllowancePercent = d;
                }
                if (clean.Residents.HasValue || clean.EquipmentBudget.HasValue || clean.DefenseAllowancePercent.HasValue)
                    return clean;
            }
            return null;
        }

        internal static IReadOnlyList<string> ResolveTurretPool(SettlementDefenseContext context)
        {
            ISettlementDefenseProvider[] active;
            lock (RuntimeLock) active = DefenseProviders.ToArray();
            for (int i = 0; i < active.Length; i++)
            {
                IReadOnlyList<ThingDef> raw = active[i].GetTurretPool(context);
                if (raw == null) continue;
                string providerName = active[i].GetType().FullName;
                List<string> kept = new List<string>();
                for (int j = 0; j < raw.Count; j++)
                {
                    ThingDef td = raw[j];
                    if (td == null)
                    {
                        LogDropped($"Dropped null turret ThingDef from {providerName}.");
                        continue;
                    }
                    if (td.building?.IsTurret != true || td.building?.IsMortar == true)
                    {
                        LogDropped($"Dropped non-turret '{td.defName}' from {providerName}.");
                        continue;
                    }
                    if (!kept.Contains(td.defName)) kept.Add(td.defName);
                }
                if (kept.Count > 0) return kept;
            }
            return Array.Empty<string>();
        }

        internal static string ResolveMortarDefName(SettlementDefenseContext context)
        {
            ISettlementDefenseProvider[] active;
            lock (RuntimeLock) active = DefenseProviders.ToArray();
            for (int i = 0; i < active.Length; i++)
            {
                ThingDef td = active[i].GetMortarDef(context);
                if (td == null) continue;
                if (td.building?.IsMortar != true)
                {
                    LogDropped($"Dropped non-mortar '{td.defName}' from {active[i].GetType().FullName}.");
                    continue;
                }
                return td.defName;
            }
            return null;
        }

        internal static TurretAmmoFacts ResolveTurretAmmo(ThingDef turretDef, ThingDef gunDef, TechLevel techLevel)
        {
            if (turretDef == null) return null;
            ISettlementAmmoProvider[] active;
            lock (RuntimeLock) active = AmmoProviders.ToArray();
            if (active.Length == 0) return null;

            TurretAmmoContext context = new TurretAmmoContext(turretDef, gunDef, techLevel);
            bool isMortar = turretDef.building?.IsMortar == true;
            for (int i = 0; i < active.Length; i++)
            {
                TurretAmmoFacts raw = active[i].GetTurretAmmo(context);
                if (raw == null) continue;
                string providerName = active[i].GetType().FullName;
                if (isMortar)
                {
                    List<ThingDef> shells = (raw.MortarShells ?? Array.Empty<ThingDef>())
                        .Where(s => s != null && s.category == ThingCategory.Item).Distinct().ToList();
                    if (shells.Count == 0 && raw.AmmoDef != null && raw.AmmoDef.category == ThingCategory.Item)
                        shells.Add(raw.AmmoDef);
                    if (shells.Count == 0)
                    {
                        LogDropped($"Dropped empty mortar shell list for '{turretDef.defName}' from {providerName}.");
                        continue;
                    }
                    return new TurretAmmoFacts(shells[0], Math.Max(1, raw.MagazineSize), Math.Max(1f, raw.RoundsPerShot), 1f, shells);
                }

                if (raw.AmmoDef == null || raw.AmmoDef.category != ThingCategory.Item)
                {
                    LogDropped($"Dropped invalid turret ammo def for '{turretDef.defName}' from {providerName}.");
                    continue;
                }
                if (raw.MagazineSize <= 0 || float.IsNaN(raw.RoundsPerShot) || float.IsInfinity(raw.RoundsPerShot) || raw.RoundsPerShot <= 0f)
                {
                    LogDropped($"Dropped invalid turret ammo stats (mag={raw.MagazineSize}, perShot={raw.RoundsPerShot}) for '{turretDef.defName}' from {providerName}.");
                    continue;
                }
                int mag = raw.MagazineSize;
                if (mag > MaxTurretMagazineSize)
                {
                    LogDropped($"Clamped turret magazine size {mag} -> {MaxTurretMagazineSize} for '{turretDef.defName}' from {providerName}.");
                    mag = MaxTurretMagazineSize;
                }
                float initial = raw.InitialLoadFraction;
                if (float.IsNaN(initial) || float.IsInfinity(initial) || initial < 0f || initial > 1f)
                {
                    float clamped = float.IsNaN(initial) || float.IsInfinity(initial) ? 1f : Math.Max(0f, Math.Min(1f, initial));
                    LogDropped($"Clamped turret initialLoadFraction {initial} -> {clamped} for '{turretDef.defName}' from {providerName}.");
                    initial = clamped;
                }
                return new TurretAmmoFacts(raw.AmmoDef, mag, raw.RoundsPerShot, initial, raw.MortarShells);
            }
            return null;
        }

        internal static WeaponAmmoFacts ResolveWeaponAmmo(ThingDef weaponDef, TechLevel techLevel)
        {
            if (weaponDef == null) return null;
            ISettlementAmmoProvider[] active;
            lock (RuntimeLock) active = AmmoProviders.ToArray();
            if (active.Length == 0) return null;

            WeaponAmmoContext context = new WeaponAmmoContext(weaponDef, techLevel);
            for (int i = 0; i < active.Length; i++)
            {
                WeaponAmmoFacts raw = active[i].GetWeaponAmmo(context);
                if (raw == null) continue;
                string providerName = active[i].GetType().FullName;
                if (raw.AmmoDef == null || raw.AmmoDef.category != ThingCategory.Item || raw.Rounds <= 0)
                {
                    LogDropped($"Dropped invalid weapon ammo for '{weaponDef.defName}' from {providerName}.");
                    continue;
                }
                int rounds = raw.Rounds;
                if (rounds > MaxWeaponAmmoRounds)
                {
                    LogDropped($"Clamped weapon ammo rounds {rounds} -> {MaxWeaponAmmoRounds} for '{weaponDef.defName}' from {providerName}.");
                    rounds = MaxWeaponAmmoRounds;
                }
                return new WeaponAmmoFacts(raw.AmmoDef, rounds);
            }
            return null;
        }

        internal static bool TryLoadTurret(Thing turret, ThingDef ammoDef, int rounds)
        {
            if (turret == null || ammoDef == null || rounds <= 0) return false;
            ISettlementAmmoProvider[] active;
            lock (RuntimeLock) active = AmmoProviders.ToArray();
            for (int i = 0; i < active.Length; i++)
            {
                if (active[i].TryLoad(turret, ammoDef, rounds)) return true;
            }
            return false;
        }

        internal static bool? ResolveTurretNeedsReload(Thing turret)
        {
            if (turret == null) return null;
            ISettlementAmmoProvider[] active;
            lock (RuntimeLock) active = AmmoProviders.ToArray();
            for (int i = 0; i < active.Length; i++)
            {
                bool? needs = active[i].NeedsReload(turret);
                if (needs.HasValue) return needs.Value;
            }
            return null;
        }

        internal static Job TryGiveTurretReloadJob(Pawn pawn, Thing turret)
        {
            if (pawn == null || turret == null) return null;
            ISettlementAmmoProvider[] active;
            lock (RuntimeLock) active = AmmoProviders.ToArray();
            for (int i = 0; i < active.Length; i++)
            {
                Job job = active[i].TryGiveReloadJob(pawn, turret);
                if (job != null) return job;
            }
            return null;
        }

        internal static void NotifyPostSpawn(Map map, Settlement settlement, TechLevel techLevel, bool usedProceduralLayout, ulong seed)
        {
            if (map == null || settlement == null) return;
            ISettlementPostSpawnHook[] active;
            lock (RuntimeLock) active = PostSpawnHooks.ToArray();
            if (active.Length == 0) return;

            SettlementPostSpawnContext context = new SettlementPostSpawnContext(map, settlement, techLevel, usedProceduralLayout, seed);
            for (int i = 0; i < active.Length; i++)
            {
                try
                {
                    active[i].OnSettlementGenerated(context);
                }
                catch (Exception ex)
                {
                    Log.Error("[RealisticBases] Post-spawn hook " + active[i].GetType().FullName + " threw: " + ex);
                }
            }
        }
    }
}
