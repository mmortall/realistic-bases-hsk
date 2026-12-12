using System;
using System.Collections.Generic;
using System.Linq;
using RealisticBases.Api;
using RealisticBases.Core;
using RealisticBases.Planning;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RealisticBases.Persistence
{
    public sealed class P0SettlementState : IExposable, IThingHolder
    {
        public int settlementId = -1;
        public int generationCount;
        public int woodRemaining = -1;
        public bool markerWallDestroyed;
        public bool defeated;
        public string factionDefName;
        public List<int> pawnIds = new List<int>();
        public string proceduralLayoutSeed;
        public string proceduralLayoutPlanner;
        public string proceduralLayoutDigest;
        public string proceduralFinishDigest;
        // -1 = unassigned, 0 = retain an already-generated legacy four-resident plan.
        public int ordinaryWealthPercent = -1;
        // Persisted ISettlementSizingProvider result so revisits keep their planned roster and budget.
        public bool sizingResolved;
        public int sizingResidents = -1;
        public int sizingEquipmentBudget = -1;
        public int sizingDefenseAllowancePercent = -1;
        // P5 operating-reserve remainder recorded at the last map unload.
        public List<string> reserveKeys = new List<string>();
        public List<int> reserveRemaining = new List<int>();
        public int reserveLedgerTick = -1;
        // Sole owner only while off-map; on-map allocated reserves are references
        // in P5ReserveState. These actual Things are never recreated from counts.
        public ThingOwner<Thing> allocatedReserves;
        // P5.4 encounter archive, written before native teardown. Residents stay
        // native world pawns (pinned against discard); only their IDs are kept.
        public List<int> residentArchive = new List<int>();
        public int residentArchiveTick = -1;
        public string assetArchiveLayout;
        public List<P5AssetState> assetArchive = new List<P5AssetState>();
        // Buildings of that layout absent at unload (destroyed, deconstructed or stolen).
        public List<string> destroyedAssets = new List<string>();
        // Storage demand of the last accepted layout (-1: none yet), pinned on revisits.
        public int plannedSaleStacks = -1, plannedSalePerishableStacks = -1, plannedRetainedStacks = -1, plannedRetainedPerishableStacks = -1;
        public P0SettlementState() { allocatedReserves = new ThingOwner<Thing>(this); }
        public IThingHolder ParentHolder => null;
        public ThingOwner GetDirectlyHeldThings() => allocatedReserves;
        public void GetChildHolders(List<IThingHolder> children) =>
            ThingOwnerUtility.AppendThingHoldersFromThings(children, allocatedReserves);

        public P5ReserveLedger ReserveLedger() => reserveLedgerTick < 0 ? null :
            new P5ReserveLedger(reserveKeys.Zip(reserveRemaining, (k, v) => new KeyValuePair<string, int>(k, v)));

        public void StoreReserveLedger(P5ReserveLedger ledger, int tick)
        {
            reserveKeys = ledger.Remaining.Keys.OrderBy(k => k, System.StringComparer.Ordinal).ToList();
            reserveRemaining = reserveKeys.Select(k => ledger.Remaining[k]).ToList();
            reserveLedgerTick = tick;
        }

        public void ExposeData()
        {
            Scribe_Values.Look(ref settlementId, "settlementId", -1);
            Scribe_Values.Look(ref generationCount, "generationCount", 0);
            Scribe_Values.Look(ref woodRemaining, "woodRemaining", -1);
            Scribe_Values.Look(ref markerWallDestroyed, "markerWallDestroyed", false);
            Scribe_Values.Look(ref defeated, "defeated", false);
            Scribe_Values.Look(ref factionDefName, "factionDefName");
            Scribe_Collections.Look(ref pawnIds, "pawnIds", LookMode.Value);
            Scribe_Values.Look(ref proceduralLayoutSeed, "proceduralLayoutSeed");
            Scribe_Values.Look(ref proceduralLayoutPlanner, "proceduralLayoutPlanner");
            Scribe_Values.Look(ref proceduralLayoutDigest, "proceduralLayoutDigest");
            Scribe_Values.Look(ref proceduralFinishDigest, "proceduralFinishDigest");
            Scribe_Values.Look(ref ordinaryWealthPercent, "ordinaryWealthPercent", -1);
            Scribe_Values.Look(ref sizingResolved, "sizingResolved", false);
            Scribe_Values.Look(ref sizingResidents, "sizingResidents", -1);
            Scribe_Values.Look(ref sizingEquipmentBudget, "sizingEquipmentBudget", -1);
            Scribe_Values.Look(ref sizingDefenseAllowancePercent, "sizingDefenseAllowancePercent", -1);
            Scribe_Collections.Look(ref reserveKeys, "p5ReserveKeys", LookMode.Value);
            Scribe_Collections.Look(ref reserveRemaining, "p5ReserveRemaining", LookMode.Value);
            Scribe_Values.Look(ref reserveLedgerTick, "p5ReserveLedgerTick", -1);
            Scribe_Deep.Look(ref allocatedReserves, "p5AllocatedReserves", this);
            Scribe_Collections.Look(ref residentArchive, "p5ResidentArchive", LookMode.Value);
            Scribe_Values.Look(ref residentArchiveTick, "p5ResidentArchiveTick", -1);
            Scribe_Values.Look(ref assetArchiveLayout, "p5AssetArchiveLayout");
            Scribe_Collections.Look(ref assetArchive, "p5AssetArchive", LookMode.Deep);
            Scribe_Collections.Look(ref destroyedAssets, "p5DestroyedAssets", LookMode.Value);
            Scribe_Values.Look(ref plannedSaleStacks, "p5PlannedSaleStacks", -1);
            Scribe_Values.Look(ref plannedSalePerishableStacks, "p5PlannedSalePerishableStacks", -1);
            Scribe_Values.Look(ref plannedRetainedStacks, "p5PlannedRetainedStacks", -1);
            Scribe_Values.Look(ref plannedRetainedPerishableStacks, "p5PlannedRetainedPerishableStacks", -1);
            if (Scribe.mode == LoadSaveMode.PostLoadInit && pawnIds == null)
            {
                pawnIds = new List<int>();
            }
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                reserveKeys = reserveKeys ?? new List<string>();
                reserveRemaining = reserveRemaining ?? new List<int>();
                allocatedReserves = allocatedReserves ?? new ThingOwner<Thing>(this);
                residentArchive = residentArchive ?? new List<int>();
                destroyedAssets = destroyedAssets ?? new List<string>();
                assetArchive = assetArchive?.Where(a => a != null && !string.IsNullOrEmpty(a.key)).ToList() ?? new List<P5AssetState>();
                if (reserveKeys.Count != reserveRemaining.Count) { reserveKeys.Clear(); reserveRemaining.Clear(); reserveLedgerTick = -1; }
            }
        }
    }

    public sealed class P5AssetState : IExposable
    {
        public string key;
        public int hitPoints = -1;
        public float fuel = -1;
        public float storedEnergy = -1;
        public string shellDef;
        public int shellCount;

        public static P5AssetState From(P5AssetSnapshot s) => new P5AssetState
        {
            key = s.Key, hitPoints = s.HitPoints, fuel = s.Fuel, storedEnergy = s.StoredEnergy,
            shellDef = s.ShellDef, shellCount = s.ShellCount
        };

        public P5AssetSnapshot Snapshot() => new P5AssetSnapshot(key, hitPoints, fuel, storedEnergy, shellDef, shellCount);

        public void ExposeData()
        {
            Scribe_Values.Look(ref key, "key");
            Scribe_Values.Look(ref hitPoints, "hp", -1);
            Scribe_Values.Look(ref fuel, "fuel", -1);
            Scribe_Values.Look(ref storedEnergy, "energy", -1);
            Scribe_Values.Look(ref shellDef, "shell");
            Scribe_Values.Look(ref shellCount, "shellCount", 0);
        }
    }

    public sealed class P4AFactionStageState : IExposable
    {
        public int factionLoadId = -1;
        public int level = -1;

        public void ExposeData()
        {
            Scribe_Values.Look(ref factionLoadId, "factionLoadId", -1);
            Scribe_Values.Look(ref level, "stageLevel", -1);
        }
    }

    public sealed class P0WorldState : GameComponent
    {
        private List<P0SettlementState> settlements = new List<P0SettlementState>();
        private List<P4AFactionStageState> factionStages = new List<P4AFactionStageState>();
        private bool generatorEnabled = RealisticBasesMod.Settings?.enableP0Generator ?? true;

        public P0WorldState(Game game)
        {
        }

        internal bool GeneratorEnabled { get => generatorEnabled; set => generatorEnabled = value; }

        public P0SettlementState FindExisting(int settlementId) => settlements.FirstOrDefault(s => s.settlementId == settlementId);

        internal IReadOnlyList<P0SettlementState> Settlements => settlements;

        public P0SettlementState GetOrCreate(int settlementId, Faction faction)
        {
            P0SettlementState state = FindExisting(settlementId);
            if (state == null)
            {
                state = new P0SettlementState
                {
                    settlementId = settlementId,
                    factionDefName = faction?.def?.defName
                };
                settlements.Add(state);
            }
            return state;
        }

        public ulong GetOrCreateProceduralSeed(Settlement settlement, string worldSeed, string profileId, int profileVersion)
        {
            P0SettlementState state = GetOrCreate(settlement.ID, settlement.Faction);
            ulong seed;
            if (!string.IsNullOrEmpty(state.proceduralLayoutSeed) &&
                ulong.TryParse(state.proceduralLayoutSeed, System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out seed)) return seed;
            seed = LayoutSeed.Derive(worldSeed, settlement.Tile.tileId, settlement.Faction.loadID.ToString(), profileId, profileVersion);
            state.proceduralLayoutSeed = seed.ToString("X16", System.Globalization.CultureInfo.InvariantCulture);
            state.proceduralLayoutPlanner = ProceduralLayoutVersions.Planner;
            return seed;
        }

        public int GetOrCreateOrdinaryWealthPercent(Settlement settlement, ulong settlementSeed)
        {
            P0SettlementState state = GetOrCreate(settlement.ID, settlement.Faction);
            state.ordinaryWealthPercent = OrdinarySettlementPopulation.ResolveSavedWealth(state.ordinaryWealthPercent,
                state.generationCount > 0 || !string.IsNullOrEmpty(state.proceduralLayoutDigest), settlementSeed);
            return state.ordinaryWealthPercent;
        }

        public SettlementSizingOverride GetOrCreateSizing(Settlement settlement, Func<SettlementSizingOverride> resolve)
        {
            P0SettlementState state = GetOrCreate(settlement.ID, settlement.Faction);
            if (!state.sizingResolved)
            {
                bool previouslyGenerated = state.generationCount > 0 || !string.IsNullOrEmpty(state.proceduralLayoutDigest);
                SettlementSizingOverride resolved = previouslyGenerated ? null : resolve?.Invoke();
                state.sizingResolved = true;
                state.sizingResidents = resolved?.Residents ?? -1;
                state.sizingEquipmentBudget = resolved?.EquipmentBudget ?? -1;
                state.sizingDefenseAllowancePercent = resolved?.DefenseAllowancePercent ?? -1;
            }
            if (state.sizingResidents < 0 && state.sizingEquipmentBudget < 0 && state.sizingDefenseAllowancePercent < 0)
                return null;
            return new SettlementSizingOverride
            {
                Residents = state.sizingResidents >= 0 ? state.sizingResidents : (int?)null,
                EquipmentBudget = state.sizingEquipmentBudget >= 0 ? state.sizingEquipmentBudget : (int?)null,
                DefenseAllowancePercent = state.sizingDefenseAllowancePercent >= 0 ? state.sizingDefenseAllowancePercent : (int?)null
            };
        }

        public bool TryGetOrCreateFactionStage(Faction faction, string worldSeed, out SettlementTechStage stage, out string diagnostic)
        {
            stage = null;
            diagnostic = null;
            if (faction == null || faction.def == null) { diagnostic = "missing_faction"; return false; }
            P4AFactionStageState saved = factionStages.FirstOrDefault(s => s.factionLoadId == faction.loadID);
            if (saved != null && saved.level >= (int)SettlementTechStageLevel.Neolithic &&
                saved.level <= (int)SettlementTechStageLevel.Spacer)
            {
                stage = TechStageModel.Create((SettlementTechStageLevel)saved.level);
                return true;
            }
            TechTier tier;
            if (!System.Enum.TryParse(faction.def.techLevel.ToString(), out tier))
            {
                diagnostic = "unsupported_faction_tech_level:" + faction.def.techLevel;
                return false;
            }
            if (!TechStageModel.TryResolve(tier, LayoutSeed.DeriveFaction(worldSeed, faction.loadID.ToString()),
                out stage, out diagnostic)) return false;
            factionStages.Add(new P4AFactionStageState { factionLoadId = faction.loadID, level = (int)stage.Level });
            return true;
        }

        public override void ExposeData()
        {
            Scribe_Collections.Look(ref settlements, "p0SettlementStates", LookMode.Deep);
            Scribe_Collections.Look(ref factionStages, "p4aFactionStages", LookMode.Deep);
            Scribe_Values.Look(ref generatorEnabled, "generatorEnabled", RealisticBasesMod.Settings.enableP0Generator, forceSave: true);
            if (Scribe.mode == LoadSaveMode.PostLoadInit && settlements == null)
            {
                settlements = new List<P0SettlementState>();
            }
            if (Scribe.mode == LoadSaveMode.PostLoadInit && factionStages == null)
                factionStages = new List<P4AFactionStageState>();
        }

        public override void FinalizeInit() => GeneratorSwitch.AdoptSetting(this);

        public override void LoadedGame()
        {
            P0Log.Message("GAME_LOADED", "worldStates=" + settlements.Count);
        }

        public override void GameComponentTick()
        {
            if (Find.TickManager.TicksGame % 2500 != 0) return;
            try { Integration.P5EncounterArchive.ReleaseOrphaned(settlements); }
            catch (System.Exception ex) { P0Log.Error("P5_ARCHIVE_RELEASE_FAILED", ex.ToString()); }
        }
    }

    public sealed class P0MapState : MapComponent
    {
        private bool active;
        private int settlementId = -1;
        private int originalFactionLoadId = -1;
        private IntVec3 origin = IntVec3.Invalid;
        private IntVec3 stockCell = IntVec3.Invalid;
        private IntVec3 markerWallCell = IntVec3.Invalid;
        private string terrainAtSettlement;
        private int lastObservedWood = -1;
        private bool completionReported;

        public P0MapState(Map map) : base(map)
        {
        }

        public bool Active => active;

        public IntVec3 ArrivalTarget => stockCell;

        public void Initialize(Settlement settlement, IntVec3 layoutOrigin, IntVec3 woodCell, IntVec3 wallCell, string terrainChecksum)
        {
            active = true;
            settlementId = settlement.ID;
            originalFactionLoadId = settlement.Faction?.loadID ?? -1;
            origin = layoutOrigin;
            stockCell = woodCell;
            markerWallCell = wallCell;
            terrainAtSettlement = terrainChecksum;
            P0Log.Message("MAP_STATE_INIT", "map=" + map.uniqueID + " settlement=" + settlementId +
                " origin=" + origin + " stock=" + stockCell + " markerWall=" + markerWallCell);
        }

        public override void ExposeData()
        {
            Scribe_Values.Look(ref active, "p0Active", false);
            Scribe_Values.Look(ref settlementId, "p0SettlementId", -1);
            Scribe_Values.Look(ref originalFactionLoadId, "p0OriginalFactionLoadId", -1);
            Scribe_Values.Look(ref origin, "p0Origin", IntVec3.Invalid);
            Scribe_Values.Look(ref stockCell, "p0StockCell", IntVec3.Invalid);
            Scribe_Values.Look(ref markerWallCell, "p0MarkerWallCell", IntVec3.Invalid);
            Scribe_Values.Look(ref terrainAtSettlement, "p0TerrainAtSettlement");
            Scribe_Values.Look(ref lastObservedWood, "p0LastObservedWood", -1);
            Scribe_Values.Look(ref completionReported, "p0CompletionReported", false);
        }

        public override void FinalizeInit()
        {
            if (active)
            {
                P0Log.Message("MAP_STATE_FINALIZE", "map=" + map.uniqueID + " settlement=" + settlementId +
                    " wood=" + CountWood() + " markerWallPresent=" + MarkerWallPresent());
            }
        }

        public override void MapGenerated()
        {
            if (!active || map.generatorDef != Core.RBDefOf.RB_P0_Base_Faction)
            {
                return;
            }

            string finalChecksum = Generation.P0MapAudit.TerrainRoofChecksum(map);
            bool terrainUnchanged = terrainAtSettlement == finalChecksum;
            bool noProhibited = !map.listerThings.AllThings.Any(Generation.P0MapAudit.IsProhibitedDefense);
            bool edgeReachable = stockCell.IsValid && map.reachability.CanReachMapEdge(stockCell, TraverseParms.For(TraverseMode.PassDoors));
            P0Log.Message("FINAL_VALIDATE", "map=" + map.uniqueID + " terrainAtSettlement=" + terrainAtSettlement +
                " finalTerrain=" + finalChecksum + " terrainUnchangedAfterSettlement=" + terrainUnchanged +
                " noTrapsOrIEDs=" + noProhibited + " edgeReachablePassDoors=" + edgeReachable +
                " mutators=" + string.Join(",", map.TileInfo.Mutators.Select(m => m.defName).ToArray()));
        }

        public override void MapComponentTick()
        {
            if (!active)
            {
                return;
            }

            if ((Find.TickManager.TicksGame + map.uniqueID) % 250 == 0)
            {
                int wood = CountWood();
                if (wood != lastObservedWood)
                {
                    P0Log.Message("RESOURCE_DELTA", "map=" + map.uniqueID + " settlement=" + settlementId +
                        " woodBefore=" + lastObservedWood + " woodNow=" + wood);
                    lastObservedWood = wood;
                }

                if (!completionReported)
                {
                    int meals = map.listerThings.ThingsOfDef(ThingDefOf.MealSimple).Sum(t => t.stackCount);
                    int ricePlants = map.listerThings.AllThings.Count(t => t.def.defName == "Plant_Rice" && t.Faction == null);
                    if (meals > 0 && ricePlants > 0)
                    {
                        completionReported = true;
                        P0Log.Message("WORK_SEQUENCE_OBSERVED", "map=" + map.uniqueID +
                            " meals=" + meals + " ricePlants=" + ricePlants + " wood=" + wood);
                    }
                }
            }

            if (map.Parent == null || map.Parent.ID != settlementId ||
                (map.Parent is Settlement settlement && settlement.Faction?.loadID != originalFactionLoadId))
            {
                P0SettlementState state = Current.Game.GetComponent<P0WorldState>()?.GetOrCreate(settlementId, null);
                if (state != null && !state.defeated)
                {
                    state.defeated = true;
                    P0Log.Message("SETTLEMENT_OWNERSHIP_ENDED", "map=" + map.uniqueID + " settlement=" + settlementId +
                        " parent=" + map.Parent?.GetType().Name);
                }
                active = false;
            }
        }

        public override void MapRemoved()
        {
            if (!active)
            {
                return;
            }

            P0SettlementState state = Current.Game.GetComponent<P0WorldState>()?.GetOrCreate(settlementId, map.ParentFaction);
            if (state == null)
            {
                P0Log.Error("MAP_REMOVED", "missing P0WorldState for settlement=" + settlementId);
                return;
            }

            state.woodRemaining = CountWood();
            state.markerWallDestroyed = !MarkerWallPresent();
            List<int> survivingPawnIds = map.mapPawns.SpawnedPawnsInFaction(map.ParentFaction)
                .Where(p => p.RaceProps.Humanlike && !p.Dead)
                .Select(p => p.thingIDNumber)
                .OrderBy(id => id)
                .ToList();
            if (survivingPawnIds.Count > 0)
            {
                state.pawnIds = survivingPawnIds;
            }
            P0Log.Message("MAP_REMOVED", "map=" + map.uniqueID + " settlement=" + settlementId +
                " persistedWood=" + state.woodRemaining + " persistedMarkerWallDestroyed=" + state.markerWallDestroyed +
                " persistedPawnIds=" + string.Join(",", state.pawnIds.Select(id => id.ToString()).ToArray()));
        }

        private int CountWood()
        {
            if (!stockCell.IsValid || !stockCell.InBounds(map))
            {
                return 0;
            }
            return stockCell.GetThingList(map).Where(t => t.def == ThingDefOf.WoodLog).Sum(t => t.stackCount);
        }

        private bool MarkerWallPresent()
        {
            return markerWallCell.IsValid && markerWallCell.InBounds(map) &&
                markerWallCell.GetThingList(map).Any(t => t.def == ThingDefOf.Wall);
        }
    }
}
