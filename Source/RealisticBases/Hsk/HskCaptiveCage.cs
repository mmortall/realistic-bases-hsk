using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RealisticBases.Core;
using RimWorld;
using RimWorld.BaseGen;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RealisticBasesHSK
{
    // A cage with a living captive. Not a Building_Casket: vanilla would offer its own "open" order, show who is inside
    // and add the cage to its corpse cage pool.
    public sealed class Building_CaptiveCage : Building, IThingHolderWithDrawnPawn, IThingHolderTickable
    {
        private ThingOwner<Pawn> innerContainer;
        private Graphic topGraphic;

        public Building_CaptiveCage()
        {
            innerContainer = new ThingOwner<Pawn>(this, oneStackOnly: true);
        }

        public Pawn Captive => innerContainer.Count > 0 ? innerContainer[0] : null;

        // Captives do not starve or bleed before anyone reaches them.
        public bool ShouldTickContents => false;

        public float HeldPawnDrawPos_Y => AltitudeLayer.BuildingOnTop.AltitudeFor();
        public float HeldPawnBodyAngle => 0f;
        public PawnPosture HeldPawnPosture => PawnPosture.Standing;

        public ThingOwner GetDirectlyHeldThings() => innerContainer;

        public void GetChildHolders(List<IThingHolder> outChildren) =>
            ThingOwnerUtility.AppendThingHoldersFromThings(outChildren, innerContainer);

        public void DropCaptive()
        {
            innerContainer.TryDropAll(Position, Map, ThingPlaceMode.Near);
            DirtyMapMesh(Map);
        }

        public override void Destroy(DestroyMode mode = DestroyMode.Vanish)
        {
            Map map = Map;
            IntVec3 cell = Position;
            Pawn captive = Captive;
            base.Destroy(mode);
            if (captive != null && map != null && (mode == DestroyMode.Deconstruct || mode == DestroyMode.KillFinalize))
            {
                // Still a captive: the same orders stay available.
                innerContainer.TryDropAll(cell, map, ThingPlaceMode.Near);
                map.GetComponent<CaptiveMapComponent>()?.held.Add(captive);
            }
            innerContainer.ClearAndDestroyContents();
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Deep.Look(ref innerContainer, "innerContainer", this);
        }

        public override string GetInspectString()
        {
            string text = base.GetInspectString();
            string line = Captive == null ? "RB_CageEmpty".Translate() : "RB_CageCaptive".Translate(HskCaptives.FactionName(Captive));
            return text.NullOrEmpty() ? line : text + "\n" + line;
        }

        public override void DynamicDrawPhaseAt(DrawPhase phase, Vector3 drawLoc, bool flip = false)
        {
            Captive?.Drawer.renderer.DynamicDrawPhaseAt(phase,
                Position.ToVector3ShiftedWithAltitude(AltitudeLayer.BuildingOnTop) + def.building.gibbetCorposeDrawOffset,
                Rot4.South, neverAimWeapon: true);
            base.DynamicDrawPhaseAt(phase, drawLoc, flip);
        }

        protected override void DrawAt(Vector3 drawLoc, bool flip = false)
        {
            base.DrawAt(drawLoc, flip);
            topGraphic ??= def.building.gibbetCageTopGraphicData.GraphicColoredFor(this);
            topGraphic.Draw(Position.ToVector3ShiftedWithAltitude(AltitudeLayer.Item), Rot4.North, this);
        }

        public override void Notify_ColorChanged()
        {
            topGraphic = null;
            base.Notify_ColorChanged();
        }
    }

    public sealed class FloatMenuOptionProvider_Captive : FloatMenuOptionProvider
    {
        protected override bool Drafted => true;
        protected override bool Undrafted => true;
        protected override bool Multiselect => false;
        protected override bool RequiresManipulation => true;

        public override IEnumerable<FloatMenuOption> GetOptionsFor(Thing clickedThing, FloatMenuContext context) =>
            Options(clickedThing, context);

        public override IEnumerable<FloatMenuOption> GetOptionsFor(Pawn clickedPawn, FloatMenuContext context) =>
            Options(clickedPawn, context);

        private static IEnumerable<FloatMenuOption> Options(Thing target, FloatMenuContext context)
        {
            Pawn captive = HskCaptives.CaptiveOf(target);
            if (captive == null) yield break;
            string faction = HskCaptives.FactionName(captive);
            yield return Option("RB_FreeCaptive".Translate(faction), RBDefOf.RB_FreeCaptive, target, context);
            yield return Option("RB_SeizeCaptive".Translate(faction), RBDefOf.RB_SeizeCaptive, target, context);
        }

        private static FloatMenuOption Option(string label, JobDef jobDef, Thing target, FloatMenuContext context)
        {
            Pawn pawn = context.FirstSelectedPawn;
            if (!pawn.CanReach(target, PathEndMode.Touch, Danger.Deadly))
                return new FloatMenuOption(label + ": " + "NoPath".Translate().CapitalizeFirst(), null);
            return FloatMenuUtility.DecoratePrioritizedTask(new FloatMenuOption(label,
                () => pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(jobDef, target), JobTag.Misc), MenuOptionPriority.High), pawn, target);
        }
    }

    public sealed class JobDriver_OpenCaptive : JobDriver
    {
        private const int OpenTicks = 300;

        public override bool TryMakePreToilReservations(bool errorOnFailed) =>
            pawn.Reserve(job.targetA, job, 1, -1, null, errorOnFailed);

        protected override IEnumerable<Toil> MakeNewToils()
        {
            this.FailOnDespawnedOrNull(TargetIndex.A);
            this.FailOn(() => HskCaptives.CaptiveOf(TargetThingA) == null);
            yield return Toils_Goto.GotoThing(TargetIndex.A, PathEndMode.Touch);
            yield return Toils_General.Wait(OpenTicks, TargetIndex.A).WithProgressBarToilDelay(TargetIndex.A)
                .FailOnCannotTouch(TargetIndex.A, PathEndMode.Touch);
            yield return Toils_General.DoAtomic(delegate
            {
                if (job.def == RBDefOf.RB_SeizeCaptive) HskCaptives.Seize(TargetThingA, pawn);
                else HskCaptives.Release(TargetThingA, pawn);
            });
        }
    }

    // Vanilla fills up to 6 cages per settlement or camp with corpses of slaves killed on the spot. Keep its placement
    // rules, but place 1-3 cages and leave most captives alive.
    [HarmonyPatch(typeof(SymbolResolver_TerrorBuildings))]
    internal static class TerrorBuildingsPatch
    {
        private const float LivingChance = 0.8f;
        private const float MaxCorpseAgeDays = 20f;
        private static int cagesLeft;

        [HarmonyPrefix, HarmonyPatch(nameof(SymbolResolver_TerrorBuildings.Resolve))]
        private static void ResolvePrefix() =>
            cagesLeft = HskCaptives.IsCamp(BaseGen.globalSettings.map) ? Rand.RangeInclusive(1, 2) : Rand.RangeInclusive(2, 3);

        // Vanilla calls this for indoor spots first, then for outdoor ones.
        [HarmonyPrefix, HarmonyPatch("SpawnBuildings")]
        private static bool SpawnBuildingsPrefix(List<IntVec3> potentialSpots, int buildingCount, Map map, ResolveParams rp,
            List<IntVec3> usedSpots)
        {
            ThingDef captiveCage = DefDatabase<ThingDef>.GetNamedSilentFail("RB_CaptiveCage");
            if (captiveCage == null) return true;
            for (int i = Mathf.Min(buildingCount, cagesLeft); i > 0 && potentialSpots.Count > 0; i--)
            {
                IntVec3 spot = potentialSpots.MaxBy(c => usedSpots.Count == 0 ? 0f : usedSpots.Min(u => u.DistanceTo(c)));
                potentialSpots.Remove(spot);
                Thing cage = MakeCage(captiveCage, map, rp.faction);
                if (cage == null) return false;
                usedSpots.Add(spot);
                cagesLeft--;
                ResolveParams cageParams = rp;
                cageParams.singleThingToSpawn = cage;
                cageParams.rect = CellRect.SingleCell(spot);
                BaseGen.symbolStack.Push("thing", cageParams);
            }
            return false;
        }

        private static Thing MakeCage(ThingDef captiveCage, Map map, Faction captor)
        {
            Pawn captive = HskCaptives.Generate(captor, map);
            if (captive == null) return null;
            ThingDef corpseCage = DefDatabase<ThingDef>.GetNamedSilentFail("GibbetCage");
            if (corpseCage != null && !Rand.Chance(LivingChance))
            {
                var gibbet = (Building_Casket)ThingMaker.MakeThing(corpseCage, BaseGenUtility.CheapStuffFor(corpseCage, captor));
                captive.Kill(null, null);
                Corpse corpse = captive.Corpse;
                int age = (int)(Rand.Range(0f, MaxCorpseAgeDays) * GenDate.TicksPerDay);
                corpse.Age += age;
                CompRottable rot = corpse.GetComp<CompRottable>();
                if (rot != null) rot.RotProgress += age;
                gibbet.TryAcceptThing(corpse);
                return gibbet;
            }
            HskCaptives.ApplyCondition(captive, HskCaptives.IsCamp(map));
            captive.guest.SetGuestStatus(captor, GuestStatus.Prisoner);
            Thing cage = ThingMaker.MakeThing(captiveCage, BaseGenUtility.CheapStuffFor(captiveCage, captor));
            cage.SetFaction(captor);
            ((Building_CaptiveCage)cage).GetDirectlyHeldThings().TryAdd(captive);
            return cage;
        }
    }
}
