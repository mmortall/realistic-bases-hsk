using System;
using System.Collections.Generic;
using System.Linq;
using RealisticBases.Api;
using RealisticBases.Core;
using RealisticBases.Planning;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RealisticBases.AI
{
    public sealed class LordJob_P3Garrison : LordJob
    {
        private int settlementId = -1;

        public LordJob_P3Garrison()
        {
        }

        public LordJob_P3Garrison(int settlementId)
        {
            this.settlementId = settlementId;
        }

        public override StateGraph CreateGraph()
        {
            StateGraph graph = new StateGraph();
            graph.StartingToil = new LordToil_P3Garrison(settlementId);
            return graph;
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref settlementId, "settlementId", -1);
        }
    }

    public sealed class LordToil_P3Garrison : LordToil
    {
        private readonly int settlementId;

        public LordToil_P3Garrison(int settlementId)
        {
            this.settlementId = settlementId;
        }

        public override IntVec3 FlagLoc => Map?.GetComponent<P3GarrisonController>()?.SupportCenter ?? IntVec3.Invalid;

        public override void UpdateAllDuties()
        {
            Map?.GetComponent<P3GarrisonController>()?.RefreshAndApply(lord, true);
        }

        public override void LordToilTick()
        {
            if ((GenTicks.TicksGame + settlementId) % 120 == 0)
                Map?.GetComponent<P3GarrisonController>()?.RefreshAndApply(lord, false);
        }

        public override void Notify_PawnLost(Pawn victim, PawnLostCondition cond)
        {
            Map?.GetComponent<P3GarrisonController>()?.RefreshAndApply(lord, true);
        }
    }

    public sealed class JobGiver_P3DefendPost : JobGiver_AIDefendPoint
    {
        protected override Job TryGiveJob(Pawn pawn)
        {
            P3GarrisonController controller = pawn.Map?.GetComponent<P3GarrisonController>();
            return controller?.InteriorConceded == true
                ? controller.TryGiveHoldJob(pawn)
                : base.TryGiveJob(pawn);
        }

        protected override bool ExtraTargetValidator(Pawn pawn, Thing target)
        {
            P3GarrisonController controller = pawn.Map?.GetComponent<P3GarrisonController>();
            return base.ExtraTargetValidator(pawn, target) && controller != null && controller.TargetAllowed(pawn, target);
        }

        protected override bool TryFindShootingPosition(Pawn pawn, out IntVec3 dest, Verb verbToUse = null)
        {
            P3GarrisonController controller = pawn.Map?.GetComponent<P3GarrisonController>();
            if (controller?.P3InteriorResponder(pawn) == true)
            {
                Thing target = pawn.mindState.enemyTarget;
                Verb verb = target == null ? null : verbToUse ?? pawn.TryGetAttackVerb(target, !pawn.IsColonist);
                dest = IntVec3.Invalid;
                if (verb == null || !controller.TargetAllowed(pawn, target)) return false;
                // Interior responders need a firing position near the intruder, not near their fallback post.
                return CastPositionFinder.TryFindCastPosition(new CastPositionRequest
                {
                    caster = pawn,
                    target = target,
                    verb = verb,
                    maxRangeFromCaster = 48f,
                    maxRangeFromTarget = verb.EffectiveRange,
                    wantCoverFromTarget = verb.EffectiveRange > 7f,
                    validator = controller.InsideBounds
                }, out dest) && controller.RouteAllowed(pawn, dest, 96);
            }
            return base.TryFindShootingPosition(pawn, out dest, verbToUse) &&
                controller != null && controller.RouteAllowed(pawn, dest, 48);
        }

        protected override Job MeleeAttackJob(Pawn pawn, Thing enemyTarget)
        {
            P3GarrisonController controller = pawn.Map?.GetComponent<P3GarrisonController>();
            int routeLimit = controller?.P3InteriorResponder(pawn) == true ? 64 : 24;
            return controller != null && controller.RouteAllowed(pawn, enemyTarget.Position, routeLimit)
                ? base.MeleeAttackJob(pawn, enemyTarget)
                : null;
        }
    }

    public sealed class JobGiver_P3ManMortar : ThinkNode_JobGiver
    {
        protected override Job TryGiveJob(Pawn pawn) => pawn.Map?.GetComponent<P3GarrisonController>()?.TryGiveMortarJob(pawn);
    }

    public sealed class JobGiver_P3Support : ThinkNode_JobGiver
    {
        protected override Job TryGiveJob(Pawn pawn) => pawn.Map?.GetComponent<P3GarrisonController>()?.TryGiveSupportJob(pawn);
    }

    // Idle wander for defenders without a post: near the pawn's own bed, or
    // the support centre when it has none, and never outside the defended bounds.
    public sealed class JobGiver_P5BOffDutyWander : JobGiver_Wander
    {
        public JobGiver_P5BOffDutyWander()
        {
            wanderRadius = 6f;
            ticksBetweenWandersRange = new IntRange(300, 900);
            wanderDestValidator = (pawn, cell, root) =>
                pawn.Map?.GetComponent<P3GarrisonController>()?.OffDutyCellAllowed(cell) ?? false;
        }

        protected override IntVec3 GetWanderRoot(Pawn pawn) =>
            pawn.Map?.GetComponent<P3GarrisonController>()?.OffDutyRoot(pawn) ?? pawn.Position;
    }

    public sealed class JobGiver_P3HoldAssignedPost : ThinkNode_JobGiver
    {
        protected override Job TryGiveJob(Pawn pawn) => pawn.Map?.GetComponent<P3GarrisonController>()?.TryGiveHoldJob(pawn);
    }

    public sealed partial class P3GarrisonController : MapComponent
    {
        private MapParent settlement;
        private Faction faction;
        private Thing mortar;
        private List<Thing> mortars = new List<Thing>();
        private List<string> mortarPostIds = new List<string>();
        private List<Pawn> defenders = new List<Pawn>();
        private List<Thing> ownedThings = new List<Thing>();
        private List<Thing> operatingStocks = new List<Thing>();
        private readonly P3ServiceRetry serviceRetry = new P3ServiceRetry();
        private readonly HashSet<IntVec3> interiorDangerCells = new HashSet<IntVec3>();
        private readonly List<(Pawn Pawn, float Range)> withdrawalThreats = new List<(Pawn, float)>();
        internal bool InteriorConceded => interiorConceded;
        private List<string> postIds = new List<string>();
        private List<string> postSectors = new List<string>();
        private List<IntVec3> postCells = new List<IntVec3>();
        private List<IntVec3> postAccessGates = new List<IntVec3>();
        private List<int> postFlags = new List<int>();
        private List<IntVec3> gateCells = new List<IntVec3>();
        private List<IntVec3> perimeterCells = new List<IntVec3>();
        private List<string> perimeterSectors = new List<string>();
        private List<int> perimeterRegions = new List<int>();
        private List<bool> perimeterGates = new List<bool>();
        private List<int> perimeterHitPoints = new List<int>();
        private List<int> perimeterLastHitTicks = new List<int>();
        private List<int> perimeterLastHitDamage = new List<int>();
        private List<int> perimeterLastBreachTicks = new List<int>();
        private List<IntVec3> defendedCells = new List<IntVec3>();
        private List<IntVec3> interiorCells = new List<IntVec3>();
        private List<IntVec3> fieldRegionCells = new List<IntVec3>();
        private List<IntVec3> compoundRegionCells = new List<IntVec3>();
        private List<string> fieldFallbackPostIds = new List<string>();
        private IntVec3 supportCenter = IntVec3.Invalid;
        private IntVec3 innerFallback = IntVec3.Invalid;
        private IntVec3 boundsMin = IntVec3.Invalid;
        private int boundsWidth;
        private int boundsHeight;
        private string planDigest;
        private string profileId;
        private int initialHe;
        private int initialIncendiary;
        private int initialBarrels;
        private int routineSupportWorkers = 1;
        private List<int> assignedPawnIds = new List<int>();
        private List<int> medicPawnIds = new List<int>();
        private List<int> workerPawnIds = new List<int>();
        private List<int> patientPawnIds = new List<int>();
        private List<string> assignedPostIds = new List<string>();
        private List<IntVec3> assignedDestinations = new List<IntVec3>();
        private List<int> assignedRoles = new List<int>();
        private List<int> assignedTicks = new List<int>();
        private GarrisonState currentState;
        private string currentSector = "north";
        // Assault latch and the attacked side waiting out its dwell.
        private int lastAssaultTick = int.MinValue;
        private string lastAssaultTrigger = string.Empty;
        private string sectorCandidate = string.Empty;
        private int sectorCandidateSince;
        private int currentThreatSeverity;
        private int lastAuditTick = -1;
        private int reassignmentCount;
        private int invalidPostRecoveries;
        private bool incendiarySafe;
        private bool fieldEverPenetrated;
        private bool compoundEverPenetrated;
        private bool garrisonEverDefeated;
        private bool fieldIntrusionNow;
        private bool compoundIntrusionNow;
        private bool interiorConceded;
        private bool postInventoryNeedsUpgrade;
        // Opt-in disposable combat probe; never serialized or enabled in ordinary play.
        private int assaultProbeUntilTick;
        private int assaultProbeShots;
        private string assaultProbeName = string.Empty;
        private string assaultProbeSide = string.Empty;
        private readonly HashSet<string> assaultProbePostIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<int> assaultProbeProjectiles = new HashSet<int>();

        public P3GarrisonController(Map map) : base(map)
        {
        }

        public IntVec3 SupportCenter => supportCenter;
        internal bool HasCombatIntrusion => fieldIntrusionNow || compoundIntrusionNow;
        internal IReadOnlyList<KeyValuePair<string, IntVec3>> P5HostilePerimeterApproaches(Pawn hostile)
        {
            var result = new List<KeyValuePair<string, IntVec3>>();
            if (hostile == null || !hostile.Spawned || hostile.Map != map) return result;
            IntVec3[] directions = { IntVec3.North, IntVec3.East, IntVec3.South, IntVec3.West };
            for (int i = 0; i < perimeterCells.Count && i < perimeterSectors.Count; i++)
            {
                IntVec3 wall = perimeterCells[i];
                foreach (IntVec3 direction in directions)
                {
                    IntVec3 approach = wall + direction;
                    // This is the hostile side of the wall. Do not use the
                    // garrison's defended-cell set as an arrival filter: it
                    // describes defender territory, not enemy path access.
                    if (!approach.InBounds(map) || !approach.Standable(map) ||
                        approach.GetEdifice(map) != null || !map.reachability.CanReachMapEdge(approach, TraverseParms.For(hostile))) continue;
                    result.Add(new KeyValuePair<string, IntVec3>(perimeterSectors[i], approach));
                }
            }
            return result.Distinct().ToList();
        }

        internal IReadOnlyList<KeyValuePair<string, IntVec3>> P5HostileGateApproaches(Pawn hostile)
        {
            var result = new List<KeyValuePair<string, IntVec3>>();
            if (hostile == null || !hostile.Spawned || hostile.Map != map) return result;
            IntVec3[] directions = { IntVec3.North, IntVec3.East, IntVec3.South, IntVec3.West };
            for (int i = 0; i < perimeterCells.Count && i < perimeterSectors.Count && i < perimeterGates.Count; i++)
            {
                if (!perimeterGates[i]) continue;
                IntVec3 gate = perimeterCells[i];
                foreach (IntVec3 direction in directions)
                {
                    IntVec3 approach = gate + direction;
                    if (!approach.InBounds(map) || !approach.Standable(map) || approach.GetEdifice(map) != null ||
                        !map.reachability.CanReachMapEdge(approach, TraverseParms.For(hostile))) continue;
                    result.Add(new KeyValuePair<string, IntVec3>(perimeterSectors[i], approach));
                }
            }
            return result.Distinct().ToList();
        }

        internal string P5SuggestedAssaultSide => postIds.Select((id, i) => new { id, i })
            .Where(x => x.id.StartsWith("perimeter-", StringComparison.Ordinal) && x.i < postCells.Count && x.i < postSectors.Count)
            .GroupBy(x => postSectors[x.i].Split('|')[0]).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Count() >= 2 ? g.Key : null).FirstOrDefault(s => s != null);
        internal IEnumerable<Thing> P5OwnedThings => ownedThings.Where(t => t != null && !t.Destroyed);
        internal IEnumerable<Pawn> P5Residents => defenders.Where(p => p != null && !p.Dead && p.Spawned && p.Faction == faction);
        internal string P5AssignedRole(Pawn pawn) => AssignedRole(pawn).ToString();
        internal bool P5NeedsRelief(Pawn pawn) => AssignedRole(pawn) == GarrisonRole.NeedsRelief;
        internal bool P5OffDuty(Pawn pawn) => AssignedRole(pawn) == GarrisonRole.OffDuty;
        internal bool P5IsPatient(Pawn pawn) => pawn != null && patientPawnIds.Contains(pawn.thingIDNumber);
        internal bool P5IsCivilianOrPatient(Pawn pawn) => pawn != null &&
            (AssignedRole(pawn) == GarrisonRole.CivilianWorker || AssignedRole(pawn) == GarrisonRole.SickPatient
             || workerPawnIds.Contains(pawn.thingIDNumber) || patientPawnIds.Contains(pawn.thingIDNumber));
        internal bool IsMedic(Pawn pawn) => pawn != null && medicPawnIds.Contains(pawn.thingIDNumber);
        internal bool IsWorker(Pawn pawn) => pawn != null && workerPawnIds.Contains(pawn.thingIDNumber);
        internal bool IsPatient(Pawn pawn) => pawn != null && patientPawnIds.Contains(pawn.thingIDNumber);

        public void SetResidentArchetypes(IEnumerable<int> medics, IEnumerable<int> workers, IEnumerable<int> patients)
        {
            medicPawnIds = medics != null ? medics.Distinct().ToList() : new List<int>();
            workerPawnIds = workers != null ? workers.Distinct().ToList() : new List<int>();
            patientPawnIds = patients != null ? patients.Distinct().ToList() : new List<int>();
        }

        public void RegisterMedicineThing(Thing med)
        {
            if (med != null && !med.Destroyed && !ownedThings.Contains(med))
                ownedThings.Add(med);
        }

        public void RegisterPatientPawn(Pawn patient)
        {
            if (patient == null || patient.Dead) return;
            if (!defenders.Contains(patient)) defenders.Add(patient);
            if (!patientPawnIds.Contains(patient.thingIDNumber)) patientPawnIds.Add(patient.thingIDNumber);
            Lord lord = map?.lordManager?.lords?.FirstOrDefault(l => l.LordJob is LordJob_P3Garrison && l.faction == faction);
            if (lord != null && !lord.ownedPawns.Contains(patient))
                lord.AddPawn(patient);
        }

        private bool IsActiveHostile(Pawn p, bool requireStanding = false) =>
            p != null && p.Faction != null && faction != null && p.HostileTo(faction) && !p.Dead &&
            (!requireStanding || !p.Downed) && !p.IsPrisoner && p.HostFaction == null;
        internal bool P3InteriorResponder(Pawn pawn) => AssignedRole(pawn) == GarrisonRole.InteriorResponder;
        // Relieved defenders sleep only while no assault is on; a patient's
        // bed rest is separate (JobGiver_P5PatientBedRest).
        internal bool P5MaySleep(Pawn pawn) =>
            (P5NeedsRelief(pawn) || AssignedRole(pawn) == GarrisonRole.CivilianWorker) && Standby(currentState);
        internal bool P5NeedsJobSafe(Pawn pawn, Job job)
        {
            if (!SupportJobSafe(pawn, job)) return false;
            if (!Standby(currentState) && IsWorker(pawn))
            {
                IntVec3 dest = job?.targetA.Cell.IsValid == true ? job.targetA.Cell : pawn.Position;
                if (!OffDutyCellAllowed(dest) || !dest.Roofed(map)) return false;
            }
            return (job != null && (job.targetA.Cell.IsValid || job.targetB.Cell.IsValid || job.targetC.Cell.IsValid))
                || !IsInteriorDangerCell(pawn.Position);
        }
        internal bool P5CellSafe(Pawn pawn, IntVec3 cell) => RouteAvoidingInteriorDanger(pawn, cell, 160);

        internal IntVec3 OffDutyRoot(Pawn pawn)
        {
            Building_Bed bed = pawn.ownership?.OwnedBed;
            if (bed != null && bed.Spawned && bed.Map == map && InsideBounds(bed.Position) &&
                !IsInteriorDangerCell(bed.Position)) return bed.Position;
            return interiorDangerCells.Count == 0 ? supportCenter : SafeFallbackCell(pawn, supportCenter);
        }

        internal bool OffDutyCellAllowed(IntVec3 cell) => InsideBounds(cell) &&
            (interiorCells.Count == 0 || interiorCells.Contains(cell)) && !IsInteriorDangerCell(cell);
        internal bool P5AcceptsOperatingStock(Settlement owner) => settlement == owner && faction == owner.Faction;
        internal void P5RegisterOperatingStock(Thing thing)
        {
            if (!ownedThings.Contains(thing)) ownedThings.Add(thing);
            if (!operatingStocks.Contains(thing)) operatingStocks.Add(thing);
        }
        internal void P5UnregisterOperatingStock(Thing thing) { ownedThings.Remove(thing); operatingStocks.Remove(thing); }
        public int DebugOperatingStock(string defName) => CountStock(defName);
        public int DebugDisconnectConduits()
        {
            if (!RealisticBases.Diagnostics.P4DQuestDebugActions.Disposable) throw new InvalidOperationException("Disposable profile only");
            var conduits = ownedThings.Where(t => t != null && t.Spawned &&
                (t.def.defName == "PowerConduit" || t.def.defName == "HiddenConduit")).ToList();
            foreach (Thing conduit in conduits) conduit.Destroy(DestroyMode.Vanish);
            return conduits.Count;
        }

        public override void MapComponentTick()
        {
            base.MapComponentTick();
            TickBreachAndPanic();
            if (assaultProbeUntilTick <= GenTicks.TicksGame || GenTicks.TicksGame % 5 != 0) return;
            foreach (Projectile projectile in map.listerThings.AllThings.OfType<Projectile>())
            {
                Pawn launcher = projectile.Launcher as Pawn;
                if (launcher == null || !defenders.Contains(launcher) ||
                    !assaultProbeProjectiles.Add(projectile.thingIDNumber)) continue;
                int postIndex = assignedPawnIds.IndexOf(launcher.thingIDNumber);
                if (postIndex < 0 || postIndex >= assignedPostIds.Count ||
                    !assaultProbePostIds.Contains(assignedPostIds[postIndex])) continue;
                assaultProbeShots++;
                P3Log.Message(assaultProbeName + "_ASSAULT_SHOT", "map=" + map.uniqueID + " tick=" + GenTicks.TicksGame +
                    " pawn=" + launcher.thingIDNumber + " post=" + assignedPostIds[postIndex] +
                    " side=" + assaultProbeSide + " origin=" + launcher.Position + " projectile=" + projectile.def.defName);
            }
            if (GenTicks.TicksGame % 300 == 0) AuditAssaultProbe("periodic");
        }

        public void DebugStageCompoundAssault()
        {
            var side = P5SuggestedAssaultSide;
            var chosen = postIds.Select((id, i) => new { id, i })
                .Where(x => x.id.StartsWith("perimeter-", StringComparison.Ordinal) && x.i < postCells.Count &&
                    x.i < postSectors.Count && postSectors[x.i].Split('|')[0] == side).ToList();
            DebugStageAssaultProbe("COMPOUND", side, chosen.Select(x => x.i).ToList());
        }

        public void DebugStageFieldAssault()
        {
            var chosen = postIds.Select((id, i) => new { id, i })
                .Where(x => x.id.StartsWith("field-outer-", StringComparison.Ordinal) && x.i < postCells.Count &&
                    x.i < postSectors.Count).ToList();
            DebugStageAssaultProbe("FIELD", "field-outer", chosen.Select(x => x.i).ToList());
        }

        private void DebugStageAssaultProbe(string probeName, string side, List<int> chosen)
        {
            List<IntVec3> posts = chosen.Where(i => i < postCells.Count).Select(i => postCells[i]).ToList();
            Pawn targetPawn = map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault();
            if (string.IsNullOrEmpty(side) || posts.Count < 2 || targetPawn == null)
            {
                P3Log.Message(probeName + "_ASSAULT_STAGE_REJECT", "map=" + map.uniqueID +
                    " side=" + (side ?? "none") + " posts=" + posts.Count + " playerPawn=" + (targetPawn != null));
                return;
            }
            int centerX = (int)Math.Round(posts.Average(c => c.x));
            int centerZ = (int)Math.Round(posts.Average(c => c.z));
            int dx = centerX - supportCenter.x, dz = centerZ - supportCenter.z;
            IntVec3 outward = Math.Abs(dx) > Math.Abs(dz)
                ? new IntVec3(Math.Sign(dx), 0, 0) : new IntVec3(0, 0, Math.Sign(dz));
            IntVec3 lateral = outward.x != 0 ? new IntVec3(0, 0, 1) : new IntVec3(1, 0, 0);
            IntVec3 destination = IntVec3.Invalid;
            foreach (int distance in new[] { 14, 12, 16, 10, 18 })
            {
                foreach (int offset in new[] { 0, -1, 1, -2, 2 })
                {
                    IntVec3 candidate = new IntVec3(centerX + outward.x * distance + lateral.x * offset,
                        0, centerZ + outward.z * distance + lateral.z * offset);
                    if (!candidate.InBounds(map) || !candidate.Standable(map) || candidate.GetEdifice(map) != null ||
                        !posts.Any(p => p.InHorDistOf(candidate, 35f))) continue;
                    destination = candidate;
                    break;
                }
                if (destination.IsValid) break;
            }
            if (!destination.IsValid)
            {
                P3Log.Message(probeName + "_ASSAULT_STAGE_REJECT", "map=" + map.uniqueID + " side=" + side + " no_clear_approach");
                return;
            }
            targetPawn.DeSpawn();
            GenSpawn.Spawn(targetPawn, destination, map);
            targetPawn.drafter.Drafted = true;
            targetPawn.jobs.StopAll();
            assaultProbeName = probeName;
            assaultProbeSide = side;
            assaultProbePostIds.Clear();
            assaultProbePostIds.UnionWith(chosen.Where(i => i < postIds.Count).Select(i => postIds[i]));
            assaultProbeShots = 0;
            assaultProbeProjectiles.Clear();
            assaultProbeUntilTick = GenTicks.TicksGame + 3600;
            string postList = string.Join(",", chosen.Where(i => i < postCells.Count && i < postIds.Count)
                .Select(i => postIds[i] + "@" + postCells[i]));
            P3Log.Message(probeName + "_ASSAULT_STAGE", "map=" + map.uniqueID + " side=" + side +
                " target=" + targetPawn.thingIDNumber + " cell=" + destination +
                (probeName == "FIELD" ? " fieldPosts=" : " posts=") + postList + " untilTick=" + assaultProbeUntilTick);
            AuditAssaultProbe("stage");
        }

        public void AuditCompoundAssault(string phase)
        {
            string side = assaultProbeName == "COMPOUND" ? assaultProbeSide : P5SuggestedAssaultSide;
            IEnumerable<string> selected = assaultProbeName == "COMPOUND"
                ? assaultProbePostIds
                : postIds.Select((id, i) => new { id, i }).Where(x => x.i < postSectors.Count &&
                    x.id.StartsWith("perimeter-", StringComparison.Ordinal) && postSectors[x.i].Split('|')[0] == side)
                    .Select(x => x.id);
            AuditAssaultProbe(phase, "COMPOUND", side, selected);
        }

        public void AuditFieldAssault(string phase)
        {
            IEnumerable<string> selected = assaultProbeName == "FIELD"
                ? assaultProbePostIds
                : postIds.Where(id => id.StartsWith("field-outer-", StringComparison.Ordinal));
            AuditAssaultProbe(phase, "FIELD", "field-outer", selected);
        }

        private void AuditAssaultProbe(string phase) =>
            AuditAssaultProbe(phase, assaultProbeName, assaultProbeSide, assaultProbePostIds);

        private void AuditAssaultProbe(string phase, string probeName, string side, IEnumerable<string> selectedPostIds)
        {
            HashSet<string> selected = new HashSet<string>(selectedPostIds, StringComparer.Ordinal);
            Pawn targetPawn = map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault();
            List<string> postState = new List<string>();
            for (int i = 0; i < postIds.Count && i < postCells.Count; i++)
            {
                if (!selected.Contains(postIds[i])) continue;
                Pawn assigned = defenders.FirstOrDefault(p => p != null && p.Spawned &&
                    assignedPawnIds.IndexOf(p.thingIDNumber) is int assignment && assignment >= 0 &&
                    assignment < assignedPostIds.Count && assignedPostIds[assignment] == postIds[i]);
                bool cover = HasDefensiveCover(postCells[i]);
                postState.Add(postIds[i] + ":cover=" + cover + ":pawn=" +
                    (assigned?.thingIDNumber.ToString() ?? "none") + ":occupied=" +
                    (assigned?.Position.InHorDistOf(postCells[i], 1.5f) ?? false) + ":job=" +
                    (assigned?.CurJobDef?.defName ?? "none"));
            }
            P3Log.Message(probeName + "_ASSAULT_AUDIT", "map=" + map.uniqueID + " phase=" + phase +
                " tick=" + GenTicks.TicksGame + " side=" + side + " shotsObserved=" + assaultProbeShots +
                " target=" + (targetPawn?.thingIDNumber.ToString() ?? "none") +
                " targetHealth=" + (targetPawn?.health?.summaryHealth?.SummaryHealthPercent.ToString("F3") ?? "none") +
                " posts=" + string.Join(";", postState.ToArray()));
        }

        public void Initialize(Settlement parent, PhysicalSettlementPlan settlementPlan, EncounterPlan plan, IEnumerable<Pawn> residents,
            IEnumerable<Thing> allOwnedThings, Thing mortarThing, IEnumerable<Thing> combatStocks)
        {
            Initialize(parent, settlementPlan.Gates, plan, residents, allOwnedThings, mortarThing, combatStocks);
        }

        public void ClearProvisionalQuest()
        {
            settlement = null;
            faction = null;
            defenders.Clear();
            ownedThings.Clear();
            operatingStocks.Clear();
            assignedPawnIds.Clear();
            assignedPostIds.Clear();
            assignedDestinations.Clear();
            assignedRoles.Clear();
            assignedTicks.Clear();
            medicPawnIds.Clear();
            workerPawnIds.Clear();
            patientPawnIds.Clear();
            interiorDangerCells.Clear();
            withdrawalThreats.Clear();
            interiorConceded = false;
            garrisonEverDefeated = false;
            ClearBreachAndPanicState();
            planDigest = null;
            profileId = null;
            mortar = null;
            mortars.Clear(); mortarPostIds.Clear();
            postIds.Clear(); postSectors.Clear(); postCells.Clear(); postAccessGates.Clear(); postFlags.Clear();
            gateCells.Clear(); defendedCells.Clear(); interiorCells.Clear();
            fieldRegionCells.Clear(); compoundRegionCells.Clear(); fieldFallbackPostIds.Clear();
            perimeterCells.Clear(); perimeterSectors.Clear(); perimeterRegions.Clear(); perimeterGates.Clear();
            perimeterHitPoints.Clear(); perimeterLastHitTicks.Clear(); perimeterLastHitDamage.Clear(); perimeterLastBreachTicks.Clear();
            supportCenter = innerFallback = boundsMin = IntVec3.Invalid;
            boundsWidth = boundsHeight = 0;
        }

        public void Initialize(MapParent parent, IEnumerable<GridPoint> gates, EncounterPlan plan, IEnumerable<Pawn> residents,
            IEnumerable<Thing> allOwnedThings, Thing mortarThing, IEnumerable<Thing> combatStocks,
            IEnumerable<P3PerimeterSegment> perimeter = null, IEnumerable<GridPoint> interior = null,
            IEnumerable<GridPoint> fieldRegion = null, IEnumerable<GridPoint> compoundRegion = null,
            IEnumerable<string> fieldFallbackPosts = null, IEnumerable<Thing> artillery = null)
        {
            postInventoryNeedsUpgrade = false;
            settlement = parent;
            faction = parent.Faction;
            defenders = residents.OrderBy(p => p.thingIDNumber).ToList();
            ownedThings = allOwnedThings.Distinct().ToList();
            mortar = mortarThing;
            mortars = (artillery ?? (mortarThing == null ? Enumerable.Empty<Thing>() : new[] { mortarThing })).ToList();
            mortarPostIds = plan.Artillery.Select(a => a.PostId).ToList();
            if (mortars.Count != mortarPostIds.Count || mortars.Distinct().Count() != mortars.Count)
                throw new InvalidOperationException("Artillery gun/post identities disagree");
            operatingStocks = combatStocks.Distinct().ToList();
            planDigest = plan.Digest;
            profileId = plan.Profile.Id;
            supportCenter = ToCell(plan.SupportCenter);
            innerFallback = ToCell(plan.InnerFallback);
            boundsMin = ToCell(new GridPoint(plan.DefendedBounds.MinX, plan.DefendedBounds.MinZ));
            boundsWidth = plan.DefendedBounds.Width;
            boundsHeight = plan.DefendedBounds.Height;
            defendedCells = plan.DefendedCells.Select(ToCell).Distinct().ToList();
            interiorCells = (interior ?? plan.DefendedCells).Select(ToCell).Distinct().ToList();
            fieldRegionCells = (fieldRegion ?? Enumerable.Empty<GridPoint>()).Select(ToCell).Distinct().ToList();
            compoundRegionCells = (compoundRegion ?? Enumerable.Empty<GridPoint>()).Select(ToCell).Distinct().ToList();
            fieldFallbackPostIds = (fieldFallbackPosts ?? Enumerable.Empty<string>()).Distinct()
                .OrderBy(id => id, StringComparer.Ordinal).ToList();
            postIds = plan.Posts.Select(p => p.Id).ToList();
            // Keep the existing string-list save field. Older single-sector
            // records decode identically; corner posts can serve two fronts.
            postSectors = plan.Posts.Select(p => string.Join("|", new[] { p.SectorId }
                .Concat(p.SupportedSectors.Where(s => s != p.SectorId)))).ToList();
            postCells = plan.Posts.Select(p => ToCell(p.Cell)).ToList();
            postAccessGates = plan.Posts.Select(p => p.AccessGate.HasValue
                ? ToCell(p.AccessGate.Value) : IntVec3.Invalid).ToList();
            postFlags = plan.Posts.Select(P3PostFlags.Encode).ToList();
            gateCells = gates.Select(ToCell).ToList();
            List<P3PerimeterSegment> segments = (perimeter ?? Enumerable.Empty<P3PerimeterSegment>())
                .GroupBy(s => s.Cell).Select(g => g.First()).OrderBy(s => s.Cell).ToList();
            perimeterCells = segments.Select(s => ToCell(s.Cell)).ToList();
            perimeterSectors = segments.Select(s => s.Sector).ToList();
            perimeterRegions = segments.Select(s => (int)s.Region).ToList();
            perimeterGates = segments.Select(s => s.Gate).ToList();
            perimeterHitPoints = perimeterCells.Select(c => c.GetEdifice(map)?.HitPoints ?? 0).ToList();
            perimeterLastHitTicks = Enumerable.Repeat(-1, segments.Count).ToList();
            perimeterLastHitDamage = Enumerable.Repeat(0, segments.Count).ToList();
            perimeterLastBreachTicks = Enumerable.Repeat(-1, segments.Count).ToList();
            initialHe = CountStock("Shell_HighExplosive");
            initialIncendiary = CountStock("Shell_Incendiary");
            initialBarrels = CountStock("ReinforcedBarrel") + mortars.Count(t => t.TryGetComp<CompRefuelable>()?.HasFuel == true);
            routineSupportWorkers = plan.Profile.SupportWorkers;
            P3Log.Message("CONTROLLER_INIT", "map=" + map.uniqueID + " settlement=" + parent.ID +
                " plan=" + planDigest + " profile=" + profileId + " defenders=" + defenders.Count +
                " posts=" + postIds.Count + " mortar=" + (mortar?.thingIDNumber.ToString() ?? "none") +
                " operatingStocks=" + operatingStocks.Count + " he=" + initialHe +
                " incendiary=" + initialIncendiary + " barrels=" + initialBarrels);
        }

        public override void ExposeData()
        {
            Scribe_References.Look(ref settlement, "p3Settlement");
            Scribe_References.Look(ref faction, "p3Faction");
            Scribe_References.Look(ref mortar, "p3Mortar");
            Scribe_Collections.Look(ref mortars, "p4eMortars", LookMode.Reference);
            Scribe_Collections.Look(ref mortarPostIds, "p4eMortarPostIds", LookMode.Value);
            Scribe_Collections.Look(ref defenders, "p3Defenders", LookMode.Reference);
            Scribe_Collections.Look(ref ownedThings, "p3OwnedThings", LookMode.Reference);
            Scribe_Collections.Look(ref operatingStocks, "p3OperatingStocks", LookMode.Reference);
            Scribe_Collections.Look(ref postIds, "p3PostIds", LookMode.Value);
            Scribe_Collections.Look(ref postSectors, "p3PostSectors", LookMode.Value);
            Scribe_Collections.Look(ref postCells, "p3PostCells", LookMode.Value);
            Scribe_Collections.Look(ref postAccessGates, "p3PostAccessGates", LookMode.Value);
            Scribe_Collections.Look(ref postFlags, "p3PostFlags", LookMode.Value);
            Scribe_Collections.Look(ref gateCells, "p3GateCells", LookMode.Value);
            Scribe_Collections.Look(ref perimeterCells, "p3PerimeterCells", LookMode.Value);
            Scribe_Collections.Look(ref perimeterSectors, "p3PerimeterSectors", LookMode.Value);
            Scribe_Collections.Look(ref perimeterRegions, "p3PerimeterRegions", LookMode.Value);
            Scribe_Collections.Look(ref perimeterGates, "p3PerimeterGates", LookMode.Value);
            Scribe_Collections.Look(ref perimeterHitPoints, "p3PerimeterHitPoints", LookMode.Value);
            Scribe_Collections.Look(ref perimeterLastHitTicks, "p3PerimeterLastHitTicks", LookMode.Value);
            Scribe_Collections.Look(ref perimeterLastHitDamage, "p3PerimeterLastHitDamage", LookMode.Value);
            Scribe_Collections.Look(ref perimeterLastBreachTicks, "p3PerimeterLastBreachTicks", LookMode.Value);
            Scribe_Collections.Look(ref defendedCells, "p3DefendedCells", LookMode.Value);
            Scribe_Collections.Look(ref interiorCells, "p3InteriorCells", LookMode.Value);
            Scribe_Collections.Look(ref fieldRegionCells, "p3FieldRegionCells", LookMode.Value);
            Scribe_Collections.Look(ref compoundRegionCells, "p3CompoundRegionCells", LookMode.Value);
            Scribe_Collections.Look(ref fieldFallbackPostIds, "p3FieldFallbackPostIds", LookMode.Value);
            Scribe_Values.Look(ref supportCenter, "p3SupportCenter", IntVec3.Invalid);
            Scribe_Values.Look(ref innerFallback, "p3InnerFallback", IntVec3.Invalid);
            Scribe_Values.Look(ref boundsMin, "p3BoundsMin", IntVec3.Invalid);
            Scribe_Values.Look(ref boundsWidth, "p3BoundsWidth", 0);
            Scribe_Values.Look(ref boundsHeight, "p3BoundsHeight", 0);
            Scribe_Values.Look(ref planDigest, "p3PlanDigest");
            Scribe_Values.Look(ref profileId, "p3ProfileId");
            Scribe_Values.Look(ref initialHe, "p3InitialHe", 0);
            Scribe_Values.Look(ref initialIncendiary, "p3InitialIncendiary", 0);
            Scribe_Values.Look(ref initialBarrels, "p3InitialBarrels", 0);
            Scribe_Values.Look(ref routineSupportWorkers, "p3RoutineSupportWorkers", 1);
            Scribe_Collections.Look(ref assignedPawnIds, "p3AssignedPawnIds", LookMode.Value);
            Scribe_Collections.Look(ref assignedPostIds, "p3AssignedPostIds", LookMode.Value);
            Scribe_Collections.Look(ref assignedDestinations, "p3AssignedDestinations", LookMode.Value);
            Scribe_Collections.Look(ref assignedRoles, "p3AssignedRoles", LookMode.Value);
            Scribe_Collections.Look(ref assignedTicks, "p3AssignedTicks", LookMode.Value);
            Scribe_Values.Look(ref currentState, "p3CurrentState", GarrisonState.Routine);
            Scribe_Values.Look(ref currentSector, "p3CurrentSector", "north");
            Scribe_Values.Look(ref lastAssaultTick, "p5bLastAssaultTick", int.MinValue);
            Scribe_Values.Look(ref lastAssaultTrigger, "p5bLastAssaultTrigger", string.Empty);
            Scribe_Values.Look(ref sectorCandidate, "p5bSectorCandidate", string.Empty);
            Scribe_Values.Look(ref sectorCandidateSince, "p5bSectorCandidateSince", 0);
            Scribe_Values.Look(ref lastAuditTick, "p3LastAuditTick", -1);
            Scribe_Values.Look(ref reassignmentCount, "p3Reassignments", 0);
            Scribe_Values.Look(ref invalidPostRecoveries, "p3InvalidPostRecoveries", 0);
            Scribe_Values.Look(ref incendiarySafe, "p3IncendiarySafe", false);
            Scribe_Values.Look(ref fieldEverPenetrated, "p3FieldEverPenetrated", false);
            Scribe_Values.Look(ref compoundEverPenetrated, "p3CompoundEverPenetrated", false);
            Scribe_Values.Look(ref interiorConceded, "p3InteriorConceded", false);
            Scribe_Values.Look(ref garrisonEverDefeated, "p3GarrisonEverDefeated", false);
            Scribe_Collections.Look(ref medicPawnIds, "rbMedicPawnIds", LookMode.Value);
            Scribe_Collections.Look(ref workerPawnIds, "rbWorkerPawnIds", LookMode.Value);
            Scribe_Collections.Look(ref patientPawnIds, "rbPatientPawnIds", LookMode.Value);
            ExposeBreachAndPanicData();
            List<long> retryKeys = null;
            List<int> retryExpiries = null;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                var pending = serviceRetry.Pending(GenTicks.TicksGame);
                retryKeys = pending.Select(e => e.Key).ToList();
                retryExpiries = pending.Select(e => e.Value).ToList();
            }
            Scribe_Collections.Look(ref retryKeys, "p3ServiceRetryKeys", LookMode.Value);
            Scribe_Collections.Look(ref retryExpiries, "p3ServiceRetryUntil", LookMode.Value);
            if (Scribe.mode == LoadSaveMode.LoadingVars && retryKeys != null && retryExpiries != null)
                serviceRetry.Restore(retryKeys, retryExpiries);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                // Saves without the latch keep a running assault for a full latch.
                if (lastAssaultTick == int.MinValue && !Standby(currentState)) lastAssaultTick = GenTicks.TicksGame;
                lastAssaultTrigger = lastAssaultTrigger ?? string.Empty;
                sectorCandidate = sectorCandidate ?? string.Empty;
                medicPawnIds = medicPawnIds ?? new List<int>();
                workerPawnIds = workerPawnIds ?? new List<int>();
                patientPawnIds = patientPawnIds ?? new List<int>();
                if ((mortars == null || mortars.Count == 0) && mortar != null)
                {
                    // Legacy saves retain their existing gun/post and stocks;
                    // this migration never creates or replenishes anything.
                    mortars = new List<Thing> { mortar };
                    mortarPostIds = new List<string> { "mortar" };
                }
                mortars = mortars ?? new List<Thing>();
                mortarPostIds = mortarPostIds ?? new List<string>();
                if (mortars.Count != mortarPostIds.Count || mortarPostIds.Distinct().Count() != mortarPostIds.Count)
                    throw new InvalidOperationException("Invalid saved artillery identity map");
                defenders = defenders?.Where(p => p != null).ToList() ?? new List<Pawn>();
                ownedThings = ownedThings?.Where(t => t != null).ToList() ?? new List<Thing>();
                operatingStocks = operatingStocks?.Where(t => t != null).ToList() ?? new List<Thing>();
                defendedCells = defendedCells?.Distinct().ToList() ?? new List<IntVec3>();
                interiorCells = interiorCells?.Distinct().ToList() ?? defendedCells.ToList();
                fieldRegionCells = fieldRegionCells?.Distinct().ToList() ?? new List<IntVec3>();
                compoundRegionCells = compoundRegionCells?.Distinct().ToList() ?? new List<IntVec3>();
                fieldFallbackPostIds = fieldFallbackPostIds?.Distinct().ToList() ?? new List<string>();
                if (perimeterCells == null) perimeterCells = new List<IntVec3>();
                int perimeterCount = perimeterCells.Count;
                if (perimeterSectors?.Count != perimeterCount || perimeterRegions?.Count != perimeterCount ||
                    perimeterGates?.Count != perimeterCount || perimeterHitPoints?.Count != perimeterCount ||
                    perimeterLastHitTicks?.Count != perimeterCount || perimeterLastHitDamage?.Count != perimeterCount ||
                    perimeterLastBreachTicks?.Count != perimeterCount)
                {
                    // Older saves did not persist a perimeter. They retain the
                    // gate-only response until a newly generated plan supplies it.
                    perimeterCells.Clear();
                    perimeterSectors = new List<string>(); perimeterRegions = new List<int>();
                    perimeterGates = new List<bool>(); perimeterHitPoints = new List<int>();
                    perimeterLastHitTicks = new List<int>(); perimeterLastHitDamage = new List<int>();
                    perimeterLastBreachTicks = new List<int>();
                }
                if (postAccessGates == null || postAccessGates.Count != postCells.Count)
                    postAccessGates = Enumerable.Repeat(IntVec3.Invalid, postCells.Count).ToList();
                // Thing references and map reachability are not final yet.
                postInventoryNeedsUpgrade = true;
                if (assignedDestinations == null || assignedDestinations.Count != assignedPawnIds.Count)
                    assignedDestinations = assignedPostIds.Select(id =>
                    {
                        int index = postIds.IndexOf(id);
                        return index >= 0 && index < postCells.Count ? postCells[index] : supportCenter;
                    }).ToList();
                P3Log.Message("CONTROLLER_RELOADED", "map=" + map.uniqueID + " state=" + currentState +
                    " defenders=" + defenders.Count + " assignments=" + assignedPawnIds.Count +
                    " artillery=" + mortars.Count + " artilleryPosts=" + string.Join(",", mortarPostIds) +
                    " mortarLoaded=" + MortarLoadedShell() + " heRemaining=" + CountStock("Shell_HighExplosive"));
            }
        }

        public void RefreshAndApply(Lord lord, bool force)
        {
            if (lord == null || faction == null || defenders.Count == 0) return;
            EnforceDefendedBounds(lord);
            List<Pawn> active = lord.ownedPawns.Where(p => p != null && p.Spawned && !p.Dead && !p.Downed &&
                p.Faction == faction && !p.IsPrisoner && !p.IsSlave && defenders.Contains(p))
                .OrderBy(p => p.thingIDNumber).ToList();
            if (active.Count == 0)
            {
                if (!garrisonEverDefeated)
                {
                    garrisonEverDefeated = true;
                    P3Log.Message("GARRISON_DEFEAT", "map=" + map.uniqueID + " remainingMobile=0");
                }
                return;
            }
            if (postInventoryNeedsUpgrade)
            {
                UpgradeLegacyPerimeterPosts();
                postInventoryNeedsUpgrade = false;
            }
            bool threat = map.mapPawns.AllPawnsSpawned.Any(p => IsActiveHostile(p));
            List<Pawn> enemies = map.mapPawns.AllPawnsSpawned.Where(p => IsActiveHostile(p, requireStanding: true)).ToList();
            List<Pawn> interiorEnemies = enemies.Where(p => compoundRegionCells.Contains(p.Position)).ToList();
            fieldIntrusionNow = enemies.Any(p => fieldRegionCells.Contains(p.Position));
            compoundIntrusionNow = enemies.Any(p => compoundRegionCells.Contains(p.Position));
            UpdateInteriorDangerArea(interiorEnemies);
            withdrawalThreats.Clear();
            if (compoundIntrusionNow)
                foreach (Pawn enemy in enemies)
                {
                    Verb verb = enemy.TryGetAttackVerb(null, !enemy.IsColonist);
                    float range = verb == null || verb.verbProps.IsMeleeAttack ? 0f : verb.EffectiveRange;
                    withdrawalThreats.Add((enemy, range));
                }
            bool wasConceded = interiorConceded;
            if (interiorEnemies.Count == 0) interiorConceded = false;
            else
            {
                float defenderStrength = active.Where(p => !p.health.HasHediffsNeedingTend() &&
                    (p.needs?.food?.CurLevelPercentage ?? 1f) >= 0.15f &&
                    (p.needs?.rest?.CurLevelPercentage ?? 1f) >= 0.2f).Sum(CombatWeight);
                float attackerStrength = interiorEnemies.Sum(CombatWeight);
                // Require a modest force advantage before committing; use a larger
                // margin to reverse a concession so the garrison does not oscillate.
                interiorConceded = interiorConceded
                    ? defenderStrength < attackerStrength * 1.35f
                    : defenderStrength < attackerStrength * 1.1f;
            }
            if (!wasConceded && interiorConceded)
            {
                Pawn nearestIntruder = interiorEnemies.OrderBy(p => p.Position.DistanceToSquared(supportCenter)).First();
                P3Log.Message("INTERIOR_CONCEDED", "map=" + map.uniqueID + " hostileCount=" + interiorEnemies.Count +
                    " position=" + nearestIntruder.Position);
                Find.LetterStack.ReceiveLetter("RB_ConcessionTitle".Translate(),
                    "RB_ConcessionBody".Translate(settlement.LabelCap),
                    LetterDefOf.NeutralEvent, new LookTargets(nearestIntruder.Position, map));
            }
            else if (wasConceded && !interiorConceded)
                P3Log.Message("INTERIOR_CONCESSION_CLEARED", "map=" + map.uniqueID);
            if (fieldIntrusionNow && !fieldEverPenetrated)
            {
                fieldEverPenetrated = true;
                P3Log.Message("FIELD_PENETRATION", "map=" + map.uniqueID + " hostiles=" +
                    enemies.Count(p => fieldRegionCells.Contains(p.Position)));
            }
            if (compoundIntrusionNow && !compoundEverPenetrated)
            {
                compoundEverPenetrated = true;
                P3Log.Message("COMPOUND_PENETRATION", "map=" + map.uniqueID + " hostiles=" +
                    enemies.Count(p => compoundRegionCells.Contains(p.Position)));
            }
            int now = GenTicks.TicksGame;
            string trigger = threat ? AssaultTrigger(active, enemies, now) : null;
            if (trigger != null)
            {
                lastAssaultTick = now;
                lastAssaultTrigger = trigger;
            }
            string observed = ObserveThreatSector(threat);
            string sector;
            if (!threat)
            {
                sector = observed;
                sectorCandidate = string.Empty;
            }
            else
            {
                // The routine sector is a default, not an attacked side: the
                // first hostile side is taken at once.
                P3SectorDwell dwell = new P3SectorDwell(currentState == GarrisonState.Routine ? string.Empty : currentSector,
                    sectorCandidate, sectorCandidateSince);
                sector = dwell.Observe(observed, now);
                sectorCandidate = dwell.Candidate;
                sectorCandidateSince = dwell.CandidateSince;
            }
            bool breached = perimeterCells.Count > 0
                ? perimeterCells.Where((c, i) => perimeterHitPoints[i] > 0 || perimeterLastBreachTicks[i] >= 0)
                    .Any(c => c.GetEdifice(map) == null)
                : gateCells.Any(c => c.IsValid && !(c.GetEdifice(map) is Building_Door));
            List<DefensivePost> posts = RuntimePosts();
            List<DefenderCandidate> candidates = active.Select(p => ToCandidate(p, posts)).ToList();
            bool outerViable = GarrisonDoctrine.HasViableOuterDefense(candidates, posts);
            bool safeNeeds = !map.mapPawns.AllPawnsSpawned.Any(p => IsActiveHostile(p) &&
                p.Position.InHorDistOf(supportCenter, 12f));
            List<GridPoint> hostileCells = map.mapPawns.AllPawnsSpawned.Where(p => IsActiveHostile(p, requireStanding: true))
                .Select(p => new GridPoint(p.Position.x, p.Position.z)).ToList();
            HashSet<GridPoint> opaqueCells = RuntimeOpaqueCells();
            List<string> safeTransferPosts = posts.Where(p => p.IsValid && !p.Inner && !p.Mortar &&
                ResponseRouteAllowed(active[0], supportCenter, ToCell(p.Cell), opaqueCells).Allowed)
                .Select(p => p.Id).ToList();
            GridPoint reserveStage = ChooseReserveStage(active[0], sector, opaqueCells);
            GarrisonPlan plan = GarrisonDoctrine.Assign(new GarrisonSituation(GenTicks.TicksGame, candidates, posts,
                threat, sector, breached, outerViable, safeNeeds,
                new GridPoint(supportCenter.x, supportCenter.z), new GridPoint(innerFallback.x, innerFallback.z),
                routineSupportWorkers, hostileCells, opaqueCells, safeTransferPosts, currentThreatSeverity,
                reserveStage, fieldIntrusionNow, compoundIntrusionNow, fieldFallbackPostIds,
                defenders.Any(p => p != null && p.Spawned && !p.Dead && p.health.HasHediffsNeedingTend()) ||
                ownedThings.Any(t =>
                {
                    if (t == null || !t.Spawned) return false;
                    if (t is Building_TurretGun gun && gun.def.building?.IsMortar != true && gun.TryGetComp<CompMannable>() == null)
                    {
                        bool? providerNeeds = RealisticBasesApi.ResolveTurretNeedsReload(gun);
                        if (providerNeeds.HasValue) return providerNeeds.Value;
                        return gun.TryGetComp<CompRefuelable>()?.ShouldAutoRefuelNow == true;
                    }
                    return t.TryGetComp<CompRefuelable>()?.ShouldAutoRefuelNow == true &&
                        t.TryGetComp<CompPowerPlant>() != null;
                }),
                trigger != null, lastAssaultTick,
                interiorEnemies.Select(p => new GridPoint(p.Position.x, p.Position.z)), interiorConceded));
            UpdateIncendiaryGate(lord, threat);
            bool changed = force || plan.State != currentState || plan.ActiveSector != currentSector || AssignmentsChanged(plan);
            bool alarm = Standby(currentState) && !Standby(plan.State);
            if (plan.State != currentState)
                P3Log.Message("THREAT_STATE", "map=" + map.uniqueID + " from=" + currentState + " to=" + plan.State +
                    " trigger=" + (Standby(plan.State) ? (threat ? "hostiles_present" : "no_hostiles") :
                        trigger ?? (fieldIntrusionNow ? "field_intrusion" : compoundIntrusionNow ? "compound_intrusion" :
                            breached ? "breach" : "latch:" + lastAssaultTrigger)) + " sector=" + plan.ActiveSector);
            currentState = plan.State;
            currentSector = plan.ActiveSector;
            if (changed)
            {
                List<Pawn> sleeping = alarm ? active.Where(p => p.CurJobDef == JobDefOf.LayDown).ToList() : null;
                ApplyAssignments(lord, plan);
                if (alarm)
                    P3Log.Message("ALARM", "map=" + map.uniqueID + " woke=" +
                        sleeping.Count(p => p.CurJobDef != JobDefOf.LayDown) + " stillAsleep=" +
                        sleeping.Count(p => p.CurJobDef == JobDefOf.LayDown));
                P3Log.Message("DUTIES", "map=" + map.uniqueID + " lord=" + lord.loadID + " state=" + plan.State +
                    " sector=" + plan.ActiveSector + " threat=" + threat + " breached=" + breached +
                    " outerViable=" + outerViable + " assignments=" + string.Join(",", plan.Assignments.Select(a =>
                        a.DefenderId + ":" + a.Role + ":" + (a.PostId.Length == 0 ? "none" : a.PostId)).ToArray()));
            }
            if (interiorDangerCells.Count > 0 || wasConceded) CancelUnsafeNoncombatJobs(active);
            UpdateBreachAndPanic(active, enemies, threat, breached);
            if (force || lastAuditTick < 0 || GenTicks.TicksGame - lastAuditTick >= 600) Audit("periodic");
        }

        public bool TargetAllowed(Pawn pawn, Thing target)
        {
            if (!Controls(pawn) || interiorConceded || IsSuicideBomber(pawn)) return false;
            bool hostilePawn = target is Pawn hostile && IsActiveHostile(hostile, requireStanding: true);
            if (hostilePawn && compoundRegionCells.Contains(target.Position))
                return AssignedRole(pawn) == GarrisonRole.InteriorResponder;
            if (AssignedRole(pawn) == GarrisonRole.InteriorResponder)
                return false;
            IntVec3 post = AssignedPost(pawn);
            return target != null && post.IsValid && target.Position.InHorDistOf(post, 48f);
        }

        public bool RouteAllowed(Pawn pawn, IntVec3 destination, int maxCells)
        {
            if (!Controls(pawn) || !destination.InBounds(map) || !InsideBounds(pawn.Position) || !InsideBounds(destination)) return false;
            using (PawnPath path = map.pathFinder.FindPathNow(pawn.Position, destination, TraverseParms.For(pawn), null, PathEndMode.OnCell))
                return path.Found && path.NodesReversed.Count <= maxCells && path.NodesReversed.All(InsideBounds);
        }

        private bool RouteAvoidingInteriorDanger(Pawn pawn, IntVec3 destination, int maxCells, bool requireCover = false)
        {
            if (!Controls(pawn) || !pawn.Position.InBounds(map) || !destination.InBounds(map) ||
                !InsideBounds(pawn.Position) || !InsideBounds(destination) || IsInteriorDangerCell(destination)) return false;
            requireCover |= interiorConceded;
            if (requireCover && withdrawalThreats.Any(t => CanThreaten(t.Pawn, t.Range, destination))) return false;
            if (destination == pawn.Position) return true;
            using (PawnPath path = map.pathFinder.FindPathNow(pawn.Position, destination,
                TraverseParms.For(pawn), null, PathEndMode.OnCell))
            {
                if (!path.Found || path.NodesReversed.Count > maxCells) return false;
                bool exitedDanger = !IsInteriorDangerCell(pawn.Position);
                int exposedSteps = 0;
                foreach (IntVec3 cell in path.NodesReversed.AsEnumerable().Reverse())
                {
                    if (!InsideBounds(cell)) return false;
                    if (cell == pawn.Position) continue;
                    bool dangerous = IsInteriorDangerCell(cell);
                    if (dangerous && exitedDanger) return false;
                    if (!dangerous) exitedDanger = true;
                    if (!requireCover) continue;
                    bool exposed = false;
                    foreach (var threat in withdrawalThreats)
                    {
                        if (!CanThreaten(threat.Pawn, threat.Range, cell)) continue;
                        // Escape existing fire without closing on a shooter or crossing a new firing lane.
                        if (cell.DistanceToSquared(threat.Pawn.Position) < pawn.Position.DistanceToSquared(threat.Pawn.Position) ||
                            !CanThreaten(threat.Pawn, threat.Range, pawn.Position)) return false;
                        exposed = true;
                    }
                    if (exposed && ++exposedSteps > P3DefenderRoute.MaximumExposedCells) return false;
                }
                return true;
            }
        }

        private bool SupportJobSafe(Pawn pawn, Job job)
        {
            if (pawn == null || job == null) return true;
            foreach (LocalTargetInfo target in new[] { job.targetA, job.targetB, job.targetC })
            {
                IntVec3 cell = target.Cell;
                if (!cell.IsValid || target.Thing != null && (!target.Thing.Spawned || target.Thing.Map != map)) continue;
                if (!RouteAvoidingInteriorDanger(pawn, cell, 160)) return false;
            }
            return job.targetA.Cell.IsValid || job.targetB.Cell.IsValid || job.targetC.Cell.IsValid ||
                !IsInteriorDangerCell(pawn.Position);
        }

        private bool IsInteriorDangerCell(IntVec3 cell) => cell.IsValid && interiorDangerCells.Contains(cell);

        private void UpdateInteriorDangerArea(IReadOnlyCollection<Pawn> intruders)
        {
            interiorDangerCells.Clear();
            if (intruders == null || intruders.Count == 0) return;
            HashSet<Room> occupiedRooms = new HashSet<Room>(intruders.Select(p => p.Position.GetRoom(map))
                .Where(room => room != null && room.ProperRoom && !room.PsychologicallyOutdoors && !room.IsDoorway));
            foreach (IntVec3 cell in compoundRegionCells)
            {
                Room room = cell.GetRoom(map);
                if (occupiedRooms.Contains(room) || intruders.Any(p => cell.InHorDistOf(p.Position, 7f)))
                    interiorDangerCells.Add(cell);
            }
            foreach (Pawn intruder in intruders)
                if (intruder.Position.InBounds(map) && InsideBounds(intruder.Position))
                    interiorDangerCells.Add(intruder.Position);
        }

        private bool CanThreaten(Pawn enemy, float range, IntVec3 cell) => enemy.Spawned && !enemy.Downed &&
            (cell.AdjacentTo8WayOrInside(enemy.Position) || (range > 0 && cell.InHorDistOf(enemy.Position, range) &&
                GenSight.LineOfSight(enemy.Position, cell, map, skipFirstCell: true)));

        private IntVec3 SafeFallbackCell(Pawn pawn, IntVec3 preferred, bool retreat = false)
        {
            // Goto reserves its destination. Also exclude pawns already holding a cell.
            bool CanHold(IntVec3 cell) => cell.InBounds(map) && InsideBounds(cell) && cell.Standable(map) &&
                !IsInteriorDangerCell(cell) && !(cell.GetEdifice(map) is Building_Door) &&
                map.pawnDestinationReservationManager.CanReserve(cell, pawn, pawn.Drafted) &&
                !cell.GetThingList(map).OfType<Pawn>().Any(other => other != pawn);
            if (retreat && CanHold(pawn.Position) && RouteAvoidingInteriorDanger(pawn, pawn.Position, 160, requireCover: true))
                return pawn.Position;
            if (!retreat && CanHold(preferred) && RouteAvoidingInteriorDanger(pawn, preferred, 160)) return preferred;
            IEnumerable<IntVec3> candidates = (retreat ? defendedCells : interiorCells).Where(CanHold)
                .OrderBy(c => c.DistanceToSquared(pawn.Position));
            foreach (IntVec3 candidate in candidates.Take(256))
                if (RouteAvoidingInteriorDanger(pawn, candidate, 160, requireCover: retreat)) return candidate;
            return pawn.Position;
        }

        private float CombatWeight(Pawn pawn)
        {
            if (IsWorker(pawn) || IsPatient(pawn)) return 0f;
            Verb verb = pawn.TryGetAttackVerb(null, !pawn.IsColonist);
            float weapon = verb == null ? 0.2f : verb.verbProps.IsMeleeAttack
                ? 0.75f : 1f + Math.Min(48f, verb.EffectiveRange) / 100f;
            float health = pawn.health?.summaryHealth?.SummaryHealthPercent ?? 1f;
            float rest = pawn.needs?.rest?.CurLevelPercentage ?? 1f;
            float food = pawn.needs?.food?.CurLevelPercentage ?? 1f;
            return weapon * (0.35f + 0.65f * health) * (rest < 0.15f ? 0.55f : 1f) * (food < 0.1f ? 0.75f : 1f);
        }

        public Job TryGiveMortarJob(Pawn pawn)
        {
            if (!Controls(pawn)) return null;
            Thing assignedGun = AssignedMortar(pawn);
            if (assignedGun == null || assignedGun.Destroyed || !(assignedGun is Building_Turret turret) || AssignedRole(pawn) != GarrisonRole.MortarOperator)
                return null;
            if (!pawn.CanReserve(turret)) return null;
            if (turret is Building_TurretGun vanillaTurret)
            {
                CompChangeableProjectile shell = vanillaTurret.gun?.TryGetComp<CompChangeableProjectile>();
                Thing ammo = shell?.LoadedShell == null ? JobDriver_ManTurret.FindAmmoForTurret(pawn, vanillaTurret) : null;
                if (shell?.LoadedShell == null && (ammo == null || !RouteAvoidingInteriorDanger(pawn, ammo.Position, 160))) return null;
                CompRefuelable fuel = vanillaTurret.TryGetComp<CompRefuelable>();
                Thing fuelSource = fuel != null && !fuel.HasFuel && !Find.Storyteller.difficulty.classicMortars
                    ? JobDriver_ManTurret.FindFuelForTurret(pawn, vanillaTurret) : null;
                if (fuel != null && !fuel.HasFuel && !Find.Storyteller.difficulty.classicMortars &&
                    (fuelSource == null || !RouteAvoidingInteriorDanger(pawn, fuelSource.Position, 160))) return null;
            }
            else if (!CeTurretHasAmmoOrStock(turret))
            {
                return null;
            }
            Job job = JobMaker.MakeJob(JobDefOf.ManTurret, turret);
            // Include the bounded walk from housing, barrel service, magazine
            // pickup and return before an override can interrupt loading.
            job.expiryInterval = 3600;
            job.checkOverrideOnExpire = true;
            return job;
        }

        public Job TryGiveSupportJob(Pawn pawn)
        {
            if (!Controls(pawn)) return null;
            if (AssignedRole(pawn) != GarrisonRole.Support) return null;
            WorkGiver_RescueDowned rescue = DefDatabase<WorkGiverDef>.GetNamedSilentFail("RescueDowned")?.Worker as WorkGiver_RescueDowned;
            // Most urgent first: downed, then the heaviest bleeding.
            foreach (Pawn patient in defenders.Where(p => p != null && p.Spawned && p != pawn)
                .OrderByDescending(p => p.Downed).ThenByDescending(p => p.health.hediffSet.BleedRateTotal)
                .ThenBy(p => p.thingIDNumber))
            {
                if (patient.Downed && rescue != null && rescue.HasJobOnThing(pawn, patient))
                {
                    Job rescueJob = rescue.JobOnThing(pawn, patient);
                    if (SupportJobSafe(pawn, rescueJob)) return rescueJob;
                }
                Job tend = TryGiveTendJob(pawn, patient);
                if (tend != null) return tend;
            }
            // Dedicated medics focus on rescue/tending during active assaults instead of running out to turrets/hauling.
            if (IsMedic(pawn) && !Standby(currentState))
                return null;
            WorkGiver_Refuel refuel = DefDatabase<WorkGiverDef>.GetNamedSilentFail("Refuel")?.Worker as WorkGiver_Refuel;
            WorkGiver_Refuel rearm = DefDatabase<WorkGiverDef>.GetNamedSilentFail("RearmTurrets")?.Worker as WorkGiver_Refuel;
            foreach (Thing thing in ownedThings.Where(t => t != null && t.Spawned &&
                (t.TryGetComp<CompRefuelable>() != null || t is Building_TurretGun))
                .OrderByDescending(t => t is Building_TurretGun && t.TryGetComp<CompMannable>() == null)
                .ThenBy(t => t.thingIDNumber))
            {
                if (thing is Building_TurretGun && (thing.TryGetComp<CompMannable>() != null || thing.def.building?.IsMortar == true)) continue;
                if (!serviceRetry.Allowed(pawn.thingIDNumber, thing.thingIDNumber, GenTicks.TicksGame)) continue;
                if (thing is Building_TurretGun)
                {
                    bool? providerNeeds = RealisticBasesApi.ResolveTurretNeedsReload(thing);
                    if (providerNeeds.HasValue)
                    {
                        if (!providerNeeds.Value) continue;
                        Job providerReload = RealisticBasesApi.TryGiveTurretReloadJob(pawn, thing);
                        if (providerReload != null && SupportJobSafe(pawn, providerReload)) return providerReload;
                        continue;
                    }
                }
                if (thing.TryGetComp<CompRefuelable>() == null) continue;
                WorkGiver_Refuel worker = thing is Building_Turret ? rearm : refuel;
                if (worker != null && worker.HasJobOnThing(pawn, thing))
                {
                    Job native = worker.JobOnThing(pawn, thing);
                    if (thing is Building_Turret && native?.def == JobDefOf.RearmTurret)
                        native.def = RBDefOf.RB_P3_BoundedRearm;
                    if (SupportJobSafe(pawn, native)) return native;
                }
            }
            WorkGiver_Scanner ceReload = (DefDatabase<WorkGiverDef>.GetNamedSilentFail("ReloadTurrets")
                ?? DefDatabase<WorkGiverDef>.GetNamedSilentFail("ReloadTurret")
                ?? DefDatabase<WorkGiverDef>.GetNamedSilentFail("CE_ReloadTurret"))?.Worker as WorkGiver_Scanner;
            if (ceReload != null)
            {
                foreach (Thing thing in ownedThings.Where(t => t != null && t.Spawned && t is Building_Turret && t.TryGetComp<CompMannable>() == null)
                    .OrderBy(t => t.thingIDNumber))
                {
                    if (!serviceRetry.Allowed(pawn.thingIDNumber, thing.thingIDNumber, GenTicks.TicksGame)) continue;
                    if (ceReload.HasJobOnThing(pawn, thing))
                    {
                        Job reloadJob = ceReload.JobOnThing(pawn, thing);
                        if (SupportJobSafe(pawn, reloadJob)) return reloadJob;
                    }
                }
            }
            WorkGiver_HaulGeneral haul = DefDatabase<WorkGiverDef>.GetNamedSilentFail("HaulGeneral")?.Worker as WorkGiver_HaulGeneral;
            foreach (Thing thing in operatingStocks.Where(t => t != null && t.Spawned).OrderBy(t => t.thingIDNumber))
            {
                Job job = haul?.JobOnThing(pawn, thing);
                if (job != null && SupportJobSafe(pawn, job) &&
                    RouteAvoidingInteriorDanger(pawn, job.targetB.Cell.IsValid ? job.targetB.Cell : thing.Position, 64)) return job;
            }
            return null;
        }

        // WorkGiver_Tend requires player settings on the patient, and vanilla
        // FindBestMedicine allows no medicine without them. Keep the native
        // tend job (bed, reservations, medicine pickup and consumption), but
        // select the patient and the residents' own operating medicine here.
        private Job TryGiveTendJob(Pawn doctor, Pawn patient)
        {
            // A defender held on post during a threat is never relieved to a
            // bed. Tend it where it stands, like a drafted field tend, once no
            // enemy is near; the native driver holds the patient while tending.
            bool inField = !WorkGiver_Tend.GoodLayingStatusForTend(patient, doctor) && !patient.Downed &&
                patient.pather?.Moving != true && !GenAI.EnemyIsNear(patient, 25f);
            if (!patient.health.HasHediffsNeedingTend() ||
                !WorkGiver_Tend.GoodLayingStatusForTend(patient, doctor) && !inField ||
                patient.InAggroMentalState || doctor.WorkTypeIsDisabled(WorkTypeDefOf.Doctor) ||
                !doctor.CanReserveAndReach(patient, PathEndMode.Touch, Danger.Deadly) ||
                !RouteAvoidingInteriorDanger(doctor, patient.Position, 160)) return null;
            Thing medicine = null;
            if (Medicine.GetMedicineCountToFullyHeal(patient) > 0)
                medicine = ownedThings.Where(t => t != null && !t.Destroyed && t.def.IsMedicine && MedicineAvailable(doctor, t))
                    .OrderByDescending(t => t.def.GetStatValueAbstract(StatDefOf.MedicalPotency))
                    .ThenBy(t => t.ParentHolder == doctor.inventory ? 0 : 1)
                    .ThenBy(t => t.PositionHeld.DistanceToSquared(doctor.Position))
                    .ThenBy(t => t.thingIDNumber).FirstOrDefault();
            Job job = medicine == null ? JobMaker.MakeJob(JobDefOf.TendPatient, patient)
                : medicine.SpawnedParentOrMe != medicine
                ? JobMaker.MakeJob(JobDefOf.TendPatient, patient, medicine, medicine.SpawnedParentOrMe)
                : JobMaker.MakeJob(JobDefOf.TendPatient, patient, medicine);
            job.draftedTend = inField;
            return job;
        }

        private bool MedicineAvailable(Pawn doctor, Thing medicine)
        {
            if (medicine.ParentHolder == doctor.inventory) return true;
            if (medicine.ParentHolder is Pawn_InventoryTracker holder)
                return holder.pawn != doctor && holder.pawn.Spawned && defenders.Contains(holder.pawn) &&
                    RouteAvoidingInteriorDanger(doctor, holder.pawn.Position, 160);
            return medicine.Spawned && !medicine.IsForbidden(doctor) && doctor.CanReserve(medicine, 10, 1) &&
                RouteAvoidingInteriorDanger(doctor, medicine.Position, 160);
        }

        public Job TryGiveHoldJob(Pawn pawn)
        {
            if (!Controls(pawn) || IsSuicideBomber(pawn)) return null;
            IntVec3 destination = AssignedPost(pawn);
            GarrisonRole role = AssignedRole(pawn);
            if (interiorConceded) return TryGiveWithdrawalJob(pawn);
            if (role == GarrisonRole.InteriorResponder) return CombatWait(pawn, 120);
            Thing assignedGun = AssignedMortar(pawn);
            if (role == GarrisonRole.MortarOperator && assignedGun != null && !assignedGun.Destroyed)
                destination = assignedGun.InteractionCell;
            else if (!destination.IsValid)
                destination = AssignedDestination(pawn);
            if (!destination.IsValid || !InsideBounds(destination) || !destination.Standable(map)) return null;
            // Adjacent posts can share a 1.5-cell wait radius. Requiring the
            // assigned cell keeps gate reserves from stacking in a chokepoint.
            if (pawn.Position != destination)
            {
                bool incident = interiorDangerCells.Count > 0;
                IntVec3 next = destination;
                if ((incident && !RouteAvoidingInteriorDanger(pawn, destination, 160)) ||
                    !ResponseRouteAllowed(pawn, pawn.Position, destination, RuntimeOpaqueCells()).Allowed)
                {
                    GridPoint? waypoint = ResponseWaypoint(pawn, destination, RuntimeOpaqueCells());
                    if (!waypoint.HasValue || (incident && !RouteAvoidingInteriorDanger(pawn, ToCell(waypoint.Value), 160)))
                        return incident ? TryGiveWithdrawalJob(pawn) : CombatWait(pawn, 120);
                    next = ToCell(waypoint.Value);
                }
                Job go = JobMaker.MakeJob(JobDefOf.Goto, next);
                go.expiryInterval = 600;
                go.checkOverrideOnExpire = true;
                return go;
            }
            return CombatWait(pawn, 180);
        }

        private Job TryGiveWithdrawalJob(Pawn pawn)
        {
            IntVec3 destination = SafeFallbackCell(pawn, IntVec3.Invalid, retreat: true);
            if (destination == pawn.Position) return CombatWait(pawn, 120);
            Job withdraw = JobMaker.MakeJob(JobDefOf.Goto, destination);
            withdraw.expiryInterval = 600;
            withdraw.checkOverrideOnExpire = true;
            return withdraw;
        }

        private Job CombatWait(Pawn pawn, int expiry)
        {
            Job wait = JobMaker.MakeJob(JobDefOf.Wait_Combat);
            wait.expiryInterval = expiry;
            wait.checkOverrideOnExpire = true;
            wait.canUseRangedWeapon = CanFireWhileHolding(pawn);
            return wait;
        }

        private bool CanFireWhileHolding(Pawn pawn) => !interiorConceded ||
            GenAI.EnemyIsNear(pawn, 8f, out _, requireLos: true) || withdrawalThreats.Any(t =>
                CanThreaten(t.Pawn, t.Range, pawn.Position) &&
                (GenTicks.TicksGame - pawn.mindState.lastHarmTick < 180 ||
                    t.Pawn.CurJob?.targetA.Thing == pawn ||
                    (t.Pawn.stances?.curStance is Stance_Busy stance && stance.focusTarg.Thing == pawn)));

        public void Audit(string phase)
        {
            lastAuditTick = GenTicks.TicksGame;
            int occupied = 0;
            int outside = 0;
            List<string> outsideDetails = new List<string>();
            List<string> distantPostRoutes = new List<string>();
            List<string> interiorJobs = new List<string>();
            HashSet<GridPoint> opaque = RuntimeOpaqueCells();
            foreach (Pawn pawn in defenders.Where(p => p != null && p.Spawned && !p.Dead))
            {
                IntVec3 post = AssignedPost(pawn);
                if (compoundIntrusionNow)
                {
                    Job job = pawn.CurJob;
                    interiorJobs.Add(pawn.LabelShort + "#" + pawn.thingIDNumber + "@" + pawn.Position +
                        ":role=" + AssignedRole(pawn) + ":job=" + (job?.def.defName ?? "none") +
                        ":target=" + (job?.targetA.ToString() ?? "none") + ":downed=" + pawn.Downed +
                        ":ranged=" + (job?.canUseRangedWeapon ?? false) + ":harm=" + pawn.mindState.lastHarmTick +
                        ":shot=" + (pawn.equipment?.PrimaryEq?.PrimaryVerb?.LastShotTick ?? -1));
                }
                if (post.IsValid && pawn.Position.InHorDistOf(post, 1.5f)) occupied++;
                if (post.IsValid && pawn.Position.DistanceToSquared(post) > 64)
                {
                    IntVec3 gate = AssignedAccessGate(pawn);
                    P3DefenderRouteAudit direct = ResponseRouteAllowed(pawn, pawn.Position, post, opaque);
                    P3DefenderRouteAudit toGate = gate.IsValid ?
                        ResponseRouteAllowed(pawn, pawn.Position, gate, opaque) : null;
                    P3DefenderRouteAudit fromGate = gate.IsValid ?
                        ResponseRouteAllowed(pawn, gate, post, opaque) : null;
                    distantPostRoutes.Add(pawn.thingIDNumber + ":" + pawn.Position + ">" + post +
                        ":job=" + (pawn.CurJobDef?.defName ?? "none") + ":direct=" + direct.Reason +
                        ":gate=" + (toGate?.Reason ?? "none") + "/" + (fromGate?.Reason ?? "none") +
                        ":waypoint=" + (direct.Allowed ? "direct" : ResponseWaypoint(pawn, post, opaque)?.ToString() ?? "none"));
                }
                if (!InsideBounds(pawn.Position))
                {
                    outside++;
                    outsideDetails.Add(pawn.thingIDNumber + ":" + AssignedRole(pawn) + ":" + pawn.Position + ":" +
                        (pawn.CurJobDef?.defName ?? "no-job"));
                }
            }
            Building_TurretGun turret = mortar as Building_TurretGun;
            CompMannable mannable = turret?.TryGetComp<CompMannable>();
            CompChangeableProjectile projectile = turret?.gun?.TryGetComp<CompChangeableProjectile>();
            var loaded = mortars.Where(t => t != null && t.Spawned).OfType<Building_TurretGun>()
                .Select(t => t.gun?.TryGetComp<CompChangeableProjectile>()).Where(p => p?.LoadedShell != null).ToList();
            int he = CountStock("Shell_HighExplosive") + loaded.Where(p => p.LoadedShell.defName == "Shell_HighExplosive").Sum(p => p.loadedCount);
            int incendiary = CountStock("Shell_Incendiary") + loaded.Where(p => p.LoadedShell.defName == "Shell_Incendiary").Sum(p => p.loadedCount);
            int barrels = CountStock("ReinforcedBarrel") + mortars.Count(t => t != null && t.Spawned && t.TryGetComp<CompRefuelable>()?.HasFuel == true);
            P3Log.Message("ARTILLERY_AUDIT", "map=" + map.uniqueID + " phase=" + phase + " guns=" + mortars.Count +
                " available=" + mortars.Count(GunAvailable) + " identities=" + string.Join(";", mortarPostIds.Select((id, i) =>
                    id + ":" + (mortars[i]?.thingIDNumber.ToString() ?? "destroyed") + ":op=" +
                    (mortars[i]?.TryGetComp<CompMannable>()?.ManningPawn?.thingIDNumber.ToString() ?? "none"))) +
                " crew=" + assignedRoles.Count(r => r == (int)GarrisonRole.MortarOperator) +
                " uniqueAssignments=" + (assignedPostIds.Where(id => mortarPostIds.Contains(id)).Distinct().Count() ==
                    assignedRoles.Count(r => r == (int)GarrisonRole.MortarOperator)));
            CompPowerTrader generatorPower = ownedThings.FirstOrDefault(t => t != null && !t.Destroyed &&
                t.def.defName == "WoodFiredGenerator")?.TryGetComp<CompPowerTrader>();
            float netGainWatts = generatorPower?.PowerNet == null ? 0f :
                generatorPower.PowerNet.CurrentEnergyGainRate() / CompPower.WattsToWattDaysPerTick;
            P3Log.Message("AUDIT", "map=" + map.uniqueID + " phase=" + phase + " plan=" + planDigest +
                " profile=" + profileId + " state=" + currentState + " sector=" + currentSector + " defendersAlive=" +
                defenders.Count(p => p != null && !p.Dead) + " assigned=" + assignedPawnIds.Count +
                " occupiedPosts=" + occupied + " outsideBounds=" + outside + " outsideDetails=" +
                (outsideDetails.Count == 0 ? "none" : string.Join(",", outsideDetails.ToArray())) +
                " distantPostRoutes=" + (distantPostRoutes.Count == 0 ? "none" :
                    string.Join(",", distantPostRoutes.ToArray())) + " mortarPresent=" +
                (turret != null && turret.Spawned) + " mortarManned=" + (mannable?.MannedNow ?? false) +
                " mortarLoaded=" + MortarLoadedShell() + " he=" + he + "/" + initialHe +
                " incendiary=" + incendiary + "/" + initialIncendiary + " barrels=" + barrels +
                "/" + initialBarrels + " physicalConsumed=" + ((initialHe - he) + (initialIncendiary - incendiary)) +
                " reassignments=" + reassignmentCount + " invalidPostRecoveries=" + invalidPostRecoveries +
                " fieldPenetrated=" + fieldEverPenetrated + " compoundPenetrated=" + compoundEverPenetrated +
                " garrisonDefeated=" + garrisonEverDefeated + " fieldIntrusionNow=" + fieldIntrusionNow +
                " compoundIntrusionNow=" + compoundIntrusionNow +
                " interiorConceded=" + interiorConceded + " interiorDangerCells=" + interiorDangerCells.Count +
                " interiorResponders=" + assignedRoles.Count(r => r == (int)GarrisonRole.InteriorResponder) +
                " incendiarySafe=" + incendiarySafe + " bounds=" + boundsMin + "+" + boundsWidth + "x" + boundsHeight +
                " netGainWatts=" + netGainWatts.ToString("F1") + " addedMortarContinuousWatts=0" +
                " playerPawnsControlled=" + defenders.Count(p => p?.Faction == Faction.OfPlayer));
            if (interiorJobs.Count > 0)
                P3Log.Message("INTERIOR_PAWNS", "map=" + map.uniqueID + " pawns=" + string.Join(" | ", interiorJobs));
        }

        // Disposable P5B probe: the test visitor waits, drafted, on the map
        // cell farthest from the perimeter, beyond the alarm range.
        public void DebugParkVisitorFar()
        {
            Pawn visitor = map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault();
            List<IntVec3> edge = perimeterCells.Count > 0 ? perimeterCells : defendedCells;
            if (visitor == null || edge.Count == 0)
            {
                P3Log.Message("P5B_STAGE_REJECT", "map=" + map.uniqueID + " visitor=" + (visitor != null));
                return;
            }
            List<IntVec3> cells = map.AllCells.Where(c => c.Standable(map) && c.GetEdifice(map) == null && !c.Fogged(map) &&
                    map.reachability.CanReachMapEdge(c, TraverseParms.For(visitor)))
                .OrderByDescending(c => edge.Min(e => e.DistanceToSquared(c))).Take(1).ToList();
            MoveVisitor(visitor, cells.Count == 0 ? IntVec3.Invalid : cells[0], "far");
        }

        // Disposable P5B probe: the test visitor stands drafted 25 cells
        // outside the perimeter of a side other than the defended one, inside
        // the alarm range.
        public void DebugApproachOtherSide()
        {
            Pawn visitor = map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault();
            // The side whose wall lies farthest from the visitor, so the move
            // is a clear switch of the attacked side.
            string side = new[] { "west", "north", "east", "south" }.Where(s => s != currentSector &&
                    perimeterSectors.Contains(s))
                .OrderByDescending(s => perimeterCells.Where((c, i) => perimeterSectors[i] == s)
                    .Min(c => c.DistanceToSquared(visitor?.Position ?? supportCenter)))
                .FirstOrDefault();
            if (visitor == null || side == null)
            {
                P3Log.Message("P5B_STAGE_REJECT", "map=" + map.uniqueID + " visitor=" + (visitor != null) + " side=none");
                return;
            }
            List<IntVec3> wall = perimeterCells.Where((c, i) => perimeterSectors[i] == side).ToList();
            IntVec3 middle = new IntVec3((int)wall.Average(c => c.x), 0, (int)wall.Average(c => c.z));
            IntVec3 outward = side == "west" ? IntVec3.West : side == "east" ? IntVec3.East :
                side == "north" ? IntVec3.North : IntVec3.South;
            IntVec3 target = (middle + outward * 20).ClampInsideMap(map);
            List<IntVec3> cells = map.AllCells.Where(c => c.Standable(map) && c.GetEdifice(map) == null &&
                    !InsideBounds(c) && c.DistanceToSquared(middle) > 100)
                .OrderBy(c => c.DistanceToSquared(target)).Take(1).ToList();
            MoveVisitor(visitor, cells.Count == 0 ? IntVec3.Invalid : cells[0], side);
        }

        private void MoveVisitor(Pawn visitor, IntVec3 cell, string label)
        {
            if (!cell.IsValid || !cell.Standable(map))
            {
                P3Log.Message("P5B_STAGE_REJECT", "map=" + map.uniqueID + " target=" + label + " no_cell");
                return;
            }
            visitor.jobs.StopAll();
            visitor.DeSpawn();
            GenSpawn.Spawn(visitor, cell, map);
            visitor.drafter.Drafted = true;
            List<IntVec3> edge = perimeterCells.Count > 0 ? perimeterCells : defendedCells;
            P3Log.Message("P5B_STAGE", "map=" + map.uniqueID + " target=" + label + " visitor=" + visitor.thingIDNumber +
                " cell=" + cell + " perimeterDistance=" + Math.Sqrt(edge.Min(e => e.DistanceToSquared(cell))).ToString("F0"));
        }

        // One line per defender: role, post and its sides, cell, job, rest,
        // and whether an idle defender stands at the support centre.
        public void DebugAuditGarrisonStates(string phase)
        {
            List<string> rows = new List<string>();
            int sleeping = 0, atCentre = 0, offDuty = 0;
            foreach (Pawn pawn in defenders.Where(p => p != null && p.Spawned && !p.Dead))
            {
                GarrisonRole role = AssignedRole(pawn);
                int index = assignedPawnIds.IndexOf(pawn.thingIDNumber);
                string post = index >= 0 && index < assignedPostIds.Count ? assignedPostIds[index] : string.Empty;
                int postIndex = postIds.IndexOf(post);
                string sides = postIndex >= 0 && postIndex < postSectors.Count ? postSectors[postIndex] : "-";
                bool asleep = pawn.CurJobDef == JobDefOf.LayDown;
                if (asleep) sleeping++;
                if (role == GarrisonRole.OffDuty) offDuty++;
                bool idleCentre = (role == GarrisonRole.OffDuty || role == GarrisonRole.Support || role == GarrisonRole.NeedsRelief) &&
                    pawn.Position.InHorDistOf(supportCenter, 2f) && !asleep;
                if (idleCentre) atCentre++;
                rows.Add(pawn.thingIDNumber + ":" + role + ":" + (post.Length == 0 ? "-" : post) + ":" + sides + ":" +
                    pawn.Position.x + "," + pawn.Position.z + ":" + (pawn.CurJobDef?.defName ?? "none") + ":rest=" +
                    ((pawn.needs?.rest?.CurLevelPercentage ?? 1f) * 100f).ToString("F0") + ":food=" +
                    ((pawn.needs?.food?.CurLevelPercentage ?? 1f) * 100f).ToString("F0"));
            }
            Pawn visitor = map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).FirstOrDefault();
            foreach (Building_TurretGun gun in mortars.OfType<Building_TurretGun>().Where(g => g.Spawned))
            {
                CompMannable crew = gun.TryGetComp<CompMannable>();
                Pawn manning = crew?.ManningPawn;
                P3Log.Message("P5B_MORTAR_AUDIT", "map=" + map.uniqueID + " gun=" + gun.thingIDNumber +
                    " manned=" + (crew?.MannedNow ?? false) + " by=" + (manning?.thingIDNumber.ToString() ?? "none") +
                    " verbAvailable=" + (gun.AttackVerb?.Available() ?? false) + " range=" + gun.AttackVerb?.verbProps.range +
                    " roofed=" + map.roofGrid.Roofed(gun.Position) + " current=" + gun.CurrentTarget +
                    " found=" + ((crew?.MannedNow ?? false) ? gun.TryFindNewTarget().ToString() : "unmanned") +
                    " visitor=" + (visitor == null ? "none" : visitor.Position + ":dist=" +
                        visitor.Position.DistanceTo(gun.Position).ToString("F0") + ":threatDisabled=" +
                        (manning != null && visitor.ThreatDisabled(manning)) + ":combatant=" + visitor.IsCombatant() +
                        ":thickRoof=" + (map.roofGrid.RoofAt(visitor.Position)?.isThickRoof ?? false) +
                        ":hostile=" + (manning != null && manning.HostileTo(visitor))));
            }
            // Lights and shelves of the settlement; a wall light must face a
            // wall-attachment support (vanilla Placeworker_AttachedToWall).
            List<Thing> fixtures = map.listerThings.AllThings.Where(t => t.Faction == faction && t.def.building != null &&
                (t.def.defName.Contains("Lamp") || t.def.defName.Contains("Shelf") || t.def.defName.Contains("Torch"))).ToList();
            int detached = fixtures.Count(t => t.def.building.isAttachment &&
                !((t.Position + GenAdj.CardinalDirections[t.Rotation.AsInt]).GetEdifice(map)?.def.building?.supportsWallAttachments ?? false));
            P3Log.Message("P5B_FIXTURE_AUDIT", "map=" + map.uniqueID + " " + string.Join(" ", fixtures.GroupBy(t => t.def.defName)
                .OrderBy(g => g.Key).Select(g => g.Key + "=" + g.Count() + (g.First().Stuff != null ? "(" +
                    string.Join("/", g.Select(t => t.Stuff.defName).Distinct().ToArray()) + ")" : "")).ToArray()) +
                " detachedWallLights=" + detached);
            List<Building_TurretGun> guns = map.listerThings.AllThings.OfType<Building_TurretGun>()
                .Where(g => g.Faction == faction && g.Spawned).ToList();
            P3Log.Message("P5B_GUN_AUDIT", "map=" + map.uniqueID + " guns=" + guns.Count + " " + string.Join(" ", guns
                .OrderBy(g => g.def.defName).ThenBy(g => g.Position.x).ThenBy(g => g.Position.z).Select(g => g.def.defName + "@" +
                    g.Position.x + "," + g.Position.z + ":power=" + (g.TryGetComp<CompPowerTrader>()?.PowerOn.ToString() ?? "none") +
                    ":hp=" + g.HitPoints + "/" + g.MaxHitPoints +
                    ":fuel=" + (g.TryGetComp<CompRefuelable>() is CompRefuelable fuel ? fuel.Fuel + "/" + fuel.Props.fuelCapacity : "none") +
                    ":crew=" + (g.TryGetComp<CompMannable>()?.ManningPawn?.thingIDNumber.ToString() ?? "-"))) +
                " shells=" + string.Join(",", map.listerThings.AllThings.Where(t => t.def.IsShell && t.Spawned)
                    .GroupBy(t => t.def.defName).Select(g => g.Key + ":" + g.Sum(t => t.stackCount))));
            List<PowerNet> allNets = map.listerThings.AllThings.Select(t => t.TryGetComp<CompPowerTrader>()?.PowerNet)
                .Where(n => n != null).Distinct().ToList();
            foreach (PowerNet net in allNets)
            {
                var powerComps = net.powerComps;
                P3Log.Message("P5B_POWER_NET_AUDIT", "map=" + map.uniqueID + " net=" + net.GetHashCode() +
                    " components=" + powerComps.Count + " producers=" + string.Join(",", powerComps
                        .Where(c => c.PowerOutput > 0 || c.parent.TryGetComp<CompPowerPlant>() != null)
                        .Select(c => c.parent.def.defName + "@" + c.parent.Position.x + "," + c.parent.Position.z +
                            ":out=" + c.PowerOutput.ToString("F0") + ":on=" + c.PowerOn +
                            (c.parent.TryGetComp<CompRefuelable>() is CompRefuelable f ? ":fuel=" + f.Fuel.ToString("F0") : ""))) +
                    " demand=" + powerComps.Where(c => c.Props.PowerConsumption > 0)
                        .Sum(c => c.Props.PowerConsumption).ToString("F0") +
                    " served=" + powerComps.Where(c => c.Props.PowerConsumption > 0 && c.PowerOn)
                        .Sum(c => -c.PowerOutput).ToString("F0") +
                    " gainW=" + (net.CurrentEnergyGainRate() / CompPower.WattsToWattDaysPerTick).ToString("F0") +
                    " batteries=" + string.Join(",", net.batteryComps.Select(b => b.parent.def.defName + "@" +
                        b.parent.Position.x + "," + b.parent.Position.z + ":stored=" + b.StoredEnergy.ToString("F0") +
                        "/" + b.Props.storedEnergyMax.ToString("F0"))) +
                    " stored=" + net.batteryComps.Sum(b => b.StoredEnergy).ToString("F0") +
                    " consumers=" + string.Join(",", powerComps.Where(c => c.Props.PowerConsumption > 0)
                        .Select(c => c.parent.def.defName + "@" + c.parent.Position.x + "," + c.parent.Position.z +
                            ":need=" + c.Props.PowerConsumption.ToString("F0") + ":out=" + (-c.PowerOutput).ToString("F0") +
                            ":on=" + c.PowerOn)));
            }
            P3Log.Message("P5B_GARRISON_AUDIT", "map=" + map.uniqueID + " phase=" + phase + " state=" + currentState +
                " sector=" + currentSector + " pending=" + (sectorCandidate.Length == 0 ? "-" : sectorCandidate + "@" + sectorCandidateSince) +
                " lastAssault=" + (lastAssaultTick == int.MinValue ? "never" : lastAssaultTick + ":" + lastAssaultTrigger) +
                " hour=" + GenLocalDate.HourOfDay(map) + " sleeping=" + sleeping + " offDuty=" + offDuty +
                " idleAtCentre=" + atCentre + " defenders=" + string.Join(" ", rows.ToArray()));
        }

        public void DebugBreachGate()
        {
            Building_Door door = gateCells.Select(c => c.IsValid ? c.GetEdifice(map) as Building_Door : null)
                .FirstOrDefault(d => d != null && !d.Destroyed);
            if (door == null) return;
            IntVec3 cell = door.Position;
            door.Destroy(DestroyMode.KillFinalize);
            P3Log.Message("SCENARIO_GATE_BREACH", "map=" + map.uniqueID + " cell=" + cell);
        }

        public void DebugInvalidateOuterPosts()
        {
            List<IntVec3> outer = postCells.Where((c, i) => i < postFlags.Count && (postFlags[i] & 3) == 0).ToList();
            List<Thing> cover = ownedThings.Where(t => t != null && t.Spawned &&
                IsDefensiveCoverThing(t) &&
                outer.Any(c => t.Position.AdjacentTo8WayOrInside(c))).ToList();
            foreach (Thing thing in cover) thing.Destroy(DestroyMode.KillFinalize);
            P3Log.Message("SCENARIO_INVALIDATE_OUTER", "map=" + map.uniqueID + " coverDestroyed=" + cover.Count);
        }

        public void DebugExhaustMortarAmmunition()
        {
            int destroyed = 0;
            foreach (Thing stock in operatingStocks.Where(t => t != null && !t.Destroyed &&
                (t.def.defName == "Shell_HighExplosive" || t.def.defName == "Shell_Incendiary")).ToList())
            {
                destroyed += stock.stackCount;
                stock.Destroy(DestroyMode.Vanish);
            }
            int unloaded = 0;
            foreach (Building_TurretGun gun in mortars.OfType<Building_TurretGun>())
            {
                CompChangeableProjectile projectile = gun.gun?.TryGetComp<CompChangeableProjectile>();
                unloaded += projectile?.loadedCount ?? 0;
                projectile?.LoadShell(null, 0);
            }
            P3Log.Message("SCENARIO_AMMO_EXHAUSTED", "map=" + map.uniqueID + " looseDestroyed=" + destroyed +
                " loadedRemoved=" + unloaded);
        }

        public void DebugRemoveMortarOperator()
        {
            Pawn pawn = defenders.FirstOrDefault(p => p != null && !p.Dead && AssignedRole(p) == GarrisonRole.MortarOperator);
            if (pawn == null) return;
            int id = pawn.thingIDNumber;
            pawn.Kill(null);
            P3Log.Message("SCENARIO_OPERATOR_REMOVED", "map=" + map.uniqueID + " pawn=" + id);
        }

        public void DebugCutPower()
        {
            Thing generator = ownedThings.FirstOrDefault(t => t != null && !t.Destroyed && t.def.defName == "WoodFiredGenerator");
            if (generator == null) return;
            int id = generator.thingIDNumber;
            generator.Destroy(DestroyMode.KillFinalize);
            P3Log.Message("SCENARIO_POWER_CUT", "map=" + map.uniqueID + " generator=" + id + " destroyed=True");
        }

        public void DebugDrainNeeds()
        {
            Pawn pawn = defenders.Where(p => p != null && p.Spawned && !p.Dead && !p.Downed &&
                AssignedRole(p) != GarrisonRole.MortarOperator).OrderByDescending(p => p.thingIDNumber).FirstOrDefault();
            if (pawn == null) return;
            if (pawn.needs?.food != null) pawn.needs.food.CurLevelPercentage = 0.1f;
            if (pawn.needs?.rest != null) pawn.needs.rest.CurLevelPercentage = 0.1f;
            P3Log.Message("SCENARIO_NEEDS_DRAINED", "map=" + map.uniqueID + " pawn=" + pawn.thingIDNumber);
        }

        internal bool Controls(Pawn pawn) => pawn != null && pawn.Spawned && pawn.Map == map && !pawn.Dead &&
            !pawn.Downed && pawn.Faction == faction && !pawn.IsPrisoner && !pawn.IsSlave && defenders.Contains(pawn);

        private void EnforceDefendedBounds(Lord lord)
        {
            foreach (Pawn pawn in lord.ownedPawns.Where(p => p != null && p.Spawned && !p.Dead && !p.Downed &&
                p.Faction == faction && !p.IsPrisoner && !p.IsSlave && defenders.Contains(p) &&
                !InsideBounds(p.Position)).OrderBy(p => p.thingIDNumber))
            {
                IntVec3 destination = AssignedPost(pawn);
                if (!destination.IsValid || !InsideBounds(destination) || !destination.Standable(map))
                    destination = innerFallback;
                if (!destination.IsValid || !InsideBounds(destination) || !destination.Standable(map))
                    destination = supportCenter;
                if (!destination.IsValid || !InsideBounds(destination) || !destination.Standable(map)) continue;
                Job recovery = JobMaker.MakeJob(JobDefOf.Goto, destination);
                recovery.expiryInterval = 600;
                recovery.checkOverrideOnExpire = true;
                pawn.jobs.StartJob(recovery, JobCondition.InterruptForced);
                P3Log.Message("BOUNDS_RECOVERY", "map=" + map.uniqueID + " pawn=" + pawn.thingIDNumber +
                    " role=" + AssignedRole(pawn) + " from=" + pawn.Position + " to=" + destination);
            }
        }

        private DefenderCandidate ToCandidate(Pawn pawn, IReadOnlyList<DefensivePost> posts)
        {
            ThingWithComps weapon = pawn.equipment?.Primary;
            Verb verb = pawn.TryGetAttackVerb(null, !pawn.IsColonist);
            float range = verb?.EffectiveRange ?? 0f;
            DefenderWeaponClass weaponClass = verb == null || verb.verbProps.IsMeleeAttack
                ? DefenderWeaponClass.Melee : range >= 24f ? DefenderWeaponClass.LongRanged : DefenderWeaponClass.ShortRanged;
            int index = assignedPawnIds.IndexOf(pawn.thingIDNumber);
            string previousPost = index >= 0 && index < assignedPostIds.Count ? assignedPostIds[index] : null;
            GarrisonRole? previousRole = index >= 0 && index < assignedRoles.Count ? (GarrisonRole?)assignedRoles[index] : null;
            int previousTick = index >= 0 && index < assignedTicks.Count ? assignedTicks[index] : int.MinValue;
            bool food = pawn.needs?.food != null && pawn.needs.food.CurLevelPercentage < 0.35f;
            bool rest = pawn.needs?.rest != null && (pawn.needs.rest.CurLevelPercentage < 0.35f ||
                pawn.needs.rest.Resting && pawn.needs.rest.CurLevelPercentage < 0.95f);
            bool tend = pawn.health?.HasHediffsNeedingTend() ?? false;
            IntVec3 position = pawn.Position;
            bool isMedic = IsMedic(pawn);
            bool isWorker = IsWorker(pawn);
            bool isPatient = IsPatient(pawn) && HealthAIUtility.ShouldSeekMedicalRest(pawn);
            var reachablePostIds = new List<string>();
            if (!isWorker && !isPatient)
            {
                TraverseParms traverse = TraverseParms.For(pawn);
                foreach (DefensivePost post in posts)
                {
                    if (post.IsValid && map.reachability.CanReach(position, ToCell(post.Cell), PathEndMode.OnCell, traverse))
                        reachablePostIds.Add(post.Id);
                    else if (post.Id == previousPost)
                        invalidPostRecoveries++;
                }
            }
            return new DefenderCandidate(pawn.thingIDNumber, weaponClass, (int)Math.Round(range),
                !isMedic && !isWorker && !isPatient && mortars.Any(GunAvailable) && weaponClass != DefenderWeaponClass.Melee,
                true, food, rest, tend, previousPost, previousRole, previousTick, new GridPoint(position.x, position.z),
                SmokePack(pawn) != null, !pawn.WorkTypeIsDisabled(WorkTypeDefOf.Doctor),
                pawn.needs?.rest?.CurLevelPercentage ?? 1f, reachablePostIds,
                isDedicatedMedic: isMedic, isCivilian: isWorker, isBedriddenPatient: isPatient);
        }

        private List<DefensivePost> RuntimePosts()
        {
            List<DefensivePost> result = new List<DefensivePost>();
            for (int i = 0; i < postIds.Count && i < postCells.Count && i < postFlags.Count; i++)
            {
                bool mortarPost = P3PostFlags.IsMortar(postFlags[i]);
                bool inner = P3PostFlags.IsInner(postFlags[i]);
                bool melee = P3PostFlags.IsMelee(postFlags[i]);
                Thing gun = GunForPost(postIds[i]);
                IntVec3 cell = mortarPost && gun != null && gun.Spawned ? gun.InteractionCell : postCells[i];
                bool cover = mortarPost || melee || HasDefensiveCover(cell);
                bool usable = cell.InBounds(map) && cell.Standable(map) && cell.GetEdifice(map) == null &&
                    cover && (!mortarPost || GunAvailable(gun));
                string[] sectors = postSectors[i].Split('|');
                result.Add(new DefensivePost(postIds[i], sectors[0], new GridPoint(cell.x, cell.z),
                    P3PostFlags.MinimumRange(postFlags[i]), P3PostFlags.MaximumRange(postFlags[i]),
                    cover, true, usable && InsideBounds(cell),
                    mortarPost, inner, usable, sectors));
            }
            return result;
        }

        private void ApplyAssignments(Lord lord, GarrisonPlan plan)
        {
            Dictionary<int, Tuple<string, int, int>> previous = assignedPawnIds.Select((id, i) => new { id, i })
                .ToDictionary(x => x.id, x => Tuple.Create(
                    x.i < assignedPostIds.Count ? assignedPostIds[x.i] : string.Empty,
                    x.i < assignedRoles.Count ? assignedRoles[x.i] : -1,
                    x.i < assignedTicks.Count ? assignedTicks[x.i] : GenTicks.TicksGame));
            assignedPawnIds.Clear();
            assignedPostIds.Clear();
            assignedDestinations.Clear();
            assignedRoles.Clear();
            assignedTicks.Clear();
            foreach (GarrisonAssignment assignment in plan.Assignments)
            {
                Pawn pawn = lord.ownedPawns.FirstOrDefault(p => p.thingIDNumber == assignment.DefenderId);
                if (pawn == null) continue;
                assignedPawnIds.Add(assignment.DefenderId);
                assignedPostIds.Add(assignment.PostId);
                assignedDestinations.Add(ToCell(assignment.Destination));
                assignedRoles.Add((int)assignment.Role);
                Tuple<string, int, int> old;
                bool retained = previous.TryGetValue(assignment.DefenderId, out old) &&
                    old.Item1 == assignment.PostId && old.Item2 == (int)assignment.Role;
                assignedTicks.Add(retained ? old.Item3 : assignment.AssignedTick);
                if (old != null && old.Item1 != assignment.PostId) reassignmentCount++;
                DutyDef duty = DutyFor(assignment.Role);
                pawn.mindState.duty = new PawnDuty(duty, ToCell(assignment.Destination),
                    assignment.Role == GarrisonRole.RangedPost ? 7f : 4f);
                Pawn currentTarget = pawn.CurJob?.targetA.Thing as Pawn;
                bool currentTargetIsHostile = IsActiveHostile(currentTarget);
                if (assignment.Role == GarrisonRole.InteriorResponder && old?.Item2 != (int)GarrisonRole.InteriorResponder &&
                    !currentTargetIsHostile)
                    pawn.jobs.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
                else if (old?.Item2 == (int)GarrisonRole.InteriorResponder &&
                    assignment.Role != GarrisonRole.InteriorResponder && currentTargetIsHostile &&
                    compoundRegionCells.Contains(currentTarget.Position))
                    pawn.jobs.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
                if (assignment.Role == GarrisonRole.NeedsRelief && old?.Item2 != (int)GarrisonRole.NeedsRelief &&
                    (pawn.CurJobDef == JobDefOf.Wait_Combat || pawn.CurJobDef == JobDefOf.Wait ||
                        pawn.CurJobDef == JobDefOf.LayDown && !(pawn.CurJob.targetA.Thing is Building_Bed)))
                    pawn.jobs.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
                if (IsSuicideBomber(pawn)) continue;
                bool keepSleeping = assignment.Role == GarrisonRole.CivilianWorker || assignment.Role == GarrisonRole.SickPatient
                    || (assignment.Role == GarrisonRole.NeedsRelief && (Standby(plan.State) || pawn.health.HasHediffsNeedingTend()));
                if (pawn.CurJobDef == JobDefOf.LayDown && !keepSleeping)
                    pawn.jobs.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
                if (pawn.CurJobDef == JobDefOf.ManTurret &&
                    (assignment.Role != GarrisonRole.MortarOperator || pawn.CurJob.targetA.Thing != GunForPost(assignment.PostId)))
                {
                    // Duty changes must also release the old native gun
                    // reservation; don't wait 3600 ticks on the wrong mortar.
                    Thing carried = pawn.carryTracker?.CarriedThing;
                    if (carried != null && (carried.def.IsShell || carried.def.defName == "ReinforcedBarrel") &&
                        !operatingStocks.Contains(carried)) operatingStocks.Add(carried);
                    pawn.jobs.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
                }
            }
        }

        private void UpdateIncendiaryGate(Lord lord, bool threatPresent)
        {
            List<Thing> incendiary = operatingStocks.Where(t => t != null && !t.Destroyed &&
                t.def.defName == "Shell_Incendiary").ToList();
            bool safe = threatPresent && IncendiarySafe();
            incendiarySafe = safe;
            foreach (Thing stock in incendiary)
            {
                bool forbidden = lord.extraForbiddenThings.Contains(stock);
                if (!safe && !forbidden) lord.extraForbiddenThings.Add(stock);
                else if (safe && forbidden) lord.extraForbiddenThings.Remove(stock);
            }
        }

        private bool IncendiarySafe()
        {
            List<Pawn> threats = map.mapPawns.AllPawnsSpawned.Where(p => IsActiveHostile(p)).ToList();
            if (threats.Count == 0) return false;
            foreach (Pawn threat in threats)
            {
                if (defenders.Any(p => p != null && p.Spawned && p.Position.InHorDistOf(threat.Position, 15f))) return false;
                if (ownedThings.OfType<Building>().Any(b => b != null && b.Spawned && b.Position.InHorDistOf(threat.Position, 15f)))
                    return false;
            }
            return true;
        }

        private static DutyDef DutyFor(GarrisonRole role)
        {
            if (role == GarrisonRole.MortarOperator) return RBDefOf.RB_P3_ManMortar;
            if (role == GarrisonRole.Support) return RBDefOf.RB_P3_Support;
            if (role == GarrisonRole.NeedsRelief) return RBDefOf.RB_P3_Relief;
            if (role == GarrisonRole.InnerFallback) return RBDefOf.RB_P3_InnerFallback;
            if (role == GarrisonRole.OffDuty) return RBDefOf.RB_P3_OffDuty;
            if (role == GarrisonRole.InteriorResponder) return RBDefOf.RB_P3_InteriorResponse;
            if (role == GarrisonRole.CivilianWorker) return RBDefOf.RB_P3_CivilianWorker;
            if (role == GarrisonRole.SickPatient) return RBDefOf.RB_P3_Patient;
            return RBDefOf.RB_P3_DefendPost;
        }

        public Job TryGiveCivilianJob(Pawn pawn)
        {
            if (!Controls(pawn) || IsSuicideBomber(pawn)) return null;
            bool threatNow = !Standby(currentState);
            if (threatNow)
            {
                Job repairOrWall = TryGiveBreachRepairOrWallJob(pawn);
                if (repairOrWall != null) return repairOrWall;
                if (!OffDutyCellAllowed(pawn.Position) || !pawn.Position.Roofed(map))
                {
                    IntVec3 safe = OffDutyRoot(pawn);
                    if (safe.IsValid && safe != pawn.Position && RouteAvoidingInteriorDanger(pawn, safe, 120))
                        return JobMaker.MakeJob(JobDefOf.Goto, safe);
                }
                return null;
            }

            // Peaceful routine: cook, clean, refuel generators/stoves, repair, haul within safe bounds.
            WorkTypeDef cookingWt = DefDatabase<WorkTypeDef>.GetNamedSilentFail("Cooking");
            if (cookingWt == null || !pawn.WorkTypeIsDisabled(cookingWt))
            {
                WorkGiver_DoBill cook = DefDatabase<WorkGiverDef>.GetNamedSilentFail("DoBillsCook")?.Worker as WorkGiver_DoBill;
                if (cook != null)
                {
                    foreach (Thing t in ownedThings.Where(x => x != null && x.Spawned && x.def.defName.IndexOf("Stove", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        if (cook.HasJobOnThing(pawn, t))
                        {
                            Job j = cook.JobOnThing(pawn, t);
                            if (SupportJobSafe(pawn, j)) return j;
                        }
                    }
                }
            }

            WorkGiver_CleanFilth clean = DefDatabase<WorkGiverDef>.GetNamedSilentFail("CleanFilth")?.Worker as WorkGiver_CleanFilth;
            if (clean != null && !pawn.WorkTypeIsDisabled(WorkTypeDefOf.Cleaning))
            {
                foreach (IntVec3 c in compoundRegionCells.Take(64))
                {
                    List<Thing> things = c.GetThingList(map);
                    for (int i = 0; i < things.Count; i++)
                    {
                        if (things[i] is Filth f && clean.HasJobOnThing(pawn, f))
                        {
                            Job j = clean.JobOnThing(pawn, f);
                            if (SupportJobSafe(pawn, j)) return j;
                        }
                    }
                }
            }
            return null;
        }

        private void CancelUnsafeNoncombatJobs(IEnumerable<Pawn> active)
        {
            foreach (Pawn pawn in active)
            {
                GarrisonRole role = AssignedRole(pawn);
                Job currentJob = pawn.CurJob;
                if (currentJob == null) continue;
                // A sentry can return fire from its current tile. Let its normal expiry retry withdrawal.
                if (currentJob.def == JobDefOf.Wait_Combat)
                {
                    currentJob.canUseRangedWeapon = CanFireWhileHolding(pawn);
                    continue;
                }
                if (role == GarrisonRole.InteriorResponder || interiorDangerCells.Count == 0 || IsSuicideBomber(pawn)) continue;
                bool combatRole = role == GarrisonRole.RangedPost || role == GarrisonRole.InnerFallback;
                Pawn hostileTarget = currentJob.targetA.Thing as Pawn;
                bool pursuing = combatRole && IsActiveHostile(hostileTarget);
                if (pursuing ? TargetAllowed(pawn, hostileTarget) : SupportJobSafe(pawn, currentJob)) continue;
                string job = currentJob.def.defName;
                pawn.jobs.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
                P3Log.Message("INTERIOR_JOB_WITHDRAW", "map=" + map.uniqueID + " pawn=" + pawn.thingIDNumber +
                    " role=" + role + " job=" + job);
            }
        }

        private bool AssignmentsChanged(GarrisonPlan plan)
        {
            if (plan.Assignments.Count != assignedPawnIds.Count) return true;
            foreach (GarrisonAssignment assignment in plan.Assignments)
            {
                int index = assignedPawnIds.IndexOf(assignment.DefenderId);
                if (index < 0 || index >= assignedPostIds.Count || index >= assignedRoles.Count ||
                    assignedPostIds[index] != assignment.PostId || assignedRoles[index] != (int)assignment.Role) return true;
            }
            return false;
        }

        private string ThreatSector()
        {
            Pawn threat = map.mapPawns.AllPawnsSpawned.Where(p => IsActiveHostile(p))
                .OrderBy(p => p.Position.DistanceToSquared(supportCenter)).FirstOrDefault();
            if (threat == null) return "north";
            int dx = threat.Position.x - supportCenter.x;
            int dz = threat.Position.z - supportCenter.z;
            return Math.Abs(dx) > Math.Abs(dz) ? (dx < 0 ? "west" : "east") : (dz < 0 ? "south" : "north");
        }

        private HashSet<GridPoint> RuntimeOpaqueCells() => new HashSet<GridPoint>(map.listerThings.AllThings
            .Where(t => t.Spawned && t is Building && t.def.Fillage == FillCategory.Full)
            .Select(t => new GridPoint(t.Position.x, t.Position.z)));

        private GridPoint ChooseReserveStage(Pawn pawn, string sector, IReadOnlyCollection<GridPoint> opaque)
        {
            IntVec3[] directions = { new IntVec3(0, 0, 1), new IntVec3(1, 0, 0),
                new IntVec3(0, 0, -1), new IntVec3(-1, 0, 0) };
            List<IntVec3> targets = perimeterCells.Where((c, i) => perimeterSectors[i] == sector).ToList();
            IntVec3 target = targets.Count == 0 ? supportCenter : targets
                .OrderBy(c => c.DistanceToSquared(supportCenter)).First();
            IEnumerable<IntVec3> staging = compoundRegionCells.Count > 0 ? compoundRegionCells : interiorCells;
            IntVec3? found = staging.Where(c => c.InBounds(map) && c.Standable(map) &&
                    c.GetEdifice(map) == null && !postCells.Contains(c) && !gateCells.Contains(c) &&
                    directions.Count(d =>
                    {
                        IntVec3 next = c + d;
                        return next.InBounds(map) && interiorCells.Contains(next) && next.Standable(map) &&
                            next.GetEdifice(map) == null;
                    }) >= 3)
                .OrderBy(c => c.DistanceToSquared(target)).ThenBy(c => c.DistanceToSquared(supportCenter))
                .Take(64).Where(c => ResponseRouteAllowed(pawn, supportCenter, c, opaque).Allowed)
                .Cast<IntVec3?>().FirstOrDefault();
            IntVec3 stage = found ?? supportCenter;
            if (!stage.IsValid || !InsideBounds(stage)) stage = supportCenter;
            return new GridPoint(stage.x, stage.z);
        }

        private void UpgradeLegacyPerimeterPosts()
        {
            if (postIds == null || postSectors == null || postCells == null || postFlags == null ||
                postAccessGates == null || postSectors.Count != postIds.Count ||
                postCells.Count != postIds.Count || postFlags.Count != postIds.Count ||
                postAccessGates.Count != postIds.Count) return;
            int originalCount = postIds.Count, renamed = 0, added = 0;
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < originalCount; i++)
            {
                if (seen.Add(postIds[i])) continue;
                string unique = postIds[i] + "-" + postCells[i].x + "-" + postCells[i].z;
                if (!seen.Add(unique)) continue;
                postIds[i] = unique;
                renamed++;
            }
            HashSet<GridPoint> cover = new HashSet<GridPoint>(ownedThings.Where(t => t != null && t.Spawned &&
                IsDefensiveCoverThing(t))
                .Select(t => new GridPoint(t.Position.x, t.Position.z)));
            int fieldRoutes = 0;
            IntVec3[] cardinals = { new IntVec3(0, 0, 1), new IntVec3(1, 0, 0),
                new IntVec3(0, 0, -1), new IntVec3(-1, 0, 0) };
            IntVec3? fieldEntry = gateCells.Where(g => g.IsValid && cardinals.Any(d =>
                    fieldRegionCells.Contains(g + d)))
                .OrderBy(g => g.DistanceToSquared(supportCenter)).Cast<IntVec3?>().FirstOrDefault();
            if (fieldEntry.HasValue)
                for (int i = 0; i < originalCount; i++)
                    if (postIds[i].StartsWith("field-outer-", StringComparison.Ordinal) &&
                        postAccessGates[i] != fieldEntry.Value)
                    { postAccessGates[i] = fieldEntry.Value; fieldRoutes++; }
            for (int i = 0; i < originalCount; i++)
            {
                if (!postIds[i].StartsWith("perimeter-", StringComparison.Ordinal) ||
                    !postAccessGates[i].IsValid || !postCells[i].IsValid) continue;
                foreach (GridPoint candidate in P4BApproachDefensePlanner.RecoverLegacySlots(
                    new GridPoint(postAccessGates[i].x, postAccessGates[i].z),
                    new GridPoint(postCells[i].x, postCells[i].z), cover))
                {
                    IntVec3 cell = ToCell(candidate);
                    if (postCells.Contains(cell) || !InsideBounds(cell) || !cell.Standable(map) ||
                        cell.GetEdifice(map) != null) continue;
                    string id = "perimeter-" + postSectors[i].Split('|')[0] + "-" + candidate.X + "-" + candidate.Z;
                    if (!seen.Add(id)) continue;
                    postIds.Add(id); postSectors.Add(postSectors[i]); postCells.Add(cell);
                    postAccessGates.Add(postAccessGates[i]); postFlags.Add(P3PostFlags.SecondaryScreen(postFlags[i]));
                    added++;
                }
            }
            if (renamed > 0 || added > 0 || fieldRoutes > 0)
                P3Log.Message("POST_INVENTORY_UPGRADE", "map=" + map.uniqueID + " old=" + originalCount +
                    " renamed=" + renamed + " added=" + added + " fieldRoutes=" + fieldRoutes +
                    " total=" + postIds.Count);
        }

        internal IntVec3 ServiceWaypoint(Pawn pawn, Thing target, PathEndMode mode)
        {
            var opaque = RuntimeOpaqueCells();
            var candidates = target.OccupiedRect().ExpandedBy(1).Cells.Where(c => c != pawn.Position && InsideBounds(c) &&
                c.Standable(map) && ReachabilityImmediate.CanReachImmediate(c, target, map, mode, pawn))
                .OrderBy(c => c.DistanceToSquared(pawn.Position)).ToArray();
            foreach (IntVec3 cell in candidates)
            {
                var route = ResponseRouteAllowed(pawn, pawn.Position, cell, opaque, P3DefenderRoute.MaximumServiceExteriorCells);
                if (route.Allowed) { SmokeForServiceLeg(pawn, route); return cell; }
            }
            foreach (IntVec3 cell in candidates)
            {
                foreach (IntVec3 gate in gateCells.Concat(postAccessGates)
                    .Where(c => c.IsValid && InsideBounds(c) && c.Standable(map)).Distinct()
                    .OrderBy(c => c.DistanceToSquared(cell)))
                {
                    var next = ResponseWaypoint(pawn, cell, opaque, gate);
                    if (next.HasValue && ToCell(next.Value) != pawn.Position)
                    {
                        SmokeForServiceLeg(pawn, ResponseRouteAllowed(pawn, pawn.Position, ToCell(next.Value), opaque));
                        return ToCell(next.Value);
                    }
                }
            }
            var enemies = map.mapPawns.AllPawnsSpawned.Where(p => IsActiveHostile(p, requireStanding: true))
                .Select(p => new GridPoint(p.Position.x, p.Position.z)).ToArray();
            var detour = P3DefenderRoute.ServiceDetour(new GridPoint(pawn.Position.x, pawn.Position.z),
                candidates.Select(c => new GridPoint(c.x, c.z)), c => ToCell(c).Standable(map),
                (from, to) =>
                {
                    using (PawnPath path = map.pathFinder.FindPathNow(ToCell(from), ToCell(to), TraverseParms.For(pawn), null, PathEndMode.OnCell))
                        return path.Found ? path.NodesReversed.AsEnumerable().Reverse()
                            .Select(c => new GridPoint(c.x, c.z)).ToArray() : new GridPoint[0];
                }, defendedCells.Select(c => new GridPoint(c.x, c.z)).ToArray(),
                interiorCells.Select(c => new GridPoint(c.x, c.z)).ToArray(), enemies, opaque,
                P3DefenderRoute.MaximumServiceExteriorCells);
            if (detour.HasValue)
            {
                SmokeForServiceLeg(pawn, ResponseRouteAllowed(pawn, pawn.Position, ToCell(detour.Value), opaque,
                    P3DefenderRoute.MaximumServiceExteriorCells));
                return ToCell(detour.Value);
            }
            return IntVec3.Invalid;
        }

        internal void ServiceFailed(Pawn pawn, Job job, string stage)
        {
            Thing target = job.targetA.Thing;
            if (target == null) return;
            serviceRetry.Failed(pawn.thingIDNumber, target.thingIDNumber, GenTicks.TicksGame);
            var opaque = RuntimeOpaqueCells();
            string routes = string.Join("|", target.OccupiedRect().ExpandedBy(1).Cells
                .Where(c => InsideBounds(c) && c.Standable(map))
                .Select(c => c + ":" + ResponseRouteAllowed(pawn, pawn.Position, c, opaque).Reason));
            P3Log.Message("SERVICE_RETRY_DEFERRED", "map=" + map.uniqueID + " pawn=" + pawn.thingIDNumber +
                " position=" + pawn.Position + " target=" + target.thingIDNumber + " stage=" + stage +
                " fuel=" + job.targetB + " retryTicks=" + P3ServiceRetry.Delay + " routes=" + routes);
        }

        private CompApparelReloadable SmokePack(Pawn pawn) => pawn.apparel?.WornApparel
            .Where(a => a.def.defName == "Apparel_SmokepopBelt")
            .Select(a => a.TryGetComp<CompApparelReloadable>()).FirstOrDefault(c => c != null && c.RemainingCharges > 0);

        private void SmokeForServiceLeg(Pawn pawn, P3DefenderRouteAudit route)
        {
            // Smoke supplements an already bounded approved leg; it never
            // grants permission for a long exposed transfer or new technology.
            if (!route.Allowed || route.Exterior == 0 || route.Exposed == 0 ||
                pawn.Position.AnyGas(map, GasType.BlindSmoke)) return;
            var pack = SmokePack(pawn);
            if (pack == null || !pack.CanBeUsed(out string reason)) return;
            int before = pack.RemainingCharges;
            Verb_SmokePop.Pop(pack);
            P3Log.Message("LOGISTICS_SMOKE", "map=" + map.uniqueID + " pawn=" + pawn.thingIDNumber +
                " charges=" + before + "->" + pack.RemainingCharges + " exterior=" + route.Exterior + " exposed=" + route.Exposed);
        }

        public void DebugLogisticsSmoke()
        {
            if (!RealisticBases.Diagnostics.P4DQuestDebugActions.Disposable) throw new InvalidOperationException("Disposable profile only");
            Pawn pawn = defenders.Where(Controls).OrderByDescending(p => AssignedRole(p) == GarrisonRole.Support)
                .FirstOrDefault(p => SmokePack(p) != null) ?? throw new InvalidOperationException("No funded legal smoke pack");
            var pack = SmokePack(pawn); int before = pack.RemainingCharges;
            SmokeForServiceLeg(pawn, new P3DefenderRouteAudit(true, "disposable_exposed_leg_probe", 2, 1, 1));
            P3Log.Message("LOGISTICS_SMOKE_PROBE", "pawn=" + pawn.thingIDNumber + " charges=" + before + "->" +
                pack.RemainingCharges + " blindSmoke=" + pawn.Position.AnyGas(map, GasType.BlindSmoke) + " extraSupply=False");
            map.GetComponent<RealisticBases.Diagnostics.P4ETurretProbe>().ObserveSmoke(pawn);
        }

        private GridPoint? ResponseWaypoint(Pawn pawn, IntVec3 destination, IReadOnlyCollection<GridPoint> opaque, IntVec3? serviceGate = null)
        {
            IntVec3 gate = serviceGate ?? AssignedAccessGate(pawn);
            var enemies = map.mapPawns.AllPawnsSpawned.Where(p => IsActiveHostile(p, requireStanding: true))
                .Select(p => new GridPoint(p.Position.x, p.Position.z)).ToArray();
            return P3DefenderRoute.NextWaypoint(new GridPoint(pawn.Position.x, pawn.Position.z),
                new GridPoint(destination.x, destination.z), new GridPoint(supportCenter.x, supportCenter.z),
                gate.IsValid ? new GridPoint(gate.x, gate.z) : (GridPoint?)null,
                gateCells.Concat(postAccessGates).Where(c => c.IsValid && InsideBounds(c) && c.Standable(map))
                    .Select(c => new GridPoint(c.x, c.z)),
                (from, to) =>
                {
                    if (!InsideBounds(ToCell(from)) || !InsideBounds(ToCell(to))) return new GridPoint[0];
                    using (PawnPath path = map.pathFinder.FindPathNow(ToCell(from), ToCell(to), TraverseParms.For(pawn), null, PathEndMode.OnCell))
                        return path.Found ? path.NodesReversed.AsEnumerable().Reverse().Select(c => new GridPoint(c.x, c.z)).ToArray()
                            : new GridPoint[0];
                }, defendedCells.Select(c => new GridPoint(c.x, c.z)).ToArray(),
                interiorCells.Select(c => new GridPoint(c.x, c.z)).ToArray(), enemies, opaque);
        }

        private P3DefenderRouteAudit ResponseRouteAllowed(Pawn pawn, IntVec3 from, IntVec3 destination,
            IReadOnlyCollection<GridPoint> opaque, int maximumExterior = P3DefenderRoute.MaximumExteriorCells)
        {
            if (pawn == null || !from.InBounds(map) || !destination.InBounds(map) ||
                !InsideBounds(from) || !InsideBounds(destination))
                return P3DefenderRoute.Audit(new GridPoint[0], new GridPoint[0], new GridPoint[0],
                    new GridPoint[0], new GridPoint[0]);
            using (PawnPath path = map.pathFinder.FindPathNow(from, destination, TraverseParms.For(pawn),
                null, PathEndMode.OnCell))
            {
                if (!path.Found) return P3DefenderRoute.Audit(new GridPoint[0], new GridPoint[0],
                    new GridPoint[0], new GridPoint[0], new GridPoint[0]);
                List<GridPoint> cells = path.NodesReversed.AsEnumerable().Reverse()
                    .Select(c => new GridPoint(c.x, c.z)).ToList();
                List<GridPoint> enemies = map.mapPawns.AllPawnsSpawned.Where(p => IsActiveHostile(p, requireStanding: true))
                    .Select(p => new GridPoint(p.Position.x, p.Position.z)).ToList();
                return P3DefenderRoute.Audit(cells, defendedCells.Select(c => new GridPoint(c.x, c.z)).ToList(),
                    interiorCells.Select(c => new GridPoint(c.x, c.z)).ToList(), enemies, opaque,
                    maximumExterior: maximumExterior);
            }
        }

        private static bool Standby(GarrisonState state) => state == GarrisonState.Routine || state == GarrisonState.Watch;

        // Alarm range from the perimeter, in cells.
        private const int AssaultApproachCells = 35;
        // A hostile action counts for this many ticks after it happened.
        private const int AssaultSignalTicks = 600;

        // The first hostile action this refresh, or null: either side fired
        // (the garrison's first mortar shell counts even when it misses), a
        // hostile was hit, a resident was harmed, the perimeter took damage,
        // or a hostile came within the alarm range of the perimeter.
        private string AssaultTrigger(List<Pawn> residents, List<Pawn> enemies, int now)
        {
            if (mortars.Concat(ownedThings).OfType<Building_Turret>().Any(g => g.Spawned &&
                    g.AttackVerb != null && g.AttackVerb.LastShotTick > 0 &&
                    now - g.AttackVerb.LastShotTick < AssaultSignalTicks) ||
                residents.Any(p => p.mindState != null && p.mindState.lastAttackTargetTick > 0 &&
                    now - p.mindState.lastAttackTargetTick < AssaultSignalTicks)) return "garrison_fired";
            if (enemies.Any(e => e.mindState != null && e.mindState.lastAttackTargetTick > 0 &&
                now - e.mindState.lastAttackTargetTick < AssaultSignalTicks)) return "hostile_fired";
            if (residents.Any(p => p.mindState != null && now - p.mindState.lastHarmTick < AssaultSignalTicks))
                return "resident_harmed";
            if (enemies.Any(e => e.mindState != null && now - e.mindState.lastHarmTick < AssaultSignalTicks))
                return "hostile_hit";
            if (perimeterLastHitTicks.Any(t => t >= 0 && now - t < AssaultSignalTicks)) return "perimeter_hit";
            List<IntVec3> edge = perimeterCells.Count > 0 ? perimeterCells : defendedCells;
            const int range = AssaultApproachCells * AssaultApproachCells;
            if (enemies.Any(e => edge.Any(c => (c.x - e.Position.x) * (c.x - e.Position.x) +
                (c.z - e.Position.z) * (c.z - e.Position.z) <= range))) return "approach";
            return null;
        }

        private string ObserveThreatSector(bool hostileThreat)
        {
            if (perimeterCells.Count == 0) return ThreatSector();
            List<GridPoint> enemies = map.mapPawns.AllPawnsSpawned.Where(p => IsActiveHostile(p, requireStanding: true))
                .Select(p => new GridPoint(p.Position.x, p.Position.z)).ToList();
            for (int i = 0; i < perimeterCells.Count; i++)
            {
                IntVec3 cell = perimeterCells[i];
                int current = cell.GetEdifice(map)?.HitPoints ?? 0;
                int previous = perimeterHitPoints[i];
                if (previous > 0 && current == 0) perimeterLastBreachTicks[i] = GenTicks.TicksGame;
                else if (previous == 0 && current > 0) perimeterLastBreachTicks[i] = -1;
                if (hostileThreat && previous > current && enemies.Any(e =>
                    (e.X - cell.x) * (e.X - cell.x) + (e.Z - cell.z) * (e.Z - cell.z) <= 55 * 55))
                {
                    perimeterLastHitTicks[i] = GenTicks.TicksGame;
                    perimeterLastHitDamage[i] = previous - current;
                }
                perimeterHitPoints[i] = current;
            }
            List<P3PerimeterSegment> segments = new List<P3PerimeterSegment>();
            List<P3PerimeterObservation> observations = new List<P3PerimeterObservation>();
            for (int i = 0; i < perimeterCells.Count; i++)
            {
                GridPoint cell = new GridPoint(perimeterCells[i].x, perimeterCells[i].z);
                segments.Add(new P3PerimeterSegment(cell, perimeterSectors[i],
                    (P3PerimeterRegion)perimeterRegions[i], perimeterGates[i]));
                if (perimeterLastHitTicks[i] >= 0)
                    observations.Add(new P3PerimeterObservation(cell, perimeterLastHitTicks[i], false,
                        perimeterLastHitDamage[i]));
                if (perimeterLastBreachTicks[i] >= 0)
                    observations.Add(new P3PerimeterObservation(cell, perimeterLastBreachTicks[i], true, 0));
            }
            P3SectorThreat first = P3PerimeterThreat.Rank(GenTicks.TicksGame, segments, observations,
                enemies, currentSector).FirstOrDefault();
            currentThreatSeverity = first?.Score ?? 0;
            return first == null || first.Score == 0 ? ThreatSector() : first.Sector;
        }

        private GarrisonRole AssignedRole(Pawn pawn)
        {
            int index = assignedPawnIds.IndexOf(pawn.thingIDNumber);
            return index >= 0 && index < assignedRoles.Count ? (GarrisonRole)assignedRoles[index] : GarrisonRole.GateReserve;
        }

        private IntVec3 AssignedPost(Pawn pawn)
        {
            int index = assignedPawnIds.IndexOf(pawn.thingIDNumber);
            if (index < 0 || index >= assignedPostIds.Count) return IntVec3.Invalid;
            int post = postIds.IndexOf(assignedPostIds[index]);
            return post >= 0 && post < postCells.Count ? postCells[post] : IntVec3.Invalid;
        }

        private IntVec3 AssignedAccessGate(Pawn pawn)
        {
            int index = assignedPawnIds.IndexOf(pawn.thingIDNumber);
            if (index < 0 || index >= assignedPostIds.Count) return IntVec3.Invalid;
            int post = postIds.IndexOf(assignedPostIds[index]);
            return post >= 0 && post < postAccessGates.Count ? postAccessGates[post] : IntVec3.Invalid;
        }

        private IntVec3 AssignedDestination(Pawn pawn)
        {
            int index = assignedPawnIds.IndexOf(pawn.thingIDNumber);
            return index >= 0 && index < assignedDestinations.Count ? assignedDestinations[index] : IntVec3.Invalid;
        }

        internal bool InsideBounds(IntVec3 cell) => defendedCells != null && defendedCells.Count > 0
            ? defendedCells.Contains(cell)
            : boundsMin.IsValid && cell.x >= boundsMin.x && cell.z >= boundsMin.z &&
                cell.x < boundsMin.x + boundsWidth && cell.z < boundsMin.z + boundsHeight;

        private int CountStock(string defName) => operatingStocks.Concat(defenders.Where(p => p != null && p.Spawned)
                .Select(p => p.carryTracker?.CarriedThing)).Where(t => t != null && !t.Destroyed && t.def.defName == defName)
            .Distinct().Sum(t => t.stackCount);

        private Thing GunForPost(string postId)
        {
            int index = mortarPostIds.IndexOf(postId);
            return index >= 0 && index < mortars.Count ? mortars[index] : null;
        }

        private Thing AssignedMortar(Pawn pawn)
        {
            int index = assignedPawnIds.IndexOf(pawn.thingIDNumber);
            return index >= 0 && index < assignedPostIds.Count ? GunForPost(assignedPostIds[index]) : null;
        }

        private bool GunAvailable(Thing gun)
        {
            if (!(gun is Building_Turret turret) || !gun.Spawned || gun.Destroyed) return false;
            if (turret is Building_TurretGun vanillaTurret)
            {
                CompChangeableProjectile shell = vanillaTurret.gun?.TryGetComp<CompChangeableProjectile>();
                CompRefuelable barrel = gun.TryGetComp<CompRefuelable>();
                bool NearbyStock(string defName) => operatingStocks.Any(t => t != null && t.Spawned &&
                    t.def.defName == defName && t.Position.InHorDistOf(gun.Position, 40f) &&
                    map.reachability.CanReach(gun.InteractionCell, t, PathEndMode.OnCell, TraverseParms.For(TraverseMode.PassDoors)));
                bool CarriedStock(string defName) => defenders.Any(p => p != null && p.Spawned && AssignedMortar(p) == gun &&
                    p.CurJobDef == JobDefOf.ManTurret && p.carryTracker?.CarriedThing?.def.defName == defName);
                bool available(string defName) => NearbyStock(defName) || CarriedStock(defName);
                TurretAmmoFacts providerMortar = RealisticBasesApi.ResolveTurretAmmo(gun.def, gun.def.building?.turretGunDef, gun.def.techLevel);
                bool hasShell = shell?.LoadedShell != null ||
                    (providerMortar != null && providerMortar.MortarShells.Count > 0
                        ? providerMortar.MortarShells.Any(s => available(s.defName))
                        : available("Shell_HighExplosive") || incendiarySafe && available("Shell_Incendiary"));
                return hasShell &&
                    (Find.Storyteller.difficulty.classicMortars || barrel == null || barrel.HasFuel || available("ReinforcedBarrel"));
            }
            return CeTurretHasAmmoOrStock(turret);
        }

        private bool CeTurretHasAmmoOrStock(Building_Turret turret)
        {
            if (turret == null || !turret.Spawned || turret.Destroyed) return false;
            Thing gunThing = turret.GetType().GetProperty("Gun")?.GetValue(turret) as Thing
                ?? turret.GetType().GetField("gun")?.GetValue(turret) as Thing;
            ThingWithComps host = (gunThing as ThingWithComps) ?? turret;
            ThingComp ammoComp = host?.AllComps?.FirstOrDefault(c => c != null && c.GetType().Name == "CompAmmoUser");
            if (ammoComp == null) return true;
            if (ammoComp.GetType().GetProperty("UseAmmo")?.GetValue(ammoComp) is bool useAmmo && !useAmmo) return true;
            if (ammoComp.GetType().GetProperty("CurMagCount")?.GetValue(ammoComp) is int cur && cur > 0) return true;
            ThingDef curAmmo = ammoComp.GetType().GetProperty("CurrentAmmo")?.GetValue(ammoComp) as ThingDef;
            if (curAmmo == null) return false;
            return map.listerThings.ThingsOfDef(curAmmo).Any(t => t != null && t.Spawned && t.Position.InHorDistOf(turret.Position, 40f));
        }

        private string MortarLoadedShell()
        {
            if (mortar is Building_TurretGun turret)
            {
                CompChangeableProjectile projectile = turret.gun?.TryGetComp<CompChangeableProjectile>();
                return projectile?.LoadedShell == null ? "none" : projectile.LoadedShell.defName + "x" + projectile.loadedCount;
            }
            if (mortar is Building_Turret ceTurret)
            {
                Thing gunThing = ceTurret.GetType().GetProperty("Gun")?.GetValue(ceTurret) as Thing;
                ThingWithComps host = (gunThing as ThingWithComps) ?? ceTurret;
                ThingComp ammoComp = host?.AllComps?.FirstOrDefault(c => c != null && c.GetType().Name == "CompAmmoUser");
                if (ammoComp != null)
                {
                    ThingDef curAmmo = ammoComp.GetType().GetProperty("CurrentAmmo")?.GetValue(ammoComp) as ThingDef;
                    int cur = ammoComp.GetType().GetProperty("CurMagCount")?.GetValue(ammoComp) is int c ? c : 0;
                    return curAmmo == null ? "none" : curAmmo.defName + "x" + cur;
                }
            }
            return "none";
        }

        private static bool IsDefensiveCoverThing(Thing t)
        {
            if (t?.def == null) return false;
            string n = t.def.defName;
            return n == "Sandbags" || n == "Barricade" || n == "CE_Embrasure";
        }

        private bool HasDefensiveCover(IntVec3 cell)
        {
            if (ownedThings.Any(t => t != null && t.Spawned && IsDefensiveCoverThing(t) && t.Position.AdjacentTo8WayOrInside(cell)))
                return true;
            if (map == null || !cell.InBounds(map)) return false;
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    IntVec3 c = new IntVec3(cell.x + dx, 0, cell.z + dz);
                    if (!c.InBounds(map)) continue;
                    Building edifice = c.GetEdifice(map);
                    if (edifice != null && edifice.Spawned && (faction == null || edifice.Faction == faction) && IsDefensiveCoverThing(edifice))
                        return true;
                }
            }
            return false;
        }

        private static IntVec3 ToCell(GridPoint point) => new IntVec3(point.X, 0, point.Z);
    }

    internal static class P3Log
    {
        internal const string Prefix = "[RealisticBases:P3]";

        internal static void Message(string eventName, string details) =>
            Log.Message(Prefix + " event=" + eventName + " tick=" + GenTicks.TicksGame + " " + details);

        internal static void Error(string eventName, string details) =>
            Log.Error(Prefix + " event=" + eventName + " tick=" + GenTicks.TicksGame + " " + details);
    }
}
