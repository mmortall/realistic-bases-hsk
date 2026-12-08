using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace RealisticBasesHSK
{
    internal enum CellKind : byte
    {
        ImpassableFixed = 0,
        Open = 1,
        FurniturePassable = 2,
        Door = 3,
        ReplaceableWall = 4,
        Embrasure = 5,
        Barricade = 6,
        Turret = 7
    }

    internal struct FortAuditStats
    {
        public int Bunkers;
        public int DoorsCarved;
        public int UnreachablePockets;
        public int UnreachableTurrets;
        public int BrokenDoors;
        public int InteriorObstacles;
        public int RolledBack;
    }

    internal sealed class PocketInfo
    {
        public int Id;
        public readonly List<int> Cells = new List<int>();
        public int OpenCount;
        public bool BordersEmbrasure;
    }

    // Flat-array in-memory grid over the padded settlement bounding box for deterministic O(N) BFS,
    // 0-1 barricade-clearance pathfinding, enclosed pocket detection, and exterior flood-fill
    // without relying on stale map.reachability during MapGenerator mutations.
    internal sealed class FortGrid
    {
        public readonly Map Map;
        public readonly Faction Faction;
        public readonly int MinX, MaxX, MinZ, MaxZ, Width, Height, Length;
        public readonly IntVec3 CompoundCenter;
        public readonly CellKind[] Kinds;
        public readonly bool[] Water;
        public readonly bool[] BuildableWall;
        public readonly bool[] Roofed;
        public readonly bool[] Freezer;
        public readonly bool[] ProtectedCell;
        public readonly bool[] HasWallAttachment;

        public readonly List<IntVec3> CoreSeeds = new List<IntVec3>();
        public readonly List<Building> Turrets = new List<Building>();
        public readonly List<IntVec3> DoorCells = new List<IntVec3>();
        public readonly HashSet<IntVec3> TurretServiceCells = new HashSet<IntVec3>();

        private readonly int[] queue;
        private readonly int[] stamp;
        private readonly int[] dist;
        private readonly int[] parent;
        private int curStamp;

        public static readonly IntVec3[] Cardinals = GenAdj.CardinalDirections; // N, E, S, W

        private FortGrid(Map map, Faction faction, int minX, int maxX, int minZ, int maxZ, IntVec3 center)
        {
            Map = map;
            Faction = faction;
            MinX = minX;
            MaxX = maxX;
            MinZ = minZ;
            MaxZ = maxZ;
            Width = maxX - minX + 1;
            Height = maxZ - minZ + 1;
            Length = Width * Height;
            CompoundCenter = center;
            Kinds = new CellKind[Length];
            Water = new bool[Length];
            BuildableWall = new bool[Length];
            Roofed = new bool[Length];
            Freezer = new bool[Length];
            ProtectedCell = new bool[Length];
            HasWallAttachment = new bool[Length];
            queue = new int[Length];
            stamp = new int[Length];
            dist = new int[Length];
            parent = new int[Length];
        }

        public bool InGrid(IntVec3 c) => c.x >= MinX && c.x <= MaxX && c.z >= MinZ && c.z <= MaxZ;
        public int Idx(int x, int z) => (z - MinZ) * Width + (x - MinX);
        public int Idx(IntVec3 c) => (c.z - MinZ) * Width + (c.x - MinX);
        public IntVec3 CellAt(int idx) => new IntVec3(MinX + (idx % Width), 0, MinZ + (idx / Width));

        public static bool IsBarrier(CellKind k) =>
            k == CellKind.ImpassableFixed || k == CellKind.ReplaceableWall || k == CellKind.Embrasure || k == CellKind.Door;

        public static bool IsCoreTraversable(CellKind k) =>
            k == CellKind.Open || k == CellKind.FurniturePassable || k == CellKind.Door;

        public static FortGrid Build(Map map, Faction faction)
        {
            List<Building> buildings = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)
                .OfType<Building>()
                .Where(b => b.Faction == faction && b.Spawned && !b.Destroyed)
                .ToList();
            if (buildings.Count < 4) return null;

            const int pad = 8;
            int bMinX = buildings.Min(b => b.Position.x), bMaxX = buildings.Max(b => b.Position.x);
            int bMinZ = buildings.Min(b => b.Position.z), bMaxZ = buildings.Max(b => b.Position.z);
            int minX = Math.Max(0, bMinX - pad), maxX = Math.Min(map.Size.x - 1, bMaxX + pad);
            int minZ = Math.Max(0, bMinZ - pad), maxZ = Math.Min(map.Size.z - 1, bMaxZ + pad);
            IntVec3 center = new IntVec3((int)buildings.Average(b => b.Position.x), 0, (int)buildings.Average(b => b.Position.z));

            var g = new FortGrid(map, faction, minX, maxX, minZ, maxZ, center);
            g.RefreshFromMap();
            return g;
        }

        public void RefreshFromMap()
        {
            Array.Clear(Kinds, 0, Length);
            Array.Clear(Water, 0, Length);
            Array.Clear(BuildableWall, 0, Length);
            Array.Clear(Roofed, 0, Length);
            Array.Clear(Freezer, 0, Length);
            Array.Clear(ProtectedCell, 0, Length);
            Array.Clear(HasWallAttachment, 0, Length);
            CoreSeeds.Clear();
            Turrets.Clear();
            DoorCells.Clear();

            var bedCells = new List<IntVec3>();
            var backupCoreCells = new List<IntVec3>();
            var coolerCells = new List<IntVec3>();
            var seenTurrets = new HashSet<Building>();

            for (int z = MinZ; z <= MaxZ; z++)
            {
                for (int x = MinX; x <= MaxX; x++)
                {
                    IntVec3 c = new IntVec3(x, 0, z);
                    int idx = Idx(x, z);
                    if (!c.InBounds(Map)) { Kinds[idx] = CellKind.ImpassableFixed; continue; }

                    TerrainDef terr = c.GetTerrain(Map);
                    if (terr == null || terr.passability == Traversability.Impassable)
                    {
                        Kinds[idx] = CellKind.ImpassableFixed;
                        continue;
                    }
                    Water[idx] = terr.IsWater;
                    Roofed[idx] = c.Roofed(Map);
                    BuildableWall[idx] = !Water[idx] && !c.InNoBuildEdgeArea(Map)
                        && c.SupportsStructureType(Map, ThingDefOf.Wall.terrainAffordanceNeeded);

                    CellKind k = CellKind.Open;
                    List<Thing> things = c.GetThingList(Map);
                    for (int ti = 0; ti < things.Count; ti++)
                    {
                        Thing t = things[ti];
                        if (t is Pawn || t.def.category == ThingCategory.Item || (t is Plant pl && pl.sown))
                            ProtectedCell[idx] = true;

                        if (!(t is Building b) || !b.Spawned || b.Destroyed) continue;

                        if (b.def.building?.isAttachment == true)
                        {
                            IntVec3 support = c + Cardinals[b.Rotation.AsInt];
                            if (InGrid(support)) HasWallAttachment[Idx(support)] = true;
                            continue;
                        }
                        if (b.def.building?.isNaturalRock == true || b.def.IsSmoothed)
                        {
                            k = CellKind.ImpassableFixed;
                            break;
                        }
                        if (b is Building_Door d)
                        {
                            if (d.Faction == null || d.Faction == Faction)
                            {
                                k = CellKind.Door;
                                if (d.Faction == Faction) DoorCells.Add(c);
                            }
                            else k = CellKind.ImpassableFixed;
                            break;
                        }
                        if (b.def == ThingDefOf.Wall)
                        {
                            k = b.Faction == Faction ? CellKind.ReplaceableWall : CellKind.ImpassableFixed;
                            break;
                        }
                        if (b.def.defName == "CE_Embrasure")
                        {
                            k = CellKind.Embrasure;
                            break;
                        }
                        if (b.def.building?.IsTurret == true)
                        {
                            k = CellKind.Turret;
                            if (b.Faction == Faction && !b.def.building.IsMortar && seenTurrets.Add(b))
                                Turrets.Add(b);
                            break;
                        }
                        if (b.Faction == Faction && (b.def.defName == "Barricade" || b.def.defName == "Sandbags"))
                        {
                            if (k < CellKind.Barricade) k = CellKind.Barricade;
                            continue;
                        }
                        if (b.def.passability == Traversability.Impassable)
                        {
                            k = CellKind.ImpassableFixed;
                            CompTempControl tc = b.TryGetComp<CompTempControl>();
                            if (tc != null && tc.Props.defaultTargetTemperature < 10f)
                                coolerCells.Add(c);
                            break;
                        }
                        if (b.def.defName == "CE_BarbedWire" || b.def.defName == "chevalDeFrise" || b.def.building?.isTrap == true)
                        {
                            ProtectedCell[idx] = true;
                            if (k == CellKind.Open) k = CellKind.FurniturePassable;
                            continue;
                        }
                        if (b.def.IsEdifice() || b.def.passability == Traversability.PassThroughOnly)
                        {
                            if (k == CellKind.Open) k = CellKind.FurniturePassable;
                            if (b.Faction == Faction)
                            {
                                if (b is Building_Bed) bedCells.Add(c);
                                else if (b is Building_WorkTable || b is Building_Storage) backupCoreCells.Add(c);
                            }
                        }
                    }
                    Kinds[idx] = k;

                    if (k == CellKind.ImpassableFixed)
                    {
                        Building ed = c.GetEdifice(Map);
                        if (ed != null && (ed.TryGetComp<CompTempControl>() != null || ed.def.defName.IndexOf("Vent", StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            IntVec3 f = ed.Rotation.FacingCell;
                            if (InGrid(c + f)) ProtectedCell[Idx(c + f)] = true;
                            if (InGrid(c - f)) ProtectedCell[Idx(c - f)] = true;
                        }
                    }
                }
            }

            foreach (IntVec3 dc in DoorCells)
            {
                IntVec3 n = dc + IntVec3.North, s = dc + IntVec3.South;
                IntVec3 e = dc + IntVec3.East, w = dc + IntVec3.West;
                if (InGrid(n) && InGrid(s) && !IsBarrier(Kinds[Idx(n)]) && !IsBarrier(Kinds[Idx(s)]))
                {
                    ProtectedCell[Idx(n)] = true;
                    ProtectedCell[Idx(s)] = true;
                }
                if (InGrid(e) && InGrid(w) && !IsBarrier(Kinds[Idx(e)]) && !IsBarrier(Kinds[Idx(w)]))
                {
                    ProtectedCell[Idx(e)] = true;
                    ProtectedCell[Idx(w)] = true;
                }
            }
            foreach (IntVec3 sc in TurretServiceCells)
                if (InGrid(sc)) ProtectedCell[Idx(sc)] = true;

            MarkFreezerRooms(coolerCells);

            var seedSet = new HashSet<IntVec3>();
            foreach (IntVec3 bc in bedCells)
                foreach (IntVec3 d in Cardinals)
                {
                    IntVec3 n = bc + d;
                    if (InGrid(n) && Kinds[Idx(n)] == CellKind.Open) seedSet.Add(n);
                }
            if (seedSet.Count == 0)
                foreach (IntVec3 bc in bedCells)
                    if (InGrid(bc) && IsCoreTraversable(Kinds[Idx(bc)])) seedSet.Add(bc);
            if (seedSet.Count == 0)
                foreach (IntVec3 fc in backupCoreCells)
                    foreach (IntVec3 d in Cardinals)
                    {
                        IntVec3 n = fc + d;
                        if (InGrid(n) && Kinds[Idx(n)] == CellKind.Open) seedSet.Add(n);
                    }
            if (seedSet.Count == 0)
                foreach (IntVec3 dc in DoorCells)
                    foreach (IntVec3 d in Cardinals)
                    {
                        IntVec3 n = dc + d;
                        if (InGrid(n) && Kinds[Idx(n)] == CellKind.Open) seedSet.Add(n);
                    }
            if (seedSet.Count == 0 && InGrid(CompoundCenter) && IsCoreTraversable(Kinds[Idx(CompoundCenter)]))
                seedSet.Add(CompoundCenter);

            CoreSeeds.AddRange(seedSet.OrderBy(c => c.x).ThenBy(c => c.z));
            Turrets.Sort((a, b) => a.Position.x != b.Position.x ? a.Position.x.CompareTo(b.Position.x) : a.Position.z.CompareTo(b.Position.z));
            DoorCells.Sort((a, b) => a.x != b.x ? a.x.CompareTo(b.x) : a.z.CompareTo(b.z));
        }

        private void MarkFreezerRooms(List<IntVec3> coolerCells)
        {
            if (coolerCells.Count == 0) return;
            int head = 0, tail = 0;
            curStamp++;
            foreach (IntVec3 cc in coolerCells)
                foreach (IntVec3 d in Cardinals)
                {
                    IntVec3 n = cc + d;
                    if (!InGrid(n)) continue;
                    int ni = Idx(n);
                    if (Roofed[ni] && !IsBarrier(Kinds[ni]) && Kinds[ni] != CellKind.Turret && stamp[ni] != curStamp)
                    {
                        stamp[ni] = curStamp;
                        Freezer[ni] = true;
                        queue[tail++] = ni;
                    }
                }
            while (head < tail)
            {
                IntVec3 cur = CellAt(queue[head++]);
                foreach (IntVec3 d in Cardinals)
                {
                    IntVec3 nxt = cur + d;
                    if (!InGrid(nxt)) continue;
                    int ni = Idx(nxt);
                    if (stamp[ni] == curStamp || !Roofed[ni] || IsBarrier(Kinds[ni]) || Kinds[ni] == CellKind.Turret) continue;
                    stamp[ni] = curStamp;
                    Freezer[ni] = true;
                    queue[tail++] = ni;
                }
            }
        }

        public void ComputeCoreReachable(CellKind[] kGrid, bool[] outReachable, int[] outDist = null)
        {
            Array.Clear(outReachable, 0, Length);
            if (outDist != null) for (int i = 0; i < Length; i++) outDist[i] = int.MaxValue;
            int head = 0, tail = 0;
            foreach (IntVec3 s in CoreSeeds)
            {
                if (!InGrid(s)) continue;
                int si = Idx(s);
                if (!IsCoreTraversable(kGrid[si]) || outReachable[si]) continue;
                outReachable[si] = true;
                if (outDist != null) outDist[si] = 0;
                queue[tail++] = si;
            }
            while (head < tail)
            {
                int ci = queue[head++];
                int cd = outDist != null ? outDist[ci] : 0;
                IntVec3 c = CellAt(ci);
                for (int di = 0; di < 4; di++)
                {
                    IntVec3 nxt = c + Cardinals[di];
                    if (!InGrid(nxt)) continue;
                    int ni = Idx(nxt);
                    if (outReachable[ni] || !IsCoreTraversable(kGrid[ni])) continue;
                    outReachable[ni] = true;
                    if (outDist != null) outDist[ni] = cd + 1;
                    queue[tail++] = ni;
                }
            }
        }

        public bool TryFindMinBarricadePath(CellKind[] kGrid, IEnumerable<IntVec3> targets, int maxBarricades,
            out IntVec3 reachedTarget, out List<IntVec3> barricadesOnPath)
        {
            reachedTarget = IntVec3.Invalid;
            barricadesOnPath = new List<IntVec3>();
            var targetSet = new HashSet<int>();
            foreach (IntVec3 t in targets) if (InGrid(t)) targetSet.Add(Idx(t));
            if (targetSet.Count == 0) return false;

            curStamp++;
            var layerFrontier = new List<int>();
            int head = 0, tail = 0;
            foreach (IntVec3 s in CoreSeeds)
            {
                if (!InGrid(s)) continue;
                int si = Idx(s);
                if (!IsCoreTraversable(kGrid[si]) || stamp[si] == curStamp) continue;
                stamp[si] = curStamp;
                parent[si] = -1;
                dist[si] = 0;
                queue[tail++] = si;
            }

            for (int bLayer = 0; bLayer <= maxBarricades; bLayer++)
            {
                layerFrontier.Clear();
                while (head < tail)
                {
                    int ci = queue[head++];
                    if (targetSet.Contains(ci))
                    {
                        reachedTarget = CellAt(ci);
                        for (int cur = ci; cur != -1; cur = parent[cur])
                            if (kGrid[cur] == CellKind.Barricade) barricadesOnPath.Add(CellAt(cur));
                        barricadesOnPath.Reverse();
                        return true;
                    }
                    IntVec3 c = CellAt(ci);
                    for (int di = 0; di < 4; di++)
                    {
                        IntVec3 nxt = c + Cardinals[di];
                        if (!InGrid(nxt)) continue;
                        int ni = Idx(nxt);
                        if (stamp[ni] == curStamp) continue;
                        CellKind nk = kGrid[ni];
                        if (IsCoreTraversable(nk))
                        {
                            stamp[ni] = curStamp;
                            parent[ni] = ci;
                            dist[ni] = dist[ci] + 1;
                            queue[tail++] = ni;
                        }
                        else if (nk == CellKind.Barricade && bLayer < maxBarricades)
                        {
                            stamp[ni] = curStamp;
                            parent[ni] = ci;
                            dist[ni] = dist[ci] + 1;
                            layerFrontier.Add(ni);
                        }
                    }
                }
                if (layerFrontier.Count == 0) break;
                foreach (int bi in layerFrontier) queue[tail++] = bi;
            }
            return false;
        }

        public void ComputeExterior(CellKind[] kGrid, bool blockBarricades, bool[] outExterior)
        {
            Array.Clear(outExterior, 0, Length);
            int head = 0, tail = 0;
            bool Blocked(CellKind k) => IsBarrier(k) || (blockBarricades && k == CellKind.Barricade);

            void TrySeed(int idx)
            {
                if (!outExterior[idx] && !Blocked(kGrid[idx]))
                {
                    outExterior[idx] = true;
                    queue[tail++] = idx;
                }
            }

            for (int x = MinX; x <= MaxX; x++)
            {
                TrySeed(Idx(x, MinZ));
                TrySeed(Idx(x, MaxZ));
            }
            for (int z = MinZ + 1; z < MaxZ; z++)
            {
                TrySeed(Idx(MinX, z));
                TrySeed(Idx(MaxX, z));
            }

            while (head < tail)
            {
                IntVec3 c = CellAt(queue[head++]);
                for (int di = 0; di < 4; di++)
                {
                    IntVec3 nxt = c + Cardinals[di];
                    if (!InGrid(nxt)) continue;
                    int ni = Idx(nxt);
                    if (!outExterior[ni] && !Blocked(kGrid[ni]))
                    {
                        outExterior[ni] = true;
                        queue[tail++] = ni;
                    }
                }
            }
        }

        public List<PocketInfo> FindEnclosedPockets(CellKind[] kGrid, bool[] exterior, int[] outPocketId)
        {
            for (int i = 0; i < Length; i++) outPocketId[i] = -1;
            var pockets = new List<PocketInfo>();
            for (int i = 0; i < Length; i++)
            {
                if (outPocketId[i] != -1 || exterior[i]) continue;
                CellKind k0 = kGrid[i];
                if (k0 != CellKind.Open && k0 != CellKind.FurniturePassable) continue;

                int pid = pockets.Count;
                var pocket = new PocketInfo { Id = pid };
                int head = 0, tail = 0;
                outPocketId[i] = pid;
                queue[tail++] = i;
                while (head < tail)
                {
                    int ci = queue[head++];
                    pocket.Cells.Add(ci);
                    if (kGrid[ci] == CellKind.Open) pocket.OpenCount++;
                    IntVec3 c = CellAt(ci);

                    if (!pocket.BordersEmbrasure)
                    {
                        for (int dx = -1; dx <= 1 && !pocket.BordersEmbrasure; dx++)
                            for (int dz = -1; dz <= 1; dz++)
                            {
                                if (dx == 0 && dz == 0) continue;
                                IntVec3 a = new IntVec3(c.x + dx, 0, c.z + dz);
                                if (InGrid(a) && kGrid[Idx(a)] == CellKind.Embrasure)
                                    pocket.BordersEmbrasure = true;
                            }
                    }

                    for (int di = 0; di < 4; di++)
                    {
                        IntVec3 nxt = c + Cardinals[di];
                        if (!InGrid(nxt)) continue;
                        int ni = Idx(nxt);
                        if (outPocketId[ni] != -1 || exterior[ni]) continue;
                        CellKind nk = kGrid[ni];
                        if (nk == CellKind.Open || nk == CellKind.FurniturePassable)
                        {
                            outPocketId[ni] = pid;
                            queue[tail++] = ni;
                        }
                    }
                }
                pockets.Add(pocket);
            }
            return pockets;
        }

        public bool EmbrasureCellValid(CellKind[] kGrid, IntVec3 c, int[] pocketId, List<PocketInfo> pockets)
        {
            if (!InGrid(c) || kGrid[Idx(c)] != CellKind.Embrasure) return false;
            int solidCount = 0;
            bool[] solidDir = new bool[4];
            bool touchesOpenPocketCardinal = false;
            for (int di = 0; di < 4; di++)
            {
                IntVec3 n = c + Cardinals[di];
                if (!InGrid(n)) { solidCount++; solidDir[di] = true; continue; }
                int ni = Idx(n);
                if (IsBarrier(kGrid[ni])) { solidCount++; solidDir[di] = true; }
                else
                {
                    int pid = pocketId[ni];
                    if (pid >= 0 && pockets[pid].OpenCount >= 1)
                        touchesOpenPocketCardinal = true;
                }
            }
            if (solidCount < 2) return false;
            if (touchesOpenPocketCardinal) return true;

            if (solidCount == 2 && (solidDir[0] != solidDir[2]) && (solidDir[1] != solidDir[3]))
            {
                IntVec3 diag = c;
                for (int di = 0; di < 4; di++) if (solidDir[di]) diag += Cardinals[di];
                if (InGrid(diag))
                {
                    int pid = pocketId[Idx(diag)];
                    if (pid >= 0 && pockets[pid].OpenCount >= 1) return true;
                }
            }
            return false;
        }

        public bool IsStrictExteriorOpen(CellKind[] kGrid, bool[] strictExterior, IntVec3 c, HashSet<IntVec3> doorCells)
        {
            if (!InGrid(c) || !strictExterior[Idx(c)]) return false;
            if (TurretServiceCells.Any(s => s.DistanceToSquared(c) <= 2)) return false;
            if (doorCells.Any(d => d.DistanceToSquared(c) <= 16)) return false;

            bool SolidOrCover(IntVec3 p)
            {
                if (!InGrid(p)) return true;
                CellKind k = kGrid[Idx(p)];
                return IsBarrier(k) || k == CellKind.Barricade || k == CellKind.Turret;
            }
            if ((SolidOrCover(c + IntVec3.North) && SolidOrCover(c + IntVec3.South)) ||
                (SolidOrCover(c + IntVec3.East) && SolidOrCover(c + IntVec3.West)))
                return false;

            curStamp++;
            int start = Idx(c);
            stamp[start] = curStamp;
            dist[start] = 0;
            int head = 0, tail = 0, count = 0;
            queue[tail++] = start;
            while (head < tail && count < 10)
            {
                int ci = queue[head++];
                count++;
                if (dist[ci] >= 4) continue;
                IntVec3 cur = CellAt(ci);
                for (int di = 0; di < 4; di++)
                {
                    IntVec3 nxt = cur + Cardinals[di];
                    if (!InGrid(nxt)) continue;
                    int ni = Idx(nxt);
                    if (stamp[ni] == curStamp || !strictExterior[ni]) continue;
                    if (doorCells.Any(d => d.DistanceToSquared(nxt) <= 4)) continue;
                    stamp[ni] = curStamp;
                    dist[ni] = dist[ci] + 1;
                    queue[tail++] = ni;
                }
            }
            return count >= 10;
        }
    }
}
