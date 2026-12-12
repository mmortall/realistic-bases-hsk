using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RealisticBases.Api;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RealisticBasesHSK
{
    [StaticConstructorOnStartup]
    public static class RealisticBasesHSKBootstrap
    {
        internal static readonly HskCombatExtendedAmmoProvider AmmoProvider = new HskCombatExtendedAmmoProvider();

        static RealisticBasesHSKBootstrap()
        {
            RealisticBasesApi.RegisterSizingProvider(new HskSizingProvider());
            RealisticBasesApi.RegisterPostSpawnHook(new HskPostSpawnHook());
            // HSK research projects have no place in the fixed vanilla stage tables; derive their stages
            // from the loaded tree so HSK benches, lamps and furniture unlock at the right stage.
            RealisticBasesApi.RegisterResearchProvider(new RealisticBases.Planning.DerivedResearchStageProvider(
                RealisticBases.Integration.P4ARuntimeCatalog.CaptureResearch));
            string buildInfo = typeof(RealisticBasesHSKBootstrap).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
            Log.Message($"[RealisticBasesHSK] Registered HSK sizing, derived research and post-spawn hook; Combat Extended ammo is supplied by direct calls (build={buildInfo}).");
        }
    }

    // HSK's SK.CompFueled generators scale output by internalTemp / operatingTemp, so a freshly spawned
    // cold generator produces almost 0 W for hours. Warm fueled generators, apply HSK fortifications,
    // and ensure all faction humanlike defenders have loaded CE ammo.
    internal sealed class HskPostSpawnHook : ISettlementPostSpawnHook
    {
        public int Priority => 10;

        public void OnSettlementGenerated(SettlementPostSpawnContext context)
        {
            Map map = context?.Map;
            Settlement settlement = context?.Settlement;
            Faction faction = settlement?.Faction ?? map?.ParentFaction;
            if (map == null || faction == null || faction.IsPlayer || !faction.def.humanlikeFaction) return;
            if (map.generatorDef?.defName == "SettlementPlatform") return;
            HskPostMapGenCleanup cleanupComp = map.GetComponent<HskPostMapGenCleanup>();
            if (cleanupComp != null && cleanupComp.AppliedPostSpawn) return;
            if (IsSettlementRevisit(settlement))
            {
                RestoreRevisitArchetypes(map, faction);
                return;
            }
            if (cleanupComp != null) cleanupComp.AppliedPostSpawn = true;

            int warmed = 0;
            foreach (Building b in map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial).OfType<Building>())
            {
                if (b.Faction != faction) continue;
                if (b.TryGetComp<CompPowerPlant>() == null) continue;
                bool warmedAny = false;
                foreach (CompRefuelable fuel in b.GetComps<CompRefuelable>())
                {
                    if (fuel == null) continue;
                    Traverse t = Traverse.Create(fuel);
                    float missing = fuel.GetFuelCountToFullyRefuel();
                    if (missing > 0.01f)
                    {
                        // HSK SK.CompFueled requires RefuelWithThing(fuelDef, amount) so currentFuelDef is initialized;
                        // calling base CompRefuelable.Refuel leaves currentFuelDef null and burns all fuel in ~17-33s.
                        MethodInfo refuelWithThing = AccessTools.Method(fuel.GetType(), "RefuelWithThing", new[] { typeof(ThingDef), typeof(float) });
                        ThingDef fuelDef = t.Property("CurrentFuelDef").PropertyExists()
                            ? t.Property("CurrentFuelDef").GetValue<ThingDef>()
                            : fuel.Props?.fuelFilter?.AnyAllowedDef;
                        if (refuelWithThing != null && fuelDef != null)
                            refuelWithThing.Invoke(fuel, new object[] { fuelDef, missing });
                        else
                            fuel.Refuel(missing);
                    }
                    if (t.Field("internalTemp").FieldExists() && t.Property("SKProps").GetValue() is object props)
                    {
                        Traverse op = Traverse.Create(props).Field("operatingTemp");
                        if (op.FieldExists())
                        {
                            t.Field("internalTemp").SetValue(op.GetValue<float>());
                            warmedAny = true;
                        }
                    }
                }
                if (warmedAny) warmed++;
            }
            if (warmed > 0)
            {
                map.powerNetManager.UpdatePowerNetsAndConnections_First();
                Log.Message($"[RealisticBasesHSK] Warmed {warmed} fueled generator(s) on {settlement?.Label ?? "settlement"}.");
            }
            HskPostSpawnUpgrades.Apply(map, RealisticBasesHSKBootstrap.AmmoProvider);
            if (settlement != null)
            {
                foreach (Pawn p in map.mapPawns.PawnsInFaction(faction))
                {
                    if (p != null && !p.Dead && p.RaceProps?.Humanlike == true)
                        RealisticBasesHSKBootstrap.AmmoProvider.TrySupplyPawn(p, map, settlement);
                }
            }
        }

        private static bool IsSettlementRevisit(Settlement settlement)
        {
            if (settlement == null || Current.Game == null) return false;
            Type worldStateType = AccessTools.TypeByName("RealisticBases.Persistence.P0WorldState");
            if (worldStateType == null) return false;
            object gameComp = Current.Game.GetComponent(worldStateType);
            if (gameComp == null) return false;
            MethodInfo findExisting = AccessTools.Method(worldStateType, "FindExisting");
            if (findExisting == null) return false;
            object state = findExisting.Invoke(gameComp, new object[] { settlement.ID });
            if (state == null) return false;
            FieldInfo genField = AccessTools.Field(state.GetType(), "generationCount");
            return genField != null && genField.GetValue(state) is int count && count > 1;
        }

        // Restores medic/worker role lists on revisit when HskGarrisonRoles is skipped so unarmed civilians
        // never get sent to perimeter embrasures on a newly created P3GarrisonController.
        private static void RestoreRevisitArchetypes(Map map, Faction faction)
        {
            var controller = map?.GetComponent<RealisticBases.AI.P3GarrisonController>();
            if (controller == null) return;
            var medics = new List<int>();
            var workers = new List<int>();
            foreach (Pawn p in map.mapPawns.PawnsInFaction(faction))
            {
                if (p == null || p.Dead || !p.RaceProps.Humanlike || p.IsPrisoner || p.HostFaction != null) continue;
                bool hasMeds = p.inventory?.innerContainer?.Any(t => t.def.IsMedicine) == true;
                if (hasMeds && !p.WorkTypeIsDisabled(WorkTypeDefOf.Doctor))
                {
                    medics.Add(p.thingIDNumber);
                    foreach (Thing t in p.inventory.innerContainer)
                        if (t.def.IsMedicine) controller.RegisterMedicineThing(t);
                    continue;
                }
                bool unarmedCivilian = p.equipment?.Primary == null
                    && p.apparel?.WornApparel?.Any(a => a.def.defName.StartsWith("Armor_", StringComparison.Ordinal)) != true;
                if (unarmedCivilian)
                    workers.Add(p.thingIDNumber);
            }
            if (medics.Count > 0 || workers.Count > 0)
            {
                controller.SetResidentArchetypes(medics, workers, null);
                var lord = map.lordManager?.lords?.FirstOrDefault(l => l.faction == faction && l.LordJob is RealisticBases.AI.LordJob_P3Garrison);
                if (lord != null) controller.RefreshAndApply(lord, true);
            }
        }
    }

    // Runs after ALL GenSteps (including RimWorld 1.7 MutatorFinal at order 1600) so biome mutators
    // cannot leave trees/bushes on top of already-built rooms, beds, solar panels, or turret firing lanes.
    public sealed class HskPostMapGenCleanup : MapComponent
    {
        public bool AppliedPostSpawn;
        public bool CleanedFirstTick;

        public HskPostMapGenCleanup(Map map) : base(map) { }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref AppliedPostSpawn, "appliedPostSpawn", false);
            Scribe_Values.Look(ref CleanedFirstTick, "cleanedFirstTick", false);
        }

        public override void MapGenerated()
        {
            base.MapGenerated();
            RunPlantCleanup("Post-MapGenerated");
        }

        public override void MapComponentTick()
        {
            if (CleanedFirstTick) return;
            CleanedFirstTick = true;
            RunPlantCleanup("First-tick");
        }

        private void RunPlantCleanup(string phase)
        {
            if (!(map?.Parent is Settlement) || map.generatorDef?.defName == "SettlementPlatform") return;
            Faction faction = map.ParentFaction;
            if (faction == null || faction.IsPlayer || !faction.def.humanlikeFaction) return;
            int clearedRuins = HskPostSpawnUpgrades.ClearCompoundRuins(map, faction);
            int clearedPlants = HskPostSpawnUpgrades.ClearCompoundPlants(map, faction);
            if (clearedRuins + clearedPlants > 0)
            {
                // Mark every section dirty for Things+Terrain so MapDrawer rebuilds all affected sections safely.
                if (map.mapDrawer != null)
                {
                    foreach (IntVec3 c in map.AllCells)
                    {
                        if ((c.x % 17 == 0) && (c.z % 17 == 0))
                            map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Things | MapMeshFlagDefOf.Terrain);
                    }
                }
                Log.Message($"[RealisticBasesHSK] {phase} cleanup cleared {clearedPlants} late-spawned plant(s) and {clearedRuins} ruin(s) on {map.Parent?.Label ?? "settlement"}.");
            }
            if (phase == "First-tick")
            {
                // Diagnostic: verify whether any wild trees or non-faction buildings remain inside compound bounds.
                List<Building> fb = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                    .OfType<Building>().Where(b => b.Faction == faction && b.Spawned).ToList();
                if (fb.Count >= 10)
                {
                    int minX = fb.Min(b => b.Position.x), maxX = fb.Max(b => b.Position.x);
                    int minZ = fb.Min(b => b.Position.z), maxZ = fb.Max(b => b.Position.z);
                    int remainWild = 0;
                    var samples = new List<string>();
                    for (int x = minX; x <= maxX; x++)
                    {
                        for (int z = minZ; z <= maxZ; z++)
                        {
                            IntVec3 c = new IntVec3(x, 0, z);
                            List<Thing> tl = c.GetThingList(map);
                            for (int i = 0; i < tl.Count; i++)
                            {
                                if (tl[i] is Plant pl && !pl.sown && (pl.def.plant?.IsTree == true || c.Roofed(map)))
                                {
                                    remainWild++;
                                    if (samples.Count < 5)
                                        samples.Add($"{pl.def.defName}@{c}(type={pl.GetType().Name},sown={pl.sown})");
                                }
                            }
                        }
                    }
                    if (remainWild > 0)
                        Log.Warning($"[RealisticBasesHSK] First-tick audit on {map.Parent?.Label ?? "settlement"}: bounds=({minX}..{maxX},{minZ}..{maxZ}), remainWildTreesOrRoofed={remainWild}, samples=[{string.Join(", ", samples)}]");
                }
            }
        }
    }

    // Scales settlement garrison upward with player threat points while preserving RB's lower bound
    // and maximum room-packing cap (12), and scales equipment budget for HSK gear market values.
    internal sealed class HskSizingProvider : ISettlementSizingProvider
    {
        public int Priority => 10;

        public SettlementSizingOverride GetSizing(SettlementSizingContext context)
        {
            if (context == null) return null;
            SettlementSizingOverride result = new SettlementSizingOverride();
            bool changed = false;
            int targetRes = context.DefaultResidents;
            if (context.ThreatPoints > 0f)
            {
                // Neolithic lacks Shelf defs (floor-only stockpiles) and Medieval lacks powered compact workshops;
                // cap pre-industrial settlements so layout search fits cleanly even on rugged HSK terrain.
                int maxResidents = context.TechLevel <= TechLevel.Neolithic ? 8
                    : context.TechLevel == TechLevel.Medieval ? 10 : 12;
                int scaled = Mathf.Clamp(Mathf.RoundToInt(context.ThreatPoints / 250f), context.DefaultResidents, maxResidents);
                if (scaled > context.DefaultResidents)
                {
                    result.Residents = scaled;
                    targetRes = scaled;
                    changed = true;
                }
            }
            if (context.DefaultEquipmentBudget > 0 && context.DefaultResidents > 0)
            {
                float perResident = (float)context.DefaultEquipmentBudget / context.DefaultResidents;
                result.EquipmentBudget = Mathf.RoundToInt(targetRes * perResident * 1.4f);
                changed = true;
            }
            return changed ? result : null;
        }
    }

    // Supplies Combat Extended ammo (via cached CompAmmoUser reflection) to RB-spawned turrets, mortars, and defenders.
    // Not an ISettlementAmmoProvider: RB core and the HSK hooks call TrySupplyTurret/TrySupplyPawn directly.
    internal sealed class HskCombatExtendedAmmoProvider
    {
        // CE's NPC reload search cap is 40 cells; keep turret reserve ammo within 36 cells so crews can always reload.
        private const int MaxReserveDistanceSquared = 36 * 36;

        private static Type cachedAmmoCompType;
        private static PropertyInfo propUseAmmo;
        private static PropertyInfo propCurrentAmmo;
        private static PropertyInfo propProps;
        private static PropertyInfo propMagSize;
        private static PropertyInfo propCurMagCount;
        private static MethodInfo methodResetAmmoCount;
        private static FieldInfo fieldMagazineSize;
        private static FieldInfo fieldAmmoSet;
        private static FieldInfo fieldAmmoTypes;
        private static FieldInfo fieldLinkAmmo;

        public int Priority => 10;

        public bool TrySupplyTurret(Thing turret, Map map, Settlement settlement,
            IReadOnlyList<IntVec3> storageCells, Action<Thing> trackOwned)
        {
            if (turret == null || map == null) return false;
            Thing gun = AccessTools.Property(turret.GetType(), "Gun")?.GetValue(turret) as Thing
                ?? AccessTools.Field(turret.GetType(), "gun")?.GetValue(turret) as Thing;
            ThingWithComps compHost = (gun as ThingWithComps) ?? (turret as ThingWithComps);
            if (compHost == null) return false;

            ThingComp ammoComp = FindCompAmmoUser(compHost);
            if (ammoComp == null) return false;
            EnsureAmmoReflection(ammoComp.GetType());
            if (propUseAmmo?.GetValue(ammoComp) is bool useAmmo && !useAmmo) return false;

            EnsureLoaded(ammoComp, out ThingDef ammoDef, out int magSize);
            if (ammoDef == null) return true;

            bool isMortar = turret.def?.building?.IsMortar == true;
            int reserve = isMortar
                ? 12
                : (magSize <= 2
                    ? Mathf.Clamp(magSize * 4, 4, 8)
                    : Mathf.Clamp(magSize * 2, 20, Math.Max(20, ammoDef.stackLimit)));
            IntVec3 anchor = turret.InteractionCell.InBounds(map) ? turret.InteractionCell : turret.Position;

            int remaining = reserve;
            while (remaining > 0)
            {
                IntVec3 dropCell = PickDropCell(anchor, ammoDef, storageCells, map, settlement?.Faction ?? turret.Faction, isMortar);
                if (!dropCell.IsValid) break;
                int count = Math.Min(remaining, Math.Max(1, ammoDef.stackLimit));
                Thing stack = ThingMaker.MakeThing(ammoDef);
                stack.stackCount = count;
                Building_Storage targetShelf = dropCell.GetEdifice(map) as Building_Storage;
                ThingPlaceMode mode = targetShelf != null ? ThingPlaceMode.Direct : ThingPlaceMode.Near;
                if (!GenPlace.TryPlaceThing(stack, dropCell, map, mode, out Thing placed) && mode == ThingPlaceMode.Direct)
                    GenPlace.TryPlaceThing(stack, dropCell, map, ThingPlaceMode.Near, out placed);
                if (placed != null) trackOwned?.Invoke(placed);
                remaining -= count;
            }
            return true;
        }

        public bool TrySupplyPawn(Pawn pawn, Map map, Settlement settlement)
        {
            ThingWithComps primary = pawn?.equipment?.Primary;
            if (primary == null) return false;
            ThingComp ammoComp = FindCompAmmoUser(primary);
            if (ammoComp == null) return false;
            EnsureAmmoReflection(ammoComp.GetType());
            if (propUseAmmo?.GetValue(ammoComp) is bool useAmmo && !useAmmo) return false;

            EnsureLoaded(ammoComp, out ThingDef ammoDef, out int magSize);
            if (ammoDef == null || pawn.inventory?.innerContainer == null) return true;

            int existing = pawn.inventory.innerContainer.TotalStackCountOfDef(ammoDef);
            int target = Mathf.Clamp(magSize * 2, 10, Math.Max(10, ammoDef.stackLimit));
            int needed = target - existing;
            if (needed <= 0) return true;

            Thing stack = ThingMaker.MakeThing(ammoDef);
            stack.stackCount = Math.Min(needed, Math.Max(1, ammoDef.stackLimit));
            bool added = pawn.inventory.innerContainer.TryAdd(stack);
            if ((!added || stack.ParentHolder != pawn.inventory.innerContainer) && !stack.Destroyed)
                stack.Destroy();
            return true;
        }

        private static ThingComp FindCompAmmoUser(ThingWithComps thing)
        {
            if (thing?.AllComps == null) return null;
            for (int i = 0; i < thing.AllComps.Count; i++)
            {
                ThingComp c = thing.AllComps[i];
                if (c != null && c.GetType().Name == "CompAmmoUser") return c;
            }
            return null;
        }

        private static void EnsureAmmoReflection(Type t)
        {
            if (cachedAmmoCompType == t) return;
            cachedAmmoCompType = t;
            propUseAmmo = AccessTools.Property(t, "UseAmmo");
            propCurrentAmmo = AccessTools.Property(t, "CurrentAmmo");
            propProps = AccessTools.Property(t, "Props");
            propMagSize = AccessTools.Property(t, "MagSize");
            propCurMagCount = AccessTools.Property(t, "CurMagCount");
            methodResetAmmoCount = AccessTools.GetDeclaredMethods(t)
                .FirstOrDefault(m => m.Name == "ResetAmmoCount" && m.GetParameters().Length == 1);
            fieldMagazineSize = null;
            fieldAmmoSet = null;
            fieldAmmoTypes = null;
            fieldLinkAmmo = null;
        }

        private static void EnsureLoaded(ThingComp ammoComp, out ThingDef ammoDef, out int magSize)
        {
            ammoDef = propCurrentAmmo?.GetValue(ammoComp) as ThingDef;
            if (ammoDef == null)
            {
                object props = propProps?.GetValue(ammoComp) ?? ammoComp.props;
                if (props != null)
                {
                    if (fieldAmmoSet == null) fieldAmmoSet = AccessTools.Field(props.GetType(), "ammoSet");
                    object ammoSet = fieldAmmoSet?.GetValue(props);
                    if (ammoSet != null)
                    {
                        if (fieldAmmoTypes == null) fieldAmmoTypes = AccessTools.Field(ammoSet.GetType(), "ammoTypes");
                        if (fieldAmmoTypes?.GetValue(ammoSet) is IEnumerable types)
                        {
                            foreach (object link in types)
                            {
                                if (link == null) continue;
                                if (fieldLinkAmmo == null) fieldLinkAmmo = AccessTools.Field(link.GetType(), "ammo");
                                ammoDef = fieldLinkAmmo?.GetValue(link) as ThingDef;
                                if (ammoDef != null) break;
                            }
                        }
                    }
                }
            }

            object magObj = propMagSize?.GetValue(ammoComp);
            if (magObj == null && ammoComp.props != null)
            {
                if (fieldMagazineSize == null) fieldMagazineSize = AccessTools.Field(ammoComp.props.GetType(), "magazineSize");
                magObj = fieldMagazineSize?.GetValue(ammoComp.props);
            }
            magSize = magObj is int m && m > 0 ? m : 20;

            int cur = propCurMagCount?.GetValue(ammoComp) is int c ? c : 0;
            if (cur <= 0)
            {
                // CE's ResetAmmoCount(AmmoDef newAmmo = null) takes AmmoDef (subclass of ThingDef).
                if (methodResetAmmoCount != null)
                {
                    ParameterInfo p0 = methodResetAmmoCount.GetParameters()[0];
                    object arg = ammoDef != null && p0.ParameterType.IsInstanceOfType(ammoDef) ? (object)ammoDef : null;
                    methodResetAmmoCount.Invoke(ammoComp, new[] { arg });
                }
                else
                {
                    propCurrentAmmo?.SetValue(ammoComp, ammoDef);
                    propCurMagCount?.SetValue(ammoComp, magSize);
                }
                if (propCurMagCount?.GetValue(ammoComp) is int after && after <= 0 && ammoDef != null)
                {
                    propCurrentAmmo?.SetValue(ammoComp, ammoDef);
                    propCurMagCount?.SetValue(ammoComp, magSize);
                }
                if (ammoDef == null)
                    ammoDef = propCurrentAmmo?.GetValue(ammoComp) as ThingDef;
            }
        }

        private static IntVec3 PickDropCell(IntVec3 near, ThingDef ammoDef, IReadOnlyList<IntVec3> storageCells, Map map, Faction faction, bool isMortar)
        {
            // 1. Prefer an indoor storage shelf with free capacity from planned storageCells (nearby first, then anywhere in base).
            IntVec3 bestShelfNear = IntVec3.Invalid;
            int bestShelfNearDist = MaxReserveDistanceSquared + 1;
            IntVec3 bestShelfAny = IntVec3.Invalid;
            int bestShelfAnyDist = int.MaxValue;
            IntVec3 bestIndoorFloor = IntVec3.Invalid;
            int bestIndoorFloorDist = int.MaxValue;

            if (storageCells != null && storageCells.Count > 0)
            {
                for (int i = 0; i < storageCells.Count; i++)
                {
                    IntVec3 c = storageCells[i];
                    if (!c.InBounds(map)) continue;
                    int d2 = c.DistanceToSquared(near);
                    Building_Storage shelf = c.GetEdifice(map) as Building_Storage;
                    if (shelf != null)
                    {
                        if (!HasShelfCapacity(map, c, shelf, ammoDef)) continue;
                        if (d2 < bestShelfNearDist) { bestShelfNearDist = d2; bestShelfNear = c; }
                        if (d2 < bestShelfAnyDist) { bestShelfAnyDist = d2; bestShelfAny = c; }
                    }
                    else if (c.Standable(map) && c.GetEdifice(map) == null && c.Roofed(map) && d2 < bestIndoorFloorDist)
                    {
                        bestIndoorFloorDist = d2;
                        bestIndoorFloor = c;
                    }
                }
            }
            if (bestShelfNear.IsValid) return bestShelfNear;
            if (bestShelfAny.IsValid) return bestShelfAny;

            // 2. Scan all faction Building_Storage shelves on the map so upgraded turrets also stow ammo on shelves, not outdoors on grass.
            if (faction != null)
            {
                IntVec3 bestMapShelf = IntVec3.Invalid;
                int bestMapShelfDist = int.MaxValue;
                foreach (Building_Storage shelf in map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                    .OfType<Building_Storage>().Where(s => s.Faction == faction && s.Spawned))
                {
                    foreach (IntVec3 c in shelf.AllSlotCells())
                    {
                        if (!c.InBounds(map) || !HasShelfCapacity(map, c, shelf, ammoDef)) continue;
                        int d2 = c.DistanceToSquared(near);
                        if (d2 < bestMapShelfDist) { bestMapShelfDist = d2; bestMapShelf = c; }
                    }
                }
                if (bestMapShelf.IsValid) return bestMapShelf;
            }

            if (bestIndoorFloor.IsValid) return bestIndoorFloor;

            // 3. Only drop beside the gun for mortars (shells right by the mortar) or if the base has zero shelves/storage.
            return isMortar && near.InBounds(map) ? near : IntVec3.Invalid;
        }

        private static bool HasShelfCapacity(Map map, IntVec3 cell, Building_Storage shelf, ThingDef itemDef)
        {
            if (!cell.Walkable(map)) return false;
            if (itemDef != null && !shelf.GetStoreSettings().AllowedToAccept(itemDef)) return false;
            int maxItems = Math.Max(1, shelf.def?.building?.maxItemsInCell ?? 1);
            int curItems = 0;
            List<Thing> things = cell.GetThingList(map);
            for (int i = 0; i < things.Count; i++)
            {
                if (things[i].def.category == ThingCategory.Item)
                {
                    if (itemDef != null && things[i].def == itemDef && things[i].stackCount < itemDef.stackLimit)
                        return true;
                    curItems++;
                }
            }
            return curItems < maxItems;
        }
    }
}
