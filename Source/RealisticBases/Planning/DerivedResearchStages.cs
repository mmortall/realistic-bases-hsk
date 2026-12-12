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
            Dictionary<string, int> depth = PrerequisiteDepths(byName);
            List<string> industrial = byName.Values.Where(r => r.TechLevel == TechTier.Industrial)
                .OrderBy(r => depth[r.DefName]).ThenBy(r => r.DefName, StringComparer.Ordinal).Select(r => r.DefName).ToList();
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
            // Prerequisites come no later than their dependents. Stages only move earlier, so the loop
            // reaches a fixed point whatever the enumeration order, cycles included.
            for (bool changed = true; changed;)
            {
                changed = false;
                foreach (CatalogResearch project in byName.Values)
                    foreach (string prerequisite in project.Prerequisites)
                    {
                        SettlementTechStageLevel pre;
                        if (stages.TryGetValue(prerequisite, out pre) && pre > stages[project.DefName]) { stages[prerequisite] = stages[project.DefName]; changed = true; }
                    }
            }
            return stages;
        }

        // Longest prerequisite chain under each project. Cycles are collapsed first (Tarjan strongly
        // connected components), so every member of a cycle gets the same depth and the result does not
        // depend on enumeration order. Unknown prerequisites count as depth -1 (the project is a root).
        private static Dictionary<string, int> PrerequisiteDepths(Dictionary<string, CatalogResearch> byName)
        {
            Dictionary<string, int> index = new Dictionary<string, int>(StringComparer.Ordinal);
            Dictionary<string, int> low = new Dictionary<string, int>(StringComparer.Ordinal);
            Dictionary<string, int> component = new Dictionary<string, int>(StringComparer.Ordinal);
            List<List<string>> components = new List<List<string>>();
            Stack<string> stack = new Stack<string>();
            HashSet<string> onStack = new HashSet<string>(StringComparer.Ordinal);
            int next = 0;
            Action<string> connect = null;
            connect = name =>
            {
                index[name] = low[name] = next++;
                stack.Push(name);
                onStack.Add(name);
                foreach (string prerequisite in byName[name].Prerequisites)
                {
                    if (!byName.ContainsKey(prerequisite)) continue;
                    if (!index.ContainsKey(prerequisite))
                    {
                        connect(prerequisite);
                        low[name] = Math.Min(low[name], low[prerequisite]);
                    }
                    else if (onStack.Contains(prerequisite))
                        low[name] = Math.Min(low[name], index[prerequisite]);
                }
                if (low[name] != index[name]) return;
                List<string> members = new List<string>();
                string member;
                do
                {
                    member = stack.Pop();
                    onStack.Remove(member);
                    component[member] = components.Count;
                    members.Add(member);
                } while (member != name);
                components.Add(members);
            };
            foreach (string name in byName.Keys.OrderBy(n => n, StringComparer.Ordinal))
                if (!index.ContainsKey(name)) connect(name);

            // Tarjan emits components in reverse topological order: prerequisites before dependents.
            int[] componentDepth = new int[components.Count];
            for (int c = 0; c < components.Count; c++)
            {
                int value = 0;
                foreach (string name in components[c])
                    foreach (string prerequisite in byName[name].Prerequisites)
                    {
                        int other;
                        if (component.TryGetValue(prerequisite, out other) && other != c)
                            value = Math.Max(value, componentDepth[other] + 1);
                    }
                componentDepth[c] = value;
            }
            return byName.Keys.ToDictionary(n => n, n => componentDepth[component[n]], StringComparer.Ordinal);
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
