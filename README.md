# Realistic Bases — Hardcore-SK + Combat Extended Edition

A RimWorld 1.7 mod that generates terrain-aware, functioning hostile settlements: procedural layouts,
defended garrisons with finite supplies, physical trade stock, and tech-appropriate fortifications.
The generator is on by default and can be turned off in the mod settings; it changes newly generated
ordinary hostile settlements and supported quest sites only.

This repository (`mmortall/realistic-bases-hsk`, branch `main`) is a **single unified mod** combining
upstream [Realistic Bases](https://github.com/RimWorld-mods-patches/realistic-bases) with built-in
**Hardcore-SK (HSK) + Combat Extended (CE)** integration:
- Tech-tiered defense pools (`Neolithic` → `Medieval` → `Industrial` → `Spacer` → `Ultra`) with CE/HSK
  embrasures, turrets, artillery, barbed wire, and sealed pillbox bunkers with rear access doors.
- Underground water piping and sprinklers for `Industrial+` settlement farms.
- Garrison defenders equipped in faction- and tech-appropriate military gear, actively holding fortified
  positions during combat.
- Full mountain-carved and open-ground base layouts across all tech tiers.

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

## Install

Clone or download this repository into RimWorld's `Mods` folder so that the path is
`Mods/realistic-bases-hsk/About/About.xml` (precompiled `Assemblies/RealisticBases.dll` is included on
`main`). Requires [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=2009463077) loaded
before Realistic Bases; for HSK + CE features, load after Core SK / Combat Extended.

Upstream status (2026-11-07): P0–P5 and P5B are complete for their scoped contracts, P5A is merged, and
P6–P8 are planned; see the [progress tracker](docs/progress.md) and
[Multiplayer audit](docs/multiplayer-audit.md).

## Development

### Prerequisites

- RimWorld 1.7 on **Windows**, **Linux**, or **macOS** (with [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=2009463077), and optionally Hardcore-SK + Combat Extended for HSK features).
- [.NET SDK](https://dotnet.microsoft.com/download) (or [Docker Desktop](https://www.docker.com/products/docker-desktop/) with `mcr.microsoft.com/dotnet/sdk:10.0` if you prefer containerized builds).
- `git` (and Python 3.9+ if using the upstream live-test scripts).

### Build and unit tests

```powershell
dotnet build RealisticBases.sln -c Release
dotnet run --project Source/RealisticBases.PlannerTests/RealisticBases.PlannerTests.csproj -c Release
dotnet run --project Source/RealisticBases.LayoutTests/RealisticBases.LayoutTests.csproj -c Release -- --only P4D
```

The build writes `Assemblies/RealisticBases.dll`. The layout suite takes several minutes in full; while
iterating, select tests with `-- --only <name>`.

If you prefer building inside Docker (without a local .NET SDK):

```sh
docker run --rm -v "$PWD":/mod -w /mod mcr.microsoft.com/dotnet/sdk:10.0 \
  dotnet build RealisticBases.sln -c Release
```

### Live testing

Copy or symlink this repository into RimWorld's `Mods/` folder and load it after **Harmony** (and after
**Core SK / Combat Extended** for HSK + CE integration). In-game dev-mode debug actions can generate test
settlements directly on flat or mountainous tiles across all tech levels.

For the automated RIMAPI live-test harness from upstream (macOS Steam layout + `.shared/rimworld-dev-skills`),
see [.rimworld-dev.md](.rimworld-dev.md).

## Documentation

- [High-level design and feasibility](docs/design-feasibility.md)
- [Implementation plan and acceptance criteria](docs/implementation-plan.md)
- [Progress tracker](docs/progress.md)
- [Research notes and source references](docs/research-notes.md)
- [MVP supply horizon, trade stock and deferred sustainability](docs/supply-and-mvp-scope.md)
- [Multiplayer audit](docs/multiplayer-audit.md)
- Findings: [P0](docs/p0-findings.md), [P1](docs/p1-findings.md), [P2](docs/p2-findings.md),
  [P3](docs/p3-findings.md), [P4](docs/p4-findings.md), [P4D](docs/p4d-findings.md),
  [P5](docs/p5-findings.md)

## License

Licensed under the [Apache License 2.0](LICENSE). Forks, addons that depend on the mod and
redistribution in modpacks are allowed under its terms.
