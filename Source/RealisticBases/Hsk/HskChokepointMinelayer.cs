using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace RealisticBasesHSK
{
    // Iteration 4: Map-wide BFS chokepoint detector & sparse mine/trap ambushes on narrow mountain passes,
    // canyons, and river crossings outside the settlement compound.
    // MUST run LAST in HskPostSpawnUpgrades.Apply so distant traps never bloat FortGrid or walkway paving.
    internal static class HskChokepointMinelayer
    {
        private const int EdgeBuffer = 12;
        private const int BaseBuffer = 10;
        private const int MaxChokesPerMap = 6;

        public static string Apply(Map map, Faction faction, TechLevel tech)
        {
            if (map == null || faction == null) return string.Empty;

            int w = map.Size.x;
            int h = map.Size.z;
            int len = w * h;
            if (len <= 0) return string.Empty;

            bool[] blocked = new bool[len];
            bool[] slowWater = new bool[len];
            bool[] excluded = new bool[len];
            int[] wallDist = new int[len];

            var factionBuildings = new List<IntVec3>();
            for (int z = 0; z < h; z++)
            {
                for (int x = 0; x < w; x++)
                {
                    int idx = z * w + x;
                    IntVec3 c = new IntVec3(x, 0, z);
                    if (x < EdgeBuffer || x >= w - EdgeBuffer || z < EdgeBuffer || z >= h - EdgeBuffer)
                        excluded[idx] = true;

                    TerrainDef terr = c.GetTerrain(map);
                    if (terr == null || terr.passability == Traversability.Impassable)
                    {
                        blocked[idx] = true;
                        continue;
                    }
                    if (terr.IsWater || terr.pathCost >= 25)
                        slowWater[idx] = true;

                    Building ed = c.GetEdifice(map);
                    if (ed != null)
                    {
                        if (ed.Faction == faction)
                        {
                            factionBuildings.Add(c);
                            if (!(ed is Building_Door))
                                blocked[idx] = true;
                        }
                        else if (ed.def.passability == Traversability.Impassable || ed.def.mineable)
                        {
                            blocked[idx] = true;
                        }
                    }

                    if (map.zoneManager?.ZoneAt(c) is Zone_Growing)
                        excluded[idx] = true;
                }
            }

            if (factionBuildings.Count < 8) return "chokes=0, chokeTraps=0";

            // Mark BaseBuffer around all settlement buildings so IED blasts never hit own walls/turrets/pawns.
            for (int i = 0; i < factionBuildings.Count; i++)
            {
                IntVec3 b = factionBuildings[i];
                int minX = Math.Max(0, b.x - BaseBuffer), maxX = Math.Min(w - 1, b.x + BaseBuffer);
                int minZ = Math.Max(0, b.z - BaseBuffer), maxZ = Math.Min(h - 1, b.z + BaseBuffer);
                for (int z = minZ; z <= maxZ; z++)
                {
                    int row = z * w;
                    for (int x = minX; x <= maxX; x++)
                    {
                        if ((x - b.x) * (x - b.x) + (z - b.z) * (z - b.z) <= BaseBuffer * BaseBuffer)
                            excluded[row + x] = true;
                    }
                }
            }

            // 1. 4-way Distance Transform from blocked terrain/rocks.
            int[] queue = new int[len];
            int head = 0, tail = 0;
            for (int i = 0; i < len; i++)
            {
                if (blocked[i])
                {
                    wallDist[i] = 0;
                    queue[tail++] = i;
                }
                else
                {
                    wallDist[i] = int.MaxValue;
                }
            }

            int[] dx4 = { 1, -1, 0, 0 };
            int[] dz4 = { 0, 0, 1, -1 };
            while (head < tail)
            {
                int cur = queue[head++];
                int cx = cur % w, cz = cur / w;
                int nd = wallDist[cur] + 1;
                for (int d = 0; d < 4; d++)
                {
                    int nx = cx + dx4[d], nz = cz + dz4[d];
                    if ((uint)nx >= (uint)w || (uint)nz >= (uint)h) continue;
                    int nidx = nz * w + nx;
                    if (nd < wallDist[nidx])
                    {
                        wallDist[nidx] = nd;
                        queue[tail++] = nidx;
                    }
                }
            }

            // 2. BFS from base perimeter outward to map edges to map natural approach corridors.
            int[] distFromBase = new int[len];
            for (int i = 0; i < len; i++) distFromBase[i] = int.MaxValue;
            head = 0;
            tail = 0;
            for (int i = 0; i < factionBuildings.Count; i++)
            {
                IntVec3 b = factionBuildings[i];
                for (int d = 0; d < 4; d++)
                {
                    int nx = b.x + dx4[d], nz = b.z + dz4[d];
                    if ((uint)nx >= (uint)w || (uint)nz >= (uint)h) continue;
                    int nidx = nz * w + nx;
                    if (!blocked[nidx] && distFromBase[nidx] == int.MaxValue)
                    {
                        distFromBase[nidx] = 0;
                        queue[tail++] = nidx;
                    }
                }
            }
            while (head < tail)
            {
                int cur = queue[head++];
                int cx = cur % w, cz = cur / w;
                int nd = distFromBase[cur] + 1;
                for (int d = 0; d < 4; d++)
                {
                    int nx = cx + dx4[d], nz = cz + dz4[d];
                    if ((uint)nx >= (uint)w || (uint)nz >= (uint)h) continue;
                    int nidx = nz * w + nx;
                    if (blocked[nidx] || distFromBase[nidx] != int.MaxValue) continue;
                    distFromBase[nidx] = nd;
                    queue[tail++] = nidx;
                }
            }

            // 3. Trace 24+ edge approach corridors back to the base via steepest descent on distFromBase.
            bool[] onCorridor = new bool[len];
            var anchors = new List<IntVec3>();
            int step = Math.Min(16, Math.Max(8, Math.Min(w, h) / 10));
            for (int x = EdgeBuffer; x < w - EdgeBuffer; x += step)
            {
                anchors.Add(new IntVec3(x, 0, EdgeBuffer));
                anchors.Add(new IntVec3(x, 0, h - 1 - EdgeBuffer));
            }
            for (int z = EdgeBuffer; z < h - EdgeBuffer; z += step)
            {
                anchors.Add(new IntVec3(EdgeBuffer, 0, z));
                anchors.Add(new IntVec3(w - 1 - EdgeBuffer, 0, z));
            }

            int maxTrace = w + h;
            for (int a = 0; a < anchors.Count; a++)
            {
                int cur = anchors[a].z * w + anchors[a].x;
                if (blocked[cur] || distFromBase[cur] == int.MaxValue) continue;
                for (int iter = 0; iter < maxTrace; iter++)
                {
                    onCorridor[cur] = true;
                    if (distFromBase[cur] == 0) break;
                    int cx = cur % w, cz = cur / w;
                    int bestNext = -1;
                    int bestD = distFromBase[cur];
                    for (int d = 0; d < 4; d++)
                    {
                        int nx = cx + dx4[d], nz = cz + dz4[d];
                        if ((uint)nx >= (uint)w || (uint)nz >= (uint)h) continue;
                        int nidx = nz * w + nx;
                        if (!blocked[nidx] && distFromBase[nidx] < bestD)
                        {
                            bestD = distFromBase[nidx];
                            bestNext = nidx;
                        }
                    }
                    if (bestNext < 0) break;
                    cur = bestNext;
                }
            }

            // 4. Identify true narrow chokepoints along corridors (span 2..6 between blocked cells, verified by local detour BFS).
            var chokes = new List<List<IntVec3>>();
            var chokeCenters = new List<IntVec3>();
            for (int z = EdgeBuffer; z < h - EdgeBuffer; z++)
            {
                for (int x = EdgeBuffer; x < w - EdgeBuffer; x++)
                {
                    int idx = z * w + x;
                    if (!onCorridor[idx] || excluded[idx] || blocked[idx]) continue;
                    bool isPinch = wallDist[idx] <= 3;
                    if (!isPinch && !slowWater[idx]) continue;

                    IntVec3 c = new IntVec3(x, 0, z);
                    if (chokeCenters.Any(cc => cc.DistanceToSquared(c) < 14 * 14)) continue;

                    if (TryExtractChokeSpan(w, h, blocked, excluded, c, out List<IntVec3> span))
                    {
                        if (VerifyLocalDetour(w, h, blocked, span, c))
                        {
                            chokes.Add(span);
                            chokeCenters.Add(c);
                            if (chokes.Count >= MaxChokesPerMap) break;
                        }
                    }
                }
                if (chokes.Count >= MaxChokesPerMap) break;
            }

            // 5. Place sparse staggered mines/traps + flank barbed wire/cheval-de-frise without ever sealing the pass.
            ThingDef iedHe = DefDatabase<ThingDef>.GetNamedSilentFail("TrapIED_HighExplosive");
            ThingDef iedEmp = DefDatabase<ThingDef>.GetNamedSilentFail("TrapIED_EMP");
            ThingDef spikeTrap = DefDatabase<ThingDef>.GetNamedSilentFail("TrapSpike");
            ThingDef wireDef = tech >= TechLevel.Industrial
                ? (DefDatabase<ThingDef>.GetNamedSilentFail("CE_BarbedWire") ?? DefDatabase<ThingDef>.GetNamedSilentFail("chevalDeFrise"))
                : (DefDatabase<ThingDef>.GetNamedSilentFail("chevalDeFrise") ?? DefDatabase<ThingDef>.GetNamedSilentFail("CE_BarbedWire"));

            int trapsPlaced = 0;
            var placedTrapCells = new List<IntVec3>();
            int minDistSq = tech >= TechLevel.Industrial ? 25 : 9; // 5 cells between IEDs prevents chain detonation!

            for (int ci = 0; ci < chokes.Count; ci++)
            {
                List<IntVec3> span = chokes[ci];
                if (span.Count < 2) continue;

                // Always leave at least 1 clear lane cell untouched so map-edge reachability stays 100% open.
                int centerIdx = span.Count / 2;
                for (int si = 0; si < span.Count; si++)
                {
                    IntVec3 c = span[si];
                    if (excluded[c.z * w + c.x] || !c.InBounds(map) || !c.Standable(map) || c.GetEdifice(map) != null || c.GetTerrain(map).IsWater)
                        continue;

                    // Flank obstacles on edge cells of wider spans (>= 4), checking full OccupiedRect (chevalDeFrise is 2x1).
                    if (span.Count >= 4 && (si == 0 || si == span.Count - 1) && wireDef != null
                        && CanPlaceMultiCellObstacle(map, c, Rot4.North, wireDef, excluded, placedTrapCells))
                    {
                        ThingDef wStuff = wireDef.MadeFromStuff ? PickObstacleStuff(wireDef, tech) : null;
                        if (!wireDef.MadeFromStuff || wStuff != null)
                        {
                            Thing wire = ThingMaker.MakeThing(wireDef, wStuff);
                            wire.SetFaction(faction);
                            GenSpawn.Spawn(wire, c, map, Rot4.North);
                            trapsPlaced++;
                            continue;
                        }
                    }

                    // Skip center cell on narrow 2-cell passes so there is always a gap, or stagger along corridor.
                    if (span.Count == 2 && si != centerIdx) continue;
                    if (placedTrapCells.Any(pt => pt.DistanceToSquared(c) < minDistSq)) continue;

                    ThingDef trapDef = tech >= TechLevel.Industrial
                        ? ((ci + si) % 4 == 3 && iedEmp != null ? iedEmp : (iedHe ?? spikeTrap))
                        : spikeTrap;
                    if (trapDef == null) continue;

                    ThingDef tStuff = trapDef.MadeFromStuff ? PickTrapStuff(trapDef, tech) : null;
                    if (trapDef.MadeFromStuff && tStuff == null) continue;
                    Thing trap = ThingMaker.MakeThing(trapDef, tStuff);
                    trap.SetFaction(faction);
                    GenSpawn.Spawn(trap, c, map, Rot4.North);
                    placedTrapCells.Add(c);
                    trapsPlaced++;
                }
            }

            return $"chokes={chokes.Count}, chokeTraps={trapsPlaced}";
        }

        private static bool TryExtractChokeSpan(int w, int h, bool[] blocked, bool[] excluded, IntVec3 c, out List<IntVec3> bestSpan)
        {
            bestSpan = null;
            int[] dxDirs = { 1, 0 };
            int[] dzDirs = { 0, 1 };

            int bestLen = int.MaxValue;
            for (int axis = 0; axis < 2; axis++)
            {
                int dx = dxDirs[axis], dz = dzDirs[axis];
                var span = new List<IntVec3> { c };
                bool hitNeg = false, hitPos = false;

                for (int s = 1; s <= 4; s++)
                {
                    int nx = c.x - dx * s, nz = c.z - dz * s;
                    if ((uint)nx >= (uint)w || (uint)nz >= (uint)h) break;
                    int idx = nz * w + nx;
                    if (blocked[idx]) { hitNeg = true; break; }
                    if (excluded[idx]) break;
                    span.Insert(0, new IntVec3(nx, 0, nz));
                }
                for (int s = 1; s <= 4; s++)
                {
                    int nx = c.x + dx * s, nz = c.z + dz * s;
                    if ((uint)nx >= (uint)w || (uint)nz >= (uint)h) break;
                    int idx = nz * w + nx;
                    if (blocked[idx]) { hitPos = true; break; }
                    if (excluded[idx]) break;
                    span.Add(new IntVec3(nx, 0, nz));
                }

                if (hitNeg && hitPos && span.Count >= 2 && span.Count <= 6 && span.Count < bestLen)
                {
                    bestLen = span.Count;
                    bestSpan = span;
                }
            }
            return bestSpan != null;
        }

        // Confirms via bounded local BFS (radius 14) that blocking the choke span forces a significant detour (not an isolated boulder).
        private static bool VerifyLocalDetour(int w, int h, bool[] blocked, List<IntVec3> span, IntVec3 center)
        {
            // Determine perpendicular side A and side B cells across the span.
            bool horizontalSpan = span.Count >= 2 && span[0].z == span[1].z;
            IntVec3 sideA = horizontalSpan ? center + IntVec3.North : center + IntVec3.East;
            IntVec3 sideB = horizontalSpan ? center + IntVec3.South : center + IntVec3.West;
            if ((uint)sideA.x >= (uint)w || (uint)sideA.z >= (uint)h || (uint)sideB.x >= (uint)w || (uint)sideB.z >= (uint)h)
                return false;
            if (blocked[sideA.z * w + sideA.x] || blocked[sideB.z * w + sideB.x])
                return false;

            var spanSet = new HashSet<int>();
            for (int i = 0; i < span.Count; i++)
                spanSet.Add(span[i].z * w + span[i].x);

            const int rad = 14;
            int minX = Math.Max(0, center.x - rad), maxX = Math.Min(w - 1, center.x + rad);
            int minZ = Math.Max(0, center.z - rad), maxZ = Math.Min(h - 1, center.z + rad);

            var visited = new Dictionary<int, int>();
            var q = new Queue<int>();
            int start = sideA.z * w + sideA.x;
            int goal = sideB.z * w + sideB.x;
            visited[start] = 0;
            q.Enqueue(start);

            int[] dx4 = { 1, -1, 0, 0 };
            int[] dz4 = { 0, 0, 1, -1 };
            while (q.Count > 0 && visited.Count < 800)
            {
                int cur = q.Dequeue();
                int d = visited[cur];
                if (cur == goal)
                    return d >= 14; // Detour must be >= 14 cells around the pinch!

                int cx = cur % w, cz = cur / w;
                for (int dir = 0; dir < 4; dir++)
                {
                    int nx = cx + dx4[dir], nz = cz + dz4[dir];
                    if (nx < minX || nx > maxX || nz < minZ || nz > maxZ) continue;
                    int nidx = nz * w + nx;
                    if (blocked[nidx] || spanSet.Contains(nidx) || visited.ContainsKey(nidx)) continue;
                    visited[nidx] = d + 1;
                    q.Enqueue(nidx);
                }
            }
            return visited.Count < 800; // Disconnected locally inside radius 14 -> true mountain pass!
        }

        private static bool CanPlaceMultiCellObstacle(Map map, IntVec3 pos, Rot4 rot, ThingDef def, bool[] excluded, List<IntVec3> placedTraps)
        {
            int w = map.Size.x;
            foreach (IntVec3 c in GenAdj.OccupiedRect(pos, rot, def.size))
            {
                if (!c.InBounds(map) || excluded[c.z * w + c.x] || !c.Standable(map) || c.GetEdifice(map) != null || c.GetTerrain(map).IsWater)
                    return false;
                if (placedTraps.Contains(c)) return false;
            }
            return true;
        }

        private static ThingDef PickTrapStuff(ThingDef def, TechLevel tech)
        {
            if (def == null || !def.MadeFromStuff) return null;
            List<ThingDef> allowed = GenStuff.AllowedStuffsFor(def).ToList();
            var wanted = tech >= TechLevel.Industrial
                ? new[] { "Steel", "CastIron", "BlocksGranite", "WoodLog" }
                : new[] { "CastIron", "WoodLog", "BlocksGranite" };
            foreach (string name in wanted)
            {
                ThingDef s = allowed.FirstOrDefault(a => a.defName == name);
                if (s != null) return s;
            }
            return GenStuff.DefaultStuffFor(def) ?? allowed.FirstOrDefault();
        }

        private static ThingDef PickObstacleStuff(ThingDef def, TechLevel tech)
        {
            if (def == null || !def.MadeFromStuff) return null;
            List<ThingDef> allowed = GenStuff.AllowedStuffsFor(def).ToList();
            var wanted = tech >= TechLevel.Industrial
                ? new[] { "Steel", "CastIron", "WoodLog" }
                : new[] { "WoodLog", "CastIron", "Steel" };
            foreach (string name in wanted)
            {
                ThingDef s = allowed.FirstOrDefault(a => a.defName == name);
                if (s != null) return s;
            }
            return GenStuff.DefaultStuffFor(def) ?? allowed.FirstOrDefault();
        }
    }
}
