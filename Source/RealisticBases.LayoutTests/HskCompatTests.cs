using System;
using System.Collections.Generic;
using System.Linq;
using RealisticBases.Planning;

internal static partial class Program
{
    private static void HskDerivedResearchStages()
    {
        var projects = new[]
        {
            new CatalogResearch("HSK_Neo", TechTier.Neolithic, Array.Empty<string>()),
            new CatalogResearch("HSK_Med", TechTier.Medieval, new[] { "HSK_Neo" }),
            new CatalogResearch("HSK_Ind0", TechTier.Industrial, new[] { "HSK_Med" }),
            new CatalogResearch("HSK_Ind1", TechTier.Industrial, new[] { "HSK_Ind0" }),
            new CatalogResearch("HSK_Ind2", TechTier.Industrial, new[] { "HSK_Ind1" }),
            new CatalogResearch("HSK_IndLatePrereqOfMed", TechTier.Industrial, new[] { "HSK_Ind2" }),
            new CatalogResearch("HSK_MedDependsOnInd", TechTier.Medieval, new[] { "HSK_IndLatePrereqOfMed" }),
            new CatalogResearch("HSK_Spacer", TechTier.Spacer, new[] { "HSK_Ind2" }),
            new CatalogResearch("HSK_CycleA", TechTier.Industrial, new[] { "HSK_CycleB" }),
            new CatalogResearch("HSK_CycleB", TechTier.Industrial, new[] { "HSK_CycleA" })
        };

        IReadOnlyDictionary<string, SettlementTechStageLevel> stages = TechStageModel.DeriveResearchStages(projects);
        True(stages["HSK_Neo"] == SettlementTechStageLevel.Neolithic, "neolithic project stays neolithic");
        True(stages["HSK_Med"] == SettlementTechStageLevel.Medieval, "medieval project stays medieval");
        True(stages["HSK_Spacer"] == SettlementTechStageLevel.Spacer, "spacer project stays spacer");
        True(stages["HSK_Ind0"] <= stages["HSK_Ind1"] && stages["HSK_Ind1"] <= stages["HSK_Ind2"],
            "industrial projects order by prerequisite depth");
        True(stages["HSK_IndLatePrereqOfMed"] <= stages["HSK_MedDependsOnInd"],
            "prerequisite never lands later than its dependent");
        True(stages.ContainsKey("HSK_CycleA") && stages.ContainsKey("HSK_CycleB"),
            "cyclic prerequisites terminate without overflow");

        try
        {
            TechStageModel.UseDerivedResearch(projects);
            SettlementTechStage med = TechStageModel.Create(SettlementTechStageLevel.Medieval);
            True(med.HasResearch("HSK_Neo") && med.HasResearch("HSK_Med"), "derived research unlocks at stage");
            True(med.HasResearch("Smithing"), "derived research stays additive with vanilla table");
            True(!med.HasResearch("HSK_Spacer"), "higher-tier derived research stays locked");
        }
        finally
        {
            TechStageModel.UseDerivedResearch(null);
        }
    }

    private static void HskNonElectricStageRejectsPoweredRoles()
    {
        var defs = new List<CatalogDef>(CoreCatalog.Defs.Where(d => d.DefName != "ElectricSmithy"));
        // Modded ElectricSmithy with no research prereqs and Neolithic tech level, still drawing power.
        defs.Add(new CatalogDef("ElectricSmithy", CatalogCategory.Building, TechTier.Neolithic, Array.Empty<string>(),
            3, 1, new[] { "Metallic" }, 50, null, null, null, null, null, null,
            basePowerConsumption: 210, hasInteractionCell: true, interactionOffset: new GridPoint(0, -1),
            passability: CatalogPassability.PassThroughOnly, marketValue: 200, thingClass: "Building_WorkTable",
            designationCategory: "Production", supportsSeatedWork: true));
        TechCatalog modded = new TechCatalog("hsk-non-electric", defs, CoreCatalog.Research);

        RoleResolutionSet neo = RoleResolver.Resolve(modded, TechStageModel.Create(SettlementTechStageLevel.Neolithic));
        True(neo.Get(SettlementRole.CraftSmithing).ChosenDefName != "ElectricSmithy",
            "neolithic rejects powered ElectricSmithy even without research prereqs");
        True(neo.Get(SettlementRole.CraftSmithing).Rejected.Any(r => r.Key == "ElectricSmithy" && r.Value == "requires_electricity"),
            "rejection records requires_electricity");

        RoleResolutionSet ind = RoleResolver.Resolve(modded, TechStageModel.Create(SettlementTechStageLevel.IndustrialEarly));
        True(ind.Get(SettlementRole.CraftSmithing).ChosenDefName == "ElectricSmithy",
            "industrial stage still allows powered ElectricSmithy");
    }

    private static void HskLoadoutWeaponDowngrade()
    {
        // Inflate AssaultRifle and SniperRifle prices as in HSK so IndustrialEarly exceeds budget
        // unless weapons downgrade to BoltActionRifle / cheaper legal options.
        var defs = CoreCatalog.Defs.Select(d =>
            d.DefName == "Gun_AssaultRifle" || d.DefName == "Gun_SniperRifle"
                ? new CatalogDef(d.DefName, d.Category, d.TechLevel, d.ResearchPrerequisites, d.SizeX, d.SizeZ,
                    d.StuffCategories, d.CostStuffCount, d.CostList, d.StuffProvides, d.WeaponTags,
                    d.ApparelTags, d.ApparelLayers, d.ApparelBodyParts, d.BasePowerConsumption, d.Fuel,
                    d.FuelPerDay, d.HasInteractionCell, d.InteractionOffset, d.Passability,
                    marketValue: 1500, d.ThingClass, d.DesignationCategory, d.IsTrap, d.ProducedAt, d.Raw,
                    d.StackLimit, d.WorkToMake, d.TurretGunDefName, d.MinimumRange, d.MaximumRange,
                    d.FuelCapacity, d.FuelMultiplier, d.InitialFuelPercent,
                    d.FuelPerShot, d.FuelFactorByDifficulty, d.ExplosionRadius, d.CombatPower,
                    d.LinkableFacilities, d.FacilityMaxDistance, d.IsSittable, d.SupportsSeatedWork, d.SupportsQuality,
                    d.MaxItemsInCell, d.Nutrition, d.GrowFertility, d.GrowLightRadius, d.GlowRadius,
                    d.GlowStrength, d.BlocksLight, d.BlocksRoom)
                : d).ToList();
        TechCatalog pricey = new TechCatalog("hsk-pricey-guns", defs, CoreCatalog.Research);
        SettlementTechStage stage = TechStageModel.Create(SettlementTechStageLevel.IndustrialMid);
        LayoutRequirements req = new LayoutRequirements(4, Industrial, HousingStandard.Barracks, Temperate, 0, 0, 0, stage: stage, equipmentValueLimit: 4200);
        LayoutEquipment eq = LayoutEquipment.Resolve(req, pricey, LayoutLocalResources.Default, 1, 1);
        SettlementLoadout loadout = LayoutLoadoutModel.Build(req, eq.Kit, pricey, 1, 2, false);
        True(loadout.Success, "weapon downgrade brings pricey modded catalog within budget");
        True(loadout.Degradations.Contains("weapons_downgraded"), "weapons_downgraded recorded");
        True(loadout.EquipmentValue <= 4200, "downgraded loadout respects budget");
    }

    private static void HskNeolithicNoShelfSplitsFloorStockpiles()
    {
        // Catalog without Shelf/ShelfSmall/Table/Seat at Neolithic, matching HSK.
        var defs = CoreCatalog.Defs.Where(d =>
            d.DefName != "Shelf" && d.DefName != "ShelfSmall" &&
            d.DefName != "Table2x2c" && d.DefName != "Table1x2c" &&
            d.DefName != "DiningChair" && d.DefName != "Stool").ToList();
        TechCatalog noShelf = new TechCatalog("hsk-neolithic-no-shelf", defs, CoreCatalog.Research);
        SettlementTechStage stage = TechStageModel.Create(SettlementTechStageLevel.Neolithic);
        LayoutRequirements req = new LayoutRequirements(8, Tribal, HousingStandard.Barracks, Temperate, 0, 0, 0,
            stage: stage, stockpileRoomCapacityTarget: 72);
        LayoutEquipment eq = LayoutEquipment.Resolve(req, noShelf, LayoutLocalResources.Default, 1, 1);
        LayoutDemandSet demand = LayoutDemandModel.Derive(req, eq.Kit, 1);
        True(demand.Rejections.Count == 0, "neolithic without table/seat/shelf derives cleanly");
        True(!demand.Rooms.Any(r => r.Kind == LayoutRoomKind.Dining), "dining skipped when table and seat unresolved");
        True(demand.Rooms.Count(r => r.Kind == LayoutRoomKind.Pantry) >= 2, "large floor-only pantry splits even when StockpileRoomCapacityTarget is 72");
        True(demand.Rooms.Count(r => r.Kind == LayoutRoomKind.Storage) >= 2, "large floor-only storage splits even when StockpileRoomCapacityTarget is 72");
    }

    private static void HskBenchPositiveZInteractionFlipsRotation()
    {
        // Replace SimpleResearchBench with an HSK-style (0,+1) interaction offset and verify equipment resolution + furnishing accept it.
        var defs = CoreCatalog.Defs.Select(d =>
            d.DefName == "SimpleResearchBench"
                ? new CatalogDef(d.DefName, d.Category, d.TechLevel, d.ResearchPrerequisites, d.SizeX, d.SizeZ,
                    d.StuffCategories, d.CostStuffCount, d.CostList, d.StuffProvides, d.WeaponTags,
                    d.ApparelTags, d.ApparelLayers, d.ApparelBodyParts, d.BasePowerConsumption, d.Fuel,
                    d.FuelPerDay, hasInteractionCell: true, interactionOffset: new GridPoint(0, 1), d.Passability,
                    d.MarketValue, d.ThingClass, d.DesignationCategory, d.IsTrap, d.ProducedAt, d.Raw,
                    d.StackLimit, d.WorkToMake, d.TurretGunDefName, d.MinimumRange, d.MaximumRange,
                    d.FuelCapacity, d.FuelMultiplier, d.InitialFuelPercent,
                    d.FuelPerShot, d.FuelFactorByDifficulty, d.ExplosionRadius, d.CombatPower,
                    d.LinkableFacilities, d.FacilityMaxDistance, d.IsSittable, d.SupportsSeatedWork, d.SupportsQuality,
                    d.MaxItemsInCell, d.Nutrition, d.GrowFertility, d.GrowLightRadius, d.GlowRadius,
                    d.GlowStrength, d.BlocksLight, d.BlocksRoom)
                : d).ToList();
        TechCatalog modded = new TechCatalog("hsk-pos-z-bench", defs, CoreCatalog.Research);
        SettlementTechStage stage = TechStageModel.Create(SettlementTechStageLevel.Medieval);
        LayoutRequirements req = new LayoutRequirements(4, Industrial, HousingStandard.Barracks, Temperate, 0, 0, 0, stage: stage);
        LayoutEquipment eq = LayoutEquipment.Resolve(req, modded, LayoutLocalResources.Default, 1, 1);
        True(eq.Kit.DefFor(SettlementRole.Research)?.DefName == "SimpleResearchBench", "equipment resolution accepts (0,+1) interaction offset on SimpleResearchBench");
        LayoutFurnishResult furnished = LayoutFurnishing.Furnish(LayoutRoomKind.Laboratory, 7, 7, 3, 1,
            LayoutDemandModel.FurnishContext(eq.Kit, req, false, null));
        True(furnished.Success, "laboratory furnishes cleanly with (0,+1) research bench");

        LayoutFixture normal = new LayoutFixture(LayoutFixtureKind.Workbench, "SimpleResearchBench",
            new[] { new GridPoint(5, 5), new GridPoint(6, 5), new GridPoint(7, 5) },
            new[] { new GridPoint(6, 4) }, new GridPoint(0, -1), false, 0, false, "lab", flipRotation: false);
        LayoutFixture flipped = new LayoutFixture(LayoutFixtureKind.Workbench, "SimpleResearchBench",
            new[] { new GridPoint(5, 5), new GridPoint(6, 5), new GridPoint(7, 5) },
            new[] { new GridPoint(6, 4) }, new GridPoint(0, -1), false, 0, false, "lab", flipRotation: true);
        True(flipped.PlanRotation == normal.PlanRotation, "PlanRotation stays unchanged for seat matching");
        True(flipped.Rotation != normal.Rotation, "FlipRotation rotates spawn Rotation by 180 degrees");
        True((normal.Rotation == "North" && flipped.Rotation == "South") ||
             (normal.Rotation == "South" && flipped.Rotation == "North") ||
             (normal.Rotation == "East" && flipped.Rotation == "West") ||
             (normal.Rotation == "West" && flipped.Rotation == "East"), "Rotation is exact opposite");
    }

    private static void HskColdClimateFallsBackToCheapestLegalShell()
    {
        // Remove vanilla Parka/Duster/Jacket shells and add two modded torso shells so the cold fallback must pick the cheapest.
        var defs = CoreCatalog.Defs.Where(d => !d.ApparelLayers.Contains("Shell")).ToList();
        defs.Add(new CatalogDef("HSK_ExpensiveCoat", CatalogCategory.Apparel, TechTier.Neolithic, Array.Empty<string>(),
            1, 1, null, 0, null, null, null, new[] { "Neolithic" }, new[] { "Shell" }, new[] { "Torso", "Shoulders", "Arms" },
            marketValue: 420));
        defs.Add(new CatalogDef("HSK_CheapCoat", CatalogCategory.Apparel, TechTier.Neolithic, Array.Empty<string>(),
            1, 1, null, 0, null, null, null, new[] { "Neolithic" }, new[] { "Shell" }, new[] { "Torso", "Shoulders", "Arms" },
            marketValue: 110));
        TechCatalog modded = new TechCatalog("hsk-cold-shell", defs, CoreCatalog.Research);
        SettlementTechStage stage = TechStageModel.Create(SettlementTechStageLevel.Neolithic);
        LayoutClimate cold = new LayoutClimate(-15, 5);
        LayoutRequirements req = new LayoutRequirements(4, Tribal, HousingStandard.Barracks, cold, 0, 0, 0, stage: stage);
        LayoutEquipment eq = LayoutEquipment.Resolve(req, modded, LayoutLocalResources.Default, 1, 1);
        SettlementLoadout loadout = LayoutLoadoutModel.Build(req, eq.Kit, modded, 1, 2, false);
        True(loadout.Success, "cold loadout with modded shells succeeds");
        True(loadout.Residents.All(r => r.Apparel.Any(a => a.DefName == "HSK_CheapCoat")),
            "every resident receives the cheapest legal modded torso shell in cold climate");
    }

    private static void HskTurretPoolOverrideHonored()
    {
        GridPoint[] targets = { new GridPoint(10, 0) };
        GridPoint[] posts = { new GridPoint(0, 0) };
        try
        {
            P4BTurretPlanner.ActiveTurretPoolOverride = null;
            IReadOnlyList<string> defaultNormal = P4BTurretPlanner.HeavyWeaponOrder(targets, posts, Array.Empty<string>(), 25, 45);
            IReadOnlyList<string> defaultHeavy = P4BTurretPlanner.HeavyOnlyWeaponOrder(crossingHasStaffedSniper: false);
            True(defaultNormal[0] == "Turret_Autocannon", "default normal order starts with vanilla Autocannon at short range");
            True(defaultHeavy[0] == "Turret_Sniper", "default heavyOnly order starts with vanilla Sniper");

            P4BTurretPlanner.ActiveTurretPoolOverride = new[] { "Turret_CustomBlaster", "Turret_MiniTurret", "Turret_CustomRail" };
            IReadOnlyList<string> customNormal = P4BTurretPlanner.HeavyWeaponOrder(targets, posts, Array.Empty<string>(), 25, 45);
            IReadOnlyList<string> customHeavy = P4BTurretPlanner.HeavyOnlyWeaponOrder(crossingHasStaffedSniper: false);
            True(customNormal[0] == "Turret_CustomBlaster", "normal order prioritizes ActiveTurretPoolOverride");
            True(customHeavy[0] == "Turret_CustomBlaster" && customHeavy[1] == "Turret_CustomRail",
                "heavyOnly order prioritizes ActiveTurretPoolOverride and excludes Turret_MiniTurret");
            True(!customHeavy.Contains("Turret_MiniTurret"), "heavyOnly never includes Turret_MiniTurret");
        }
        finally
        {
            P4BTurretPlanner.ActiveTurretPoolOverride = null;
        }
    }
}
