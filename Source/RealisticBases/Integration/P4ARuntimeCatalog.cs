using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using RealisticBases.Api;
using RealisticBases.Planning;
using RimWorld;
using Verse;

namespace RealisticBases.Integration
{
    // Read the resolved DefDatabase objects. XML inheritance has already been
    // applied by Verse, so DLC and loaded mods participate in the same snapshot.
    public static class P4ARuntimeCatalog
    {
        private static readonly HashSet<string> Stock = new HashSet<string>(StringComparer.Ordinal)
        { "ComponentIndustrial", "ComponentSpacer", "MedicineHerbal", "MedicineIndustrial", "MedicineUltratech", "Chemfuel", "ReinforcedBarrel", "MealSimple", "Pemmican" };
        private static readonly HashSet<string> Raw = new HashSet<string>(StringComparer.Ordinal)
        { "ComponentIndustrial", "ComponentSpacer", "MedicineHerbal" };
        private static readonly HashSet<string> RawStuff = new HashSet<string>(StringComparer.Ordinal)
        { "Woody", "Leathery", "Fabric", "Metallic" };

        public static TechCatalog Capture()
        {
            List<ThingDef> things = DefDatabase<ThingDef>.AllDefsListForReading.OrderBy(d => d.defName, StringComparer.Ordinal).ToList();
            List<RecipeDef> recipes = DefDatabase<RecipeDef>.AllDefsListForReading.ToList();
            Dictionary<string, HashSet<string>> producers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            Dictionary<string, HashSet<string>> recipeResearch = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (RecipeDef recipe in recipes)
            {
                List<string> users = Names(Member(recipe, "recipeUsers")).ToList();
                foreach (ThingDef thing in things)
                    if (Names(Member(thing, "recipes")).Contains(recipe.defName)) users.Add(thing.defName);
                HashSet<string> required = new HashSet<string>(Names(Member(recipe, "researchPrerequisites")), StringComparer.Ordinal);
                AddName(required, Member(recipe, "researchPrerequisite"));
                foreach (object product in Elements(Member(recipe, "products")))
                {
                    string name = Name(Member(product, "thingDef"));
                    if (name == null) continue;
                    AddAll(producers, name, users);
                    HashSet<string> previous;
                    if (recipeResearch.TryGetValue(name, out previous)) previous.IntersectWith(required);
                    else recipeResearch[name] = new HashSet<string>(required, StringComparer.Ordinal);
                }
            }

            HashSet<string> referencedItems = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> providerAmmoItems = new HashSet<string>(StringComparer.Ordinal);
            Dictionary<string, TurretAmmoFacts> turretAmmoByDef = new Dictionary<string, TurretAmmoFacts>(StringComparer.Ordinal);
            Dictionary<string, WeaponAmmoFacts> weaponAmmoByDef = new Dictionary<string, WeaponAmmoFacts>(StringComparer.Ordinal);
            foreach (ThingDef thing in things)
            {
                if (Member(thing, "category")?.ToString() == "Building" && Member(thing, "designationCategory") != null)
                {
                    foreach (KeyValuePair<string, int> cost in Costs(Member(thing, "costList"))) referencedItems.Add(cost.Key);
                    foreach (object comp in Elements(Member(thing, "comps")))
                        if (comp is CompProperties_Refuelable || comp.GetType().Name == "CompFueled_Properties")
                            foreach (string f in Names(Member(Member(comp, "fuelFilter"), "thingDefs"))) referencedItems.Add(f);
                    string ceTurretAmmo = FirstCeAmmoDefName(Member(Member(thing, "building"), "turretGunDef"), out _);
                    if (!string.IsNullOrEmpty(ceTurretAmmo)) referencedItems.Add(ceTurretAmmo);
                    if (thing.building?.IsTurret == true)
                    {
                        TurretAmmoFacts facts = RealisticBasesApi.ResolveTurretAmmo(thing, thing.building.turretGunDef, thing.techLevel);
                        if (facts != null)
                        {
                            turretAmmoByDef[thing.defName] = facts;
                            if (facts.AmmoDef != null) providerAmmoItems.Add(facts.AmmoDef.defName);
                            foreach (ThingDef shell in facts.MortarShells)
                                if (shell != null) providerAmmoItems.Add(shell.defName);
                        }
                    }
                }
                else if (thing.IsWeapon)
                {
                    WeaponAmmoFacts wFacts = RealisticBasesApi.ResolveWeaponAmmo(thing, thing.techLevel);
                    if (wFacts?.AmmoDef != null)
                    {
                        weaponAmmoByDef[thing.defName] = wFacts;
                        providerAmmoItems.Add(wFacts.AmmoDef.defName);
                    }
                }
            }

            List<CatalogDef> defs = new List<CatalogDef>();
            foreach (ThingDef thing in things)
            {
                CatalogCategory category;
                if (!Select(thing, referencedItems, providerAmmoItems, out category)) continue;
                object recipeMaker = Member(thing, "recipeMaker");
                AddAll(producers, thing.defName, Names(Member(recipeMaker, "recipeUsers")));
                IEnumerable<string> stuffProvides = Names(Member(Member(thing, "stuffProps"), "categories"));
                IEnumerable<string> thingCategories = Names(Member(thing, "thingCategories"));
                bool raw = Raw.Contains(thing.defName) || thingCategories.Contains("StoneChunks") ||
                    (category == CatalogCategory.Item && stuffProvides.Any(RawStuff.Contains));
                HashSet<string> research = new HashSet<string>(Names(Member(thing, "researchPrerequisites")), StringComparer.Ordinal);
                research.UnionWith(Names(Member(recipeMaker, "researchPrerequisites")));
                AddName(research, Member(recipeMaker, "researchPrerequisite"));
                HashSet<string> recipeRequired;
                if (recipeMaker == null && !raw && recipeResearch.TryGetValue(thing.defName, out recipeRequired))
                    research.UnionWith(recipeRequired);
                object size = Member(thing, "size");
                object offset = Member(thing, "interactionCellOffset");
                object comps = Member(thing, "comps");
                object glower = Elements(comps).FirstOrDefault(c => c is CompProperties_Glower);
                object glowColor = Member(glower, "glowColor");
                object power = Elements(comps).FirstOrDefault(c => c is CompProperties_Power);
                object fuel = Elements(comps).FirstOrDefault(c => c is CompProperties_Refuelable);
                object explosive = Elements(comps).FirstOrDefault(c => c is CompProperties_Explosive);
                object affected = Elements(comps).FirstOrDefault(c => c is CompProperties_AffectedByFacilities);
                object facility = Elements(comps).FirstOrDefault(c => c is CompProperties_Facility);
                double value = Stat(thing, "MarketValue");
                double work = Math.Max(Stat(thing, "WorkToMake"), Stat(thing, "WorkToBuild"));
                object building = Member(thing, "building");
                object turretGun = Member(building, "turretGunDef");
                object turretVerb = Elements(Member(turretGun, "verbs")).FirstOrDefault();
                object weaponVerb = Elements(Member(thing, "verbs")).FirstOrDefault();
                object combatVerb = turretVerb ?? weaponVerb;
                HashSet<string> madeAt;
                producers.TryGetValue(thing.defName, out madeAt);

                // Resolve turret supply facts: ammo provider wins over CompProperties_Refuelable;
                // turrets without either are planned without supplies when all comps are vanilla,
                // or marked UnknownModded (rejected as turret_supply_unknown) when modded comps exist.
                IEnumerable<string> fuelDefs = Names(Member(Member(fuel, "fuelFilter"), "thingDefs"));
                double fuelCapacity = Number(Member(fuel, "fuelCapacity"));
                double fuelMultiplier = Number(Member(fuel, "FuelMultiplierCurrentDifficulty"));
                double initialFuelPercent = Number(Member(fuel, "initialFuelPercent"));
                double fuelPerShot = Number(Member(turretVerb, "consumeFuelPerShot"));
                TurretSupplyKind turretSupply = TurretSupplyKind.Refuelable;
                IEnumerable<string> mortarShells = null;
                if (thing.building?.IsTurret == true)
                {
                    if (turretAmmoByDef.TryGetValue(thing.defName, out TurretAmmoFacts ammoFacts))
                    {
                        turretSupply = TurretSupplyKind.ProviderSupplied;
                        if (ammoFacts.AmmoDef != null)
                            fuelDefs = new[] { ammoFacts.AmmoDef.defName };
                        fuelCapacity = ammoFacts.MagazineSize;
                        fuelMultiplier = 1;
                        initialFuelPercent = ammoFacts.InitialLoadFraction;
                        fuelPerShot = ammoFacts.RoundsPerShot;
                        if (ammoFacts.MortarShells.Count > 0)
                            mortarShells = ammoFacts.MortarShells.Select(s => s.defName);
                    }
                    else if (fuel != null)
                    {
                        turretSupply = TurretSupplyKind.Refuelable;
                    }
                    else if (FirstCeAmmoDefName(turretGun, out double ceMag) is string ceAmmo && !string.IsNullOrEmpty(ceAmmo))
                    {
                        // HSK: Combat Extended turrets carry CompAmmoUser on the gun instead of CompRefuelable.
                        // Plan them like a refuelable turret whose fuel is the first CE ammo of the gun.
                        turretSupply = TurretSupplyKind.Refuelable;
                        fuelDefs = new[] { ceAmmo };
                        fuelCapacity = ceMag > 0 ? ceMag : 20;
                        fuelMultiplier = 1.0;
                        initialFuelPercent = 1.0;
                        fuelPerShot = 1.0;
                    }
                    else
                    {
                        turretSupply = AllVanillaComps(thing, turretGun as ThingDef)
                            ? TurretSupplyKind.NoneRequired
                            : TurretSupplyKind.UnknownModded;
                    }
                }
                weaponAmmoByDef.TryGetValue(thing.defName, out WeaponAmmoFacts weaponAmmo);

                defs.Add(new CatalogDef(thing.defName, category, Tier(Member(thing, "techLevel")), research,
                    Int(Member(size, "x"), 1), Int(Member(size, "z"), 1), Names(Member(thing, "stuffCategories")),
                    Int(Member(thing, "costStuffCount")), Costs(Member(thing, "costList")), stuffProvides,
                    Names(Member(thing, "weaponTags")), Names(Member(Member(thing, "apparel"), "tags")),
                    Names(Member(Member(thing, "apparel"), "layers")), Names(Member(Member(thing, "apparel"), "bodyPartGroups")),
                    power is CompProperties_Power cp ? (int)Math.Round(cp.PowerConsumption) : Int(Member(power, "basePowerConsumption")), fuelDefs,
                    Number(Member(fuel, "fuelConsumptionRate")), Bool(Member(thing, "hasInteractionCell")),
                    new GridPoint(Int(Member(offset, "x")), Int(Member(offset, "z"))),
                    Passability(Member(thing, "passability")), value,
                    Member(thing, "thingClass") is Type thingClass ? thingClass.Name : Member(thing, "thingClass")?.ToString() ?? string.Empty,
                    Name(Member(thing, "designationCategory")), Bool(Member(building, "isTrap")),
                    madeAt, raw, Math.Max(1, Int(Member(thing, "stackLimit"), 1)), work,
                    Name(turretGun), Number(Member(combatVerb, "minRange")), Number(Member(combatVerb, "range")),
                    fuelCapacity, fuelMultiplier,
                    initialFuelPercent, fuelPerShot,
                    Bool(Member(fuel, "factorByDifficulty")), Number(Member(explosive, "explosiveRadius")),
                    Number(Member(building, "combatPower")), Names(Member(affected, "linkableFacilities")),
                    Number(Member(facility, "maxDistance")), Bool(Member(building, "isSittable")),
                    thing.thingClass != null && (typeof(Building_WorkTable).IsAssignableFrom(thing.thingClass) ||
                        typeof(Building_ResearchBench).IsAssignableFrom(thing.thingClass)),
                    Elements(comps).Any(c => Member(c, "compClass") is Type compClass &&
                        typeof(CompQuality).IsAssignableFrom(compClass)),
                    Math.Max(1, Int(Member(building, "maxItemsInCell"), 1)),
                    nutrition: Stock.Contains(thing.defName) ? Stat(thing, "Nutrition") : 0,
                    growFertility: thing.defName == "HydroponicsBasin" ? Number(Member(thing, "fertility")) : 0,
                    growLightRadius: thing.defName == "SunLamp" ? Math.Min(Number(Member(thing, "specialDisplayRadius")),
                        Number(Member(glower, "overlightRadius"))) : 0,
                    glowRadius: Number(Member(glower, "glowRadius")),
                    glowStrength: Math.Max(Int(Member(glowColor, "r")), Math.Max(Int(Member(glowColor, "g")), Int(Member(glowColor, "b")))),
                    blocksLight: Bool(Member(thing, "blockLight")),
                    blocksRoom: thing.passability == Traversability.Impassable && thing.Fillage == FillCategory.Full &&
                        !thing.IsDoor && !thing.IsFence,
                    turretSupply: turretSupply,
                    mortarShells: mortarShells,
                    weaponAmmoDefName: weaponAmmo?.AmmoDef?.defName,
                    weaponAmmoRounds: weaponAmmo?.Rounds ?? 0));
            }
            return new TechCatalog("runtime:" + VersionControl.CurrentVersionStringWithRev, defs, CaptureResearch());
        }

        // The loaded research tree, as the catalog sees it. Also feeds the HSK derived-research provider.
        public static List<CatalogResearch> CaptureResearch() => DefDatabase<ResearchProjectDef>.AllDefsListForReading
            .Select(project => new CatalogResearch(project.defName, Tier(Member(project, "techLevel")),
                Names(Member(project, "prerequisites")).Concat(Names(Member(project, "hiddenPrerequisites")))))
            .ToList();

        private static bool Select(ThingDef thing, ISet<string> referencedItems, ISet<string> providerAmmoItems, out CatalogCategory category)
        {
            category = CatalogCategory.Item;
            string kind = Member(thing, "category")?.ToString();
            if (kind == "Building" && Member(thing, "designationCategory") != null) { category = CatalogCategory.Building; return true; }
            if (kind != "Item") return false;
            if (Member(thing, "apparel") != null) { category = CatalogCategory.Apparel; return true; }
            if (Member(thing, "stuffProps") != null || Stock.Contains(thing.defName) ||
                providerAmmoItems.Contains(thing.defName) ||
                (referencedItems.Contains(thing.defName) && thing.modContentPack?.IsOfficialMod != true) ||
                thing.defName.StartsWith("Shell_", StringComparison.Ordinal) ||
                Names(Member(thing, "thingCategories")).Contains("StoneChunks")) return true;
            if (Names(Member(thing, "weaponTags")).Any() || Names(Member(thing, "thingCategories")).Any(c => c.StartsWith("Weapons", StringComparison.Ordinal)))
            {
                if (Bool(Member(thing, "destroyOnDrop"))) return false;
                category = CatalogCategory.Weapon;
                return true;
            }
            return false;
        }

        private static string FirstCeAmmoDefName(object turretGun, out double magazineSize)
        {
            magazineSize = 0;
            if (turretGun == null) return null;
            object ammoComp = Elements(Member(turretGun, "comps")).FirstOrDefault(c => c.GetType().Name == "CompProperties_AmmoUser");
            if (ammoComp == null) return null;
            magazineSize = Number(Member(ammoComp, "magazineSize"));
            object ammoSet = Member(ammoComp, "ammoSet");
            foreach (object link in Elements(Member(ammoSet, "ammoTypes")))
            {
                string defName = Name(Member(link, "ammo"));
                if (!string.IsNullOrEmpty(defName)) return defName;
            }
            return null;
        }

        private static object Member(object source, string name)
        {
            if (source == null) return null;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            for (Type type = source.GetType(); type != null; type = type.BaseType)
            {
                FieldInfo field = type.GetField(name, flags);
                if (field != null) return field.GetValue(source);
                PropertyInfo property = type.GetProperty(name, flags);
                if (property != null) return property.GetValue(source, null);
            }
            return null;
        }
        private static IEnumerable<object> Elements(object source) => source is IEnumerable sequence && !(source is string)
            ? sequence.Cast<object>().Where(v => v != null) : Enumerable.Empty<object>();
        private static string Name(object source) => source == null ? null : Member(source, "defName")?.ToString() ?? source.ToString();
        private static IEnumerable<string> Names(object source) => Elements(source).Select(Name).Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.Ordinal);
        private static void AddName(ISet<string> set, object value) { string name = Name(value); if (!string.IsNullOrEmpty(name)) set.Add(name); }
        private static void AddAll(Dictionary<string, HashSet<string>> values, string key, IEnumerable<string> additions)
        {
            HashSet<string> result;
            if (!values.TryGetValue(key, out result)) values[key] = result = new HashSet<string>(StringComparer.Ordinal);
            result.UnionWith(additions);
        }
        private static IEnumerable<KeyValuePair<string, int>> Costs(object source) => Elements(source)
            .Select(cost => new KeyValuePair<string, int>(Name(Member(cost, "thingDef")), Int(Member(cost, "count"))))
            .Where(cost => cost.Key != null && cost.Value > 0);
        private static double Stat(object thing, string name) => Elements(Member(thing, "statBases"))
            .Where(s => Name(Member(s, "stat")) == name).Select(s => Number(Member(s, "value"))).FirstOrDefault();
        private static TechTier Tier(object value) => Enum.TryParse(value?.ToString() ?? string.Empty, out TechTier tier) ? tier : TechTier.Undefined;
        private static CatalogPassability Passability(object value) => Enum.TryParse(value?.ToString() ?? string.Empty, out CatalogPassability passability)
            ? passability : CatalogPassability.Standable;
        private static bool AllVanillaComps(ThingDef turret, ThingDef gun) =>
            CompsAreVanilla(turret) && CompsAreVanilla(gun);

        private static bool CompsAreVanilla(ThingDef def)
        {
            if (def == null) return true;
            if (def.thingClass != null && !IsVanillaType(def.thingClass)) return false;
            if (def.Verbs != null)
            {
                for (int i = 0; i < def.Verbs.Count; i++)
                {
                    VerbProperties vp = def.Verbs[i];
                    if (vp?.verbClass != null && !IsVanillaType(vp.verbClass)) return false;
                }
            }
            if (def.comps == null) return true;
            for (int i = 0; i < def.comps.Count; i++)
            {
                CompProperties cp = def.comps[i];
                if (cp == null) continue;
                if (!IsVanillaType(cp.GetType())) return false;
                if (cp.compClass != null && !IsVanillaType(cp.compClass)) return false;
            }
            return true;
        }

        private static bool IsVanillaType(Type type) =>
            type != null && type.Assembly == typeof(ThingDef).Assembly;

        private static int Int(object value, int fallback = 0) => value == null ? fallback : Convert.ToInt32(value);
        private static double Number(object value) => value == null ? 0 : Convert.ToDouble(value);
        private static bool Bool(object value) => value != null && Convert.ToBoolean(value);
    }
}
