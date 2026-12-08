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
}
