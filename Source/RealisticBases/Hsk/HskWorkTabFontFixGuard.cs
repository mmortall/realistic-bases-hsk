using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace RealisticBasesHSK
{
    // HSK bundles Work Tab ("1.5 and 1.6 Temp"). Its WorkTab.Settings.ApplyFontFix defers a delegate that sets
    // Text.fontStyles[0].font.material.mainTexture.filterMode. On RimWorld 1.7 that font has no material, so
    // every game start logs "Could not execute post-long-event action ... NullReferenceException". The filter
    // mode only sharpens vertical labels; the delegate stores the setting before the failing line, so
    // swallowing that NullReferenceException loses nothing.
    [HarmonyPatch]
    internal static class HskWorkTabFontFixGuard
    {
        private static IEnumerable<MethodBase> FontFixDelegates()
        {
            Type settings = AccessTools.TypeByName("WorkTab.Settings");
            if (settings == null) return Enumerable.Empty<MethodBase>();
            return settings.GetNestedTypes(AccessTools.all)
                .SelectMany(t => t.GetMethods(AccessTools.all | BindingFlags.DeclaredOnly))
                .Where(m => m.Name.Contains("<ApplyFontFix>"))
                .Cast<MethodBase>()
                .ToList();
        }

        private static bool Prepare() => FontFixDelegates().Any();

        private static IEnumerable<MethodBase> TargetMethods() => FontFixDelegates();

        private static Exception Finalizer(Exception __exception) =>
            __exception is NullReferenceException ? null : __exception;
    }
}
