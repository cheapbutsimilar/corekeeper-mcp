using System;
using System.Collections.Generic;
using System.Reflection;
using CoreKeeperMCP.Bridge;
using Unity.Collections;
using Unity.Entities;

namespace CoreKeeperMCP.Game
{
    /// <summary>
    /// Reads ECS components whose type is only known by name at runtime. Uses nothing but the
    /// public Unity.Entities API, invoked through reflection for the generic methods.
    /// </summary>
    internal static class EcsReflection
    {
        private static Dictionary<string, Type> typesByName;
        private static MethodInfo getComponentData;
        private static MethodInfo getBuffer;

        /// <summary>Finds a component or buffer element struct by simple or full name; null if the game has none.</summary>
        public static Type FindType(string name)
        {
            if (typesByName == null) typesByName = BuildIndex();
            Type type;
            return typesByName.TryGetValue(name, out type) ? type : null;
        }

        private static Dictionary<string, Type> BuildIndex()
        {
            var index = new Dictionary<string, Type>();
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types; }
                catch (Exception) { continue; }

                foreach (var type in types)
                {
                    if (type == null || !type.IsValueType || type.IsGenericTypeDefinition) continue;
                    if (!typeof(IComponentData).IsAssignableFrom(type) && !typeof(IBufferElementData).IsAssignableFrom(type)) continue;
                    if (!index.ContainsKey(type.Name)) index[type.Name] = type;
                    if (type.FullName != null && !index.ContainsKey(type.FullName)) index[type.FullName] = type;
                }
            }
            return index;
        }

        public static bool Has(EntityManager entityManager, Entity entity, Type type)
        {
            return entityManager.HasComponent(entity, ComponentType.ReadOnly(type));
        }

        /// <summary>Boxed copy of a component, or null when the type is unknown or the entity lacks it.</summary>
        public static object TryReadComponent(EntityManager entityManager, Entity entity, string typeName)
        {
            Type type = FindType(typeName);
            if (type == null || !typeof(IComponentData).IsAssignableFrom(type)) return null;
            var componentType = ComponentType.ReadOnly(type);
            if (componentType.IsZeroSized || !entityManager.HasComponent(entity, componentType)) return null;
            try { return ReadComponent(entityManager, entity, type); }
            catch (BridgeException) { return null; }
        }

        public static object ReadComponent(EntityManager entityManager, Entity entity, Type type)
        {
            if (getComponentData == null) getComponentData = FindEntityMethod("GetComponentData", 1);
            return Invoke(getComponentData, type, entityManager, new object[] { entity });
        }

        /// <summary>Copies a dynamic buffer into a managed array of boxed elements.</summary>
        public static Array ReadBuffer(EntityManager entityManager, Entity entity, Type elementType)
        {
            if (getBuffer == null) getBuffer = FindEntityMethod("GetBuffer", 2);
            object buffer = Invoke(getBuffer, elementType, entityManager, new object[] { entity, true });
            try
            {
                object native = buffer.GetType().GetMethod("AsNativeArray", Type.EmptyTypes).Invoke(buffer, null);
                return (Array)native.GetType().GetMethod("ToArray", Type.EmptyTypes).Invoke(native, null);
            }
            catch (Exception e)
            {
                throw Unreadable(elementType, e);
            }
        }

        /// <summary>Simple names of all component types on an entity.</summary>
        public static List<string> ComponentNames(EntityManager entityManager, Entity entity)
        {
            var names = new List<string>();
            NativeArray<ComponentType> types = entityManager.GetComponentTypes(entity, Allocator.Temp);
            for (int i = 0; i < types.Length; i++)
            {
                Type managed = types[i].GetManagedType();
                if (managed != null) names.Add(managed.Name);
            }
            types.Dispose();
            names.Sort(StringComparer.Ordinal);
            return names;
        }

        // EntityManager has several overloads per name (Entity vs SystemHandle); pick the Entity one.
        private static MethodInfo FindEntityMethod(string name, int parameterCount)
        {
            foreach (var method in typeof(EntityManager).GetMethods(BindingFlags.Instance | BindingFlags.Public))
            {
                if (method.Name != name || !method.IsGenericMethodDefinition) continue;
                var parameters = method.GetParameters();
                if (parameters.Length == parameterCount && parameters[0].ParameterType == typeof(Entity)) return method;
            }
            throw new BridgeException("unsupported", "EntityManager." + name + " was not found; Unity.Entities API changed.");
        }

        private static object Invoke(MethodInfo definition, Type type, EntityManager entityManager, object[] args)
        {
            try
            {
                return definition.MakeGenericMethod(type).Invoke(entityManager, args);
            }
            catch (Exception e)
            {
                throw Unreadable(type, e);
            }
        }

        private static BridgeException Unreadable(Type type, Exception e)
        {
            Exception cause = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
            return new BridgeException("unreadable", "Cannot read " + type.Name + ": " + cause.Message);
        }
    }
}
