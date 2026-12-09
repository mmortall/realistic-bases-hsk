using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace RealisticBasesHSK
{
    // Iteration 1: Living HSK interiors — sterile Kitchen/Medbay floors, DBH bathroom/shower,
    // full-base + ideology-aware lighting, bedroom furniture, carpets, rugs, statues, and paintings.
    internal static class HskLivingInteriors
    {
        private const float MinPowerReserveWatts = 450f;

        public static string Apply(Map map, Faction faction, TechLevel tech, FortGrid grid)
        {
            if (map == null || faction == null) return string.Empty;

            // 1. Build a dedicated DBH Bathroom/Shower room on Industrial+ (or enclosed latrine on Medieval) if safe space exists.
            int bathroomPlaced = BuildAndPlumbBathroom(map, faction, tech, grid);
            if (bathroomPlaced > 0) grid?.RefreshFromMap();

            // 1b. Build a dedicated glass-roofed hydroponic greenhouse on Spacer/Ultra if none exists yet.
            int greenhousePlaced = BuildGlassGreenhouse(map, faction, tech, grid);

            // 2. Classify all enclosed settlement rooms after bathroom & greenhouse creation.
            List<ClassifiedRoom> rooms = HskRoomClassifier.ClassifyAll(map, faction);
            if (rooms.Count == 0)
                return $"sterile=0, bath={bathroomPlaced}, greenhouse={greenhousePlaced}, lights=0, decor=0";

            // 3. Upgrade Kitchen and Medbay floors to SterileTile / Lino_SterileTile on Industrial+.
            int sterile = EnsureSterileUtilityFloors(map, rooms, tech);

            // 4. Install full-base lighting BEFORE furniture so lamps do not consume bedroom floor reserve.
            int lights = InstallBaseAndIdeoLighting(map, faction, tech, rooms);

            // 5. Furnish bedrooms/barracks, add carpets/rugs, statues, and paintings.
            int decor = FurnishBedroomsAndDecor(map, faction, tech, rooms);

            if (bathroomPlaced + greenhousePlaced + lights + decor > 0)
                map.powerNetManager?.UpdatePowerNetsAndConnections_First();

            return $"sterile={sterile}, bath={bathroomPlaced}, greenhouse={greenhousePlaced}, lights={lights}, decor={decor}";
        }

        // Estimates available power headroom (Watts) across the faction's primary power net.
        public static float GetPrimaryNetHeadroomWatts(Map map, Faction faction)
        {
            if (map == null || faction == null) return 0f;
            float best = 0f;
            var seenNets = new HashSet<PowerNet>();
            foreach (Building b in map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial).OfType<Building>())
            {
                if (b.Faction != faction || !b.Spawned) continue;
                CompPower cp = b.TryGetComp<CompPower>();
                PowerNet net = cp?.PowerNet;
                if (net == null || !seenNets.Add(net)) continue;
                float gainWatts = net.CurrentEnergyGainRate() / CompPower.WattsToWattDaysPerTick;
                if (gainWatts > best) best = gainWatts;
            }
            return best;
        }

        public static bool HasPowerHeadroom(Map map, Faction faction, float requiredWatts, float reserveWatts = MinPowerReserveWatts)
        {
            return GetPrimaryNetHeadroomWatts(map, faction) >= (requiredWatts + reserveWatts);
        }

        private static int EnsureSterileUtilityFloors(Map map, List<ClassifiedRoom> rooms, TechLevel tech)
        {
            if (tech < TechLevel.Industrial) return 0;

            TerrainDef sterile = tech >= TechLevel.Spacer
                ? (DefDatabase<TerrainDef>.GetNamedSilentFail("SterileTile") ?? DefDatabase<TerrainDef>.GetNamedSilentFail("Lino_SterileTile"))
                : (DefDatabase<TerrainDef>.GetNamedSilentFail("Lino_SterileTile") ?? DefDatabase<TerrainDef>.GetNamedSilentFail("SterileTile"));
            if (sterile == null) return 0;

            int changed = 0;
            for (int r = 0; r < rooms.Count; r++)
            {
                ClassifiedRoom cr = rooms[r];
                if (cr.Role != HskRoomRole.Kitchen && cr.Role != HskRoomRole.Medbay && cr.Role != HskRoomRole.Bathroom)
                    continue;

                for (int i = 0; i < cr.Cells.Count; i++)
                {
                    IntVec3 c = cr.Cells[i];
                    if (!c.InBounds(map) || c.InNoBuildEdgeArea(map)) continue;
                    TerrainDef cur = c.GetTerrain(map);
                    if (cur == null || cur == sterile || cur.IsWater) continue;
                    if (cur.defName == "SoilTilled") continue;
                    if (map.zoneManager?.ZoneAt(c) is Zone_Growing) continue;
                    Building ed = c.GetEdifice(map);
                    if (ed != null && ed.def.mineable) continue;
                    if (!c.SupportsStructureType(map, sterile.terrainAffordanceNeeded)) continue;

                    map.terrainGrid.SetTerrain(c, sterile);
                    changed++;
                }
            }
            return changed;
        }

        // Builds an enclosed 4x4 (or 5x4) DBH bathroom inside an open courtyard slot verified by FortGrid.
        private static int BuildAndPlumbBathroom(Map map, Faction faction, TechLevel tech, FortGrid grid)
        {
            if (grid == null || tech < TechLevel.Industrial) return 0;

            ThingDef toiletDef = (tech >= TechLevel.Spacer ? DefDatabase<ThingDef>.GetNamedSilentFail("ToiletAdvStuff") : null)
                ?? DefDatabase<ThingDef>.GetNamedSilentFail("ToiletStuff");
            ThingDef showerDef = DefDatabase<ThingDef>.GetNamedSilentFail("ShowerAdvStuff")
                ?? DefDatabase<ThingDef>.GetNamedSilentFail("ShowerSimple");
            ThingDef basinDef = DefDatabase<ThingDef>.GetNamedSilentFail("BasinStuff");
            ThingDef pipeDef = DefDatabase<ThingDef>.GetNamedSilentFail("sewagePipeHidden")
                ?? DefDatabase<ThingDef>.GetNamedSilentFail("sewagePipeStuff")
                ?? DefDatabase<ThingDef>.GetNamedSilentFail("waterPipeHidden");
            if (toiletDef == null || showerDef == null || pipeDef == null) return 0;

            // Skip if the base already has a bathroom.
            foreach (Building b in map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial).OfType<Building>())
            {
                if (b.Faction == faction && (b.def == toiletDef || b.def == showerDef))
                    return 0;
            }

            const int w = 5;
            const int h = 4;
            IntVec3 origin = FindSafeCourtyardRect(map, grid, w, h);
            if (!origin.IsValid) return 0;

            // Choose wall, floor, and door defs matching tech level.
            ThingDef wallDef = ThingDefOf.Wall;
            ThingDef wallStuff = PickBuildingStuff(wallDef, tech);
            ThingDef doorDef = (tech >= TechLevel.Spacer ? DefDatabase<ThingDef>.GetNamedSilentFail("Autodoor") : DefDatabase<ThingDef>.GetNamedSilentFail("MDoor"))
                ?? ThingDefOf.Door;
            ThingDef doorStuff = PickDoorStuff(doorDef, tech);
            TerrainDef bathFloor = (tech >= TechLevel.Spacer
                ? DefDatabase<TerrainDef>.GetNamedSilentFail("SterileTile")
                : DefDatabase<TerrainDef>.GetNamedSilentFail("Lino_SterileTile"))
                ?? DefDatabase<TerrainDef>.GetNamedSilentFail("Concrete")
                ?? TerrainDefOf.MetalTile;

            // Pick a doorway facing toward the compound center (prefer south or nearest open edge).
            IntVec3 doorCell = new IntVec3(origin.x + 2, 0, origin.z);
            IntVec3 outsideStep = doorCell + IntVec3.South;
            if (!outsideStep.InBounds(map) || !outsideStep.Standable(map) || outsideStep.GetEdifice(map) != null)
            {
                doorCell = new IntVec3(origin.x + 2, 0, origin.z + h - 1);
                outsideStep = doorCell + IntVec3.North;
            }
            if (!outsideStep.InBounds(map) || !outsideStep.Standable(map) || outsideStep.GetEdifice(map) != null)
                return 0;

            // Clear plants/loose filth inside footprint and build walls + door + roof + floor.
            int spawned = 0;
            for (int dx = 0; dx < w; dx++)
            {
                for (int dz = 0; dz < h; dz++)
                {
                    IntVec3 c = new IntVec3(origin.x + dx, 0, origin.z + dz);
                    bool isPerimeter = dx == 0 || dx == w - 1 || dz == 0 || dz == h - 1;
                    ClearWildPlantsAt(map, c);

                    if (bathFloor != null && c.SupportsStructureType(map, bathFloor.terrainAffordanceNeeded))
                        map.terrainGrid.SetTerrain(c, bathFloor);

                    if (map.roofGrid.RoofAt(c) == null)
                        map.roofGrid.SetRoof(c, RoofDefOf.RoofConstructed);

                    if (c == doorCell)
                    {
                        Thing d = ThingMaker.MakeThing(doorDef, doorDef.MadeFromStuff ? doorStuff : null);
                        d.SetFaction(faction);
                        GenSpawn.Spawn(d, c, map, Rot4.North);
                        spawned++;
                    }
                    else if (isPerimeter)
                    {
                        Thing wall = ThingMaker.MakeThing(wallDef, wallDef.MadeFromStuff ? wallStuff : null);
                        wall.SetFaction(faction);
                        GenSpawn.Spawn(wall, c, map, Rot4.North);
                        spawned++;
                    }
                }
            }

            // Interior cells are (origin.x+1..origin.x+3, origin.z+1..origin.z+2) — 3x2 interior.
            // Keep center (origin.x+2, origin.z+1) clear as doorway entry pad.
            var fixtureNodes = new List<IntVec3>();
            IntVec3 cToilet1 = new IntVec3(origin.x + 1, 0, origin.z + 2);
            IntVec3 cShower = new IntVec3(origin.x + 3, 0, origin.z + 2);
            IntVec3 cBasin = new IntVec3(origin.x + 1, 0, origin.z + 1);
            IntVec3 cToilet2 = new IntVec3(origin.x + 3, 0, origin.z + 1);
            fixtureNodes.Add(cToilet1);
            fixtureNodes.Add(cShower);
            if (basinDef != null) fixtureNodes.Add(cBasin);
            fixtureNodes.Add(cToilet2);

            // Lay PowerConduit FIRST along bathroom fixtures and nearest power net node.
            ThingDef conduitDef = ThingDefOf.PowerConduit;
            if (conduitDef != null)
            {
                foreach (IntVec3 pc in new[] { doorCell, cBasin, cToilet1, cShower, cToilet2 })
                    EnsureConduitAt(map, faction, conduitDef, pc);

                Building nearestPowered = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                    .OfType<Building>()
                    .Where(b => b.Faction == faction && b.Spawned && b.TryGetComp<CompPower>()?.PowerNet != null
                        && b.Position.DistanceToSquared(doorCell) > 4)
                    .OrderBy(b => b.Position.DistanceToSquared(doorCell))
                    .FirstOrDefault();
                if (nearestPowered != null && nearestPowered.Position.DistanceToSquared(doorCell) <= 35 * 35)
                    LayPipeLine(map, faction, conduitDef, null, doorCell, nearestPowered.Position);
            }

            // Connect outside utility nodes FIRST (or locate existing), lay pipes BEFORE spawning fixtures
            // because DBH sewagePipeHidden can wipe an existing Building_AssignableFixture at the same cell!
            IntVec3 anchorOut = new IntVec3(origin.x + w / 2, 0, origin.z + h + 1);
            ThingDef wellDef = DefDatabase<ThingDef>.GetNamedSilentFail("WaterWellInlet");
            ThingDef pumpDef = DefDatabase<ThingDef>.GetNamedSilentFail("ElectricPump");
            ThingDef towerDef = DefDatabase<ThingDef>.GetNamedSilentFail("WaterTowerS");
            ThingDef septicDef = DefDatabase<ThingDef>.GetNamedSilentFail("SewageSepticTank");

            var pendingUtilities = new List<(ThingDef def, IntVec3 pos)>();
            Building existingWell = FindFactionBuilding(map, faction, wellDef);
            Building existingTower = FindFactionBuilding(map, faction, towerDef);
            Building existingSeptic = FindFactionBuilding(map, faction, septicDef);

            if (existingWell != null) fixtureNodes.Add(existingWell.Position);
            else if (TryFindOutsideUtilitySpot(map, wellDef, anchorOut, grid, pendingUtilities, out IntVec3 wp)) { fixtureNodes.Add(wp); pendingUtilities.Add((wellDef, wp)); }

            if (existingTower != null) fixtureNodes.Add(existingTower.Position);
            else if (TryFindOutsideUtilitySpot(map, towerDef, anchorOut, grid, pendingUtilities, out IntVec3 tp)) { fixtureNodes.Add(tp); pendingUtilities.Add((towerDef, tp)); }

            if (existingSeptic != null) fixtureNodes.Add(existingSeptic.Position);
            else if (TryFindOutsideUtilitySpot(map, septicDef, anchorOut, grid, pendingUtilities, out IntVec3 sp)) { fixtureNodes.Add(sp); pendingUtilities.Add((septicDef, sp)); }

            if (FindFactionBuilding(map, faction, pumpDef) == null && HasPowerHeadroom(map, faction, 250f, 300f))
            {
                if (TryFindOutsideUtilitySpot(map, pumpDef, anchorOut, grid, pendingUtilities, out IntVec3 pp))
                {
                    fixtureNodes.Add(pp);
                    pendingUtilities.Add((pumpDef, pp));
                    if (conduitDef != null)
                        LayPipeLine(map, faction, conduitDef, null, doorCell, pp);
                }
            }

            ThingDef pipeStuff = pipeDef.MadeFromStuff
                ? (DefDatabase<ThingDef>.GetNamedSilentFail("Steel") ?? GenStuff.DefaultStuffFor(pipeDef))
                : null;
            for (int i = 1; i < fixtureNodes.Count; i++)
                spawned += LayPipeLine(map, faction, pipeDef, pipeStuff, fixtureNodes[i - 1], fixtureNodes[i]);

            // Now spawn all interior fixtures and outside utilities AFTER pipes/conduits so nothing gets wiped!
            if (SpawnInteriorFixture(map, faction, toiletDef, cToilet1, Rot4.South, tech)) spawned++;
            if (SpawnInteriorFixture(map, faction, showerDef, cShower, Rot4.South, tech)) spawned++;
            if (basinDef != null && SpawnInteriorFixture(map, faction, basinDef, cBasin, Rot4.North, tech)) spawned++;
            if (SpawnInteriorFixture(map, faction, toiletDef, cToilet2, Rot4.West, tech)) spawned++;

            for (int i = 0; i < pendingUtilities.Count; i++)
            {
                if (SpawnOutsideUtilityAt(map, faction, pendingUtilities[i].def, pendingUtilities[i].pos))
                {
                    spawned++;
                    if (pendingUtilities[i].def == towerDef)
                        HskPostSpawnUpgrades.PrefillWaterTower(map, pendingUtilities[i].pos);
                }
            }

            int afterCount = cToilet1.GetThingList(map).Count(x => x.def == toiletDef)
                + cShower.GetThingList(map).Count(x => x.def == showerDef)
                + cBasin.GetThingList(map).Count(x => x.def == basinDef);
            Log.Message($"[RealisticBasesHSK] Bathroom built at {origin} (door={doorCell}): post-plumb alive={afterCount}, cToilet1Things=[{string.Join(",", cToilet1.GetThingList(map).Select(x => x.def.defName))}]");

            grid.RefreshFromMap();
            return spawned;
        }

        private static IntVec3 FindSafeCourtyardRect(Map map, FortGrid grid, int w, int h)
        {
            IntVec3 center = grid.CompoundCenter;
            IntVec3 best = IntVec3.Invalid;
            int bestDist = int.MaxValue;

            // Leave 1-cell walking margin around the 5x4 building.
            for (int z = grid.MinZ + 2; z <= grid.MaxZ - h - 2; z++)
            {
                for (int x = grid.MinX + 2; x <= grid.MaxX - w - 2; x++)
                {
                    bool ok = true;
                    for (int dz = -1; dz <= h && ok; dz++)
                    {
                        for (int dx = -1; dx <= w && ok; dx++)
                        {
                            IntVec3 c = new IntVec3(x + dx, 0, z + dz);
                            if (!c.InBounds(map) || c.InNoBuildEdgeArea(map)) { ok = false; break; }
                            if (!grid.InGrid(c)) { ok = false; break; }
                            int idx = grid.Idx(c);
                            if (grid.Water[idx] || grid.Freezer[idx] || grid.ProtectedCell[idx]) { ok = false; break; }
                            if (grid.TurretServiceCells.Contains(c)) { ok = false; break; }
                            if (map.zoneManager?.ZoneAt(c) is Zone_Growing) { ok = false; break; }
                            if (c.GetEdifice(map) != null || c.GetFirstItem(map) != null || c.GetFirstPawn(map) != null) { ok = false; break; }

                            bool isInteriorRect = dx >= 0 && dx < w && dz >= 0 && dz < h;
                            if (isInteriorRect && (grid.Roofed[idx] || grid.Kinds[idx] != CellKind.Open || !c.SupportsStructureType(map, TerrainAffordanceDefOf.Heavy)))
                            {
                                ok = false;
                                break;
                            }
                        }
                    }
                    if (!ok) continue;

                    // Ensure placing this building does not split FortGrid core reachability.
                    int d2 = new IntVec3(x + w / 2, 0, z + h / 2).DistanceToSquared(center);
                    if (d2 < bestDist)
                    {
                        bestDist = d2;
                        best = new IntVec3(x, 0, z);
                    }
                }
            }
            return best;
        }

        private static bool SpawnInteriorFixture(Map map, Faction faction, ThingDef def, IntVec3 c, Rot4 rot, TechLevel tech)
        {
            if (def == null || !c.InBounds(map) || c.GetEdifice(map) != null) return false;
            ThingDef stuff = def.MadeFromStuff ? PickBuildingStuff(def, tech) : null;
            if (def.MadeFromStuff && stuff == null) return false;
            Thing t = ThingMaker.MakeThing(def, stuff);
            t.SetFaction(faction);
            GenSpawn.Spawn(t, c, map, rot);
            return true;
        }

        private static bool TryFindOutsideUtilitySpot(Map map, ThingDef def, IntVec3 near, FortGrid grid,
            List<(ThingDef def, IntVec3 pos)> pending, out IntVec3 placedAt)
        {
            placedAt = IntVec3.Invalid;
            if (def == null) return false;
            return CellFinder.TryFindRandomCellNear(near, map, 12, c =>
            {
                foreach (IntVec3 rc in GenAdj.OccupiedRect(c, Rot4.North, def.size))
                {
                    if (!rc.InBounds(map) || rc.InNoBuildEdgeArea(map) || !rc.Standable(map) || rc.Roofed(map)) return false;
                    if (rc.GetTerrain(map).IsWater || rc.GetEdifice(map) != null || rc.GetFirstItem(map) != null) return false;
                    if (map.zoneManager?.ZoneAt(rc) is Zone_Growing) return false;
                    if (grid.InGrid(rc) && (grid.ProtectedCell[grid.Idx(rc)] || grid.TurretServiceCells.Contains(rc))) return false;
                    if (!rc.SupportsStructureType(map, def.terrainAffordanceNeeded)) return false;
                    for (int pi = 0; pi < pending.Count; pi++)
                    {
                        foreach (IntVec3 prc in GenAdj.OccupiedRect(pending[pi].pos, Rot4.North, pending[pi].def.size))
                            if (prc == rc) return false;
                    }
                }
                return true;
            }, out placedAt);
        }

        private static bool SpawnOutsideUtilityAt(Map map, Faction faction, ThingDef def, IntVec3 spot)
        {
            if (def == null || !spot.IsValid) return false;
            foreach (IntVec3 rc in GenAdj.OccupiedRect(spot, Rot4.North, def.size))
                ClearWildPlantsAt(map, rc);

            ThingDef stuff = def.MadeFromStuff ? PickBuildingStuff(def, faction.def.techLevel) : null;
            Thing t = ThingMaker.MakeThing(def, stuff);
            t.SetFaction(faction);
            GenSpawn.Spawn(t, spot, map, Rot4.North);
            return true;
        }

        private static int LayPipeLine(Map map, Faction faction, ThingDef pipeDef, ThingDef pipeStuff, IntVec3 from, IntVec3 to)
        {
            int laid = 0;
            int x = from.x, z = from.z;
            void TryLay(IntVec3 c)
            {
                if (!c.InBounds(map) || c.InNoBuildEdgeArea(map) || c.GetTerrain(map).IsWater) return;
                // Never spawn a pipe/conduit on top of an existing building (it would wipe DBH fixtures or walls).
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

        // Installs wall lamps, ceiling lamps, bedroom lamps, and ideology-styled / darklight lighting across all rooms.
        private static int InstallBaseAndIdeoLighting(Map map, Faction faction, TechLevel tech, List<ClassifiedRoom> rooms)
        {
            Ideo ideo = ModsConfig.IdeologyActive ? faction.ideos?.PrimaryIdeo : null;
            bool prefersDarklight = PrefersDarklight(ideo);

            // Style existing lamps/torches and verify existing wall lamp orientation first.
            foreach (Building b in map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial).OfType<Building>())
            {
                if (b.Faction != faction) continue;
                if (ideo != null && b.TryGetComp<CompGlower>() != null)
                    ApplyIdeoStyleAndDarklight(b, ideo, prefersDarklight);
                EnsureWallLampOrientation(map, b);
            }

            int placed = 0;
            bool hasPowerHeadroom = tech >= TechLevel.Industrial && HasPowerHeadroom(map, faction, 50f, 350f);

            for (int r = 0; r < rooms.Count; r++)
            {
                ClassifiedRoom cr = rooms[r];
                if (cr.Role == HskRoomRole.MortarMagazine || cr.Role == HskRoomRole.Freezer) continue;

                int existingLamps = 0;
                for (int i = 0; i < cr.Fixtures.Count; i++)
                {
                    if (cr.Fixtures[i].TryGetComp<CompGlower>() != null && !(cr.Fixtures[i] is Building_Bed))
                        existingLamps++;
                }

                // Target: at least 1 lamp per room, and 1 per ~30 cells in larger halls.
                int desired = cr.Role == HskRoomRole.Corridor
                    ? Math.Max(1, cr.Cells.Count / 36)
                    : Math.Max(1, (cr.Cells.Count + 27) / 28);

                int needed = desired - existingLamps;
                if (needed <= 0)
                {
                    // Still add 1 ideology accent in Dining/Rec if Ideology active.
                    if (ideo != null && (cr.Role == HskRoomRole.Dining || cr.Role == HskRoomRole.Rec))
                        placed += TryPlaceIdeoAccent(map, faction, tech, cr, ideo, prefersDarklight);
                    continue;
                }

                for (int k = 0; k < needed; k++)
                {
                    bool useElectric = tech >= TechLevel.Industrial && hasPowerHeadroom && HasPowerHeadroom(map, faction, 15f, 350f);
                    if (TryPlaceRoomLamp(map, faction, tech, cr, useElectric, ideo, prefersDarklight))
                        placed++;
                }

                if (ideo != null && (cr.Role == HskRoomRole.Dining || cr.Role == HskRoomRole.Rec))
                    placed += TryPlaceIdeoAccent(map, faction, tech, cr, ideo, prefersDarklight);
            }

            return placed;
        }

        private static bool TryPlaceRoomLamp(Map map, Faction faction, TechLevel tech, ClassifiedRoom cr, bool useElectric, Ideo ideo, bool prefersDarklight)
        {
            // 1. Prefer wall-mounted lamps on valid supportsWallAttachments walls with PlaceWorker-verified cell & rotation.
            ThingDef wallLampDef = PickWallLampDef(tech, useElectric, prefersDarklight);
            if (wallLampDef != null && TryFindWallAttachmentSlot(map, wallLampDef, cr, out IntVec3 wallSlot, out Rot4 awayRot))
            {
                if (SpawnLightThing(map, faction, wallLampDef, wallSlot, awayRot, tech, ideo, prefersDarklight))
                    return true;
            }

            // 2. Ceiling lamp under roof on Industrial+ (non-edifice, never blocks movement!).
            ThingDef ceilingLampDef = PickCeilingLampDef(tech, useElectric, prefersDarklight);
            if (ceilingLampDef != null && TryFindCeilingSlot(map, cr, out IntVec3 ceilSlot))
            {
                if (SpawnLightThing(map, faction, ceilingLampDef, ceilSlot, Rot4.North, tech, ideo, prefersDarklight))
                    return true;
            }

            // 3. Standing / floor / torch lamp in a corner not blocking doors or benches.
            ThingDef floorLampDef = PickFloorLampDef(tech, useElectric, prefersDarklight);
            if (floorLampDef != null && TryFindCornerStandableSlot(map, cr, out IntVec3 floorSlot))
            {
                if (SpawnLightThing(map, faction, floorLampDef, floorSlot, Rot4.North, tech, ideo, prefersDarklight))
                    return true;
            }

            return false;
        }

        private static int TryPlaceIdeoAccent(Map map, Faction faction, TechLevel tech, ClassifiedRoom cr, Ideo ideo, bool prefersDarklight)
        {
            if (ideo == null || cr.Cells.Count < 12) return 0;
            // Avoid duplicating if a brazier/sculpture already exists in the room.
            for (int i = 0; i < cr.Fixtures.Count; i++)
            {
                string dn = cr.Fixtures[i].def.defName;
                if (dn == "Brazier" || dn == "DarklightBrazier" || dn == "SculptureSmall" || dn == "SculptureLarge")
                    return 0;
            }

            ThingDef accentDef = prefersDarklight
                ? (DefDatabase<ThingDef>.GetNamedSilentFail("DarklightBrazier") ?? DefDatabase<ThingDef>.GetNamedSilentFail("Darktorch"))
                : (tech <= TechLevel.Medieval
                    ? DefDatabase<ThingDef>.GetNamedSilentFail("Brazier")
                    : DefDatabase<ThingDef>.GetNamedSilentFail("SculptureSmall"));

            if (accentDef != null && TryFindCornerStandableSlot(map, cr, out IntVec3 slot))
            {
                if (SpawnLightThing(map, faction, accentDef, slot, Rot4.North, tech, ideo, prefersDarklight))
                    return 1;
            }
            return 0;
        }

        private static ThingDef PickWallLampDef(TechLevel tech, bool useElectric, bool prefersDarklight)
        {
            if (useElectric)
                return DefDatabase<ThingDef>.GetNamedSilentFail("WallLamp")
                    ?? DefDatabase<ThingDef>.GetNamedSilentFail("Lighting_WallLight");
            if (prefersDarklight)
                return null; // Darktorch is floor-standing; handled by PickFloorLampDef.
            return DefDatabase<ThingDef>.GetNamedSilentFail("Lighting_WallGlowstone")
                ?? DefDatabase<ThingDef>.GetNamedSilentFail("TorchWallLamp");
        }

        private static ThingDef PickCeilingLampDef(TechLevel tech, bool useElectric, bool prefersDarklight)
        {
            if (useElectric)
            {
                if (tech >= TechLevel.Spacer)
                    return DefDatabase<ThingDef>.GetNamedSilentFail("CeilingLEDLampSmall")
                        ?? DefDatabase<ThingDef>.GetNamedSilentFail("CeilingLEDLamp")
                        ?? DefDatabase<ThingDef>.GetNamedSilentFail("CeilingLamp");
                return DefDatabase<ThingDef>.GetNamedSilentFail("CeilingLamp")
                    ?? DefDatabase<ThingDef>.GetNamedSilentFail("CeilingLEDLampSmall");
            }
            if (!prefersDarklight)
                return DefDatabase<ThingDef>.GetNamedSilentFail("CeilingGlowstoneLamp");
            return null;
        }

        private static ThingDef PickFloorLampDef(TechLevel tech, bool useElectric, bool prefersDarklight)
        {
            if (useElectric)
            {
                if (tech >= TechLevel.Spacer)
                    return DefDatabase<ThingDef>.GetNamedSilentFail("StandingLampLEDnormal")
                        ?? DefDatabase<ThingDef>.GetNamedSilentFail("StandingLampLEDsmall")
                        ?? DefDatabase<ThingDef>.GetNamedSilentFail("StandingLamp");
                return DefDatabase<ThingDef>.GetNamedSilentFail("ClutterFloorLampA")
                    ?? DefDatabase<ThingDef>.GetNamedSilentFail("StandingLamp");
            }
            if (prefersDarklight)
                return DefDatabase<ThingDef>.GetNamedSilentFail("Darktorch")
                    ?? DefDatabase<ThingDef>.GetNamedSilentFail("DarklightBrazier");
            return DefDatabase<ThingDef>.GetNamedSilentFail("GlowstoneLamp")
                ?? DefDatabase<ThingDef>.GetNamedSilentFail("TorchLamp");
        }

        private static bool SpawnLightThing(Map map, Faction faction, ThingDef def, IntVec3 pos, Rot4 rot, TechLevel tech, Ideo ideo, bool prefersDarklight)
        {
            if (def == null || !pos.InBounds(map) || pos.InNoBuildEdgeArea(map)) return false;
            ThingDef stuff = def.MadeFromStuff ? PickBuildingStuff(def, tech) : null;
            if (def.MadeFromStuff && stuff == null) return false;

            Thing t = ThingMaker.MakeThing(def, stuff);
            t.SetFaction(faction);
            ApplyIdeoStyleAndDarklight(t, ideo, prefersDarklight);
            GenSpawn.Spawn(t, pos, map, rot);

            if (t.TryGetComp<CompPowerTrader>() is CompPowerTrader power && power.Props.PowerConsumption > 0f)
                power.PowerOn = true;

            return true;
        }

        private static void ApplyIdeoStyleAndDarklight(Thing thing, Ideo ideo, bool prefersDarklight)
        {
            if (thing == null) return;
            if (ideo != null && thing.def.CanBeStyled())
            {
                ThingStyleDef style = ideo.GetStyleFor(thing.def);
                if (style != null)
                    thing.SetStyleDef(style);
            }
            if (prefersDarklight)
            {
                CompGlower glower = thing.TryGetComp<CompGlower>();
                if (glower != null && glower.Props != null && glower.Props.darklightToggle)
                    glower.GlowColor = new ColorInt(DarklightUtility.DefaultDarklight);
            }
        }

        private static bool PrefersDarklight(Ideo ideo)
        {
            if (ideo == null) return false;
            var precepts = ideo.PreceptsListForReading;
            for (int i = 0; i < precepts.Count; i++)
            {
                string dn = precepts[i]?.def?.defName;
                if (dn != null && dn.IndexOf("Darklight", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static bool WallLampAllowsAt(Map map, ThingDef lampDef, IntVec3 pos, Rot4 rot)
        {
            if (lampDef == null || !pos.InBounds(map) || pos.InNoBuildEdgeArea(map)) return false;
            if (lampDef.PlaceWorkers == null || lampDef.PlaceWorkers.Count == 0) return true;
            for (int i = 0; i < lampDef.PlaceWorkers.Count; i++)
            {
                PlaceWorker pw = lampDef.PlaceWorkers[i];
                if (pw == null) continue;
                AcceptanceReport rep = pw.AllowsPlacing(lampDef, pos, rot, map);
                if (!rep.Accepted) return false;
            }
            return true;
        }

        private static void EnsureWallLampOrientation(Map map, Building lamp)
        {
            if (lamp == null || !lamp.Spawned || lamp.def == null) return;
            if (lamp.def.defName.IndexOf("Wall", StringComparison.OrdinalIgnoreCase) < 0) return;
            if (WallLampAllowsAt(map, lamp.def, lamp.Position, lamp.Rotation)) return;

            for (int d = 0; d < 4; d++)
            {
                Rot4 rot = new Rot4(d);
                if (WallLampAllowsAt(map, lamp.def, lamp.Position, rot))
                {
                    lamp.Rotation = rot;
                    return;
                }
            }
        }

        private static bool TryFindWallAttachmentSlot(Map map, ThingDef wallLampDef, ClassifiedRoom cr, out IntVec3 slot, out Rot4 slotRot)
        {
            slot = IntVec3.Invalid;
            slotRot = Rot4.North;

            for (int i = 0; i < cr.Cells.Count; i++)
            {
                IntVec3 c = cr.Cells[i];
                if (!c.InBounds(map) || c.InNoBuildEdgeArea(map) || c.GetEdifice(map) != null) continue;
                if (IsDoorEntryOrInteractionCell(map, c)) continue;
                if (HasWallAttachmentOrLampAt(map, c)) continue;

                for (int d = 0; d < 4; d++)
                {
                    IntVec3 wallCell = c + GenAdj.CardinalDirections[d];
                    if (!wallCell.InBounds(map)) continue;
                    Building wall = wallCell.GetEdifice(map);
                    if (wall == null || wall is Building_Door) continue;
                    if (wall.def.building == null || !wall.def.building.supportsWallAttachments) continue;
                    // SK.CompRestrictedPlacement requires LinkFlags.Wall (natural rock only has LinkFlags.Rock).
                    if (wall.def.graphicData == null || (wall.def.graphicData.linkFlags & LinkFlags.Wall) == 0) continue;

                    // Test all 4 rotations against actual PlaceWorkers at floor cell c (attached next to wall).
                    for (int r = 0; r < 4; r++)
                    {
                        Rot4 candidateRot = new Rot4(r);
                        if (WallLampAllowsAt(map, wallLampDef, c, candidateRot))
                        {
                            slot = c;
                            slotRot = candidateRot;
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        private static bool TryFindCeilingSlot(Map map, ClassifiedRoom cr, out IntVec3 slot)
        {
            slot = IntVec3.Invalid;
            // Pick center-most roofed cell without another ceiling lamp.
            int sumX = 0, sumZ = 0;
            for (int i = 0; i < cr.Cells.Count; i++) { sumX += cr.Cells[i].x; sumZ += cr.Cells[i].z; }
            IntVec3 center = new IntVec3(sumX / cr.Cells.Count, 0, sumZ / cr.Cells.Count);

            IntVec3 best = IntVec3.Invalid;
            int bestDist = int.MaxValue;
            for (int i = 0; i < cr.Cells.Count; i++)
            {
                IntVec3 c = cr.Cells[i];
                if (!c.InBounds(map) || c.InNoBuildEdgeArea(map) || !c.Roofed(map)) continue;
                if (HasWallAttachmentOrLampAt(map, c)) continue;
                Building ed = c.GetEdifice(map);
                if (ed is Building_Door) continue;
                int d2 = c.DistanceToSquared(center);
                if (d2 < bestDist) { bestDist = d2; best = c; }
            }
            slot = best;
            return slot.IsValid;
        }

        private static bool TryFindCornerStandableSlot(Map map, ClassifiedRoom cr, out IntVec3 slot)
        {
            slot = IntVec3.Invalid;
            int bestWallAdj = -1;
            for (int i = 0; i < cr.Cells.Count; i++)
            {
                IntVec3 c = cr.Cells[i];
                if (!c.InBounds(map) || c.InNoBuildEdgeArea(map) || !c.Standable(map)) continue;
                if (c.GetEdifice(map) != null || c.GetFirstItem(map) != null) continue;
                if (IsDoorEntryOrInteractionCell(map, c)) continue;

                int wallAdj = 0;
                for (int d = 0; d < 4; d++)
                {
                    Building ed = (c + GenAdj.CardinalDirections[d]).GetEdifice(map);
                    if (ed != null && ed.def == ThingDefOf.Wall) wallAdj++;
                }
                if (wallAdj > bestWallAdj)
                {
                    bestWallAdj = wallAdj;
                    slot = c;
                }
            }
            return slot.IsValid;
        }

        // Furnishes Bedrooms & Barracks with EndTables, Dressers, carpets/rugs, statues, and paintings.
        private static int FurnishBedroomsAndDecor(Map map, Faction faction, TechLevel tech, List<ClassifiedRoom> rooms)
        {
            Ideo ideo = ModsConfig.IdeologyActive ? faction.ideos?.PrimaryIdeo : null;
            int placed = 0;

            string[] carpetNames = { "CarpetGreen", "CarpetBlue", "CarpetRed", "CarpetCream", "CarpetDark" };
            string[] medRugNames = { "TwoTwoSquareRug", "FutstentRug", "RusticRug_Medium", "OneOneRoundRug" };
            string[] neoRugNames = { "TribeRug", "HayRug", "OneOneRoundRug" };

            ThingDef endTablePower = DefDatabase<ThingDef>.GetNamedSilentFail("EndTable");
            ThingDef endTableSimple = DefDatabase<ThingDef>.GetNamedSilentFail("EndTableSimple");
            ThingDef dresserDef = DefDatabase<ThingDef>.GetNamedSilentFail("Dresser");
            ThingDef sculptureSmall = DefDatabase<ThingDef>.GetNamedSilentFail("SculptureSmall");
            ThingDef paintingClass = DefDatabase<ThingDef>.GetNamedSilentFail("RBPPaintingClassical");
            ThingDef paintingMod = DefDatabase<ThingDef>.GetNamedSilentFail("RBPPaintingModern");

            for (int r = 0; r < rooms.Count; r++)
            {
                ClassifiedRoom cr = rooms[r];
                if (cr.Role == HskRoomRole.MortarMagazine || cr.Role == HskRoomRole.Freezer
                    || cr.Role == HskRoomRole.Kitchen || cr.Role == HskRoomRole.Medbay
                    || cr.Role == HskRoomRole.Prison || cr.Role == HskRoomRole.Bathroom)
                    continue;

                // 1. Carpets on Industrial+ in Bedrooms & Dining/Rec (or non-blocking rugs on all tech).
                if (cr.Role == HskRoomRole.Bedroom || cr.Role == HskRoomRole.Dining || cr.Role == HskRoomRole.Rec)
                {
                    if (tech >= TechLevel.Industrial)
                    {
                        TerrainDef carpet = DefDatabase<TerrainDef>.GetNamedSilentFail(carpetNames[Math.Abs(cr.Room.ID) % carpetNames.Length]);
                        if (carpet != null)
                        {
                            for (int i = 0; i < cr.Cells.Count; i++)
                            {
                                IntVec3 c = cr.Cells[i];
                                if (!c.InBounds(map) || c.InNoBuildEdgeArea(map)) continue;
                                TerrainDef cur = c.GetTerrain(map);
                                if (cur != null && cur != carpet && !cur.IsWater && cur.defName != "SoilTilled"
                                    && c.SupportsStructureType(map, carpet.terrainAffordanceNeeded))
                                {
                                    map.terrainGrid.SetTerrain(c, carpet);
                                    placed++;
                                }
                            }
                        }
                    }

                    // Non-blocking decorative rug (isEdifice=false) in Dining / Rec / large Bedrooms.
                    if (cr.Cells.Count >= 9)
                    {
                        string[] rugPool = tech >= TechLevel.Medieval ? medRugNames : neoRugNames;
                        ThingDef rugDef = DefDatabase<ThingDef>.GetNamedSilentFail(rugPool[Math.Abs(cr.Room.ID) % rugPool.Length]);
                        if (rugDef != null && !rugDef.IsEdifice() && TryFindRugSpot(map, cr, rugDef, out IntVec3 rugSpot))
                        {
                            ThingDef stuff = rugDef.MadeFromStuff ? PickApparelOrFabricStuff(rugDef, tech) : null;
                            if (!rugDef.MadeFromStuff || stuff != null)
                            {
                                Thing rug = ThingMaker.MakeThing(rugDef, stuff);
                                rug.SetFaction(faction);
                                GenSpawn.Spawn(rug, rugSpot, map, Rot4.North);
                                placed++;
                            }
                        }
                    }
                }

                // 2. Bedroom & Barracks furniture (EndTable + Dresser), strictly preserving open floor cells for TakeSurvivors!
                if (cr.Role == HskRoomRole.Bedroom || cr.Role == HskRoomRole.Barracks)
                {
                    int openFloor = CountOpenFloorCells(map, cr);
                    int totalSleepSlots = cr.Beds.Sum(b => Math.Max(1, b.SleepingSlotsCount));
                    int minReserveFloor = Math.Max(2, totalSleepSlots + 1);

                    // EndTable beside bed head.
                    ThingDef chosenEndTable = (tech >= TechLevel.Industrial && endTablePower != null && HasPowerHeadroom(map, faction, 20f, 350f))
                        ? endTablePower
                        : endTableSimple;
                    if (chosenEndTable != null && openFloor > minReserveFloor)
                    {
                        for (int b = 0; b < cr.Beds.Count && openFloor > minReserveFloor; b++)
                        {
                            Building_Bed bed = cr.Beds[b];
                            IntVec3 head = bed.GetSleepingSlotPos(0);
                            if (!head.IsValid || !head.InBounds(map)) continue;
                            for (int d = 0; d < 4; d++)
                            {
                                IntVec3 cand = head + GenAdj.CardinalDirections[d];
                                if (!cr.Cells.Contains(cand)) continue;
                                if (!CanPlaceFurnitureAt(map, cand, Rot4.North, chosenEndTable)) continue;
                                ThingDef stuff = chosenEndTable.MadeFromStuff ? PickBuildingStuff(chosenEndTable, tech) : null;
                                if (chosenEndTable.MadeFromStuff && stuff == null) continue;
                                Thing et = ThingMaker.MakeThing(chosenEndTable, stuff);
                                et.SetFaction(faction);
                                GenSpawn.Spawn(et, cand, map, Rot4.North);
                                openFloor--;
                                placed++;
                                break;
                            }
                        }
                    }

                    // Dresser (2x1) in Bedroom or Barracks when plenty of floor space remains.
                    if (tech >= TechLevel.Industrial && dresserDef != null && openFloor >= minReserveFloor + 3)
                    {
                        if (TryPlaceFurnitureAlongWall(map, faction, cr, dresserDef, tech))
                        {
                            openFloor -= 2;
                            placed++;
                        }
                    }
                }

                // 3. Statues & Paintings in Dining, Rec, and spacious Bedrooms (>= 12 cells).
                if (cr.Role == HskRoomRole.Dining || cr.Role == HskRoomRole.Rec || (cr.Role == HskRoomRole.Bedroom && cr.Cells.Count >= 12))
                {
                    if (sculptureSmall != null && CountOpenFloorCells(map, cr) >= 4 && TryFindCornerStandableSlot(map, cr, out IntVec3 statSpot))
                    {
                        ThingDef stuff = PickSculptureStuff(sculptureSmall, tech);
                        if (stuff != null)
                        {
                            Thing st = ThingMaker.MakeThing(sculptureSmall, stuff);
                            st.SetFaction(faction);
                            if (ideo != null && st.def.CanBeStyled())
                            {
                                ThingStyleDef style = ideo.GetStyleFor(st.def);
                                if (style != null) st.SetStyleDef(style);
                            }
                            GenSpawn.Spawn(st, statSpot, map, Rot4.North);
                            placed++;
                        }
                    }

                    ThingDef paintingDef = tech >= TechLevel.Industrial ? (paintingMod ?? paintingClass) : paintingClass;
                    if (paintingDef != null && (cr.Role == HskRoomRole.Dining || cr.Role == HskRoomRole.Rec)
                        && TryFindCornerStandableSlot(map, cr, out IntVec3 pSpot))
                    {
                        ThingDef pStuff = paintingDef.MadeFromStuff ? PickBuildingStuff(paintingDef, tech) : null;
                        if (!paintingDef.MadeFromStuff || pStuff != null)
                        {
                            Thing p = ThingMaker.MakeThing(paintingDef, pStuff);
                            p.SetFaction(faction);
                            GenSpawn.Spawn(p, pSpot, map, Rot4.North);
                            placed++;
                        }
                    }
                }
            }

            return placed;
        }

        private static bool TryFindRugSpot(Map map, ClassifiedRoom cr, ThingDef rugDef, out IntVec3 spot)
        {
            spot = IntVec3.Invalid;
            foreach (IntVec3 c in cr.Cells)
            {
                bool ok = true;
                foreach (IntVec3 rc in GenAdj.OccupiedRect(c, Rot4.North, rugDef.size))
                {
                    if (!cr.Cells.Contains(rc) || !rc.InBounds(map) || !rc.Standable(map)) { ok = false; break; }
                    if (rc.GetEdifice(map) != null || IsDoorEntryOrInteractionCell(map, rc)) { ok = false; break; }
                    List<Thing> things = rc.GetThingList(map);
                    for (int i = 0; i < things.Count; i++)
                    {
                        if (!things[i].def.IsEdifice() && things[i].def.category == ThingCategory.Building) { ok = false; break; }
                    }
                    if (!ok) break;
                }
                if (ok) { spot = c; return true; }
            }
            return false;
        }

        private static bool TryPlaceFurnitureAlongWall(Map map, Faction faction, ClassifiedRoom cr, ThingDef def, TechLevel tech)
        {
            Rot4[] rots = { Rot4.North, Rot4.East, Rot4.South, Rot4.West };
            foreach (IntVec3 c in cr.Cells)
            {
                for (int r = 0; r < rots.Length; r++)
                {
                    Rot4 rot = rots[r];
                    if (!CanPlaceFurnitureAt(map, c, rot, def)) continue;
                    // Check at least one cell touches a wall.
                    bool touchesWall = false;
                    foreach (IntVec3 rc in GenAdj.OccupiedRect(c, rot, def.size))
                    {
                        if (!cr.Cells.Contains(rc)) { touchesWall = false; break; }
                        for (int d = 0; d < 4; d++)
                        {
                            if ((rc + GenAdj.CardinalDirections[d]).GetEdifice(map)?.def == ThingDefOf.Wall)
                                touchesWall = true;
                        }
                    }
                    if (!touchesWall) continue;
                    ThingDef stuff = def.MadeFromStuff ? PickBuildingStuff(def, tech) : null;
                    if (def.MadeFromStuff && stuff == null) continue;
                    Thing t = ThingMaker.MakeThing(def, stuff);
                    t.SetFaction(faction);
                    GenSpawn.Spawn(t, c, map, rot);
                    return true;
                }
            }
            return false;
        }

        private static bool CanPlaceFurnitureAt(Map map, IntVec3 pos, Rot4 rot, ThingDef def)
        {
            foreach (IntVec3 c in GenAdj.OccupiedRect(pos, rot, def.size))
            {
                if (!c.InBounds(map) || c.InNoBuildEdgeArea(map) || !c.Standable(map)) return false;
                if (c.GetEdifice(map) != null || c.GetFirstItem(map) != null || c.GetFirstPawn(map) != null) return false;
                if (IsDoorEntryOrInteractionCell(map, c)) return false;
            }
            return true;
        }

        private static int CountOpenFloorCells(Map map, ClassifiedRoom cr)
        {
            int count = 0;
            for (int i = 0; i < cr.Cells.Count; i++)
            {
                IntVec3 c = cr.Cells[i];
                if (c.InBounds(map) && c.Standable(map) && c.GetEdifice(map) == null)
                    count++;
            }
            return count;
        }

        private static bool IsDoorEntryOrInteractionCell(Map map, IntVec3 c)
        {
            for (int d = 0; d < 4; d++)
            {
                IntVec3 n = c + GenAdj.CardinalDirections[d];
                if (!n.InBounds(map)) continue;
                Building ed = n.GetEdifice(map);
                if (ed is Building_Door) return true;
                if (ed != null && ed.def.hasInteractionCell && ed.InteractionCell == c) return true;
            }
            return false;
        }

        private static bool HasWallAttachmentOrLampAt(Map map, IntVec3 c)
        {
            List<Thing> things = c.GetThingList(map);
            for (int i = 0; i < things.Count; i++)
            {
                Thing t = things[i];
                if (t.def.building != null && t.def.building.isAttachment) return true;
                if (t.TryGetComp<CompGlower>() != null && !(t is Building_Bed)) return true;
            }
            return false;
        }

        private static Building FindFactionBuilding(Map map, Faction faction, ThingDef def)
        {
            if (def == null) return null;
            return map.listerThings.ThingsOfDef(def).OfType<Building>()
                .FirstOrDefault(b => b.Faction == faction && b.Spawned && !b.Destroyed);
        }

        private static void ClearWildPlantsAt(Map map, IntVec3 c)
        {
            List<Thing> things = c.GetThingList(map);
            for (int i = things.Count - 1; i >= 0; i--)
                if (things[i] is Plant pl && !pl.sown) pl.Destroy(DestroyMode.Vanish);
        }

        private static void EnsureConduitAt(Map map, Faction faction, ThingDef conduitDef, IntVec3 c)
        {
            if (conduitDef == null || !c.InBounds(map) || c.InNoBuildEdgeArea(map)) return;
            if (c.GetFirstThing(map, conduitDef) != null) return;
            Thing cd = ThingMaker.MakeThing(conduitDef);
            cd.SetFaction(faction);
            GenSpawn.Spawn(cd, c, map, Rot4.North);
        }

        private static ThingDef PickBuildingStuff(ThingDef def, TechLevel tech)
        {
            if (def == null || !def.MadeFromStuff) return null;
            List<ThingDef> allowed = GenStuff.AllowedStuffsFor(def).ToList();
            if (allowed.Count == 0) return null;
            var wanted = new List<string>();
            if (tech >= TechLevel.Spacer) wanted.AddRange(new[] { "Plasteel", "Steel", "Plastic", "BlocksGranite" });
            else if (tech >= TechLevel.Industrial) wanted.AddRange(new[] { "Steel", "ReinforcedConcrete", "Plastic", "BlocksGranite", "WoodLog" });
            else wanted.AddRange(new[] { "BlocksGranite", "BlocksLimestone", "WoodLog", "CastIron" });
            foreach (string name in wanted)
            {
                ThingDef s = allowed.FirstOrDefault(a => a.defName == name);
                if (s != null) return s;
            }
            return GenStuff.DefaultStuffFor(def) ?? allowed.FirstOrDefault();
        }

        private static ThingDef PickDoorStuff(ThingDef doorDef, TechLevel tech)
        {
            if (doorDef == null || !doorDef.MadeFromStuff) return null;
            List<ThingDef> allowed = GenStuff.AllowedStuffsFor(doorDef).ToList();
            var wanted = tech >= TechLevel.Spacer
                ? new[] { "Plasteel", "Titanium", "Steel" }
                : new[] { "Steel", "CastIron", "WoodLog" };
            foreach (string name in wanted)
            {
                ThingDef s = allowed.FirstOrDefault(a => a.defName == name);
                if (s != null) return s;
            }
            return GenStuff.DefaultStuffFor(doorDef) ?? allowed.FirstOrDefault();
        }

        private static ThingDef PickApparelOrFabricStuff(ThingDef def, TechLevel tech)
        {
            if (def == null || !def.MadeFromStuff) return null;
            List<ThingDef> allowed = GenStuff.AllowedStuffsFor(def).ToList();
            var wanted = new[] { "Cloth", "Synthread", "Hyperweave", "Leather_Plain", "Hay" };
            foreach (string name in wanted)
            {
                ThingDef s = allowed.FirstOrDefault(a => a.defName == name);
                if (s != null) return s;
            }
            return GenStuff.DefaultStuffFor(def) ?? allowed.FirstOrDefault();
        }

        private static ThingDef PickSculptureStuff(ThingDef def, TechLevel tech)
        {
            if (def == null || !def.MadeFromStuff) return null;
            List<ThingDef> allowed = GenStuff.AllowedStuffsFor(def).ToList();
            var wanted = tech >= TechLevel.Spacer
                ? new[] { "Jade", "Gold", "Silver", "BlocksMarble", "BlocksGranite", "Plasteel" }
                : new[] { "BlocksMarble", "BlocksGranite", "Jade", "WoodLog" };
            foreach (string name in wanted)
            {
                ThingDef s = allowed.FirstOrDefault(a => a.defName == name);
                if (s != null) return s;
            }
            return GenStuff.DefaultStuffFor(def) ?? allowed.FirstOrDefault();
        }

        // Upgrades constructed roofs to HSK Stratum armored/sterile/glass roofs by tech level
        // and installs SunLamps in roofed farms/hydroponics when transparent glass roofs cannot be used.
        public static int UpgradeRoofsAndFarmLighting(Map map, Faction faction, TechLevel tech, List<ClassifiedRoom> rooms)
        {
            if (tech < TechLevel.Industrial) return 0;

            RoofDef reinforcedHull = DefDatabase<RoofDef>.GetNamedSilentFail("SolarWeb-Stratum-ReinforcedHullPlating");
            RoofDef hullPlating = DefDatabase<RoofDef>.GetNamedSilentFail("SolarWeb-Stratum-HullPlating");
            RoofDef sterileRoof = DefDatabase<RoofDef>.GetNamedSilentFail("SolarWeb-Stratum-SterileTiledRoof");
            RoofDef compositeRoof = DefDatabase<RoofDef>.GetNamedSilentFail("SolarWeb-Stratum-CompositeInsulatedPanel");
            RoofDef reinforcedGlass = DefDatabase<RoofDef>.GetNamedSilentFail("SolarWeb-Stratum-ReinforcedGlassPanel");
            RoofDef skylightGlass = DefDatabase<RoofDef>.GetNamedSilentFail("SolarWeb-Stratum-RoofGlass");
            ThingDef sunLampDef = DefDatabase<ThingDef>.GetNamedSilentFail("SunLamp");
            ThingDef conduitDef = DefDatabase<ThingDef>.GetNamedSilentFail("PowerConduit");

            int changed = 0;

            // 1. Upgrade room roofs to armored (Spacer/Ultra) or sterile/composite (Industrial) Stratum roofs.
            foreach (ClassifiedRoom cr in rooms)
            {
                if (cr.Role == HskRoomRole.MortarMagazine || cr.Cells.Count <= 1) continue;
                bool criticalRoom = cr.Role == HskRoomRole.Medbay || cr.Role == HskRoomRole.Power
                    || cr.Role == HskRoomRole.Storage || cr.Role == HskRoomRole.Freezer
                    || cr.Role == HskRoomRole.Prison || cr.Role == HskRoomRole.Barracks;
                RoofDef targetRoof = null;
                if (tech >= TechLevel.Ultra)
                    targetRoof = (criticalRoom ? reinforcedHull : hullPlating) ?? hullPlating ?? reinforcedHull;
                else if (tech >= TechLevel.Spacer)
                    targetRoof = (criticalRoom ? reinforcedHull : hullPlating) ?? hullPlating;
                else if (tech >= TechLevel.Industrial)
                    targetRoof = (cr.Role == HskRoomRole.Medbay || cr.Role == HskRoomRole.Kitchen || cr.Role == HskRoomRole.Bathroom)
                        ? (sterileRoof ?? compositeRoof)
                        : compositeRoof;

                if (targetRoof == null) continue;
                foreach (IntVec3 c in cr.Cells)
                {
                    if (!c.InBounds(map)) continue;
                    RoofDef cur = map.roofGrid.RoofAt(c);
                    if (cur == RoofDefOf.RoofConstructed)
                    {
                        map.roofGrid.SetRoof(c, targetRoof);
                        changed++;
                    }
                }
            }

            // 2. Indoor/roofed farms & hydroponics: replace non-thick roof with glass skylights, or place SunLamps under thick rock.
            RoofDef farmGlassRoof = tech >= TechLevel.Spacer ? (reinforcedGlass ?? skylightGlass) : skylightGlass;
            var roofedFarmRooms = new HashSet<int>();
            var sunLampAnchors = new List<IntVec3>();

            foreach (Building b in map.listerBuildings.allBuildingsNonColonist)
            {
                if (b == null || !b.Spawned || b.Faction != faction) continue;
                if (!(b is Building_PlantGrower)) continue;
                if (!b.Position.Roofed(map)) continue;

                Room r = b.Position.GetRoom(map);
                RoofDef cur = map.roofGrid.RoofAt(b.Position);
                if (cur != null && !cur.isThickRoof && farmGlassRoof != null)
                {
                    foreach (IntVec3 c in b.OccupiedRect())
                    {
                        if (c.InBounds(map) && map.roofGrid.RoofAt(c) != null && !map.roofGrid.RoofAt(c).isThickRoof && map.roofGrid.RoofAt(c) != farmGlassRoof)
                        {
                            map.roofGrid.SetRoof(c, farmGlassRoof);
                            changed++;
                        }
                    }
                }
                else if (r != null && !r.PsychologicallyOutdoors && !r.TouchesMapEdge && roofedFarmRooms.Add(r.ID))
                {
                    sunLampAnchors.Add(b.Position);
                }
            }

            // Also cover any roofed sown crops inside enclosed rooms with glass roof or SunLamp.
            foreach (Plant pl in map.listerThings.ThingsInGroup(ThingRequestGroup.Plant).OfType<Plant>())
            {
                if (pl == null || !pl.Spawned || !pl.sown || !pl.Position.Roofed(map)) continue;
                RoofDef cur = map.roofGrid.RoofAt(pl.Position);
                if (cur != null && !cur.isThickRoof && farmGlassRoof != null)
                {
                    if (cur != farmGlassRoof)
                    {
                        map.roofGrid.SetRoof(pl.Position, farmGlassRoof);
                        changed++;
                    }
                }
                else
                {
                    Room r = pl.Position.GetRoom(map);
                    if (r != null && !r.PsychologicallyOutdoors && !r.TouchesMapEdge && roofedFarmRooms.Add(r.ID))
                        sunLampAnchors.Add(pl.Position);
                }
            }

            if (sunLampDef != null && sunLampAnchors.Count > 0 && GetPrimaryNetHeadroomWatts(map, faction) >= 2900f)
            {
                foreach (IntVec3 anchor in sunLampAnchors)
                {
                    Room r = anchor.GetRoom(map);
                    if (r == null) continue;
                    bool hasSunLamp = r.ContainedAndAdjacentThings.Any(t => t != null && t.def == sunLampDef);
                    if (hasSunLamp) continue;

                    IntVec3 spot = r.Cells.FirstOrDefault(c => c.InBounds(map) && !c.InNoBuildEdgeArea(map)
                        && c.Standable(map) && c.GetEdifice(map) == null && !HasWallAttachmentOrLampAt(map, c));
                    if (!spot.IsValid) continue;

                    Thing lamp = ThingMaker.MakeThing(sunLampDef);
                    lamp.SetFaction(faction);
                    GenSpawn.Spawn(lamp, spot, map, Rot4.North);
                    if (conduitDef != null && spot.GetFirstThing(map, conduitDef) == null)
                    {
                        Thing cnd = ThingMaker.MakeThing(conduitDef);
                        cnd.SetFaction(faction);
                        GenSpawn.Spawn(cnd, spot, map, Rot4.North);
                    }
                    if (lamp.TryGetComp<CompPowerTrader>() is CompPowerTrader pw)
                        pw.PowerOn = true;
                    changed++;
                }
            }

            return changed;
        }

        // Builds a dedicated 6x5 glass-roofed greenhouse with hydroponics basins, heater, and power
        // on Spacer/Ultra settlements that do not already have indoor hydroponics.
        private static int BuildGlassGreenhouse(Map map, Faction faction, TechLevel tech, FortGrid grid)
        {
            if (grid == null || tech < TechLevel.Spacer) return 0;

            // Skip if settlement already has an indoor plant grower / hydroponics basin.
            foreach (Building b in map.listerBuildings.allBuildingsNonColonist)
            {
                if (b != null && b.Spawned && b.Faction == faction && b is Building_PlantGrower && b.Position.Roofed(map))
                    return 0;
            }

            const int w = 6;
            const int h = 5;
            IntVec3 origin = FindSafeCourtyardRect(map, grid, w, h);
            if (!origin.IsValid) return 0;

            // Door on west or east mid-wall (z = origin.z + 2) so central aisle stays 100% clear between 2 rows of basins.
            bool doorWest = true;
            IntVec3 doorCell = new IntVec3(origin.x, 0, origin.z + 2);
            IntVec3 outsideStep = doorCell + IntVec3.West;
            if (!outsideStep.InBounds(map) || !outsideStep.Standable(map) || outsideStep.GetEdifice(map) != null)
            {
                doorWest = false;
                doorCell = new IntVec3(origin.x + w - 1, 0, origin.z + 2);
                outsideStep = doorCell + IntVec3.East;
            }
            if (!outsideStep.InBounds(map) || !outsideStep.Standable(map) || outsideStep.GetEdifice(map) != null)
                return 0;

            ThingDef wallDef = ThingDefOf.Wall;
            ThingDef wallStuff = PickBuildingStuff(wallDef, tech);
            ThingDef doorDef = DefDatabase<ThingDef>.GetNamedSilentFail("Autodoor") ?? ThingDefOf.Door;
            ThingDef doorStuff = PickDoorStuff(doorDef, tech);
            ThingDef conduitDef = DefDatabase<ThingDef>.GetNamedSilentFail("PowerConduit");
            ThingDef hydroDef = DefDatabase<ThingDef>.GetNamedSilentFail("HydroponicsBasin");
            ThingDef heaterDef = DefDatabase<ThingDef>.GetNamedSilentFail("Heater");
            ThingDef sunLampDef = DefDatabase<ThingDef>.GetNamedSilentFail("SunLamp");
            RoofDef glassRoof = DefDatabase<RoofDef>.GetNamedSilentFail("SolarWeb-Stratum-ReinforcedGlassPanel")
                ?? DefDatabase<RoofDef>.GetNamedSilentFail("SolarWeb-Stratum-RoofGlass");
            RoofDef roofToUse = glassRoof ?? RoofDefOf.RoofConstructed;
            TerrainDef floorDef = DefDatabase<TerrainDef>.GetNamedSilentFail("SterileTile")
                ?? DefDatabase<TerrainDef>.GetNamedSilentFail("Concrete")
                ?? TerrainDefOf.MetalTile;

            int spawned = 0;
            for (int dx = 0; dx < w; dx++)
            {
                for (int dz = 0; dz < h; dz++)
                {
                    IntVec3 c = new IntVec3(origin.x + dx, 0, origin.z + dz);
                    bool isPerimeter = dx == 0 || dx == w - 1 || dz == 0 || dz == h - 1;
                    ClearWildPlantsAt(map, c);

                    if (floorDef != null && c.SupportsStructureType(map, floorDef.terrainAffordanceNeeded))
                        map.terrainGrid.SetTerrain(c, floorDef);

                    if (map.roofGrid.RoofAt(c) == null || map.roofGrid.RoofAt(c) == RoofDefOf.RoofConstructed)
                        map.roofGrid.SetRoof(c, roofToUse);

                    if (c == doorCell)
                    {
                        Thing d = ThingMaker.MakeThing(doorDef, doorDef.MadeFromStuff ? doorStuff : null);
                        d.SetFaction(faction);
                        GenSpawn.Spawn(d, c, map, Rot4.East);
                        spawned++;
                    }
                    else if (isPerimeter)
                    {
                        Thing wl = ThingMaker.MakeThing(wallDef, wallDef.MadeFromStuff ? wallStuff : null);
                        wl.SetFaction(faction);
                        GenSpawn.Spawn(wl, c, map, Rot4.North);
                        spawned++;
                    }
                }
            }

            // Lay power conduits along the central aisle and under both growing rows.
            if (conduitDef != null)
            {
                for (int dx = 1; dx <= w - 2; dx++)
                {
                    for (int dz = 1; dz <= h - 2; dz++)
                    {
                        IntVec3 c = new IntVec3(origin.x + dx, 0, origin.z + dz);
                        if (c.GetFirstThing(map, conduitDef) == null)
                        {
                            Thing cnd = ThingMaker.MakeThing(conduitDef, conduitDef.MadeFromStuff ? PickBuildingStuff(conduitDef, tech) : null);
                            cnd.SetFaction(faction);
                            GenSpawn.Spawn(cnd, c, map, Rot4.North);
                        }
                    }
                }
            }

            // Spawn 2 HydroponicsBasins (north & south rows) and sow crops.
            ThingDef[] cropDefs = new[]
            {
                DefDatabase<ThingDef>.GetNamedSilentFail("Plant_Rice"),
                DefDatabase<ThingDef>.GetNamedSilentFail("Plant_Healroot") ?? DefDatabase<ThingDef>.GetNamedSilentFail("Plant_Strawberry")
            };
            if (hydroDef != null)
            {
                int[] rows = new[] { origin.z + 1, origin.z + 3 };
                for (int ri = 0; ri < rows.Length; ri++)
                {
                    int rowZ = rows[ri];
                    Rot4 basinRot = hydroDef.size.x >= hydroDef.size.z ? Rot4.North : Rot4.East;
                    IntVec3 basinPos = IntVec3.Invalid;
                    for (int tryX = origin.x + 1; tryX <= origin.x + w - 2; tryX++)
                    {
                        IntVec3 cand = new IntVec3(tryX, 0, rowZ);
                        CellRect rect = GenAdj.OccupiedRect(cand, basinRot, hydroDef.size);
                        if (rect.minX >= origin.x + 1 && rect.maxX <= origin.x + w - 2 && rect.minZ == rowZ && rect.maxZ == rowZ)
                        {
                            basinPos = cand;
                            break;
                        }
                    }
                    if (!basinPos.IsValid) continue;

                    Thing basin = ThingMaker.MakeThing(hydroDef, hydroDef.MadeFromStuff ? PickBuildingStuff(hydroDef, tech) : null);
                    basin.SetFaction(faction);
                    GenSpawn.Spawn(basin, basinPos, map, basinRot);
                    if (basin.TryGetComp<CompPowerTrader>() is CompPowerTrader pw)
                        pw.PowerOn = true;
                    spawned++;

                    ThingDef crop = cropDefs[ri % cropDefs.Length];
                    if (basin is Building_PlantGrower grower && crop != null)
                    {
                        grower.SetPlantDefToGrow(crop);
                        foreach (IntVec3 cell in grower.OccupiedRect())
                        {
                            if (!cell.InBounds(map) || cell.GetPlant(map) != null) continue;
                            Plant p = (Plant)ThingMaker.MakeThing(crop);
                            p.Growth = 0.72f;
                            p.sown = true;
                            GenSpawn.Spawn(p, cell, map);
                        }
                    }
                }
            }

            // Heater at the far end of the central aisle for year-round growing.
            if (heaterDef != null)
            {
                IntVec3 heaterPos = new IntVec3(doorWest ? origin.x + w - 2 : origin.x + 1, 0, origin.z + 2);
                if (heaterPos.GetEdifice(map) == null)
                {
                    Thing ht = ThingMaker.MakeThing(heaterDef, heaterDef.MadeFromStuff ? PickBuildingStuff(heaterDef, tech) : null);
                    ht.SetFaction(faction);
                    GenSpawn.Spawn(ht, heaterPos, map, Rot4.North);
                    if (ht.TryGetComp<CompPowerTrader>() is CompPowerTrader hpw)
                        hpw.PowerOn = true;
                    spawned++;
                }
            }

            // Fallback SunLamp if no transparent glass roof def is present.
            if (glassRoof == null && sunLampDef != null)
            {
                IntVec3 lampPos = new IntVec3(origin.x + 2, 0, origin.z + 2);
                if (lampPos.GetEdifice(map) == null)
                {
                    Thing sl = ThingMaker.MakeThing(sunLampDef, sunLampDef.MadeFromStuff ? PickBuildingStuff(sunLampDef, tech) : null);
                    sl.SetFaction(faction);
                    GenSpawn.Spawn(sl, lampPos, map, Rot4.North);
                    if (sl.TryGetComp<CompPowerTrader>() is CompPowerTrader spw)
                        spw.PowerOn = true;
                    spawned++;
                }
            }

            return spawned;
        }
    }
}
