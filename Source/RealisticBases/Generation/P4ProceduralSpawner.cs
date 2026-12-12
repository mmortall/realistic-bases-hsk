using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using RealisticBases.AI;
using RealisticBases.Api;
using RealisticBases.Diagnostics;
using RealisticBases.Integration;
using RealisticBases.Persistence;
using RealisticBases.Planning;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using LayoutRoom = RealisticBases.Planning.LayoutRoom;

namespace RealisticBases.Generation
{
    // The live P4A path consumes ProceduralLayout directly. The P2 physical
    // plan and its adapter are deliberately absent from this mutation boundary.
    public static class P4ProceduralSpawner
    {
        public enum P4CFailurePoint { None, AfterFloors, AfterSmoothing }

        public static bool TrySpawn(Map map, MapParent settlement, P4AMapPlanningRun run, out string failure,
            bool forceFailure = false, P4CFailurePoint finishFailure = P4CFailurePoint.None,
            P4DQuestSpawnContext quest = null)
        {
            failure = null;
            Stopwatch spawnWatch = Stopwatch.StartNew();
            if (run?.Result?.Layout == null) { failure = "missing_procedural_layout"; return false; }
            ProceduralLayoutInput input = run.Input;
            ProceduralLayout layout = run.Result.Layout;
            P4BFieldWallPlan fieldWall = layout.FieldWall;
            P4BApproachDefensePlan approachDefense = layout.ApproachDefense;
            P4BTurretPlan turretPlan = layout.Turret;
            List<P4BTurretPlan> turretPlans = turretPlan?.All.ToList() ?? new List<P4BTurretPlan>();
            if ((layout.FieldCellsRequired > 0 || layout.FoodSupply != null && !layout.HasOmittedMainField) && fieldWall == null)
            { failure = "missing_joint_field_wall"; return false; }
            P4BProceduralSpawnPreflightResult preflight = P4BProceduralSpawnPreflight.Evaluate(input,
                layout, includeGuardLookups: quest == null);
            if (!preflight.Accepted) { failure = preflight.Failure; return false; }
            SettlementLoadout loadout = preflight.Loadout;
            Dictionary<GridPoint, HashSet<string>> sniperGuardSectors =
                P4BProceduralSpawnPreflight.BuildSniperGuardSectors(preflight.GuardLookups);
            foreach (P4BSpawnGuardLookup lookup in preflight.GuardLookups)
            {
                // Turrets remain governed by the planner's geometric support and
                // crossing-local exposure validation. A resident sniper guard is
                // not a spawn requirement; use a nearby guard only to prioritize
                // that side's defensive post when one is available.
                if (!lookup.GuardPost.HasValue) continue;
                GridPoint guard = lookup.GuardPost.Value;
                P2Log.Message("PROCEDURAL_TURRET_GUARD_PLAN", "map=" + map.uniqueID +
                    " gun=" + lookup.Turret.DefName + "@" + lookup.Turret.Origin + " side=" + lookup.Turret.Side +
                    " sniperPost=" + guard + " answered=" + lookup.Answered + "/" + lookup.Threats);
            }

            List<GridPoint> roofsToBuild = layout.ConstructedRoof.Except(layout.RetainedThickRoof).ToList();
            TerrainMutationFootprint footprint = new TerrainMutationFootprint(layout.Excavation,
                layout.Excavation.Where(c => !layout.RetainedThickRoof.Contains(c) && input.Terrain[c].Has(TerrainTraits.Roofed)),
                roofsToBuild, layout.NaturalWalls, retainedThickRoofCells: layout.RetainedThickRoof);
            HashSet<GridPoint> coolers = new HashSet<GridPoint>(layout.AllFixtures
                .Where(f => LayoutFixtureKinds.ThroughWall(f.Kind) && IsEdificeFixture(f.DefName)).SelectMany(f => f.Cells));
            HashSet<GridPoint> natural = new HashSet<GridPoint>(layout.NaturalWalls.Concat(layout.Rooms.SelectMany(r => r.NaturalWalls)));
            // Cooler exhaust pockets are sealed by their own walls; their cleared roof is part of the
            // excavation-without-retained-roof clearance above.
            HashSet<GridPoint> walls = new HashSet<GridPoint>(layout.BuiltWalls.Concat(layout.Gates.SelectMany(g => g.BandWalls))
                .Concat(layout.OuterWalls)
                .Concat(layout.ExhaustPocketWalls));
            HashSet<GridPoint> doors = new HashSet<GridPoint>(layout.Gates.Select(g => g.Cell)
                .Concat(layout.Gates.SelectMany(g => g.BandDoors)).Concat(layout.Rooms.SelectMany(r => r.Doors))
                .Concat(approachDefense?.SallyPorts.SelectMany(p => p.Doors) ?? new GridPoint[0]));
            foreach (LayoutRoom room in layout.Rooms)
                foreach (GridPoint c in room.Bounds.Points())
                    if (room.IsEdge(c) && !natural.Contains(c) && !doors.Contains(c) && !coolers.Contains(c)) walls.Add(c);
            walls.ExceptWith(doors);
            walls.ExceptWith(coolers);
            walls.ExceptWith(natural);
            if (fieldWall != null) walls.UnionWith(fieldWall.Walls);
            if (fieldWall != null)
            {
                doors.Add(fieldWall.InnerGate.Value);
                doors.Add(fieldWall.OuterGate);
            }
            HashSet<GridPoint> structures = new HashSet<GridPoint>(walls.Concat(doors).Concat(layout.AllFixtures
                .Where(f => f.Kind != LayoutFixtureKind.Stockpile && f.Kind != LayoutFixtureKind.MortarCourt)
                .SelectMany(f => f.Cells)).Concat(layout.PowerYards.SelectMany(y => y.Cells))
                .Concat(approachDefense?.CoverCells ?? new GridPoint[0])
                .Concat(turretPlans.SelectMany(t => t.Footprint.Concat(t.CoverCells))));
            structures.UnionWith(layout.Courts.SelectMany(c => c.Cells));
            List<GridPoint> layerServiceCells = layout.OuterSections
                .SelectMany(section => section.ServiceLane(layout.Gates[section.GateIndex])).Distinct().ToList();
            List<GridPoint> serviceCells = new List<GridPoint>(layerServiceCells);
            serviceCells.AddRange(turretPlans.SelectMany(t => t.ServiceRoute));
            serviceCells.AddRange(approachDefense?.Posts.SelectMany(p => p.Route) ?? new GridPoint[0]);

            Dictionary<LayoutFixture, GridPoint> fixtureOrigins = new Dictionary<LayoutFixture, GridPoint>();
            Dictionary<LayoutPowerYard, GridPoint> yardOrigins = new Dictionary<LayoutPowerYard, GridPoint>();
            Dictionary<P4BTurretPlan, GridPoint> turretOrigins = new Dictionary<P4BTurretPlan, GridPoint>();
            var mortarOrigins = new Dictionary<LayoutFixture, GridPoint>();
            try
            {
                foreach (LayoutFixture fixture in layout.AllFixtures.Where(f =>
                    f.Kind != LayoutFixtureKind.Stockpile && f.Kind != LayoutFixtureKind.MortarCourt))
                    fixtureOrigins[fixture] = FindOrigin(Require(fixture.DefName), Rotation(fixture.Rotation), fixture.Cells);
                foreach (LayoutPowerYard yard in layout.PowerYards)
                    yardOrigins[yard] = FindOrigin(Require(yard.DefName), Rotation(yard.Rotation), yard.Cells);
                foreach (P4BTurretPlan plan in turretPlans)
                {
                    ThingDef def = Require(plan.DefName);
                    GridPoint origin = FindOrigin(def, Rot4.North, plan.Footprint);
                    turretOrigins[plan] = origin;
                    if (!GenConstruct.CanBuildOnTerrain(def, ToCell(origin), map, Rot4.North) &&
                        !plan.Footprint.All(fp => GenConstruct.CanBuildOnTerrain(ThingDefOf.Wall, ToCell(fp), map, Rot4.North, null, ThingDefOf.Steel) ||
                            P1MapPlanner.IsBridgeableTerrain(ToCell(fp).GetTerrain(map), ToCell(fp), map)))
                        throw new InvalidOperationException("Turret terrain rejected at " + origin);
                }
                ThingDef mortarDef = layout.Courts.Count > 0 ? Require(input.Equipment.Kit.MortarDef) : ThingDefOf.Turret_Mortar;
                foreach (LayoutFixture court in layout.Courts)
                {
                    Rot4 rotation = Rotation(court.Rotation);
                    GridPoint origin = FindOrigin(mortarDef, rotation, court.Cells);
                    mortarOrigins[court] = origin;
                    IntVec3 interaction = ThingUtility.InteractionCellWhenAt(mortarDef,
                        ToCell(origin), rotation, map);
                    if (interaction != ToCell(court.Access.Single()))
                        throw new InvalidOperationException("Mortar operating cell differs from rotated plan");
                }
            }
            catch (Exception ex) { failure = "spawn_origin_rejected:" + ex.Message; return false; }
            IReadOnlyList<GridPoint> conduitCells;
            try { conduitCells = PlanConduits(map, input, layout); }
            catch (Exception ex) { failure = "power_route_rejected:" + ex.Message; return false; }

            IReadOnlyList<GridPoint> fields = fieldWall == null ? SelectFields(input, layout) : fieldWall.Fields;
            if (fields.Count < layout.FieldCellsRequired)
            { failure = "insufficient_reachable_fertile_field:" + fields.Count + "/" + layout.FieldCellsRequired; return false; }
            // Inner-yard crops are additive; a conduit cell stays a conduit.
            HashSet<GridPoint> conduitSet = new HashSet<GridPoint>(conduitCells);
            List<GridPoint> bonusFields = layout.BonusFields.Where(c => !conduitSet.Contains(c)).ToList();
            if (bonusFields.Count > 0)
            {
                fields = fields.Concat(bonusFields).Distinct().ToList();
                P2Log.Message("PROCEDURAL_BONUS_FIELD_PLAN", "map=" + map.uniqueID + " cells=" + bonusFields.Count +
                    " conduitCellsSkipped=" + (layout.BonusFields.Count - bonusFields.Count));
            }
            if (fieldWall != null)
                P2Log.Message("PROCEDURAL_FIELD_WALL_PLAN", "map=" + map.uniqueID +
                    " digest=" + fieldWall.Digest + " fieldCells=" + fieldWall.Fields.Count +
                    " wallCells=" + fieldWall.Walls.Count + " gates=2");
            foreach (P4BPost post in approachDefense?.Posts ?? Enumerable.Empty<P4BPost>())
                P2Log.Message("PROCEDURAL_POST_PLAN", "map=" + map.uniqueID + " side=" + post.Side +
                    " gate=" + post.AccessGate + " slots=" + post.Slots.Count + " cover=" + post.CoverCells.Count +
                    " return=" + (post.WallReturn?.ToString() ?? "none") + " facing=" + string.Join(",",
                        approachDefense.Sides.Where(s => s.Positions.Any(post.Slots.Contains)).Select(s => s.Id).ToArray()));
            if (turretPlan != null)
                P2Log.Message("PROCEDURAL_DEFENSE_NETWORK_PLAN", "map=" + map.uniqueID +
                    " groups=" + turretPlan.Groups.Count() + " turrets=" + turretPlans.Count +
                    " watts=" + turretPlan.TotalWatts + " import=" + turretPlan.ImportValue);
            foreach (P4BTurretPlan plan in turretPlans)
                P2Log.Message("PROCEDURAL_TURRET_PLAN", "map=" + map.uniqueID +
                    " digest=" + plan.Digest + " def=" + plan.DefName +
                    " origin=" + turretOrigins[plan] + " watts=" + plan.Watts +
                    " loaded=" + plan.FuelDefName + ":" + plan.LoadedFuelUnits +
                    " reserve=" + plan.ReserveFuelUnits + " cover=" + plan.CoverCells.Count +
                    " import=" + (plan.ImportValue - (plan.Support?.ImportValue ?? 0) -
                        plan.AdditionalGroups.Sum(g => g.ImportValue)) + " side=" + plan.Side + " accessGate=" + plan.AccessGate);
            if (approachDefense != null)
            {
                HashSet<GridPoint> attackOpaque = P4BApproachDefensePlanner.Opaque(layout, input.Terrain);
                foreach (P4BAttackSide side in approachDefense.Sides)
                {
                    int covered = P4BApproachDefensePlanner.CoveredSamples(side, attackOpaque);
                    P2Log.Message("PROCEDURAL_ATTACK_SIDE_PLAN", "map=" + map.uniqueID + " side=" + side.Id +
                        " exposed=" + side.Exposed + " approachSamples=" + side.Samples.Count +
                        " openGroundArea=" + side.OpenGroundArea +
                        " post=" + (side.Post?.ToString() ?? "none") + " positions=" + string.Join("|", side.Positions) +
                        " postCoveredSamples=" + covered + " coverage=" + (!side.Exposed ? "not_exposed" :
                            covered >= P4BApproachDefensePlanner.UsefulArc(side.Samples.Count) ? "useful" : "gap") +
                        " omission=" + side.OmissionReason);
                }
            }
            foreach (P4BSallyPort port in approachDefense?.SallyPorts ?? Enumerable.Empty<P4BSallyPort>())
                P2Log.Message("PROCEDURAL_SALLY_PORT_PLAN", "map=" + map.uniqueID + " gate=" + port.Cell +
                    " inside=" + port.Inside + " outward=" + port.Outward + " field=" + port.Field +
                    " interiorRouteCells=" + port.InteriorRoute.Count + " reinforced=" + (port.Band.Count > 0) +
                    " doors=" + port.Doors.Count + " outer=" + port.Outer);
            foreach (GridPoint c in structures.Concat(fields).Concat(serviceCells)
                .Concat(fieldWall == null ? Enumerable.Empty<GridPoint>() : fieldWall.ExteriorPosts).Distinct())
            {
                IntVec3 cell = ToCell(c);
                if (!cell.InBounds(map)) { failure = "spawn_cell_out_of_bounds:" + c; return false; }
                Building edifice = cell.GetEdifice(map);
                if (edifice != null && !(layout.Excavation.Contains(c) && edifice.def?.building?.isNaturalRock == true) &&
                    !(natural.Contains(c) && edifice.def?.building?.isNaturalRock == true) &&
                    !P1MapPlanner.IsClearableRuin(edifice, map))
                { failure = "unowned_edifice_on_spawn_cell:" + c + ":" + edifice.def.defName; return false; }
            }
            foreach (GridPoint c in conduitCells)
            {
                Building edifice = ToCell(c).GetEdifice(map);
                if (edifice != null && edifice.def?.building?.isNaturalRock == true && !layout.Excavation.Contains(c))
                { failure = "power_route_crosses_unowned_rock:" + c; return false; }
            }

            EncounterPlan encounter;
            try
            {
                IReadOnlyCollection<GridPoint> publicCells = ProceduralLayoutValidator.PublicCirculation(input, layout);
                EncounterProfile profile = layout.Court != null && quest?.Contract.QuestMortars > 0
                    ? P3EncounterProfiles.ForQuestArtillery(layout.Courts.Count, quest.Contract.QuestMortarShells)
                    : layout.Court != null ? P3EncounterProfiles.ForArtillery(layout.Courts.Count) :
                    input.Requirements.Capabilities.HasFlag(SettlementCapability.Electricity)
                        ? P3EncounterProfiles.IndustrialNoMortar : P3EncounterProfiles.Tribal;
                input.Catalog.TryGet(input.Equipment.Kit.MortarDef, out CatalogDef mortarCatalogDef);
                encounter = GeometryEncounterPlanner.Plan(new GeometryEncounterInput(layout.Digest, profile,
                    layout.Enclosure, walls.Concat(natural), layout.Gates.Select(g =>
                        new KeyValuePair<GridPoint, GridPoint>(g.Cell, g.Inside))
                        .Concat(approachDefense?.SallyPorts.Where(p => !p.Field).Select(p => new KeyValuePair<GridPoint, GridPoint>(p.Cell, p.Inside)) ??
                            Enumerable.Empty<KeyValuePair<GridPoint, GridPoint>>()), publicCells,
                    LayoutStockCells.ForRooms(layout.Rooms, layout.Court == null ? LayoutRoomKind.Storage : LayoutRoomKind.MortarMagazine),
                    layout.Court == null ? (GridPoint?)null : mortarOrigins[layout.Court], layout.Court?.Access.FirstOrDefault(),
                    layout.Courts.Select((c, i) => new ArtilleryPosition(P4EArtillery.PostId(i), mortarOrigins[c],
                        c.Access.Single(), layout.MagazineFor(c).Interior.Points().Single())),
                    mortarCatalogDef?.MortarShells));
                if (fieldWall != null || quest != null)
                {
                    HashSet<GridPoint> postOpaque = P4BApproachDefensePlanner.Opaque(layout, input.Terrain);
                    // The compound reservation also covers the short exterior
                    // crossing to the field. Vanilla pathfinding may leave the
                    // literal wall interior through a different compound gate.
                    IReadOnlyList<GridPoint> defended = P4BDefenderArea.Build(input, layout);
                    GridRect bounds = new GridRect(defended.Min(c => c.X), defended.Min(c => c.Z),
                        defended.Max(c => c.X) - defended.Min(c => c.X) + 1,
                        defended.Max(c => c.Z) - defended.Min(c => c.Z) + 1);
                    // Once verified exterior positions exist, opaque-wall
                    // legacy ranged posts must not compete for their staff.
                    // Retain mortar, close gate reserves and inner fallback.
                    encounter = new EncounterPlan(layout.Digest, profile, encounter.Posts
                        .Where(p => approachDefense == null || p.Inner || p.Mortar || p.MaximumRange <= 4)
                        .Concat(approachDefense?.Posts.SelectMany(p =>
                            P4BApproachDefensePlanner.FiringSlots(p, approachDefense.Sides, postOpaque)
                            .Select(c => new DefensivePost((FieldAccess(layout, p.AccessGate) ? "field-outer-" : "perimeter-") +
                                p.Side + "-" + c.X + "-" + c.Z,
                                p.Side, c, c.Equals(p.Cell) && sniperGuardSectors.ContainsKey(p.Cell) ? 35 : 8,
                                // The runtime model stores integer bounds; 44 is the
                                // cell-range ceiling for a 44.9 standard rifle.
                                44,
                                true, true, true, false, false, true,
                                approachDefense.Sides.Where(s => s.Positions.Contains(c)).Select(s => s.Id)
                                    .Concat(sniperGuardSectors.TryGetValue(p.Cell, out HashSet<string> perimeterSectors)
                                        ? perimeterSectors : Enumerable.Empty<string>()), p.AccessGate)))
                            ?? Enumerable.Empty<DefensivePost>()),
                        bounds, encounter.SupportCenter, encounter.InnerFallback,
                        encounter.MortarCell, encounter.MortarInteractionCell, encounter.MagazineCell,
                        encounter.Supplies, defended, encounter.Artillery);
                }
                // Audit the compound and field approaches separately. Field
                // posts are intentionally too far from the compound gates to
                // cover those samples; counting only compound approaches made
                // an effective field defense appear to have no shot at all.
                List<GridPoint> compoundApproaches = layout.Gates.SelectMany(g =>
                    g.ExteriorRoute.Take(12)).Distinct().ToList();
                List<GridPoint> fieldApproaches = fieldWall == null
                    ? new List<GridPoint>()
                    : fieldWall.ArrivalRoute.SkipWhile(c => !c.Equals(fieldWall.OuterGate))
                        .Skip(1).Take(20).Distinct().ToList();
                HashSet<GridPoint> opaque = new HashSet<GridPoint>(walls.Concat(natural).Concat(doors));
                List<DefensivePost> directPosts = encounter.Posts.Where(p => !p.Mortar).ToList();
                List<DefensivePost> fieldPosts = directPosts.Where(p =>
                    p.Id.StartsWith("field-outer-", StringComparison.Ordinal)).ToList();
                List<DefensivePost> compoundPosts = directPosts.Except(fieldPosts).ToList();
                int usefulCompoundPosts = compoundPosts.Count(p => compoundApproaches.Any(c =>
                    P4BFireLane.CanEngage(p.Cell, c, p.MinimumRange, p.MaximumRange, opaque)));
                int coveredCompoundApproaches = compoundApproaches.Count(c => compoundPosts.Any(p =>
                    P4BFireLane.CanEngage(p.Cell, c, p.MinimumRange, p.MaximumRange, opaque)));
                int usefulFieldPosts = fieldPosts.Count(p => fieldApproaches.Any(c =>
                    P4BFireLane.CanEngage(p.Cell, c, p.MinimumRange, p.MaximumRange, opaque)));
                int coveredFieldApproaches = fieldApproaches.Count(c => fieldPosts.Any(p =>
                    P4BFireLane.CanEngage(p.Cell, c, p.MinimumRange, p.MaximumRange, opaque)));
                P2Log.Message("PROCEDURAL_FIRE_LANE_PLAN", "map=" + map.uniqueID + " closedGate=true" +
                    " compoundPostsWithShot=" + usefulCompoundPosts + "/" + compoundPosts.Count +
                    " compoundApproachesCovered=" + coveredCompoundApproaches + "/" + compoundApproaches.Count +
                    " fieldPostsWithShot=" + usefulFieldPosts + "/" + fieldPosts.Count +
                    " fieldApproachesCovered=" + coveredFieldApproaches + "/" + fieldApproaches.Count);
            }
            catch (Exception ex) { failure = "geometry_encounter_rejected:" + ex.Message; return false; }
            IReadOnlyList<string> fieldFallbackPosts = fieldWall == null ? new string[0] :
                P4BFieldFallback.Select(input, layout, encounter);
            if (fieldWall != null)
                P2Log.Message("PROCEDURAL_FIELD_FALLBACK_PLAN", "map=" + map.uniqueID +
                    " fieldGate=" + fieldWall.InnerGate + " compoundGate=" +
                    layout.Gates[fieldWall.GateIndex].Cell + " usablePosts=" +
                    string.Join(",", fieldFallbackPosts.ToArray()) +
                    " omission=" + (fieldFallbackPosts.Count == 0 ? "no_compound_gate_firing_lane" : "none"));

            P4CFinishPlan finishPlan;
            try { finishPlan = P4CMapFinishes.Plan(map, input, layout); }
            catch (Exception ex)
            {
                P2Log.Error("PROCEDURAL_FINISH_OMITTED", "map=" + map.uniqueID + " reason=" + ex.GetType().Name + ":" + ex.Message);
                finishPlan = new P4CFinishPlan(new KeyValuePair<GridPoint, string>[0],
                    new KeyValuePair<GridPoint, string>[0], new[] { "runtime_capture_failed" }, 0, 0, 0);
            }
            P2Log.Message("PROCEDURAL_FINISH_PLAN", "map=" + map.uniqueID + " version=" + P4CFinishPlan.Version +
                " digest=" + finishPlan.Digest + " floors=" + finishPlan.Floors.Count +
                " smoothedWalls=" + finishPlan.Walls.Count + " import=" + finishPlan.ImportValue +
                "/" + finishPlan.Allowance + " localWood=" + finishPlan.LocalWood +
                " omissions=" + string.Join("|", finishPlan.Reasons.Take(8).ToArray()));
            var clearance = new HashSet<GridPoint>(layout.Enclosure.Concat(structures).Concat(fields).Concat(serviceCells)
                .Concat(conduitCells)
                .Concat(layout.Gates.SelectMany(g => g.OuterVestibule.Concat(g.ExteriorRoute)))
                .Concat(fieldWall == null ? Enumerable.Empty<GridPoint>() :
                    layout.JointSite.FieldReservation.Concat(fieldWall.ExteriorPosts).Concat(fieldWall.Access))
                .Concat(finishPlan.Floors.Keys)
                .Concat(layout.AllFixtures.Where(f => f.HotCell.HasValue).Select(f => f.HotCell.Value)));
            // Bridge/fill only cells that will actually hold structures, rooms, gates, service lanes, or water conduits
            // (never empty courtyards, crop fields, unused FieldReservation, or distant ExteriorRoute).
            var structuralClearance = new HashSet<GridPoint>(structures
                .Concat(layout.Rooms.SelectMany(r => r.Bounds.Points()))
                .Concat(serviceCells)
                .Concat(layout.Gates.SelectMany(g => g.BandDoors.Concat(g.InnerVestibule).Concat(g.OuterVestibule).Concat(new[] { g.Cell })))
                .Concat(fieldWall == null ? Enumerable.Empty<GridPoint>() : fieldWall.Access)
                .Concat(finishPlan.Floors.Keys)
                .Concat(layout.AllFixtures.Where(f => f.HotCell.HasValue).Select(f => f.HotCell.Value))
                .Concat(conduitCells.Where(c => ToCell(c).InBounds(map) && ToCell(c).GetTerrain(map)?.IsWater == true)));
            structuralClearance.ExceptWith(fields);
            P4SpawnTransaction tx;
            try { tx = new P4SpawnTransaction(map, footprint, finishPlan, structuralClearance); }
            catch (Exception ex) { failure = "mutation_preflight_rejected:" + ex.Message; return false; }
            List<Pawn> defenders = new List<Pawn>();
            List<Thing> combatStocks = new List<Thing>();
            List<Thing> retainedOperating = new List<Thing>();
            var mortars = new List<Thing>();
            Dictionary<P4BTurretPlan, Thing> turrets = new Dictionary<P4BTurretPlan, Thing>();
            int crops = 0;
            bool failFullStock = quest == null && run.SaleStock != null && P5DebugActions.FailNextFullStock;
            bool forceOverflow = quest == null && run.SaleStock != null && P5DebugActions.ForceNextSaleOverflow;
            if (failFullStock) P5DebugActions.FailNextFullStock = false;
            if (forceOverflow) P5DebugActions.ForceNextSaleOverflow = false;
            var originalSale = failFullStock ? P5TradeStock.Holder(((Settlement)settlement).trader).ToDictionary(t => t, t => t.stackCount) : null;
            if (quest != null) quest.RecoveryVerified = false;
            using var questSignals = quest == null ? null : new P4DProvisionalSignals();
            try
            {
                tx.Excavate();
                tx.ClearStoneChunks(clearance);
                P2Log.Message("PROCEDURAL_CHUNK_CLEARANCE", "map=" + map.uniqueID + " moved=" + tx.MovedChunkCount +
                    " units=" + tx.MovedChunkUnits + " identitiesPreserved=True destinationsOutsideFootprint=True remaining=0");
                foreach (GridPoint c in clearance)
                    tx.ClearPlant(c);
                tx.ClearRuinsAndBridgeSoftTerrain(clearance, structuralClearance, out int ruinsCleared, out int cellsBridged);
                if (ruinsCleared > 0 || cellsBridged > 0)
                    P2Log.Message("PROCEDURAL_TERRAIN_PREP", "map=" + map.uniqueID + " ruinsCleared=" + ruinsCleared +
                        " cellsBridged=" + cellsBridged);
                tx.ApplyFloors();
                if (finishFailure == P4CFailurePoint.AfterFloors)
                    throw new InvalidOperationException("forced P4C failure after floors");
                ThingDef wallStuff = Require(layout.WallStuff);
                // The wealthiest spacer settlements show it on their defensive perimeter.
                ThingDef perimeterStuff = input.Equipment.PerimeterStuff == null ? wallStuff : Require(input.Equipment.PerimeterStuff);
                HashSet<GridPoint> perimeter = new HashSet<GridPoint>(layout.BuiltWalls.Concat(layout.OuterWalls)
                    .Concat(layout.Gates.SelectMany(g => g.BandWalls)));
                foreach (GridPoint c in walls.OrderBy(c => c))
                    Spawn(tx, ThingDefOf.Wall, perimeter.Contains(c) ? perimeterStuff : wallStuff, c, map, settlement.Faction, Rot4.North);
                if (perimeterStuff != wallStuff)
                {
                    // Tracked apart from the ordinary import budget: the settlement's own wealth.
                    int premiumCells = walls.Count(perimeter.Contains);
                    P2Log.Message("PROCEDURAL_PERIMETER_STUFF", "map=" + map.uniqueID + " stuff=" + perimeterStuff.defName +
                        " cells=" + premiumCells + " residents=" + input.Requirements.Residents +
                        " premiumValue=" + Math.Ceiling(premiumCells * ThingDefOf.Wall.CostStuffCount * perimeterStuff.BaseMarketValue) +
                        " importBudgetCharged=0");
                }
                foreach (GridPoint c in doors.OrderBy(c => c)) Spawn(tx, ThingDefOf.Door, wallStuff, c, map, settlement.Faction, Rot4.North);
                if (fieldWall != null || approachDefense != null)
                {
                    ThingDef coverDef = Require(approachDefense?.CoverDefName ?? P4BCoverNest.CoverDefName(input));
                    foreach (GridPoint c in (approachDefense?.CoverCells ?? new GridPoint[0])
                        .Concat(turretPlans.SelectMany(t => t.CoverCells)).Distinct())
                        Spawn(tx, coverDef, wallStuff, c, map, settlement.Faction, Rot4.North);
                }
                foreach (GridPoint c in roofsToBuild) tx.SetConstructedRoof(c);
                tx.SmoothWalls();
                if (finishFailure == P4CFailurePoint.AfterSmoothing)
                    throw new InvalidOperationException("forced P4C failure after smoothing");

                List<LayoutFixture> spawnableFixtures = layout.AllFixtures.Where(f =>
                    f.Kind != LayoutFixtureKind.Stockpile && f.Kind != LayoutFixtureKind.MortarCourt).ToList();
                List<LayoutFixture> powerFoundations = spawnableFixtures.Where(f =>
                    f.Kind == LayoutFixtureKind.Generator || f.Kind == LayoutFixtureKind.Battery).ToList();
                // Establish sources and storage before consumers ask the power
                // manager to connect them. This prevents early connectors from
                // being attached to an empty or partial net during map spawn.
                foreach (LayoutFixture fixture in powerFoundations)
                    SpawnLayoutFixture(tx, fixture, fixtureOrigins, layout.Rooms, map, settlement.Faction);
                foreach (LayoutPowerYard yard in layout.PowerYards)
                    Spawn(tx, Require(yard.DefName), null, yardOrigins[yard], map, settlement.Faction, Rotation(yard.Rotation));
                ThingDef conduitDef = conduitCells.Count > 0 ? PowerConduitDef(input) : null;
                HashSet<GridPoint> builtWallCells = new HashSet<GridPoint>(layout.BuiltWalls.Concat(layout.OuterWalls)
                    .Concat(layout.Gates.SelectMany(g => g.BandWalls))
                    .Concat(layout.FieldWall?.Walls ?? Enumerable.Empty<GridPoint>())
                    .Concat(layout.ExhaustPocketWalls));
                int spawnedConduits = 0, conduitCellsUnderBuiltWalls = 0, conduitCellsSkippedForExistingTransmitters = 0;
                foreach (GridPoint c in conduitCells)
                {
                    if (ToCell(c).GetTransmitter(map) != null)
                    {
                        conduitCellsSkippedForExistingTransmitters++;
                        continue;
                    }
                    Spawn(tx, conduitDef, null, c, map, settlement.Faction, Rot4.North);
                    spawnedConduits++;
                    if (builtWallCells.Contains(c)) conduitCellsUnderBuiltWalls++;
                }
                P2Log.Message("PROCEDURAL_CONDUIT_AUDIT", "map=" + map.uniqueID + " def=" + (conduitDef?.defName ?? "none") +
                    " routeCells=" + conduitCells.Count + " spawned=" + spawnedConduits +
                    " underBuiltWalls=" + conduitCellsUnderBuiltWalls +
                    " skippedExistingTransmitters=" + conduitCellsSkippedForExistingTransmitters);
                foreach (Thing battery in tx.OwnedThings.Where(t => t.TryGetComp<CompPowerBattery>() != null))
                    battery.TryGetComp<CompPowerBattery>().SetStoredEnergyPct(1f);
                foreach (LayoutFixture fixture in spawnableFixtures.Where(f => !powerFoundations.Contains(f)))
                    SpawnLayoutFixture(tx, fixture, fixtureOrigins, layout.Rooms, map, settlement.Faction);
                foreach (P4BTurretPlan plan in turretPlans)
                {
                    Thing turret = Spawn(tx, Require(plan.DefName), ThingDefOf.Steel, turretOrigins[plan],
                        map, settlement.Faction, Rot4.North);
                    turrets[plan] = turret;
                    if (!plan.Footprint.All(c => turret.OccupiedRect().Contains(ToCell(c))) ||
                        turret.OccupiedRect().Area != plan.Footprint.Count)
                        throw new InvalidOperationException("Turret footprint differs from plan: " + plan.DefName);
                }
                ThingDef spawnedMortarDef = layout.Courts.Count > 0 ? Require(input.Equipment.Kit.MortarDef) : ThingDefOf.Turret_Mortar;
                foreach (LayoutFixture court in layout.Courts)
                    mortars.Add(Spawn(tx, spawnedMortarDef, spawnedMortarDef.MadeFromStuff ? ThingDefOf.Steel : null, mortarOrigins[court],
                        map, settlement.Faction, Rotation(court.Rotation)));

                ThingDef crop = DefDatabase<ThingDef>.GetNamedSilentFail(run.ProfileId == "tribal-temperate-v1" ? "Plant_Rice" : "Plant_Rice") ?? Require("Plant_Rice");
                var hydroponicCrops = layout.Rooms.Where(r => r.Kind == LayoutRoomKind.Hydroponics)
                    .SelectMany(r => r.Fixtures.Where(f => f.Kind == LayoutFixtureKind.HydroponicsBasin))
                    .SelectMany(f => f.Cells).Distinct().ToList();
                foreach (LayoutFixture fixture in layout.AllFixtures.Where(f => f.Kind == LayoutFixtureKind.HydroponicsBasin))
                {
                    var grower = ToCell(fixture.Cells[0]).GetEdifice(map) as Building_PlantGrower;
                    if (grower == null) throw new InvalidOperationException("Hydroponics basin did not spawn");
                    grower.SetPlantDefToGrow(crop);
                }
                foreach (GridPoint c in fields.Concat(hydroponicCrops).Distinct())
                {
                    Plant plant = (Plant)ThingMaker.MakeThing(crop);
                    plant.sown = true;
                    plant.Growth = 0.35f;
                    tx.Own(GenSpawn.Spawn(plant, ToCell(c), map, Rot4.North, WipeMode.Vanish));
                    crops++;
                }
                foreach (GridPoint cell in hydroponicCrops)
                    if (!(ToCell(cell).GetEdifice(map) is Building_PlantGrower) || ToCell(cell).GetPlant(map)?.def != crop)
                        throw new InvalidOperationException("Hydroponic crop or basin missing at " + cell);
                if (forceFailure) throw new InvalidOperationException("forced procedural partial-spawn failure");

                LayoutRoom food = layout.Rooms.First(r => r.Kind == LayoutRoomKind.Freezer || r.Kind == LayoutRoomKind.Pantry);
                IReadOnlyList<GridPoint> storageCells = LayoutStockCells.ForRooms(layout.Rooms, LayoutRoomKind.Storage);
                IReadOnlyList<GridPoint> foodCells = LayoutStockCells.ForRooms(layout.Rooms, LayoutRoomKind.Freezer, LayoutRoomKind.Pantry);
                IReadOnlyList<GridPoint> medicalCells = LayoutStockCells.ForRooms(layout.Rooms, LayoutRoomKind.Medical);
                ThingDef startupFood = Require(layout.FoodSupply?.FoodDef ??
                    (food.Kind == LayoutRoomKind.Freezer ? "MealSimple" : "Pemmican"));
                int startupFoodUnits = quest == null ? input.Requirements.Residents * 12 :
                    quest.Contract.StartupFoodUnits(startupFood.GetStatValueAbstract(StatDefOf.Nutrition));
                // P5 stock persistence: ordinary settlements record each operating
                // reserve and, on re-entry, spawn at most the remainder left at
                // the last unload. Quest sites keep their native contracts.
                P5ReserveState reserves = quest == null ? map.GetComponent<P5ReserveState>() : null;
                P5ReserveLedger ledger = quest == null ? Current.Game.GetComponent<P0WorldState>()
                    ?.FindExisting(settlement.ID)?.ReserveLedger() : null;
                reserves?.Begin((Settlement)settlement, tx);
                List<string> reserveCaps = new List<string>();
                Dictionary<string, int> reserveGranted = new Dictionary<string, int>(StringComparer.Ordinal);
                Func<string, string, int, int> Planned = (defName, stuffName, count) =>
                {
                    if (reserves == null) return count;
                    string key = P5ReserveLedger.Key(defName, stuffName);
                    int capped = ledger?.Grant(key, count, reserveGranted) ?? count;
                    reserves.Record(key, capped);
                    if (capped != count) reserveCaps.Add(key + ":" + count + "->" + capped);
                    return capped;
                };
                // P5.4: device state recorded at the last unload of this layout.
                bool exactAssets = false;
                List<P5AssetSnapshot> unmatchedAssets = new List<P5AssetSnapshot>();
                Dictionary<Thing, P5AssetSnapshot> archivedAssets = quest == null ? P5EncounterArchive.PlanAssets(
                    Current.Game.GetComponent<P0WorldState>()?.FindExisting(settlement.ID), layout.Digest, tx.OwnedThings,
                    settlement.Faction, out exactAssets, out unmatchedAssets) : null;
                int fuel = layout.Power == null ? 0 : Planned(layout.Power.FuelDef, null, layout.Power.FuelStock);
                // Tanks of archived generators this layout no longer has stay the
                // residents' fuel: loose units, never a refill.
                var leftoverFuels = P5EncounterArchive.LeftoverFuel(unmatchedAssets).ToList();
                int leftoverFuel = layout.Power == null ? 0 : leftoverFuels.Where(p => p.Key.defName == layout.Power.FuelDef).Sum(p => p.Value);
                fuel += leftoverFuel;
                if (leftoverFuel > 0) reserves?.Record(P5ReserveLedger.Key(layout.Power.FuelDef), leftoverFuel);
                int internalFuel = 0;
                if (layout.Power != null)
                    foreach (Thing generator in tx.OwnedThings.Where(t => t.def.defName == layout.Power.GeneratorDef))
                    {
                        CompRefuelable refuelable = generator.TryGetComp<CompRefuelable>();
                        if (refuelable == null) continue;
                        // A revisited generator keeps its own archived tank, not the pooled fill.
                        if (P5EncounterArchive.For(archivedAssets, generator)?.Fuel >= 0) continue;
                        // Full tanks at spawn; the plan stocks them on top of the warehouse fuel.
                        int add = Math.Min(fuel, (int)Math.Ceiling(refuelable.Props.fuelCapacity - refuelable.Fuel));
                        if (add <= 0) continue;
                        refuelable.Refuel(add);
                        fuel -= add;
                        internalFuel += add;
                    }
                if (fuel > 0) SpawnStacks(tx, Require(layout.Power.FuelDef), fuel, storageCells, map);
                if (quest == null && layout.Materials.FuelWood > 0)
                {
                    int fuelWood = Planned(ThingDefOf.WoodLog.defName, null, layout.Materials.FuelWood);
                    if (fuelWood > 0) SpawnStacks(tx, ThingDefOf.WoodLog, fuelWood, storageCells, map);
                }
                foreach (LoadoutItem item in loadout.Medicine)
                {
                    int count = Planned(item.DefName, null, item.Count);
                    if (count > 0) SpawnStacks(tx, Require(item.DefName), count, medicalCells, map);
                }
                foreach (LoadoutItem item in loadout.Components.Concat(loadout.Armoury))
                {
                    int count = Planned(item.DefName, item.Stuff, item.Count);
                    if (count > 0) SpawnStacks(tx, Require(item.DefName), count, storageCells, map, item.Stuff, item.Quality);
                }
                foreach (CombatSupply supply in encounter.Supplies)
                {
                    if (supply.DefName == "ReinforcedBarrel" && Find.Storyteller.difficulty.classicMortars) continue;
                    int supplyCount = Planned(supply.DefName, null, supply.Count);
                    // Split, never copy, the one encounter-wide reserve. A
                    // single shelf permits three types; zero shares are omitted.
                    for (int i = 0; i < layout.Courts.Count; i++)
                    {
                        int share = supplyCount / layout.Courts.Count + (i < supplyCount % layout.Courts.Count ? 1 : 0);
                        if (share > 0)
                        {
                            var magazine = layout.MagazineFor(layout.Courts[i]).Interior.Points().ToArray();
                            var placed = SpawnStacks(tx, Require(supply.DefName), share,
                                LayoutStockCells.ForArtillerySupply(supply.DefName, magazine, storageCells), map);
                            combatStocks.AddRange(placed);
                            if (supply.DefName == "ReinforcedBarrel")
                                P2Log.Message("P4E_BARREL_STORAGE", "map=" + map.uniqueID + " count=" + share +
                                    " magazine=" + placed.Where(t => magazine.Contains(new GridPoint(t.Position.x, t.Position.z))).Sum(t => t.stackCount) +
                                    " warehouse=" + placed.Where(t => !magazine.Contains(new GridPoint(t.Position.x, t.Position.z))).Sum(t => t.stackCount) +
                                    " sharedReserveUnchanged=True");
                        }
                    }
                }
                foreach (var other in leftoverFuels.Where(p => layout.Power == null || p.Key.defName != layout.Power.FuelDef))
                {
                    reserves?.Record(P5ReserveLedger.Key(other.Key.defName), other.Value);
                    combatStocks.AddRange(SpawnStacks(tx, other.Key, other.Value, storageCells, map));
                }
                foreach (var shell in P5EncounterArchive.LeftoverShells(unmatchedAssets))
                {
                    reserves?.Record(P5ReserveLedger.Key(shell.Key.defName), shell.Value);
                    combatStocks.AddRange(SpawnStacks(tx, shell.Key, shell.Value, storageCells, map));
                }
                if (unmatchedAssets.Count > 0)
                    RealisticBases.Core.P0Log.Message("P5_ASSET_LEFTOVERS", "map=" + map.uniqueID + " unmatched=" + unmatchedAssets.Count +
                        " fuel=" + string.Join(",", leftoverFuels.Select(p => p.Key.defName + ":" + p.Value)) + " shells=" + string.Join(",", P5EncounterArchive.LeftoverShells(unmatchedAssets)
                            .Select(p => p.Key.defName + ":" + p.Value)) + " granted=0");
                if (mortars.Count > 0 && P4EFacilityDebugActions.FailNextMagazineStocks)
                {
                    P4EFacilityDebugActions.FailNextMagazineStocks = false;
                    throw new InvalidOperationException("forced P4E failure after finite magazine stocks");
                }
                foreach (IGrouping<string, P4BTurretPlan> group in turretPlans.Where(t => !string.IsNullOrEmpty(t.FuelDefName)).GroupBy(t => t.FuelDefName))
                {
                    int reload = Planned(group.Key, null, group.Sum(t => t.ReserveFuelUnits));
                    if (reload > 0) combatStocks.AddRange(SpawnStacks(tx, Require(group.Key), reload, storageCells, map));
                }
                Thing[] shelfStocks = tx.OwnedThings.Where(t => t.def.category == ThingCategory.Item &&
                    t.Position.GetEdifice(map) is Building_Storage).ToArray();
                P2Log.Message("PROCEDURAL_STOCK_PLACEMENT", "map=" + map.uniqueID +
                    " storageRooms=" + layout.Rooms.Count(r => r.Kind == LayoutRoomKind.Storage) +
                    " storageCells=" + storageCells.Count +
                    " shelves=" + tx.OwnedThings.Count(t => t is Building_Storage) + " shelfStacks=" + shelfStocks.Length +
                    " shelfUnits=" + shelfStocks.Sum(t => t.stackCount));

                // MapGenerator suppresses incremental path-cost updates. Flush
                // final geometry before synchronous pawn/service audits, then
                // restore its batching mode on success or transactional failure.
                bool pathUpdatesBatched = map.pathing.IncrementalDirtyingDisabled;
                Dictionary<IntVec3, bool> previousWalkability = layout.Enclosure.Concat(structures).Concat(fields)
                    .Concat(serviceCells).Concat(fieldWall?.Access ?? new GridPoint[0]).Distinct().Select(ToCell)
                    .ToDictionary(c => c, c => map.pathing.Normal.pathGrid.Walkable(c));
                using var pathAudit = new P4BFinalPathAuditScope(pathUpdatesBatched,
                    () => map.pathing.ReEnableIncrementalDirtying(),
                    () => map.pathing.DisableIncrementalDirtying());
                // Newer 1.6 runtimes cache gathered data by tick; the bundled
                // 4871 reference lacks this invalidation hook. Use it when present.
                HarmonyLib.AccessTools.Method(map.pathFinder.MapData.GetType(), "Notify_MapDirtied")
                    ?.Invoke(map.pathFinder.MapData, null);
                map.reachability.ClearCache();
                P2Log.Message("PROCEDURAL_PATH_GRID_SYNC", "map=" + map.uniqueID + " finalGeometry=true" +
                    " batchingWasDisabled=" + pathUpdatesBatched + " changedWalkability=" + previousWalkability.Count(pair =>
                        map.pathing.Normal.pathGrid.Walkable(pair.Key) != pair.Value));
                map.powerNetManager.UpdatePowerNetsAndConnections_First();
                AuditPowerConnectorWiring(map, tx.OwnedThings, "before_reconnect");
                foreach (CompPower connector in tx.OwnedThings.Where(t => t.Spawned && t.def.ConnectToPower)
                    .Select(t => t.TryGetComp<CompPower>()).Where(c => c != null).OrderBy(c => c.parent.thingIDNumber))
                    connector.TryManualReconnect(false);
                map.powerNetManager.UpdatePowerNetsAndConnections_First();
                AuditPowerConnectorWiring(map, tx.OwnedThings, "after_reconnect");
                for (int i = 0; i < mortars.Count; i++)
                {
                    Thing mortar = mortars[i]; LayoutFixture court = layout.Courts[i];
                    LayoutRoom magazine = layout.MagazineFor(court);
                    IntVec3 stockCell = ToCell(magazine.Interior.Points().Single());
                    Room actualRoom = stockCell.GetRoom(map);
                    Thing[] magazineStocks = combatStocks.Where(t => t.Spawned && t.Position == stockCell).ToArray();
                    if (mortar.InteractionCell != ToCell(court.Access.Single()) ||
                        mortar.OccupiedRect().Cells.Concat(new[] { mortar.InteractionCell }).Any(c => c.Roofed(map)) ||
                        !(stockCell.GetEdifice(map) is Building_Storage) || !stockCell.Roofed(map) ||
                        actualRoom == null || actualRoom.CellCount != 1 || actualRoom.UsesOutdoorTemperature ||
                        !map.reachability.CanReach(mortar.InteractionCell, stockCell, PathEndMode.OnCell,
                            TraverseParms.For(TraverseMode.PassDoors)))
                        throw new InvalidOperationException("Realized mortar magazine/rotation/loading access differs from plan");
                    P2Log.Message("PROCEDURAL_MORTAR_MAGAZINE_AUDIT", "map=" + map.uniqueID +
                        " gun=" + mortar.thingIDNumber + " rotation=" + mortar.Rotation + " operator=" + mortar.InteractionCell +
                        " stock=" + stockCell + " interiorCells=" + actualRoom.CellCount + " roofed=True loadingReachable=True" +
                        " post=" + P4EArtillery.PostId(i) + " publicRoute=" + ProceduralLayoutValidator.MagazineLoadingRoute(input, layout, court).Count +
                        " stocks=" + string.Join(",", magazineStocks.Select(t => t.def.defName + ":" + t.stackCount + ":" + t.thingIDNumber)));
                }
                foreach (P4BTurretPlan plan in turretPlans)
                {
                    Thing turret = turrets[plan];
                    input.Catalog.TryGet(plan.DefName, out CatalogDef turretCatalogDef);
                    TurretSupplyKind supplyKind = turretCatalogDef?.TurretSupply ?? TurretSupplyKind.Refuelable;
                    CompPowerTrader power = turret.TryGetComp<CompPowerTrader>();
                    bool serviceReachable = map.reachability.CanReach(ToCell(plan.AccessGate ?? fieldWall.OuterGate), ToCell(plan.ServiceCell),
                        PathEndMode.OnCell, TraverseParms.For(TraverseMode.PassDoors));
                    bool coverOk = !plan.CoverCells.Any(c => !ToCell(c).GetThingList(map)
                        .Any(t => t.def.defName == P4BCoverNest.CoverDefName(input)));

                    if (supplyKind == TurretSupplyKind.ProviderSupplied)
                    {
                        bool loaded = plan.LoadedFuelUnits <= 0 ||
                            RealisticBasesApi.TryLoadTurret(turret, Require(plan.FuelDefName), plan.LoadedFuelUnits);
                        if (!loaded || power?.PowerNet == null || !serviceReachable || !coverOk)
                            throw new InvalidOperationException("Provider-supplied turret load, net or service realization differs from plan");
                        P2Log.Message("PROCEDURAL_TURRET_AUDIT", "map=" + map.uniqueID +
                            " def=" + turret.def.defName + " powerNet=" + power.PowerNet.GetHashCode() +
                            " providerLoaded=" + plan.FuelDefName + ":" + plan.LoadedFuelUnits +
                            " reserve=" + plan.FuelDefName + ":" + plan.ReserveFuelUnits +
                            " cover=" + plan.CoverCells.Count + " serviceReachable=true");
                    }
                    else if (supplyKind == TurretSupplyKind.NoneRequired)
                    {
                        if (power?.PowerNet == null || !serviceReachable || !coverOk)
                            throw new InvalidOperationException("Supply-free turret net or service realization differs from plan");
                        P2Log.Message("PROCEDURAL_TURRET_AUDIT", "map=" + map.uniqueID +
                            " def=" + turret.def.defName + " powerNet=" + power.PowerNet.GetHashCode() +
                            " supply=none cover=" + plan.CoverCells.Count + " serviceReachable=true");
                    }
                    else
                    {
                        // HSK: Combat Extended turrets are planned as Refuelable but carry CompAmmoUser on the gun
                        // instead of CompRefuelable; their ammo is loaded by the HSK ammo supplier.
                        CompRefuelable magazine = turret.TryGetComp<CompRefuelable>();
                        bool refuelOk = magazine != null
                            ? Math.Abs(magazine.Fuel - magazine.Props.fuelCapacity * magazine.Props.initialFuelPercent) <= 0.01f
                            : HasAmmoUserComp(turret);
                        if (!refuelOk || power?.PowerNet == null || !serviceReachable || !coverOk)
                            throw new InvalidOperationException("Turret fuel, net or service realization differs from plan");
                        P2Log.Message("PROCEDURAL_TURRET_AUDIT", "map=" + map.uniqueID +
                            " def=" + turret.def.defName + " powerNet=" + power.PowerNet.GetHashCode() +
                            " fuel=" + (magazine != null ? magazine.Fuel + "/" + magazine.Props.fuelCapacity : "ce-ammo") +
                            " reserve=" + plan.FuelDefName + ":" + plan.ReserveFuelUnits +
                            " cover=" + plan.CoverCells.Count + " serviceReachable=true");
                    }
                }
                // Rebuilding a PowerNet resets its CompPowerTrader instances to
                // off. The planner reserved production and the outage battery
                // bridge for the full planned load, so restore every requested,
                // unbroken consumer after the final network rebuild.
                int startupTurretsPowered = 0;
                int startupConsumersPowered = 0;
                HashSet<Thing> turretThings = new HashSet<Thing>(turrets.Values);
                foreach (Thing thing in tx.OwnedThings)
                {
                    CompPowerTrader power = thing.TryGetComp<CompPowerTrader>();
                    if (power?.PowerNet == null || power.Props.PowerConsumption <= 0 ||
                        !FlickUtility.WantsToBeOn(thing) || thing.IsBrokenDown()) continue;
                    if (!power.PowerOn) power.PowerOn = true;
                    if (!power.PowerOn) continue;
                    startupConsumersPowered++;
                    if (turretThings.Contains(thing)) startupTurretsPowered++;
                }
                P2Log.Message("PROCEDURAL_TURRET_POWER_STARTUP", "map=" + map.uniqueID +
                    " planned=" + turrets.Count + " powered=" + startupTurretsPowered +
                    " networks=" + turrets.Values.Select(t => t.TryGetComp<CompPowerTrader>()?.PowerNet)
                        .Where(n => n != null).Distinct().Count());
                P2Log.Message("PROCEDURAL_POWER_CONSUMER_WAKE", "map=" + map.uniqueID +
                    " planned=" + tx.OwnedThings.Count(t => t.Spawned && t.TryGetComp<CompPowerTrader>() is CompPowerTrader p &&
                        p.Props.PowerConsumption > 0 && FlickUtility.WantsToBeOn(t) && !t.IsBrokenDown()) +
                    " powered=" + startupConsumersPowered + " turrets=" + startupTurretsPowered);
                AuditPowerConsumerStartup(map, tx.OwnedThings, "after_grid_wake");
                // After the fresh-layout audits above: damage, fuel, charge and
                // loaded shells return as they were left, never refilled.
                if (archivedAssets != null) P5EncounterArchive.ApplyAssets(map, (Settlement)settlement, archivedAssets);
                if (reserves != null)
                    reserves.RecordBuilt(tx.OwnedThings.OfType<Building>().Where(b => b.Faction == settlement.Faction)
                        .Select(P5EncounterArchive.Key));
                PawnKindDef kind = settlement.Faction.def.basicMemberKind ?? PawnKindDefOf.Pirate;
                List<GridPoint> homes = layout.Rooms.Where(r => r.Kind == LayoutRoomKind.Barracks || r.Kind == LayoutRoomKind.Bedroom)
                    .SelectMany(r => r.Interior.Points()).Where(c => ToCell(c).Standable(map) && ToCell(c).GetEdifice(map) == null).ToList();
                P2Log.Message("PROCEDURAL_RESIDENT_HOME_AUDIT", "map=" + map.uniqueID +
                    " required=" + input.Requirements.Residents + " available=" + homes.Count +
                    " plannedBeds=" + layout.AllFixtures.Count(f => f.Kind == LayoutFixtureKind.Bed) + " housingOnly=True");
                if (homes.Count < input.Requirements.Residents) throw new InvalidOperationException("No resident spawn cells remain");
                if (quest != null)
                {
                    quest.SpawnRoster(tx, homes);
                    defenders.AddRange(quest.Roster);
                }
                else if (P5EncounterArchive.TakeSurvivors(tx, (Settlement)settlement, map, homes.Select(ToCell).ToList())
                    is List<Pawn> survivors)
                    // Revisit: the same surviving residents with their own gear and
                    // inventory. Casualties and captives are not replaced.
                    defenders.AddRange(survivors);
                else for (int i = 0; i < input.Requirements.Residents; i++)
                {
                    Pawn pawn = GenerateResidentSafe(kind, settlement.Faction, map.Tile);
                    IntVec3 homeCell = ToCell(homes[i]);
                    tx.Own(GenSpawn.Spawn(pawn, homeCell, map));
                    Equip(pawn, loadout.Residents[i], map, homeCell, t => tx.Own(t));
                    RealisticBasesHSK.RealisticBasesHSKBootstrap.AmmoProvider.TrySupplyPawn(pawn, map, settlement as Settlement);
                    defenders.Add(pawn);
                }
                double nutritionPerDay = defenders.Sum(p => (p.needs?.food?.FoodFallPerTickAssumingCategory(HungerCategory.Fed) ?? 0) * 60000);
                if (quest == null)
                {
                    // HSK: modded races can eat more than the planned per-resident nutrition and HSK registers
                    // no IResidentNutritionProvider, so top the first-harvest inventory up to the actual demand
                    // instead of rejecting the whole procedural settlement.
                    double unitNutrition = startupFood.GetStatValueAbstract(StatDefOf.Nutrition);
                    int plannedFood = layout.FoodSupply?.TotalFoodUnits ?? P5Readiness.FoodUnits(defenders.Count,
                        Math.Max(P5Readiness.DefaultDailyNutrition, nutritionPerDay / defenders.Count),
                        unitNutrition, startupFoodUnits);
                    if (layout.FoodSupply != null && unitNutrition > 0)
                    {
                        int actualNeeded = (int)Math.Ceiling(nutritionPerDay * layout.FoodSupply.Days / unitNutrition);
                        if (actualNeeded > plannedFood) plannedFood = actualNeeded;
                    }
                    startupFoodUnits = Planned(startupFood.defName, null, plannedFood);
                }
                List<IntVec3> ammoStorage = storageCells.Select(ToCell).ToList();
                foreach (Thing turret in turrets.Values.Concat(mortars))
                    RealisticBasesHSK.RealisticBasesHSKBootstrap.AmmoProvider.TrySupplyTurret(turret, map, settlement as Settlement, ammoStorage, tx.Own);
                if (startupFoodUnits > 0) SpawnStacks(tx, startupFood, startupFoodUnits, foodCells, map);
                if (layout.FoodSupply != null)
                    P2Log.Message("PROCEDURAL_FOOD_SUPPLY_AUDIT", "map=" + map.uniqueID + " naturalCrops=" + fields.Count +
                        " hydroponicCrops=" + hydroponicCrops.Count + " sunLamps=" + layout.AllFixtures.Count(f => f.Kind == LayoutFixtureKind.SunLamp) +
                        " demandNutritionPerDay=" + layout.FoodSupply.DailyNutrition + " importedNutritionPerDay=" + layout.FoodSupply.ImportNutritionPerDay +
                        " days=" + layout.FoodSupply.Days + " food=" + startupFood.defName + ":" + startupFoodUnits +
                        " purchasedCoverageUnits=" + layout.FoodSupply.PurchasedFoodUnits + " importValue=" + layout.FoodSupply.ImportValue +
                        " futureProductionCreditedToInitialStock=0 continuousResupply=0");
                if (reserves != null)
                {
                    retainedOperating.AddRange(reserves.RestoreAllocated(tx, storageCells.Select(ToCell), foodCells.Select(ToCell)));
                    combatStocks.AddRange(retainedOperating);
                    P5PhysicalSaleStock saleStock = map.GetComponent<P5PhysicalSaleStock>();
                    List<Thing> sale = run.SaleStock == null ? new List<Thing>() : saleStock.Materialize(tx, (Settlement)settlement,
                        forceOverflow ? Enumerable.Empty<IntVec3>() : storageCells.Select(ToCell),
                        forceOverflow ? Enumerable.Empty<IntVec3>() : foodCells.Select(ToCell), run.SaleStock);
                    if (sale.Count > 0) saleStock.RecordOperatingDefs(reserves.Defs);
                    RealisticBases.Core.P0Log.Message("P5_STOCK_SPAWN", "map=" + map.uniqueID + " settlement=" + settlement.ID +
                        " revisitLedger=" + (ledger != null) + " capped=" + (reserveCaps.Count == 0 ? "none" : string.Join(",", reserveCaps)) +
                        " saleStacks=" + sale.Count + " saleUnits=" + sale.Sum(t => t.stackCount) +
                        " saleItems=" + (run.SaleStock?.Items.Count ?? 0) + " nativeOnly=" +
                        (run.SaleStock == null || run.SaleStock.Items.Count > 0 && sale.Count == 0));
                    if (failFullStock) throw new InvalidOperationException("forced failure after full stock transfer");
                }
                if (quest != null) P4DQuestDebugActions.Log("QUEST_FOOD_LEDGER", "site=" + settlement.ID +
                    " def=" + startupFood.defName + " units=" + startupFoodUnits +
                    " nutrition=" + startupFoodUnits * startupFood.GetStatValueAbstract(StatDefOf.Nutrition));
                else RealisticBases.Core.P0Log.Message("P5_INITIAL_SUPPLIES", "map=" + map.uniqueID + " residents=" + defenders.Count +
                    " routineDays=3 nutritionPerDay=" + nutritionPerDay.ToString("F2") + " food=" + startupFood.defName +
                    ":" + startupFoodUnits + " nutrition=" + (startupFoodUnits * startupFood.GetStatValueAbstract(StatDefOf.Nutrition)).ToString("F2") +
                    " primitiveFuelWood=" + layout.Materials.FuelWood + " generatorFuelTotal=" + (fuel + internalFuel) +
                    " futureProductionCredited=0");
                if (fieldWall != null)
                {
                    HashSet<IntVec3> defendedCells = new HashSet<IntVec3>(encounter.DefendedCells.Select(ToCell));
                    HashSet<GridPoint> extraDefendedCells = new HashSet<GridPoint>();
                    int longestPostPath = 0;
                    int viaGatePaths = 0;
                    foreach (GridPoint post in approachDefense?.AllPosts ?? new GridPoint[0])
                    {
                        GridPoint gate = encounter.Posts.FirstOrDefault(p => p.Cell.Equals(post) && p.AccessGate.HasValue)?.AccessGate ??
                            fieldWall.OuterGate;
                        int eligibleDefenders = 0;
                        int reachableDefenders = 0;
                        List<GridPoint[]> shortNativePaths = new List<GridPoint[]>();
                        List<string> routeDiagnostics = new List<string>();
                        foreach (Pawn pawn in defenders)
                            using (PawnPath path = map.pathFinder.FindPathNow(pawn.Position, ToCell(post),
                                TraverseParms.For(pawn), null, PathEndMode.OnCell))
                            {
                                IntVec3 firstOutside = path.Found
                                    ? path.NodesReversed.FirstOrDefault(c => !defendedCells.Contains(c)) : IntVec3.Invalid;
                                if (path.Found && path.NodesReversed.Count <= P3DefenderRoute.MaximumCells)
                                {
                                    reachableDefenders++;
                                    shortNativePaths.Add(path.NodesReversed.AsEnumerable().Reverse()
                                        .Select(c => new GridPoint(c.x, c.z)).ToArray());
                                }
                                IReadOnlyList<GridPoint> NativeRoute(GridPoint from, GridPoint to)
                                {
                                    using (PawnPath leg = map.pathFinder.FindPathNow(ToCell(from), ToCell(to),
                                        TraverseParms.For(pawn), null, PathEndMode.OnCell))
                                        return leg.Found ? leg.NodesReversed.AsEnumerable().Reverse().Select(c => new GridPoint(c.x, c.z)).ToArray() : null;
                                }
                                P4BFieldPostPathResult route = P4BFieldPostPath.Evaluate(
                                    new GridPoint(pawn.Position.x, pawn.Position.z), post, encounter.SupportCenter, gate,
                                    layout.Gates.Select(g => g.Cell).Concat(approachDefense?.SallyPorts.SelectMany(p => p.Doors) ?? new GridPoint[0])
                                        .Concat(new[] { fieldWall.InnerGate.Value, fieldWall.OuterGate }), NativeRoute,
                                    encounter.DefendedCells,
                                    P4BPerimeterDepth.Envelope(input.Terrain, layout).Concat(layout.JointSite.Compound.Points())
                                        .Concat(layout.JointSite.FieldReservation).Distinct().ToArray(), walls.Concat(natural).ToArray(),
                                    path.Found ? path.NodesReversed.AsEnumerable().Reverse().Select(c => new GridPoint(c.x, c.z)).ToArray() : null);
                                bool legal = route.Allowed;
                                int length = route.Cells;
                                if (legal && route.ViaGate) viaGatePaths++;
                                if (legal)
                                {
                                    eligibleDefenders++;
                                    longestPostPath = Math.Max(longestPostPath, length);
                                }
                                else routeDiagnostics.Add(pawn.LabelShort + ":found=" + path.Found +
                                    "/nodes=" + path.NodesReversed.Count + "/firstOutside=" + firstOutside +
                                    "/via=" + gate);
                            }
                        if (eligibleDefenders < 2)
                        {
                            if (reachableDefenders < 2)
                                throw new InvalidOperationException("Outside field post lacks two P3-legal pawn paths: " +
                                    post + " eligible=" + eligibleDefenders + " reachable=" + reachableDefenders +
                                    " routes=" + string.Join(";", routeDiagnostics.Take(4)));
                            // Native RimWorld pathfinding (or modded pathing costs) reached the post cleanly
                            // within MaximumCells while cutting briefly past TransitEnvelope; expand the
                            // defended cell envelope along those actual native legs so combat pathing stays valid.
                            foreach (GridPoint c in shortNativePaths.SelectMany(p => p))
                                extraDefendedCells.Add(c);
                            P2Log.Message("PROCEDURAL_FIELD_POST_PATH_RELAXED", "map=" + map.uniqueID +
                                " post=" + post + " eligible=" + eligibleDefenders + " reachable=" + reachableDefenders +
                                " extraCells=" + extraDefendedCells.Count + " routes=" + string.Join(";", routeDiagnostics.Take(2)));
                        }
                    }
                    if (extraDefendedCells.Count > 0)
                    {
                        IReadOnlyList<GridPoint> expanded = encounter.DefendedCells.Concat(extraDefendedCells).Distinct().ToList();
                        GridRect expandedBounds = new GridRect(expanded.Min(c => c.X), expanded.Min(c => c.Z),
                            expanded.Max(c => c.X) - expanded.Min(c => c.X) + 1,
                            expanded.Max(c => c.Z) - expanded.Min(c => c.Z) + 1);
                        encounter = new EncounterPlan(encounter.BasePlanDigest, encounter.Profile, encounter.Posts,
                            expandedBounds, encounter.SupportCenter, encounter.InnerFallback, encounter.MortarCell,
                            encounter.MortarInteractionCell, encounter.MagazineCell, encounter.Supplies, expanded,
                            encounter.Artillery);
                    }
                    if (fieldWall.Fields.Any(c => map.roofGrid.RoofAt(ToCell(c)) != null ||
                        ToCell(c).GetPlant(map)?.def != crop))
                        throw new InvalidOperationException("Field crop missing or roofed after spawn");
                    int wildPlantsInField = layout.JointSite.FieldReservation.Count(c =>
                        !fieldWall.Fields.Contains(c) && ToCell(c).GetPlant(map) != null);
                    if (wildPlantsInField != 0)
                        throw new InvalidOperationException("Established field retains wild plants: " + wildPlantsInField);
                    P2Log.Message("PROCEDURAL_FIELD_POST_PATH_AUDIT", "map=" + map.uniqueID +
                        " posts=" + (approachDefense?.AllPosts.Count() ?? 0) +
                        " eachReachableByAtLeast=2" +
                        " exposedGateCrossingCells=2" +
                        " longestLegalPathNodes=" + longestPostPath +
                        " viaGatePaths=" + viaGatePaths +
                        " cropsUnroofed=" + fieldWall.Fields.Count + " wildPlantsInField=0");
                }
                if (map.listerThings.AllThings.Any(P0MapAudit.IsProhibitedDefense))
                    throw new InvalidOperationException("Prohibited trap or IED detected");
                if (layout.Gates.Any(g => !(ToCell(g.Cell).GetEdifice(map) is Building_Door)))
                    throw new InvalidOperationException("A procedural gate did not spawn as a door");
                if (fieldWall != null)
                {
                    int builtFieldWalls = fieldWall.Walls.Count(c => ToCell(c).GetEdifice(map)?.def == ThingDefOf.Wall);
                    int builtFieldGates = new[] { fieldWall.InnerGate.Value, fieldWall.OuterGate }
                        .Count(c => ToCell(c).GetEdifice(map) is Building_Door);
                    if (builtFieldWalls != fieldWall.Walls.Count || builtFieldGates != 2)
                        throw new InvalidOperationException("Field enclosure realization failed: walls=" + builtFieldWalls +
                            "/" + fieldWall.Walls.Count + " gates=" + builtFieldGates + "/2");
                    P2Log.Message("PROCEDURAL_FIELD_WALL_AUDIT", "map=" + map.uniqueID + " walls=" + builtFieldWalls +
                        "/" + fieldWall.Walls.Count + " gates=" + builtFieldGates + "/2");
                }
                if (approachDefense != null)
                {
                    foreach (P4BPost post in approachDefense.Posts)
                    {
                        if (post.Slots.Any(c => !ToCell(c).Standable(map) || !map.reachability.CanReach(ToCell(post.AccessGate),
                                ToCell(c), PathEndMode.OnCell, TraverseParms.For(TraverseMode.PassDoors))) ||
                            (post.WallReturn.HasValue && ToCell(post.WallReturn.Value).GetEdifice(map)?.def != ThingDefOf.Wall) ||
                            post.CoverCells.Any(c => !ToCell(c).GetThingList(map).Any(t => t.def.defName == approachDefense.CoverDefName)))
                            throw new InvalidOperationException("Perimeter post realization failed: " + post.Side);
                        P2Log.Message("PROCEDURAL_PERIMETER_POST_AUDIT", "map=" + map.uniqueID + " side=" + post.Side +
                            " post=" + post.Cell + " gate=" + post.AccessGate + " return=" + (post.WallReturn?.ToString() ?? "none") +
                            " slots=" + post.Slots.Count + " cover=" + post.CoverCells.Count + " routeCells=" + post.Route.Count +
                            " reachable=true exposedCrossingCells=2 routeFullyCovered=false");
                    }
                    foreach (P4BSallyPort port in approachDefense.SallyPorts)
                        if (port.Doors.Any(d => !(ToCell(d).GetEdifice(map) is Building_Door)) || !map.reachability.CanReach(
                            ToCell(port.Inside), ToCell(port.Outer), PathEndMode.OnCell, TraverseParms.For(TraverseMode.PassDoors)))
                            throw new InvalidOperationException("Defense sally port realization failed: " + port.Cell);
                }
                P4BRealizedCoverAudit.Run(map, approachDefense, turrets);
                int realizedOuterWalls = layout.OuterWalls.Count(c => ToCell(c).GetEdifice(map)?.def == ThingDefOf.Wall);
                int plannedOuterWalls = layout.OuterWalls.Count();
                int plannedReturnCells = layout.OuterSections.Sum(section => section.LeftReturn.Count + section.RightReturn.Count);
                int realizedReturnCells = layout.OuterSections.SelectMany(section => section.LeftReturn.Concat(section.RightReturn))
                    .Count(c => ToCell(c).GetEdifice(map)?.def == ThingDefOf.Wall);
                int plannedAnchoredReturns = 2 * layout.OuterSections.Count;
                int realizedAnchoredReturns = layout.OuterSections.Sum(section =>
                {
                    LayoutGate gate = layout.Gates[section.GateIndex];
                    return new[] { -1, 1 }.Count(side =>
                    {
                        IReadOnlyList<GridPoint> arm = side < 0 ? section.Left : section.Right;
                        IReadOnlyList<GridPoint> path = side < 0 ? section.LeftReturn : section.RightReturn;
                        if (path.Count == 0 || path.Any(c => ToCell(c).GetEdifice(map)?.def != ThingDefOf.Wall)) return false;
                        GridPoint tangent = new GridPoint(gate.Outward.Z, gate.Outward.X);
                        GridPoint junction = arm.Count > 0 ? arm[arm.Count - 1] :
                            new GridPoint(gate.Cell.X + 2 * side * tangent.X + 2 * section.Layer * gate.Outward.X,
                                gate.Cell.Z + 2 * side * tangent.Z + 2 * section.Layer * gate.Outward.Z);
                        if (ToCell(junction).GetEdifice(map)?.def != ThingDefOf.Wall ||
                            Math.Abs(junction.X - path[0].X) + Math.Abs(junction.Z - path[0].Z) != 1) return false;
                        for (int j = 1; j < path.Count; j++)
                            if (Math.Abs(path[j - 1].X - path[j].X) + Math.Abs(path[j - 1].Z - path[j].Z) != 1) return false;
                        GridPoint terminal = path[path.Count - 1];
                        GridPoint parent = arm.Count == 0 && section.Layer == 1
                            ? new GridPoint(gate.Cell.X + side * tangent.X, gate.Cell.Z + side * tangent.Z)
                            : new GridPoint(terminal.X - gate.Outward.X, terminal.Z - gate.Outward.Z);
                        return Math.Abs(terminal.X - parent.X) + Math.Abs(terminal.Z - parent.Z) == 1 &&
                            ToCell(parent).GetEdifice(map) != null;
                    });
                });
                int realizedBandWalls = layout.Gates.SelectMany(g => g.BandWalls)
                    .Count(c => ToCell(c).GetEdifice(map)?.def == ThingDefOf.Wall);
                int plannedBandWalls = layout.Gates.Sum(g => g.BandWalls.Count);
                int realizedGateDoors = layout.Gates.SelectMany(g => new[] { g.Cell }.Concat(g.BandDoors))
                    .Count(c => ToCell(c).GetEdifice(map) is Building_Door);
                int plannedGateDoors = layout.Gates.Sum(g => 1 + g.BandDoors.Count);
                int realizedSallyDoors = layout.ApproachDefense?.SallyPorts.SelectMany(p => p.Doors)
                    .Count(c => ToCell(c).GetEdifice(map) is Building_Door) ?? 0;
                int plannedSallyDoors = layout.ApproachDefense?.SallyPorts.Sum(p => p.Doors.Count) ?? 0;
                int reachableGates = layout.Gates.Count(g => map.reachability.CanReach(
                    ToCell(g.ExteriorRoute[g.ExteriorRoute.Count - 1]), ToCell(g.Inside), PathEndMode.OnCell,
                    TraverseParms.For(TraverseMode.PassDoors)));
                int reachableSallyPorts = layout.ApproachDefense?.SallyPorts.Count(p => map.reachability.CanReach(
                    ToCell(p.Inside), ToCell(p.Outer), PathEndMode.OnCell, TraverseParms.For(TraverseMode.PassDoors))) ?? 0;
                List<KeyValuePair<GridPoint, GridPoint>> serviceTermini = layout.OuterSections
                    .SelectMany(section => section.ServiceTermini(layout.Gates[section.GateIndex])
                        .Select(cell => new KeyValuePair<GridPoint, GridPoint>(layout.Gates[section.GateIndex].Inside, cell))).ToList();
                int clearServiceCells = layerServiceCells.Count(c => ToCell(c).Standable(map) && ToCell(c).GetEdifice(map) == null);
                int reachableServiceTermini = serviceTermini.Count(pair => map.reachability.CanReach(
                    ToCell(pair.Key), ToCell(pair.Value), PathEndMode.OnCell, TraverseParms.For(TraverseMode.PassDoors)));
                if (realizedOuterWalls != plannedOuterWalls || realizedReturnCells != plannedReturnCells ||
                    realizedAnchoredReturns != plannedAnchoredReturns ||
                    realizedBandWalls != plannedBandWalls ||
                    realizedGateDoors != plannedGateDoors || realizedSallyDoors != plannedSallyDoors ||
                    reachableGates != layout.Gates.Count ||
                    reachableSallyPorts != (layout.ApproachDefense?.SallyPorts.Count ?? 0) ||
                    clearServiceCells != layerServiceCells.Count || reachableServiceTermini != serviceTermini.Count)
                    throw new InvalidOperationException("Realized layered-wall or gate audit failed: outer=" + realizedOuterWalls +
                        "/" + plannedOuterWalls + " returnCells=" + realizedReturnCells + "/" + plannedReturnCells +
                        " anchoredReturns=" + realizedAnchoredReturns + "/" + plannedAnchoredReturns +
                        " bands=" + realizedBandWalls + "/" + plannedBandWalls +
                        " doors=" + realizedGateDoors + "/" + plannedGateDoors +
                        " sallyDoors=" + realizedSallyDoors + "/" + plannedSallyDoors +
                        " reachable=" + reachableGates + "/" + layout.Gates.Count +
                        " reachableSallyPorts=" + reachableSallyPorts + "/" + (layout.ApproachDefense?.SallyPorts.Count ?? 0) +
                        " clearService=" + clearServiceCells + "/" + layerServiceCells.Count +
                        " reachableService=" + reachableServiceTermini + "/" + serviceTermini.Count);
                int breachDepth = P4BPerimeterDepth.Minimum(input.Terrain, layout.Enclosure,
                    walls.Concat(doors).Where(c => ToCell(c).GetEdifice(map) is Building_Door ||
                        ToCell(c).GetEdifice(map)?.def.passability == Traversability.Impassable),
                    layout.Excavation, layout.WallLayers);
                if (breachDepth < layout.WallLayers)
                    throw new InvalidOperationException("Realized perimeter breach depth " + breachDepth + " < " + layout.WallLayers);
                P2Log.Message("PROCEDURAL_DEFENSE_AUDIT", "map=" + map.uniqueID + " minimumBreachDepth=" + breachDepth +
                    " declaredLayers=" + layout.WallLayers + " outerWalls=" + realizedOuterWalls +
                    "/" + plannedOuterWalls + " returnCells=" + realizedReturnCells + "/" + plannedReturnCells +
                    " anchoredReturns=" + realizedAnchoredReturns + "/" + plannedAnchoredReturns +
                    " bandWalls=" + realizedBandWalls + "/" + plannedBandWalls +
                    " gateDoors=" + realizedGateDoors + "/" + plannedGateDoors +
                    " sallyDoors=" + realizedSallyDoors + "/" + plannedSallyDoors +
                    " reachableGates=" + reachableGates + "/" + layout.Gates.Count +
                    " reachableSallyPorts=" + reachableSallyPorts + "/" + (layout.ApproachDefense?.SallyPorts.Count ?? 0) +
                    " clearService=" + clearServiceCells + "/" + layerServiceCells.Count +
                    " reachableService=" + reachableServiceTermini + "/" + serviceTermini.Count);
                int outdoorExhausts = AuditCoolerExhaust(map, layout);
                quest?.BeforeCommit(tx, layout, finishPlan.Digest, encounter, combatStocks, internalFuel, mortars);
                tx.Commit();

                if (quest != null)
                {
                    quest.MarkCommitted();
                    questSignals.Commit();
                }
                else
                {
                map.GetComponent<P3GarrisonController>().Initialize(settlement, layout.Gates.Select(g => g.Cell)
                    .Concat(approachDefense?.SallyPorts.SelectMany(p => p.Doors) ?? new GridPoint[0])
                    .Concat(fieldWall == null ? Enumerable.Empty<GridPoint>() :
                        new[] { fieldWall.InnerGate.Value, fieldWall.OuterGate }), encounter,
                    defenders, tx.OwnedThings.Concat(retainedOperating), mortars.FirstOrDefault(), combatStocks, PerimeterSegments(layout, encounter.SupportCenter),
                    P4BPerimeterDepth.Envelope(input.Terrain, layout).Concat(layout.JointSite.Compound.Points())
                        .Concat(layout.JointSite.FieldReservation),
                    fieldWall == null ? Enumerable.Empty<GridPoint>() : layout.JointSite.FieldReservation
                        .Except(fieldWall.Walls).Except(new[] { fieldWall.InnerGate.Value, fieldWall.OuterGate }),
                    layout.Enclosure, fieldFallbackPosts, mortars);
                LordMaker.MakeNewLord(settlement.Faction, new LordJob_P3Garrison(settlement.ID), map, defenders);
                P0SettlementState state = Current.Game.GetComponent<P0WorldState>().GetOrCreate(settlement.ID, settlement.Faction);
                // Committed: never let the history step reach the rollback path.
                try { P5EncounterArchive.RemoveDestroyed(map, (Settlement)settlement, tx.OwnedThings,
                    P5EncounterArchive.Destroyed(state, layout.Digest)); }
                catch (Exception ex) { RealisticBases.Core.P0Log.Error("P5_DESTROYED_RESTORE_FAILED", "map=" + map.uniqueID + " " + ex); }
                state.generationCount++;
                state.pawnIds = defenders.Select(p => p.thingIDNumber).ToList();
                state.proceduralLayoutDigest = layout.Digest;
                state.proceduralFinishDigest = finishPlan.Digest;
                state.plannedSaleStacks = input.Requirements.SaleStorageStacks;
                state.plannedSalePerishableStacks = input.Requirements.SalePerishableStacks;
                state.plannedRetainedStacks = input.Requirements.RetainedStorageStacks;
                state.plannedRetainedPerishableStacks = input.Requirements.RetainedPerishableStacks;
                GridPoint marker = walls.First();
                Thing woodStock = tx.OwnedThings.FirstOrDefault(t => t.def == ThingDefOf.WoodLog);
                GridPoint stock = woodStock == null ? storageCells.First() :
                    new GridPoint(woodStock.Position.x, woodStock.Position.z);
                map.GetComponent<P0MapState>().Initialize((Settlement)settlement, ToCell(layout.Anchor), ToCell(stock),
                    ToCell(marker), P0MapAudit.TerrainRoofChecksum(map));
                }
                spawnWatch.Stop();
                ProceduralLayoutStageTimings stageTimes = run.StageTimings;
                double reportedPlanningStages = stageTimes.SiteAndCandidateSearchMilliseconds +
                    stageTimes.FieldWallMilliseconds + stageTimes.FitDefenseAccessMilliseconds +
                    stageTimes.ApproachDefenseMilliseconds + stageTimes.TurretPlanningMilliseconds +
                    stageTimes.PowerTrimMilliseconds + stageTimes.ValidationMilliseconds + stageTimes.ScoringMilliseconds;
                double planningOtherMilliseconds = Math.Max(0, run.PlanningMilliseconds - reportedPlanningStages);
                P2Log.Message("PROCEDURAL_SPAWN_COMPLETE", "map=" + map.uniqueID + " layout=" + layout.Digest +
                    " profile=" + run.ProfileId + " plannerDegree=" + input.PlannerDegree +
                    " rooms=" + layout.Rooms.Count + " gates=" + layout.Gates.Count +
                    " requestedLayers=" + layout.WallLayers + " reinforcedSections=" + layout.OuterSections.Count +
                    " outerWallCells=" + layout.OuterWalls.Count() +
                    " maxReinforcedLayer=" + (layout.OuterSections.Count == 0 ? 0 : layout.OuterSections.Max(s => s.Layer)) +
                    " things=" + tx.OwnedCount + " residents=" + defenders.Count +
                    " crops=" + crops + " excavated=" + tx.ExcavatedCount + " retainedRoofs=" + layout.RetainedThickRoof.Count +
                    " finish=" + finishPlan.Digest + " floors=" + tx.FloorChangedCount +
                    " smoothWalls=" + tx.SmoothedWallCount + " finishImport=" + finishPlan.ImportValue +
                    " plantsCleared=" + tx.ClearedPlantCount +
                    " conduits=" + conduitCells.Count +
                    " turret=" + (turretPlan == null ? "none" : turretPlan.DefName) +
                    " outdoorCoolerExhausts=" + outdoorExhausts +
                    " generatorStartupFuel=" + internalFuel + " storedFuel=" + fuel +
                    " encounter=" + encounter.Digest + " loadout=" + loadout.Digest +
                    " captureMs=" + run.CaptureMilliseconds.ToString(CultureInfo.InvariantCulture) +
                    " planningMs=" + run.PlanningMilliseconds.ToString(CultureInfo.InvariantCulture) +
                    " planningStagesMs=siteCandidate:" + StageMilliseconds(stageTimes.SiteAndCandidateSearchMilliseconds) +
                    ",fieldWall:" + StageMilliseconds(stageTimes.FieldWallMilliseconds) +
                    ",fitDefenseAccess:" + StageMilliseconds(stageTimes.FitDefenseAccessMilliseconds) +
                    ",approachDefense:" + StageMilliseconds(stageTimes.ApproachDefenseMilliseconds) +
                    ",turretPlanning:" + StageMilliseconds(stageTimes.TurretPlanningMilliseconds) +
                    ",powerTrim:" + StageMilliseconds(stageTimes.PowerTrimMilliseconds) +
                    ",validator:" + StageMilliseconds(stageTimes.ValidationMilliseconds) +
                    ",scoring:" + StageMilliseconds(stageTimes.ScoringMilliseconds) +
                    ",other:" + StageMilliseconds(planningOtherMilliseconds) +
                    ",validationCalls:" + stageTimes.ValidationCallCount.ToString(CultureInfo.InvariantCulture) +
                    " spawnMs=" + spawnWatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture));
                return true;
            }
            catch (Exception ex)
            {
                if (quest?.Committed == true) throw;
                bool restored = false;
                try { restored = tx.Rollback(); } catch (Exception recovery) { P2Log.Error("PROCEDURAL_RECOVERY_ERROR", recovery.ToString()); }
                if (originalSale != null)
                {
                    var holder = P5TradeStock.Holder(((Settlement)settlement).trader);
                    bool exact = originalSale.Count == holder.Count && originalSale.All(p => holder.Contains(p.Key) &&
                        p.Key.stackCount == p.Value && !p.Key.Spawned && p.Key.holdingOwner == holder);
                    bool attributes = P5PhysicalStockProbe.Aggregate(run.SaleStock) ==
                        P5PhysicalStockProbe.Aggregate(P5TradeStock.Snapshot(((Settlement)settlement).trader, out _));
                    RealisticBases.Core.P0Log.Message("P5_FULL_STOCK_ROLLBACK", "map=" + map.uniqueID +
                        " recovered=" + restored + " exactNativeThings=" + exact + " quantitiesAttributes=" + attributes +
                        " itemLedgerRestored=" + tx.ItemLedgerRestored + " nativeThings=" + originalSale.Count);
                }
                if (quest != null) quest.RecoveryVerified = restored;
                failure = ex.GetType().Name + ":" + ex.Message;
                P2Log.Error("PROCEDURAL_SPAWN_ABORT", "map=" + map.uniqueID + " error=" + failure +
                    " owned=" + tx.OwnedCount + " plantsRestored=" + tx.RestoredPlantCount +
                    "/" + tx.ClearedPlantCount + " itemLedgerRestored=" + tx.ItemLedgerRestored +
                    " chunksRestored=" + tx.RestoredChunkCount + "/" + tx.MovedChunkCount +
                    " provisionalRoofCollapsesDiscarded=" + tx.DiscardedProvisionalRoofCollapses + " recovered=" + restored);
                return false;
            }
        }

        private static string StageMilliseconds(double milliseconds) =>
            Math.Round(milliseconds).ToString(CultureInfo.InvariantCulture);

        private static IReadOnlyList<GridPoint> SelectFields(ProceduralLayoutInput input, ProceduralLayout layout)
        {
            IEnumerable<GridPoint> reserved = layout.Enclosure.Concat(layout.BuiltWalls).Concat(layout.NaturalWalls)
                .Concat(layout.OuterWalls)
                .Concat(layout.ExhaustPocketWalls).Concat(layout.ExhaustPockets.Select(p => p.Cell))
                .Concat(layout.Gates.SelectMany(g => g.BandWalls)).Concat(layout.Gates.SelectMany(g => g.BandDoors))
                .Concat(layout.Gates.SelectMany(g => g.OuterVestibule));
            return P4FieldPlacement.SelectReachable(input.Terrain, layout.Gates.Select(g => g.Staging),
                reserved, layout.FieldCellsRequired, layout.ConstructedRoof);
        }

        private static GridPoint FindOrigin(ThingDef def, Rot4 rotation, IReadOnlyList<GridPoint> footprint)
        {
            if (footprint.Count == 0) throw new InvalidOperationException("Empty footprint for " + def.defName);
            GridPoint first = footprint[0];
            for (int x = first.X - 3; x <= first.X + 3; x++)
                for (int z = first.Z - 3; z <= first.Z + 3; z++)
                {
                    CellRect rect = GenAdj.OccupiedRect(new IntVec3(x, 0, z), rotation, def.size);
                    if (rect.Area == footprint.Count && footprint.All(c => rect.Contains(ToCell(c))))
                        return new GridPoint(x, z);
                }
            throw new InvalidOperationException("No vanilla origin realizes " + def.defName + " " + rotation +
                " footprint at " + first);
        }

        private static IReadOnlyList<GridPoint> PlanConduits(Map map, ProceduralLayoutInput input, ProceduralLayout layout)
        {
            if (layout.Power == null) return Array.Empty<GridPoint>();
            ThingDef conduitDef = PowerConduitDef(input);
            return P4PowerConduitPlanner.Plan(input, layout,
                canBuildOnTerrain: c => GenConstruct.CanBuildOnTerrain(conduitDef, ToCell(c), map, Rot4.North) ||
                    P1MapPlanner.IsBridgeableTerrain(ToCell(c).GetTerrain(map), ToCell(c), map));
        }

        private static ThingDef PowerConduitDef(ProceduralLayoutInput input)
        {
            SettlementTechStage stage = input.Equipment.Kit.Stage;
            if (!stage.HasResearch("Electricity") || !input.Catalog.IsLegal("HiddenConduit", stage))
                throw new InvalidOperationException("A powered layout requires HiddenConduit at a researched Electricity stage");
            return Require("HiddenConduit");
        }

        private static Thing Spawn(P4SpawnTransaction tx, ThingDef def, ThingDef stuff, GridPoint point,
            Map map, Faction faction, Rot4 rotation)
        {
            Thing thing = ThingMaker.MakeThing(def, def.MadeFromStuff ?
                (stuff != null && GenStuff.AllowedStuffsFor(def).Contains(stuff) ? stuff : GenStuff.DefaultStuffFor(def)) : null);
            if (thing.def.CanHaveFaction) thing.SetFactionDirect(faction);
            thing = GenSpawn.Spawn(thing, ToCell(point), map, rotation, WipeMode.Vanish);
            tx.Own(thing);
            return thing;
        }

        private static void SpawnLayoutFixture(P4SpawnTransaction tx, LayoutFixture fixture,
            Dictionary<LayoutFixture, GridPoint> fixtureOrigins, IReadOnlyList<LayoutRoom> rooms, Map map, Faction faction)
        {
            Thing thing = Spawn(tx, Require(fixture.DefName), ResolveStuff(fixture.Stuff), fixtureOrigins[fixture], map,
                faction, Rotation(fixture.Rotation));
            if (!fixture.Cells.All(c => thing.OccupiedRect().Contains(ToCell(c))) || thing.OccupiedRect().Area != fixture.Cells.Count)
                throw new InvalidOperationException("Fixture footprint differs from plan: " + fixture.DefName + " at " + fixture.Cells[0]);
            LayoutRoom owner = rooms.FirstOrDefault(room => room.Id == fixture.RoomId);
            Configure(thing, fixture.Kind, owner?.Kind, rooms.Any(r => r.Kind == LayoutRoomKind.Freezer));
        }

        private static void AuditPowerConnectorWiring(Map map, IEnumerable<Thing> ownedThings, string phase)
        {
            int connectors = 0, unconnected = 0, longerThanOne = 0, longerThanTwo = 0;
            List<string> issues = new List<string>();
            foreach (Thing thing in ownedThings.Where(t => t.Spawned && t.def.ConnectToPower))
            {
                CompPower power = thing.TryGetComp<CompPower>();
                connectors++;
                IntVec3 cell = thing.Position;
                if (thing.def.building != null && thing.def.building.isAttachment)
                {
                    Thing attached = GenConstruct.GetWallAttachedTo(thing);
                    if (attached != null) cell = attached.Position;
                }
                CompPower parent = power?.connectParent;
                if (parent == null)
                {
                    unconnected++;
                    issues.Add(thing.thingIDNumber + ":" + thing.def.defName + "@" + cell + "->unconnected");
                    continue;
                }
                float distance = cell.DistanceTo(parent.parent.Position);
                if (distance > 1f) longerThanOne++;
                if (distance > 2f)
                {
                    longerThanTwo++;
                    issues.Add(thing.thingIDNumber + ":" + thing.def.defName + "@" + cell + "->" +
                        parent.parent.def.defName + "@" + parent.parent.Position + ":wire=" + distance.ToString("F1"));
                }
            }
            P2Log.Message("PROCEDURAL_POWER_WIRING_AUDIT", "map=" + map.uniqueID + " phase=" + phase +
                " connectors=" + connectors + " unconnected=" + unconnected + " longerThan1=" + longerThanOne +
                " longerThan2=" + longerThanTwo + " issues=" + string.Join(";", issues));
        }

        private static void AuditPowerConsumerStartup(Map map, IEnumerable<Thing> ownedThings, string phase)
        {
            var consumers = ownedThings.Where(t => t.Spawned).Select(t => new
            {
                thing = t,
                power = t.TryGetComp<CompPowerTrader>()
            }).Where(x => x.power != null && x.power.Props.PowerConsumption > 0 &&
                x.thing.TryGetComp<CompPowerPlant>() == null && FlickUtility.WantsToBeOn(x.thing) && !x.thing.IsBrokenDown()).ToList();
            var off = consumers.Where(x => !x.power.PowerOn).Select(x =>
                x.thing.def.defName + "@" + x.thing.Position + ":net=" +
                (x.power.PowerNet?.GetHashCode().ToString() ?? "none")).ToList();
            P2Log.Message("PROCEDURAL_POWER_CONSUMER_STARTUP", "map=" + map.uniqueID + " phase=" + phase +
                " wanted=" + consumers.Count + " powered=" + consumers.Count(x => x.power.PowerOn) +
                " off=" + off.Count + " networks=" + consumers.Select(x => x.power.PowerNet)
                    .Where(n => n != null).Distinct().Count() + " offConsumers=" + string.Join(";", off));
        }

        private static List<Thing> SpawnStacks(P4SpawnTransaction tx, ThingDef def, int count,
            IEnumerable<GridPoint> cells, Map map, string stuff = null, LoadoutQuality? quality = null)
        {
            List<Thing> result = new List<Thing>();
            foreach (GridPoint point in cells)
            {
                if (count <= 0) break;
                IntVec3 cell = ToCell(point);
                Building edifice = cell.GetEdifice(map);
                Building_Storage shelf = edifice as Building_Storage;
                // Shelves are PassThroughOnly, not Standable. They are valid
                // item surfaces, but must never admit a stack their filters reject.
                if (shelf == null ? !cell.Standable(map) || edifice != null :
                    !cell.Walkable(map) || !shelf.GetStoreSettings().AllowedToAccept(def)) continue;
                int occupied = cell.GetThingList(map).Count(t => t.def.category == ThingCategory.Item);
                int slots = shelf == null ? 1 : cell.GetMaxItemsAllowedInCell(map);
                while (count > 0 && occupied++ < slots)
                {
                    Thing thing = ThingMaker.MakeThing(def, def.MadeFromStuff ? ResolveStuff(stuff) ?? GenStuff.DefaultStuffFor(def) : null);
                    ApplyQuality(thing, quality);
                    thing.stackCount = Math.Min(def.stackLimit, count);
                    count -= thing.stackCount;
                    result.Add(GenSpawn.Spawn(thing, cell, map));
                    tx.Own(result[result.Count - 1]);
                }
            }
            if (count != 0) throw new InvalidOperationException("Insufficient stock cells for " + def.defName + ":" + count +
                " contents=" + string.Join("|", cells.Select(p => p + ":" + string.Join(",", ToCell(p).GetThingList(map)
                    .Where(t => t.def.category == ThingCategory.Item).Select(t => t.ThingID + "x" + t.stackCount)))));
            return result;
        }

        private static void Configure(Thing thing, LayoutFixtureKind kind, LayoutRoomKind? roomKind, bool hasFreezer)
        {
            // Like a player: the freezer holds only what rots, and warehouse
            // shelves leave perishables to it so haulers never fill the freezer
            // with steel or move food into the warm warehouse.
            if (thing is Building_Storage storage && (roomKind == LayoutRoomKind.Freezer ||
                roomKind == LayoutRoomKind.Storage && hasFreezer))
            {
                ThingFilter filter = storage.GetStoreSettings().filter;
                if (roomKind == LayoutRoomKind.Freezer) filter.SetDisallowAll();
                foreach (ThingDef def in Perishables) filter.SetAllow(def, roomKind == LayoutRoomKind.Freezer);
            }
            Building_Bed bed = thing as Building_Bed;
            if (bed != null)
            {
                if (kind == LayoutFixtureKind.PrisonBed) bed.ForPrisoners = true;
                if (kind == LayoutFixtureKind.MedicalBed) bed.Medical = true;
            }
            if (kind == LayoutFixtureKind.WallCooler)
            {
                if (!roomKind.HasValue) throw new InvalidOperationException("Cooler has no owning room");
                thing.TryGetComp<CompTempControl>().TargetTemperature = SettlementTemperatureTargets.ForRoom(roomKind.Value);
            }
            if (kind == LayoutFixtureKind.Stove && thing is IBillGiver giver)
            {
                RecipeDef recipe = DefDatabase<RecipeDef>.GetNamedSilentFail("CookMealSimple");
                if (recipe != null) giver.BillStack.AddBill(new Bill_Production(recipe));
            }
        }

        private static void Equip(Pawn pawn, ResidentLoadout loadout, Map map, IntVec3 home, Action<Thing> trackSpawned)
        {
            if (loadout.Weapon != null)
            {
                ThingDef def = Require(loadout.Weapon.DefName);
                pawn.equipment.DestroyAllEquipment();
                ThingWithComps weapon = (ThingWithComps)ThingMaker.MakeThing(def,
                    def.MadeFromStuff ? ResolveStuff(loadout.Weapon.Stuff) ?? GenStuff.DefaultStuffFor(def) : null);
                ApplyQuality(weapon, loadout.Weapon.Quality);
                pawn.equipment.AddEquipment(weapon);
            }
            pawn.apparel.DestroyAll();
            foreach (LoadoutItem item in loadout.Apparel.Concat(loadout.Utility == null ?
                Enumerable.Empty<LoadoutItem>() : new[] { loadout.Utility }))
            {
                ThingDef def = Require(item.DefName);
                Apparel apparel = (Apparel)ThingMaker.MakeThing(def,
                    def.MadeFromStuff ? ResolveStuff(item.Stuff) ?? GenStuff.DefaultStuffFor(def) : null);
                ApplyQuality(apparel, item.Quality);
                if (apparel.PawnCanWear(pawn, true)) pawn.apparel.Wear(apparel, false);
                else apparel.Destroy();
            }
            if (loadout.Ammo != null && loadout.Ammo.Count > 0)
            {
                ThingDef ammoDef = Require(loadout.Ammo.DefName);
                int remaining = loadout.Ammo.Count;
                while (remaining > 0)
                {
                    int stackCount = Math.Min(remaining, Math.Max(1, ammoDef.stackLimit));
                    Thing ammo = ThingMaker.MakeThing(ammoDef, ammoDef.MadeFromStuff ? GenStuff.DefaultStuffFor(ammoDef) : null);
                    ammo.stackCount = stackCount;
                    bool stored = pawn.inventory?.innerContainer != null && pawn.inventory.innerContainer.TryAdd(ammo, true);
                    if (!stored)
                    {
                        if (!GenPlace.TryPlaceThing(ammo, home, map, ThingPlaceMode.Near, out Thing placed))
                        {
                            ammo.Destroy(DestroyMode.Vanish);
                            throw new InvalidOperationException("Failed to place planned weapon ammo " + ammoDef.defName + " at " + home);
                        }
                        if (ReferenceEquals(placed, ammo)) trackSpawned?.Invoke(placed);
                    }
                    remaining -= stackCount;
                }
            }
        }

        private static void ApplyQuality(Thing thing, LoadoutQuality? quality)
        {
            if (!quality.HasValue) return;
            CompQuality comp = thing.TryGetComp<CompQuality>();
            if (comp == null) throw new InvalidOperationException("Planned quality cannot be applied to " + thing.def.defName);
            comp.SetQuality((QualityCategory)(int)quality.Value, ArtGenerationContext.Outsider);
        }

        private static bool HasAmmoUserComp(Thing turret)
        {
            if (turret == null) return false;
            var gun = (turret.GetType().GetProperty("Gun")?.GetValue(turret, null)
                ?? turret.GetType().GetField("gun", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(turret)) as ThingWithComps;
            ThingWithComps host = gun ?? turret as ThingWithComps;
            return host?.AllComps != null && host.AllComps.Any(c => c != null && c.GetType().Name == "CompAmmoUser");
        }

        private static bool IsEdificeFixture(string defName)
        {
            ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
            return def == null || def.IsEdifice();
        }

        private static int AuditCoolerExhaust(Map map, ProceduralLayout layout)
        {
            int count = 0, freezerCount = 0, roomCount = 0, ventCount = 0, furnishedColdSides = 0;
            int furnishedCoolerSides = 0, furnishedVentSides = 0;
            foreach (LayoutRoom room in layout.Rooms)
                foreach (LayoutFixture cooler in room.Fixtures.Where(f => LayoutFixtureKinds.ThroughWall(f.Kind)))
                {
                    IntVec3 cold = ToCell(cooler.ColdCell.Value);
                    IntVec3 hot = ToCell(cooler.HotCell.Value);
                    if (cooler.Kind == LayoutFixtureKind.WallCooler && (cold.Impassable(map) || hot.Impassable(map)))
                        throw new InvalidOperationException("Cooler air cell is natively impassable: " + room.Id + " cold=" + cold + " hot=" + hot);
                    Room served = cold.GetRoom(map);
                    Room exhaust = hot.GetRoom(map);
                    if (served == null || exhaust == null || served == exhaust ||
                        served.UsesOutdoorTemperature || !exhaust.UsesOutdoorTemperature)
                        throw new InvalidOperationException("Cooler lacks a sealed served room and outdoor exhaust: " +
                            room.Id + " cold=" + cold + " hot=" + hot);
                    if (cold.GetThingList(map).Any(t => t is Building))
                    {
                        furnishedColdSides++;
                        if (cooler.Kind == LayoutFixtureKind.WallVent) furnishedVentSides++;
                        else furnishedCoolerSides++;
                    }
                    if (cooler.Kind == LayoutFixtureKind.WallVent)
                    {
                        if (!ToCell(cooler.Cells[0]).GetThingList(map).OfType<Building_Vent>().Any())
                            throw new InvalidOperationException("Generator vent did not spawn: " + room.Id);
                        ventCount++;
                        continue;
                    }
                    CompTempControl control = ToCell(cooler.Cells[0]).GetThingList(map)
                        .Select(t => t.TryGetComp<CompTempControl>()).FirstOrDefault(c => c != null);
                    if (control == null || control.TargetTemperature != SettlementTemperatureTargets.ForRoom(room.Kind))
                        throw new InvalidOperationException("Cooler target temperature differs from room policy: " + room.Id);
                    if (room.Kind == LayoutRoomKind.Freezer) freezerCount++;
                    else roomCount++;
                    count++;
                }
            P2Log.Message("PROCEDURAL_COOLER_AUDIT", "map=" + map.uniqueID + " freezer=" + freezerCount +
                " targetC=" + SettlementTemperatureTargets.FreezerC + " rooms=" + roomCount +
                " targetC=" + SettlementTemperatureTargets.OccupiedRoomC + " generatorVents=" + ventCount +
                " furnishedColdSides=" + furnishedColdSides + " furnishedCoolerSides=" + furnishedCoolerSides +
                " furnishedVentSides=" + furnishedVentSides);
            return count;
        }

        private static ThingDef Require(string name) => DefDatabase<ThingDef>.GetNamed(name, true);
        private static List<ThingDef> perishables;
        private static IEnumerable<ThingDef> Perishables => perishables ??= DefDatabase<ThingDef>.AllDefsListForReading
            .Where(d => d.category == ThingCategory.Item && !d.IsCorpse && d.HasComp(typeof(CompRottable))).ToList();
        public static IEnumerable<P3PerimeterSegment> PerimeterSegments(ProceduralLayout layout, GridPoint center)
        {
            HashSet<GridPoint> field = new HashSet<GridPoint>(layout.FieldWall?.Walls ?? new GridPoint[0]);
            HashSet<GridPoint> gates = new HashSet<GridPoint>(layout.Gates.SelectMany(g =>
                new[] { g.Cell }.Concat(g.BandDoors)));
            gates.UnionWith(layout.ApproachDefense?.SallyPorts.SelectMany(p => p.Doors) ?? new GridPoint[0]);
            if (layout.FieldWall != null)
            {
                field.Add(layout.FieldWall.InnerGate.Value);
                field.Add(layout.FieldWall.OuterGate);
                gates.Add(layout.FieldWall.InnerGate.Value);
                gates.Add(layout.FieldWall.OuterGate);
            }
            HashSet<GridPoint> cells = new HashSet<GridPoint>(layout.BuiltWalls.Concat(layout.OuterWalls)
                .Concat(layout.Gates.SelectMany(g => g.BandWalls)).Concat(field).Concat(gates));
            return cells.OrderBy(c => c).Select(c => new P3PerimeterSegment(c,
                layout.ApproachDefense?.Sides.FirstOrDefault(s => s.Faces.Contains(c))?.Id ?? Sector(c, center),
                field.Contains(c) ? P3PerimeterRegion.Field : P3PerimeterRegion.Compound,
                gates.Contains(c)));
        }
        // Posts reached through the field: its outer gate or a field sally port.
        private static bool FieldAccess(ProceduralLayout layout, GridPoint gate) =>
            layout.FieldWall != null && (gate.Equals(layout.FieldWall.OuterGate) ||
                (layout.ApproachDefense?.SallyPorts.Any(p => p.Field && p.Outer.Equals(gate)) ?? false));

        private static string Sector(GridPoint cell, GridPoint center)
        {
            int dx = cell.X - center.X, dz = cell.Z - center.Z;
            return Math.Abs(dx) > Math.Abs(dz) ? (dx < 0 ? "west" : "east") : (dz < 0 ? "south" : "north");
        }
        // HSK faction PawnKindDefs (e.g., PirateBoss with strict Melee skill requirements) can occasionally exhaust
        // RimWorld's 120-try pawn generator and throw NRE, which would abort the entire procedural settlement and
        // fall back to vanilla. Retry with faction.RandomPawnKind() and safe fallbacks before giving up.
        private static Pawn GenerateResidentSafe(PawnKindDef preferred, Faction faction, PlanetTile tile)
        {
            PawnKindDef[] fallbacks =
            {
                preferred,
                faction?.RandomPawnKind(),
                faction?.def?.basicMemberKind,
                PawnKindDefOf.Pirate,
                PawnKindDefOf.Villager,
                PawnKindDefOf.SpaceRefugee
            };
            Exception lastError = null;
            for (int i = 0; i < fallbacks.Length; i++)
            {
                PawnKindDef candidate = fallbacks[i];
                if (candidate == null) continue;
                try
                {
                    Pawn p = i == 0
                        ? PawnGenerator.GeneratePawn(candidate, faction, tile)
                        : PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                            candidate, faction, PawnGenerationContext.NonPlayer, tile,
                            forceGenerateNewPawn: true, mustBeCapableOfViolence: false));
                    if (p != null) return p;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    Log.Warning($"[RealisticBases] Resident pawn generation failed for kind={candidate.defName} faction={faction?.def?.defName}: {ex.Message}; retrying fallback.");
                }
            }
            throw lastError ?? new InvalidOperationException("Failed to generate settlement resident pawn");
        }

        private static ThingDef ResolveStuff(string name) => string.IsNullOrEmpty(name) ? null : DefDatabase<ThingDef>.GetNamedSilentFail(name);
        private static Rot4 Rotation(string name) => name == "East" ? Rot4.East : name == "South" ? Rot4.South :
            name == "West" ? Rot4.West : Rot4.North;
        private static IntVec3 ToCell(GridPoint point) => new IntVec3(point.X, 0, point.Z);
    }
}
