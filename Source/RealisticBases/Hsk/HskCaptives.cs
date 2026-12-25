using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RealisticBases.Core;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RealisticBasesHSK
{
    public enum CaptiveOutcome { Join, Thanks, Reward, Treatment, Flee, Attack }

    // Captives held in cages (vanilla camps and settlements) and in Realistic Bases jails: who they are and what
    // happens when the player frees or seizes them.
    public static class HskCaptives
    {
        private const float HalvingDistanceTiles = 12f;
        private const float MinDistanceWeight = 0.01f;
        private const float MaxFighterPower = 110f;
        private const float JoinAfterTreatmentChance = 0.6f;
        private const int NoAidGoodwillTicks = 60000 * 5;

        public static bool IsCamp(Map map) => !(map?.Parent is Settlement || map?.Parent is DestroyedSettlement);

        // ---- Who is held ----

        // Any faction can be held: nearer ones more often (never below 1%), and mostly those behind the captor in technology.
        public static float FactionWeight(Faction faction, Faction captor, float distanceTiles)
        {
            float distance = Mathf.Max(MinDistanceWeight, Mathf.Pow(0.5f, distanceTiles / HalvingDistanceTiles));
            TechLevel own = faction.def.techLevel, theirs = captor.def.techLevel;
            return distance * (own < theirs ? 1f : own == theirs ? 0.4f : 0.08f);
        }

        public static Faction PickFaction(Faction captor, PlanetTile tile)
        {
            Find.FactionManager.GetFactions(allowHidden: false, allowDefeated: false, allowNonHumanlike: false)
                .Where(f => !f.IsPlayer && f != captor && !f.temporary)
                .TryRandomElementByWeight(f => FactionWeight(f, captor, NearestSettlementDistance(f, tile)), out Faction result);
            return result;
        }

        private static float NearestSettlementDistance(Faction faction, PlanetTile tile)
        {
            float best = float.MaxValue;
            if (!tile.Valid) return best;
            foreach (Settlement s in Find.WorldObjects.Settlements)
                if (s.Faction == faction && s.Tile.Layer == tile.Layer)
                    best = Mathf.Min(best, Find.WorldGrid.ApproxDistanceInTiles(tile, s.Tile));
            return best;
        }

        private static PawnKindDef PickKind(Faction faction)
        {
            List<PawnGroupMaker> makers = faction.def.pawnGroupMakers ?? new List<PawnGroupMaker>();
            float roll = Rand.Value;
            IEnumerable<PawnGenOption> options =
                roll < 0.2f ? makers.SelectMany(m => m.traders ?? new List<PawnGenOption>()) :
                roll < 0.6f ? makers.SelectMany(m => m.options ?? new List<PawnGenOption>()) :
                Enumerable.Empty<PawnGenOption>();
            if (options.Where(o => o.kind?.RaceProps != null && o.kind.RaceProps.Humanlike && !o.kind.factionLeader
                    && (o.kind.pawnGroupDevelopmentStage ?? DevelopmentalStage.Adult) == DevelopmentalStage.Adult
                    && o.kind.titleRequired == null && o.kind.titleSelectOne.NullOrEmpty() && o.kind.combatPower <= MaxFighterPower)
                .TryRandomElementByWeight(o => o.selectionWeight, out PawnGenOption option))
                return option.kind;
            return faction.def.basicMemberKind ?? PawnKindDefOf.Villager;
        }

        public static Pawn Generate(Faction captor, Map map)
        {
            Faction faction = PickFaction(captor, map.Tile);
            if (faction == null) return null;
            Pawn pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PickKind(faction), faction,
                PawnGenerationContext.NonPlayer, map.Tile, forceGenerateNewPawn: true, allowPregnant: false, allowFood: false));
            DressInRags(pawn);
            return pawn;
        }

        private static void DressInRags(Pawn pawn)
        {
            pawn.equipment?.DestroyAllEquipment();
            pawn.inventory?.DestroyAll();
            if (pawn.apparel == null) return;
            pawn.apparel.DestroyAll();
            HskGarrisonRoles.TryWearFromPool(pawn, new[] { "Apparel_Pants" }, pawn.thingIDNumber, TechLevel.Industrial);
            HskGarrisonRoles.TryWearFromPool(pawn, new[] { "Apparel_BasicShirt", "Apparel_TribalA" }, pawn.thingIDNumber + 1, TechLevel.Industrial);
            foreach (Apparel rag in pawn.apparel.WornApparel)
                rag.HitPoints = Mathf.Max(1, Mathf.RoundToInt(rag.MaxHitPoints * Rand.Range(0.2f, 0.5f)));
            pawn.Drawer?.renderer?.SetAllGraphicsDirty();
        }

        // Camp captives are often hurt and starved; settlement ones are mostly healthy.
        public static void ApplyCondition(Pawn pawn, bool camp)
        {
            if (Rand.Chance(camp ? 0.5f : 0.15f)) AddWounds(pawn);
            if (Rand.Chance(camp ? 0.6f : 0.15f))
            {
                Hediff hunger = HediffMaker.MakeHediff(HediffDefOf.Malnutrition, pawn);
                hunger.Severity = Rand.Range(0.15f, 0.45f);
                pawn.health.AddHediff(hunger);
            }
        }

        // Light cuts on limbs and torso: they need tending but do not kill or cripple.
        private static void AddWounds(Pawn pawn)
        {
            List<BodyPartRecord> parts = pawn.health.hediffSet.GetNotMissingParts(depth: BodyPartDepth.Outside)
                .Where(p => p.def.GetMaxHealth(pawn) >= 20f).ToList();
            for (int i = Rand.RangeInclusive(2, 3); i > 0 && parts.Count > 0; i--)
            {
                BodyPartRecord part = parts.RandomElement();
                parts.Remove(part);
                Hediff cut = HediffMaker.MakeHediff(HediffDefOf.Cut, pawn, part);
                cut.Severity = Rand.Range(3f, 6f);
                pawn.health.AddHediff(cut, part);
            }
        }

        // ---- Orders ----

        // The captive a player's order on this thing would reach, or null.
        public static Pawn CaptiveOf(Thing thing)
        {
            if (thing is Building_CaptiveCage cage) return cage.Captive;
            return thing is Pawn { Dead: false, Spawned: true } pawn && pawn.IsPrisoner && !pawn.IsPrisonerOfColony
                && pawn.Map.GetComponent<CaptiveMapComponent>()?.held.Contains(pawn) == true ? pawn : null;
        }

        private static Pawn TakeOut(Thing holder)
        {
            Pawn captive = CaptiveOf(holder);
            if (captive == null) return null;
            if (holder is Building_CaptiveCage cage) cage.DropCaptive();
            captive.MapHeld?.GetComponent<CaptiveMapComponent>()?.held.Remove(captive);
            return captive.Spawned && !captive.Dead ? captive : null;
        }

        public static void Release(Thing holder, Pawn freer)
        {
            Pawn captive = TakeOut(holder);
            if (captive != null) ApplyOutcome(captive, freer, RollOutcome(captive, IsCamp(captive.Map)));
        }

        public static void Seize(Thing holder, Pawn captor)
        {
            Pawn captive = TakeOut(holder);
            if (captive == null) return;
            Faction faction = captive.Faction;
            MakePrisonerOfColony(captive);
            TaleRecorder.RecordTale(TaleDefOf.Captured, captor, captive);
            captor.records.Increment(RecordDefOf.PeopleCaptured);
            // Slavery needs Ideology; without it the captive stays a prisoner.
            if (ModsConfig.IdeologyActive) GenGuest.TryEnslavePrisoner(captor, captive);
            ApplySeizurePenalty(captive, faction);
        }

        // Not Pawn_GuestTracker.CapturedBy: that makes the captive's faction hostile at once.
        private static void MakePrisonerOfColony(Pawn pawn) => pawn.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);

        public static void ApplySeizurePenalty(Pawn captive, Faction faction)
        {
            int change = ChangeGoodwill(faction, -Rand.RangeInclusive(1, 5));
            Current.Game.GetComponent<SeizedCaptivesGameComponent>().penalties[captive] = -change;
            Messages.Message("RB_CaptiveSeized".Translate(captive.LabelShortCap, FactionName(faction), change.ToStringWithSign()),
                captive, MessageTypeDefOf.NeutralEvent);
        }

        // Letting a seized captive go returns part of what the seizure cost, always less than all of it.
        internal static void NotifyReleased(Pawn pawn)
        {
            if (Current.Game?.GetComponent<SeizedCaptivesGameComponent>() is not { } seized
                || !seized.penalties.Remove(pawn, out int penalty)) return;
            BlockVanillaGoodwill(pawn);
            Faction faction = pawn.SlaveFaction ?? pawn.Faction;
            int change = penalty > 1 ? ChangeGoodwill(faction, Rand.RangeInclusive(1, penalty - 1)) : 0;
            if (change != 0)
                Messages.Message("RB_SeizedReleased".Translate(pawn.LabelShortCap, FactionName(faction), change.ToStringWithSign()),
                    pawn, MessageTypeDefOf.PositiveEvent);
        }

        // Vanilla adds its own, larger goodwill when a released pawn reaches the map edge.
        private static void BlockVanillaGoodwill(Pawn pawn) =>
            pawn.mindState.noAidRelationsGainUntilTick = Find.TickManager.TicksGame + NoAidGoodwillTicks;

        private static int ChangeGoodwill(Faction faction, int change)
        {
            if (faction == null || !faction.CanChangeGoodwillFor(Faction.OfPlayer, change)) return 0;
            int before = faction.GoodwillWith(Faction.OfPlayer);
            // Not TryAffectGoodwillWith: vanilla and Better Relationship Value (in the pack) both rescale its amount.
            FactionRelation relation = faction.RelationWith(Faction.OfPlayer);
            relation.baseGoodwill = Mathf.Clamp(relation.baseGoodwill + change, -100, 100);
            Faction.OfPlayer.RelationWith(faction).baseGoodwill = relation.baseGoodwill;
            faction.Notify_GoodwillSituationsChanged(Faction.OfPlayer, true, null, null);
            return faction.GoodwillWith(Faction.OfPlayer) - before;
        }

        public static string FactionName(Pawn pawn) => FactionName(pawn.Faction);

        private static string FactionName(Faction faction) => faction?.NameColored.Resolve() ?? "RB_NoFaction".Translate().Resolve();

        // ---- Outcomes ----

        public static Dictionary<CaptiveOutcome, float> OutcomeWeights(Pawn captive, bool camp)
        {
            var weights = new Dictionary<CaptiveOutcome, float>
            {
                [CaptiveOutcome.Join] = camp ? 20f : 15f,
                [CaptiveOutcome.Thanks] = camp ? 20f : 30f,
                [CaptiveOutcome.Reward] = camp ? 10f : 15f,
                [CaptiveOutcome.Treatment] = camp ? 30f : 20f,
                [CaptiveOutcome.Flee] = camp ? 10f : 12f,
                [CaptiveOutcome.Attack] = camp ? 10f : 8f
            };
            if (captive.Faction != null && captive.Faction.HostileTo(Faction.OfPlayer))
            {
                weights[CaptiveOutcome.Thanks] -= weights[CaptiveOutcome.Attack];
                weights[CaptiveOutcome.Attack] *= 2f;
            }
            return weights;
        }

        private static CaptiveOutcome RollOutcome(Pawn captive, bool camp) =>
            OutcomeWeights(captive, camp).RandomElementByWeight(p => p.Value).Key;

        public static void ApplyOutcome(Pawn captive, Pawn freer, CaptiveOutcome outcome)
        {
            switch (outcome)
            {
                case CaptiveOutcome.Join:
                    // Held as a guest-prisoner while the player decides, so nobody shoots at them.
                    MakePrisonerOfColony(captive);
                    AskToJoin(captive, freer);
                    break;
                case CaptiveOutcome.Thanks:
                    ThankAndLeave(captive);
                    break;
                case CaptiveOutcome.Reward:
                    GiveReward(captive);
                    break;
                case CaptiveOutcome.Treatment:
                    if (!captive.health.HasHediffsNeedingTend()) AddWounds(captive);
                    if (!captive.health.HasHediffsNeedingTend()) { ThankAndLeave(captive); break; }
                    MakePrisonerOfColony(captive);
                    captive.Map.GetComponent<CaptiveMapComponent>().AddPatient(captive, freer);
                    Say("RB_CaptiveNeedsTreatment", captive, MessageTypeDefOf.NeutralEvent);
                    break;
                case CaptiveOutcome.Flee:
                    Leave(captive);
                    Say("RB_CaptiveFlees", captive, MessageTypeDefOf.NeutralEvent);
                    break;
                case CaptiveOutcome.Attack:
                    captive.guest.SetGuestStatus(null);
                    captive.mindState.mentalStateHandler.TryStartMentalState(MentalStateDefOf.Berserk, null, forced: true,
                        forceWake: true, transitionSilently: true);
                    Say("RB_CaptiveAttacks", captive, MessageTypeDefOf.ThreatSmall);
                    break;
            }
        }

        internal static void FinishTreatment(Pawn captive, Pawn freer)
        {
            if (Rand.Chance(JoinAfterTreatmentChance)) AskToJoin(captive, freer);
            else ThankAndLeave(captive);
        }

        private static void Say(string key, Pawn captive, MessageTypeDef type) =>
            Messages.Message(key.Translate(captive.LabelShortCap, FactionName(captive)), captive, type);

        private static void AskToJoin(Pawn captive, Pawn freer)
        {
            string skills = captive.skills == null ? "" : captive.skills.skills.Where(s => !s.TotallyDisabled)
                .OrderByDescending(s => s.Level).Take(4).Select(s => s.def.skillLabel.CapitalizeFirst() + " " + s.Level).ToCommaList();
            string traits = captive.story?.traits?.allTraits.Select(t => t.LabelCap).ToCommaList() ?? "";
            var node = new DiaNode("RB_CaptiveJoinText".Translate(captive.LabelShortCap, FactionName(captive),
                captive.ageTracker.AgeBiologicalYears, captive.KindLabel, skills, traits));
            node.options.Add(new DiaOption("RB_CaptiveJoinAccept".Translate())
            {
                resolveTree = true,
                action = () => AcceptJoin(captive, freer)
            });
            node.options.Add(new DiaOption("RB_CaptiveJoinDecline".Translate())
            {
                resolveTree = true,
                action = () => DeclineJoin(captive)
            });
            Find.WindowStack.Add(new Dialog_NodeTree(node, delayInteractivity: true, title: "RB_CaptiveJoinTitle".Translate()));
        }

        public static void AcceptJoin(Pawn captive, Pawn freer)
        {
            if (captive.DestroyedOrNull() || captive.Dead) return;
            RecruitUtility.Recruit(captive, Faction.OfPlayer, freer);
            Say("RB_CaptiveJoined", captive, MessageTypeDefOf.PositiveEvent);
        }

        public static void DeclineJoin(Pawn captive)
        {
            if (captive.DestroyedOrNull() || captive.Dead) return;
            Leave(captive);
            Say("RB_CaptiveDeclined", captive, MessageTypeDefOf.NeutralEvent);
        }

        private static void ThankAndLeave(Pawn captive)
        {
            // Permanent enemies cannot be won over.
            if (captive.Faction == null || !captive.Faction.CanChangeGoodwillFor(Faction.OfPlayer, 1))
            {
                GiveReward(captive);
                return;
            }
            int change = ChangeGoodwill(captive.Faction, Rand.RangeInclusive(2, 7));
            Leave(captive);
            Messages.Message("RB_CaptiveThanks".Translate(captive.LabelShortCap, FactionName(captive), change.ToStringWithSign()),
                captive, MessageTypeDefOf.PositiveEvent);
        }

        private static void GiveReward(Pawn captive)
        {
            Thing reward = MakeReward();
            GenPlace.TryPlaceThing(reward, captive.Position, captive.Map, ThingPlaceMode.Near);
            Leave(captive);
            Messages.Message("RB_CaptiveReward".Translate(captive.LabelShortCap, FactionName(captive), reward.LabelCap),
                new LookTargets(reward), MessageTypeDefOf.PositiveEvent);
        }

        private static Thing MakeReward()
        {
            ThingDef def = null;
            int count = 0;
            switch (Rand.Range(0, 3))
            {
                case 0: def = ThingDefOf.MedicineHerbal; count = Rand.RangeInclusive(6, 12); break;
                case 1: def = ThingDefOf.Pemmican; count = Rand.RangeInclusive(40, 80); break;
            }
            if (def == null) { def = ThingDefOf.Silver; count = Rand.RangeInclusive(100, 300); }
            Thing thing = ThingMaker.MakeThing(def);
            thing.stackCount = Mathf.Min(count, def.stackLimit);
            return thing;
        }

        // A released prisoner of the colony walks off the map and is nobody's target meanwhile.
        internal static void Leave(Pawn captive)
        {
            MakePrisonerOfColony(captive);
            BlockVanillaGoodwill(captive);
            captive.guest.Released = true;
            captive.jobs?.EndCurrentJob(JobCondition.InterruptForced);
        }
    }

    // What seizing each captive cost, until they are released.
    public sealed class SeizedCaptivesGameComponent : GameComponent
    {
        public Dictionary<Pawn, int> penalties = new Dictionary<Pawn, int>();
        private List<Pawn> tmpPawns;
        private List<int> tmpPenalties;

        public SeizedCaptivesGameComponent(Game game) { }

        public override void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.Saving) penalties.RemoveAll(p => p.Key.DestroyedOrNull() || p.Key.Dead);
            Scribe_Collections.Look(ref penalties, "penalties", LookMode.Reference, LookMode.Value, ref tmpPawns, ref tmpPenalties);
            penalties ??= new Dictionary<Pawn, int>();
        }
    }

    [HarmonyPatch(typeof(Pawn), nameof(Pawn.Notify_Released))]
    internal static class SeizedReleasePatch
    {
        private static void Postfix(Pawn __instance) => HskCaptives.NotifyReleased(__instance);
    }

    // Prisoners who can be freed on the map, and freed ones waiting to be tended.
    public sealed class CaptiveMapComponent : MapComponent
    {
        private const int CheckInterval = 250;
        private const int PatienceTicks = 60000;

        private sealed class Patient : IExposable
        {
            public Pawn pawn;
            public Pawn freer;
            public int leaveTick;

            public void ExposeData()
            {
                Scribe_References.Look(ref pawn, "pawn");
                Scribe_References.Look(ref freer, "freer");
                Scribe_Values.Look(ref leaveTick, "leaveTick");
            }
        }

        public List<Pawn> held = new List<Pawn>();
        private List<Patient> patients = new List<Patient>();

        public CaptiveMapComponent(Map map) : base(map) { }

        public void AddPatient(Pawn pawn, Pawn freer) => patients.Add(new Patient
            { pawn = pawn, freer = freer, leaveTick = Find.TickManager.TicksGame + PatienceTicks });

        public override void MapComponentTick()
        {
            if (patients.Count > 0 && Find.TickManager.TicksGame % CheckInterval == 0) CheckPatients();
        }

        public override void MapRemoved() => CheckPatients();

        public void CheckPatients()
        {
            for (int i = patients.Count - 1; i >= 0; i--)
            {
                Patient p = patients[i];
                if (p.pawn.DestroyedOrNull() || p.pawn.Dead || !p.pawn.IsPrisonerOfColony)
                {
                    patients.RemoveAt(i);
                }
                else if (!p.pawn.Spawned || p.pawn.Map != map)
                {
                    // Carried off as a prisoner instead of being freed.
                    patients.RemoveAt(i);
                    if (p.pawn.IsCaravanMember()) HskCaptives.ApplySeizurePenalty(p.pawn, p.pawn.Faction);
                }
                else if (!p.pawn.health.HasHediffsNeedingTend())
                {
                    patients.RemoveAt(i);
                    HskCaptives.FinishTreatment(p.pawn, p.freer);
                }
                else if (Find.TickManager.TicksGame >= p.leaveTick)
                {
                    patients.RemoveAt(i);
                    HskCaptives.Leave(p.pawn);
                }
            }
        }

        public override void ExposeData()
        {
            Scribe_Collections.Look(ref held, "held", LookMode.Reference);
            Scribe_Collections.Look(ref patients, "patients", LookMode.Deep);
            if (Scribe.mode != LoadSaveMode.PostLoadInit) return;
            held = held?.Where(p => p != null).ToList() ?? new List<Pawn>();
            patients = patients?.Where(p => p?.pawn != null).ToList() ?? new List<Patient>();
        }
    }
}
