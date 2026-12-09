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
        private const int MaxChokesPerMap = 2;
        private const int MinMinesPerChoke = 10;
        private const int MaxMinesPerChoke = 20;
        private const int OpenStripMaxMines = 20;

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

            // 5. Place checkerboard minefields:
            //    - If narrow chokepoints exist: mine 1-2 narrow passes in a checkerboard pattern (5-10 mines/traps each).
            //      Never mine wide open areas when chokepoints exist.
            //    - If NO narrow chokepoints exist (flat open map): lay a single alternating 2-row checkerboard strip
            //      ("bottom, top, bottom, top") on the best open approach to the base, scaled by faction tech level.
            ThingDef iedHe = DefDatabase<ThingDef>.GetNamedSilentFail("TrapIED_HighExplosive");
            ThingDef iedInc = DefDatabase<ThingDef>.GetNamedSilentFail("TrapIED_Incendiary");
            ThingDef iedEmp = DefDatabase<ThingDef>.GetNamedSilentFail("TrapIED_EMP");
            ThingDef spikeTrap = DefDatabase<ThingDef>.GetNamedSilentFail("TrapSpike");

            int trapsPlaced = 0;
            int stripTrapsPlaced = 0;
            var placedTrapCells = new List<IntVec3>();
            var placedIedCells = new List<IntVec3>();

            // Prefer the narrowest chokepoints closest to the base.
            if (chokes.Count > 1)
            {
                chokes.Sort((a, b) =>
                {
                    int cmp = a.Count.CompareTo(b.Count);
                    if (cmp != 0) return cmp;
                    IntVec3 ca = a[a.Count / 2], cb = b[b.Count / 2];
                    return distFromBase[ca.z * w + ca.x].CompareTo(distFromBase[cb.z * w + cb.x]);
                });
                if (chokes.Count > MaxChokesPerMap)
                    chokes.RemoveRange(MaxChokesPerMap, chokes.Count - MaxChokesPerMap);
            }

            for (int ci = 0; ci < chokes.Count; ci++)
            {
                List<IntVec3> span = chokes[ci];
                if (span.Count < 2) continue;

                IntVec3 center = span[span.Count / 2];
                int seed = Math.Abs(center.x * 73856093 ^ center.z * 19349663 ^ (int)tech * 83492791);
                int targetCount = MinMinesPerChoke + (seed % (MaxMinesPerChoke - MinMinesPerChoke + 1)); // 5..10 mines per narrow pass
                trapsPlaced += PlaceChokepointCheckerboard(
                    map, faction, tech, w, h, blocked, excluded, span, targetCount,
                    iedHe, iedInc, iedEmp, spikeTrap, placedTrapCells, placedIedCells);
            }

            if (chokes.Count == 0 || trapsPlaced < MinMinesPerChoke)
            {
                stripTrapsPlaced = PlaceOpenApproachCheckerboardStrip(
                    map, faction, tech, w, h, blocked, excluded, factionBuildings,
                    iedHe, iedInc, iedEmp, spikeTrap, placedTrapCells, placedIedCells);
                trapsPlaced += stripTrapsPlaced;
            }

            return $"chokes={chokes.Count}, chokeTraps={trapsPlaced}, openStrip={stripTrapsPlaced}";
        }

        // Lays 5..10 mines/traps in a checkerboard pattern through a narrow chokepoint corridor.
        // Rows advance along the corridor axis (perpendicular to the span), alternating column parity
        // so consecutive rows stagger like a chessboard. IEDs keep >= 4 cells apart to avoid chain blasts.
        private static int PlaceChokepointCheckerboard(
            Map map, Faction faction, TechLevel tech, int w, int h, bool[] blocked, bool[] excluded,
            List<IntVec3> span, int targetCount,
            ThingDef iedHe, ThingDef iedInc, ThingDef iedEmp, ThingDef spikeTrap,
            List<IntVec3> placedTrapCells, List<IntVec3> placedIedCells)
        {
            bool horizontalSpan = span.Count >= 2 && span[0].z == span[1].z;
            int perpDx = horizontalSpan ? 0 : 1;
            int perpDz = horizontalSpan ? 1 : 0;

            int rowStep = tech >= TechLevel.Spacer ? 3 : 2;
            int colStep = tech >= TechLevel.Spacer ? 3 : 2;
            int rowShift = tech >= TechLevel.Spacer ? 1 : 1;
            int placed = 0;

            // Expand outward along the pass from the pinch center: depth 0, +1, -1, ..., +9, -9 so 10-20 mines fit cleanly.
            int[] depthOrder = { 0, 1, -1, 2, -2, 3, -3, 4, -4, 5, -5, 6, -6, 7, -7, 8, -8, 9, -9 };
            for (int di = 0; di < depthOrder.Length && placed < targetCount; di++)
            {
                int rowIndex = depthOrder[di];
                int depth = rowIndex * rowStep;
                int shift = (Math.Abs(rowIndex) & 1) == 1 ? rowShift : 0;

                for (int si = shift; si < span.Count && placed < targetCount; si += colStep)
                {
                    IntVec3 c = new IntVec3(span[si].x + perpDx * depth, 0, span[si].z + perpDz * depth);
                    if (!CanPlaceMineCell(map, w, h, blocked, excluded, c, placedTrapCells)) continue;

                    // Keep pass cells tightly bounded near the narrow corridor (allow +-2 rows beyond the tightest pinch so shorter passes still reach 10-20 mines).
                    if (Math.Abs(rowIndex) > 2 && !IsStillInsideNarrowPass(w, h, blocked, c, horizontalSpan)) continue;

                    ThingDef trapDef = SelectMineDef(tech, placed, c, iedHe, iedInc, iedEmp, spikeTrap, placedIedCells);
                    if (trapDef == null) continue;
                    if (SpawnMine(map, faction, tech, trapDef, c, placedTrapCells, placedIedCells))
                        placed++;
                }
            }
            return placed;
        }

        // Fallback when the map has NO narrow chokepoints: lays a single alternating 2-row checkerboard strip
        // ("bottom, top, bottom, top") across the widest open approach outside the base perimeter.
        private static int PlaceOpenApproachCheckerboardStrip(
            Map map, Faction faction, TechLevel tech, int w, int h, bool[] blocked, bool[] excluded,
            List<IntVec3> factionBuildings,
            ThingDef iedHe, ThingDef iedInc, ThingDef iedEmp, ThingDef spikeTrap,
            List<IntVec3> placedTrapCells, List<IntVec3> placedIedCells)
        {
            if (factionBuildings.Count == 0) return 0;

            int minX = factionBuildings.Min(b => b.x);
            int maxX = factionBuildings.Max(b => b.x);
            int minZ = factionBuildings.Min(b => b.z);
            int maxZ = factionBuildings.Max(b => b.z);

            int colStep = tech >= TechLevel.Spacer ? 3 : 2;
            int rowGap = tech >= TechLevel.Spacer ? 3 : 2;
            int standOff = BaseBuffer + 2;

            // Evaluate the 4 cardinal sides (North, South, East, West) and pick the side with the cleanest open strip.
            var candidates = new[]
            {
                // (startX, startZ, alongDx, alongDz, outDx, outDz, length)
                (x: minX, z: maxZ + standOff, adx: 1, adz: 0, odx: 0, odz: 1, len: maxX - minX + 1), // North
                (x: minX, z: minZ - standOff, adx: 1, adz: 0, odx: 0, odz: -1, len: maxX - minX + 1), // South
                (x: maxX + standOff, z: minZ, adx: 0, adz: 1, odx: 1, odz: 0, len: maxZ - minZ + 1), // East
                (x: minX - standOff, z: minZ, adx: 0, adz: 1, odx: -1, odz: 0, len: maxZ - minZ + 1), // West
            };

            List<IntVec3> bestStrip = null;
            for (int ci = 0; ci < candidates.Length; ci++)
            {
                var cand = candidates[ci];
                int maxSteps = Math.Min(cand.len, OpenStripMaxMines * colStep);
                // Center the strip along the side of the base.
                int startOffset = Math.Max(0, (cand.len - maxSteps) / 2);
                var strip = new List<IntVec3>();
                int slot = 0;
                for (int s = startOffset; s < startOffset + maxSteps && strip.Count < OpenStripMaxMines; s += colStep)
                {
                    // Alternating bottom (0) / top (rowGap) checkerboard wave: 0, rowGap, 0, rowGap, ...
                    int depth = (slot & 1) == 0 ? 0 : rowGap;
                    slot++;
                    int cx = cand.x + cand.adx * s + cand.odx * depth;
                    int cz = cand.z + cand.adz * s + cand.odz * depth;
                    IntVec3 c = new IntVec3(cx, 0, cz);
                    if (CanPlaceMineCell(map, w, h, blocked, excluded, c, placedTrapCells))
                        strip.Add(c);
                }
                if (strip.Count >= 4 && (bestStrip == null || strip.Count > bestStrip.Count))
                    bestStrip = strip;
            }

            if (bestStrip == null) return 0;

            int placed = 0;
            for (int i = 0; i < bestStrip.Count; i++)
            {
                IntVec3 c = bestStrip[i];
                ThingDef trapDef = SelectMineDef(tech, placed, c, iedHe, iedInc, iedEmp, spikeTrap, placedIedCells);
                if (trapDef == null) continue;
                if (SpawnMine(map, faction, tech, trapDef, c, placedTrapCells, placedIedCells))
                    placed++;
            }
            return placed;
        }

        private static bool IsStillInsideNarrowPass(int w, int h, bool[] blocked, IntVec3 c, bool horizontalSpan)
        {
            int dx = horizontalSpan ? 1 : 0;
            int dz = horizontalSpan ? 0 : 1;
            bool hitNeg = false, hitPos = false;
            for (int s = 1; s <= 5; s++)
            {
                int nx = c.x - dx * s, nz = c.z - dz * s;
                if ((uint)nx >= (uint)w || (uint)nz >= (uint)h) break;
                if (blocked[nz * w + nx]) { hitNeg = true; break; }
            }
            for (int s = 1; s <= 5; s++)
            {
                int nx = c.x + dx * s, nz = c.z + dz * s;
                if ((uint)nx >= (uint)w || (uint)nz >= (uint)h) break;
                if (blocked[nz * w + nx]) { hitPos = true; break; }
            }
            return hitNeg && hitPos;
        }

        private static bool CanPlaceMineCell(Map map, int w, int h, bool[] blocked, bool[] excluded, IntVec3 c, List<IntVec3> placedTrapCells)
        {
            if ((uint)c.x >= (uint)w || (uint)c.z >= (uint)h) return false;
            int idx = c.z * w + c.x;
            if (blocked[idx] || excluded[idx]) return false;
            if (!c.InBounds(map) || !c.Standable(map) || c.GetEdifice(map) != null || c.GetTerrain(map).IsWater) return false;
            if (placedTrapCells.Contains(c)) return false;
            return true;
        }

        private static ThingDef SelectMineDef(
            TechLevel tech, int index, IntVec3 cell,
            ThingDef iedHe, ThingDef iedInc, ThingDef iedEmp, ThingDef spikeTrap,
            List<IntVec3> placedIedCells)
        {
            if (tech < TechLevel.Industrial)
                return spikeTrap;

            // Keep IEDs >= 4 cells apart (distSq >= 16) to avoid chain detonation; fill intermediate Industrial checkerboard slots with TrapSpike.
            bool iedSafe = !placedIedCells.Any(p => p.DistanceToSquared(cell) < 16);
            if (tech == TechLevel.Industrial)
            {
                if (!iedSafe) return spikeTrap;
                if (index % 3 == 2 && iedInc != null) return iedInc;
                return iedHe ?? spikeTrap;
            }

            // Spacer / Ultra: prefer high-tech IEDs (HE, EMP, Incendiary) spaced in a clean checkerboard (distSq >= 10 -> >= 3.16 cells).
            if (placedIedCells.Any(p => p.DistanceToSquared(cell) < 10)) return null;
            if (index % 4 == 3 && iedEmp != null) return iedEmp;
            if (index % 4 == 2 && iedInc != null) return iedInc;
            return iedHe ?? spikeTrap;
        }

        private static bool SpawnMine(
            Map map, Faction faction, TechLevel tech, ThingDef trapDef, IntVec3 c,
            List<IntVec3> placedTrapCells, List<IntVec3> placedIedCells)
        {
            ThingDef tStuff = trapDef.MadeFromStuff ? PickTrapStuff(trapDef, tech) : null;
            if (trapDef.MadeFromStuff && tStuff == null) return false;
            Thing trap = ThingMaker.MakeThing(trapDef, tStuff);
            trap.SetFaction(faction);
            GenSpawn.Spawn(trap, c, map, Rot4.North);
            placedTrapCells.Add(c);
            if (trapDef.defName.IndexOf("IED", StringComparison.OrdinalIgnoreCase) >= 0)
                placedIedCells.Add(c);
            return true;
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
