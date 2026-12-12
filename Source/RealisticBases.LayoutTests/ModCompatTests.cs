using System;
using System.Collections.Generic;
using System.Linq;
using RealisticBases.Api;
using RealisticBases.Planning;

internal static partial class Program
{
    private sealed class StubResearchProvider : IStageResearchProvider
    {
        private readonly Dictionary<string, SettlementStage> map;
        public int Priority { get; }
        public StubResearchProvider(Dictionary<string, SettlementStage> map, int priority = 10) { this.map = map; Priority = priority; }
        public bool? IsResearchDone(ResearchStageContext context) =>
            map.TryGetValue(context.ResearchDefName, out SettlementStage min) ? (bool?)(min <= context.Stage) : null;
    }

    private sealed class StubNutritionProvider : IResidentNutritionProvider
    {
        private readonly double? rate;
        public int Priority { get; }
        public StubNutritionProvider(double? rate, int priority = 10) { this.rate = rate; Priority = priority; }
        public double? GetDailyNutritionPerResident(ResidentNutritionContext context) => rate;
    }

    private sealed class StubWeaponDowngradePolicy : IWeaponDowngradePolicy
    {
        private readonly bool? allow;
        public int Priority { get; }
        public StubWeaponDowngradePolicy(bool? allow, int priority = 10) { this.allow = allow; Priority = priority; }
        public bool? AllowWeaponDowngrade(WeaponDowngradeContext context) => allow;
    }

    private static void ResearchProviderAddsStageResearch()
    {
        var projects = new[]
        {
            new CatalogResearch("Mod_Neo", TechTier.Neolithic, Array.Empty<string>()),
            new CatalogResearch("Mod_Med", TechTier.Medieval, new[] { "Mod_Neo" }),
            new CatalogResearch("Mod_Spacer", TechTier.Spacer, new[] { "Mod_Med" })
        };
        var provider = new StubResearchProvider(new Dictionary<string, SettlementStage>(StringComparer.Ordinal)
        {
            ["Mod_Neo"] = SettlementStage.Neolithic,
            ["Mod_Med"] = SettlementStage.Medieval,
            ["Mod_Spacer"] = SettlementStage.Spacer
        });

        SettlementTechStage vanillaMed = TechStageModel.Create(SettlementTechStageLevel.Medieval);
        SettlementTechStage unchanged = TechStageModel.ApplyResearchProviders(vanillaMed, projects, 42UL, Array.Empty<IStageResearchProvider>());
        True(ReferenceEquals(vanillaMed, unchanged), "no providers leaves vanilla stage untouched");
        True(!vanillaMed.HasResearch("Mod_Med"), "vanilla stage does not include modded research");

        SettlementTechStage moddedMed = TechStageModel.ApplyResearchProviders(vanillaMed, projects, 42UL, new IStageResearchProvider[] { provider });
        True(moddedMed.HasResearch("Mod_Neo") && moddedMed.HasResearch("Mod_Med"), "provider unlocks modded projects at stage");
        True(moddedMed.HasResearch("Smithing"), "provider stays additive with vanilla research table");
        True(!moddedMed.HasResearch("Mod_Spacer"), "higher-tier modded research stays locked");
        True(moddedMed.Digest != vanillaMed.Digest, "provider-supplied research is reflected in stage digest");
    }

    private static void NonElectricStageRejectsPoweredRoles()
    {
        var defs = new List<CatalogDef>(CoreCatalog.Defs.Where(d => d.DefName != "ElectricSmithy"));
        defs.Add(new CatalogDef("ElectricSmithy", CatalogCategory.Building, TechTier.Neolithic, Array.Empty<string>(),
            3, 1, new[] { "Metallic" }, 50, null, null, null, null, null, null,
            basePowerConsumption: 210, hasInteractionCell: true, interactionOffset: new GridPoint(0, -1),
            passability: CatalogPassability.PassThroughOnly, marketValue: 200, thingClass: "Building_WorkTable",
            designationCategory: "Production", supportsSeatedWork: true));
        TechCatalog modded = new TechCatalog("mod-non-electric", defs, CoreCatalog.Research);

        RoleResolutionSet neo = RoleResolver.Resolve(modded, TechStageModel.Create(SettlementTechStageLevel.Neolithic));
        True(neo.Get(SettlementRole.CraftSmithing).ChosenDefName != "ElectricSmithy",
            "neolithic rejects powered ElectricSmithy even without research prereqs");
        True(neo.Get(SettlementRole.CraftSmithing).Rejected.Any(r => r.Key == "ElectricSmithy" && r.Value == "requires_electricity"),
            "rejection records requires_electricity");

        RoleResolutionSet ind = RoleResolver.Resolve(modded, TechStageModel.Create(SettlementTechStageLevel.IndustrialEarly));
        True(ind.Get(SettlementRole.CraftSmithing).ChosenDefName == "ElectricSmithy",
            "industrial stage still allows powered ElectricSmithy");
    }

    private static void WeaponDowngradeIsOptInAndPreservesRole()
    {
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
        TechCatalog pricey = new TechCatalog("mod-pricey-guns", defs, CoreCatalog.Research);
        SettlementTechStage stage = TechStageModel.Create(SettlementTechStageLevel.IndustrialMid);
        LayoutRequirements req = new LayoutRequirements(4, Industrial, HousingStandard.Barracks, Temperate, 0, 0, 0, stage: stage, equipmentValueLimit: 4200);
        LayoutEquipment eq = LayoutEquipment.Resolve(req, pricey, LayoutLocalResources.Default, 1, 1);

        // Default vanilla policy keeps standard degradation steps and rejects over-budget loadouts.
        SettlementLoadout defaultLoadout = LayoutLoadoutModel.Build(req, eq.Kit, pricey, 1, 2, false);
        True(!defaultLoadout.Success && defaultLoadout.Rejection == LayoutLoadoutModel.EquipmentBudgetExceeded,
            "default loadout does not downgrade weapons unless opted in");

        // Opt-in downgrade brings the loadout within budget without giving ranged roles melee weapons.
        SettlementLoadout downgraded = LayoutLoadoutModel.Build(req, eq.Kit, pricey, 1, 2, false, allowWeaponDowngrade: true);
        True(downgraded.Success, "opt-in weapon downgrade brings pricey modded catalog within budget");
        True(downgraded.Degradations.Contains("weapons_downgraded"), "weapons_downgraded recorded");
        True(downgraded.EquipmentValue <= 4200, "downgraded loadout respects budget");
        True(downgraded.Residents.Where(r => r.Role != LoadoutRole.MeleeReserve && r.Weapon != null)
            .All(r => !LayoutLoadoutModel.IsMelee(r.Weapon.DefName)),
            "ranged residents never downgrade to melee weapons");
    }

    private static void NoShelfStageSkipsDiningAndSplitsFloorStockpiles()
    {
        var defs = CoreCatalog.Defs.Where(d =>
            d.DefName != "Shelf" && d.DefName != "ShelfSmall" &&
            d.DefName != "Table2x2c" && d.DefName != "Table1x2c" &&
            d.DefName != "DiningChair" && d.DefName != "Stool").ToList();
        TechCatalog noShelf = new TechCatalog("mod-no-shelf", defs, CoreCatalog.Research);
        SettlementTechStage stage = TechStageModel.Create(SettlementTechStageLevel.Neolithic);
        LayoutRequirements req = new LayoutRequirements(8, Tribal, HousingStandard.Barracks, Temperate, 0, 0, 0, stage: stage);
        LayoutEquipment eq = LayoutEquipment.Resolve(req, noShelf, LayoutLocalResources.Default, 1, 1);
        LayoutDemandSet demand = LayoutDemandModel.Derive(req, eq.Kit, 1);
        True(demand.Rejections.Count == 0, "stage without table/seat/shelf derives cleanly");
        True(!demand.Rooms.Any(r => r.Kind == LayoutRoomKind.Dining), "dining skipped when table and seat unresolved");
        True(demand.Rooms.Count(r => r.Kind == LayoutRoomKind.Pantry) >= 2, "large floor-only pantry splits into smaller rooms");
        True(demand.Rooms.Count(r => r.Kind == LayoutRoomKind.Storage) >= 2, "large floor-only storage splits into smaller rooms");
    }

    private static void EvenSizeBenchPositiveInteractionOffset()
    {
        // A 3x2 bench with rear interaction offset (0, +2): occupied Z is [0, +1], so gap is 2 - 2/2 = 1 cell.
        var defs = new List<CatalogDef>(CoreCatalog.Defs.Where(d => d.DefName != "ElectricSmithy"));
        defs.Add(new CatalogDef("ElectricSmithy", CatalogCategory.Building, TechTier.Industrial, new[] { "Smithing", "Electricity" },
            3, 2, new[] { "Metallic" }, 50, null, null, null, null, null, null,
            basePowerConsumption: 210, hasInteractionCell: true, interactionOffset: new GridPoint(0, 2),
            passability: CatalogPassability.PassThroughOnly, marketValue: 200, thingClass: "Building_WorkTable",
            designationCategory: "Production", supportsSeatedWork: true));
        TechCatalog modded = new TechCatalog("mod-even-bench", defs, CoreCatalog.Research);
        SettlementTechStage stage = TechStageModel.Create(SettlementTechStageLevel.IndustrialEarly);
        LayoutRequirements req = new LayoutRequirements(4, Industrial, HousingStandard.Barracks, Temperate, 0, 0, 0, stage: stage);
        LayoutEquipment eq = LayoutEquipment.Resolve(req, modded, LayoutLocalResources.Default, 1, 1);
        True(eq.Rejection == null, "even-depth (0,+2) bench resolves without interaction offset rejection");
        LayoutFurnishResult furnished = LayoutFurnishing.Furnish(LayoutRoomKind.Workshop, 5, 5, 2, 1,
            LayoutDemandModel.FurnishContext(eq.Kit, req, false, null, 0));
        True(furnished.Success, "even-depth (0,+2) bench furnishes cleanly inside compact 5x5 workshop");
        LayoutLocalFixture bench = furnished.Fixtures.First(f => f.DefName == "ElectricSmithy");
        // Access cell must be immediately adjacent (Manhattan distance 1) to the 3x2 bench footprint, not 2 cells away.
        int minDist = bench.Cells.Min(c => Math.Abs(c.X - bench.Access[0].X) + Math.Abs(c.Z - bench.Access[0].Z));
        True(minDist == 1, "even-depth (0,+2) bench access cell has gap 1 (not off by one)");

        // A 3x2 bench with (0, +1) places its interaction cell inside the footprint (gap = 1 - 2/2 = 0) and must reject.
        var insideDefs = new List<CatalogDef>(CoreCatalog.Defs.Where(d => d.DefName != "ElectricSmithy"));
        insideDefs.Add(new CatalogDef("ElectricSmithy", CatalogCategory.Building, TechTier.Industrial, new[] { "Smithing", "Electricity" },
            3, 2, new[] { "Metallic" }, 50, null, null, null, null, null, null,
            basePowerConsumption: 210, hasInteractionCell: true, interactionOffset: new GridPoint(0, 1),
            passability: CatalogPassability.PassThroughOnly, marketValue: 200, thingClass: "Building_WorkTable",
            designationCategory: "Production", supportsSeatedWork: true));
        LayoutEquipment insideEq = LayoutEquipment.Resolve(req, new TechCatalog("mod-even-inside", insideDefs, CoreCatalog.Research), LayoutLocalResources.Default, 1, 1);
        True(insideEq.Rejection == LayoutEquipment.InteractionOffsetUnsupported + ":ElectricSmithy",
            "even-depth (0,+1) offset inside footprint rejects cleanly");
    }

    private static void NutritionProviderUpdatesFoodSupplyPlan()
    {
        double defaultRate = RealisticBasesApi.ResolveDailyNutrition(
            SettlementTechStageLevel.IndustrialMid, P5Readiness.DefaultDailyNutrition, 1UL, Array.Empty<IResidentNutritionProvider>());
        True(Math.Abs(defaultRate - P5Readiness.DefaultDailyNutrition) < 0.0001, "default nutrition unchanged with no providers");

        // Higher-priority provider returning null passes to lower-priority provider; invalid values are dropped & logged.
        List<string> dropped = new List<string>();
        Action<string> prevLog = RealisticBasesApi.DiagnosticLog;
        RealisticBasesApi.DiagnosticLog = dropped.Add;
        try
        {
            double moddedRate = RealisticBasesApi.ResolveDailyNutrition(
                SettlementTechStageLevel.IndustrialMid, P5Readiness.DefaultDailyNutrition, 1UL,
                new IResidentNutritionProvider[]
                {
                    new StubNutritionProvider(null, priority: 30),
                    new StubNutritionProvider(-5.0, priority: 20),
                    new StubNutritionProvider(2.4, priority: 10)
                });
            True(Math.Abs(moddedRate - 2.4) < 0.0001, "null passes and invalid negative rate is dropped");
            True(dropped.Count == 1, "dropped invalid nutrition value was logged");

            double clamped = RealisticBasesApi.ResolveDailyNutrition(
                SettlementTechStageLevel.IndustrialMid, P5Readiness.DefaultDailyNutrition, 1UL,
                new IResidentNutritionProvider[] { new StubNutritionProvider(999.0, priority: 10) });
            True(Math.Abs(clamped - 20.0) < 0.0001, "extreme nutrition value is clamped");

            PhysicalSettlementProfile profile = P2ProfileCatalog.IndustrialTemperate;
            LayoutRequirements vanillaReq = LayoutRequirements.FromProfile(profile, Temperate);
            LayoutRequirements hungryReq = LayoutRequirements.FromProfile(profile, Temperate, dailyNutritionPerResident: moddedRate);
            True(hungryReq.DailyNutritionPerResident > vanillaReq.DailyNutritionPerResident, "requirements carry provider nutrition rate");
            True(hungryReq.FieldCells > vanillaReq.FieldCells, "crop acreage scales with provider nutrition rate");
        }
        finally
        {
            RealisticBasesApi.DiagnosticLog = prevLog;
        }
    }

    private static void ProviderApiPriorityPassAndAmmoFunding()
    {
        // Weapon downgrade priority + null pass-through.
        bool allowed = RealisticBasesApi.ResolveWeaponDowngrade(
            SettlementTechStageLevel.IndustrialMid, 0, LoadoutRole.RangedLine, "Gun_AssaultRifle", 500, 99UL,
            new IWeaponDowngradePolicy[]
            {
                new StubWeaponDowngradePolicy(null, priority: 20),
                new StubWeaponDowngradePolicy(true, priority: 10),
                new StubWeaponDowngradePolicy(false, priority: 5)
            });
        True(allowed, "higher-priority null passes to next weapon downgrade policy");

        // Weapon ammo supplied in catalog is funded in ResidentLoadout.Ammo like other gear.
        var ammoItem = new CatalogDef("Ammo_556x45", CatalogCategory.Item, TechTier.Industrial,
            marketValue: 0.5, stackLimit: 500, raw: true);
        var defs = CoreCatalog.Defs.Select(d =>
            d.DefName == "Gun_AssaultRifle"
                ? new CatalogDef(d.DefName, d.Category, d.TechLevel, d.ResearchPrerequisites, d.SizeX, d.SizeZ,
                    d.StuffCategories, d.CostStuffCount, d.CostList, d.StuffProvides, d.WeaponTags,
                    d.ApparelTags, d.ApparelLayers, d.ApparelBodyParts, d.BasePowerConsumption, d.Fuel,
                    d.FuelPerDay, d.HasInteractionCell, d.InteractionOffset, d.Passability,
                    d.MarketValue, d.ThingClass, d.DesignationCategory, d.IsTrap, d.ProducedAt, d.Raw,
                    d.StackLimit, d.WorkToMake, d.TurretGunDefName, d.MinimumRange, d.MaximumRange,
                    d.FuelCapacity, d.FuelMultiplier, d.InitialFuelPercent,
                    d.FuelPerShot, d.FuelFactorByDifficulty, d.ExplosionRadius, d.CombatPower,
                    d.LinkableFacilities, d.FacilityMaxDistance, d.IsSittable, d.SupportsSeatedWork, d.SupportsQuality,
                    d.MaxItemsInCell, d.Nutrition, d.GrowFertility, d.GrowLightRadius, d.GlowRadius,
                    d.GlowStrength, d.BlocksLight, d.BlocksRoom,
                    weaponAmmoDefName: "Ammo_556x45", weaponAmmoRounds: 120)
                : d).Concat(new[] { ammoItem }).ToList();
        TechCatalog withAmmo = new TechCatalog("mod-weapon-ammo", defs, CoreCatalog.Research);
        SettlementTechStage stage = TechStageModel.Create(SettlementTechStageLevel.IndustrialMid);
        LayoutRequirements req = new LayoutRequirements(4, Industrial, HousingStandard.Barracks, Temperate, 0, 0, 0, stage: stage, equipmentValueLimit: 25000);
        LayoutEquipment eq = LayoutEquipment.Resolve(req, withAmmo, LayoutLocalResources.Default, 1, 1);
        SettlementLoadout loadout = LayoutLoadoutModel.Build(req, eq.Kit, withAmmo, 1, 2, false);
        True(loadout.Success, "loadout with provider weapon ammo succeeds");
        ResidentLoadout rifleman = loadout.Residents.FirstOrDefault(r => r.Weapon?.DefName == "Gun_AssaultRifle");
        True(rifleman != null && rifleman.Ammo != null && rifleman.Ammo.DefName == "Ammo_556x45" && rifleman.Ammo.Count == 120,
            "resident rifleman loadout funds provider weapon ammo");

        // TurretSupplyKind: UnknownModded rejects as turret_supply_unknown; NoneRequired plans with zero reserve.
        CatalogDef unknownTurret = new CatalogDef("Turret_MiniTurret", CatalogCategory.Building, TechTier.Industrial,
            new[] { "GunTurrets" }, 1, 1, new[] { "Metallic" }, 100, null, null, null, null, null, null,
            basePowerConsumption: 80, passability: CatalogPassability.PassThroughOnly, marketValue: 300,
            thingClass: "Building_TurretGun", designationCategory: "Security",
            turretGunDefName: "Gun_MiniTurret", minimumRange: 0, maximumRange: 28,
            turretSupply: TurretSupplyKind.UnknownModded);
        True(unknownTurret.AutonomousTurret && unknownTurret.TurretSupply == TurretSupplyKind.UnknownModded,
            "unknown modded turret carries UnknownModded supply kind");
        CatalogDef powerOnlyTurret = new CatalogDef("Turret_Laser", CatalogCategory.Building, TechTier.Spacer,
            new[] { "GunTurrets" }, 1, 1, new[] { "Metallic" }, 100, null, null, null, null, null, null,
            basePowerConsumption: 250, passability: CatalogPassability.PassThroughOnly, marketValue: 500,
            thingClass: "Building_TurretGun", designationCategory: "Security",
            turretGunDefName: "Gun_LaserTurret", minimumRange: 0, maximumRange: 30,
            turretSupply: TurretSupplyKind.NoneRequired);
        True(powerOnlyTurret.AutonomousTurret && powerOnlyTurret.TurretSupply == TurretSupplyKind.NoneRequired,
            "vanilla power-only turret carries NoneRequired supply kind");

        // Custom mortar def + provider-supplied mortar shells flow into artillery import budget and encounter supplies.
        var customShellHe = new CatalogDef("Shell_81mm_HE", CatalogCategory.Item, TechTier.Industrial,
            marketValue: 20, stackLimit: 25, raw: true);
        var customShellInc = new CatalogDef("Shell_81mm_Incendiary", CatalogCategory.Item, TechTier.Industrial,
            marketValue: 25, stackLimit: 25, raw: true);
        var customMortar = new CatalogDef("Turret_Mortar81mm", CatalogCategory.Building, TechTier.Industrial,
            new[] { "Mortars" }, 2, 2, new[] { "Metallic" }, 50,
            new Dictionary<string, int> { { "ComponentIndustrial", 6 } },
            null, null, null, null, null, 0, null, 0, true, new GridPoint(0, -1),
            CatalogPassability.PassThroughOnly, 400, "Building_TurretGun", "Security",
            mortarShells: new[] { "Shell_81mm_HE", "Shell_81mm_Incendiary" });
        TechCatalog withCustomMortar = new TechCatalog("mod-custom-mortar",
            CoreCatalog.Defs.Concat(new[] { customShellHe, customShellInc, customMortar }), CoreCatalog.Research);
        int customMortarImport = P4EArtillery.ImportValue(withCustomMortar, 1, "Turret_Mortar81mm");
        True(customMortarImport > 0 && customMortarImport < int.MaxValue,
            "custom mortar with provider shells resolves artillery import value");
        LayoutEquipment customMortarEq = LayoutEquipment.Resolve(req, withCustomMortar, LayoutLocalResources.Default, 1, 1,
            customMortarDefName: "Turret_Mortar81mm");
        True(customMortarEq.Kit.MortarDef == "Turret_Mortar81mm" && customMortarEq.Kit.MortarCapable,
            "LayoutKit resolves custom mortar def from defense provider");

        // ProceduralLayoutInput digest stays identical when defense overrides are omitted, and changes when set.
        TerrainSnapshot flat = new TerrainSnapshot(60, 60,
            Enumerable.Repeat(new TerrainCell(TerrainTraits.Standable | TerrainTraits.Buildable | TerrainTraits.Fertile), 60 * 60), "flat");
        ProceduralLayoutInput vanillaInput = new ProceduralLayoutInput(req, flat, 42UL, CoreCatalog);
        ProceduralLayoutInput defaultNullInput = new ProceduralLayoutInput(req, flat, 42UL, CoreCatalog,
            customTurretPool: null, customMortarDefName: null);
        ProceduralLayoutInput customInput = new ProceduralLayoutInput(req, flat, 42UL, withCustomMortar,
            customTurretPool: new[] { "Turret_MiniTurret" }, customMortarDefName: "Turret_Mortar81mm");
        True(vanillaInput.Digest == defaultNullInput.Digest, "omitted defense overrides keep identical vanilla digest");
        True(vanillaInput.Digest != customInput.Digest, "defense overrides enter input digest");

        // CatalogDef digest reflects TurretSupply, MortarShells, WeaponAmmoDefName and WeaponAmmoRounds.
        CatalogDef baseTurret = new CatalogDef("Turret_DigestTest", CatalogCategory.Building, TechTier.Industrial,
            new[] { "GunTurrets" }, 1, 1, new[] { "Metallic" }, 100, null, null, null, null, null, null,
            basePowerConsumption: 80, passability: CatalogPassability.PassThroughOnly, marketValue: 300,
            thingClass: "Building_TurretGun", designationCategory: "Security",
            turretGunDefName: "Gun_DigestTest", minimumRange: 0, maximumRange: 28,
            turretSupply: TurretSupplyKind.Refuelable);
        CatalogDef providerTurret = new CatalogDef("Turret_DigestTest", CatalogCategory.Building, TechTier.Industrial,
            new[] { "GunTurrets" }, 1, 1, new[] { "Metallic" }, 100, null, null, null, null, null, null,
            basePowerConsumption: 80, passability: CatalogPassability.PassThroughOnly, marketValue: 300,
            thingClass: "Building_TurretGun", designationCategory: "Security",
            turretGunDefName: "Gun_DigestTest", minimumRange: 0, maximumRange: 28,
            turretSupply: TurretSupplyKind.ProviderSupplied);
        CatalogDef shellTurret = new CatalogDef("Turret_DigestTest", CatalogCategory.Building, TechTier.Industrial,
            new[] { "GunTurrets" }, 1, 1, new[] { "Metallic" }, 100, null, null, null, null, null, null,
            basePowerConsumption: 80, passability: CatalogPassability.PassThroughOnly, marketValue: 300,
            thingClass: "Building_TurretGun", designationCategory: "Security",
            turretGunDefName: "Gun_DigestTest", minimumRange: 0, maximumRange: 28,
            turretSupply: TurretSupplyKind.Refuelable, mortarShells: new[] { "Shell_81mm_HE" });
        CatalogDef baseGun = new CatalogDef("Gun_DigestTest", CatalogCategory.Weapon, TechTier.Industrial, marketValue: 200);
        CatalogDef ammoGunA = new CatalogDef("Gun_DigestTest", CatalogCategory.Weapon, TechTier.Industrial, marketValue: 200,
            weaponAmmoDefName: "Ammo_556x45", weaponAmmoRounds: 60);
        CatalogDef ammoGunB = new CatalogDef("Gun_DigestTest", CatalogCategory.Weapon, TechTier.Industrial, marketValue: 200,
            weaponAmmoDefName: "Ammo_556x45", weaponAmmoRounds: 120);
        True(new TechCatalog("t", new[] { baseTurret }, CoreCatalog.Research).Digest !=
             new TechCatalog("t", new[] { providerTurret }, CoreCatalog.Research).Digest,
            "TurretSupply enters catalog digest");
        True(new TechCatalog("t", new[] { baseTurret }, CoreCatalog.Research).Digest !=
             new TechCatalog("t", new[] { shellTurret }, CoreCatalog.Research).Digest,
            "MortarShells enters catalog digest");
        True(new TechCatalog("t", new[] { baseGun }, CoreCatalog.Research).Digest !=
             new TechCatalog("t", new[] { ammoGunA }, CoreCatalog.Research).Digest,
            "WeaponAmmoDefName enters catalog digest");
        True(new TechCatalog("t", new[] { ammoGunA }, CoreCatalog.Research).Digest !=
             new TechCatalog("t", new[] { ammoGunB }, CoreCatalog.Research).Digest,
            "WeaponAmmoRounds enters catalog digest");

        // RoleResolver.Resolve forwards the settlement seed to research providers after a stage step-down.
        List<ulong> seenSeeds = new List<ulong>();
        var seedSpy = new SeedCapturingResearchProvider(seenSeeds);
        RealisticBasesApi.RegisterResearchProvider(seedSpy);
        try
        {
            var missingBedDefs = CoreCatalog.Defs.Where(d => d.DefName != "Bed" && d.DefName != "Bedroll").ToList();
            TechCatalog stepCatalog = new TechCatalog("step-seed", missingBedDefs, CoreCatalog.Research);
            RoleResolver.Resolve(stepCatalog, TechStageModel.Create(SettlementTechStageLevel.Medieval), seed: 123456789UL);
            True(seenSeeds.Count > 0 && seenSeeds.All(s => s == 123456789UL),
                "stage step-down forwards settlement seed to research providers");
        }
        finally
        {
            RealisticBasesApi.UnregisterResearchProvider(seedSpy);
        }
    }

    private sealed class SeedCapturingResearchProvider : IStageResearchProvider
    {
        private readonly List<ulong> seen;
        public SeedCapturingResearchProvider(List<ulong> seen) { this.seen = seen; }
        public int Priority => 50;
        public bool? IsResearchDone(ResearchStageContext context)
        {
            seen.Add(context.Seed);
            return null;
        }
    }

    private static void DerivedResearchStagesFollowTree()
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

        IReadOnlyDictionary<string, SettlementTechStageLevel> stages = DerivedResearchStages.Derive(projects);
        True(stages["HSK_Neo"] == SettlementTechStageLevel.Neolithic, "neolithic project stays neolithic");
        True(stages["HSK_Med"] == SettlementTechStageLevel.Medieval, "medieval project stays medieval");
        True(stages["HSK_Spacer"] == SettlementTechStageLevel.Spacer, "spacer project stays spacer");
        True(stages["HSK_Ind0"] <= stages["HSK_Ind1"] && stages["HSK_Ind1"] <= stages["HSK_Ind2"],
            "industrial projects order by prerequisite depth");
        True(stages["HSK_IndLatePrereqOfMed"] <= stages["HSK_MedDependsOnInd"],
            "prerequisite never lands later than its dependent");
        True(stages.ContainsKey("HSK_CycleA") && stages.ContainsKey("HSK_CycleB"),
            "cyclic prerequisites terminate without overflow");

        // Industrial thirds on an independent chain: no non-industrial dependent pulls it down.
        var chain = new CatalogResearch[6];
        for (int i = 0; i < chain.Length; i++)
            chain[i] = new CatalogResearch("Chain" + i, TechTier.Industrial, i == 0 ? Array.Empty<string>() : new[] { "Chain" + (i - 1) });
        IReadOnlyDictionary<string, SettlementTechStageLevel> thirds = DerivedResearchStages.Derive(chain.Reverse());
        SettlementTechStageLevel[] expectedThirds =
        {
            SettlementTechStageLevel.IndustrialEarly, SettlementTechStageLevel.IndustrialEarly,
            SettlementTechStageLevel.IndustrialMid, SettlementTechStageLevel.IndustrialMid,
            SettlementTechStageLevel.IndustrialLate, SettlementTechStageLevel.IndustrialLate
        };
        True(Enumerable.Range(0, chain.Length).All(i => thirds["Chain" + i] == expectedThirds[i]),
            "industrial chain splits into early, mid and late thirds by depth");

        // Enumeration order must not change the result, cycles included.
        var cyclic = new[]
        {
            new CatalogResearch("CycA", TechTier.Industrial, new[] { "CycB" }),
            new CatalogResearch("CycB", TechTier.Industrial, new[] { "CycA" }),
            new CatalogResearch("CycC", TechTier.Industrial, new[] { "CycA" }),
            new CatalogResearch("CycD", TechTier.Industrial, new[] { "CycB" })
        };
        IReadOnlyDictionary<string, SettlementTechStageLevel> forward = DerivedResearchStages.Derive(cyclic);
        IReadOnlyDictionary<string, SettlementTechStageLevel> backward = DerivedResearchStages.Derive(cyclic.Reverse());
        True(cyclic.All(r => forward[r.DefName] == backward[r.DefName]) && forward["CycA"] == forward["CycB"]
            && forward["CycA"] < forward["CycC"] && forward["CycA"] < forward["CycD"],
            "derived stages do not depend on enumeration order");

        // A long spacer chain under a medieval dependent is pulled down all the way, in any order.
        var longChain = new List<CatalogResearch>();
        for (int i = 0; i < 100; i++)
            longChain.Add(new CatalogResearch("Long" + i, TechTier.Spacer, i == 0 ? Array.Empty<string>() : new[] { "Long" + (i - 1) }));
        longChain.Add(new CatalogResearch("LongMedieval", TechTier.Medieval, new[] { "Long99" }));
        IReadOnlyDictionary<string, SettlementTechStageLevel> pulled = DerivedResearchStages.Derive(longChain);
        IReadOnlyDictionary<string, SettlementTechStageLevel> pulledReverse = DerivedResearchStages.Derive(Enumerable.Reverse(longChain));
        True(pulled["Long0"] == SettlementTechStageLevel.Medieval && pulledReverse["Long0"] == SettlementTechStageLevel.Medieval,
            "long prerequisite chains are pulled down to their earliest dependent");

        var provider = new DerivedResearchStageProvider(() => projects);
        True(provider.IsResearchDone(new ResearchStageContext(SettlementStage.Medieval, "Unknown_Project", 1UL)) == null,
            "derived provider passes on unknown projects");
        SettlementTechStage med = TechStageModel.ApplyResearchProviders(TechStageModel.Create(SettlementTechStageLevel.Medieval),
            projects, 1UL, new IStageResearchProvider[] { provider });
        True(med.HasResearch("HSK_Neo") && med.HasResearch("HSK_Med"), "derived research unlocks at stage");
        True(med.HasResearch("Smithing"), "derived research stays additive with vanilla table");
        True(!med.HasResearch("HSK_Spacer"), "higher-tier derived research stays locked");
    }
}
