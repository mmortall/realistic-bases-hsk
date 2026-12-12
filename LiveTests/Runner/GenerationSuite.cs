using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LiveTests.Runner;

/// <summary>
/// Realistic Bases in one game: it generates hostile settlements through the mod's own generation path and checks what
/// the game holds afterwards. Any error the mod logs, such as a rejected plan or a failed spawn, fails the run through
/// the log check.
/// </summary>
internal sealed class GenerationSuite(Peer game, CancellationToken token) : SuiteBase([game], token)
{
    public static readonly ModRequirement RealisticBases = new("romangr.realisticbases", "Realistic Bases",
        "https://github.com/RimWorld-mods-patches/realistic-bases");

    public static readonly SuiteDefinition Definition = new("generation",
        "Generates hostile settlements in one game and checks the layout, residents and the mod's map state",
        [RealisticBases], SuiteDefinition.SingleGame, (peers, ct) => new GenerationSuite(peers[0], ct));

    /// <summary>Map generation of a 160x160 settlement map, with planning, takes 10 to 60 seconds.</summary>
    private const int GenerationSeconds = 300;

    private List<CaseResult>? cases;

    public override List<CaseResult> Cases => cases ??=
    [
        new("RBG01", "A flat settlement generates with our generator, residents and buildings"),
        .. Stages.Select(s => new CaseResult(s.Id, $"A {s.Stage} settlement plans at its stage, with no weapon above {s.MaxWeaponTech}")),
        new("RBG06", "A visited settlement keeps its residents and things across a save and load, and its garrison reloads"),
        new("RBG07", "A settlement left and reopened gets back its archived residents and assets, after its faction built another"),
        new("RBG08", "A raid at a settlement raises the garrison's alarm and assigns its duties"),
        new("RBG09", "A registered sizing provider sets a settlement's residents, and the post-spawn hook sees the settlement"),
        new("RBG10", "Archived residents are held from reuse for 15 days, then may move, and a reopen restores the rest"),
    ];

    /// <summary>
    /// Tech stages planned once each instead of the faction's, and the highest weapon tech level their residents may
    /// carry. A Neolithic settlement also has no turret.
    /// </summary>
    private static readonly (string Id, string Stage, string MaxWeaponTech)[] Stages =
    [
        ("RBG02", "Neolithic", "Neolithic"),
        ("RBG03", "Medieval", "Medieval"),
        ("RBG04", "IndustrialLate", "Industrial"),
        ("RBG05", "Spacer", "Spacer"),
    ];

    // Verse.TechLevel, in order.
    private static readonly string[] TechLevels = ["Undefined", "Animal", "Neolithic", "Medieval", "Industrial", "Spacer", "Ultra", "Archotech"];

    public override async Task RunAsync()
    {
        await Step("RBG01", async () => (await Generate("flat", "Flat")).Result);
        foreach (var (id, stage, maxWeaponTech) in Stages)
            await Step(id, () => GenerateAtStage(stage, maxWeaponTech));
        await Step("RBG06", SaveLoad);
        await Step("RBG07", LeaveAndReopen);
        await Step("RBG08", Raid);
        await Step("RBG09", Providers);
        await Step("RBG10", HoldAndRelease);
    }

    /// <summary>
    /// A settlement's archived residents: vanilla may not reuse them until 15 days after the archive, then may, except
    /// the last one. Two more settlements of the faction are generated after the hold; whether they take any of them is
    /// vanilla's chance, so the case requires only that each move is recorded (Generate checks that no settlement takes a
    /// held resident) and that reopening the settlement restores exactly the residents still archived.
    /// </summary>
    private async Task<JsonNode> HoldAndRelease()
    {
        await game.InvokeAsync("pause", ct);
        var (first, _) = await Generate("flat", "Flat");
        var map = (int)first["map"]!;
        var settlement = first["settlement"]!.ToString();
        await game.InvokeAsync("resume", ct);
        await Until(() => Task.FromResult(FindLogEvent("MAP_REMOVED", map) != null), 60,
            $"The game did not remove map {map} within 60 seconds");
        await game.InvokeAsync("pause", ct);

        var held = await Redress(settlement);
        if (held.Any(p => p.Value is "True"))
            throw new CaseFailure($"Within the hold, vanilla may reuse residents {string.Join(",", held.Where(p => p.Value == "True").Select(p => p.Key))} "
                + $"of settlement {settlement}");
        await game.RequestAsync("rb advance", "rb_advanced", new JsonObject { ["days"] = 16 }, ct);
        var released = await Redress(settlement);
        var alive = released.Where(p => p.Value != "absent").ToList();
        if (alive.Count > 1 && alive.All(p => p.Value != "True"))
            throw new CaseFailure($"16 days after the archive, vanilla may still reuse none of settlement {settlement}'s residents");
        if (alive.Count == 1 && alive[0].Value == "True")
            throw new CaseFailure($"Settlement {settlement}'s last archived resident {alive[0].Key} is released");

        // Generate fails if either takes a resident without the move being recorded.
        var others = new JsonArray();
        for (var i = 0; i < 2; i++)
            others.Add((await Generate("flat", "Flat")).Result["settlement"]!.DeepClone());
        var moved = LogEvents("P5_RESIDENT_MOVED").Select(e => e.Facts).Where(f => f.GetValueOrDefault("settlement") == settlement)
            .Select(f => int.Parse(f["pawn"])).ToHashSet();
        var expected = Ids(string.Join(",", released.Keys)).Except(moved).ToHashSet();

        var reopened = await game.RequestAsync("rb reopen", "rb_reopened",
            new JsonObject { ["settlement"] = first["settlement"]!.DeepClone(), ["size"] = first["size"]!.DeepClone() }, ct,
            GenerationSeconds);
        var restore = LogEvent("P5_RESIDENT_RESTORE", (int)reopened["map"]!);
        var restored = Ids(restore["restored"]);
        if (!restored.SetEquals(expected))
            throw new CaseFailure($"Settlement {settlement} restored {restore["restored"]} (fates {restore.GetValueOrDefault("fates")}), "
                + $"not its archive less the moved {string.Join(",", moved.Order())}: {string.Join(",", expected.Order())}");
        return new JsonObject
        {
            ["settlement"] = settlement,
            ["held"] = new JsonObject(held.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))),
            ["released"] = new JsonObject(released.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))),
            ["other_settlements"] = others,
            ["moved"] = new JsonArray(moved.Order().Select(m => (JsonNode)m).ToArray()),
            ["restored"] = restore["restored"],
        };
    }

    /// <summary>Whether vanilla may reuse each archived resident of the settlement, as "True", "False" or "absent".</summary>
    private async Task<Dictionary<string, string>> Redress(string settlement)
    {
        var result = await game.RequestAsync("rb redress", "rb_redress", new JsonObject { ["settlement"] = int.Parse(settlement) }, ct);
        return result["candidates"]!.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.True => "True",
            System.Text.Json.JsonValueKind.False => "False",
            _ => p.Value!.ToString(),
        });
    }

    /// <summary>
    /// Another mod's providers through Realistic Bases' API: the test mod's sizing provider asks for the population's
    /// minimum of 4 residents, and its post-spawn hook reports the settlement it was called for.
    /// </summary>
    private async Task<JsonNode> Providers()
    {
        const int residents = 4;
        var (result, plan) = await Generate("flat", "Flat", providers: residents);
        var map = result["map"];
        if (plan.GetValueOrDefault("residents") != residents.ToString())
            throw new CaseFailure($"Map {map} was planned for {plan.GetValueOrDefault("residents")} residents, not the provider's {residents}");
        if ((int?)result["residents"] != residents)
            throw new CaseFailure($"Map {map} has {result["residents"]} residents, not the provider's {residents}");
        if (result["post_spawn_hook"] is not JsonObject hook)
            throw new CaseFailure($"The post-spawn hook was not called for map {map}");
        if ((int?)hook["map"] != (int?)map || (int?)hook["settlement"] != (int?)result["settlement"] || (bool?)hook["procedural"] != true)
            throw new CaseFailure($"The post-spawn hook saw {hook.ToJsonString()}, not map {map} of settlement {result["settlement"]} "
                + "with the procedural layout");
        return result;
    }

    /// <summary>
    /// Raiders of a faction hostile to the settlement arrive at the edge nearest it. The map is kept with no colonist on
    /// it: a visiting colonist is itself a threat, and the garrison fires at it first. The garrison leaves standby
    /// (ALARM) and assigns duties under threat.
    /// </summary>
    private async Task<JsonNode> Raid()
    {
        await game.InvokeAsync("pause", ct);
        var (generated, _) = await Generate("flat", "Flat", keep: true);
        var map = (int)generated["map"]!;
        var raid = await game.RequestAsync("rb raid", "rb_raided", new JsonObject { ["map"] = map, ["points"] = 300 }, ct);
        await game.InvokeAsync("resume", ct);
        try
        {
            await Until(() => Task.FromResult(FindLogEvent("ALARM", map) != null), 180,
                $"The garrison of map {map} raised no ALARM within 180 seconds of the raid");
            await Until(() => Task.FromResult(FindLogEvent("DUTIES", map)?.GetValueOrDefault("threat") == "True"), 30,
                $"The garrison of map {map} assigned no duties under threat");
        }
        finally
        {
            await game.InvokeAsync("pause", ct);
        }
        var duties = LogEvent("DUTIES", map);
        var threat = LogEvents("THREAT_STATE").Select(e => e.Facts).Where(f => f.GetValueOrDefault("map") == map.ToString())
            .Select(f => $"{f.GetValueOrDefault("from")}->{f.GetValueOrDefault("to")} ({f.GetValueOrDefault("trigger")})").ToList();
        return new JsonObject
        {
            ["map"] = map, ["raid"] = raid.DeepClone(),
            ["threat_states"] = new JsonArray(threat.Select(t => (JsonNode)t).ToArray()),
            ["duties"] = new JsonObject(duties.Where(p => p.Key is "state" or "sector" or "threat" or "breached" or "assignments")
                .Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))),
        };
    }

    /// <summary>
    /// A settlement whose map the game removes, as when a caravan leaves, is archived; another settlement of the same
    /// faction is generated meanwhile, as a player visits several; reopening the first restores what was archived.
    /// </summary>
    private async Task<JsonNode> LeaveAndReopen()
    {
        await game.InvokeAsync("pause", ct);
        var (first, _) = await Generate("flat", "Flat");
        var map = (int)first["map"]!;
        // With no colonist on it, the game removes the map on the next tick, and the mod archives the settlement.
        await game.InvokeAsync("resume", ct);
        await Until(() => Task.FromResult(FindLogEvent("MAP_REMOVED", map) != null), 60,
            $"The game did not remove map {map} within 60 seconds");
        await game.InvokeAsync("pause", ct);
        var archived = Ids(LogEvent("P5_RESIDENT_ARCHIVE", map)["residents"]);
        var assets = LogEvent("P5_ASSET_ARCHIVE", map)["assets"];

        // Generate fails if this settlement takes a resident the first one's archive holds.
        var (second, _) = await Generate("flat", "Flat");

        var reopened = await game.RequestAsync("rb reopen", "rb_reopened",
            new JsonObject { ["settlement"] = first["settlement"]!.DeepClone(), ["size"] = first["size"]!.DeepClone() }, ct,
            GenerationSeconds);
        var reopenedMap = (int)reopened["map"]!;
        var restore = LogEvent("P5_RESIDENT_RESTORE", reopenedMap);
        var restored = Ids(restore["restored"]);
        if (!restored.SetEquals(archived))
            throw new CaseFailure($"Settlement {first["settlement"]} restored residents {restore["restored"]} "
                + $"(fates {restore.GetValueOrDefault("fates")}), not the archived {string.Join(",", archived.Order())}");
        var applied = LogEvent("P5_ASSET_RESTORE", reopenedMap)["applied"];
        if (applied != $"{assets}/{assets}")
            throw new CaseFailure($"Settlement {first["settlement"]} restored {applied} assets, not all {assets} archived");
        return new JsonObject
        {
            ["settlement"] = first["settlement"]!.DeepClone(), ["archived_map"] = map, ["reopened_map"] = reopenedMap,
            ["residents"] = restore["restored"], ["assets"] = applied, ["other_settlement"] = second["settlement"]!.DeepClone(),
        };
    }

    /// <summary>
    /// Residents a settlement's archive holds, by thing ID, with the settlement: archived when the game removed its map,
    /// and neither restored nor moved to another settlement since. The mod holds them for 15 days (P5ResidentHold); a
    /// suite's run spans far less game time, so every one of them is still held.
    /// </summary>
    private Dictionary<int, string> HeldInArchives()
    {
        var held = new Dictionary<int, string>();
        foreach (var (name, facts) in LogEvents("P5_RESIDENT_ARCHIVE", "P5_RESIDENT_RESTORE", "P5_RESIDENT_MOVED"))
        {
            var settlement = facts.GetValueOrDefault("settlement") ?? "?";
            if (name == "P5_RESIDENT_MOVED")
            {
                held.Remove(int.Parse(facts["pawn"]));
                continue;
            }
            foreach (var id in held.Where(p => p.Value == settlement).Select(p => p.Key).ToList())
                held.Remove(id);
            if (name == "P5_RESIDENT_ARCHIVE")
                foreach (var id in Ids(facts.GetValueOrDefault("residents") ?? ""))
                    held[id] = settlement;
        }
        return held;
    }

    private List<(string Name, Dictionary<string, string> Facts)> LogEvents(params string[] names) => RbLog.Events(game, names);

    private static HashSet<int> Ids(string list) =>
        list.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet();

    /// <summary>
    /// A save and load of the game with a settlement a colonist visits, so its map stays: the maps of the earlier cases
    /// have no colonist on them, and the game removes them a tick after they are generated. Paused first, so the
    /// visitor and the garrison do not fight before the save.
    /// </summary>
    private async Task<JsonNode> SaveLoad()
    {
        await game.InvokeAsync("pause", ct);
        var (generated, _) = await Generate("flat", "Flat", visit: true);
        var visited = ((int?)generated["map"])!.Value.ToString();
        var loaded = await SaveLoadAsync(game, new JsonObject { ["rb_settlements"] = true });
        var maps = loaded["before"]!["rb_settlements"]!.AsObject().Select(p => p.Key).ToList();
        if (!maps.Contains(visited))
            throw new CaseFailure($"The visited settlement's map {visited} was gone before the save; maps: {string.Join(", ", maps)}");
        // The garrison logs it while the save loads.
        foreach (var map in maps)
            LogEvent("CONTROLLER_RELOADED", int.Parse(map));
        return new JsonObject { ["maps"] = new JsonArray(maps.Select(m => (JsonNode)m).ToArray()) };
    }

    private async Task<JsonNode> GenerateAtStage(string stage, string maxWeaponTech)
    {
        var (result, plan) = await Generate("flat", "Flat", stage);
        var map = result["map"];
        if (plan.GetValueOrDefault("stage") != stage || plan.GetValueOrDefault("stageMode") != "debug-once")
            throw new CaseFailure($"Map {map} was planned at stage {plan.GetValueOrDefault("stage")} " +
                $"({plan.GetValueOrDefault("stageMode")}), not {stage} (debug-once)");
        if ((string?)result["max_weapon_tech"] is { } carried && Array.IndexOf(TechLevels, carried) > Array.IndexOf(TechLevels, maxWeaponTech))
            throw new CaseFailure($"Map {map}: a {stage} resident carries a {carried} weapon; weapons: {result["weapons"]?.ToJsonString()}");
        if (stage == "Neolithic" && plan.GetValueOrDefault("turret") != "none")
            throw new CaseFailure($"Map {map}: the Neolithic settlement has turret {plan.GetValueOrDefault("turret")}");
        result["plan"] = new JsonObject(plan.Where(p => p.Key is "stage" or "stageMode" or "residents" or "turret" or "success")
            .Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value)));
        return result;
    }

    private async Task<(JsonObject Result, Dictionary<string, string> Plan)> Generate(string terrain, string hilliness,
        string? stage = null, bool visit = false, bool keep = false, int? providers = null)
    {
        var request = new JsonObject { ["terrain"] = terrain, ["visit"] = visit, ["keep"] = keep };
        if (providers is { } residents)
        {
            request["providers"] = true;
            request["residents"] = residents;
        }
        if (stage != null) request["stage"] = stage;
        var result = await game.RequestAsync("rb generate", "rb_generated", request, ct, GenerationSeconds);
        var map = (int?)result["map"];
        if ((bool?)result["ours"] != true)
            throw new CaseFailure($"Map {map} used generator {result["generator"]}, not Realistic Bases'");
        if ((bool?)result["map_state_active"] != true)
            throw new CaseFailure($"Map {map}: the mod's map state is not active, so no settlement was spawned");
        if ((string?)result["hilliness"] != hilliness)
            throw new CaseFailure($"Map {map} is on a {result["hilliness"]} tile, not {hilliness}");
        if ((int?)result["residents"] is not > 0)
            throw new CaseFailure($"Map {map} has no residents of {result["faction"]}");
        if ((int?)result["buildings"] is not > 0)
            throw new CaseFailure($"Map {map} has no buildings of {result["faction"]}");
        // Every fallback to vanilla's settlement logs an error first, which fails the run through the log check.
        var validate = LogEvent("FINAL_VALIDATE", map);
        foreach (var fact in new[] { "terrainUnchangedAfterSettlement", "noTrapsOrIEDs", "edgeReachablePassDoors" })
            if (!validate.TryGetValue(fact, out var value) || value != "True")
                throw new CaseFailure($"Map {map}: FINAL_VALIDATE has {fact}={value ?? "nothing"}");
        result["final_validate"] = new JsonObject(validate.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value)));
        // Vanilla's rock chunk step leaves rubble under chunks on every map, which a load removes; anything else the
        // first load would remove, the mod placed where vanilla does not keep it.
        var wiped = result["wiped_on_load"]!.AsObject().Where(p => !p.Key.StartsWith("Filth_", StringComparison.Ordinal)).ToList();
        if (wiped.Count > 0)
            throw new CaseFailure($"Map {map}: the first load would remove " + string.Join(", ", wiped.Select(p => $"{p.Value} {p.Key}")));
        var held = HeldInArchives();
        var taken = result["resident_ids"]!.AsArray().Select(n => (int)n!).Where(held.ContainsKey).ToList();
        if (taken.Count > 0)
            throw new CaseFailure($"Settlement {result["settlement"]} of {result["faction"]} took residents other settlements "
                + "still hold in their archives, which would be missing when those are reopened: "
                + string.Join(", ", taken.Select(id => $"{id} (settlement {held[id]})")));
        var plan = LogEvent("PROCEDURAL_PLAN", map);
        if (plan.GetValueOrDefault("success") != "True")
            throw new CaseFailure($"Map {map}: PROCEDURAL_PLAN has success={plan.GetValueOrDefault("success")}");
        return (result, plan);
    }

    private Dictionary<string, string> LogEvent(string name, int? map) => RbLog.Event(game, name, map);

    private Dictionary<string, string>? FindLogEvent(string name, int? map) => RbLog.Find(game, name, map);
}
