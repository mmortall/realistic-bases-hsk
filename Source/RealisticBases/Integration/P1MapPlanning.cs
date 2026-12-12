using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using RealisticBases.Planning;
using RimWorld;
using Verse;

namespace RealisticBases.Integration
{
    public sealed class P1PlanningRun
    {
        public P1PlanningRun(TerrainSnapshot snapshot, PlannerInput input, PlanningResult result,
            long captureMilliseconds, long planningMilliseconds, string phase)
        {
            Snapshot = snapshot;
            Input = input;
            Result = result;
            CaptureMilliseconds = captureMilliseconds;
            PlanningMilliseconds = planningMilliseconds;
            Phase = phase;
        }

        public TerrainSnapshot Snapshot { get; }
        public PlannerInput Input { get; }
        public PlanningResult Result { get; }
        public long CaptureMilliseconds { get; }
        public long PlanningMilliseconds { get; }
        public string Phase { get; }
    }

    public static class P1MapPlanner
    {
        public static readonly SettlementProfile PrimaryProfile =
            new SettlementProfile("industrial-diagnostic", 1, 9, 9, 24, 6400, 6400);

        public static readonly SettlementProfile CompactProfile =
            new SettlementProfile("compact-diagnostic", 1, 5, 5, 6, 6400, 6400);

        public static P1PlanningRun Run(Map map, SettlementProfile profile, string phase)
        {
            Stopwatch captureWatch = Stopwatch.StartNew();
            TerrainSnapshot snapshot = Capture(map);
            captureWatch.Stop();
            ulong seed = SeedDeriver.Derive(Find.World?.info?.seedString ?? string.Empty, map.Tile.tileId, profile);
            PlannerInput input = new PlannerInput(profile, snapshot, seed);
            Stopwatch planningWatch = Stopwatch.StartNew();
            PlanningResult result = SettlementPlanner.Plan(input);
            planningWatch.Stop();
            P1Log.Message("PLAN", "phase=" + phase + " profile=" + profile.Id + " profileVersion=" + profile.Version +
                " plannerVersion=" + P1Versions.Planner + " snapshotVersion=" + snapshot.SchemaVersion +
                " seed=" + StableHash.Hex(seed) + " inputDigest=" + input.Digest +
                " snapshotDigest=" + snapshot.Digest + " success=" + result.Success +
                " candidates=" + result.CandidatesConsidered + "/" + profile.MaxCandidates +
                " limitReached=" + result.LimitReached + " captureMs=" + captureWatch.ElapsedMilliseconds +
                " planningMs=" + planningWatch.ElapsedMilliseconds +
                (result.Success ? " planDigest=" + result.Plan.Digest : " rejected=" + Compact(result.Rejections)));
            return new P1PlanningRun(snapshot, input, result, captureWatch.ElapsedMilliseconds,
                planningWatch.ElapsedMilliseconds, phase);
        }

        public static TerrainSnapshot Capture(Map map, bool allowTerrainPrep = false)
        {
            int w = map.Size.x, h = map.Size.z;
            bool[] nearDeepOrMovingWater = allowTerrainPrep ? BuildDeepOrMovingWaterMask(map) : null;
            bool hasHeavyBridge = allowTerrainPrep && DefDatabase<TerrainDef>.GetNamedSilentFail("HeavyBridge") != null;
            TerrainCell[] cells = new TerrainCell[w * h];
            for (int z = 0; z < h; z++)
            {
                for (int x = 0; x < w; x++)
                {
                    IntVec3 cell = new IntVec3(x, 0, z);
                    TerrainDef terrain = cell.GetTerrain(map);
                    RoofDef roof = map.roofGrid.RoofAt(cell);
                    Building edifice = cell.GetEdifice(map);
                    bool clearableRuin = allowTerrainPrep && IsClearableRuin(edifice, map);
                    bool canBuildWall = GenConstruct.CanBuildOnTerrain(ThingDefOf.Wall, cell, map, Rot4.North, null, ThingDefOf.Steel);
                    bool bridgeable = allowTerrainPrep && !canBuildWall &&
                        IsBridgeableTerrain(terrain, cell, map, hasHeavyBridge, nearDeepOrMovingWater);
                    TerrainTraits traits = TerrainTraits.None;
                    if (cell.Standable(map) || (clearableRuin && terrain.passability != Traversability.Impassable) || bridgeable)
                        traits |= TerrainTraits.Standable;
                    if (canBuildWall || bridgeable)
                        traits |= TerrainTraits.Buildable;
                    if (roof != null) traits |= TerrainTraits.Roofed;
                    if (roof == RoofDefOf.RoofRockThick) traits |= TerrainTraits.ThickRoof;
                    if (terrain.IsWater && !bridgeable) traits |= TerrainTraits.Water;
                    if (edifice?.def?.building?.isNaturalRock == true) traits |= TerrainTraits.NaturalRock;
                    // A thing that blocks planting, such as a steam geyser (no edifice, so not Occupied), makes
                    // fertile soil no field: a crop sown there survives generation, but the first load spawns the
                    // blocker again and removes it. Wild plants and loose chunks are cleared before sowing.
                    if (terrain.fertility >= 0.7f && !cell.GetThingList(map).Any(t => t.def.category != ThingCategory.Plant &&
                        !StoneChunkClearance.IsLooseStoneChunk(t) && t.def.BlocksPlanting(canWipePlants: true)))
                        traits |= TerrainTraits.Fertile;
                    if (terrain.affordances.Contains(TerrainAffordanceDefOf.Heavy) || bridgeable) traits |= TerrainTraits.SupportsHeavy;
                    if (cell.OnEdge(map)) traits |= TerrainTraits.MapEdge;
                    if (edifice != null && !clearableRuin) traits |= TerrainTraits.Occupied;
                    if (cell.GetPlant(map) != null) traits |= TerrainTraits.ClearablePlant;
                    if (StoneChunkClearance.CanClearAt(cell, map)) traits |= TerrainTraits.ClearableStoneChunk;
                    cells[z * w + x] = new TerrainCell(traits, terrain.shortHash, roof?.shortHash ?? 0);
                }
            }
            string sourceVersion = VersionControl.CurrentVersionStringWithRev + ";generator=" + map.generatorDef?.defName;
            return new TerrainSnapshot(w, h, cells, sourceVersion);
        }

        private static bool[] BuildDeepOrMovingWaterMask(Map map)
        {
            int w = map.Size.x, h = map.Size.z;
            bool[] mask = new bool[w * h];
            for (int z = 0; z < h; z++)
                for (int x = 0; x < w; x++)
                {
                    TerrainDef t = map.terrainGrid.TerrainAt(new IntVec3(x, 0, z));
                    if (t == null || !t.IsWater) continue;
                    string n = t.defName ?? string.Empty;
                    if (n.IndexOf("Deep", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("Moving", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("Ocean", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        for (int dz = -2; dz <= 2; dz++)
                        {
                            int nz = z + dz;
                            if (nz < 0 || nz >= h) continue;
                            for (int dx = -2; dx <= 2; dx++)
                            {
                                int nx = x + dx;
                                if (nx < 0 || nx >= w) continue;
                                mask[nz * w + nx] = true;
                            }
                        }
                    }
                }
            return mask;
        }

        public static bool IsClearableRuin(Building edifice, Map map = null)
        {
            if (edifice == null || edifice.def == null || !edifice.def.destroyable) return false;
            if (edifice.def.size != IntVec2.One) return false;
            if (edifice.def.building?.isNaturalRock == true || edifice.def.building?.isResourceRock == true) return false;
            if (edifice.def == ThingDefOf.SteamGeyser) return false;
            if (edifice is IThingHolder) return false;
            // Never touch hostile ancient shrines (AncientDanger) or faction-owned buildings.
            if (edifice.Faction != null && edifice.Faction != Faction.OfAncients) return false;
            // Skip roofed ruins and any roof-holder adjacent to a roofed tile (preserves AncientDanger shrines and prevents roof collapses).
            if (map != null && edifice.Position.InBounds(map))
            {
                if (edifice.Position.Roofed(map)) return false;
                if (edifice.def.holdsRoof)
                {
                    foreach (IntVec3 adj in GenAdj.CellsAdjacent8Way(edifice))
                        if (adj.InBounds(map) && adj.Roofed(map)) return false;
                }
            }
            string name = edifice.def.defName ?? string.Empty;
            return edifice.def == ThingDefOf.Wall || edifice.def.IsDoor ||
                string.Equals(name, "Column", StringComparison.Ordinal) ||
                string.Equals(name, "Urn", StringComparison.Ordinal);
        }

        public static bool IsBridgeableTerrain(TerrainDef terrain, IntVec3 cell, Map map,
            bool? hasHeavyBridgeOverride = null, bool[] nearDeepOrMovingWater = null)
        {
            if (terrain == null || terrain.temporary || terrain.passability == Traversability.Impassable) return false;
            if (map != null && (map.terrainGrid.UnderTerrainAt(cell) != null || map.terrainGrid.FoundationAt(cell) != null))
                return false;
            string name = terrain.defName ?? string.Empty;
            if (terrain.IsWater)
            {
                bool hasHeavyBridge = hasHeavyBridgeOverride ??
                    (DefDatabase<TerrainDef>.GetNamedSilentFail("HeavyBridge") != null);
                if (!hasHeavyBridge) return false;
                if (!string.Equals(name, "WaterShallow", StringComparison.Ordinal) &&
                    !string.Equals(name, "Marsh", StringComparison.Ordinal))
                    return false;
                if (!terrain.affordances.Contains(TerrainAffordanceDefOf.Bridgeable)) return false;
                if (nearDeepOrMovingWater != null && map != null)
                {
                    if (nearDeepOrMovingWater[cell.z * map.Size.x + cell.x]) return false;
                }
                else if (map != null)
                {
                    for (int dz = -2; dz <= 2; dz++)
                        for (int dx = -2; dx <= 2; dx++)
                        {
                            IntVec3 n = new IntVec3(cell.x + dx, 0, cell.z + dz);
                            if (!n.InBounds(map)) continue;
                            TerrainDef nt = map.terrainGrid.TerrainAt(n);
                            if (nt == null || !nt.IsWater) continue;
                            string nn = nt.defName ?? string.Empty;
                            if (nn.IndexOf("Deep", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                nn.IndexOf("Moving", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                nn.IndexOf("Ocean", StringComparison.OrdinalIgnoreCase) >= 0)
                                return false;
                        }
                }
                return true;
            }
            // Non-fertile soft land terrains that cannot hold heavy walls until filled.
            if (terrain.fertility >= 0.7f) return false;
            return string.Equals(name, "Mud", StringComparison.Ordinal) ||
                string.Equals(name, "SoftSand", StringComparison.Ordinal);
        }

        internal static string Compact(IEnumerable<string> values)
        {
            string text = string.Join("|", (values ?? Enumerable.Empty<string>()).Take(6).ToArray());
            return string.IsNullOrEmpty(text) ? "none" : text.Replace(' ', '_');
        }
    }

    public sealed class P1DiagnosticRecord
    {
        public P1DiagnosticRecord(P1PlanningRun run, string outcome, IEnumerable<string> repairs)
        {
            Run = run;
            Outcome = outcome;
            Repairs = (repairs ?? Enumerable.Empty<string>()).ToArray();
            string before = run.Snapshot.Digest;
            PlanningResult replay = SettlementPlanner.Plan(run.Input);
            SnapshotUnchanged = before == run.Snapshot.Digest;
            ReplayDigestMatches = run.Result.Success == replay.Success &&
                (!run.Result.Success || run.Result.Plan.Digest == replay.Plan.Digest);
        }

        public P1PlanningRun Run { get; }
        public string Outcome { get; }
        public IReadOnlyList<string> Repairs { get; }
        public bool SnapshotUnchanged { get; }
        public bool ReplayDigestMatches { get; }
    }

    public static class P1PlanDiagnostics
    {
        private static readonly Dictionary<int, P1DiagnosticRecord> Records = new Dictionary<int, P1DiagnosticRecord>();

        public static void Record(Map map, P1PlanningRun run, string outcome, IEnumerable<string> repairs)
        {
            P1DiagnosticRecord record = new P1DiagnosticRecord(run, outcome, repairs);
            Records[map.uniqueID] = record;
            LogReport(map, record);
        }

        public static P1DiagnosticRecord Get(Map map)
        {
            P1DiagnosticRecord record;
            return map != null && Records.TryGetValue(map.uniqueID, out record) ? record : null;
        }

        public static void LogReport(Map map)
        {
            P1DiagnosticRecord record = Get(map);
            if (record == null)
            {
                P1Log.Message("REPORT", "map=" + map?.uniqueID + " unavailable=no_record");
                return;
            }
            LogReport(map, record);
        }

        private static void LogReport(Map map, P1DiagnosticRecord record)
        {
            P1PlanningRun run = record.Run;
            SettlementPlan plan = run.Result.Plan;
            P1Log.Message("REPORT", "map=" + map.uniqueID + " runtime=" + VersionControl.CurrentVersionStringWithRev +
                " planner=" + P1Versions.Planner + " profile=" + run.Input.Profile.Id + "/" + run.Input.Profile.Version +
                " snapshotSchema=" + run.Snapshot.SchemaVersion + " planSchema=" + P1Versions.PlanSchema +
                " seed=" + StableHash.Hex(run.Input.Seed) + " inputDigest=" + run.Input.Digest +
                " outcome=" + record.Outcome + " archetype=" + (plan?.Archetype ?? "none") +
                " capacity=" + (plan?.PlannedCapacity.ToString() ?? "unavailable") +
                " supply=" + (plan?.SupplyStatus ?? "unavailable") +
                " candidates=" + run.Result.CandidatesConsidered + "/" + run.Input.Profile.MaxCandidates +
                " routeNodes=" + (plan?.RouteNodesVisited.ToString() ?? "unavailable") +
                " repairs=" + P1MapPlanner.Compact(record.Repairs) +
                " rejected=" + P1MapPlanner.Compact(run.Result.Rejections) +
                " captureMs=" + run.CaptureMilliseconds + " planningMs=" + run.PlanningMilliseconds +
                " deterministicReplay=" + record.ReplayDigestMatches +
                " snapshotUnchanged=" + record.SnapshotUnchanged +
                " operationalPower=false operationalDefense=false");
        }

        public static void ShowOverlay(Map map)
        {
            P1DiagnosticRecord record = Get(map);
            if (record == null || record.Run.Result.Plan == null)
            {
                map?.debugDrawer.FlashCell(map.Center, 1f, "P1: no accepted plan", 600);
                return;
            }
            TerrainSnapshot snapshot = record.Run.Snapshot;
            SettlementPlan plan = record.Run.Result.Plan;
            foreach (GridPoint point in snapshot.Points())
            {
                TerrainCell cell = snapshot[point];
                bool suitable = cell.Has(TerrainTraits.Standable | TerrainTraits.Buildable) &&
                    !cell.HasAny(TerrainTraits.Water | TerrainTraits.Roofed | TerrainTraits.Occupied);
                map.debugDrawer.FlashCell(ToCell(point), suitable ? 0.08f : 0.92f, null, 600);
            }
            foreach (RoomEnvelope room in plan.Rooms)
            {
                GridPoint center = new GridPoint(room.Bounds.MinX + room.Bounds.Width / 2,
                    room.Bounds.MinZ + room.Bounds.Height / 2);
                map.debugDrawer.FlashCell(ToCell(center), 0.25f, room.Label, 600);
                map.debugDrawer.FlashCell(ToCell(room.InteractionCell), 0.35f, "INTERACT " + room.Id, 600);
            }
            foreach (GridPoint point in plan.Route)
                map.debugDrawer.FlashCell(ToCell(point), 0.45f, "route", 600);
            map.debugDrawer.FlashCell(ToCell(plan.Gate), 0.55f, "GATE", 600);
            foreach (PlanReservation reservation in plan.Reservations)
            {
                string label = null;
                float color = 0.5f;
                if (reservation.Kind == ReservationKind.RoofSupport) { label = "ROOF SUPPORT"; color = 0.65f; }
                if (reservation.Kind == ReservationKind.PowerNetwork) { label = "PWR planned"; color = 0.72f; }
                if (reservation.Kind == ReservationKind.DefenseSector) { label = "DEF planned"; color = 0.82f; }
                if (label != null) map.debugDrawer.FlashCell(ToCell(reservation.Cell), color, label, 600);
            }
            if (record.Run.Result.Rejections.Count > 0)
                map.debugDrawer.FlashCell(new IntVec3(plan.Compound.MinX, 0, plan.Compound.MinZ), 1f,
                    "rejected candidates=" + record.Run.Result.Rejections.Count, 600);
            P1Log.Message("OVERLAY", "map=" + map.uniqueID + " suitableCells=" +
                snapshot.Points().Count(p => snapshot[p].Has(TerrainTraits.Standable | TerrainTraits.Buildable) &&
                    !snapshot[p].HasAny(TerrainTraits.Water | TerrainTraits.Roofed | TerrainTraits.Occupied)) +
                " rooms=" + plan.Rooms.Count + " routeCells=" + plan.Route.Count +
                " gate=1 roofSupport=" + plan.Reservations.Count(r => r.Kind == ReservationKind.RoofSupport) +
                " plannedPower=" + plan.Reservations.Count(r => r.Kind == ReservationKind.PowerNetwork) +
                " plannedDefense=" + plan.Reservations.Count(r => r.Kind == ReservationKind.DefenseSector) +
                " rejectedConstraints=" + record.Run.Result.Rejections.Count);
        }

        private static IntVec3 ToCell(GridPoint point) => new IntVec3(point.X, 0, point.Z);
    }

    internal static class P1Log
    {
        internal static void Message(string eventName, string details)
        {
            Log.Message("[RealisticBases:P1] event=" + eventName + " tick=" + GenTicks.TicksGame + " " + details);
        }
    }
}
