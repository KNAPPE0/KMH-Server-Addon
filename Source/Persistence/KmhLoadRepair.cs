using System;
using System.Collections;
using System.Reflection;

namespace KMHServerAddon.Persistence
{
    // Nulled lists and sections get the type's own default (comparer included); strings stay, so a null state never turns live.
    internal static class KmhLoadRepair
    {
        internal static T Defaults<T>(T row) where T : class, new()
        {
            if (row == null) return null;
            T fresh = null;
            foreach (MemberInfo m in typeof(T).GetMembers(BindingFlags.Public | BindingFlags.Instance))
            {
                Type type; Func<object, object> get; Action<object, object> set;
                if (m is PropertyInfo p && p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
                { type = p.PropertyType; get = p.GetValue; set = p.SetValue; }
                else if (m is FieldInfo f && !f.IsInitOnly && !f.IsLiteral)
                { type = f.FieldType; get = f.GetValue; set = f.SetValue; }
                else continue;
                if (type.IsValueType || type == typeof(string)) continue;

                object value = get(row);
                if (value is IList list)
                {
                    if (!list.IsFixedSize) for (int i = list.Count - 1; i >= 0; i--) if (list[i] == null) list.RemoveAt(i);
                    continue;
                }
                if (value != null) continue;
                object made = get(fresh ??= new T());
                if (made != null) set(row, made);
            }
            return row;
        }
    }
}
