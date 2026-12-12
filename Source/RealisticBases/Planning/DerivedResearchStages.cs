using System;
using System.Collections.Generic;
using System.Linq;
using RealisticBases.Api;

namespace RealisticBases.Planning
{
    public static class DerivedResearchStages
    {
        // Derives the stage that first has each research project from its tech level: Neolithic and below
        // -> Neolithic, Medieval -> Medieval, Industrial split into three by prerequisite depth,
        // Spacer and above -> Spacer. A project's prerequisites never come later than the project itself.
        // The fixed vanilla table stays; this adds to it, which lets modded research trees (for example
        // Hardcore SK) unlock their own furniture, lamps and benches.
        public static IReadOnlyDictionary<string, SettlementTechStageLevel> Derive(IEnumerable<CatalogResearch> projects)
        {
            Dictionary<string, CatalogResearch> byName = new Dictionary<string, CatalogResearch>(StringComparer.Ordinal);
            foreach (CatalogResearch project in projects ?? Enumerable.Empty<CatalogResearch>())
                if (project != null) byName[project.DefName] = project;
            Dictionary<string, int> depth = new Dictionary<string, int>(StringComparer.Ordinal);
            Func<string, int, int> depthOf = null;
            depthOf = (name, guard) =>
            {
                int cached;
                if (depth.TryGetValue(name, out cached)) return cached;
                CatalogResearch project;
                if (guard > 64 || !byName.TryGetValue(name, out project)) return 0;
                int value = project.Prerequisites.Count == 0 ? 0 : 1 + project.Prerequisites.Max(p => depthOf(p, guard + 1));
                depth[name] = value;
                return value;
            };
            List<string> industrial = byName.Values.Where(r => r.TechLevel == TechTier.Industrial)
                .OrderBy(r => depthOf(r.DefName, 0)).ThenBy(r => r.DefName, StringComparer.Ordinal).Select(r => r.DefName).ToList();
            Dictionary<string, SettlementTechStageLevel> stages = new Dictionary<string, SettlementTechStageLevel>(StringComparer.Ordinal);
            for (int i = 0; i < industrial.Count; i++)
                stages[industrial[i]] = i * 3 < industrial.Count ? SettlementTechStageLevel.IndustrialEarly
                    : i * 3 < industrial.Count * 2 ? SettlementTechStageLevel.IndustrialMid : SettlementTechStageLevel.IndustrialLate;
            foreach (CatalogResearch project in byName.Values)
            {
                if (stages.ContainsKey(project.DefName)) continue;
                stages[project.DefName] = project.TechLevel >= TechTier.Spacer ? SettlementTechStageLevel.Spacer
                    : project.TechLevel == TechTier.Medieval ? SettlementTechStageLevel.Medieval : SettlementTechStageLevel.Neolithic;
            }
            // Prerequisites come no later than their dependents (repeat until stable; the cap guards cycles).
            for (int pass = 0; pass < 64; pass++)
            {
                bool changed = false;
                foreach (CatalogResearch project in byName.Values)
                    foreach (string prerequisite in project.Prerequisites)
                    {
                        SettlementTechStageLevel pre;
                        if (stages.TryGetValue(prerequisite, out pre) && pre > stages[project.DefName]) { stages[prerequisite] = stages[project.DefName]; changed = true; }
                    }
                if (!changed) break;
            }
            return stages;
        }
    }

    // Research provider backed by DerivedResearchStages: a project is done at every stage at or after
    // the one derived for it. Projects come lazily, so the provider can be registered before defs load.
    public sealed class DerivedResearchStageProvider : IStageResearchProvider
    {
        private readonly Lazy<IReadOnlyDictionary<string, SettlementTechStageLevel>> stages;

        public DerivedResearchStageProvider(Func<IEnumerable<CatalogResearch>> projects, int priority = 0)
        {
            if (projects == null) throw new ArgumentNullException(nameof(projects));
            stages = new Lazy<IReadOnlyDictionary<string, SettlementTechStageLevel>>(() => DerivedResearchStages.Derive(projects()));
            Priority = priority;
        }

        public int Priority { get; }

        // Unknown projects pass (null) so other providers can answer.
        public bool? IsResearchDone(ResearchStageContext context)
        {
            SettlementTechStageLevel first;
            if (context == null || !stages.Value.TryGetValue(context.ResearchDefName, out first)) return null;
            return first <= SettlementStageMap.ToPlanner(context.Stage);
        }
    }
}
