using System;
using System.Collections.Generic;
using System.Linq;
using RealisticBases.Core;
using RealisticBases.Planning;
using RimWorld;
using Verse;
using Verse.AI;

namespace RealisticBases.AI
{
    // Emergency defender/worker reactions under heavy siege pressure:
    // 1. Workers rush to repair doors/walls currently under attack (retreating if enemies break in close).
    // 2. Workers place and build temporary interior wall segments behind breaches/damaged doors.
    // 3. Part of the civilian workforce panics and flees the map on breach or overwhelming odds.
    // 4. Desperate defenders/workers can suffer a mental break, grab a grenade, and charge enemies as a suicide bomber.
    public sealed partial class P3GarrisonController
    {
        private List<int> suicideBomberIds = new List<int>();
        private List<int> usedSuicideBreakIds = new List<int>();
        private List<int> fledWorkerIds = new List<int>();
        private List<IntVec3> emergencyWallCells = new List<IntVec3>();
        private int lastEmergencyWallTick = -1;
        private int lastPanicEvalTick = -1;
        private int emergencyWallPlacedCount;

        private void ClearBreachAndPanicState()
        {
            suicideBomberIds.Clear();
            usedSuicideBreakIds.Clear();
            fledWorkerIds.Clear();
            emergencyWallCells.Clear();
            lastEmergencyWallTick = -1;
            lastPanicEvalTick = -1;
            emergencyWallPlacedCount = 0;
        }

        private void ExposeBreachAndPanicData()
        {
            Scribe_Collections.Look(ref suicideBomberIds, "rbSuicideBomberIds", LookMode.Value);
            Scribe_Collections.Look(ref usedSuicideBreakIds, "rbUsedSuicideBreakIds", LookMode.Value);
            Scribe_Collections.Look(ref fledWorkerIds, "rbFledWorkerIds", LookMode.Value);
            Scribe_Collections.Look(ref emergencyWallCells, "rbEmergencyWallCells", LookMode.Value);
            Scribe_Values.Look(ref lastEmergencyWallTick, "rbLastEmergencyWallTick", -1);
            Scribe_Values.Look(ref lastPanicEvalTick, "rbLastPanicEvalTick", -1);
            Scribe_Values.Look(ref emergencyWallPlacedCount, "rbEmergencyWallPlacedCount", 0);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                suicideBomberIds = suicideBomberIds ?? new List<int>();
                usedSuicideBreakIds = usedSuicideBreakIds ?? new List<int>();
                fledWorkerIds = fledWorkerIds ?? new List<int>();
                emergencyWallCells = emergencyWallCells ?? new List<IntVec3>();
            }
        }

        private bool IsSuicideBomber(Pawn pawn) =>
            pawn != null && suicideBomberIds != null && suicideBomberIds.Contains(pawn.thingIDNumber);

        private Job TryGiveBreachRepairOrWallJob(Pawn pawn)
        {
            if (pawn == null || !Controls(pawn) || pawn.Downed || pawn.Dead) return null;
            if (pawn.InMentalState || fledWorkerIds.Contains(pawn.thingIDNumber) || IsSuicideBomber(pawn)) return null;
            if (pawn.WorkTypeIsDisabled(WorkTypeDefOf.Construction)) return null;

            int now = GenTicks.TicksGame;
            List<Pawn> activeEnemies = map.mapPawns.AllPawnsSpawned
                .Where(p => IsActiveHostile(p, requireStanding: true))
                .ToList();

            // 1. Emergency repair of doors/walls under attack (if enemies are not already inside melee reach).
            Building urgentTarget = null;
            int bestScore = int.MaxValue;
            foreach (Building b in map.listerBuildings.allBuildingsNonColonist)
            {
                if (b == null || !b.Spawned || b.Destroyed || b.Faction != faction) continue;
                if (!(b is Building_Door) && b.def != ThingDefOf.Wall && b.def.defName != "CE_Embrasure") continue;
                if (b.HitPoints >= b.MaxHitPoints) continue;
                if (!InsideBounds(b.Position)) continue;

                // Must be near active threat (rifle/breach range) and not already overrun at point-blank range.
                bool enemyNearby = activeEnemies.Any(e => e.Position.InHorDistOf(b.Position, 30f));
                if (!enemyNearby) continue;
                bool enemyInsideOrAdjacent = activeEnemies.Any(e => e.Position.InHorDistOf(b.Position, 2.2f) && compoundRegionCells.Contains(e.Position));
                if (enemyInsideOrAdjacent) continue;

                if (!pawn.CanReserve(b, 1, -1, null, false)) continue;
                if (!pawn.CanReach(b, PathEndMode.Touch, Danger.Some)) continue;

                int score = b.HitPoints * 100 / Math.Max(1, b.MaxHitPoints)
                    + (b is Building_Door ? -20 : 0)
                    + b.Position.DistanceToSquared(pawn.Position) / 8;
                if (score < bestScore)
                {
                    bestScore = score;
                    urgentTarget = b;
                }
            }

            if (urgentTarget != null)
            {
                Job repair = JobMaker.MakeJob(JobDefOf.Repair, urgentTarget);
                repair.expiryInterval = 240;
                repair.checkOverrideOnExpire = true;
                P3Log.Message("WORKER_BREACH_REPAIR", "map=" + map.uniqueID + " pawn=" + pawn.thingIDNumber +
                    " target=" + urgentTarget.def.defName + "@" + urgentTarget.Position +
                    " hp=" + urgentTarget.HitPoints + "/" + urgentTarget.MaxHitPoints);
                return repair;
            }

            // 2. Build/finish temporary interior defensive walls behind breaches or damaged doors.
            if (emergencyWallCells.Count > 0)
            {
                WorkGiver_ConstructFinishFrames finishWorker = DefDatabase<WorkGiverDef>.GetNamedSilentFail("ConstructFinishFrames")?.Worker as WorkGiver_ConstructFinishFrames;
                WorkGiver_ConstructDeliverResourcesToBlueprints deliverWorker = DefDatabase<WorkGiverDef>.GetNamedSilentFail("ConstructDeliverResourcesToBlueprints")?.Worker as WorkGiver_ConstructDeliverResourcesToBlueprints;

                for (int i = emergencyWallCells.Count - 1; i >= 0; i--)
                {
                    IntVec3 cell = emergencyWallCells[i];
                    if (!cell.InBounds(map)) { emergencyWallCells.RemoveAt(i); continue; }
                    if (activeEnemies.Any(e => e.Position.InHorDistOf(cell, 3.2f))) continue;

                    Frame frame = cell.GetFirstThing<Frame>(map);
                    if (frame != null && finishWorker != null && finishWorker.HasJobOnThing(pawn, frame))
                    {
                        Job buildJob = finishWorker.JobOnThing(pawn, frame);
                        if (buildJob != null && pawn.CanReach(frame, PathEndMode.Touch, Danger.Some))
                        {
                            buildJob.expiryInterval = 300;
                            buildJob.checkOverrideOnExpire = true;
                            return buildJob;
                        }
                    }

                    Blueprint_Build bp = cell.GetFirstThing<Blueprint_Build>(map);
                    if (bp != null)
                    {
                        if (deliverWorker != null && deliverWorker.HasJobOnThing(pawn, bp))
                        {
                            Job deliverJob = deliverWorker.JobOnThing(pawn, bp);
                            if (deliverJob != null && pawn.CanReach(bp, PathEndMode.Touch, Danger.Some))
                            {
                                deliverJob.expiryInterval = 300;
                                deliverJob.checkOverrideOnExpire = true;
                                return deliverJob;
                            }
                        }
                        // Fallback for non-player faction: convert staged material + blueprint to a Frame and finish it.
                        if (pawn.CanReach(bp, PathEndMode.Touch, Danger.Some))
                        {
                            ThingDef stuff = bp.stuffToUse;
                            ThingDef defToBuild = bp.def.entityDefToBuild as ThingDef;
                            if (defToBuild != null)
                            {
                                IntVec3 bpPos = bp.Position;
                                Rot4 bpRot = bp.Rotation;
                                bp.Destroy(DestroyMode.Vanish);
                                Frame newFrame = (Frame)ThingMaker.MakeThing(defToBuild.frameDef, stuff);
                                newFrame.SetFaction(faction);
                                GenSpawn.Spawn(newFrame, bpPos, map, bpRot);
                                // Load staged materials into the frame so FinishFrame can immediately build it.
                                List<ThingDefCountClass> needed = newFrame.TotalMaterialCost();
                                if (needed != null && newFrame.resourceContainer != null)
                                {
                                    foreach (ThingDefCountClass req in needed)
                                    {
                                        if (req?.thingDef == null || req.count <= 0) continue;
                                        int remaining = req.count;
                                        // Consume nearby staged stack first if present.
                                        foreach (IntVec3 near in GenRadial.RadialCellsAround(bpPos, 3f, true))
                                        {
                                            if (remaining <= 0 || !near.InBounds(map)) break;
                                            Thing t = near.GetFirstThing(map, req.thingDef);
                                            if (t != null && !t.Destroyed)
                                            {
                                                int take = Math.Min(remaining, t.stackCount);
                                                Thing split = t.SplitOff(take);
                                                if (split.Spawned) split.DeSpawn(DestroyMode.Vanish);
                                                newFrame.resourceContainer.TryAdd(split);
                                                remaining -= take;
                                            }
                                        }
                                        if (remaining > 0)
                                        {
                                            Thing extra = ThingMaker.MakeThing(req.thingDef);
                                            extra.stackCount = remaining;
                                            newFrame.resourceContainer.TryAdd(extra);
                                        }
                                    }
                                }
                                if (finishWorker != null && finishWorker.HasJobOnThing(pawn, newFrame))
                                {
                                    Job buildJob = finishWorker.JobOnThing(pawn, newFrame);
                                    if (buildJob != null)
                                    {
                                        buildJob.expiryInterval = 300;
                                        buildJob.checkOverrideOnExpire = true;
                                        return buildJob;
                                    }
                                }
                                Job directFinish = JobMaker.MakeJob(JobDefOf.FinishFrame, newFrame);
                                directFinish.expiryInterval = 300;
                                return directFinish;
                            }
                        }
                    }
                }
            }

            return null;
        }

        private void UpdateBreachAndPanic(List<Pawn> active, List<Pawn> enemies, bool threat, bool breached)
        {
            if (!threat || active == null || active.Count == 0) return;

            int now = GenTicks.TicksGame;
            List<Pawn> standingEnemies = enemies.Where(e => e != null && e.Spawned && !e.Dead && !e.Downed).ToList();
            if (standingEnemies.Count == 0) return;

            List<Pawn> standingDefenders = active.Where(p => p != null && p.Spawned && !p.Dead && !p.Downed && !IsPatient(p)).ToList();

            // 1. Place temporary fallback wall blueprints behind breached/damaged doors so workers can seal them off.
            bool anyDoorDamaged = map.listerBuildings.allBuildingsNonColonist.Any(b =>
                b != null && b.Spawned && b.Faction == faction && b is Building_Door && b.HitPoints < b.MaxHitPoints * 0.9f);
            if ((breached || anyDoorDamaged || interiorDangerCells.Count > 0) &&
                emergencyWallPlacedCount < 4 &&
                (lastEmergencyWallTick < 0 || now - lastEmergencyWallTick >= 180))
            {
                PlaceEmergencyWallBehindBreach(standingEnemies);
                lastEmergencyWallTick = now;
            }

            // Wake idle wandering workers so they immediately pick up urgent door repair or emergency wall jobs.
            if (anyDoorDamaged || emergencyWallCells.Count > 0)
            {
                foreach (Pawn w in standingDefenders)
                {
                    if (AssignedRole(w) != GarrisonRole.CivilianWorker || w.InMentalState || fledWorkerIds.Contains(w.thingIDNumber))
                        continue;
                    JobDef cur = w.CurJobDef;
                    if (cur == null || cur == JobDefOf.Wait_Wander || cur == JobDefOf.GotoWander || cur == JobDefOf.Wait || cur == JobDefOf.LayDown)
                        w.jobs?.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
                }
            }

            // 2. Evaluate overwhelming pressure / panic triggers every 120 ticks.
            if (lastPanicEvalTick >= 0 && now - lastPanicEvalTick < 120) return;
            lastPanicEvalTick = now;

            bool outnumbered = standingEnemies.Count >= Math.Max(4, (int)Math.Ceiling(standingDefenders.Count * 1.35f));
            bool heavyLosses = defenders.Count >= 4 && standingDefenders.Count <= (int)(defenders.Count * 0.65f);
            bool panicPressure = breached || interiorDangerCells.Count > 0 || outnumbered || heavyLosses;
            if (!panicPressure) return;

            // 3. Part of civilian workers panic and flee the map.
            List<Pawn> workers = standingDefenders
                .Where(p => AssignedRole(p) == GarrisonRole.CivilianWorker && !p.InMentalState
                    && !fledWorkerIds.Contains(p.thingIDNumber) && !IsSuicideBomber(p))
                .OrderBy(p => p.thingIDNumber)
                .ToList();
            if (workers.Count > 0)
            {
                int maxFlee = Math.Max(1, workers.Count / 2);
                int alreadyFled = fledWorkerIds.Count;
                if (alreadyFled < maxFlee)
                {
                    Pawn candidate = workers.FirstOrDefault(w =>
                        w.health.hediffSet.BleedRateTotal > 0f ||
                        interiorDangerCells.Count > 0 ||
                        outnumbered);
                    if (candidate != null && candidate.mindState?.mentalStateHandler != null)
                    {
                        if (candidate.mindState.mentalStateHandler.TryStartMentalState(
                            MentalStateDefOf.PanicFlee, reason: null, forced: true, forceWake: true, transitionSilently: true))
                        {
                            fledWorkerIds.Add(candidate.thingIDNumber);
                            P3Log.Message("WORKER_PANIC_FLEE", "map=" + map.uniqueID + " pawn=" + candidate.thingIDNumber +
                                " enemies=" + standingEnemies.Count + " defenders=" + standingDefenders.Count +
                                " breached=" + breached);
                        }
                    }
                }
            }

            // 4. Desperate mental break: grab a grenade and charge attackers as a suicide bomber (once per pawn, max 2 per siege).
            if ((heavyLosses || (outnumbered && (breached || interiorDangerCells.Count > 0)))
                && usedSuicideBreakIds.Count < 2 && suicideBomberIds.Count < 2)
            {
                Pawn breaker = standingDefenders
                    .Where(p => !IsMedic(p) && !IsPatient(p) && !p.InMentalState
                        && !fledWorkerIds.Contains(p.thingIDNumber) && !IsSuicideBomber(p)
                        && !usedSuicideBreakIds.Contains(p.thingIDNumber)
                        && !p.WorkTagIsDisabled(WorkTags.Violent))
                    .OrderByDescending(p => p.health.hediffSet.BleedRateTotal > 0f ? 2 : 0)
                    .ThenByDescending(p => HasGrenadeThing(p) ? 1 : 0)
                    .ThenBy(p => p.thingIDNumber)
                    .FirstOrDefault();

                if (breaker != null && EnsureSuicideGrenade(breaker))
                {
                    suicideBomberIds.Add(breaker.thingIDNumber);
                    usedSuicideBreakIds.Add(breaker.thingIDNumber);
                    breaker.jobs?.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
                    Pawn nearest = standingEnemies.OrderBy(e => e.Position.DistanceToSquared(breaker.Position)).FirstOrDefault();
                    if (nearest != null)
                    {
                        Job charge = JobMaker.MakeJob(JobDefOf.Goto, nearest);
                        charge.locomotionUrgency = LocomotionUrgency.Sprint;
                        charge.expiryInterval = 90;
                        breaker.jobs?.StartJob(charge, JobCondition.InterruptForced);
                    }
                    P3Log.Message("SUICIDE_BREAK_START", "map=" + map.uniqueID + " pawn=" + breaker.thingIDNumber +
                        " role=" + AssignedRole(breaker) + " enemies=" + standingEnemies.Count +
                        " defenders=" + standingDefenders.Count);
                }
            }
        }

        private void PlaceEmergencyWallBehindBreach(List<Pawn> standingEnemies)
        {
            IntVec3 breachCell = IntVec3.Invalid;
            for (int i = 0; i < perimeterCells.Count; i++)
            {
                if (perimeterLastBreachTicks[i] >= 0)
                {
                    breachCell = perimeterCells[i];
                    break;
                }
            }
            if (!breachCell.IsValid)
            {
                Building damagedDoor = map.listerBuildings.allBuildingsNonColonist
                    .Where(b => b != null && b.Spawned && b.Faction == faction && b is Building_Door && b.HitPoints < b.MaxHitPoints * 0.9f)
                    .OrderBy(b => b.HitPoints)
                    .FirstOrDefault();
                if (damagedDoor != null) breachCell = damagedDoor.Position;
            }
            if (!breachCell.IsValid) return;

            IntVec3 dirToCore = new IntVec3(
                Math.Sign(supportCenter.x - breachCell.x),
                0,
                Math.Sign(supportCenter.z - breachCell.z));
            if (dirToCore == IntVec3.Zero) return;

            ThingDef stuffDef = ThingDefOf.WoodLog;
            if (settlement?.Faction?.def?.techLevel >= TechLevel.Industrial)
                stuffDef = DefDatabase<ThingDef>.GetNamedSilentFail("Steel") ?? ThingDefOf.WoodLog;

            IntVec3[] candidates = new[]
            {
                breachCell + dirToCore,
                breachCell + new IntVec3(dirToCore.x, 0, 0),
                breachCell + new IntVec3(0, 0, dirToCore.z),
                breachCell + dirToCore + dirToCore
            };

            foreach (IntVec3 c in candidates)
            {
                if (!c.InBounds(map) || !InsideBounds(c) || c.InNoBuildEdgeArea(map)) continue;
                if (!c.Standable(map) || c.GetEdifice(map) != null || c.GetFirstThing<Blueprint>(map) != null || c.GetFirstThing<Frame>(map) != null)
                    continue;
                if (c.GetFirstPawn(map) != null) continue;
                if (standingEnemies.Any(e => e.Position.InHorDistOf(c, 3.5f))) continue;
                if (emergencyWallCells.Contains(c)) continue;

                Blueprint_Build bp = GenConstruct.PlaceBlueprintForBuild(ThingDefOf.Wall, c, map, Rot4.North, faction, stuffDef);
                if (bp != null)
                {
                    emergencyWallCells.Add(c);
                    emergencyWallPlacedCount++;

                    // Stage 5 units of wall material nearby if none is close so a worker can finish it quickly.
                    IntVec3 matSpot = c + dirToCore;
                    if (matSpot.InBounds(map) && matSpot.Standable(map) && matSpot.GetEdifice(map) == null)
                    {
                        Thing mat = ThingMaker.MakeThing(stuffDef);
                        mat.stackCount = 5;
                        GenPlace.TryPlaceThing(mat, matSpot, map, ThingPlaceMode.Near);
                        mat.SetForbidden(false, warnOnFail: false);
                    }

                    P3Log.Message("EMERGENCY_WALL_PLACED", "map=" + map.uniqueID + " cell=" + c +
                        " nearBreach=" + breachCell + " stuff=" + stuffDef.defName);
                    break;
                }
            }
        }

        private void TickBreachAndPanic()
        {
            if (suicideBomberIds == null || suicideBomberIds.Count == 0) return;
            if (GenTicks.TicksGame % 10 != 0) return;

            List<Pawn> standingEnemies = map.mapPawns.AllPawnsSpawned
                .Where(p => IsActiveHostile(p, requireStanding: true))
                .ToList();

            for (int i = suicideBomberIds.Count - 1; i >= 0; i--)
            {
                int id = suicideBomberIds[i];
                Pawn bomber = defenders.FirstOrDefault(p => p != null && p.thingIDNumber == id);
                if (bomber == null || !bomber.Spawned)
                {
                    suicideBomberIds.RemoveAt(i);
                    continue;
                }

                if (bomber.Dead || bomber.Downed)
                {
                    if (standingEnemies.Any(e => e.Position.InHorDistOf(bomber.Position, 3.8f)))
                        DetonateSuicideGrenade(bomber);
                    suicideBomberIds.RemoveAt(i);
                    continue;
                }

                Pawn nearest = standingEnemies
                    .OrderBy(e => e.Position.DistanceToSquared(bomber.Position))
                    .FirstOrDefault();
                if (nearest == null) continue;

                if (bomber.Position.InHorDistOf(nearest.Position, 3.2f))
                {
                    DetonateSuicideGrenade(bomber);
                    suicideBomberIds.RemoveAt(i);
                    continue;
                }

                if (bomber.CurJob == null || bomber.CurJob.def != JobDefOf.Goto || bomber.CurJob.targetA.Thing != nearest)
                {
                    Job charge = JobMaker.MakeJob(JobDefOf.Goto, nearest);
                    charge.locomotionUrgency = LocomotionUrgency.Sprint;
                    charge.expiryInterval = 60;
                    bomber.jobs?.StartJob(charge, JobCondition.InterruptForced);
                }
            }
        }

        private void DetonateSuicideGrenade(Pawn bomber)
        {
            if (bomber == null || !bomber.Spawned) return;
            Thing grenade = FindGrenadeThing(bomber);
            if (grenade != null)
            {
                if (grenade.stackCount > 1) grenade.SplitOff(1).Destroy(DestroyMode.Vanish);
                else grenade.Destroy(DestroyMode.Vanish);
            }

            IntVec3 pos = bomber.Position;
            P3Log.Message("SUICIDE_GRENADE_DETONATE", "map=" + map.uniqueID + " pawn=" + bomber.thingIDNumber +
                " cell=" + pos);
            GenExplosion.DoExplosion(
                center: pos,
                map: map,
                radius: 3.8f,
                damType: DamageDefOf.Bomb,
                instigator: bomber,
                damAmount: 42,
                armorPenetration: 0.5f,
                explosionSound: null,
                weapon: grenade?.def,
                projectile: null);
            if (!bomber.Dead)
                bomber.TakeDamage(new DamageInfo(DamageDefOf.Bomb, 80f, 1.0f, -1f, bomber));
        }

        private static bool HasGrenadeThing(Pawn pawn) => FindGrenadeThing(pawn) != null;

        private static Thing FindGrenadeThing(Pawn pawn)
        {
            if (pawn == null) return null;
            if (pawn.equipment?.Primary != null && IsGrenadeDef(pawn.equipment.Primary.def))
                return pawn.equipment.Primary;
            if (pawn.inventory?.innerContainer != null)
            {
                for (int i = 0; i < pawn.inventory.innerContainer.Count; i++)
                {
                    Thing t = pawn.inventory.innerContainer[i];
                    if (t != null && IsGrenadeDef(t.def)) return t;
                }
            }
            return null;
        }

        private static bool IsGrenadeDef(ThingDef def) =>
            def != null && (def.defName.IndexOf("Grenade", StringComparison.OrdinalIgnoreCase) >= 0 || def.defName == "Norbhammar");

        private bool EnsureSuicideGrenade(Pawn pawn)
        {
            if (HasGrenadeThing(pawn)) return true;

            // Check nearby dropped/stocked grenades on base first.
            Thing stocked = ownedThings
                .Concat(operatingStocks)
                .FirstOrDefault(t => t != null && t.Spawned && !t.Destroyed && IsGrenadeDef(t.def));
            if (stocked != null && pawn.inventory?.innerContainer != null)
            {
                Thing taken = stocked.stackCount > 1 ? stocked.SplitOff(1) : stocked;
                if (taken.Spawned) taken.DeSpawn(DestroyMode.Vanish);
                if (pawn.inventory.innerContainer.TryAdd(taken)) return true;
            }

            // Fallback: issue 1 grenade from garrison reserve.
            string[] candidateDefs = new[]
            {
                "Weapon_GrenadeFrag",
                "Weapon_GrenadeHighExplosive",
                "Weapon_GrenadeChargedFrag",
                "CE_Weapon_GrenadeStickBomb",
                "Weapon_GrenadeMolotov"
            };
            foreach (string defName in candidateDefs)
            {
                ThingDef d = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
                if (d == null) continue;
                Thing g = ThingMaker.MakeThing(d);
                g.stackCount = 1;
                if (pawn.inventory?.innerContainer != null && pawn.inventory.innerContainer.TryAdd(g))
                    return true;
            }
            return false;
        }
    }
}
