// TEST-ONLY stand-ins for the Unity APIs the mod uses, so mod/CoreKeeperMCP can be compiled and
// exercised with plain `dotnet` (see mod/harness). NOT shipped with the mod and never copied
// into the Mod SDK project.
//
// Signatures were copied from the Unity package sources bundled with the official Mod SDK
// (Packages/com.unity.entities, com.unity.netcode, com.unity.collections). The bodies are a
// small dictionary-backed fake, just functional enough to run the mod's logic.
using System;
using System.Collections.Generic;
using System.Linq;

namespace UnityEngine
{
    public struct Vector3
    {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
    }

    public class Object { }

    public static class Debug
    {
        public static void Log(object message) { Console.Error.WriteLine(message); }
        public static void LogError(object message) { Console.Error.WriteLine("ERROR " + message); }
    }

    public static class Mathf
    {
        public static int RoundToInt(float value) { return (int)Math.Round(value); }
    }
}

namespace Unity.Mathematics
{
    public struct float2
    {
        public float x, y;
        public float2(float x, float y) { this.x = x; this.y = y; }
    }

    public struct float3
    {
        public float x, y, z;
        public float3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
    }

    public struct int2
    {
        public int x, y;
        public int2(int x, int y) { this.x = x; this.y = y; }
    }
}

namespace Unity.Collections
{
    public enum Allocator { Invalid, None, Temp, TempJob, Persistent }

    public static class AllocatorManager
    {
        public struct AllocatorHandle
        {
            public static implicit operator AllocatorHandle(Allocator allocator) { return new AllocatorHandle(); }
        }
    }

    public struct NativeArray<T> : IDisposable where T : struct
    {
        private readonly T[] _items;
        public NativeArray(T[] items) { _items = items; }
        public int Length { get { return _items.Length; } }
        public T this[int index] { get { return _items[index]; } }
        public T[] ToArray() { return (T[])_items.Clone(); }
        public void Dispose() { }
    }
}

namespace Unity.Collections.LowLevel.Unsafe
{
    public static class UnsafeUtility
    {
        public static ref T As<U, T>(ref U from)
        {
            return ref System.Runtime.CompilerServices.Unsafe.As<U, T>(ref from);
        }
    }
}

namespace Unity.Entities
{
    using Unity.Collections;

    public interface IComponentData { }
    public interface IBufferElementData { }
    public interface IEnableableComponent { }

    public struct SystemHandle { }

    public struct Entity : IEquatable<Entity>
    {
        public int Index;
        public int Version;
        public bool Equals(Entity other) { return Index == other.Index && Version == other.Version; }
        public override bool Equals(object obj) { return obj is Entity && Equals((Entity)obj); }
        public override int GetHashCode() { return Index * 397 ^ Version; }
        public static bool operator ==(Entity a, Entity b) { return a.Equals(b); }
        public static bool operator !=(Entity a, Entity b) { return !a.Equals(b); }
    }

    public struct ComponentType
    {
        private Type _type;
        public static ComponentType ReadOnly(Type type) { return new ComponentType { _type = type }; }
        public static ComponentType ReadOnly<T>() { return ReadOnly(typeof(T)); }
        public static ComponentType ReadWrite<T>() { return ReadOnly(typeof(T)); }
        public Type GetManagedType() { return _type; }
        public bool IsBuffer { get { return typeof(IBufferElementData).IsAssignableFrom(_type); } }
        public bool IsZeroSized
        {
            get
            {
                const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                return !IsBuffer && _type.GetFields(all).Length == 0;
            }
        }
    }

    public struct DynamicBuffer<T> where T : unmanaged
    {
        private readonly T[] _items;
        public DynamicBuffer(T[] items) { _items = items; }
        public int Length { get { return _items.Length; } }
        public NativeArray<T> AsNativeArray() { return new NativeArray<T>(_items); }
    }

    public sealed class World
    {
        public static readonly List<World> All = new List<World>();

        // Components are stored boxed by type; buffers as T[] under the element type.
        internal readonly Dictionary<Entity, Dictionary<Type, object>> Store = new Dictionary<Entity, Dictionary<Type, object>>();
        private int _nextIndex = 1;

        public World(string name, bool isClient)
        {
            Name = name;
            StubIsClient = isClient;
            All.Add(this);
        }

        public string Name { get; private set; }
        public bool IsCreated { get { return true; } }
        public bool StubIsClient { get; private set; }
        public EntityManager EntityManager { get { return new EntityManager(this); } }

        public Entity StubCreateEntity(params object[] components)
        {
            var entity = new Entity { Index = _nextIndex++, Version = 1 };
            Store[entity] = new Dictionary<Type, object>();
            foreach (var component in components) StubSet(entity, component);
            return entity;
        }

        public void StubSet(Entity entity, object component)
        {
            Type type = component.GetType();
            Store[entity][type.IsArray ? type.GetElementType() : type] = component;
        }
    }

    public struct EntityManager
    {
        private readonly World _world;
        public EntityManager(World world) { _world = world; }

        public bool Exists(Entity entity) { return _world.Store.ContainsKey(entity); }

        public bool HasComponent(Entity entity, ComponentType type)
        {
            return Exists(entity) && _world.Store[entity].ContainsKey(type.GetManagedType());
        }

        public bool HasComponent<T>(Entity entity) { return HasComponent(entity, ComponentType.ReadOnly<T>()); }

        public T GetComponentData<T>(Entity entity) where T : unmanaged, IComponentData
        {
            if (ComponentType.ReadOnly<T>().IsZeroSized)
                throw new ArgumentException("GetComponentData cannot be called with a zero sized component.");
            return (T)_world.Store[entity][typeof(T)];
        }

        // Same-name overloads exist on the real EntityManager; kept so overload selection is exercised.
        public T GetComponentData<T>(SystemHandle system) where T : unmanaged, IComponentData { throw new NotSupportedException(); }

        public void SetComponentData<T>(Entity entity, T componentData) where T : unmanaged, IComponentData
        {
            _world.Store[entity][typeof(T)] = componentData;
        }

        public DynamicBuffer<T> GetBuffer<T>(Entity entity, bool isReadOnly = false) where T : unmanaged, IBufferElementData
        {
            return new DynamicBuffer<T>((T[])_world.Store[entity][typeof(T)]);
        }

        public DynamicBuffer<T> GetBuffer<T>(SystemHandle system, bool isReadOnly = false) where T : unmanaged, IBufferElementData
        {
            throw new NotSupportedException();
        }

        public NativeArray<ComponentType> GetComponentTypes(Entity entity, Allocator allocator = Allocator.Temp)
        {
            return new NativeArray<ComponentType>(_world.Store[entity].Keys.Select(ComponentType.ReadOnly).ToArray());
        }

        public EntityQuery CreateEntityQuery(params ComponentType[] requiredComponents)
        {
            return new EntityQuery(_world, requiredComponents);
        }
    }

    public struct EntityQuery
    {
        private readonly World _world;
        private readonly ComponentType[] _required;

        public EntityQuery(World world, ComponentType[] required) { _world = world; _required = required; }

        private IEnumerable<Entity> Matches()
        {
            var required = _required;
            return _world.Store.Where(pair => required.All(type => pair.Value.ContainsKey(type.GetManagedType())))
                .Select(pair => pair.Key).OrderBy(entity => entity.Index);
        }

        public NativeArray<Entity> ToEntityArray(AllocatorManager.AllocatorHandle allocator)
        {
            return new NativeArray<Entity>(Matches().ToArray());
        }

        public NativeArray<T> ToComponentDataArray<T>(AllocatorManager.AllocatorHandle allocator) where T : unmanaged, IComponentData
        {
            var world = _world;
            return new NativeArray<T>(Matches().Select(entity => (T)world.Store[entity][typeof(T)]).ToArray());
        }
    }

    [Flags]
    public enum WorldSystemFilterFlags { Default = 1, ClientSimulation = 1 << 10, ServerSimulation = 1 << 8 }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
    public sealed class WorldSystemFilterAttribute : Attribute
    {
        public WorldSystemFilterAttribute(WorldSystemFilterFlags flags) { }
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
    public sealed class UpdateInGroupAttribute : Attribute
    {
        public UpdateInGroupAttribute(Type group) { }
        public bool OrderFirst;
        public bool OrderLast;
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true)]
    public sealed class UpdateAfterAttribute : Attribute
    {
        public UpdateAfterAttribute(Type system) { }
    }

    public abstract class SystemBase
    {
        public World World { get; private set; }
        public EntityManager EntityManager { get { return World.EntityManager; } }

        protected internal EntityQuery GetEntityQuery(params ComponentType[] componentTypes)
        {
            return EntityManager.CreateEntityQuery(componentTypes);
        }

        protected virtual void OnCreate() { }
        protected abstract void OnUpdate();

        public void StubCreate(World world) { World = world; OnCreate(); }
        public void StubUpdate() { OnUpdate(); }
    }
}

namespace Unity.Transforms
{
    using Unity.Entities;
    using Unity.Mathematics;

    public struct LocalTransform : IComponentData
    {
        public float3 Position;
        public float Scale;
    }
}

namespace Unity.NetCode
{
    using Unity.Entities;

    public struct GhostOwnerIsLocal : IComponentData, IEnableableComponent { }

    public static class ClientServerWorldExtensions
    {
        public static bool IsClient(this World world) { return world.StubIsClient; }
        public static bool IsThinClient(this World world) { return false; }
    }
}
