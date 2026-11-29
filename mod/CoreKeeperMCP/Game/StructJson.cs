using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using CoreKeeperMCP.Bridge;

namespace CoreKeeperMCP.Game
{
    /// <summary>
    /// Converts arbitrary game structs to JSON-friendly values and back, by reflection. This is
    /// what lets the mod show and set data whose exact shape is not known at compile time.
    /// </summary>
    internal static class StructJson
    {
        private const int MaxDepth = 5;
        private const int MaxArrayItems = 64;
        private const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        public static object ToJson(object value)
        {
            return ToJson(value, 0);
        }

        private static object ToJson(object value, int depth)
        {
            if (value == null) return null;
            Type type = value.GetType();
            if (value is string || value is bool) return value;
            if (value is char) return value.ToString();
            if (value is IntPtr || value is UIntPtr) return null;
            if (type.IsPrimitive || value is decimal) return value;
            if (type.IsEnum) return value.ToString();
            if (type.Name.StartsWith("FixedString", StringComparison.Ordinal)) return value.ToString();

            string entityId = TryEntityId(value, type);
            if (entityId != null) return entityId;

            if (depth >= MaxDepth) return "<" + type.Name + ">";

            var array = value as Array;
            if (array != null)
            {
                var items = new List<object>();
                foreach (var item in array)
                {
                    if (items.Count >= MaxArrayItems) break;
                    items.Add(ToJson(item, depth + 1));
                }
                return items;
            }

            if (!type.IsValueType) return "<" + type.Name + ">";

            var result = new Dictionary<string, object>();
            foreach (var field in type.GetFields(InstanceFields))
            {
                if (field.FieldType.IsPointer || field.FieldType == typeof(IntPtr) || field.FieldType == typeof(UIntPtr)) continue;
                object fieldValue;
                try { fieldValue = field.GetValue(value); }
                catch (Exception) { continue; }
                result[FieldName(field)] = ToJson(fieldValue, depth + 1);
            }
            return result;
        }

        /// <summary>Auto-property backing fields are called "&lt;Tick&gt;k__BackingField"; show "Tick".</summary>
        public static string FieldName(FieldInfo field)
        {
            string name = field.Name;
            if (name.Length > 2 && name[0] == '<')
            {
                int end = name.IndexOf('>');
                if (end > 1) return name.Substring(1, end - 1);
            }
            return name;
        }

        public static string FormatEntity(int index, int version)
        {
            return index.ToString(CultureInfo.InvariantCulture) + ":" + version.ToString(CultureInfo.InvariantCulture);
        }

        private static string TryEntityId(object value, Type type)
        {
            if (type.FullName != "Unity.Entities.Entity") return null;
            var index = type.GetField("Index");
            var version = type.GetField("Version");
            if (index == null || version == null) return null;
            return FormatEntity((int)index.GetValue(value), (int)version.GetValue(value));
        }

        public static FieldInfo FindField(Type type, string[] candidates)
        {
            foreach (var candidate in candidates)
            {
                foreach (var field in type.GetFields(InstanceFields))
                {
                    if (string.Equals(FieldName(field), candidate, StringComparison.OrdinalIgnoreCase)) return field;
                }
            }
            return null;
        }

        /// <summary>Reads the first existing field among <paramref name="candidates"/>, or null.</summary>
        public static object ReadField(object boxedStruct, string[] candidates)
        {
            if (boxedStruct == null) return null;
            var field = FindField(boxedStruct.GetType(), candidates);
            return field == null ? null : field.GetValue(boxedStruct);
        }

        /// <summary>Builds a value of <paramref name="target"/> from parsed JSON. Throws invalid_params on mismatch.</summary>
        public static object FromJson(object json, Type target, string what)
        {
            if (target == typeof(bool))
            {
                if (json is bool) return json;
                throw Mismatch(what, target, json);
            }

            if (target.IsEnum)
            {
                var text = json as string;
                if (text != null)
                {
                    foreach (var name in Enum.GetNames(target))
                    {
                        if (string.Equals(name, text, StringComparison.OrdinalIgnoreCase)) return Enum.Parse(target, name);
                    }
                    throw new BridgeException("invalid_params",
                        "'" + text + "' is not a value of " + target.Name + ". Valid: " + string.Join(", ", EnumNames(target, 40)));
                }
                if (json is double) return Enum.ToObject(target, (long)(double)json);
                throw Mismatch(what, target, json);
            }

            if (target == typeof(string))
            {
                if (json is string) return json;
                throw Mismatch(what, target, json);
            }

            if (target.IsPrimitive)
            {
                if (!(json is double)) throw Mismatch(what, target, json);
                try { return Convert.ChangeType((double)json, target, CultureInfo.InvariantCulture); }
                catch (Exception) { throw Mismatch(what, target, json); }
            }

            var dict = json as Dictionary<string, object>;
            if (target.IsValueType && dict != null)
            {
                object boxed = Activator.CreateInstance(target);
                foreach (var pair in dict)
                {
                    var field = FindField(target, new[] { pair.Key });
                    if (field == null)
                        throw new BridgeException("invalid_params", target.Name + " has no field '" + pair.Key + "' (" + what + ")");
                    field.SetValue(boxed, FromJson(pair.Value, field.FieldType, what + "." + pair.Key));
                }
                return boxed;
            }

            throw Mismatch(what, target, json);
        }

        public static List<string> EnumNames(Type enumType, int max)
        {
            var names = new List<string>();
            foreach (var name in Enum.GetNames(enumType))
            {
                if (names.Count >= max) { names.Add("..."); break; }
                names.Add(name);
            }
            return names;
        }

        private static BridgeException Mismatch(string what, Type target, object json)
        {
            return new BridgeException("invalid_params",
                "Cannot convert " + (json == null ? "null" : MiniJson.Serialize(json)) + " to " + target.Name + " for " + what);
        }
    }
}
