namespace LiveTests.Runner;

// Realistic Bases' suites. Without --suite the runner runs the first.
internal static partial class Suites
{
    static partial void RegisterCasePack(List<SuiteDefinition> suites) => suites.AddRange(
    [
        GenerationSuite.Definition,
        MultiplayerSettlementSuite.Definition,
    ]);
}
