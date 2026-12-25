using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RealisticBases.AI;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RealisticBasesHSK
{
    // Iteration 3: 3-class garrison population (Soldiers ~70% ranged / ~30% shield+1H melee + CE grenades,
    // 2-3 Medics with registered medicine, non-combatant Civilian Workers, Medbay SickPatients, and 3rd-faction Prisoners).
    internal static class HskGarrisonRoles
    {
        public static string Apply(Map map, Settlement settlement, Faction faction, TechLevel tech,
            List<ClassifiedRoom> rooms, HskCombatExtendedAmmoProvider ammoProvider)
        {
            if (map == null || faction == null) return string.Empty;
            P3GarrisonController controller = map.GetComponent<P3GarrisonController>();

            List<Pawn> allResidents = map.mapPawns.PawnsInFaction(faction)
                .Where(p => p != null && !p.Dead && !p.Downed && p.RaceProps?.Humanlike == true
                    && !p.IsPrisoner && p.HostFaction == null
                    && !(p.GetLord()?.LordJob is LordJob_ManTurrets))
                .OrderBy(p => p.thingIDNumber)
                .ToList();

            var medicIds = new List<int>();
            var workerIds = new List<int>();
            var patientIds = new List<int>();
            var soldierPawns = new List<Pawn>();

            if (allResidents.Count > 0)
            {
                // 1. Assign 2-3 dedicated Medics from doctor-capable residents (keeping >= 2 soldiers if small base).
                int desiredMedics = allResidents.Count >= 9 ? 3 : (allResidents.Count >= 5 ? 2 : (allResidents.Count >= 3 ? 1 : 0));
                var medicPool = new HashSet<int>();
                foreach (Pawn p in allResidents.Where(p => !p.WorkTypeIsDisabled(WorkTypeDefOf.Doctor)))
                {
                    if (medicPool.Count >= desiredMedics) break;
                    medicPool.Add(p.thingIDNumber);
                    medicIds.Add(p.thingIDNumber);
                }

                // 2. Assign ~20% Civilian Workers from non-medic residents when garrison has >= 6 pawns.
                int desiredWorkers = allResidents.Count >= 10 ? 3 : (allResidents.Count >= 6 ? 2 : (allResidents.Count >= 4 ? 1 : 0));
                var workerPool = new HashSet<int>();
                foreach (Pawn p in allResidents.Where(p => !medicPool.Contains(p.thingIDNumber)))
                {
                    if (workerPool.Count >= desiredWorkers) break;
                    // Keep at least half the garrison as soldiers.
                    if (allResidents.Count - medicPool.Count - workerPool.Count <= Math.Max(2, allResidents.Count / 2)) break;
                    workerPool.Add(p.thingIDNumber);
                    workerIds.Add(p.thingIDNumber);
                }

                foreach (Pawn p in allResidents)
                {
                    if (medicPool.Contains(p.thingIDNumber))
                        EquipMedic(p, tech, controller, map, settlement, ammoProvider);
                    else if (workerPool.Contains(p.thingIDNumber))
                        EquipWorker(p, tech);
                    else
                        soldierPawns.Add(p);
                }
            }

            // 3. Split Soldiers into ~70% Ranged and ~30% Shield + 1H Melee, plus CE throwable grenades (~35%).
            int shieldsGiven = 0;
            int grenadesGiven = 0;
            for (int i = 0; i < soldierPawns.Count; i++)
            {
                Pawn soldier = soldierPawns[i];
                bool isShieldMelee = soldierPawns.Count >= 3 && (i % 10 == 2 || i % 10 == 5 || i % 10 == 8);
                EquipSoldierUniform(soldier, tech, i);
                if (isShieldMelee)
                {
                    if (EquipShieldAndOneHandedMelee(soldier, tech, i))
                        shieldsGiven++;
                }
                else
                {
                    ammoProvider?.TrySupplyPawn(soldier, map, settlement);
                    if (i % 3 == 0 && GiveCeGrenades(soldier, tech, i))
                        grenadesGiven++;
                }
            }

            // 4. Spawn 1-2 SickPatients into unoccupied Medbay Medical beds.
            int patientsSpawned = SpawnMedbayPatients(map, faction, tech, rooms, controller, patientIds);

            // 5. Register all 3-role archetypes on P3GarrisonController and immediately apply P3 duties at tick 0.
            if (controller != null)
            {
                controller.SetResidentArchetypes(medicIds, workerIds, patientIds);
                Lord p3Lord = map.lordManager?.lords?.FirstOrDefault(l => l.faction == faction && l.LordJob is LordJob_P3Garrison);
                if (p3Lord != null)
                    controller.RefreshAndApply(p3Lord, true);
            }

            // 6. Spawn 1-2 3rd-faction Prisoners inside Jail cells (never added to P3Garrison defenders).
            int prisonersSpawned = SpawnJailPrisoners(map, faction, tech, rooms);

            return $"roles[soldiers={soldierPawns.Count}, shields={shieldsGiven}, grenades={grenadesGiven}, medics={medicIds.Count}, workers={workerIds.Count}, patients={patientsSpawned}, prisoners={prisonersSpawned}]";
        }

        private static void EquipMedic(Pawn p, TechLevel tech, P3GarrisonController controller,
            Map map, Settlement settlement, HskCombatExtendedAmmoProvider ammoProvider)
        {
            if (p.apparel != null && tech >= TechLevel.Medieval)
            {
                string[] body = tech >= TechLevel.Industrial
                    ? new[] { "Apparel_LabCoat", "Apparel_MarineShirt", "Apparel_CollarShirt" }
                    : new[] { "Apparel_CollarShirt", "Apparel_BasicShirt", "Apparel_TribalA" };
                string[] vest = tech >= TechLevel.Industrial
                    ? new[] { "Apparel_FlakVest", "Armor_TacticalVest" }
                    : new[] { "Apparel_Jacket", "Apparel_Duster" };
                string[] helm = tech >= TechLevel.Industrial
                    ? new[] { "Helmet_Security", "Apparel_CowboyHat" }
                    : new string[0];

                bool changed = TryWearFromPool(p, body, p.thingIDNumber, tech);
                changed |= TryWearFromPool(p, vest, p.thingIDNumber + 1, tech);
                changed |= TryWearFromPool(p, helm, p.thingIDNumber + 2, tech);
                if (changed) p.Drawer?.renderer?.SetAllGraphicsDirty();
            }

            ammoProvider?.TrySupplyPawn(p, map, settlement);

            // Put medicine in medic's inventory AND register via controller.RegisterMedicineThing so TryGiveTendJob finds it!
            ThingDef medDef = tech >= TechLevel.Spacer
                ? (DefDatabase<ThingDef>.GetNamedSilentFail("MedicineUltratech") ?? ThingDefOf.MedicineIndustrial)
                : (tech >= TechLevel.Industrial ? ThingDefOf.MedicineIndustrial : ThingDefOf.MedicineHerbal);
            if (medDef != null && p.inventory?.innerContainer != null)
            {
                Thing med = ThingMaker.MakeThing(medDef);
                med.stackCount = Math.Min(medDef.stackLimit, 6);
                if (p.inventory.innerContainer.TryAdd(med))
                    controller?.RegisterMedicineThing(med);
                else if (!med.Destroyed)
                    med.Destroy();
            }
        }

        private static void EquipWorker(Pawn p, TechLevel tech)
        {
            // Strip any military helmets/heavy armor so workers look distinctly civilian.
            if (p.apparel != null)
            {
                List<Apparel> worn = p.apparel.WornApparel;
                for (int i = worn.Count - 1; i >= 0; i--)
                {
                    Apparel ap = worn[i];
                    if (ap.def.defName.StartsWith("Armor_", StringComparison.Ordinal)
                        || ap.def.defName.StartsWith("Helmet_", StringComparison.Ordinal)
                        || ap.def.defName.StartsWith("Shield_", StringComparison.Ordinal)
                        || ap.def.defName == "CE_Apparel_BallisticShield")
                    {
                        p.apparel.Remove(ap);
                        if (!ap.Destroyed) ap.Destroy();
                    }
                }
                bool coldBiome = p.Map != null && p.Map.mapTemperature.SeasonalTemp < 12f;
                if (tech >= TechLevel.Industrial)
                {
                    TryWearFromPool(p, new[] { "Apparel_Pants" }, p.thingIDNumber, tech);
                    TryWearFromPool(p, new[] { "Apparel_CollarShirt", "Apparel_BasicShirt" }, p.thingIDNumber + 1, tech);
                    TryWearFromPool(p, coldBiome ? new[] { "Apparel_Parka", "Apparel_Jacket" } : new[] { "Apparel_Jacket", "Apparel_Duster" }, p.thingIDNumber + 2, tech);
                }
                else
                {
                    TryWearFromPool(p, new[] { "Apparel_Pants", "Apparel_TribalA" }, p.thingIDNumber, tech);
                    TryWearFromPool(p, coldBiome ? new[] { "Apparel_Parka", "Apparel_TribalA" } : new[] { "Apparel_BasicShirt", "Apparel_TribalA" }, p.thingIDNumber + 1, tech);
                }
                p.Drawer?.renderer?.SetAllGraphicsDirty();
            }

            // Replace heavy military rifles with simple civilian sidearm or none.
            ThingWithComps primary = p.equipment?.Primary;
            if (primary != null && primary.def.IsRangedWeapon)
            {
                p.equipment.Remove(primary);
                if (!primary.Destroyed) primary.Destroy();
            }
        }

        internal static void EquipSoldierUniform(Pawn p, TechLevel tech, int seed)
        {
            if (p.apparel == null || tech < TechLevel.Medieval) return;
            string[] bodyDefs;
            string[] armorDefs;
            string[] helmetDefs;
            string[] pantsDefs;
            string[] bootsDefs;

            if (tech >= TechLevel.Spacer)
            {
                bodyDefs = new[] { "Apparel_MarineBodysuit", "Apparel_MarineShirt" };
                armorDefs = new[] { "Armor_PowerArmorLight", "Armor_PowerArmorMedium", "Armor_Commando", "Armor_CQC" };
                helmetDefs = new[] { "Helmet_PowerArmorLight", "Helmet_CQC", "Helmet_Siege", "Helmet_Phase" };
                pantsDefs = new[] { "Bottoms_Armored", "Bottoms_Combat" };
                bootsDefs = new[] { "Boots_Combat" };
            }
            else if (tech >= TechLevel.Industrial)
            {
                bodyDefs = new[] { "Apparel_MarineShirt" };
                armorDefs = new[] { "Armor_TacticalVest", "Armor_ColonialMarine" };
                helmetDefs = new[] { "Helmet_Tactical", "Helmet_ColonialMarine", "Helmet_Security" };
                pantsDefs = new[] { "Bottoms_Combat" };
                bootsDefs = new[] { "Boots_Combat" };
            }
            else
            {
                bodyDefs = new string[0];
                armorDefs = new[] { "Armor_Brigandine", "Armor_Hauberk", "Armor_PlateVest" };
                helmetDefs = new[] { "Helmet_Kettlehat", "Helmet_Bascinet", "Helmet_Nasal" };
                pantsDefs = new string[0];
                bootsDefs = new[] { "Boots_Plated" };
            }

            bool added = false;
            added |= TryWearFromPool(p, bodyDefs, seed, tech);
            added |= TryWearFromPool(p, pantsDefs, seed, tech);
            added |= TryWearFromPool(p, bootsDefs, seed, tech);
            added |= TryWearFromPool(p, armorDefs, seed, tech);
            added |= TryWearFromPool(p, helmetDefs, seed, tech);
            if (added) p.Drawer?.renderer?.SetAllGraphicsDirty();
        }

        // Equips a CE_OneHandedWeapon FIRST, then wears a Shield so CE's Harmony_PawnGenerator check never destroys the shield.
        private static bool EquipShieldAndOneHandedMelee(Pawn p, TechLevel tech, int seed)
        {
            if (p.equipment == null || p.apparel == null) return false;

            string[] meleePool;
            string[] shieldPool;
            if (tech >= TechLevel.Spacer)
            {
                meleePool = new[] { "MeleeWeapon_PoweredShortsword", "MeleeWeapon_MonoSword", "MeleeWeapon_ElectricBaton" };
                shieldPool = new[] { "Shield_Spacer", "CE_Apparel_BallisticShield" };
            }
            else if (tech >= TechLevel.Industrial)
            {
                meleePool = new[] { "MeleeWeapon_Machete", "MeleeWeapon_Katana", "MeleeWeapon_Knife" };
                shieldPool = new[] { "CE_Apparel_BallisticShield", "Shield_Heavy" };
            }
            else if (tech >= TechLevel.Medieval)
            {
                meleePool = new[] { "MeleeWeapon_Gladius", "MeleeWeapon_Mace", "MeleeWeapon_WarAxe" };
                shieldPool = new[] { "Shield_Viking", "Shield_Medieval", "Shield_Buckler" };
            }
            else
            {
                meleePool = new[] { "MeleeWeapon_Club", "MeleeWeapon_Ikwa" };
                shieldPool = new[] { "Shield_Tribal", "Shield_Kite" };
            }

            ThingDef weaponDef = null;
            for (int k = 0; k < meleePool.Length; k++)
            {
                ThingDef d = DefDatabase<ThingDef>.GetNamedSilentFail(meleePool[(seed + k) % meleePool.Length]);
                if (d != null && d.weaponTags != null && d.weaponTags.Contains("CE_OneHandedWeapon"))
                {
                    weaponDef = d;
                    break;
                }
            }
            if (weaponDef == null) return false;

            // Remove existing primary (e.g. 2H rifle/bow) BEFORE equipping shield.
            if (p.equipment.Primary != null)
            {
                ThingWithComps old = p.equipment.Primary;
                p.equipment.Remove(old);
                if (!old.Destroyed) old.Destroy();
            }

            ThingDef wStuff = weaponDef.MadeFromStuff ? PickApparelStuff(weaponDef, tech) : null;
            if (weaponDef.MadeFromStuff && wStuff == null) return false;
            if (ThingMaker.MakeThing(weaponDef, wStuff) is ThingWithComps w)
                p.equipment.AddEquipment(w);

            bool woreShield = TryWearFromPool(p, shieldPool, seed, tech);
            if (woreShield)
                p.Drawer?.renderer?.SetAllGraphicsDirty();
            return woreShield;
        }

        // Places 2-3 CE throwable AOE grenades into pawn.inventory.innerContainer so CompOpportunisticSwitch throws them safely in combat.
        private static bool GiveCeGrenades(Pawn p, TechLevel tech, int seed)
        {
            if (p.inventory?.innerContainer == null) return false;
            string[] grenadePool;
            if (tech >= TechLevel.Spacer)
                grenadePool = new[] { "Weapon_GrenadeChargedFrag", "Weapon_GrenadePlasma", "Weapon_GrenadeEMP" };
            else if (tech >= TechLevel.Industrial)
                grenadePool = new[] { "Weapon_GrenadeFrag", "Weapon_GrenadeHighExplosive", "Weapon_GrenadeMolotov", "CE_Weapon_GrenadeFlashbang" };
            else if (tech >= TechLevel.Medieval)
                grenadePool = new[] { "Norbhammar", "Weapon_GrenadeMolotov" };
            else
                grenadePool = new[] { "CE_Weapon_GrenadeStickBomb" };

            ThingDef gDef = null;
            for (int k = 0; k < grenadePool.Length; k++)
            {
                ThingDef d = DefDatabase<ThingDef>.GetNamedSilentFail(grenadePool[(seed + k) % grenadePool.Length]);
                if (d != null && d.weaponTags != null && d.weaponTags.Contains("CE_AI_AOE"))
                {
                    gDef = d;
                    break;
                }
            }
            if (gDef == null) return false;

            Thing grens = ThingMaker.MakeThing(gDef);
            grens.stackCount = Math.Min(gDef.stackLimit, 3);
            if (!p.inventory.innerContainer.TryAdd(grens))
            {
                if (!grens.Destroyed) grens.Destroy();
                return false;
            }

            // Refresh CE CompInventory cache if present.
            Type invCompType = AccessTools.TypeByName("CombatExtended.CompInventory");
            if (invCompType != null)
            {
                ThingComp comp = p.AllComps?.FirstOrDefault(c => invCompType.IsInstanceOfType(c));
                if (comp != null)
                    AccessTools.Method(invCompType, "UpdateInventory")?.Invoke(comp, null);
            }
            return true;
        }

        private static int SpawnMedbayPatients(Map map, Faction faction, TechLevel tech,
            List<ClassifiedRoom> rooms, P3GarrisonController controller, List<int> patientIds)
        {
            ClassifiedRoom medbay = rooms.FirstOrDefault(r => r.Role == HskRoomRole.Medbay);
            List<Building_Bed> freeMedBeds = medbay != null
                ? medbay.Beds.Where(b => !b.ForPrisoners && b.CurOccupants.Count() == 0).Take(2).ToList()
                : new List<Building_Bed>();
            if (freeMedBeds.Count == 0)
            {
                // Fallback: look for any unowned/unoccupied medical bed on the map.
                freeMedBeds = map.listerThings.ThingsInGroup(ThingRequestGroup.Bed)
                    .OfType<Building_Bed>()
                    .Where(b => b.Faction == faction && b.Medical && !b.ForPrisoners && b.CurOccupants.Count() == 0)
                    .Take(2)
                    .ToList();
            }
            if (freeMedBeds.Count == 0) return 0;

            PawnKindDef kind = faction.def?.basicMemberKind ?? PawnKindDefOf.Villager;
            HediffDef fluDef = DefDatabase<HediffDef>.GetNamedSilentFail("Flu");
            int spawned = 0;

            foreach (Building_Bed bed in freeMedBeds)
            {
                IntVec3 slot = bed.GetSleepingSlotPos(0);
                // BedBase has PassThroughOnly passability so Standable() is always false; check Walkable() + empty bed.
                if (!slot.InBounds(map) || !slot.Walkable(map) || bed.CurOccupants.Any() || slot.GetFirstPawn(map) != null)
                    continue;

                Pawn patient = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                    kind, faction, PawnGenerationContext.NonPlayer, map.Tile, allowDowned: false));
                GenSpawn.Spawn(patient, slot, map);

                // Give a non-lethal tendable condition so medics treat them in Medbay.
                if (fluDef != null)
                {
                    Hediff flu = HediffMaker.MakeHediff(fluDef, patient);
                    flu.Severity = 0.28f;
                    patient.health?.AddHediff(flu);
                }
                else
                {
                    BodyPartRecord torso = patient.health?.hediffSet?.GetNotMissingParts().FirstOrDefault(bp => bp.def == BodyPartDefOf.Torso);
                    if (torso != null)
                    {
                        Hediff injury = HediffMaker.MakeHediff(HediffDefOf.Cut, patient, torso);
                        injury.Severity = 4f;
                        patient.health?.AddHediff(injury);
                    }
                }

                patientIds.Add(patient.thingIDNumber);
                controller?.RegisterPatientPawn(patient);
                if (patient.jobs != null)
                    patient.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.LayDown, bed), JobTag.Misc);
                spawned++;
            }
            return spawned;
        }

        // Spawns 1-2 captive prisoners of a 3rd hostile non-player faction inside Jail cells (never added to P3Garrison).
        private static int SpawnJailPrisoners(Map map, Faction settlementFaction, TechLevel tech, List<ClassifiedRoom> rooms)
        {
            ClassifiedRoom jail = rooms.FirstOrDefault(r => r.Role == HskRoomRole.Prison);
            if (jail == null) return 0;

            List<Building_Bed> prisonBeds = jail.Beds.Where(b => b.ForPrisoners).Take(2).ToList();
            if (prisonBeds.Count == 0) return 0;

            List<Faction> others = (Find.FactionManager?.AllFactionsListForReading ?? new List<Faction>())
                .Where(f => f != null && f != settlementFaction && !f.IsPlayer && !f.defeated && f.def.humanlikeFaction).ToList();
            List<Faction> enemies = others.Where(f => f.HostileTo(settlementFaction)).ToList();
            List<Faction> prisonerFactions = enemies.Count > 0 ? enemies : others;
            if (prisonerFactions.Count == 0) return 0;

            int spawned = 0;

            foreach (Building_Bed bed in prisonBeds)
            {
                IntVec3 slot = bed.GetSleepingSlotPos(0);
                // BedBase has PassThroughOnly passability so Standable() is always false; check Walkable() + empty bed.
                if (!slot.InBounds(map) || !slot.Walkable(map) || bed.CurOccupants.Any() || slot.GetFirstPawn(map) != null)
                    continue;

                // Drawn per bed: taking the first match gave every settlement captives of one faction.
                Faction prisonerFaction = prisonerFactions.RandomElement();
                PawnKindDef kind = prisonerFaction.def.basicMemberKind ?? PawnKindDefOf.Villager;
                Pawn prisoner = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                    kind, prisonerFaction, PawnGenerationContext.NonPlayer, map.Tile));
                // Disarm prisoner and strip armor/helmets/shields.
                if (prisoner.equipment?.Primary != null)
                {
                    ThingWithComps w = prisoner.equipment.Primary;
                    prisoner.equipment.Remove(w);
                    if (!w.Destroyed) w.Destroy();
                }
                if (prisoner.inventory?.innerContainer != null)
                    prisoner.inventory.innerContainer.ClearAndDestroyContents();
                if (prisoner.apparel != null)
                {
                    List<Apparel> worn = prisoner.apparel.WornApparel;
                    for (int ai = worn.Count - 1; ai >= 0; ai--)
                    {
                        Apparel ap = worn[ai];
                        prisoner.apparel.Remove(ap);
                        if (!ap.Destroyed) ap.Destroy();
                    }
                    TryWearFromPool(prisoner, new[] { "Apparel_Pants" }, prisoner.thingIDNumber, TechLevel.Industrial);
                    TryWearFromPool(prisoner, new[] { "Apparel_BasicShirt", "Apparel_TribalA" }, prisoner.thingIDNumber + 1, TechLevel.Industrial);
                    prisoner.Drawer?.renderer?.SetAllGraphicsDirty();
                }

                GenSpawn.Spawn(prisoner, slot, map);
                prisoner.guest?.SetGuestStatus(settlementFaction, GuestStatus.Prisoner);
                prisoner.ownership?.ClaimBedIfNonMedical(bed);
                spawned++;
            }
            return spawned;
        }

        private static bool TryWearFromPool(Pawn pawn, string[] pool, int seed, TechLevel tech)
        {
            if (pool == null || pool.Length == 0 || pawn.apparel == null) return false;
            for (int k = 0; k < pool.Length; k++)
            {
                ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(pool[(Math.Abs(seed) + k) % pool.Length]);
                if (def == null || !def.IsApparel) continue;
                ThingDef stuff = def.MadeFromStuff ? PickApparelStuff(def, tech) : null;
                if (def.MadeFromStuff && stuff == null) continue;
                if (!(ThingMaker.MakeThing(def, stuff) is Apparel ap)) continue;
                if (!ap.PawnCanWear(pawn, true)) { ap.Destroy(); continue; }
                List<Apparel> worn = pawn.apparel.WornApparel;
                for (int wi = worn.Count - 1; wi >= 0; wi--)
                {
                    Apparel old = worn[wi];
                    if (!ApparelUtility.CanWearTogether(def, old.def, pawn.RaceProps.body))
                    {
                        pawn.apparel.Remove(old);
                        if (!old.Destroyed) old.Destroy();
                    }
                }
                pawn.apparel.Wear(ap, dropReplacedApparel: false);
                return true;
            }
            return false;
        }

        private static ThingDef PickApparelStuff(ThingDef def, TechLevel tech)
        {
            List<ThingDef> allowed = GenStuff.AllowedStuffsFor(def).ToList();
            if (allowed.Count == 0) return null;
            var wanted = new List<string>();
            if (tech >= TechLevel.Spacer)
                wanted.AddRange(new[] { "Plasteel", "Titanium", "Hyperweave", "Synthread", "Steel", "Kevlar" });
            else if (tech >= TechLevel.Industrial)
                wanted.AddRange(new[] { "Steel", "Kevlar", "Synthread", "Cloth", "Leather_Plain", "CastIron" });
            else
                wanted.AddRange(new[] { "CastIron", "Steel", "Bronze", "Leather_Plain", "Cloth" });
            foreach (string name in wanted)
            {
                ThingDef s = allowed.FirstOrDefault(a => a.defName == name);
                if (s != null) return s;
            }
            return GenStuff.DefaultStuffFor(def) ?? allowed.FirstOrDefault();
        }
    }
}
