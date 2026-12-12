using System.Collections.Generic;
using RealisticBases.Api;

namespace LiveTests;

// A sizing provider and a post-spawn hook registered with Realistic Bases' API, as another mod registers its own. They
// act only for a generation that rb generate arms, so every other case plans with the built-in sizing.
public static partial class Actions
{
    /// <summary>Residents the sizing provider asks for, while armed.</summary>
    internal static int? ArmedResidents;

    /// <summary>What the post-spawn hook saw while armed, or null.</summary>
    internal static Dictionary<string, object> HookSaw;

    private static bool providersArmed;

    private sealed class TestSizingProvider : ISettlementSizingProvider
    {
        public int Priority => 100;

        public SettlementSizingOverride GetSizing(SettlementSizingContext context) =>
            providersArmed && ArmedResidents is { } residents ? new SettlementSizingOverride { Residents = residents } : null;
    }

    private sealed class TestPostSpawnHook : ISettlementPostSpawnHook
    {
        public int Priority => 100;

        public void OnSettlementGenerated(SettlementPostSpawnContext context)
        {
            if (!providersArmed) return;
            HookSaw = new Dictionary<string, object>
            {
                ["map"] = context.Map?.uniqueID ?? -1,
                ["settlement"] = context.Settlement?.ID ?? -1,
                ["tech_level"] = context.TechLevel.ToString(),
                ["procedural"] = context.UsedProceduralLayout,
            };
        }
    }

    private static void RegisterProviders()
    {
        RealisticBasesApi.RegisterSizingProvider(new TestSizingProvider());
        RealisticBasesApi.RegisterPostSpawnHook(new TestPostSpawnHook());
    }

    /// <summary>Arms the providers for one generation; <see cref="DisarmProviders"/> ends it.</summary>
    private static void ArmProviders(int? residents)
    {
        providersArmed = true;
        ArmedResidents = residents;
        HookSaw = null;
    }

    private static void DisarmProviders()
    {
        providersArmed = false;
        ArmedResidents = null;
    }
}
