using System;
using System.Collections.Generic;
using System.Linq;
using RealisticBases.Api;
using RealisticBases.Planning;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RealisticBasesHSK
{
    // Post-spawn HSK layer on top of Realistic Bases settlements:
    // 1) Upgrades a share of Turret_MiniTurrets to HSK heavy/spacer turrets from DefensePoolDef, with CE ammo and power.
    // 2) Upgrades outer perimeter barricades to CE_Embrasure and adds a segmented CE_BarbedWire / chevalDeFrise belt.
    // 3) Adds manned MedievalTimes_Ballista and Medieval_Catapult emplacements with CE ammo on Medieval bases.
    internal static class HskPostSpawnUpgrades
    {
        public static void Apply(Map map, HskCombatExtendedAmmoProvider ammoProvider)
        {
            Settlement settlement = map?.Parent as Settlement;
            Faction faction = map?.ParentFaction;
            if (settlement == null || faction == null || faction.IsPlayer || !faction.def.humanlikeFaction) return;

            TechLevel tech = faction.def.techLevel;
            SettlementTechStageLevel stage = TechToStage(tech);
            // Pick one cohesive defense style per Industrial+ settlement (deterministic by settlement ID):
            // ~2/3 enclosed CE_Embrasure bunkers, ~1/3 reinforced sandbag/barricade trenches.
            // Pre-industrial settlements always use sandbags/barricades + chevalDeFrise (never steel embrasures).
            bool useEmbrasureDoctrine = tech >= TechLevel.Industrial && (Math.Abs(settlement.ID) % 3 != 2);

            int clearedPlants = ClearCompoundPlants(map, faction);
            int upgradedWalls = UpgradeWallsAndDoors(map, faction, tech);
            int pavedCells = PaveCompoundWalkways(map, faction, tech);
            int irrigation = tech >= TechLevel.Industrial ? InstallFarmIrrigation(map, faction) : 0;
            int upgradedTurrets = UpgradeTurrets(map, settlement, faction, stage, ammoProvider);
            int embrasures = UpgradeEmbrasures(map, faction, tech, useEmbrasureDoctrine);
            int obstacles = PlaceObstacleBelt(map, faction, tech);
            int siege = tech == TechLevel.Medieval ? PlaceMedievalSiege(map, settlement, faction, ammoProvider) : 0;
            FortGrid livingGrid = FortGrid.Build(map, faction);
            string livingSummary = HskLivingInteriors.Apply(map, faction, tech, livingGrid);
            List<ClassifiedRoom> classifiedRooms = HskRoomClassifier.ClassifyAll(map, faction);
            string economySummary = HskLivingEconomy.Apply(map, faction, tech, livingGrid, classifiedRooms);
            int roofsUpgraded = HskLivingInteriors.UpgradeRoofsAndFarmLighting(map, faction, tech, classifiedRooms);
            string rolesSummary = HskGarrisonRoles.Apply(map, settlement, faction, tech, classifiedRooms, ammoProvider);
            int movedAnimals = EjectWildAnimals(map, faction);
            string chokeSummary = HskChokepointMinelayer.Apply(map, faction, tech);
            string passAuditSummary = FortGrid.RunFinalPassabilityAudit(map, faction, tech);
            string vehicleSummary = HskVehicles.Apply(map, settlement, faction, tech, ammoProvider);

            if (clearedPlants + upgradedWalls + pavedCells + irrigation + upgradedTurrets + embrasures + obstacles + siege + movedAnimals > 0
                || !string.IsNullOrEmpty(livingSummary) || !string.IsNullOrEmpty(economySummary)
                || !string.IsNullOrEmpty(rolesSummary) || !string.IsNullOrEmpty(chokeSummary)
                || !string.IsNullOrEmpty(vehicleSummary))
            {
                map.powerNetManager.UpdatePowerNetsAndConnections_First();
                PowerAllTurrets(map, faction);
                map.reachability?.ClearCache();
                string vehiclePart = string.IsNullOrEmpty(vehicleSummary) ? string.Empty : vehicleSummary + ", ";
                Log.Message($"[RealisticBasesHSK] Post-spawn on {settlement.Label} ({tech}, embrasuresDoctrine={useEmbrasureDoctrine}): clearedPlants={clearedPlants}, walls/doors={upgradedWalls}, paved/plowed={pavedCells}, irrigation={irrigation}, turrets={upgradedTurrets}, embrasures/traps={embrasures}, obstacles={obstacles}, siege={siege}, {livingSummary}, roofs={roofsUpgraded}, {economySummary}, {rolesSummary}, {chokeSummary}, {passAuditSummary}, {vehiclePart}movedAnimals={movedAnimals}");
            }
        }

        // Replaces wooden walls on Medieval+ bases with tech-appropriate stone/concrete/plasteel,
        // and upgrades doors by tech level (Medieval: wooden doors; Industrial: metal MDoor/Steel; Spacer+: electric Autodoor in Plasteel/Titanium/Steel).
        // Never creates stone doors, and never leaves wooden doors on Industrial+ bases.
        private static int UpgradeWallsAndDoors(Map map, Faction faction, TechLevel tech)
        {
            if (tech < TechLevel.Medieval) return 0;
            List<Building> targets = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                .OfType<Building>()
                .Where(b => b.Faction == faction && (
                    (b.def == ThingDefOf.Wall && b.Stuff != null && (b.Stuff == ThingDefOf.WoodLog || b.Stuff.stuffProps?.categories?.Contains(StuffCategoryDefOf.Woody) == true))
                    || b is Building_Door))
                .ToList();
            if (targets.Count == 0) return 0;

            int replaced = 0;
            HashSet<IntVec3> preQueuedCollapses = map.roofCollapseBuffer != null
                ? new HashSet<IntVec3>(map.roofCollapseBuffer.CellsMarkedToCollapse)
                : null;
            foreach (Building b in targets)
            {
                if (!b.Spawned || b.Destroyed) continue;
                bool isDoor = b is Building_Door;
                ThingDef targetDef = isDoor ? PickDoorDef(tech, b.def) : b.def;
                ThingDef targetStuff = isDoor ? PickDoorStuff(targetDef, tech) : PickWallStuff(targetDef, tech);
                if (targetDef == null) continue;
                if (targetDef.MadeFromStuff && targetStuff == null) continue;
                if (targetDef == b.def && targetStuff == b.Stuff) continue;

                IntVec3 pos = b.Position;
                Rot4 rot = b.Rotation;
                RoofDef roof = map.roofGrid.RoofAt(pos);
                b.Destroy(DestroyMode.Vanish);
                Thing nb = ThingMaker.MakeThing(targetDef, targetDef.MadeFromStuff ? targetStuff : null);
                nb.SetFaction(faction);
                GenSpawn.Spawn(nb, pos, map, rot);
                if (roof != null && map.roofGrid.RoofAt(pos) == null) map.roofGrid.SetRoof(pos, roof);
                replaced++;
            }
            if (replaced > 0 && map.roofCollapseBuffer != null && preQueuedCollapses != null)
            {
                List<IntVec3> marked = map.roofCollapseBuffer.CellsMarkedToCollapse;
                for (int i = marked.Count - 1; i >= 0; i--)
                {
                    if (!preQueuedCollapses.Contains(marked[i]))
                        marked.RemoveAt(i);
                }
            }
            return replaced;
        }

        private static ThingDef PickDoorDef(TechLevel tech, ThingDef current)
        {
            // Keep multi-cell custom gates intact if any exist; only upgrade standard 1x1 doors.
            if (current != null && (current.size.x > 1 || current.size.z > 1)) return current;
            if (tech >= TechLevel.Spacer)
                return DefDatabase<ThingDef>.GetNamedSilentFail("Autodoor") ?? DefDatabase<ThingDef>.GetNamedSilentFail("MDoor") ?? ThingDefOf.Door;
            if (tech >= TechLevel.Industrial)
                return DefDatabase<ThingDef>.GetNamedSilentFail("MDoor") ?? ThingDefOf.Door;
            return ThingDefOf.Door;
        }

        private static ThingDef PickDoorStuff(ThingDef doorDef, TechLevel tech)
        {
            if (doorDef == null || !doorDef.MadeFromStuff) return null;
            List<ThingDef> allowed = GenStuff.AllowedStuffsFor(doorDef).ToList();
            var wanted = new List<string>();
            if (tech >= TechLevel.Spacer)
                wanted.AddRange(new[] { "Plasteel", "TitaniumBar", "Titanium", "Steel", "AluminiumBar" });
            else if (tech >= TechLevel.Industrial)
                wanted.AddRange(new[] { "Steel", "IronBar", "AluminiumBar", "Plasteel" });
            else // Medieval: wooden doors (fast to open, visually distinct on stone walls; never stone!)
                wanted.AddRange(new[] { "WoodLog", "WoodPlank", "IronBar", "Steel" });

            foreach (string name in wanted)
            {
                ThingDef s = allowed.FirstOrDefault(a => a.defName == name);
                if (s != null) return s;
            }
            // Fallback: pick any metallic stuff on Industrial+ (never stony/woody).
            if (tech >= TechLevel.Industrial)
                return allowed.FirstOrDefault(a => a.stuffProps?.categories?.Contains(StuffCategoryDefOf.Metallic) == true);
            return allowed.FirstOrDefault(a => a.stuffProps?.categories?.Contains(StuffCategoryDefOf.Woody) == true) ?? allowed.FirstOrDefault();
        }

        private static ThingDef PickWallStuff(ThingDef def, TechLevel tech)
        {
            List<ThingDef> allowed = GenStuff.AllowedStuffsFor(def).ToList();
            var wanted = new List<string>();
            if (tech >= TechLevel.Spacer)
                wanted.AddRange(new[] { "ReinforcedConcrete", "Plasteel", "BlocksGranite", "Steel" });
            else if (tech >= TechLevel.Industrial)
                wanted.AddRange(new[] { "ReinforcedConcrete", "BlocksGranite", "BlocksLimestone", "Steel" });
            else // Medieval: stone keep walls
                wanted.AddRange(new[] { "BlocksGranite", "BlocksLimestone", "BlocksSandstone", "BlocksSlate" });

            foreach (string name in wanted)
            {
                ThingDef s = allowed.FirstOrDefault(a => a.defName == name);
                if (s != null) return s;
            }
            return null;
        }

        // Paves clean walkways connecting doors and gates across the compound courtyard, plus unfloored indoor rooms,
        // without ever overwriting sown crops, water, or existing constructed floors.
        private static int PaveCompoundWalkways(Map map, Faction faction, TechLevel tech)
        {
            TerrainDef pathTerrain = PickPathTerrain(tech);
            TerrainDef roomTerrain = PickRoomTerrain(tech);
            if (pathTerrain == null) return 0;

            List<Building> edifices = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                .OfType<Building>().Where(b => b.Faction == faction && b.def.IsEdifice()).ToList();
            if (edifices.Count < 15) return 0;

            // Collect cells with sown crops so we plow them into HSK SoilTilled and never pave over farms.
            HashSet<IntVec3> farmCells = new HashSet<IntVec3>(map.listerThings.ThingsInGroup(ThingRequestGroup.Plant)
                .OfType<Plant>().Where(p => p.sown).Select(p => p.Position));
            TerrainDef plowedSoil = DefDatabase<TerrainDef>.GetNamedSilentFail("SoilTilled");

            int paved = 0;
            int minX = Math.Max(1, edifices.Min(b => b.Position.x));
            int maxX = Math.Min(map.Size.x - 2, edifices.Max(b => b.Position.x));
            int minZ = Math.Max(1, edifices.Min(b => b.Position.z));
            int maxZ = Math.Min(map.Size.z - 2, edifices.Max(b => b.Position.z));

            // 0. Plow all farm cells (sown crops & growing zones) into HSK SoilTilled.
            if (plowedSoil != null)
            {
                for (int x = minX - 2; x <= maxX + 2; x++)
                {
                    for (int z = minZ - 2; z <= maxZ + 2; z++)
                    {
                        IntVec3 c = new IntVec3(x, 0, z);
                        if (!c.InBounds(map)) continue;
                        bool isFarm = farmCells.Contains(c) || map.zoneManager.ZoneAt(c) is Zone_Growing;
                        if (!isFarm) continue;
                        farmCells.Add(c);
                        TerrainDef cur = c.GetTerrain(map);
                        if (cur != null && cur != plowedSoil && !cur.IsWater && !cur.layerable && cur.fertility > 0f)
                        {
                            map.terrainGrid.SetTerrain(c, plowedSoil);
                            paved++;
                        }
                    }
                }
            }

            // 1. Industrial+ bases get full flooring across the entire compound interior (rooms + courtyards), except farms.
            //    Fall back to Concrete (Light affordance) on soft soil/mud where Heavy PavedTile cannot be placed.
            TerrainDef lightFallback = DefDatabase<TerrainDef>.GetNamedSilentFail("Concrete");
            if (tech >= TechLevel.Industrial)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    for (int z = minZ; z <= maxZ; z++)
                    {
                        IntVec3 c = new IntVec3(x, 0, z);
                        if (!c.InBounds(map) || c.InNoBuildEdgeArea(map)) continue;
                        if (farmCells.Contains(c) || map.zoneManager.ZoneAt(c) is Zone_Growing) continue;
                        Room room = c.GetRoom(map);
                        bool indoor = c.Roofed(map) && room != null && !room.PsychologicallyOutdoors;
                        TerrainDef want = indoor ? (roomTerrain ?? pathTerrain) : pathTerrain;
                        if (want != null && CanPave(map, c, want))
                        {
                            map.terrainGrid.SetTerrain(c, want);
                            paved++;
                        }
                        else if (lightFallback != null && CanPave(map, c, lightFallback))
                        {
                            map.terrainGrid.SetTerrain(c, lightFallback);
                            paved++;
                        }
                    }
                }
            }
            else if (roomTerrain != null)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    for (int z = minZ; z <= maxZ; z++)
                    {
                        IntVec3 c = new IntVec3(x, 0, z);
                        if (!c.Roofed(map) || farmCells.Contains(c)) continue;
                        Room room = c.GetRoom(map);
                        if (room == null || room.PsychologicallyOutdoors) continue;
                        if (map.zoneManager.ZoneAt(c) is Zone_Growing) continue;
                        if (CanPave(map, c, roomTerrain)) { map.terrainGrid.SetTerrain(c, roomTerrain); paved++; }
                    }
                }
            }

            // 2. Pave 3x3 entry pads around every door and 2-cell-wide L-walkways linking nearby doors across the yard.
            List<IntVec3> doors = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                .OfType<Building_Door>().Where(d => d.Faction == faction).Select(d => d.Position).ToList();
            foreach (IntVec3 d in doors)
            {
                for (int dx = -1; dx <= 1; dx++)
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        IntVec3 c = new IntVec3(d.x + dx, 0, d.z + dz);
                        if (c.InBounds(map) && !farmCells.Contains(c) && c.GetEdifice(map) == null
                            && !(map.zoneManager.ZoneAt(c) is Zone_Growing) && CanPave(map, c, pathTerrain))
                        {
                            map.terrainGrid.SetTerrain(c, pathTerrain);
                            paved++;
                        }
                    }
            }

            // Connect each door to its nearest neighbor door (within 24 cells) with an orthogonal 2-cell walkway.
            for (int i = 0; i < doors.Count; i++)
            {
                IntVec3 a = doors[i];
                IntVec3 best = IntVec3.Invalid;
                int bestDist = 24 * 24;
                for (int j = 0; j < doors.Count; j++)
                {
                    if (i == j) continue;
                    int d2 = a.DistanceToSquared(doors[j]);
                    if (d2 > 4 && d2 < bestDist) { bestDist = d2; best = doors[j]; }
                }
                if (!best.IsValid) continue;
                int x = a.x, z = a.z;
                while (x != best.x)
                {
                    paved += TryPavePathCell(map, new IntVec3(x, 0, z), pathTerrain, farmCells);
                    paved += TryPavePathCell(map, new IntVec3(x, 0, z + 1), pathTerrain, farmCells);
                    x += Math.Sign(best.x - x);
                }
                while (z != best.z)
                {
                    paved += TryPavePathCell(map, new IntVec3(x, 0, z), pathTerrain, farmCells);
                    paved += TryPavePathCell(map, new IntVec3(x + 1, 0, z), pathTerrain, farmCells);
                    z += Math.Sign(best.z - z);
                }
            }
            return paved;
        }

        // Installs Dubs Bad Hygiene farm irrigation (IrrigationSprinkler, WaterWellInlet, ElectricPump, WaterTowerS,
        // and underground waterPipe plumbing) on Industrial+ settlement farms.
        private static int InstallFarmIrrigation(Map map, Faction faction)
        {
            ThingDef sprinklerDef = DefDatabase<ThingDef>.GetNamedSilentFail("IrrigationSprinkler");
            ThingDef pipeDef = DefDatabase<ThingDef>.GetNamedSilentFail("sewagePipeHidden")
                ?? DefDatabase<ThingDef>.GetNamedSilentFail("sewagePipeStuff")
                ?? DefDatabase<ThingDef>.GetNamedSilentFail("waterPipe");
            if (sprinklerDef == null || pipeDef == null) return 0;

            List<IntVec3> farmCells = map.listerThings.ThingsInGroup(ThingRequestGroup.Plant)
                .OfType<Plant>().Where(p => p.sown).Select(p => p.Position).Distinct().ToList();
            if (farmCells.Count < 16) return 0;

            int minX = farmCells.Min(c => c.x);
            int maxX = farmCells.Max(c => c.x);
            int minZ = farmCells.Min(c => c.z);
            int maxZ = farmCells.Max(c => c.z);
            var farmSet = new HashSet<IntVec3>(farmCells);

            // Place IrrigationSprinklers on a clean ~10-cell grid inside the farm.
            var sprinklers = new List<IntVec3>();
            int stepX = Math.Max(8, (maxX - minX + 1) / Math.Max(1, (maxX - minX + 10) / 10));
            int stepZ = Math.Max(8, (maxZ - minZ + 1) / Math.Max(1, (maxZ - minZ + 10) / 10));
            int startX = minX + Math.Min(4, (maxX - minX) / 2);
            int startZ = minZ + Math.Min(4, (maxZ - minZ) / 2);

            int placed = 0;
            for (int x = startX; x <= maxX; x += stepX)
            {
                for (int z = startZ; z <= maxZ; z += stepZ)
                {
                    IntVec3 c = new IntVec3(x, 0, z);
                    if (!farmSet.Contains(c) || !c.InBounds(map) || c.InNoBuildEdgeArea(map)) continue;
                    if (c.GetEdifice(map) != null || c.GetTerrain(map).IsWater) continue;
                    // Clear only the single crop plant directly under the sprinkler.
                    List<Thing> things = c.GetThingList(map);
                    for (int ti = things.Count - 1; ti >= 0; ti--)
                        if (things[ti] is Plant pl) pl.Destroy(DestroyMode.Vanish);

                    Thing sp = ThingMaker.MakeThing(sprinklerDef, sprinklerDef.MadeFromStuff ? StrongStuff(sprinklerDef, faction) : null);
                    sp.SetFaction(faction);
                    GenSpawn.Spawn(sp, c, map, Rot4.North);
                    sprinklers.Add(c);
                    placed++;
                }
            }
            if (sprinklers.Count == 0) return 0;

            // Place WaterWellInlet, ElectricPump, and WaterTowerS on open ground beside the farm.
            var plumbingNodes = new List<IntVec3>(sprinklers);
            IntVec3 farmEdge = new IntVec3((minX + maxX) / 2, 0, minZ - 2);
            ThingDef wellDef = DefDatabase<ThingDef>.GetNamedSilentFail("WaterWellInlet");
            ThingDef pumpDef = DefDatabase<ThingDef>.GetNamedSilentFail("ElectricPump");
            ThingDef towerDef = DefDatabase<ThingDef>.GetNamedSilentFail("WaterTowerS");

            if (TrySpawnPlumbingUtility(map, faction, wellDef, farmEdge, farmSet, out IntVec3 wellPos))
            {
                plumbingNodes.Add(wellPos);
                placed++;
                if (TrySpawnPlumbingUtility(map, faction, pumpDef, wellPos, farmSet, out IntVec3 pumpPos))
                {
                    plumbingNodes.Add(pumpPos);
                    placed++;
                    // Wire ElectricPump into the base power grid so water actually pumps into the tower & sprinklers.
                    ThingDef conduitDef = DefDatabase<ThingDef>.GetNamedSilentFail("HiddenConduit")
                        ?? DefDatabase<ThingDef>.GetNamedSilentFail("PowerConduit");
                    if (conduitDef != null)
                    {
                        Building nearestPower = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                            .OfType<Building>()
                            .Where(b => b.Faction == faction && b.Spawned && b.Position != pumpPos && b.TryGetComp<CompPowerTransmitter>() != null)
                            .OrderBy(b => b.Position.DistanceToSquared(pumpPos))
                            .FirstOrDefault();
                        if (nearestPower != null)
                            LayPipeLine(map, faction, conduitDef, null, pumpPos, nearestPower.Position);
                    }
                }
                if (TrySpawnPlumbingUtility(map, faction, towerDef, wellPos, farmSet, out IntVec3 towerPos))
                {
                    plumbingNodes.Add(towerPos);
                    placed++;
                    PrefillWaterTower(map, towerPos);
                }
            }

            // Connect all plumbing nodes with orthogonal underground waterPipe runs.
            ThingDef pipeStuff = pipeDef.MadeFromStuff ? (DefDatabase<ThingDef>.GetNamedSilentFail("Steel") ?? StrongStuff(pipeDef, faction)) : null;
            for (int i = 1; i < plumbingNodes.Count; i++)
            {
                placed += LayPipeLine(map, faction, pipeDef, pipeStuff, plumbingNodes[i - 1], plumbingNodes[i]);
            }
            return placed;
        }

        private static bool TrySpawnPlumbingUtility(Map map, Faction faction, ThingDef def, IntVec3 near, HashSet<IntVec3> farmSet, out IntVec3 placedAt)
        {
            placedAt = IntVec3.Invalid;
            if (def == null) return false;
            if (!CellFinder.TryFindRandomCellNear(near, map, 10, c =>
            {
                foreach (IntVec3 rc in GenAdj.OccupiedRect(c, Rot4.North, def.size))
                {
                    if (!rc.InBounds(map) || rc.InNoBuildEdgeArea(map) || !rc.Standable(map) || rc.Roofed(map)) return false;
                    if (farmSet.Contains(rc) || rc.GetEdifice(map) != null || rc.GetTerrain(map).IsWater) return false;
                    if (!rc.SupportsStructureType(map, def.terrainAffordanceNeeded)) return false;
                }
                return true;
            }, out IntVec3 spot))
            {
                return false;
            }
            foreach (IntVec3 rc in GenAdj.OccupiedRect(spot, Rot4.North, def.size))
            {
                List<Thing> things = rc.GetThingList(map);
                for (int ti = things.Count - 1; ti >= 0; ti--)
                    if (things[ti] is Plant pl && !pl.sown) pl.Destroy(DestroyMode.Vanish);
            }
            ThingDef stuff = def.MadeFromStuff ? (DefDatabase<ThingDef>.GetNamedSilentFail("Steel") ?? StrongStuff(def, faction)) : null;
            Thing t = ThingMaker.MakeThing(def, stuff);
            t.SetFaction(faction);
            GenSpawn.Spawn(t, spot, map, Rot4.North);
            placedAt = spot;
            return true;
        }

        // Pre-fills a spawned Dubs Bad Hygiene WaterTowerS via reflection so an active settlement starts with water
        // in its pipes and never shows blinking "no water" alerts on toilets/showers/sprinklers at map entry.
        internal static void PrefillWaterTower(Map map, IntVec3 towerPos)
        {
            if (map == null || !towerPos.InBounds(map)) return;
            Building b = towerPos.GetEdifice(map);
            if (b == null || b.AllComps == null) return;
            for (int i = 0; i < b.AllComps.Count; i++)
            {
                ThingComp comp = b.AllComps[i];
                if (comp == null || comp.GetType().Name != "CompWaterStorage") continue;
                try
                {
                    var tr = HarmonyLib.Traverse.Create(comp);
                    float cap = 1000f;
                    if (comp.props != null)
                    {
                        var pt = HarmonyLib.Traverse.Create(comp.props);
                        if (pt.Field("WaterStorageCap").FieldExists())
                            cap = pt.Field("WaterStorageCap").GetValue<float>();
                    }
                    if (cap <= 0f) cap = 1000f;
                    if (tr.Field("WaterStorage").FieldExists())
                        tr.Field("WaterStorage").SetValue(cap);
                    else if (tr.Property("WaterStorage").PropertyExists())
                        tr.Property("WaterStorage").SetValue(cap);
                }
                catch { }
            }
        }

        private static int LayPipeLine(Map map, Faction faction, ThingDef pipeDef, ThingDef pipeStuff, IntVec3 from, IntVec3 to)
        {
            int laid = 0;
            int x = from.x, z = from.z;
            void TryLay(IntVec3 c)
            {
                if (!c.InBounds(map) || c.InNoBuildEdgeArea(map) || c.GetTerrain(map).IsWater) return;
                if (c.GetEdifice(map) != null) return;
                List<Thing> things = c.GetThingList(map);
                for (int i = 0; i < things.Count; i++)
                    if (things[i].def == pipeDef) return;
                Thing p = ThingMaker.MakeThing(pipeDef, pipeStuff);
                p.SetFaction(faction);
                GenSpawn.Spawn(p, c, map, Rot4.North);
                laid++;
            }
            TryLay(from);
            while (x != to.x) { x += Math.Sign(to.x - x); TryLay(new IntVec3(x, 0, z)); }
            while (z != to.z) { z += Math.Sign(to.z - z); TryLay(new IntVec3(x, 0, z)); }
            return laid;
        }

        private static int TryPavePathCell(Map map, IntVec3 c, TerrainDef terrain, HashSet<IntVec3> farmCells)
        {
            if (!c.InBounds(map) || farmCells.Contains(c) || c.GetEdifice(map) != null) return 0;
            if (map.zoneManager.ZoneAt(c) is Zone_Growing) return 0;
            if (!CanPave(map, c, terrain)) return 0;
            map.terrainGrid.SetTerrain(c, terrain);
            return 1;
        }

        private static bool CanPave(Map map, IntVec3 c, TerrainDef target)
        {
            if (target == null) return false;
            TerrainDef cur = c.GetTerrain(map);
            TerrainAffordanceDef needed = target.terrainAffordanceNeeded ?? TerrainAffordanceDefOf.Light;
            if (cur == null || cur.IsWater || cur.affordances == null || !cur.affordances.Contains(needed)) return false;
            // Do not overwrite already constructed floors (tile, concrete, wood planks, etc.).
            if (cur.layerable) return false;
            return true;
        }

        private static TerrainDef PickPathTerrain(TechLevel tech)
        {
            if (tech >= TechLevel.Spacer) return DefDatabase<TerrainDef>.GetNamedSilentFail("PavedTile") ?? DefDatabase<TerrainDef>.GetNamedSilentFail("Concrete");
            if (tech >= TechLevel.Industrial) return DefDatabase<TerrainDef>.GetNamedSilentFail("Concrete") ?? DefDatabase<TerrainDef>.GetNamedSilentFail("PavedTile");
            if (tech >= TechLevel.Medieval) return DefDatabase<TerrainDef>.GetNamedSilentFail("FlagstoneGranite") ?? DefDatabase<TerrainDef>.GetNamedSilentFail("FlagstoneLimestone");
            return DefDatabase<TerrainDef>.GetNamedSilentFail("PackedDirt");
        }

        private static TerrainDef PickRoomTerrain(TechLevel tech)
        {
            if (tech >= TechLevel.Spacer) return DefDatabase<TerrainDef>.GetNamedSilentFail("MetalTile") ?? DefDatabase<TerrainDef>.GetNamedSilentFail("PavedTile");
            if (tech >= TechLevel.Industrial) return DefDatabase<TerrainDef>.GetNamedSilentFail("Concrete");
            if (tech >= TechLevel.Medieval) return DefDatabase<TerrainDef>.GetNamedSilentFail("FlagstoneGranite") ?? DefDatabase<TerrainDef>.GetNamedSilentFail("FlagstoneSandstone");
            return null;
        }

        // Moves any wild animals that spawned inside walls, doors, or the compound interior safely outside the perimeter.
        private static int EjectWildAnimals(Map map, Faction faction)
        {
            List<Building> edifices = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                .OfType<Building>().Where(b => b.Faction == faction && b.def.IsEdifice()).ToList();
            if (edifices.Count < 10) return 0;

            int minX = edifices.Min(b => b.Position.x) - 2;
            int maxX = edifices.Max(b => b.Position.x) + 2;
            int minZ = edifices.Min(b => b.Position.z) - 2;
            int maxZ = edifices.Max(b => b.Position.z) + 2;

            List<Pawn> trapped = map.mapPawns.AllPawnsSpawned
                .Where(p => p.Faction == null && p.RaceProps?.Animal == true
                    && p.Position.x >= minX && p.Position.x <= maxX && p.Position.z >= minZ && p.Position.z <= maxZ)
                .ToList();
            int moved = 0;
            foreach (Pawn a in trapped)
            {
                IntVec3 outside = new IntVec3(Math.Max(6, minX - 10), 0, Math.Max(6, minZ - 10));
                if (CellFinder.TryFindRandomCellNear(outside, map, 16,
                    c => c.InBounds(map) && c.Standable(map) && c.GetEdifice(map) == null
                        && (c.x < minX - 3 || c.x > maxX + 3 || c.z < minZ - 3 || c.z > maxZ + 3),
                    out IntVec3 dest))
                {
                    a.Position = dest;
                    a.Notify_Teleported(endCurrentJob: true, resetTweenedPos: true);
                    moved++;
                }
            }
            return moved;
        }

        // Clears ALL wild non-sown plants on building cells and inside roofed rooms, plus all trees/tall bushes
        // across the compound and a 4-cell outer firing lane. Iterates GetThingList (not GetPlant) because HSK
        // cells can hold grass + a tree simultaneously. Never touches sown crops.
        internal static int ClearCompoundPlants(Map map, Faction faction)
        {
            List<Building> buildings = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                .OfType<Building>().Where(b => b.Faction == faction).ToList();
            if (buildings.Count < 10) return 0;

            int minX = Math.Max(0, buildings.Min(b => b.Position.x) - 4);
            int maxX = Math.Min(map.Size.x - 1, buildings.Max(b => b.Position.x) + 4);
            int minZ = Math.Max(0, buildings.Min(b => b.Position.z) - 4);
            int maxZ = Math.Min(map.Size.z - 1, buildings.Max(b => b.Position.z) + 4);

            int cleared = 0;
            for (int x = minX; x <= maxX; x++)
            {
                for (int z = minZ; z <= maxZ; z++)
                {
                    IntVec3 c = new IntVec3(x, 0, z);
                    List<Thing> things = c.GetThingList(map);
                    bool hasBuilding = false;
                    for (int ti = 0; ti < things.Count; ti++)
                    {
                        if (things[ti] is Building) { hasBuilding = true; break; }
                    }
                    bool roofed = c.Roofed(map);
                    TerrainDef terr = c.GetTerrain(map);
                    bool pavedOrFloor = terr != null && terr.layerable && terr.defName != "SoilTilled";
                    Room room = c.GetRoom(map);
                    bool insideRoom = room != null && !room.PsychologicallyOutdoors && !room.TouchesMapEdge
                        && !(map.zoneManager?.ZoneAt(c) is Zone_Growing) && !(c.GetEdifice(map) is Building_PlantGrower);
                    for (int ti = things.Count - 1; ti >= 0; ti--)
                    {
                        if (!(things[ti] is Plant p)) continue;
                        if (p.sown && !insideRoom) continue;
                        if (!hasBuilding && !roofed && !pavedOrFloor && !insideRoom && (p.def.defName == "Plant_TreeAnima" || p.def.defName == "Plant_TreeGauranlen" || p.def.defName == "Plant_TreePolux"))
                            continue;
                        bool isTreeOrTall = p.def.plant?.IsTree == true || p.def.fillPercent >= 0.15f;
                        if (hasBuilding || roofed || pavedOrFloor || insideRoom || isTreeOrTall)
                        {
                            p.Destroy(DestroyMode.Vanish);
                            cleared++;
                        }
                    }
                }
            }
            return cleared;
        }

        // Clears factionless ruins/junk/barricades spawned by late GenSteps (e.g. ScatterRuinsSimple at order 750
        // with ignoreUsedRects=true, AncientFences/AncientJunkClusters at order 960) overlapping compound structures.
        internal static int ClearCompoundRuins(Map map, Faction faction)
        {
            List<Building> factionBuildings = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                .OfType<Building>().Where(b => b.Faction == faction && b.Spawned).ToList();
            if (factionBuildings.Count < 10) return 0;

            int minX = Math.Max(0, factionBuildings.Min(b => b.Position.x) - 3);
            int maxX = Math.Min(map.Size.x - 1, factionBuildings.Max(b => b.Position.x) + 3);
            int minZ = Math.Max(0, factionBuildings.Min(b => b.Position.z) - 3);
            int maxZ = Math.Min(map.Size.z - 1, factionBuildings.Max(b => b.Position.z) + 3);

            int cleared = 0;
            for (int x = minX; x <= maxX; x++)
            {
                for (int z = minZ; z <= maxZ; z++)
                {
                    IntVec3 c = new IntVec3(x, 0, z);
                    List<Thing> things = c.GetThingList(map);
                    for (int ti = things.Count - 1; ti >= 0; ti--)
                    {
                        if (!(things[ti] is Building b) || !b.Spawned) continue;
                        if (b.Faction == faction) continue;
                        if (b.Faction != null && b.Faction != Faction.OfAncients && b.Faction != Faction.OfAncientsHostile) continue;
                        if (b.def.mineable || b.def.building?.isNaturalRock == true || b.def.IsSmoothed) continue;
                        if (!b.def.destroyable || b is IThingHolder || b.def == ThingDefOf.SteamGeyser) continue;
                        b.Destroy(DestroyMode.Vanish);
                        cleared++;
                    }
                }
            }
            return cleared;
        }

        private static SettlementTechStageLevel TechToStage(TechLevel tech)
        {
            if (tech >= TechLevel.Spacer) return SettlementTechStageLevel.Spacer;
            if (tech == TechLevel.Industrial) return SettlementTechStageLevel.IndustrialLate;
            if (tech == TechLevel.Medieval) return SettlementTechStageLevel.Medieval;
            return SettlementTechStageLevel.Neolithic;
        }

        private static int UpgradeTurrets(Map map, Settlement settlement, Faction faction,
            SettlementTechStageLevel stage, HskCombatExtendedAmmoProvider ammoProvider)
        {
            if (stage < SettlementTechStageLevel.IndustrialEarly) return 0;
            List<ThingDef> pool = DefDatabase<DefensePoolDef>.AllDefsListForReading
                .Where(d => d != null && d.Matches(faction, faction?.def?.techLevel ?? TechLevel.Undefined))
                .OrderByDescending(d => d.priority).ThenBy(d => d.defName, StringComparer.Ordinal)
                .SelectMany(d => d.turrets ?? Enumerable.Empty<string>())
                .Where(n => n != "Turret_MiniTurret")
                .Distinct(StringComparer.Ordinal)
                .Select(n => DefDatabase<ThingDef>.GetNamedSilentFail(n))
                .Where(d => d != null && d.building?.IsTurret == true && !d.building.IsMortar && GetTurretMinRange(d) <= 8f)
                .ToList();
            if (pool.Count == 0) return 0;

            List<Building> minis = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                .OfType<Building>()
                .Where(b => b.Faction == faction && b.def.defName == "Turret_MiniTurret")
                .OrderBy(b => b.Position.x).ThenBy(b => b.Position.z)
                .ToList();
            if (minis.Count <= 2) return 0;

            List<IntVec3> storageCells = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                .Where(t => t.Faction == faction && t is Building_Storage)
                .SelectMany(t => t.OccupiedRect().Cells).Distinct().ToList();
            List<Building> allEdifices = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                .OfType<Building>().Where(b => b.Faction == faction && b.def.IsEdifice()).ToList();
            IntVec3 compoundCenter = allEdifices.Count > 0
                ? new IntVec3((int)allEdifices.Average(b => b.Position.x), 0, (int)allEdifices.Average(b => b.Position.z))
                : map.Center;

            // Keep ~1/3 as mini-turrets for close-in volume of fire; upgrade the rest to heavy/spacer HSK turrets.
            int toUpgrade = Math.Max(1, (minis.Count * 2) / 3);
            var headroomByNet = new Dictionary<PowerNet, float>();
            int upgraded = 0;
            for (int i = 0; i < minis.Count && upgraded < toUpgrade; i++)
            {
                Building mini = minis[i];
                if (!mini.Spawned || mini.Destroyed) continue;
                IntVec3 pos = mini.Position;
                Rot4 rot = mini.Rotation;

                // Try pool candidates in round-robin order; prefer ones whose footprint fits cleanly and whose net has live power headroom.
                PowerNet net = mini.TryGetComp<CompPowerTrader>()?.PowerNet;
                float oldWatts = mini.def.GetCompProperties<CompProperties_Power>()?.PowerConsumption ?? 0f;
                float headroom = float.MaxValue;
                if (net != null)
                {
                    if (!headroomByNet.TryGetValue(net, out headroom))
                    {
                        headroom = NetHeadroomWatts(net);
                        headroomByNet[net] = headroom;
                    }
                }
                ThingDef chosen = null;
                float chosenDelta = 0f;
                for (int k = 0; k < pool.Count; k++)
                {
                    ThingDef cand = pool[(upgraded + k) % pool.Count];
                    float newWatts = cand.GetCompProperties<CompProperties_Power>()?.PowerConsumption ?? 0f;
                    float delta = Math.Max(0f, newWatts - oldWatts);
                    if (delta > headroom) continue;
                    if (FitsReplacing(map, pos, rot, cand, mini))
                    {
                        chosen = cand;
                        chosenDelta = delta;
                        break;
                    }
                }
                if (chosen == null) continue;

                // Clear any wild plants or low cover (Barricade/Sandbags) in the footprint when placing a larger turret.
                foreach (IntVec3 c in GenAdj.OccupiedRect(pos, rot, chosen.size))
                {
                    Plant p = c.GetPlant(map);
                    if (p != null) p.Destroy();
                    if (chosen.size.x > 1 || chosen.size.z > 1)
                    {
                        List<Thing> things = c.GetThingList(map);
                        for (int ti = things.Count - 1; ti >= 0; ti--)
                        {
                            if (things[ti] is Building cover && cover != mini && IsClearableCover(cover))
                                cover.Destroy(DestroyMode.Vanish);
                        }
                    }
                }

                mini.Destroy(DestroyMode.Vanish);
                ThingDef stuff = chosen.MadeFromStuff ? StrongStuff(chosen, faction) : null;
                Thing spawned = ThingMaker.MakeThing(chosen, stuff);
                spawned.SetFaction(faction);
                GenSpawn.Spawn(spawned, pos, map, rot);
                if (chosen.size.x > 1 || chosen.size.z > 1)
                    RebuildHeavyTurretCover(map, faction, spawned as Building, compoundCenter);
                ammoProvider.TrySupplyTurret(spawned, map, settlement, storageCells, null);
                if (net != null) headroomByNet[net] = headroom - chosenDelta;
                upgraded++;
            }
            return upgraded;
        }

        // Rebuilds clean 3-sided Barricade/Sandbags cover around an expanded 2x2 heavy turret,
        // leaving the base-facing rear side open so defenders can walk straight up to reload it.
        private static void RebuildHeavyTurretCover(Map map, Faction faction, Building turret, IntVec3 compoundCenter)
        {
            if (turret == null || !turret.Spawned) return;
            ThingDef coverDef = DefDatabase<ThingDef>.GetNamedSilentFail("Barricade") ?? DefDatabase<ThingDef>.GetNamedSilentFail("Sandbags");
            if (coverDef == null) return;
            ThingDef coverStuff = coverDef.MadeFromStuff ? StrongStuff(coverDef, faction) : null;
            CellRect rect = turret.OccupiedRect();
            IntVec3 rearDir = InwardStep(turret.Position, compoundCenter);

            foreach (IntVec3 c in GenAdj.CellsAdjacentCardinal(turret))
            {
                if (!c.InBounds(map) || c.InNoBuildEdgeArea(map) || rect.Contains(c)) continue;
                // Keep the rear side facing the base open for pawn approach/reloading!
                if (rearDir.x != 0 && Math.Sign(c.x - turret.Position.x) == Math.Sign(rearDir.x)) continue;
                if (rearDir.z != 0 && Math.Sign(c.z - turret.Position.z) == Math.Sign(rearDir.z)) continue;
                if (!c.Standable(map) || c.GetEdifice(map) != null || c.GetFirstPawn(map) != null || c.GetTerrain(map).IsWater) continue;
                if (!c.SupportsStructureType(map, coverDef.terrainAffordanceNeeded)) continue;
                List<Thing> things = c.GetThingList(map);
                for (int ti = things.Count - 1; ti >= 0; ti--)
                    if (things[ti] is Plant p && !p.sown) p.Destroy(DestroyMode.Vanish);
                Thing cov = ThingMaker.MakeThing(coverDef, coverStuff);
                cov.SetFaction(faction);
                GenSpawn.Spawn(cov, c, map, Rot4.North);
            }
        }

        private static bool IsClearableCover(Building b)
        {
            return b.def.defName == "Barricade" || b.def.defName == "Sandbags";
        }

        private static float NetHeadroomWatts(PowerNet net)
        {
            if (net == null) return 0f;
            // Use actual live net gain in Watts so HSK idle-power benches (SK.CompProperties_IdlePower)
            // do not falsely report peak draw as active load. Keep a 600 W safety margin.
            float liveGain = net.CurrentEnergyGainRate() / CompPower.WattsToWattDaysPerTick;
            return liveGain - 600f;
        }

        private static float GetTurretMinRange(ThingDef turretDef)
        {
            ThingDef gunDef = turretDef?.building?.turretGunDef;
            if (gunDef?.Verbs == null) return 0f;
            float maxMin = 0f;
            for (int i = 0; i < gunDef.Verbs.Count; i++)
            {
                if (gunDef.Verbs[i].minRange > maxMin) maxMin = gunDef.Verbs[i].minRange;
            }
            return maxMin;
        }

        private static bool RequiresOpenSky(ThingDef def)
        {
            if (def?.building?.IsMortar == true) return true;
            if (def?.placeWorkers == null) return false;
            for (int i = 0; i < def.placeWorkers.Count; i++)
            {
                if (def.placeWorkers[i] == typeof(PlaceWorker_NotUnderRoof)) return true;
            }
            return false;
        }

        private static bool FitsReplacing(Map map, IntVec3 pos, Rot4 rot, ThingDef def, Building replacing)
        {
            bool allowCoverClear = def.size.x > 1 || def.size.z > 1;
            bool needOpenSky = RequiresOpenSky(def);
            foreach (IntVec3 c in GenAdj.OccupiedRect(pos, rot, def.size))
            {
                if (!c.InBounds(map) || c.GetTerrain(map).IsWater) return false;
                if (needOpenSky && c.Roofed(map)) return false;
                if (!c.SupportsStructureType(map, def.terrainAffordanceNeeded)) return false;
                foreach (Thing t in c.GetThingList(map))
                {
                    if (t == replacing || t is Plant || t is Filth) continue;
                    if (t is Building b)
                    {
                        if (allowCoverClear && IsClearableCover(b)) continue;
                        if (b.def.IsEdifice() || b.def.building?.IsTurret == true) return false;
                    }
                }
            }
            return true;
        }

        private static int UpgradeEmbrasures(Map map, Faction faction, TechLevel tech, bool useEmbrasureDoctrine)
        {
            FortGrid grid = FortGrid.Build(map, faction);
            if (grid == null || grid.CoreSeeds.Count == 0) return 0;

            bool[] baselineReach = new bool[grid.Length];
            int[] coreDist = new int[grid.Length];
            grid.ComputeCoreReachable(grid.Kinds, baselineReach, coreDist);

            // Phase 2 (Invariant 3 pre-pass): ensure every non-mortar turret has a reachable Open cardinal service cell.
            foreach (Building turret in grid.Turrets)
            {
                if (!turret.Spawned || turret.Destroyed) continue;
                CellRect rect = turret.OccupiedRect();
                List<IntVec3> cardinals = GenAdj.CellsAdjacentCardinal(turret)
                    .Where(c => grid.InGrid(c) && !rect.Contains(c))
                    .ToList();
                IntVec3 alreadyOpen = IntVec3.Invalid;
                int bestOpenDist = int.MaxValue;
                foreach (IntVec3 c in cardinals)
                {
                    int ci = grid.Idx(c);
                    if (grid.Kinds[ci] == CellKind.Open && baselineReach[ci] && coreDist[ci] < bestOpenDist)
                    {
                        bestOpenDist = coreDist[ci];
                        alreadyOpen = c;
                    }
                }
                if (alreadyOpen.IsValid)
                {
                    grid.TurretServiceCells.Add(alreadyOpen);
                    grid.ProtectedCell[grid.Idx(alreadyOpen)] = true;
                    continue;
                }
                List<IntVec3> targets = cardinals
                    .Where(c => grid.Kinds[grid.Idx(c)] == CellKind.Open || grid.Kinds[grid.Idx(c)] == CellKind.Barricade)
                    .ToList();
                if (grid.TryFindMinBarricadePath(grid.Kinds, targets, 3, out IntVec3 reached, out List<IntVec3> toClear))
                {
                    foreach (IntVec3 bc in toClear)
                    {
                        List<Thing> things = bc.GetThingList(map);
                        for (int ti = things.Count - 1; ti >= 0; ti--)
                        {
                            if (things[ti] is Building cover && IsClearableCover(cover))
                                cover.Destroy(DestroyMode.Vanish);
                        }
                        grid.Kinds[grid.Idx(bc)] = CellKind.Open;
                    }
                    grid.TurretServiceCells.Add(reached);
                    grid.ProtectedCell[grid.Idx(reached)] = true;
                    grid.ComputeCoreReachable(grid.Kinds, baselineReach, coreDist);
                }
            }

            List<IntVec3> baselineDoors = grid.DoorCells.Where(d => baselineReach[grid.Idx(d)]).ToList();
            int count = 0;
            int doorsCarvedCount = 0;
            int rolledBackCount = 0;

            // Phase 3: Fixed-point bunker sealing & automatic door-carving solver (Invariants 1, 2, 3, 4 simultaneously).
            ThingDef embrasure = useEmbrasureDoctrine ? DefDatabase<ThingDef>.GetNamedSilentFail("CE_Embrasure") : null;
            ThingDef wallStuff = PickWallStuff(ThingDefOf.Wall, tech);
            ThingDef doorDef = PickDoorDef(tech, ThingDefOf.Door);
            ThingDef doorStuff = PickDoorStuff(doorDef, tech);

            if (embrasure != null && wallStuff != null)
            {
                // Extract 8-connected components of candidate Barricade/Sandbags cells.
                var barSet = new HashSet<IntVec3>();
                for (int i = 0; i < grid.Length; i++)
                {
                    if (grid.Kinds[i] == CellKind.Barricade && !grid.ProtectedCell[i])
                        barSet.Add(grid.CellAt(i));
                }
                var components = new List<List<IntVec3>>();
                while (barSet.Count > 0)
                {
                    IntVec3 seed = barSet.OrderBy(c => c.x).ThenBy(c => c.z).First();
                    var comp = new List<IntVec3>();
                    var q = new Queue<IntVec3>();
                    q.Enqueue(seed);
                    barSet.Remove(seed);
                    while (q.Count > 0)
                    {
                        IntVec3 cur = q.Dequeue();
                        comp.Add(cur);
                        for (int dx = -1; dx <= 1; dx++)
                            for (int dz = -1; dz <= 1; dz++)
                            {
                                if (dx == 0 && dz == 0) continue;
                                IntVec3 nxt = new IntVec3(cur.x + dx, 0, cur.z + dz);
                                if (barSet.Remove(nxt)) q.Enqueue(nxt);
                            }
                    }
                    if (comp.Count >= 2) components.Add(comp);
                }

                int k = components.Count;
                bool[] active = new bool[k];
                var compSealWalls = new List<IntVec3>[k];
                var compSealDoors = new List<IntVec3>[k];
                var wallOwners = new Dictionary<int, List<int>>();
                CellKind[] sim = (CellKind[])grid.Kinds.Clone();
                var newlyAddedWalls = new HashSet<int>();
                var newlyAddedSealDoors = new HashSet<int>();

                for (int ci = 0; ci < k; ci++)
                {
                    List<IntVec3> comp = components[ci];
                    var compSet = new HashSet<IntVec3>(comp);
                    var sealWalls = new List<IntVec3>();
                    var sealDoors = new List<IntVec3>();
                    bool ok = true;

                    // Bridge diagonal-only pairs within the component so corners have no diagonal gaps.
                    for (int a = 0; a < comp.Count && ok; a++)
                    {
                        for (int b = a + 1; b < comp.Count; b++)
                        {
                            IntVec3 pa = comp[a], pb = comp[b];
                            if (Math.Abs(pa.x - pb.x) == 1 && Math.Abs(pa.z - pb.z) == 1)
                            {
                                IntVec3 o1 = new IntVec3(pa.x, 0, pb.z);
                                IntVec3 o2 = new IntVec3(pb.x, 0, pa.z);
                                bool b1 = grid.InGrid(o1) && (compSet.Contains(o1) || FortGrid.IsBarrier(sim[grid.Idx(o1)]));
                                bool b2 = grid.InGrid(o2) && (compSet.Contains(o2) || FortGrid.IsBarrier(sim[grid.Idx(o2)]));
                                if (!b1 && !b2)
                                {
                                    IntVec3 pick = PickCornerBridge(grid, sim, o1, o2);
                                    if (!pick.IsValid) { ok = false; break; }
                                    if (!sealWalls.Contains(pick)) sealWalls.Add(pick);
                                }
                            }
                        }
                    }

                    // Find open tips of this component and seal each tip to an existing barrier (max 6 steps).
                    // If a sealing cell sits on a walkway/protected axis, place a Door instead of a Wall so the bunker
                    // stays 100% closed while remaining passable for defenders!
                    var tips = comp.Where(p =>
                        FortGrid.Cardinals.Count(d =>
                        {
                            IntVec3 n = p + d;
                            return grid.InGrid(n) && (compSet.Contains(n) || sealWalls.Contains(n) || sealDoors.Contains(n) || FortGrid.IsBarrier(sim[grid.Idx(n)]));
                        }) <= 1).ToList();

                    foreach (IntVec3 tip in tips)
                    {
                        if (!ok) break;
                        if (!TryFindSealPathGrid(grid, sim, tip, compSet, out List<IntVec3> path, out HashSet<IntVec3> pathDoors))
                        {
                            ok = false;
                            break;
                        }
                        foreach (IntVec3 wc in path)
                        {
                            if (pathDoors.Contains(wc))
                            {
                                if (!sealDoors.Contains(wc)) sealDoors.Add(wc);
                            }
                            else
                            {
                                if (!sealWalls.Contains(wc)) sealWalls.Add(wc);
                            }
                        }
                    }

                    if (!ok) continue;
                    active[ci] = true;
                    compSealWalls[ci] = sealWalls;
                    compSealDoors[ci] = sealDoors;
                    foreach (IntVec3 p in comp) sim[grid.Idx(p)] = CellKind.Embrasure;
                    foreach (IntVec3 wc in sealWalls)
                    {
                        int wi = grid.Idx(wc);
                        if (sim[wi] == CellKind.Open)
                        {
                            sim[wi] = CellKind.ReplaceableWall;
                            newlyAddedWalls.Add(wi);
                        }
                        if (!wallOwners.TryGetValue(wi, out List<int> list))
                        {
                            list = new List<int>();
                            wallOwners[wi] = list;
                        }
                        list.Add(ci);
                    }
                    foreach (IntVec3 dc in sealDoors)
                    {
                        int di = grid.Idx(dc);
                        if (sim[di] == CellKind.Open)
                        {
                            sim[di] = CellKind.Door;
                            newlyAddedSealDoors.Add(di);
                        }
                        if (!wallOwners.TryGetValue(di, out List<int> list))
                        {
                            list = new List<int>();
                            wallOwners[di] = list;
                        }
                        list.Add(ci);
                    }
                }

                void PeelComponent(int ci)
                {
                    if (!active[ci]) return;
                    active[ci] = false;
                    rolledBackCount++;
                    foreach (IntVec3 p in components[ci])
                        sim[grid.Idx(p)] = CellKind.Barricade;
                    if (compSealWalls[ci] != null)
                    {
                        foreach (IntVec3 wc in compSealWalls[ci])
                        {
                            int wi = grid.Idx(wc);
                            if (wallOwners.TryGetValue(wi, out List<int> owners))
                            {
                                owners.Remove(ci);
                                if (owners.Count == 0 && newlyAddedWalls.Remove(wi))
                                    sim[wi] = grid.Kinds[wi];
                            }
                        }
                    }
                    if (compSealDoors[ci] != null)
                    {
                        foreach (IntVec3 dc in compSealDoors[ci])
                        {
                            int di = grid.Idx(dc);
                            if (wallOwners.TryGetValue(di, out List<int> owners))
                            {
                                owners.Remove(ci);
                                if (owners.Count == 0 && newlyAddedSealDoors.Remove(di))
                                    sim[di] = grid.Kinds[di];
                            }
                        }
                    }
                }

                // Fixed-point peeling loop enforcing Invariants 1, 2 (auto door-carving), 3, and 4 simultaneously.
                bool[] simExt = new bool[grid.Length];
                bool[] simCore = new bool[grid.Length];
                int[] simDist = new int[grid.Length];
                int[] pocketIds = new int[grid.Length];
                var carvedDoors = new List<IntVec3>();

                for (int iter = 0; iter < k + 4; iter++)
                {
                    // Reset carved doors before each pass.
                    foreach (IntVec3 cd in carvedDoors)
                        sim[grid.Idx(cd)] = CellKind.ReplaceableWall;
                    carvedDoors.Clear();

                    grid.ComputeExterior(sim, blockBarricades: false, simExt);
                    List<PocketInfo> pockets = grid.FindEnclosedPockets(sim, simExt, pocketIds);

                    // Invariant 1: every CE_Embrasure cell must have >=2 solid cardinal neighbors and border an open enclosed pocket.
                    int badComp = -1;
                    for (int ci = 0; ci < k && badComp < 0; ci++)
                    {
                        if (!active[ci]) continue;
                        foreach (IntVec3 p in components[ci])
                        {
                            if (!grid.EmbrasureCellValid(sim, p, pocketIds, pockets))
                            {
                                badComp = ci;
                                break;
                            }
                        }
                    }
                    if (badComp >= 0) { PeelComponent(badComp); continue; }

                    // Invariant 4: all baseline reachable doors must remain reachable from CoreBFS.
                    // If a newly added sealing wall cut off a door, convert that sealing wall into a Door first before rolling back!
                    grid.ComputeCoreReachable(sim, simCore, simDist);
                    IntVec3 cutDoor = IntVec3.Invalid;
                    for (int di = 0; di < baselineDoors.Count; di++)
                    {
                        if (!simCore[grid.Idx(baselineDoors[di])]) { cutDoor = baselineDoors[di]; break; }
                    }
                    if (cutDoor.IsValid)
                    {
                        int culprit = FindNearestActiveComponent(grid, cutDoor, components, active);
                        if (culprit >= 0)
                        {
                            if (!TryConvertSealWallToDoor(grid, sim, compSealWalls[culprit], newlyAddedWalls, newlyAddedSealDoors, cutDoor))
                                PeelComponent(culprit);
                            continue;
                        }
                    }

                    // Invariant 2: every enclosed bunker pocket bordering CE_Embrasure must be reachable from CoreBFS;
                    // if unreachable, carve a tech-appropriate Building_Door through the best separating ReplaceableWall!
                    bool peeledForPocket = false;
                    foreach (PocketInfo pocket in pockets)
                    {
                        if (pocket.OpenCount < 1 || !pocket.BordersEmbrasure) continue;
                        if (pocket.Cells.Any(idx => simCore[idx])) continue;

                        IntVec3 doorCell = FindBestDoorForPocket(grid, sim, simExt, simCore, simDist, pocketIds, pocket.Id, newlyAddedWalls);
                        if (doorCell.IsValid)
                        {
                            sim[grid.Idx(doorCell)] = CellKind.Door;
                            carvedDoors.Add(doorCell);
                            grid.ComputeCoreReachable(sim, simCore, simDist);
                        }
                        else
                        {
                            // No valid door can be carved -> peel all active components bordering this unreachable pocket.
                            for (int ci = 0; ci < k; ci++)
                            {
                                if (!active[ci]) continue;
                                if (components[ci].Any(p => TouchesPocket(grid, p, pocketIds, pocket.Id)))
                                {
                                    PeelComponent(ci);
                                    peeledForPocket = true;
                                }
                            }
                            if (peeledForPocket) break;
                        }
                    }
                    if (peeledForPocket) continue;

                    // Invariant 3: every turret must still have a reachable Open cardinal cell.
                    // If a newly added sealing wall cut off a turret, convert that sealing wall into a Door first before rolling back!
                    int turretCulprit = -1;
                    IntVec3 cutTurretPos = IntVec3.Invalid;
                    foreach (Building turret in grid.Turrets)
                    {
                        if (!turret.Spawned || turret.Destroyed) continue;
                        CellRect rect = turret.OccupiedRect();
                        bool ok = GenAdj.CellsAdjacentCardinal(turret)
                            .Any(c => grid.InGrid(c) && !rect.Contains(c) && sim[grid.Idx(c)] == CellKind.Open && simCore[grid.Idx(c)]);
                        if (!ok)
                        {
                            turretCulprit = FindNearestActiveComponent(grid, turret.Position, components, active);
                            cutTurretPos = turret.Position;
                            if (turretCulprit >= 0) break;
                        }
                    }
                    if (turretCulprit >= 0)
                    {
                        if (!TryConvertSealWallToDoor(grid, sim, compSealWalls[turretCulprit], newlyAddedWalls, newlyAddedSealDoors, cutTurretPos))
                            PeelComponent(turretCulprit);
                        continue;
                    }

                    // Converged with all 4 invariants satisfied!
                    break;
                }

                // Commit surviving embrasures, sealing walls, and carved doors onto the real Map (with roof-collapse guard).
                HashSet<IntVec3> preQueuedCollapses = map.roofCollapseBuffer != null
                    ? new HashSet<IntVec3>(map.roofCollapseBuffer.CellsMarkedToCollapse)
                    : null;

                for (int ci = 0; ci < k; ci++)
                {
                    if (!active[ci]) continue;
                    foreach (IntVec3 p in components[ci])
                    {
                        Building oldBar = p.GetThingList(map).OfType<Building>().FirstOrDefault(b => b.Spawned && !b.Destroyed && IsClearableCover(b));
                        if (oldBar == null) continue;
                        ThingDef stuff = embrasure.MadeFromStuff
                            ? (oldBar.Stuff != null && GenStuff.AllowedStuffsFor(embrasure).Contains(oldBar.Stuff) ? oldBar.Stuff : StrongStuff(embrasure, faction))
                            : null;
                        oldBar.Destroy(DestroyMode.Vanish);
                        Thing emb = ThingMaker.MakeThing(embrasure, stuff);
                        emb.SetFaction(faction);
                        GenSpawn.Spawn(emb, p, map, Rot4.North);
                        count++;
                    }
                }
                foreach (int wi in newlyAddedWalls)
                {
                    IntVec3 wc = grid.CellAt(wi);
                    if (carvedDoors.Contains(wc) || newlyAddedSealDoors.Contains(wi) || wc.GetEdifice(map) != null) continue;
                    Thing w = ThingMaker.MakeThing(ThingDefOf.Wall, wallStuff);
                    w.SetFaction(faction);
                    GenSpawn.Spawn(w, wc, map, Rot4.North);
                    count++;
                }
                if (doorDef != null)
                {
                    var allNewDoors = new HashSet<IntVec3>(carvedDoors);
                    foreach (int di in newlyAddedSealDoors) allNewDoors.Add(grid.CellAt(di));
                    foreach (IntVec3 dc in allNewDoors)
                    {
                        RoofDef roof = map.roofGrid.RoofAt(dc);
                        Building existing = dc.GetEdifice(map);
                        if (existing != null && existing.Spawned && !existing.Destroyed)
                            existing.Destroy(DestroyMode.Vanish);
                        Thing d = ThingMaker.MakeThing(doorDef, doorDef.MadeFromStuff ? doorStuff : null);
                        d.SetFaction(faction);
                        GenSpawn.Spawn(d, dc, map, Rot4.North);
                        if (roof != null && map.roofGrid.RoofAt(dc) == null) map.roofGrid.SetRoof(dc, roof);
                        doorsCarvedCount++;
                        count++;
                    }
                }
                if (map.roofCollapseBuffer != null && preQueuedCollapses != null)
                {
                    List<IntVec3> marked = map.roofCollapseBuffer.CellsMarkedToCollapse;
                    for (int i = marked.Count - 1; i >= 0; i--)
                        if (!preQueuedCollapses.Contains(marked[i])) marked.RemoveAt(i);
                }
            }

            // Phase 4 (Invariant 5): Refresh live grid, compute strictExterior (blocked by walls, doors, embrasures, AND barricades),
            // and place frontline wire & sparse traps ONLY on true open exterior cells!
            grid.RefreshFromMap();
            bool[] strictExt = new bool[grid.Length];
            grid.ComputeExterior(grid.Kinds, blockBarricades: true, strictExt);
            HashSet<IntVec3> doorSet = new HashSet<IntVec3>(grid.DoorCells);
            count += PlaceFrontlineTrapsAndWire(map, faction, tech, grid, strictExt, doorSet);

            // Phase 5: Independent live-map audit & reachability cache clear.
            map.reachability.ClearCache();
            FortAuditStats audit = AuditFortifications(grid, baselineDoors, doorsCarvedCount, rolledBackCount);
            Log.Message($"[RealisticBasesHSK] audit: bunkers={audit.Bunkers}, doorsCarved={audit.DoorsCarved}, unreachablePockets={audit.UnreachablePockets}, unreachableTurrets={audit.UnreachableTurrets}, brokenDoors={audit.BrokenDoors}, interiorObstacles={audit.InteriorObstacles}, rolledBack={audit.RolledBack}");
            return count;
        }

        private static IntVec3 PickCornerBridge(FortGrid grid, CellKind[] sim, IntVec3 o1, IntVec3 o2)
        {
            bool ok1 = grid.InGrid(o1) && sim[grid.Idx(o1)] == CellKind.Open && grid.BuildableWall[grid.Idx(o1)] && !grid.ProtectedCell[grid.Idx(o1)];
            bool ok2 = grid.InGrid(o2) && sim[grid.Idx(o2)] == CellKind.Open && grid.BuildableWall[grid.Idx(o2)] && !grid.ProtectedCell[grid.Idx(o2)];
            if (ok1 && ok2)
                return o1.DistanceToSquared(grid.CompoundCenter) >= o2.DistanceToSquared(grid.CompoundCenter) ? o1 : o2;
            if (ok1) return o1;
            if (ok2) return o2;
            return IntVec3.Invalid;
        }

        private static bool TryConvertSealWallToDoor(FortGrid grid, CellKind[] sim, List<IntVec3> sealWalls,
            HashSet<int> newlyAddedWalls, HashSet<int> newlyAddedSealDoors, IntVec3 target)
        {
            if (sealWalls == null || sealWalls.Count == 0) return false;
            IntVec3 best = IntVec3.Invalid;
            int bestDist = int.MaxValue;
            foreach (IntVec3 wc in sealWalls)
            {
                int wi = grid.Idx(wc);
                if (sim[wi] != CellKind.ReplaceableWall || !newlyAddedWalls.Contains(wi)) continue;
                int d2 = wc.DistanceToSquared(target);
                if (d2 < bestDist) { bestDist = d2; best = wc; }
            }
            if (!best.IsValid) return false;
            int bi = grid.Idx(best);
            sim[bi] = CellKind.Door;
            newlyAddedWalls.Remove(bi);
            newlyAddedSealDoors.Add(bi);
            return true;
        }

        private static bool TryFindSealPathGrid(FortGrid grid, CellKind[] sim, IntVec3 tip, HashSet<IntVec3> compSet,
            out List<IntVec3> path, out HashSet<IntVec3> pathDoors)
        {
            path = new List<IntVec3>();
            pathDoors = new HashSet<IntVec3>();
            var visited = new HashSet<IntVec3> { tip };
            var parentMap = new Dictionary<IntVec3, IntVec3>();
            var q = new Queue<(IntVec3 cell, int depth)>();
            q.Enqueue((tip, 0));

            while (q.Count > 0)
            {
                var (cur, depth) = q.Dequeue();
                if (depth >= 6) continue;
                IntVec3 inward = InwardStep(cur, grid.CompoundCenter);
                var dirs = FortGrid.Cardinals
                    .OrderByDescending(d => d == inward ? 2 : (d == -inward ? 0 : 1))
                    .ThenBy(d => (cur + d).DistanceToSquared(grid.CompoundCenter));
                foreach (IntVec3 d in dirs)
                {
                    IntVec3 nxt = cur + d;
                    if (!grid.InGrid(nxt) || compSet.Contains(nxt)) continue;
                    int ni = grid.Idx(nxt);
                    if (FortGrid.IsBarrier(sim[ni]))
                    {
                        if (depth == 0) return true;
                        IntVec3 trace = cur;
                        while (trace != tip)
                        {
                            path.Add(trace);
                            if (grid.ProtectedCell[grid.Idx(trace)]) pathDoors.Add(trace);
                            trace = parentMap[trace];
                        }
                        path.Reverse();
                        return true;
                    }
                    if (!visited.Add(nxt)) continue;
                    if (sim[ni] != CellKind.Open || !grid.BuildableWall[ni]) continue;
                    // Never build walls/doors on top of pawns, items, or sown crops; protected walkway cells become Doors!
                    if (grid.ProtectedCell[ni])
                    {
                        if (nxt.GetFirstPawn(grid.Map) != null || nxt.GetFirstItem(grid.Map) != null) continue;
                        if (nxt.GetThingList(grid.Map).Any(t => t is Plant pl && pl.sown)) continue;
                    }
                    parentMap[nxt] = cur;
                    q.Enqueue((nxt, depth + 1));
                }
            }
            return false;
        }

        private static IntVec3 FindBestDoorForPocket(FortGrid grid, CellKind[] sim, bool[] simExt, bool[] simCore,
            int[] simDist, int[] pocketIds, int targetPocketId, HashSet<int> newlyAddedWalls)
        {
            IntVec3 best = IntVec3.Invalid;
            int bestScore = int.MaxValue;
            for (int i = 0; i < grid.Length; i++)
            {
                if (sim[i] != CellKind.ReplaceableWall || grid.HasWallAttachment[i] || !grid.BuildableWall[i]) continue;
                IntVec3 w = grid.CellAt(i);
                // Do not place a door directly adjacent to another door.
                if (FortGrid.Cardinals.Any(d => grid.InGrid(w + d) && sim[grid.Idx(w + d)] == CellKind.Door)) continue;

                for (int di = 0; di < 4; di++)
                {
                    IntVec3 dir = FortGrid.Cardinals[di];
                    IntVec3 inside = w + dir;
                    IntVec3 outside = w - dir;
                    if (!grid.InGrid(inside) || !grid.InGrid(outside)) continue;
                    int inIdx = grid.Idx(inside);
                    int outIdx = grid.Idx(outside);
                    if (pocketIds[inIdx] != targetPocketId || sim[inIdx] == CellKind.Turret) continue;
                    if (!simCore[outIdx] || grid.Freezer[outIdx]) continue;
                    // Clean door frame: perpendicular neighbors should be solid barriers.
                    IntVec3 perp = new IntVec3(dir.z, 0, dir.x);
                    bool frameOk = grid.InGrid(w + perp) && FortGrid.IsBarrier(sim[grid.Idx(w + perp)])
                        && grid.InGrid(w - perp) && FortGrid.IsBarrier(sim[grid.Idx(w - perp)]);
                    if (!frameOk) continue;

                    int score = (simExt[outIdx] ? 100000 : 0)
                        + (grid.Roofed[outIdx] ? 10000 : 0)
                        + (newlyAddedWalls.Contains(i) ? 0 : 1000)
                        + (sim[inIdx] == CellKind.Open ? 0 : 500)
                        + Math.Min(400, simDist[outIdx]);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = w;
                    }
                }
            }
            return best;
        }

        private static bool TouchesPocket(FortGrid grid, IntVec3 p, int[] pocketIds, int targetPocketId)
        {
            for (int dx = -1; dx <= 1; dx++)
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (dx == 0 && dz == 0) continue;
                    IntVec3 n = new IntVec3(p.x + dx, 0, p.z + dz);
                    if (grid.InGrid(n) && pocketIds[grid.Idx(n)] == targetPocketId) return true;
                }
            return false;
        }

        private static int FindNearestActiveComponent(FortGrid grid, IntVec3 target, List<List<IntVec3>> components, bool[] active)
        {
            int best = -1;
            int bestDist = int.MaxValue;
            for (int ci = 0; ci < components.Count; ci++)
            {
                if (!active[ci]) continue;
                foreach (IntVec3 p in components[ci])
                {
                    int d2 = p.DistanceToSquared(target);
                    if (d2 < bestDist) { bestDist = d2; best = ci; }
                }
            }
            return best;
        }

        private static FortAuditStats AuditFortifications(FortGrid grid, List<IntVec3> baselineDoors, int doorsCarved, int rolledBack)
        {
            grid.RefreshFromMap();
            bool[] ext = new bool[grid.Length];
            bool[] core = new bool[grid.Length];
            int[] pocketIds = new int[grid.Length];
            grid.ComputeExterior(grid.Kinds, blockBarricades: false, ext);
            grid.ComputeCoreReachable(grid.Kinds, core);
            List<PocketInfo> pockets = grid.FindEnclosedPockets(grid.Kinds, ext, pocketIds);

            var stats = new FortAuditStats { DoorsCarved = doorsCarved, RolledBack = rolledBack, InteriorObstacles = 0 };
            foreach (PocketInfo p in pockets)
            {
                if (p.OpenCount < 1 || !p.BordersEmbrasure) continue;
                stats.Bunkers++;
                if (!p.Cells.Any(idx => core[idx])) stats.UnreachablePockets++;
            }
            foreach (Building turret in grid.Turrets)
            {
                if (!turret.Spawned || turret.Destroyed) continue;
                CellRect rect = turret.OccupiedRect();
                bool ok = GenAdj.CellsAdjacentCardinal(turret)
                    .Any(c => grid.InGrid(c) && !rect.Contains(c) && grid.Kinds[grid.Idx(c)] == CellKind.Open && core[grid.Idx(c)]);
                if (!ok) stats.UnreachableTurrets++;
            }
            foreach (IntVec3 d in baselineDoors)
            {
                if (grid.InGrid(d) && !core[grid.Idx(d)]) stats.BrokenDoors++;
            }
            return stats;
        }

        private static IntVec3 InwardStep(IntVec3 pos, IntVec3 center)
        {
            int dx = center.x - pos.x;
            int dz = center.z - pos.z;
            if (Math.Abs(dx) >= Math.Abs(dz)) return new IntVec3(Math.Sign(dx), 0, 0);
            return new IntVec3(0, 0, Math.Sign(dz));
        }

        private static int PlaceFrontlineTrapsAndWire(Map map, Faction faction, TechLevel tech,
            FortGrid grid, bool[] strictExt, HashSet<IntVec3> doorCells)
        {
            ThingDef wireDef = tech >= TechLevel.Industrial ? DefDatabase<ThingDef>.GetNamedSilentFail("CE_BarbedWire") : null;
            ThingDef trapDef = tech >= TechLevel.Spacer
                ? (DefDatabase<ThingDef>.GetNamedSilentFail("TrapIED_HighExplosive") ?? DefDatabase<ThingDef>.GetNamedSilentFail("TrapSpike"))
                : DefDatabase<ThingDef>.GetNamedSilentFail("TrapSpike");
            ThingDef wireStuff = wireDef != null && wireDef.MadeFromStuff ? StrongStuff(wireDef, faction) : null;
            ThingDef trapStuff = trapDef != null && trapDef.MadeFromStuff
                ? (tech >= TechLevel.Industrial ? (DefDatabase<ThingDef>.GetNamedSilentFail("Steel") ?? StrongStuff(trapDef, faction)) : StrongStuff(trapDef, faction))
                : null;

            var frontlineCells = new List<IntVec3>();
            for (int i = 0; i < grid.Length; i++)
            {
                if (grid.Kinds[i] == CellKind.Embrasure || grid.Kinds[i] == CellKind.Barricade)
                    frontlineCells.Add(grid.CellAt(i));
            }
            if (frontlineCells.Count == 0) return 0;

            HashSet<IntVec3> used = new HashSet<IntVec3>();
            List<IntVec3> placedTraps = new List<IntVec3>();
            bool isIed = trapDef != null && trapDef.defName.StartsWith("TrapIED_", StringComparison.Ordinal);
            int trapStride = isIed ? 7 : 5;
            int minTrapSpacingSq = isIed ? 25 : 9;
            int placed = 0;

            for (int i = 0; i < frontlineCells.Count; i++)
            {
                IntVec3 pos = frontlineCells[i];
                // Compute exact topological outward direction: neighbor in strictExterior, opposite NOT in strictExterior.
                IntVec3 outward = IntVec3.Zero;
                foreach (IntVec3 d in FortGrid.Cardinals)
                {
                    IntVec3 outC = pos + d;
                    IntVec3 inC = pos - d;
                    if (grid.InGrid(outC) && strictExt[grid.Idx(outC)] && (!grid.InGrid(inC) || !strictExt[grid.Idx(inC)]))
                    {
                        outward = d;
                        break;
                    }
                }
                if (outward == IntVec3.Zero) continue;

                // Place barbed wire 1 cell outside embrasures/barricades ONLY in verified open strictExterior.
                if (wireDef != null)
                {
                    IntVec3 wc = pos + outward;
                    if (used.Add(wc) && grid.IsStrictExteriorOpen(grid.Kinds, strictExt, wc, doorCells)
                        && CanPlaceFrontlineDevice(map, wc, wireDef, doorCells))
                    {
                        Thing w = ThingMaker.MakeThing(wireDef, wireStuff);
                        w.SetFaction(faction);
                        GenSpawn.Spawn(w, wc, map, Rot4.North);
                        placed++;
                    }
                }

                // Place sparse mines/spike traps 2 cells outside the frontline ONLY in verified open strictExterior.
                if (trapDef != null && (i % trapStride == trapStride / 2))
                {
                    IntVec3 tc = pos + outward + outward;
                    if (used.Add(tc) && !placedTraps.Any(pt => pt.DistanceToSquared(tc) < minTrapSpacingSq)
                        && grid.IsStrictExteriorOpen(grid.Kinds, strictExt, tc, doorCells)
                        && CanPlaceFrontlineDevice(map, tc, trapDef, doorCells))
                    {
                        Thing tr = ThingMaker.MakeThing(trapDef, trapStuff);
                        tr.SetFaction(faction);
                        GenSpawn.Spawn(tr, tc, map, Rot4.North);
                        placedTraps.Add(tc);
                        placed++;
                    }
                }
            }
            return placed;
        }

        private static bool CanPlaceFrontlineDevice(Map map, IntVec3 c, ThingDef def, HashSet<IntVec3> doorCells)
        {
            if (!c.InBounds(map) || c.InNoBuildEdgeArea(map) || !c.Standable(map) || c.Roofed(map) || c.GetTerrain(map).IsWater) return false;
            if (c.GetEdifice(map) != null || c.GetFirstItem(map) != null || c.GetFirstPawn(map) != null) return false;
            if (!c.SupportsStructureType(map, def.terrainAffordanceNeeded)) return false;
            if (doorCells.Any(d => d.DistanceToSquared(c) <= 9)) return false;
            List<Thing> things = c.GetThingList(map);
            for (int ti = things.Count - 1; ti >= 0; ti--)
            {
                if (things[ti] is Plant p && p.sown) return false;
                if (things[ti] is Building) return false;
            }
            for (int ti = things.Count - 1; ti >= 0; ti--)
            {
                if (things[ti] is Plant p && !p.sown) p.Destroy(DestroyMode.Vanish);
            }
            return true;
        }

        private static int PlaceObstacleBelt(Map map, Faction faction, TechLevel tech)
        {
            ThingDef obstacle = tech >= TechLevel.Industrial
                ? (DefDatabase<ThingDef>.GetNamedSilentFail("CE_BarbedWire") ?? DefDatabase<ThingDef>.GetNamedSilentFail("chevalDeFrise"))
                : DefDatabase<ThingDef>.GetNamedSilentFail("chevalDeFrise");
            if (obstacle == null) return 0;

            List<Building> buildings = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                .OfType<Building>().Where(b => b.Faction == faction && b.def.IsEdifice()).ToList();
            if (buildings.Count < 20) return 0;

            int minX = buildings.Min(b => b.Position.x) - 3;
            int maxX = buildings.Max(b => b.Position.x) + 3;
            int minZ = buildings.Min(b => b.Position.z) - 3;
            int maxZ = buildings.Max(b => b.Position.z) + 3;

            List<IntVec3> doors = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                .OfType<Building_Door>().Where(d => d.Faction == faction).Select(d => d.Position).ToList();

            int step = Math.Max(1, obstacle.size.x);
            var ring = new List<(IntVec3 cell, Rot4 rot)>();
            for (int x = minX; x <= maxX; x += step) ring.Add((new IntVec3(x, 0, minZ), Rot4.North));
            for (int z = minZ + step; z <= maxZ; z += step) ring.Add((new IntVec3(maxX, 0, z), Rot4.East));
            for (int x = maxX - step; x >= minX; x -= step) ring.Add((new IntVec3(x, 0, maxZ), Rot4.North));
            for (int z = maxZ - step; z > minZ; z -= step) ring.Add((new IntVec3(minX, 0, z), Rot4.East));

            ThingDef stuff = obstacle.MadeFromStuff ? StrongStuff(obstacle, faction) : null;
            int placed = 0;
            for (int i = 0; i < ring.Count; i++)
            {
                IntVec3 c = ring[i].cell;
                Rot4 rot = ring[i].rot;
                CellRect rect = GenAdj.OccupiedRect(c, rot, obstacle.size);
                bool ok = true;
                foreach (IntVec3 rc in rect)
                {
                    if (!rc.InBounds(map) || rc.InNoBuildEdgeArea(map) || !rc.Standable(map) || rc.GetEdifice(map) != null || rc.GetFirstItem(map) != null || rc.GetFirstPawn(map) != null)
                    {
                        ok = false; break;
                    }
                    if (rc.GetTerrain(map).IsWater || !rc.SupportsStructureType(map, obstacle.terrainAffordanceNeeded))
                    {
                        ok = false; break;
                    }
                    // Keep a clean exit corridor directly in front of gates/doors; continuous obstacle belt everywhere else.
                    if (doors.Any(d => d.DistanceToSquared(rc) <= 16))
                    {
                        ok = false; break;
                    }
                }
                if (!ok) continue;
                foreach (IntVec3 rc in rect)
                {
                    List<Thing> things = rc.GetThingList(map);
                    for (int ti = things.Count - 1; ti >= 0; ti--)
                    {
                        if (things[ti] is Plant plant && !plant.sown) plant.Destroy(DestroyMode.Vanish);
                    }
                }
                Thing t = ThingMaker.MakeThing(obstacle, stuff);
                t.SetFaction(faction);
                GenSpawn.Spawn(t, c, map, rot);
                placed++;
            }
            return placed;
        }

        private static int PlaceMedievalSiege(Map map, Settlement settlement, Faction faction, HskCombatExtendedAmmoProvider ammoProvider)
        {
            List<ThingDef> siegeDefs = new[] { "MedievalTimes_Ballista", "Medieval_Catapult" }
                .Select(n => DefDatabase<ThingDef>.GetNamedSilentFail(n))
                .Where(d => d != null && d.building?.IsTurret == true)
                .ToList();
            if (siegeDefs.Count == 0) return 0;

            List<Building> buildings = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                .OfType<Building>().Where(b => b.Faction == faction && b.def.IsEdifice()).ToList();
            if (buildings.Count < 20) return 0;

            int minX = buildings.Min(b => b.Position.x);
            int maxX = buildings.Max(b => b.Position.x);
            int minZ = buildings.Min(b => b.Position.z);
            int maxZ = buildings.Max(b => b.Position.z);
            int midX = (minX + maxX) / 2;
            int midZ = (minZ + maxZ) / 2;

            var anchors = new[]
            {
                (new IntVec3(midX, 0, maxZ + 5), Rot4.North),
                (new IntVec3(midX, 0, minZ - 5), Rot4.South),
                (new IntVec3(maxX + 5, 0, midZ), Rot4.East),
                (new IntVec3(minX - 5, 0, midZ), Rot4.West)
            };

            PawnKindDef crewKind = PickCombatCrewKind(faction);

            int placed = 0;
            for (int i = 0; i < anchors.Length; i++)
            {
                ThingDef def = siegeDefs[i % siegeDefs.Count];
                IntVec3 anchor = anchors[i].Item1;
                Rot4 rot = anchors[i].Item2;
                if (!CellFinder.TryFindRandomCellNear(anchor, map, 10, c => CanPlaceSiege(map, c, rot, def), out IntVec3 spot)) continue;

                foreach (IntVec3 c in GenAdj.OccupiedRect(spot, rot, def.size))
                {
                    Plant p = c.GetPlant(map);
                    if (p != null) p.Destroy();
                }

                ThingDef stuff = def.MadeFromStuff ? StrongStuff(def, faction) : null;
                Thing gun = ThingMaker.MakeThing(def, stuff);
                gun.SetFaction(faction);
                GenSpawn.Spawn(gun, spot, map, rot);
                // Drop a compact local ammo stack right beside the emplacement so CE's 40-cell NPC reload search always finds it.
                ammoProvider.TrySupplyTurret(gun, map, settlement, null, null);

                IntVec3 crewSpot = gun.InteractionCell.InBounds(map) && gun.InteractionCell.Standable(map) ? gun.InteractionCell : spot;
                if (CellFinder.TryFindRandomCellNear(crewSpot, map, 2, c => c.InBounds(map) && c.Standable(map) && c.GetFirstPawn(map) == null, out IntVec3 pawnCell))
                {
                    Pawn crew = PawnGenerator.GeneratePawn(new PawnGenerationRequest(crewKind, faction, PawnGenerationContext.NonPlayer, map.Tile, mustBeCapableOfViolence: true));
                    GenSpawn.Spawn(crew, pawnCell, map);
                    ammoProvider.TrySupplyPawn(crew, map, settlement);
                    LordMaker.MakeNewLord(faction, new LordJob_ManTurrets(), map, new[] { crew });
                    if (gun.TryGetComp<CompMannable>() != null && crew.jobs != null)
                        crew.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.ManTurret, gun), JobTag.Misc);
                }
                placed++;
            }
            return placed;
        }

        private static PawnKindDef PickCombatCrewKind(Faction faction)
        {
            if (faction?.def?.pawnGroupMakers != null)
            {
                foreach (PawnGroupMaker gm in faction.def.pawnGroupMakers)
                {
                    if (gm.kindDef == PawnGroupKindDefOf.Combat && gm.options != null && gm.options.Count > 0)
                        return gm.options.OrderBy(o => o.kind?.combatPower ?? 999f).First().kind;
                }
            }
            return faction?.def?.basicMemberKind ?? PawnKindDefOf.Villager;
        }

        private static bool CanPlaceSiege(Map map, IntVec3 spot, Rot4 rot, ThingDef def)
        {
            foreach (IntVec3 c in GenAdj.OccupiedRect(spot, rot, def.size))
            {
                if (!c.InBounds(map) || c.InNoBuildEdgeArea(map) || !c.Standable(map) || c.Roofed(map) || c.GetTerrain(map).IsWater) return false;
                if (c.GetEdifice(map) != null || c.GetFirstItem(map) != null || c.GetFirstPawn(map) != null) return false;
                if (!c.SupportsStructureType(map, def.terrainAffordanceNeeded)) return false;
            }
            IntVec3 interact = ThingUtility.InteractionCellWhenAt(def, spot, rot, map);
            return interact.InBounds(map) && interact.Standable(map) && !interact.Roofed(map)
                && !interact.GetTerrain(map).IsWater && interact.GetEdifice(map) == null && interact.GetFirstPawn(map) == null;
        }

        // Equips faction humanlike defenders with tech-appropriate HSK military uniform, body armor, and helmet
        // so garrisons wear cohesive military gear matching their settlement's tech level instead of civilian rags.
        private static int EquipGarrisonMilitaryGear(Map map, Faction faction, TechLevel tech)
        {
            if (tech < TechLevel.Medieval) return 0;
            string[] bodyDefs;
            string[] armorDefs;
            string[] helmetDefs;
            string[] pantsDefs;
            string[] bootsDefs;

            if (tech >= TechLevel.Spacer)
            {
                bodyDefs = new[] { "Apparel_MarineBodysuit", "Apparel_MarineShirt" };
                armorDefs = new[] { "Armor_PowerArmorLight", "Armor_PowerArmorMedium", "Armor_Commando", "Armor_CQC" };
                helmetDefs = new[] { "Helmet_PowerArmorLight", "Helmet_CQC", "Helmet_Siege", "Helmet_Phase" };
                pantsDefs = new[] { "Bottoms_Armored", "Bottoms_Combat" };
                bootsDefs = new[] { "Boots_Combat" };
            }
            else if (tech >= TechLevel.Industrial)
            {
                bodyDefs = new[] { "Apparel_MarineShirt" };
                armorDefs = new[] { "Armor_TacticalVest", "Armor_ColonialMarine" };
                helmetDefs = new[] { "Helmet_Tactical", "Helmet_ColonialMarine", "Helmet_Security" };
                pantsDefs = new[] { "Bottoms_Combat" };
                bootsDefs = new[] { "Boots_Combat" };
            }
            else // Medieval
            {
                bodyDefs = new string[0];
                armorDefs = new[] { "Armor_Brigandine", "Armor_Hauberk", "Armor_PlateVest" };
                helmetDefs = new[] { "Helmet_Kettlehat", "Helmet_Bascinet", "Helmet_Nasal" };
                pantsDefs = new string[0];
                bootsDefs = new[] { "Boots_Plated" };
            }

            List<Pawn> defenders = map.mapPawns.PawnsInFaction(faction)
                .Where(p => p != null && !p.Dead && p.RaceProps?.Humanlike == true && p.apparel != null)
                .ToList();
            int geared = 0;
            for (int i = 0; i < defenders.Count; i++)
            {
                Pawn p = defenders[i];
                bool added = false;
                added |= TryWearFromPool(p, bodyDefs, i, tech);
                added |= TryWearFromPool(p, pantsDefs, i, tech);
                added |= TryWearFromPool(p, bootsDefs, i, tech);
                added |= TryWearFromPool(p, armorDefs, i, tech);
                added |= TryWearFromPool(p, helmetDefs, i, tech);
                if (added)
                {
                    p.Drawer?.renderer?.SetAllGraphicsDirty();
                    geared++;
                }
            }
            return geared;
        }

        private static bool TryWearFromPool(Pawn pawn, string[] pool, int seed, TechLevel tech)
        {
            if (pool == null || pool.Length == 0) return false;
            for (int k = 0; k < pool.Length; k++)
            {
                ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(pool[(seed + k) % pool.Length]);
                if (def == null || !def.IsApparel) continue;
                ThingDef stuff = def.MadeFromStuff ? PickApparelStuff(def, tech) : null;
                if (def.MadeFromStuff && stuff == null) continue;
                if (!(ThingMaker.MakeThing(def, stuff) is Apparel ap)) continue;
                if (!ap.PawnCanWear(pawn, true)) { ap.Destroy(); continue; }
                // Replace conflicting lower-tier layers cleanly so military uniform/armor fits properly.
                List<Apparel> worn = pawn.apparel.WornApparel;
                for (int wi = worn.Count - 1; wi >= 0; wi--)
                {
                    Apparel old = worn[wi];
                    if (!ApparelUtility.CanWearTogether(def, old.def, pawn.RaceProps.body))
                    {
                        pawn.apparel.Remove(old);
                        if (!old.Destroyed) old.Destroy();
                    }
                }
                pawn.apparel.Wear(ap, dropReplacedApparel: false);
                return true;
            }
            return false;
        }

        private static ThingDef PickApparelStuff(ThingDef def, TechLevel tech)
        {
            List<ThingDef> allowed = GenStuff.AllowedStuffsFor(def).ToList();
            if (allowed.Count == 0) return null;
            var wanted = new List<string>();
            if (tech >= TechLevel.Spacer)
                wanted.AddRange(new[] { "Plasteel", "TitaniumBar", "Hyperweave", "Synthread", "Steel", "Kevlar" });
            else if (tech >= TechLevel.Industrial)
                wanted.AddRange(new[] { "Steel", "Kevlar", "Synthread", "Cloth", "Leather_Plain", "IronBar" });
            else
                wanted.AddRange(new[] { "IronBar", "Steel", "Bronze", "Leather_Plain", "Cloth" });
            foreach (string name in wanted)
            {
                ThingDef s = allowed.FirstOrDefault(a => a.defName == name);
                if (s != null) return s;
            }
            return GenStuff.DefaultStuffFor(def) ?? allowed.FirstOrDefault();
        }

        private static void PowerAllTurrets(Map map, Faction faction)
        {
            foreach (Building b in map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial).OfType<Building>())
            {
                if (b.Faction != faction) continue;
                CompPowerTrader power = b.TryGetComp<CompPowerTrader>();
                if (power?.PowerNet != null && power.Props.PowerConsumption > 0f)
                {
                    power.PowerOn = true;
                }
            }
        }

        private static ThingDef StrongStuff(ThingDef def, Faction faction)
        {
            if (!def.MadeFromStuff) return null;
            List<ThingDef> allowed = GenStuff.AllowedStuffsFor(def).ToList();
            var wanted = new List<string>();
            if (faction != null && faction.def.techLevel >= TechLevel.Spacer) wanted.Add("Plasteel");
            if (faction != null && faction.def.techLevel >= TechLevel.Industrial) wanted.AddRange(new[] { "ReinforcedConcrete", "Steel" });
            wanted.AddRange(new[] { "BlocksGranite", "BlocksLimestone", "WoodLog" });
            foreach (string name in wanted)
            {
                ThingDef s = allowed.FirstOrDefault(a => a.defName == name);
                if (s != null) return s;
            }
            return GenStuff.DefaultStuffFor(def);
        }
    }
}
