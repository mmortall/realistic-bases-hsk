# Realistic Bases (HSK 1.7 + Combat Extended)

A RimWorld 1.7 mod that replaces generic enemy faction outposts with terrain-aware, functioning
settlements — complete with procedural room layouts, enclosed embrasure bunkers, Combat Extended
ammunition and turrets, irrigated farms, finite supplies, and garrisons that actively defend from
their fortifications.

This repository is a **single unified mod** combining upstream
[Realistic Bases](https://github.com/RimWorld-mods-patches/realistic-bases) with native
**Hardcore-SK (HSK) + Combat Extended (CE)** integration.

## Features

- **All 5 tech tiers** (`Neolithic` → `Medieval` → `Industrial` → `Spacer` → `Ultra`) with distinct
  architecture, materials, doors, flooring, and defense pools.
- **Mountain & open-ground layouts** — settlements carve into natural rock with sealed perimeters or
  build full fortified compounds on flat terrain.
- **Enclosed embrasure bunkers & fortifications** — pillboxes with rear access doors, barbed wire,
  sandbags, traps, turrets, mortars, missile systems, and manned Medieval siege weapons.
- **Combat Extended & Hardcore-SK integration** — tech-appropriate CE turrets, loaded ammo racks,
  powered grids, and garrison defenders equipped in faction-appropriate military gear who actively
  hold defensive positions during raids.
- **Irrigated farms (Industrial+)** — plowed `SoilTilled` fields with sprinklers fed by hidden
  underground water pipes (`waterPipeHidden`).
- **Finite supplies & physical trade stock** — real storerooms, kitchens, hospitals, and armories;
  can be toggled on or off in Mod Settings (affects newly generated settlements and supported quest
  sites only).

## Showcase

### Live Combat & Fortifications

| Ultra — Defenders Holding Sealed Embrasure Bunkers | Industrial — Pillbox & Perimeter Defense |
| :---: | :---: |
| ![Ultra bunker combat](docs/showcase/combat_ultra_bunker.jpg) | ![Industrial pillbox defense](docs/showcase/combat_industrial_mortar.jpg) |

| Industrial — Turrets, Barbed Wire & Active Firefight | Ultra — Irrigated Farm (Underground Pipes) & Sealed Bunker |
| :---: | :---: |
| ![Industrial turrets combat](docs/showcase/combat_industrial_turrets.jpg) | ![Ultra irrigated farm and sealed bunker](docs/showcase/farm_ultra_irrigated.jpg) |

### Mountain Bases (Full Top-Down Layouts)

| Ultra | Spacer |
| :---: | :---: |
| ![Mountain Ultra base](docs/showcase/mountain_ultra.jpg) | ![Mountain Spacer base](docs/showcase/mountain_spacer.jpg) |

| Industrial | Medieval |
| :---: | :---: |
| ![Mountain Industrial base](docs/showcase/mountain_industrial.jpg) | ![Mountain Medieval base](docs/showcase/mountain_medieval.jpg) |

| Neolithic |
| :---: |
| ![Mountain Neolithic base](docs/showcase/mountain_neolithic.jpg) |

### Flat / Open-Ground Bases (Full Top-Down Layouts)

| Ultra | Spacer |
| :---: | :---: |
| ![Flat Ultra base](docs/showcase/flat_ultra.jpg) | ![Flat Spacer base](docs/showcase/flat_spacer.jpg) |

| Industrial | Medieval |
| :---: | :---: |
| ![Flat Industrial base](docs/showcase/flat_industrial.jpg) | ![Flat Medieval base](docs/showcase/flat_medieval.jpg) |

## Installation

1. Clone or download this repository into RimWorld's `Mods` folder so that the path is:
   `Mods/realistic-bases-hsk/About/About.xml`
   *(Precompiled `Assemblies/RealisticBases.dll` is included on `main` — no build step needed to play.)*
2. Set the load order in RimWorld:
   1. [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=2009463077)
   2. Core / DLCs
   3. Combat Extended
   4. Core SK (Hardcore-SK)
   5. **Realistic Bases (HSK 1.7)**

## Building from Source

Requires [.NET SDK](https://dotnet.microsoft.com/download) (works on Windows, Linux, and macOS):

```powershell
dotnet build RealisticBases.sln -c Release
dotnet run --project Source/RealisticBases.PlannerTests/RealisticBases.PlannerTests.csproj -c Release
dotnet run --project Source/RealisticBases.LayoutTests/RealisticBases.LayoutTests.csproj -c Release -- --only P4D
```

The build outputs directly to `Assemblies/RealisticBases.dll`.

## Credits & License

- Based on [Realistic Bases](https://github.com/RimWorld-mods-patches/realistic-bases) by `roman_gr`.
- Adapted and extended for RimWorld 1.7 + Hardcore-SK + Combat Extended.
- Licensed under the [Apache License 2.0](LICENSE). Forks, addons, and redistribution in modpacks are
  allowed under its terms.

## Public API

Other mods integrate only through the public types of the `RealisticBases.Api` namespace
([`Source/RealisticBases/Api/`](Source/RealisticBases/Api/)):

- `RealisticBasesApi.Register…`/`Unregister…` for sizing, defense, ammunition, research, nutrition and
  weapon-downgrade providers, and post-spawn hooks. The interfaces, their `Priority` ordering, and the
  context and result types they use are part of the API.
- `DefensePoolDef`: XML turret and mortar pools by tech level and faction.

Public types outside that namespace are internal to the mod and can change in any release. A breaking API
change bumps the minor version below 1.0 and the major version from 1.0 on.

## License

Licensed under the [Apache License 2.0](LICENSE). Copyright 2026 Alexey Nikitin and Roman Golovin; portions
copyright 2026 Sergii Taraban (see [NOTICE](NOTICE)). Forks, addons that depend on the mod and
redistribution in modpacks are allowed under its terms; redistributions keep the NOTICE.
