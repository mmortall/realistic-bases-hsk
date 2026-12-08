using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RealisticBases.Integration;
using RimWorld;
using UnityEngine;
using Verse;

namespace RealisticBasesHSK
{
    // Iteration 2: Economy & lived-in realism — depleted interior ore veins + DeepDrills with seats,
    // diverse multi-crop farms + farm lighting, diverse HSK meals, chest loot, and Spacer+ robots.
    internal static class HskLivingEconomy
    {
        public static string Apply(Map map, Faction faction, TechLevel tech, FortGrid grid, List<ClassifiedRoom> rooms)
        {
            if (map == null || faction == null) return string.Empty;

            int minedAndDrills = DepleteInteriorOreAndPlaceDrills(map, faction, tech, grid, out float drillWatts);
            List<ThingDef> sownCrops = DiversifyFarmsAndLighting(map, faction, tech, rooms, out int farmChanges, ref drillWatts);
            int foodStacks = DiversifyFoodInFreezersAndDining(map, faction, tech, rooms);
            int chestLoot = FillStorageChestsAndCrates(map, faction, tech, rooms, sownCrops);
            int robots = SpawnRobotsSpacerPlus(map, faction, tech, rooms, drillWatts);

            if (minedAndDrills + farmChanges + foodStacks + chestLoot + robots > 0)
                map.powerNetManager?.UpdatePowerNetsAndConnections_First();

            return $"oreDrills={minedAndDrills}, farms={farmChanges}, food={foodStacks}, loot={chestLoot}, robots={robots}";
        }

        // Depletes unmined Mineable* veins inside Medieval+ bases (replacing roof-critical/perimeter veins
        // with stone walls so perimeter & thick rock roofs stay intact) and places DeepDrills + Stool/Chair on Industrial+.
        private static int DepleteInteriorOreAndPlaceDrills(Map map, Faction faction, TechLevel tech, FortGrid grid, out float addedWatts)
        {
            addedWatts = 0f;
            if (grid == null || tech < TechLevel.Medieval) return 0;

            int changed = 0;
            ThingDef wallStuff = DefDatabase<ThingDef>.GetNamedSilentFail("BlocksGranite")
                ?? DefDatabase<ThingDef>.GetNamedSilentFail("BlocksLimestone")
                ?? ThingDefOf.BlocksGranite;
            TerrainDef minedFloor = DefDatabase<TerrainDef>.GetNamedSilentFail("FlagstoneGranite")
                ?? DefDatabase<TerrainDef>.GetNamedSilentFail("Concrete")
                ?? TerrainDefOf.Gravel;

            var openDrillCandidates = new List<IntVec3>();
            HashSet<IntVec3> preQueuedCollapses = map.roofCollapseBuffer != null
                ? new HashSet<IntVec3>(map.roofCollapseBuffer.CellsMarkedToCollapse)
                : null;

            // 1. Scan inside FortGrid interior (inset by 2 cells from FortGrid border so outer mountain walls stay natural).
            for (int z = grid.MinZ + 2; z <= grid.MaxZ - 2; z++)
            {
                for (int x = grid.MinX + 2; x <= grid.MaxX - 2; x++)
                {
                    IntVec3 c = new IntVec3(x, 0, z);
                    if (!c.InBounds(map) || c.InNoBuildEdgeArea(map)) continue;
                    Building ed = c.GetEdifice(map);
                    if (ed == null || !ed.def.mineable) continue;
                    // Only target ore veins inside/near the settlement buildings (skip plain natural stone unless surrounded by base).
                    if (ed.def.building?.mineableThing == null) continue;

                    bool nearFactionBuilding = false;
                    for (int dz = -6; dz <= 6 && !nearFactionBuilding; dz++)
                    {
                        for (int dx = -6; dx <= 6; dx++)
                        {
                            IntVec3 n = new IntVec3(c.x + dx, 0, c.z + dz);
                            if (!n.InBounds(map)) continue;
                            Building nb = n.GetEdifice(map);
                            if (nb != null && nb.Faction == faction) { nearFactionBuilding = true; break; }
                        }
                    }
                    if (!nearFactionBuilding) continue;

                    // Check if removing this vein would leave thick roof unsupported or breach an outer perimeter face.
                    bool touchesWildOutside = false;
                    int supportNeighbors = 0;
                    for (int d = 0; d < 4; d++)
                    {
                        IntVec3 n = c + GenAdj.CardinalDirections[d];
                        if (!n.InBounds(map)) { touchesWildOutside = true; continue; }
                        Room nr = n.GetRoom(map);
                        if (nr != null && nr.TouchesMapEdge) touchesWildOutside = true;
                        Building ned = n.GetEdifice(map);
                        if (ned != null && (ned.def.holdsRoof || ned.def.mineable)) supportNeighbors++;
                    }

                    RoofDef roof = map.roofGrid.RoofAt(c);
                    bool thickRoof = roof != null && roof.isThickRoof;
                    bool roofNeedsHolder = roof != null && !RoofCollapseUtility.WithinRangeOfRoofHolder(c, map);

                    ed.Destroy(DestroyMode.Vanish);
                    if (touchesWildOutside || thickRoof || roofNeedsHolder || supportNeighbors >= 3)
                    {
                        // Replace with stone Wall so rooms stay sealed and thick roofs never collapse.
                        Thing wall = ThingMaker.MakeThing(ThingDefOf.Wall, wallStuff);
                        wall.SetFaction(faction);
                        GenSpawn.Spawn(wall, c, map, Rot4.North);
                    }
                    else
                    {
                        if (minedFloor != null && c.SupportsStructureType(map, minedFloor.terrainAffordanceNeeded))
                            map.terrainGrid.SetTerrain(c, minedFloor);
                        openDrillCandidates.Add(c);
                    }
                    changed++;
                }
            }

            if (changed > 0 && map.roofCollapseBuffer != null && preQueuedCollapses != null)
            {
                List<IntVec3> marked = map.roofCollapseBuffer.CellsMarkedToCollapse;
                for (int i = marked.Count - 1; i >= 0; i--)
                {
                    if (!preQueuedCollapses.Contains(marked[i]))
                        marked.RemoveAt(i);
                }
            }

            // 2. Place 1-2 DeepDrills with Stool/DiningChair on Industrial+ bases (power-budgeted).
            if (tech >= TechLevel.Industrial)
            {
                ThingDef drillDef = DefDatabase<ThingDef>.GetNamedSilentFail("DeepDrill");
                ThingDef seatDef = tech >= TechLevel.Spacer
                    ? (DefDatabase<ThingDef>.GetNamedSilentFail("DiningChair") ?? DefDatabase<ThingDef>.GetNamedSilentFail("Stool"))
                    : DefDatabase<ThingDef>.GetNamedSilentFail("Stool");

                if (drillDef != null)
                {
                    int targetDrills = tech >= TechLevel.Spacer ? 2 : 1;
                    int placedDrills = 0;

                    // Prefer open spots near depleted veins or open compound courtyard.
                    if (openDrillCandidates.Count == 0)
                    {
                        for (int z = grid.MinZ + 4; z <= grid.MaxZ - 4; z++)
                        {
                            for (int x = grid.MinX + 4; x <= grid.MaxX - 4; x++)
                            {
                                IntVec3 c = new IntVec3(x, 0, z);
                                int idx = grid.Idx(c);
                                if (grid.Kinds[idx] == CellKind.Open && !grid.Water[idx] && !grid.Roofed[idx]
                                    && !grid.ProtectedCell[idx] && !grid.TurretServiceCells.Contains(c)
                                    && !(map.zoneManager?.ZoneAt(c) is Zone_Growing))
                                {
                                    openDrillCandidates.Add(c);
                                }
                            }
                        }
                    }

                    string[] oreNames = tech >= TechLevel.Spacer
                        ? new[] { "Ilmenite", "Iron", "Gold", "Uranium", "Copper" }
                        : new[] { "Iron", "Coal", "Copper", "Aluminium" };

                    for (int i = 0; i < openDrillCandidates.Count && placedDrills < targetDrills; i += Math.Max(1, openDrillCandidates.Count / 8))
                    {
                        if (!HskLivingInteriors.HasPowerHeadroom(map, faction, addedWatts + 400f, 350f)) break;
                        IntVec3 spot = openDrillCandidates[i];
                        if (!CanPlaceDrillWithSeat(map, spot, drillDef, seatDef, out Rot4 rot, out IntVec3 seatCell)) continue;

                        // Ensure deep resource grid has HSK ore under the drill.
                        ThingDef oreDef = null;
                        for (int k = 0; k < oreNames.Length; k++)
                        {
                            oreDef = DefDatabase<ThingDef>.GetNamedSilentFail(oreNames[(placedDrills + k) % oreNames.Length]);
                            if (oreDef != null) break;
                        }
                        if (oreDef != null && map.deepResourceGrid != null)
                        {
                            foreach (IntVec3 dc in GenAdj.OccupiedRect(spot, rot, drillDef.size))
                            {
                                if (dc.InBounds(map))
                                    map.deepResourceGrid.SetAt(dc, oreDef, 300);
                            }
                        }

                        ThingDef drillStuff = drillDef.MadeFromStuff ? PickMetalStuff(drillDef, tech) : null;
                        Thing drill = ThingMaker.MakeThing(drillDef, drillStuff);
                        drill.SetFaction(faction);
                        GenSpawn.Spawn(drill, spot, map, rot);
                        if (drill.TryGetComp<CompPowerTrader>() is CompPowerTrader pt) pt.PowerOn = true;

                        if (seatDef != null && seatCell.IsValid)
                        {
                            ThingDef seatStuff = seatDef.MadeFromStuff ? PickSeatStuff(seatDef, tech) : null;
                            if (!seatDef.MadeFromStuff || seatStuff != null)
                            {
                                Thing seat = ThingMaker.MakeThing(seatDef, seatStuff);
                                seat.SetFaction(faction);
                                GenSpawn.Spawn(seat, seatCell, map, rot);
                            }
                        }
                        placedDrills++;
                        addedWatts += 400f;
                        changed++;
                    }
                }
            }

            return changed;
        }

        private static bool CanPlaceDrillWithSeat(Map map, IntVec3 spot, ThingDef drillDef, ThingDef seatDef, out Rot4 rot, out IntVec3 seatCell)
        {
            rot = Rot4.South;
            seatCell = IntVec3.Invalid;
            if (!spot.InBounds(map) || spot.InNoBuildEdgeArea(map)) return false;

            Rot4[] rots = { Rot4.South, Rot4.North, Rot4.East, Rot4.West };
            for (int r = 0; r < rots.Length; r++)
            {
                Rot4 candRot = rots[r];
                bool ok = true;
                foreach (IntVec3 c in GenAdj.OccupiedRect(spot, candRot, drillDef.size))
                {
                    if (!c.InBounds(map) || c.InNoBuildEdgeArea(map) || !c.Standable(map) || c.GetEdifice(map) != null || c.GetFirstItem(map) != null || c.GetFirstPawn(map) != null)
                    {
                        ok = false; break;
                    }
                    if (!c.SupportsStructureType(map, drillDef.terrainAffordanceNeeded)) { ok = false; break; }
                }
                if (!ok) continue;

                IntVec3 interact = ThingUtility.InteractionCellWhenAt(drillDef, spot, candRot, map);
                if (!interact.InBounds(map) || interact.InNoBuildEdgeArea(map) || !interact.Standable(map)
                    || interact.GetEdifice(map) != null || interact.GetFirstItem(map) != null || interact.GetFirstPawn(map) != null)
                    continue;

                rot = candRot;
                seatCell = seatDef != null ? interact : IntVec3.Invalid;
                return true;
            }
            return false;
        }

        // Splits settlement soil crops into 3-4 diverse HSK crop strips and installs grow lights / SunLamps on Industrial+.
        private static List<ThingDef> DiversifyFarmsAndLighting(Map map, Faction faction, TechLevel tech,
            List<ClassifiedRoom> rooms, out int changed, ref float addedWatts)
        {
            changed = 0;
            var usedCrops = new List<ThingDef>();

            string[] cropNames;
            if (tech >= TechLevel.Spacer)
                cropNames = new[] { "Plant_Corn", "Plant_Strawberry", "PlantTomato", "Plant_Healroot", "Plant_Tea" };
            else if (tech >= TechLevel.Industrial)
                cropNames = new[] { "Plant_Corn", "PlantTomato", "Plant_Coffee", "Plant_Healroot", "Plant_Cotton" };
            else if (tech >= TechLevel.Medieval)
                cropNames = new[] { "Plant_Rice", "Plantwheat", "Plant_Strawberry", "Plant_Hops", "Plant_Healroot" };
            else
                cropNames = new[] { "Plant_Potato", "Plant_Corn", "PlantCarrot", "Plant_Healroot", "Plant_Cotton" };

            var pool = new List<ThingDef>();
            for (int i = 0; i < cropNames.Length; i++)
            {
                ThingDef d = DefDatabase<ThingDef>.GetNamedSilentFail(cropNames[i]);
                if (d?.plant != null && d.plant.Sowable) pool.Add(d);
            }
            if (pool.Count == 0) return usedCrops;

            List<Plant> sownPlants = map.listerThings.ThingsInGroup(ThingRequestGroup.Plant)
                .OfType<Plant>().Where(p => p.sown && !p.Destroyed && p.Position.InBounds(map)
                    && !(p.Position.GetEdifice(map) is Building_PlantGrower)).ToList();
            if (sownPlants.Count == 0) return usedCrops;

            int minX = sownPlants.Min(p => p.Position.x);
            int maxX = sownPlants.Max(p => p.Position.x);
            int spanX = Math.Max(1, maxX - minX + 1);
            int bands = Math.Min(pool.Count, Math.Max(2, spanX / 3));

            for (int i = 0; i < sownPlants.Count; i++)
            {
                Plant pl = sownPlants[i];
                IntVec3 c = pl.Position;
                int band = Math.Min(bands - 1, ((c.x - minX) * bands) / spanX);
                ThingDef targetCrop = pool[band % pool.Count];
                if (!usedCrops.Contains(targetCrop)) usedCrops.Add(targetCrop);

                if (pl.def == targetCrop) continue;
                float fertility = map.fertilityGrid.FertilityAt(c);
                if (fertility < targetCrop.plant.fertilityMin) continue;

                float growth = Mathf.Clamp(pl.Growth, 0.35f, 0.95f);
                pl.Destroy(DestroyMode.Vanish);
                Plant np = (Plant)ThingMaker.MakeThing(targetCrop);
                np.Growth = growth;
                GenSpawn.Spawn(np, c, map);
                changed++;
            }

            // Update Zone_Growing plant defs so colonists sow the primary crop in each zone.
            if (map.zoneManager != null)
            {
                foreach (Zone z in map.zoneManager.AllZones)
                {
                    if (z is Zone_Growing zg && pool.Count > 0)
                        zg.SetPlantDefToGrow(pool[Math.Abs(zg.ID) % pool.Count]);
                }
            }

            // Add grow lighting in enclosed hydroponics / greenhouses (SunLamp) or compact LED edge lamps on open fields.
            if (tech >= TechLevel.Industrial)
            {
                if (rooms != null)
                {
                    ThingDef sunLampDef = DefDatabase<ThingDef>.GetNamedSilentFail("SunLamp");
                    if (sunLampDef != null)
                    {
                        foreach (ClassifiedRoom hr in rooms)
                        {
                            if (hr.Role != HskRoomRole.Hydroponics) continue;
                            if (hr.Fixtures.Any(f => f.def == sunLampDef || f.def.defName == "NewHydroponicsBasin")) continue;
                            if (!HskLivingInteriors.HasPowerHeadroom(map, faction, addedWatts + 2000f, 350f)) break;
                            IntVec3 centerCell = hr.Cells.FirstOrDefault(c => c.InBounds(map) && c.Standable(map)
                                && c.GetEdifice(map) == null && c.GetFirstItem(map) == null);
                            if (centerCell.IsValid)
                            {
                                Thing sl = ThingMaker.MakeThing(sunLampDef);
                                sl.SetFaction(faction);
                                GenSpawn.Spawn(sl, centerCell, map, Rot4.North);
                                if (sl.TryGetComp<CompPowerTrader>() is CompPowerTrader pt) pt.PowerOn = true;
                                addedWatts += 2000f;
                                changed++;
                            }
                        }
                    }
                }

                ThingDef edgeLamp = DefDatabase<ThingDef>.GetNamedSilentFail("Lighting_PathLamp")
                    ?? DefDatabase<ThingDef>.GetNamedSilentFail("StandingLampLEDsmall");
                if (edgeLamp != null && sownPlants.Count > 0 && HskLivingInteriors.HasPowerHeadroom(map, faction, addedWatts + 40f, 350f))
                {
                    IntVec3 corner1 = new IntVec3(minX, 0, sownPlants.Min(p => p.Position.z));
                    IntVec3 corner2 = new IntVec3(maxX, 0, sownPlants.Max(p => p.Position.z));
                    foreach (IntVec3 anchor in new[] { corner1 + IntVec3.West, corner2 + IntVec3.East })
                    {
                        if (!anchor.InBounds(map) || anchor.InNoBuildEdgeArea(map) || !anchor.Standable(map)) continue;
                        if (anchor.GetEdifice(map) != null || anchor.GetTerrain(map).IsWater) continue;
                        ThingDef stuff = edgeLamp.MadeFromStuff ? PickMetalStuff(edgeLamp, tech) : null;
                        if (edgeLamp.MadeFromStuff && stuff == null) continue;
                        Thing l = ThingMaker.MakeThing(edgeLamp, stuff);
                        l.SetFaction(faction);
                        GenSpawn.Spawn(l, anchor, map, Rot4.North);
                        if (l.TryGetComp<CompPowerTrader>() is CompPowerTrader pt) pt.PowerOn = true;
                        changed++;
                    }
                }
            }

            return usedCrops;
        }

        // Adds diverse HSK meals, stews, soups, canned rations, and drinks inside Freezer / Kitchen / Dining.
        private static int DiversifyFoodInFreezersAndDining(Map map, Faction faction, TechLevel tech, List<ClassifiedRoom> rooms)
        {
            string[] perishableNames;
            string[] dryNames;

            if (tech >= TechLevel.Spacer)
            {
                perishableNames = new[] { "MealLavish", "Pizza", "MeatBurger", "MisoSoup", "PieBlueberry", "IceCream" };
                dryNames = new[] { "MealSurvivalPack", "Alcohol_Wine", "Chocolate" };
            }
            else if (tech >= TechLevel.Industrial)
            {
                perishableNames = new[] { "HeartyStew", "Pelmeni", "GrilledCheese", "MealFine", "MeatSoup" };
                dryNames = new[] { "BasicCannedFood", "MetalCannedMeat_prime", "Cuptea", "Beer" };
            }
            else if (tech >= TechLevel.Medieval)
            {
                perishableNames = new[] { "MeatSoup", "HeartyStew", "bread", "Cheese" };
                dryNames = new[] { "MealJerky", "driedfruit", "Alcohol_Cider", "Beer" };
            }
            else
            {
                perishableNames = new[] { "RoastedMeat", "MealSimple" };
                dryNames = new[] { "Pemmican", "MealJerky", "driedfruit" };
            }

            int spawned = 0;
            for (int r = 0; r < rooms.Count && spawned < 10; r++)
            {
                ClassifiedRoom cr = rooms[r];
                if (cr.Role != HskRoomRole.Freezer && cr.Role != HskRoomRole.Kitchen && cr.Role != HskRoomRole.Dining)
                    continue;

                string[] pool = cr.Role == HskRoomRole.Freezer ? perishableNames : dryNames;
                bool placedInRoom = false;
                for (int i = 0; i < cr.Fixtures.Count && spawned < 10; i++)
                {
                    if (!(cr.Fixtures[i] is Building_Storage shelf) || shelf.Faction != faction) continue;
                    ThingDef foodDef = DefDatabase<ThingDef>.GetNamedSilentFail(pool[(r + i) % pool.Length]);
                    if (foodDef == null || !shelf.GetStoreSettings().AllowedToAccept(foodDef)) continue;

                    IntVec3 cell = shelf.Position;
                    List<Thing> cellThings = cell.GetThingList(map);
                    int itemCount = cellThings.Count(t => t.def.category == ThingCategory.Item);
                    if (itemCount >= shelf.def.building.maxItemsInCell)
                    {
                        Thing simple = cellThings.FirstOrDefault(t => (t.def == ThingDefOf.MealSimple || t.def.defName == "Pemmican")
                            && P5PhysicalSaleStock.Tracked(t) == null && P5ReserveState.AllocationFor(t) == null);
                        if (simple != null && !simple.Destroyed)
                            simple.Destroy(DestroyMode.Vanish);
                        else
                            continue;
                    }

                    Thing food = ThingMaker.MakeThing(foodDef);
                    food.stackCount = Math.Min(foodDef.stackLimit, foodDef.stackLimit >= 50 ? 25 : 8);
                    GenSpawn.Spawn(food, cell, map);
                    spawned++;
                    placedInRoom = true;
                }

                // Fallback: if Freezer/Kitchen/Dining has no shelves, drop 2 diverse food stacks on open floor cells.
                if (!placedInRoom && spawned < 10)
                {
                    for (int k = 0; k < cr.Cells.Count && spawned < 10; k++)
                    {
                        IntVec3 c = cr.Cells[k];
                        if (!c.InBounds(map) || !c.Standable(map) || c.GetEdifice(map) != null || c.GetFirstItem(map) != null) continue;
                        ThingDef foodDef = DefDatabase<ThingDef>.GetNamedSilentFail(pool[(r + k) % pool.Length]);
                        if (foodDef == null) continue;
                        Thing food = ThingMaker.MakeThing(foodDef);
                        food.stackCount = Math.Min(foodDef.stackLimit, foodDef.stackLimit >= 50 ? 20 : 6);
                        GenSpawn.Spawn(food, c, map);
                        spawned++;
                        break;
                    }
                }
            }
            return spawned;
        }

        // Fills storage chests/cabinets/crates with tech-tiered resources, meds, seeds, and ammo/grenades.
        private static int FillStorageChestsAndCrates(Map map, Faction faction, TechLevel tech, List<ClassifiedRoom> rooms, List<ThingDef> sownCrops)
        {
            int filled = 0;

            // Place 1 dedicated Chest/IndustrialChest in Storage and 1 SK_Medicine_Cabinet in Medbay if absent.
            ThingDef chestDef = tech >= TechLevel.Industrial
                ? (DefDatabase<ThingDef>.GetNamedSilentFail("IndustrialChest") ?? DefDatabase<ThingDef>.GetNamedSilentFail("Chest"))
                : DefDatabase<ThingDef>.GetNamedSilentFail("Chest");
            ThingDef medCabDef = DefDatabase<ThingDef>.GetNamedSilentFail("SK_Medicine_Cabinet");

            for (int r = 0; r < rooms.Count; r++)
            {
                ClassifiedRoom cr = rooms[r];
                if (cr.Role == HskRoomRole.Storage && chestDef != null && !cr.Fixtures.Any(f => f.def == chestDef))
                    TrySpawnStorageInRoom(map, faction, cr, chestDef, tech);
                if (cr.Role == HskRoomRole.Medbay && medCabDef != null && !cr.Fixtures.Any(f => f.def == medCabDef))
                    TrySpawnStorageInRoom(map, faction, cr, medCabDef, tech);
            }

            string[] resourceLoot = tech >= TechLevel.Spacer
                ? new[] { "Plasteel", "Steel", "ComponentIndustrial", "ElectronicComponents", "Microchips", "Silver", "Kevlar" }
                : (tech >= TechLevel.Industrial
                    ? new[] { "Steel", "IronBar", "ComponentIndustrial", "Mechanism", "Silver", "Cloth" }
                    : new[] { "IronBar", "ComponentMedieval", "Silver", "Cloth", "Leather_Plain" });

            ThingDef medDef = tech >= TechLevel.Spacer
                ? (DefDatabase<ThingDef>.GetNamedSilentFail("MedicineUltratech") ?? ThingDefOf.MedicineIndustrial)
                : (tech >= TechLevel.Industrial ? ThingDefOf.MedicineIndustrial : ThingDefOf.MedicineHerbal);

            int seedIdx = 0;
            for (int r = 0; r < rooms.Count; r++)
            {
                ClassifiedRoom cr = rooms[r];
                if (cr.Role == HskRoomRole.MortarMagazine) continue;
                if (cr.Role != HskRoomRole.Storage && cr.Role != HskRoomRole.Medbay && cr.Role != HskRoomRole.Workshop) continue;

                for (int i = 0; i < cr.Fixtures.Count; i++)
                {
                    if (!(cr.Fixtures[i] is Building_Storage bs) || bs.Faction != faction) continue;
                    IntVec3 cell = bs.Position;
                    if (cell.GetThingList(map).Count(t => t.def.category == ThingCategory.Item) >= bs.def.building.maxItemsInCell)
                        continue;

                    if (cr.Role == HskRoomRole.Medbay && medDef != null && bs.GetStoreSettings().AllowedToAccept(medDef))
                    {
                        Thing meds = ThingMaker.MakeThing(medDef);
                        meds.stackCount = Math.Min(medDef.stackLimit, 8);
                        GenSpawn.Spawn(meds, cell, map);
                        filled++;
                        continue;
                    }

                    // Drop 1 seed stack for SeedsPlease compatibility if storage accepts it.
                    if (sownCrops.Count > 0 && seedIdx < sownCrops.Count)
                    {
                        ThingDef seedDef = sownCrops[seedIdx].blueprintDef;
                        if (seedDef != null && bs.GetStoreSettings().AllowedToAccept(seedDef))
                        {
                            Thing seeds = ThingMaker.MakeThing(seedDef);
                            seeds.stackCount = Math.Min(seedDef.stackLimit, 12);
                            GenSpawn.Spawn(seeds, cell, map);
                            seedIdx++;
                            filled++;
                            continue;
                        }
                    }

                    ThingDef lootDef = DefDatabase<ThingDef>.GetNamedSilentFail(resourceLoot[(r + i) % resourceLoot.Length]);
                    if (lootDef != null && bs.GetStoreSettings().AllowedToAccept(lootDef))
                    {
                        Thing item = ThingMaker.MakeThing(lootDef);
                        item.stackCount = Math.Min(lootDef.stackLimit, lootDef.defName == "Silver" ? 150 : 25);
                        GenSpawn.Spawn(item, cell, map);
                        filled++;
                    }
                }
            }
            return filled;
        }

        private static bool TrySpawnStorageInRoom(Map map, Faction faction, ClassifiedRoom cr, ThingDef def, TechLevel tech)
        {
            if (def == null) return false;
            for (int i = 0; i < cr.Cells.Count; i++)
            {
                IntVec3 c = cr.Cells[i];
                if (!c.InBounds(map) || c.InNoBuildEdgeArea(map) || !c.Standable(map)) continue;
                if (c.GetEdifice(map) != null || c.GetFirstItem(map) != null || c.GetFirstPawn(map) != null) continue;
                // Keep away from door tiles.
                bool nearDoor = false;
                for (int d = 0; d < 4; d++)
                    if ((c + GenAdj.CardinalDirections[d]).GetEdifice(map) is Building_Door) { nearDoor = true; break; }
                if (nearDoor) continue;

                ThingDef stuff = def.MadeFromStuff ? PickMetalStuff(def, tech) : null;
                if (def.MadeFromStuff && stuff == null) continue;
                Thing st = ThingMaker.MakeThing(def, stuff);
                st.SetFaction(faction);
                GenSpawn.Spawn(st, c, map, Rot4.North);
                cr.Fixtures.Add((Building)st);
                return true;
            }
            return false;
        }

        // Spawns Misc Robots (Cleaner + optional Hauler) and recharge stations on Spacer/Ultra when Misc Robots is active.
        private static int SpawnRobotsSpacerPlus(Map map, Faction faction, TechLevel tech, List<ClassifiedRoom> rooms, float addedWatts)
        {
            if (tech < TechLevel.Spacer) return 0;

            ThingDef cleanerStationDef = DefDatabase<ThingDef>.GetNamedSilentFail("AIRobot_RechargeStation_Cleaner");
            if (cleanerStationDef == null) return 0;

            int spawned = 0;
            if (TrySpawnMiscRobot(map, faction, tech, rooms, cleanerStationDef, "AIRobot_Cleaner", addedWatts))
            {
                spawned++;
                addedWatts += 250f;
            }

            if (tech >= TechLevel.Ultra)
            {
                ThingDef haulerStationDef = DefDatabase<ThingDef>.GetNamedSilentFail("AIRobot_RechargeStation_Hauler");
                if (haulerStationDef != null && TrySpawnMiscRobot(map, faction, tech, rooms, haulerStationDef, "AIRobot_Hauler", addedWatts))
                    spawned++;
            }
            return spawned;
        }

        private static bool TrySpawnMiscRobot(Map map, Faction faction, TechLevel tech, List<ClassifiedRoom> rooms,
            ThingDef stationDef, string robotDefName, float addedWatts)
        {
            if (!HskLivingInteriors.HasPowerHeadroom(map, faction, addedWatts + 250f, 350f)) return false;

            IntVec3 spot = IntVec3.Invalid;
            Rot4 chosenRot = Rot4.South;
            Rot4[] rots = { Rot4.South, Rot4.North, Rot4.East, Rot4.West };
            foreach (ClassifiedRoom targetRoom in rooms.Where(r => r.Role == HskRoomRole.Storage || r.Role == HskRoomRole.Workshop || r.Role == HskRoomRole.Dining))
            {
                foreach (IntVec3 c in targetRoom.Cells)
                {
                    if (!c.InBounds(map) || c.InNoBuildEdgeArea(map) || !c.Standable(map)) continue;
                    if (c.GetEdifice(map) != null || c.GetFirstItem(map) != null || c.GetFirstPawn(map) != null) continue;
                    for (int r = 0; r < rots.Length; r++)
                    {
                        IntVec3 interact = ThingUtility.InteractionCellWhenAt(stationDef, c, rots[r], map);
                        if (interact.InBounds(map) && interact.Standable(map) && interact.GetEdifice(map) == null)
                        {
                            spot = c;
                            chosenRot = rots[r];
                            break;
                        }
                    }
                    if (spot.IsValid) break;
                }
                if (spot.IsValid) break;
            }
            if (!spot.IsValid) return false;

            ThingDef stuff = stationDef.MadeFromStuff ? PickMetalStuff(stationDef, tech) : null;
            if (stationDef.MadeFromStuff && stuff == null) return false;
            Thing station = ThingMaker.MakeThing(stationDef, stuff);
            station.SetFaction(faction);
            GenSpawn.Spawn(station, spot, map, chosenRot);
            if (station.TryGetComp<CompPowerTrader>() is CompPowerTrader pt) pt.PowerOn = true;

            // Create and link the AIRobot directly via reflection so rechargeStation != null (prevents JobGiver_ExitMapBest).
            Type creatorType = AccessTools.TypeByName("AIRobot.X2_Building_AIRobotCreator");
            MethodInfo createRobot = creatorType != null
                ? AccessTools.Method(creatorType, "CreateRobot", new[] { typeof(string), typeof(IntVec3), typeof(Map), typeof(Faction) })
                : null;
            if (createRobot != null)
            {
                object botObj = createRobot.Invoke(null, new object[] { robotDefName, spot, map, faction });
                if (botObj is Pawn bot)
                {
                    Traverse stTr = Traverse.Create(station);
                    Traverse botTr = Traverse.Create(bot);
                    if (stTr.Field("robot").FieldExists()) stTr.Field("robot").SetValue(bot);
                    if (stTr.Field("robotSpawnedOnce").FieldExists()) stTr.Field("robotSpawnedOnce").SetValue(true);
                    if (stTr.Field("SpawnRobotAfterRecharge").FieldExists()) stTr.Field("SpawnRobotAfterRecharge").SetValue(true);
                    if (botTr.Field("rechargeStation").FieldExists()) botTr.Field("rechargeStation").SetValue(station);
                }
            }
            return true;
        }

        private static ThingDef PickMetalStuff(ThingDef def, TechLevel tech)
        {
            if (def == null || !def.MadeFromStuff) return null;
            List<ThingDef> allowed = GenStuff.AllowedStuffsFor(def).ToList();
            var wanted = tech >= TechLevel.Spacer
                ? new[] { "Plasteel", "Titanium", "Steel", "AluminiumBar", "CastIron" }
                : new[] { "Steel", "CastIron", "BlocksGranite", "WoodLog" };
            foreach (string name in wanted)
            {
                ThingDef s = allowed.FirstOrDefault(a => a.defName == name);
                if (s != null) return s;
            }
            return GenStuff.DefaultStuffFor(def) ?? allowed.FirstOrDefault();
        }

        private static ThingDef PickSeatStuff(ThingDef def, TechLevel tech)
        {
            if (def == null || !def.MadeFromStuff) return null;
            List<ThingDef> allowed = GenStuff.AllowedStuffsFor(def).ToList();
            var wanted = new[] { "Cloth", "Leather_Plain", "Steel", "WoodLog", "Plastic" };
            foreach (string name in wanted)
            {
                ThingDef s = allowed.FirstOrDefault(a => a.defName == name);
                if (s != null) return s;
            }
            return GenStuff.DefaultStuffFor(def) ?? allowed.FirstOrDefault();
        }
    }
}
