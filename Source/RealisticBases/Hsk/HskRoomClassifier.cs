using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace RealisticBasesHSK
{
    internal enum HskRoomRole
    {
        Unknown = 0,
        Prison,
        Medbay,
        Kitchen,
        Freezer,
        Pantry,
        MortarMagazine,
        Bedroom,
        Barracks,
        Dining,
        Rec,
        Storage,
        Workshop,
        Lab,
        Power,
        Hydroponics,
        Bathroom,
        Corridor
    }

    internal sealed class ClassifiedRoom
    {
        public Room Room;
        public HskRoomRole Role;
        public readonly List<IntVec3> Cells = new List<IntVec3>();
        public readonly List<Building_Bed> Beds = new List<Building_Bed>();
        public readonly List<Building> Fixtures = new List<Building>();
    }

    // Classifies enclosed rooms of a settlement from live spawned fixtures and beds.
    // Works identically for procedural layouts and vanilla fallback settlements.
    internal static class HskRoomClassifier
    {
        public static List<ClassifiedRoom> ClassifyAll(Map map, Faction faction)
        {
            var result = new List<ClassifiedRoom>();
            if (map == null || faction == null) return result;

            var seen = new HashSet<int>();
            foreach (Building b in map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial).OfType<Building>())
            {
                if (b.Faction != faction || !b.Spawned || b.Destroyed) continue;
                Room room = b.Position.GetRoom(map);
                if (room == null || room.PsychologicallyOutdoors || room.TouchesMapEdge) continue;
                if (!seen.Add(room.ID)) continue;

                ClassifiedRoom cr = ClassifyRoom(map, faction, room);
                if (cr != null && cr.Cells.Count > 0)
                    result.Add(cr);
            }
            return result;
        }

        private static ClassifiedRoom ClassifyRoom(Map map, Faction faction, Room room)
        {
            var cr = new ClassifiedRoom { Room = room };
            var uniqueFixtures = new HashSet<Building>();

            foreach (IntVec3 c in room.Cells)
            {
                if (!c.InBounds(map)) continue;
                cr.Cells.Add(c);
                List<Thing> things = c.GetThingList(map);
                for (int i = 0; i < things.Count; i++)
                {
                    if (!(things[i] is Building b) || b.Destroyed) continue;
                    if (!uniqueFixtures.Add(b)) continue;
                    cr.Fixtures.Add(b);
                    if (b is Building_Bed bed)
                        cr.Beds.Add(bed);
                }
            }

            if (cr.Cells.Count == 0) return null;

            bool hasPrisonBed = false;
            bool hasMedicalBed = false;
            int regularBeds = 0;
            bool hasVitals = false;
            bool hasStoveOrButcher = false;
            bool hasCampfire = false;
            bool hasCoolerBelow10 = false;
            bool hasResearch = false;
            bool hasWorkTable = false;
            bool hasPowerGenOrBattery = false;
            bool hasHydroponics = false;
            bool hasStorage = false;
            bool hasMortarShells = false;
            bool hasTable = false;
            bool hasRec = false;
            bool hasBathroomFixture = false;

            for (int i = 0; i < cr.Fixtures.Count; i++)
            {
                Building b = cr.Fixtures[i];
                string defName = b.def.defName;

                if (b is Building_Bed bed)
                {
                    if (bed.ForPrisoners) hasPrisonBed = true;
                    else if (bed.Medical) hasMedicalBed = true;
                    else regularBeds++;
                    continue;
                }

                if (defName == "VitalsMonitor") { hasVitals = true; continue; }
                if (defName == "ElectricStove" || defName == "FueledStove" || defName == "TableButcher")
                {
                    hasStoveOrButcher = true;
                    continue;
                }
                if (defName == "Campfire") { hasCampfire = true; continue; }
                if (defName == "ToiletStuff" || defName == "ToiletAdvStuff" || defName == "PitLatrine"
                    || defName == "ShowerSimple" || defName == "ShowerStuff" || defName == "ShowerAdvStuff"
                    || defName == "BasinStuff")
                {
                    hasBathroomFixture = true;
                    continue;
                }

                CompTempControl tc = b.TryGetComp<CompTempControl>();
                if (tc != null && tc.TargetTemperature < 10f)
                    hasCoolerBelow10 = true;

                if (b is Building_ResearchBench || defName == "MultiAnalyzer")
                    hasResearch = true;
                else if (b is Building_WorkTable)
                    hasWorkTable = true;

                if (b.TryGetComp<CompPowerPlant>() != null || b is Building_Battery)
                    hasPowerGenOrBattery = true;

                if (b is Building_PlantGrower || defName == "SunLamp" || defName == "SolarWeb-Stratum-SunLamp_Hanging" || defName == "NewHydroponicsBasin" || defName == "ClutterAlloyHydroponicsBasinVS")
                    hasHydroponics = true;

                if (b is Building_Storage)
                {
                    hasStorage = true;
                    if (defName == "ShelfSmall")
                        hasMortarShells = true;
                }

                if (b.def.building != null)
                {
                    if (b.def.building.isSittable == false && defName.IndexOf("Table", StringComparison.OrdinalIgnoreCase) >= 0 && !(b is Building_WorkTable))
                        hasTable = true;
                    if (b.def.building.joyKind != null)
                        hasRec = true;
                }
            }

            // Also check adjacent wall-mounted coolers (since coolers sit in walls)
            if (!hasCoolerBelow10)
            {
                foreach (IntVec3 c in cr.Cells)
                {
                    for (int d = 0; d < 4; d++)
                    {
                        IntVec3 n = c + GenAdj.CardinalDirections[d];
                        if (!n.InBounds(map)) continue;
                        Building ed = n.GetEdifice(map);
                        if (ed == null || ed.Faction != faction) continue;
                        CompTempControl tc = ed.TryGetComp<CompTempControl>();
                        if (tc != null && tc.TargetTemperature < 10f && (n + ed.Rotation.FacingCell == c || n - ed.Rotation.FacingCell == c))
                        {
                            hasCoolerBelow10 = true;
                            break;
                        }
                    }
                    if (hasCoolerBelow10) break;
                }
            }

            // Check for mortar shells inside 1x1 magazine room
            if (cr.Cells.Count == 1)
            {
                List<Thing> things = cr.Cells[0].GetThingList(map);
                for (int i = 0; i < things.Count; i++)
                {
                    if (things[i].def.defName.StartsWith("Shell_", StringComparison.OrdinalIgnoreCase)
                        || things[i].def.defName.StartsWith("Ammo_", StringComparison.OrdinalIgnoreCase))
                    {
                        hasMortarShells = true;
                        break;
                    }
                }
            }

            if (cr.Cells.Count == 1 && hasMortarShells) cr.Role = HskRoomRole.MortarMagazine;
            else if (hasPrisonBed || room.IsPrisonCell) cr.Role = HskRoomRole.Prison;
            else if (hasMedicalBed || hasVitals) cr.Role = HskRoomRole.Medbay;
            else if (hasBathroomFixture) cr.Role = HskRoomRole.Bathroom;
            else if (hasCoolerBelow10) cr.Role = HskRoomRole.Freezer;
            else if (hasStoveOrButcher || (hasCampfire && regularBeds == 0 && !hasWorkTable)) cr.Role = HskRoomRole.Kitchen;
            else if (hasHydroponics) cr.Role = HskRoomRole.Hydroponics;
            else if (hasResearch) cr.Role = HskRoomRole.Lab;
            else if (regularBeds == 1) cr.Role = HskRoomRole.Bedroom;
            else if (regularBeds >= 2) cr.Role = HskRoomRole.Barracks;
            else if (hasWorkTable) cr.Role = HskRoomRole.Workshop;
            else if (hasTable) cr.Role = HskRoomRole.Dining;
            else if (hasRec) cr.Role = HskRoomRole.Rec;
            else if (hasPowerGenOrBattery && !hasStorage) cr.Role = HskRoomRole.Power;
            else if (hasStorage) cr.Role = HskRoomRole.Storage;
            else cr.Role = HskRoomRole.Corridor;

            return cr;
        }
    }
}
