using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Emby.YouTubePlugin
{
    // Emby 4.11 gives its internal classes random names, new ones in every
    // build. MonoMod (inside Harmony 2.4.2) compares a top-level class with
    // FullName.Replace("+", "/"), which is meant for nested classes. A random
    // name with a "+" of its own never matches: MonoMod does not find the
    // members of that class, and a patch on a method that uses one of them
    // fails ("Unexpected null ..."). Chance decides which class it hits, in
    // 4.11.0.24 it was the library manager. The postfix adds the missing exact
    // comparison; everything that matched before still does.
    //
    // Elias' other Harmony plugins carry the same class. All of them use the
    // one loaded Harmony, and the shared id keeps the patch from going in twice.
    internal static class ObfuscatedNames
    {
        private const string Id = "emby.elias.monomod-names";
        private static readonly object Gate = new();
        private static bool _done;

        // Call before the first patch.
        internal static void Ensure(Assembly? harmony, Action<string> log)
        {
            if (harmony == null) return;
            lock (Gate)
            {
                if (_done) return;
                _done = true;
                try { Install(harmony); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    log("[YT] Harmony class names with a plus sign stay unreadable (" + NativeLibC.Describe(error) + ").");
                }
            }
        }

        private static void Install(Assembly harmony)
        {
            var target = harmony.GetType("MonoMod.Utils.Extensions", true)!
                .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Single(method => method.Name == "Is" && method.ReturnType == typeof(bool)
                    && method.GetParameters() is { Length: 2 } parameters
                    && parameters[0].ParameterType.FullName == "Mono.Cecil.MemberReference"
                    && parameters[1].ParameterType == typeof(MemberInfo));
            var harmonyType = harmony.GetType("HarmonyLib.Harmony", true)!;
            var known = harmonyType.GetMethod("GetPatchInfo", new[] { typeof(MethodBase) })!.Invoke(null, new object[] { target });
            if (known?.GetType().GetProperty("Owners")?.GetValue(known) is IEnumerable<string> owners && owners.Contains(Id)) return;

            var patch = harmonyType.GetMethods().Single(method => method.Name == "Patch"
                && method.GetParameters().Any(parameter => parameter.Name == "postfix"));
            var postfix = Activator.CreateInstance(harmony.GetType("HarmonyLib.HarmonyMethod", true)!,
                typeof(ObfuscatedNames).GetMethod(nameof(AfterIs), BindingFlags.Static | BindingFlags.NonPublic)!);
            var arguments = patch.GetParameters().Select(parameter => parameter.Name == "postfix" ? postfix : null).ToArray();
            arguments[0] = target;
            patch.Invoke(Activator.CreateInstance(harmonyType, Id), arguments);
        }

        private static void AfterIs(object __0, MemberInfo __1, ref bool __result)
        {
            if (__result || __0 == null || __1 is not Type { DeclaringType: null, FullName: { } name } || !name.Contains('+')) return;
            for (var type = __0.GetType(); type != null; type = type.BaseType)
                if (type.FullName == "Mono.Cecil.MemberReference")
                {
                    __result = type.GetProperty("FullName")?.GetValue(__0) as string == name;
                    return;
                }
        }
    }
}
