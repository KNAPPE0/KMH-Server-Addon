using System;
using System.Collections.Generic;
using System.Reflection;

namespace KMHServerAddon.Maintenance
{
    // Which method a boot path actually calls cannot be observed without running that boot, so it is read from IL.
    internal static class KmhIlReader
    {
        // Opcode scanning can hit an operand byte that looks like a call, so assert "calls X", never "all the calls".
        public static List<string> CallsMadeBy(string typeName, string methodName, string namePrefix = null)
            => CallsMadeBy(typeName, methodName, -1, namePrefix);

        // paramCount picks an overload; -1 takes the parameterless one, or the only one if there is exactly one.
        public static List<string> CallsMadeBy(string typeName, string methodName, int paramCount,
                                               string namePrefix = null)
        {
            var names = new List<string>();
            Type t = typeof(KmhIlReader).Assembly.GetType(typeName);
            MethodInfo m = Resolve(t, methodName, paramCount) ?? throw Unresolved(typeName, methodName);
            // Async/iterator bodies compile into a nested state machine; the method itself only shows Create/Start/get_Task.
            if (t != null) Walk(t, methodName, namePrefix, names, 0);

            foreach (string n in Body(m))
                if (namePrefix == null || n.StartsWith(namePrefix, StringComparison.Ordinal)) names.Add(n);
            return names;
        }

        public static List<string> CallsMadeBy(MethodBase m)
        {
            var names = new List<string>();
            if (m == null) throw new InvalidOperationException("IL check: no method given - a check on nothing would pass");
            if (m.DeclaringType != null) Walk(m.DeclaringType, m.Name, null, names, 0);
            names.AddRange(Body(m));
            return names;
        }

        private static void Walk(Type t, string methodName, string namePrefix, List<string> names, int depth)
        {
            if (depth > 4) return;
            // The compiler names a method's lambdas, local functions and state machines "<Method>...": matching the
            // bare name also took "<StartLater>" for "Start", so a sibling's call could satisfy a guard.
            string tag = "<" + methodName + ">";
            foreach (Type nested in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            {
                bool mine = nested.Name.IndexOf(tag, StringComparison.Ordinal) >= 0;
                foreach (MethodInfo nm in nested.GetMethods(BindingFlags.Public | BindingFlags.NonPublic
                                                          | BindingFlags.Static | BindingFlags.Instance
                                                          | BindingFlags.DeclaredOnly))
                {
                    if (!mine && nm.Name.IndexOf(tag, StringComparison.Ordinal) < 0) continue;
                    foreach (string n in Body(nm))
                        if (namePrefix == null || n.StartsWith(namePrefix, StringComparison.Ordinal)) names.Add(n);
                }
                Walk(nested, methodName, namePrefix, names, depth + 1);
            }
        }

        // Every bool-returning Install* hook is called once by Install and its result goes straight to Require,
        // as tools/admission-il-check asserts; "Install calls Require somewhere" lets one unchecked hook through.
        public static List<string> InstallHooksNotRequired(Type t)
        {
            var bad = new List<string>();
            var calls = new List<string>(Body(Resolve(t, "Install", -1), true));
            if (calls.Count == 0) { bad.Add("Install (no calls read)"); return bad; }
            string owner = t.Name + ".";
            int hooks = 0;
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (m.Name == "Install" || !m.Name.StartsWith("Install", StringComparison.Ordinal) || m.ReturnType != typeof(bool)) continue;
                hooks++;
                string hook = owner + m.Name;
                int at = calls.IndexOf(hook), n = calls.FindAll(c => c == hook).Count;
                string next = at >= 0 && at + 1 < calls.Count ? calls[at + 1] : "none";
                if (n != 1 || next != owner + "Require") bad.Add($"{m.Name} (called {n}x, next call {next})");
            }
            if (hooks == 0) bad.Add("no Install* hooks found");
            return bad;
        }

        public static List<string> QualifiedCallsMadeBy(string typeName, string methodName)
        {
            Type t = typeof(KmhIlReader).Assembly.GetType(typeName);
            return new List<string>(Body(Resolve(t, methodName, -1) ?? throw Unresolved(typeName, methodName), true));
        }

        private static IEnumerable<string> Body(MethodBase m, bool qualified = false)
        {
            foreach (MethodBase target in Targets(m))
                yield return qualified ? target.DeclaringType?.Name + "." + target.Name : target.Name;
        }

        // The resolved callees, so a check can tell overloads apart by their parameters.
        public static IEnumerable<MethodBase> Targets(MethodBase m)
        {
            byte[] il = null;
            try { il = m?.GetMethodBody()?.GetILAsByteArray(); } catch { }
            if (il == null) yield break;
            Module mod = m.Module;
            for (int i = 0; i + 4 < il.Length; i++)
            {
                int tokenAt;
                // ldftn/ldvirtftn are two-byte opcodes and wire every method-group delegate, scheduler steps included.
                if (il[i] == 0x28 || il[i] == 0x6F) tokenAt = i + 1;
                else if (il[i] == 0xFE && i + 5 < il.Length && (il[i + 1] == 0x06 || il[i + 1] == 0x07)) tokenAt = i + 2;
                else continue;
                if (tokenAt + 3 >= il.Length) continue;
                int tok = il[tokenAt] | (il[tokenAt + 1] << 8) | (il[tokenAt + 2] << 16) | (il[tokenAt + 3] << 24);
                MethodBase target = null;
                try { target = mod.ResolveMethod(tok); }
                catch { /* an operand byte that happened to look like a token */ }
                if (target != null) yield return target;
            }
        }

        // Resolved by hand: GetMethod(name) throws AmbiguousMatchException on overloads, which reads as "not there".
        private static MethodInfo Resolve(Type t, string methodName, int paramCount)
        {
            if (t == null) return null;
            var candidates = new List<MethodInfo>();
            foreach (MethodInfo mi in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic
                                                 | BindingFlags.Static | BindingFlags.Instance
                                                 | BindingFlags.DeclaredOnly))
                if (mi.Name == methodName) candidates.Add(mi);

            // Two overloads with the count asked for are ambiguous: reading either could pass a check meant for the other.
            if (paramCount >= 0)
            {
                List<MethodInfo> same = candidates.FindAll(mi => mi.GetParameters().Length == paramCount);
                return same.Count == 1 ? same[0] : null;
            }
            foreach (MethodInfo mi in candidates) if (mi.GetParameters().Length == 0) return mi;
            return candidates.Count == 1 ? candidates[0] : null;
        }

        // A negative assertion ("never calls X") on a method that is not there would pass on nothing.
        private static InvalidOperationException Unresolved(string typeName, string methodName)
            => new InvalidOperationException($"IL check: {typeName}.{methodName} is missing or ambiguous - fix the check, it would pass on nothing");
    }
}
