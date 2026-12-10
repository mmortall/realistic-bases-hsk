using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RealisticBases.AI;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RealisticBasesHSK
{
    // Spawns at most one faction/tech-appropriate combat vehicle on Industrial+ settlements when
    // VehicleFramework (+ VVE / VehiclesCEOverhaul) is active, parked at a clear exterior staging pad,
    // fueled, ammoed, and crewed/operated by settlement defenders without hard compile-time refs.
    internal static class HskVehicles
    {
        private static bool initialized;
        private static bool apiReady;

        private static Type tVehicleDef;
        private static Type tVehiclePawn;
        private static Type tVehicleSpawner;
        private static Type tGenGridVehicles;
        private static Type tJobDefOfVehicles;
        private static Type tRaidConfig;
        private static Type tRaids;

        private static PropertyInfo pVehicleDefAllDefs;
        private static FieldInfo fVehicleDefCategory;
        private static FieldInfo fVehicleDefType;
        private static FieldInfo fVehicleDefProperties;
        private static FieldInfo fVehicleDefEnabled;
        private static FieldInfo fVehiclePropsRoles;
        private static PropertyInfo pVehicleRoleHandling;
        private static PropertyInfo pVehicleRoleSlotsToOp;

        private static MethodInfo mGenerateVehicle;
        private static MethodInfo mGenGridStandableDef;

        private static PropertyInfo pVehiclePawnVehicleDef;
        private static PropertyInfo pVehiclePawnAllAboard;
        private static PropertyInfo pVehiclePawnCompFuel;
        private static PropertyInfo pVehiclePawnCompTurrets;
        private static PropertyInfo pVehiclePawnCanMoveFinal;
        private static FieldInfo fVehiclePawnHandlers;
        private static FieldInfo fVehiclePawnIgnition;
        private static MethodInfo mTryAddPawnHandler;
        private static MethodInfo mPromptToBoard;
        private static MethodInfo mRecachePawnCount;

        private static FieldInfo fHandlerRole;
        private static MethodInfo mHandlerCanOperate;
        private static PropertyInfo pHandlerSlotsAvail;

        private static PropertyInfo pFuelCapacity;
        private static MethodInfo mFuelRefuel;

        private static PropertyInfo pTurretsProp;
        private static MethodInfo mTurretAutoReload;
        private static PropertyInfo mTurretAutoTarget;
        private static FieldInfo fTurretLoadedAmmo;
        private static FieldInfo fTurretShellCount;
        private static FieldInfo fTurretDef;
        private static FieldInfo fTurretDefAmmoFilter;
        private static FieldInfo fTurretDefType;
        private static FieldInfo fTurretDefMaxRange;
        private static FieldInfo fTurretTargetInfo;

        private static FieldInfo fJobBoardDef;
        private static FieldInfo fIgnitionDrafted;

        // Optional VehiclesCEOverhaul hooks
        private static PropertyInfo pRaidConfigRaiders;
        private static MethodInfo mRaidConfigAllows;
        private static MethodInfo mRaidConfigCost;
        private static MethodInfo mRaidConfigFactionAllowed;
        private static MethodInfo mRaidsCrewNeeded;
        private static MethodInfo mRaidsSupply;

        internal static bool EnsureReflection()
        {
            if (initialized) return apiReady;
            initialized = true;
            try
            {
                if (!ModsConfig.IsActive("smashphil.vehicleframework"))
                    return false;

                tVehicleDef = AccessTools.TypeByName("Vehicles.VehicleDef");
                tVehiclePawn = AccessTools.TypeByName("Vehicles.VehiclePawn");
                tVehicleSpawner = AccessTools.TypeByName("Vehicles.VehicleSpawner");
                tGenGridVehicles = AccessTools.TypeByName("Vehicles.GenGridVehicles");
                tJobDefOfVehicles = AccessTools.TypeByName("Vehicles.JobDefOf_Vehicles");
                Type tVehicleProps = AccessTools.TypeByName("Vehicles.VehicleProperties");
                Type tVehicleRole = AccessTools.TypeByName("Vehicles.VehicleRole");
                Type tRoleHandler = AccessTools.TypeByName("Vehicles.VehicleRoleHandler");
                Type tCompFuel = AccessTools.TypeByName("Vehicles.CompFueledTravel");
                Type tCompTurrets = AccessTools.TypeByName("Vehicles.CompVehicleTurrets");
                Type tTurret = AccessTools.TypeByName("Vehicles.VehicleTurret");
                Type tTurretDef = AccessTools.TypeByName("Vehicles.VehicleTurretDef");
                Type tIgnition = AccessTools.TypeByName("Vehicles.VehicleIgnitionController");

                if (tVehicleDef == null || tVehiclePawn == null || tVehicleSpawner == null ||
                    tGenGridVehicles == null || tRoleHandler == null)
                    return false;

                pVehicleDefAllDefs = typeof(DefDatabase<>).MakeGenericType(tVehicleDef)
                    .GetProperty("AllDefsListForReading", BindingFlags.Public | BindingFlags.Static);
                fVehicleDefCategory = AccessTools.Field(tVehicleDef, "vehicleCategory");
                fVehicleDefType = AccessTools.Field(tVehicleDef, "type");
                fVehicleDefProperties = AccessTools.Field(tVehicleDef, "properties");
                fVehicleDefEnabled = AccessTools.Field(tVehicleDef, "enabled");
                fVehiclePropsRoles = tVehicleProps != null ? AccessTools.Field(tVehicleProps, "roles") : null;
                pVehicleRoleHandling = tVehicleRole != null ? AccessTools.Property(tVehicleRole, "HandlingTypes") : null;
                pVehicleRoleSlotsToOp = tVehicleRole != null ? AccessTools.Property(tVehicleRole, "SlotsToOperate") : null;

                mGenerateVehicle = AccessTools.Method(tVehicleSpawner, "GenerateVehicle", new[] { tVehicleDef, typeof(Faction) });
                mGenGridStandableDef = AccessTools.Method(tGenGridVehicles, "Standable", new[] { typeof(IntVec3), tVehicleDef, typeof(Map) });

                pVehiclePawnVehicleDef = AccessTools.Property(tVehiclePawn, "VehicleDef");
                pVehiclePawnAllAboard = AccessTools.Property(tVehiclePawn, "AllPawnsAboard");
                pVehiclePawnCompFuel = AccessTools.Property(tVehiclePawn, "CompFueledTravel");
                pVehiclePawnCompTurrets = AccessTools.Property(tVehiclePawn, "CompVehicleTurrets");
                pVehiclePawnCanMoveFinal = AccessTools.Property(tVehiclePawn, "CanMoveFinal");
                fVehiclePawnHandlers = AccessTools.Field(tVehiclePawn, "handlers");
                fVehiclePawnIgnition = AccessTools.Field(tVehiclePawn, "ignition");
                mTryAddPawnHandler = AccessTools.Method(tVehiclePawn, "TryAddPawn", new[] { typeof(Pawn), tRoleHandler });
                mPromptToBoard = AccessTools.Method(tVehiclePawn, "PromptToBoardVehicle", new[] { typeof(Pawn), tRoleHandler });
                mRecachePawnCount = AccessTools.Method(tVehiclePawn, "RecachePawnCount");

                fHandlerRole = AccessTools.Field(tRoleHandler, "role");
                mHandlerCanOperate = AccessTools.Method(tRoleHandler, "CanOperateRole", new[] { typeof(Pawn) });
                pHandlerSlotsAvail = AccessTools.Property(tRoleHandler, "AreSlotsAvailable");

                pFuelCapacity = tCompFuel != null ? AccessTools.Property(tCompFuel, "FuelCapacity") : null;
                mFuelRefuel = tCompFuel != null ? AccessTools.Method(tCompFuel, "Refuel", new[] { typeof(float) }) : null;

                pTurretsProp = tCompTurrets != null ? AccessTools.Property(tCompTurrets, "Turrets") : null;
                mTurretAutoReload = tTurret != null ? AccessTools.Method(tTurret, "AutoReload") : null;
                mTurretAutoTarget = tTurret != null ? AccessTools.Property(tTurret, "AutoTarget") : null;
                fTurretLoadedAmmo = tTurret != null ? AccessTools.Field(tTurret, "loadedAmmo") : null;
                fTurretShellCount = tTurret != null ? AccessTools.Field(tTurret, "shellCount") : null;
                fTurretDef = tTurret != null ? AccessTools.Field(tTurret, "def") : null;
                fTurretTargetInfo = tTurret != null ? AccessTools.Field(tTurret, "targetInfo") : null;
                if (tTurretDef != null)
                {
                    fTurretDefAmmoFilter = AccessTools.Field(tTurretDef, "ammunition");
                    fTurretDefType = AccessTools.Field(tTurretDef, "turretType");
                    fTurretDefMaxRange = AccessTools.Field(tTurretDef, "maxRange");
                }

                fJobBoardDef = tJobDefOfVehicles != null ? AccessTools.Field(tJobDefOfVehicles, "Board") : null;
                fIgnitionDrafted = tIgnition != null ? AccessTools.Field(tIgnition, "drafted") ?? AccessTools.Field(tIgnition, "Drafted") : null;

                tRaidConfig = AccessTools.TypeByName("VehiclesCEOverhaul.VehicleRaidConfig");
                tRaids = AccessTools.TypeByName("VehiclesCEOverhaul.VehicleRaids");
                if (tRaidConfig != null)
                {
                    pRaidConfigRaiders = AccessTools.Property(tRaidConfig, "Raiders");
                    mRaidConfigAllows = AccessTools.Method(tRaidConfig, "Allows", new[] { tVehicleDef, typeof(FactionDef) });
                    mRaidConfigCost = AccessTools.Method(tRaidConfig, "Cost", new[] { tVehicleDef });
                    mRaidConfigFactionAllowed = AccessTools.Method(tRaidConfig, "FactionAllowed", new[] { typeof(FactionDef) });
                }
                if (tRaids != null)
                {
                    mRaidsCrewNeeded = AccessTools.Method(tRaids, "CrewNeeded", new[] { tVehicleDef });
                    mRaidsSupply = AccessTools.Method(tRaids, "Supply", new[] { tVehiclePawn });
                }

                apiReady = mGenerateVehicle != null && mTryAddPawnHandler != null &&
                           fVehiclePawnHandlers != null && pVehicleDefAllDefs != null;
            }
            catch (Exception ex)
            {
                Log.Warning($"[RealisticBasesHSK] HskVehicles reflection init failed cleanly: {ex.Message}");
                apiReady = false;
            }
            return apiReady;
        }

        internal static bool IsVehiclePawn(Thing t)
        {
            return t != null && tVehiclePawn != null && tVehiclePawn.IsInstanceOfType(t);
        }

        internal static JobDef BoardJobDef => fJobBoardDef?.GetValue(null) as JobDef;

        internal static string Apply(Map map, Settlement settlement, Faction faction, TechLevel tech, HskCombatExtendedAmmoProvider ammoProvider)
        {
            if (map == null || settlement == null || faction == null || faction.IsPlayer || !faction.def.humanlikeFaction)
                return string.Empty;
            if (tech < TechLevel.Industrial)
                return string.Empty;
            if (!EnsureReflection())
                return string.Empty;

            try
            {
                // Skip orbital platforms / non-ground maps or if faction already owns a vehicle here.
                if (map.generatorDef?.defName == "SettlementPlatform")
                    return string.Empty;
                if (map.mapPawns.PawnsInFaction(faction).Any(IsVehiclePawn))
                    return "vehicle=already_present";

                List<ThingDef> candidates = SelectCandidates(faction, tech, settlement.ID ^ map.uniqueID);
                if (candidates.Count == 0)
                    return "vehicle=none_eligible";

                ThingDef chosenDef = null;
                IntVec3 chosenSpot = IntVec3.Invalid;
                Rot4 chosenRot = Rot4.North;

                foreach (ThingDef cand in candidates)
                {
                    if (TryFindVehicleStagingSpot(map, faction, cand, out IntVec3 spot, out Rot4 rot))
                    {
                        chosenDef = cand;
                        chosenSpot = spot;
                        chosenRot = rot;
                        break;
                    }
                }

                if (chosenDef == null || !chosenSpot.IsValid)
                    return $"vehicle=no_spot(cands={candidates.Count})";

                ClearAndPavePad(map, chosenSpot, chosenRot, chosenDef.size, tech);

                object vehicleObj = mGenerateVehicle.Invoke(null, new object[] { chosenDef, faction });
                if (!(vehicleObj is Pawn vehiclePawn))
                    return "vehicle=gen_null";

                GenSpawn.Spawn(vehiclePawn, chosenSpot, map, chosenRot, WipeMode.Vanish);

                SupplyVehicleFuelAndAmmo(vehiclePawn, vehicleObj);

                bool initiallyHostile = faction.HostileTo(Faction.OfPlayer);
                Lord p3Lord = map.lordManager?.lords?.FirstOrDefault(l => l.faction == faction && l.LordJob is LordJob_P3Garrison);
                int crewNeeded = Math.Max(1, Math.Min(3, GetCrewNeeded(chosenDef)));

                List<Pawn> crewPawns = AcquireCrew(map, settlement, faction, tech, p3Lord, ammoProvider, vehicleObj, crewNeeded);
                if (crewPawns.Count == 0)
                {
                    // Never leave a completely uncrewed enemy vehicle if crew acquisition failed.
                    vehiclePawn.Destroy(DestroyMode.Vanish);
                    return "vehicle=no_crew";
                }

                int seated = 0;
                if (initiallyHostile)
                {
                    seated = SeatCrewInVehicle(vehicleObj, crewPawns);
                    EnsureTurretsAutoTarget(vehicleObj, true);
                }
                if (!initiallyHostile)
                {
                    // Peaceful/neutral settlement: keep vehicle empty & off-lord until attacked/hostile.
                    EnsureTurretsAutoTarget(vehicleObj, false);
                    PositionCrewNearVehicle(map, chosenSpot, crewPawns);
                }

                var lordPawns = new List<Pawn>();
                if (initiallyHostile && seated > 0)
                    lordPawns.Add(vehiclePawn);
                foreach (Pawn cp in crewPawns)
                {
                    if (cp.Spawned && !lordPawns.Contains(cp))
                        lordPawns.Add(cp);
                }

                var job = new LordJob_HskVehicleDefense(chosenSpot, settlement.ID, p3Lord?.loadID ?? -1, initiallyHostile);
                LordMaker.MakeNewLord(faction, job, map, lordPawns);

                int turretsLoaded = CountLoadedTurrets(vehicleObj);
                return $"vehicle={chosenDef.defName}@{chosenSpot}(rot={chosenRot},crew={crewPawns.Count},seated={seated},turretsLoaded={turretsLoaded},hostile={initiallyHostile})";
            }
            catch (Exception ex)
            {
                Log.Warning($"[RealisticBasesHSK] HskVehicles.Apply error on {settlement?.Label ?? "?"}: {ex}");
                return "vehicle=error";
            }
        }

        private static List<ThingDef> SelectCandidates(Faction faction, TechLevel tech, int seed)
        {
            var result = new List<(ThingDef def, float cost)>();
            bool usedVceo = false;

            if (pRaidConfigRaiders != null && mRaidConfigAllows != null)
            {
                if (pRaidConfigRaiders.GetValue(null) is IList raiders)
                {
                    // Respect explicit VCEO faction rules if this faction is allowed or if VCEO permits it.
                    foreach (object obj in raiders)
                    {
                        if (!(obj is ThingDef def)) continue;
                        bool allowed = (bool)mRaidConfigAllows.Invoke(null, new object[] { obj, faction.def });
                        if (!allowed) continue;
                        usedVceo = true;
                        int crew = GetCrewNeeded(obj);
                        if (crew <= 0 || crew > 3) continue;
                        if (def.size.x > 4 || def.size.z > 6) continue;
                        float cost = mRaidConfigCost != null ? Convert.ToSingle(mRaidConfigCost.Invoke(null, new object[] { obj })) : def.BaseMarketValue;
                        result.Add((def, cost));
                    }
                }
            }

            // Fallback if VCEO isn't installed or didn't match an Industrial+ custom faction directly.
            if (result.Count == 0)
            {
                bool factionBlockedByUserSetting = usedVceo == false && mRaidConfigFactionAllowed != null &&
                                                   !(bool)mRaidConfigFactionAllowed.Invoke(null, new object[] { faction.def });
                // Even if an HSK custom industrial faction wasn't explicitly in VCEO's default list, allow generic VF fallback
                // unless VCEO explicitly blocked a standard faction; check pVehicleDefAllDefs.
                if (!factionBlockedByUserSetting && pVehicleDefAllDefs?.GetValue(null) is IList allDefs)
                {
                    foreach (object obj in allDefs)
                    {
                        if (!(obj is ThingDef def)) continue;
                        if (!IsGenericCombatLandVehicle(obj, def, tech)) continue;
                        result.Add((def, def.BaseMarketValue));
                    }
                }
            }

            if (result.Count == 0)
                return new List<ThingDef>();

            result.Sort((a, b) => a.cost.CompareTo(b.cost));

            // Scale tier by faction tech level: Industrial favors light/medium (~bottom 70%), Spacer+ favors heavy (~top 70%).
            List<ThingDef> tierPool;
            if (result.Count >= 4)
            {
                if (tech >= TechLevel.Spacer)
                {
                    int start = Math.Max(0, result.Count / 3);
                    tierPool = result.Skip(start).Select(x => x.def).ToList();
                }
                else
                {
                    int take = Math.Max(2, (result.Count * 7) / 10);
                    tierPool = result.Take(take).Select(x => x.def).ToList();
                }
            }
            else
            {
                tierPool = result.Select(x => x.def).ToList();
            }

            // Append remaining candidates at tail as fallback in case only a smaller footprint fits the terrain.
            foreach (var item in result)
            {
                if (!tierPool.Contains(item.def))
                    tierPool.Add(item.def);
            }

            // Deterministically rotate primary pick so each settlement varies its vehicle cleanly.
            int pickCount = Math.Min(tierPool.Count, result.Count >= 4 ? Math.Max(2, (result.Count * 7) / 10) : tierPool.Count);
            if (pickCount > 1)
            {
                int offset = Math.Abs(seed) % pickCount;
                var rotated = new List<ThingDef>(tierPool.Count);
                for (int i = 0; i < pickCount; i++)
                    rotated.Add(tierPool[(offset + i) % pickCount]);
                for (int i = pickCount; i < tierPool.Count; i++)
                    rotated.Add(tierPool[i]);
                return rotated;
            }
            return tierPool;
        }

        private static bool IsGenericCombatLandVehicle(object vdefObj, ThingDef def, TechLevel factionTech)
        {
            if (def.size.x > 4 || def.size.z > 6) return false;
            if (def.techLevel > factionTech || def.techLevel < TechLevel.Industrial) return false;
            if (fVehicleDefType != null && Convert.ToInt32(fVehicleDefType.GetValue(vdefObj)) != 2) return false; // 2 == Land
            if (fVehicleDefCategory != null && Convert.ToInt32(fVehicleDefCategory.GetValue(vdefObj)) != 4) return false; // 4 == Combat
            if (fVehicleDefEnabled != null && (Convert.ToInt32(fVehicleDefEnabled.GetValue(vdefObj)) & 2) == 0) return false;
            int crew = GetCrewNeeded(vdefObj);
            if (crew <= 0 || crew > 3) return false;
            // Require at least one rotatable direct-fire turret (exclude long-range artillery like Burya > 90 cells).
            if (def.comps != null && fTurretDefType != null && fTurretDefMaxRange != null)
            {
                foreach (CompProperties cp in def.comps)
                {
                    FieldInfo turretsPropField = AccessTools.Field(cp.GetType(), "turrets");
                    if (turretsPropField?.GetValue(cp) is IList tList && tList.Count > 0)
                    {
                        bool hasDirectTurret = false;
                        foreach (object td in tList)
                        {
                            int ttype = Convert.ToInt32(fTurretDefType.GetValue(td));
                            float range = Convert.ToSingle(fTurretDefMaxRange.GetValue(td));
                            if (ttype == 0 && range > 0f && range <= 90f)
                                hasDirectTurret = true;
                        }
                        if (hasDirectTurret) return true;
                    }
                }
                return false;
            }
            return true;
        }

        private static int GetCrewNeeded(object vdefObj)
        {
            if (mRaidsCrewNeeded != null)
            {
                try { return Convert.ToInt32(mRaidsCrewNeeded.Invoke(null, new[] { vdefObj })); }
                catch { }
            }
            if (fVehicleDefProperties == null || fVehiclePropsRoles == null || pVehicleRoleHandling == null || pVehicleRoleSlotsToOp == null)
                return 2;
            object props = fVehicleDefProperties.GetValue(vdefObj);
            if (props == null) return 2;
            if (!(fVehiclePropsRoles.GetValue(props) is IList roles)) return 2;
            int sum = 0;
            foreach (object role in roles)
            {
                int handling = Convert.ToInt32(pVehicleRoleHandling.GetValue(role));
                if ((handling & 3) > 0)
                    sum += Convert.ToInt32(pVehicleRoleSlotsToOp.GetValue(role));
            }
            return sum;
        }

        private static bool TryFindVehicleStagingSpot(Map map, Faction faction, ThingDef vdef, out IntVec3 bestCell, out Rot4 bestRot)
        {
            bestCell = IntVec3.Invalid;
            bestRot = Rot4.South;

            List<Building> buildings = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                .OfType<Building>()
                .Where(b => b.Spawned && b.Faction == faction)
                .ToList();
            if (buildings.Count < 4) return false;

            int minX = buildings.Min(b => b.Position.x);
            int maxX = buildings.Max(b => b.Position.x);
            int minZ = buildings.Min(b => b.Position.z);
            int maxZ = buildings.Max(b => b.Position.z);
            IntVec3 center = new IntVec3((minX + maxX) / 2, 0, (minZ + maxZ) / 2);

            List<Building> doorsAndTurrets = buildings.Where(b => b is Building_Door || b is Building_Turret).ToList();
            List<Building_Door> outerDoors = buildings.OfType<Building_Door>()
                .Where(d => d.Position.x <= minX + 4 || d.Position.x >= maxX - 4 || d.Position.z <= minZ + 4 || d.Position.z >= maxZ - 4)
                .OrderByDescending(d => d.Position.DistanceToSquared(center))
                .ToList();
            if (outerDoors.Count == 0)
                outerDoors = buildings.OfType<Building_Door>().ToList();

            var candidates = new List<(IntVec3 cell, Rot4 rot, float score)>();
            var visited = new HashSet<IntVec3>();

            // Phase 1: outside outer perimeter doors along outward normal.
            foreach (Building_Door door in outerDoors)
            {
                IntVec3 outward = OutwardCardinal(door.Position - center);
                Rot4 rot = RotFromOffset(outward);
                IntVec3 perp = new IntVec3(outward.z, 0, -outward.x);
                for (int dist = 4; dist <= 13; dist++)
                {
                    for (int lat = -5; lat <= 5; lat++)
                    {
                        IntVec3 c = door.Position + outward * dist + perp * lat;
                        if (!visited.Add(c)) continue;
                        if (IsValidStagingFootprint(map, c, rot, vdef, doorsAndTurrets))
                        {
                            float score = dist * 2f + Math.Abs(lat) * 1.5f;
                            candidates.Add((c, rot, score));
                        }
                    }
                }
            }

            // Phase 2: fallback perimeter exterior ring on all 4 sides if gates were obstructed by water/cliffs.
            if (candidates.Count == 0)
            {
                Rot4[] sides = { Rot4.North, Rot4.East, Rot4.South, Rot4.West };
                foreach (Rot4 rot in sides)
                {
                    IntVec3 dir = rot.FacingCell;
                    for (int dist = 4; dist <= 16; dist += 2)
                    {
                        if (dir.x != 0)
                        {
                            int x = dir.x > 0 ? maxX + dist : minX - dist;
                            for (int z = minZ; z <= maxZ; z += 2)
                            {
                                IntVec3 c = new IntVec3(x, 0, z);
                                if (!visited.Add(c)) continue;
                                if (IsValidStagingFootprint(map, c, rot, vdef, doorsAndTurrets))
                                    candidates.Add((c, rot, 30f + dist + Math.Abs(z - center.z) * 0.25f));
                            }
                        }
                        else
                        {
                            int z = dir.z > 0 ? maxZ + dist : minZ - dist;
                            for (int x = minX; x <= maxX; x += 2)
                            {
                                IntVec3 c = new IntVec3(x, 0, z);
                                if (!visited.Add(c)) continue;
                                if (IsValidStagingFootprint(map, c, rot, vdef, doorsAndTurrets))
                                    candidates.Add((c, rot, 30f + dist + Math.Abs(x - center.x) * 0.25f));
                            }
                        }
                    }
                }
            }

            if (candidates.Count == 0) return false;
            var picked = candidates.OrderBy(x => x.score).First();
            bestCell = picked.cell;
            bestRot = picked.rot;
            return true;
        }

        private static bool IsValidStagingFootprint(Map map, IntVec3 cell, Rot4 rot, ThingDef vdef, List<Building> doorsAndTurrets)
        {
            if (!cell.InBounds(map)) return false;
            CellRect rect = GenAdj.OccupiedRect(cell, rot, vdef.size);
            CellRect padded = rect.ExpandedBy(1);

            foreach (IntVec3 c in padded.Cells)
            {
                if (c.x < 8 || c.x >= map.Size.x - 8 || c.z < 8 || c.z >= map.Size.z - 8)
                    return false;
                if (!c.Walkable(map) || !c.Standable(map) || c.Roofed(map))
                    return false;
                TerrainDef terr = c.GetTerrain(map);
                if (terr == null || terr.passability == Traversability.Impassable || terr.IsWater ||
                    terr.HasTag("Water") || terr.HasTag("Marsh") || terr.pathCost >= 25 ||
                    terr.defName.IndexOf("Bridge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    terr.defName.IndexOf("Mud", StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;

                if (c.GetEdifice(map) != null || c.GetFirstPawn(map) != null)
                    return false;

                List<Thing> things = c.GetThingList(map);
                for (int i = 0; i < things.Count; i++)
                {
                    Thing t = things[i];
                    if (t is Building || t is Building_Trap)
                        return false;
                    if (t is Plant pl && pl.def.plant?.IsTree == true)
                        return false;
                }
            }

            // Do not block immediate door aprons or muzzle cells of perimeter turrets.
            foreach (Building dt in doorsAndTurrets)
            {
                if (padded.ClosestDistSquaredTo(dt.Position) < 4)
                    return false;
            }

            if (mGenGridStandableDef != null)
            {
                try
                {
                    if (!(bool)mGenGridStandableDef.Invoke(null, new object[] { cell, vdef, map }))
                        return false;
                }
                catch { }
            }

            return map.reachability.CanReachMapEdge(cell, TraverseParms.For(TraverseMode.NoPassClosedDoors, Danger.Deadly));
        }

        private static void ClearAndPavePad(Map map, IntVec3 cell, Rot4 rot, IntVec2 size, TechLevel tech)
        {
            CellRect rect = GenAdj.OccupiedRect(cell, rot, size);
            CellRect padded = rect.ExpandedBy(1);
            foreach (IntVec3 c in padded.Cells)
            {
                List<Thing> tl = c.GetThingList(map).ToList();
                for (int i = 0; i < tl.Count; i++)
                {
                    Thing t = tl[i];
                    if (t is Plant || t is Filth)
                        t.Destroy(DestroyMode.Vanish);
                }
            }

            TerrainDef padTerr = tech >= TechLevel.Spacer
                ? DefDatabase<TerrainDef>.GetNamedSilentFail("PavedTile") ?? DefDatabase<TerrainDef>.GetNamedSilentFail("Concrete")
                : DefDatabase<TerrainDef>.GetNamedSilentFail("Concrete") ?? DefDatabase<TerrainDef>.GetNamedSilentFail("PackedDirt");
            if (padTerr != null)
            {
                foreach (IntVec3 c in rect.Cells)
                {
                    TerrainDef cur = c.GetTerrain(map);
                    if (cur != null && !cur.layerable && !cur.IsWater)
                        map.terrainGrid.SetTerrain(c, padTerr);
                }
            }
        }

        private static void SupplyVehicleFuelAndAmmo(Pawn vehiclePawn, object vehicleObj)
        {
            try
            {
                if (mRaidsSupply != null)
                {
                    mRaidsSupply.Invoke(null, new[] { vehicleObj });
                }
                else
                {
                    object fuel = pVehiclePawnCompFuel?.GetValue(vehicleObj);
                    if (fuel != null && pFuelCapacity != null && mFuelRefuel != null)
                    {
                        float cap = Convert.ToSingle(pFuelCapacity.GetValue(fuel));
                        if (cap > 0f) mFuelRefuel.Invoke(fuel, new object[] { cap });
                    }
                }

                // Guarantee loaded turret magazines & spare rounds even if VCEO wasn't active.
                object compTurrets = pVehiclePawnCompTurrets?.GetValue(vehicleObj);
                if (compTurrets != null && pTurretsProp?.GetValue(compTurrets) is IEnumerable turrets)
                {
                    foreach (object turret in turrets)
                    {
                        int shells = fTurretShellCount != null ? Convert.ToInt32(fTurretShellCount.GetValue(turret)) : 0;
                        object loaded = fTurretLoadedAmmo?.GetValue(turret);
                        if (shells <= 0 || loaded == null)
                            TryFallbackLoadTurret(vehiclePawn, turret);
                        if ((fTurretShellCount != null ? Convert.ToInt32(fTurretShellCount.GetValue(turret)) : 0) <= 0)
                            mTurretAutoReload?.Invoke(turret, null);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[RealisticBasesHSK] HskVehicles supply failed gently: {ex.Message}");
            }
        }

        private static void TryFallbackLoadTurret(Pawn vehiclePawn, object turret)
        {
            object tdef = fTurretDef?.GetValue(turret);
            if (tdef != null && fTurretDefAmmoFilter?.GetValue(tdef) is ThingFilter filter)
            {
                ThingDef ammoDef = filter.AllowedThingDefs?.FirstOrDefault();
                if (ammoDef != null && vehiclePawn.inventory?.innerContainer != null)
                {
                    if (!vehiclePawn.inventory.innerContainer.Any(t => t.def == ammoDef))
                    {
                        Thing ammo = ThingMaker.MakeThing(ammoDef);
                        ammo.stackCount = Math.Min(ammoDef.stackLimit, 40);
                        vehiclePawn.inventory.innerContainer.TryAdd(ammo);
                    }
                }
            }
            mTurretAutoReload?.Invoke(turret, null);
        }

        private static List<Pawn> AcquireCrew(Map map, Settlement settlement, Faction faction, TechLevel tech,
            Lord p3Lord, HskCombatExtendedAmmoProvider ammoProvider, object vehicleObj, int crewNeeded)
        {
            var result = new List<Pawn>();
            P3GarrisonController controller = map.GetComponent<P3GarrisonController>();

            // Keep at least 4 standing defenders in the main garrison; only draw surplus existing soldiers first.
            if (p3Lord != null && controller != null)
            {
                List<Pawn> candidates = p3Lord.ownedPawns
                    .Where(p => p != null && p.Spawned && !p.Dead && !p.Downed &&
                                p.RaceProps?.Humanlike == true && p.Faction == faction && !p.IsPrisoner && !p.IsSlave &&
                                !controller.IsMedic(p) && !controller.IsWorker(p) && !controller.IsPatient(p) &&
                                !p.WorkTagIsDisabled(WorkTags.Violent) &&
                                p.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation) &&
                                p.health.capacities.CapableOf(PawnCapacityDefOf.Consciousness) &&
                                p.health.capacities.CapableOf(PawnCapacityDefOf.Moving))
                    .OrderByDescending(p => p.equipment?.Primary?.def.IsRangedWeapon == true)
                    .ThenBy(p => p.thingIDNumber)
                    .ToList();

                int surplus = Math.Max(0, candidates.Count - 4);
                for (int i = 0; i < surplus && result.Count < crewNeeded; i++)
                {
                    Pawn p = candidates[i];
                    p3Lord.RemovePawn(p);
                    result.Add(p);
                }
            }

            // Spawn any remaining needed vehicle crew (1-2 soldiers) using faction PawnKinds.
            PawnKindDef kind = faction.def.pawnGroupMakers?
                .Where(m => m.kindDef == PawnGroupKindDefOf.Combat && m.options != null)
                .SelectMany(m => m.options)
                .Select(o => o.kind)
                .FirstOrDefault(k => k != null && k.RaceProps?.Humanlike == true && k.combatPower > 0f)
                ?? faction.RandomPawnKind();

            int attempts = 0;
            while (result.Count < crewNeeded && attempts < 10 && kind != null)
            {
                attempts++;
                Pawn crew = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                    kind, faction, PawnGenerationContext.NonPlayer, map.Tile,
                    mustBeCapableOfViolence: true, allowDowned: false, allowDead: false));
                if (crew == null) continue;
                if (crew.WorkTagIsDisabled(WorkTags.Violent) ||
                    !crew.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation) ||
                    !crew.health.capacities.CapableOf(PawnCapacityDefOf.Consciousness))
                {
                    crew.Destroy(DestroyMode.Vanish);
                    continue;
                }
                HskGarrisonRoles.EquipSoldierUniform(crew, tech, attempts * 31 + settlement.ID);
                ammoProvider?.TrySupplyPawn(crew, map, settlement);
                result.Add(crew);
            }

            return result;
        }

        internal static int SeatCrewInVehicle(object vehicleObj, IList<Pawn> crewPawns)
        {
            if (vehicleObj == null || crewPawns == null || crewPawns.Count == 0) return 0;
            if (!(fVehiclePawnHandlers?.GetValue(vehicleObj) is IList handlers)) return 0;

            var orderedHandlers = new List<(object handler, int handling)>();
            foreach (object h in handlers)
            {
                object role = fHandlerRole?.GetValue(h);
                int handling = role != null && pVehicleRoleHandling != null ? Convert.ToInt32(pVehicleRoleHandling.GetValue(role)) : 0;
                if ((handling & 3) > 0)
                    orderedHandlers.Add((h, handling));
            }
            // Movement (driver) first, then turrets (gunner).
            orderedHandlers = orderedHandlers
                .OrderByDescending(x => (x.handling & 1) != 0)
                .ThenByDescending(x => (x.handling & 2) != 0)
                .ToList();

            int seated = 0;
            foreach (Pawn p in crewPawns)
            {
                if (p == null || p.Dead || p.Downed) continue;
                foreach (var (h, _) in orderedHandlers)
                {
                    bool avail = pHandlerSlotsAvail == null || (bool)pHandlerSlotsAvail.GetValue(h);
                    bool canOp = mHandlerCanOperate == null || (bool)mHandlerCanOperate.Invoke(h, new object[] { p });
                    if (!avail || !canOp) continue;
                    bool added = (bool)mTryAddPawnHandler.Invoke(vehicleObj, new object[] { p, h });
                    if (added)
                    {
                        seated++;
                        break;
                    }
                }
            }
            mRecachePawnCount?.Invoke(vehicleObj, null);
            return seated;
        }

        private static void PositionCrewNearVehicle(Map map, IntVec3 spot, List<Pawn> crewPawns)
        {
            int idx = 0;
            foreach (Pawn p in crewPawns)
            {
                if (p.Spawned) continue;
                IntVec3 spawnCell = CellFinder.RandomClosewalkCellNear(spot, map, 4, c => c.Standable(map) && c.GetEdifice(map) == null);
                if (!spawnCell.IsValid) spawnCell = spot;
                GenSpawn.Spawn(p, spawnCell, map, Rot4.Random);
                idx++;
            }
        }

        internal static void EnsureTurretsAutoTarget(object vehicleObj, bool autoTarget)
        {
            if (vehicleObj == null || mTurretAutoTarget == null) return;
            object compTurrets = pVehiclePawnCompTurrets?.GetValue(vehicleObj);
            if (compTurrets != null && pTurretsProp?.GetValue(compTurrets) is IEnumerable turrets)
            {
                foreach (object turret in turrets)
                {
                    try { mTurretAutoTarget.SetValue(turret, autoTarget); }
                    catch { }
                }
            }
        }

        internal static bool HasAnyTurretTarget(object vehicleObj)
        {
            if (vehicleObj == null || fTurretTargetInfo == null) return false;
            object compTurrets = pVehiclePawnCompTurrets?.GetValue(vehicleObj);
            if (compTurrets != null && pTurretsProp?.GetValue(compTurrets) is IEnumerable turrets)
            {
                foreach (object turret in turrets)
                {
                    object tinfo = fTurretTargetInfo.GetValue(turret);
                    if (tinfo is LocalTargetInfo lti && lti.IsValid)
                        return true;
                }
            }
            return false;
        }

        internal static bool IsVehicleCrewless(object vehicleObj)
        {
            if (vehicleObj == null || pVehiclePawnAllAboard == null) return true;
            if (pVehiclePawnAllAboard.GetValue(vehicleObj) is IEnumerable aboard)
            {
                foreach (object o in aboard)
                {
                    if (o is Pawn p && !p.Dead && !p.Downed)
                        return false;
                }
            }
            return true;
        }

        internal static bool CanVehicleMove(object vehicleObj)
        {
            return vehicleObj != null && pVehiclePawnCanMoveFinal != null && (bool)pVehiclePawnCanMoveFinal.GetValue(vehicleObj);
        }

        internal static bool PromptNextSeat(object vehicleObj, Pawn pawn)
        {
            if (vehicleObj == null || pawn == null || fVehiclePawnHandlers == null || mPromptToBoard == null) return false;
            if (!(fVehiclePawnHandlers.GetValue(vehicleObj) is IList handlers)) return false;

            object chosenHandler = null;
            foreach (object h in handlers)
            {
                object role = fHandlerRole?.GetValue(h);
                int handling = role != null && pVehicleRoleHandling != null ? Convert.ToInt32(pVehicleRoleHandling.GetValue(role)) : 0;
                if ((handling & 3) == 0) continue;
                bool avail = pHandlerSlotsAvail != null && (bool)pHandlerSlotsAvail.GetValue(h);
                bool canOp = mHandlerCanOperate == null || (bool)mHandlerCanOperate.Invoke(h, new object[] { pawn });
                if (avail && canOp)
                {
                    if ((handling & 1) != 0)
                    {
                        chosenHandler = h;
                        break;
                    }
                    if (chosenHandler == null)
                        chosenHandler = h;
                }
            }
            if (chosenHandler == null) return false;

            if (pawn.Position.InHorDistOf(((Thing)vehicleObj).Position, 3.5f))
            {
                if ((bool)mTryAddPawnHandler.Invoke(vehicleObj, new[] { pawn, chosenHandler }))
                {
                    mRecachePawnCount?.Invoke(vehicleObj, null);
                    return true;
                }
            }

            mPromptToBoard.Invoke(vehicleObj, new[] { pawn, chosenHandler });
            return true;
        }

        private static int CountLoadedTurrets(object vehicleObj)
        {
            int count = 0;
            object compTurrets = pVehiclePawnCompTurrets?.GetValue(vehicleObj);
            if (compTurrets != null && pTurretsProp?.GetValue(compTurrets) is IEnumerable turrets)
            {
                foreach (object turret in turrets)
                {
                    int shells = fTurretShellCount != null ? Convert.ToInt32(fTurretShellCount.GetValue(turret)) : 0;
                    if (shells > 0) count++;
                }
            }
            return count;
        }

        private static IntVec3 OutwardCardinal(IntVec3 delta)
        {
            if (Math.Abs(delta.x) >= Math.Abs(delta.z))
                return delta.x >= 0 ? IntVec3.East : IntVec3.West;
            return delta.z >= 0 ? IntVec3.North : IntVec3.South;
        }

        private static Rot4 RotFromOffset(IntVec3 offset)
        {
            if (offset.x > 0) return Rot4.East;
            if (offset.x < 0) return Rot4.West;
            if (offset.z < 0) return Rot4.South;
            return Rot4.North;
        }
    }

    // Coordinates one defending settlement vehicle:
    // - Wait (neutral settlements): keeps crew beside parked vehicle until attacked or faction turns hostile.
    // - Defend (name includes "Defend" so VehicleRaidAI holds near base perimeter while turrets fire):
    //   finishes crew embarkation and engages attackers if they approach <= 55 cells, intrude, or open fire.
    // - Assault (VehicleRaidAI drives out, maneuvers around friendlies, reloads, and bails crew if immobilized).
    public sealed class LordJob_HskVehicleDefense : LordJob
    {
        private IntVec3 padPos = IntVec3.Invalid;
        private int settlementId = -1;
        private int p3LordId = -1;
        private bool startWaiting;

        public LordJob_HskVehicleDefense()
        {
        }

        public LordJob_HskVehicleDefense(IntVec3 padPos, int settlementId, int p3LordId, bool initiallyHostile)
        {
            this.padPos = padPos;
            this.settlementId = settlementId;
            this.p3LordId = p3LordId;
            this.startWaiting = !initiallyHostile;
        }

        public override StateGraph CreateGraph()
        {
            var graph = new StateGraph();
            var waitToil = new LordToil_HskVehicleWait(padPos);
            var defendToil = new LordToil_HskVehicleDefend(padPos, p3LordId);
            var assaultToil = new LordToil_HskVehicleAssault(p3LordId);

            graph.AddToil(waitToil);
            graph.AddToil(defendToil);
            graph.AddToil(assaultToil);
            graph.StartingToil = startWaiting ? (LordToil)waitToil : defendToil;

            // Transition Wait -> Defend as soon as faction turns hostile or vehicle/crew takes harm.
            var waitToDefend = new Transition(waitToil, defendToil);
            waitToDefend.AddTrigger(new Trigger_Custom(sig =>
            {
                Faction faction = lord?.faction;
                if (faction == null || lord?.Map == null) return false;
                if (faction.HostileTo(Faction.OfPlayer)) return true;
                if (sig.type == TriggerSignalType.PawnDamaged) return true;
                return false;
            }));
            graph.AddTransition(waitToDefend);

            // Transition Defend -> Assault when hostile player pawns get close (~55 cells), intrude, or fight starts.
            var defendToAssault = new Transition(defendToil, assaultToil);
            defendToAssault.AddTrigger(new Trigger_Custom(sig =>
            {
                if (sig.type == TriggerSignalType.PawnDamaged) return true;
                Map map = lord?.Map;
                Faction faction = lord?.faction;
                if (map == null || faction == null || !faction.HostileTo(Faction.OfPlayer)) return false;

                Pawn vehicle = lord.ownedPawns.FirstOrDefault(HskVehicles.IsVehiclePawn);
                if (vehicle == null || !vehicle.Spawned) return false;
                if ((vehicle.health?.summaryHealth?.SummaryHealthPercent ?? 1f) < 0.99f || HskVehicles.HasAnyTurretTarget(vehicle)) return true;

                P3GarrisonController ctrl = map.GetComponent<P3GarrisonController>();
                if (ctrl != null && ctrl.HasCombatIntrusion) return true;

                IntVec3 checkOrigin = vehicle.Position;
                foreach (Pawn p in map.mapPawns.AllPawnsSpawned)
                {
                    if (p == null || p.Dead || p.Downed || !p.HostileTo(faction)) continue;
                    if (p.Faction == Faction.OfPlayer &&
                        (p.Position.InHorDistOf(checkOrigin, 55f) || (padPos.IsValid && p.Position.InHorDistOf(padPos, 55f))))
                        return true;
                }
                return false;
            }));
            graph.AddTransition(defendToAssault);

            return graph;
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref padPos, "padPos", IntVec3.Invalid);
            Scribe_Values.Look(ref settlementId, "settlementId", -1);
            Scribe_Values.Look(ref p3LordId, "p3LordId", -1);
            Scribe_Values.Look(ref startWaiting, "startWaiting", false);
        }
    }

    public sealed class LordToil_HskVehicleWait : LordToil
    {
        private readonly IntVec3 padPos;

        public LordToil_HskVehicleWait(IntVec3 padPos)
        {
            this.padPos = padPos;
        }

        public override IntVec3 FlagLoc => padPos;

        public override void UpdateAllDuties()
        {
            if (lord == null) return;
            for (int i = 0; i < lord.ownedPawns.Count; i++)
            {
                Pawn p = lord.ownedPawns[i];
                if (p == null || HskVehicles.IsVehiclePawn(p) || p.mindState == null) continue;
                p.mindState.duty = new PawnDuty(DutyDefOf.Defend, padPos, 8f);
            }
        }
    }

    public sealed class LordToil_HskVehicleDefend : LordToil
    {
        private readonly IntVec3 padPos;
        private readonly int p3LordId;

        public LordToil_HskVehicleDefend(IntVec3 padPos, int p3LordId)
        {
            this.padPos = padPos;
            this.p3LordId = p3LordId;
        }

        public override IntVec3 FlagLoc => padPos;

        public override void UpdateAllDuties()
        {
            AssignBoardOrDefendDuties();
        }

        public override void LordToilTick()
        {
            if (Find.TickManager.TicksGame % 60 != 0) return;
            AssignBoardOrDefendDuties();
        }

        private void AssignBoardOrDefendDuties()
        {
            if (lord == null || lord.Map == null || !HskVehicles.EnsureReflection()) return;

            Pawn vehicle = FindSettlementVehicle();
            if (vehicle != null && !HskVehicles.IsVehicleCrewless(vehicle))
            {
                if (!lord.ownedPawns.Contains(vehicle))
                    lord.AddPawn(vehicle);
                HskVehicles.EnsureTurretsAutoTarget(vehicle, true);
            }

            JobDef boardDef = HskVehicles.BoardJobDef;
            List<Pawn> footCrew = lord.ownedPawns
                .Where(p => p != null && p.Spawned && !p.Dead && !p.Downed && !HskVehicles.IsVehiclePawn(p))
                .ToList();

            foreach (Pawn crew in footCrew)
            {
                if (crew.mindState != null)
                    crew.mindState.duty = new PawnDuty(DutyDefOf.Defend, vehicle != null && vehicle.Spawned ? vehicle.Position : padPos, 10f);

                if (vehicle != null && vehicle.Spawned && !vehicle.Destroyed)
                {
                    if (crew.CurJobDef != boardDef && HskVehicles.PromptNextSeat(vehicle, crew))
                        continue;
                }
            }
        }

        private Pawn FindSettlementVehicle()
        {
            Pawn v = lord.ownedPawns.FirstOrDefault(HskVehicles.IsVehiclePawn);
            if (v != null) return v;
            if (lord.faction == null || lord.Map == null) return null;
            return lord.Map.mapPawns.PawnsInFaction(lord.faction).FirstOrDefault(HskVehicles.IsVehiclePawn);
        }
    }

    public sealed class LordToil_HskVehicleAssault : LordToil
    {
        private readonly int p3LordId;

        public LordToil_HskVehicleAssault(int p3LordId)
        {
            this.p3LordId = p3LordId;
        }

        public override void UpdateAllDuties()
        {
            AssignBailedOrUnboardedCrew();
        }

        public override void LordToilTick()
        {
            if (Find.TickManager.TicksGame % 90 != 0) return;
            AssignBailedOrUnboardedCrew();
        }

        private void AssignBailedOrUnboardedCrew()
        {
            if (lord == null || lord.Map == null || !HskVehicles.EnsureReflection()) return;
            Pawn vehicle = lord.ownedPawns.FirstOrDefault(HskVehicles.IsVehiclePawn);
            if (vehicle != null && !HskVehicles.IsVehicleCrewless(vehicle))
                HskVehicles.EnsureTurretsAutoTarget(vehicle, true);

            List<Pawn> foot = lord.ownedPawns
                .Where(p => p != null && p.Spawned && !p.Dead && !p.Downed && !HskVehicles.IsVehiclePawn(p))
                .ToList();

            if (foot.Count == 0) return;

            JobDef boardDef = HskVehicles.BoardJobDef;

            foreach (Pawn p in foot)
            {
                // Let already-embarking crew finish boarding; assign bailed survivors to fight on foot.
                if (p.CurJobDef == boardDef && vehicle != null && vehicle.Spawned && !vehicle.Destroyed)
                    continue;
                if (p.mindState != null)
                    p.mindState.duty = new PawnDuty(DutyDefOf.AssaultColony);
            }
        }
    }
}
