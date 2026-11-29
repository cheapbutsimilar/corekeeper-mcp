using System;
using System.Collections.Generic;
using System.Reflection;
using CoreKeeperMCP.Bridge;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.NetCode;

namespace CoreKeeperMCP.Game
{
    /// <summary>One change applied to the local player's ClientInput each frame while it is active.</summary>
    internal sealed class InputOp
    {
        public FieldInfo Field;
        public MethodInfo Method;
        public object[] Values;
        /// <summary>Apply on the first frame only (a button "pressed" edge).</summary>
        public bool Once;
        public string Description;

        public void Apply(object boxedInput)
        {
            if (Field != null) Field.SetValue(boxedInput, Values[0]);
            else Method.Invoke(boxedInput, Values);
        }
    }

    /// <summary>
    /// What the mod currently wants the player's input to be. Written by command handlers and read
    /// by <see cref="McpInputInjectionSystem"/>; both run on the main thread.
    ///
    /// ClientInput is edited through reflection on a boxed copy, so only the type itself (not its
    /// members) has to be known at compile time.
    /// </summary>
    internal static class InputOverride
    {
        public const string MoveChannel = "move";
        public const string ActChannel = "act";
        public const string RawChannel = "raw";

        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly Dictionary<string, List<InputOp>> Channels = new Dictionary<string, List<InputOp>>();

        /// <summary>Set to request a copy of the live input; the system fills <see cref="Snapshot"/>.</summary>
        public static bool SnapshotRequested;
        public static object Snapshot;
        public static string LastError;

        public static Type InputType { get { return typeof(ClientInput); } }

        public static bool Active { get { return Channels.Count > 0 || SnapshotRequested; } }

        public static void Set(string channel, List<InputOp> ops)
        {
            if (ops == null || ops.Count == 0) Channels.Remove(channel);
            else Channels[channel] = ops;
        }

        public static void Clear(string channel)
        {
            Channels.Remove(channel);
        }

        public static void ClearAll()
        {
            Channels.Clear();
        }

        /// <summary>Called by the injection system with a boxed copy of the live input.</summary>
        public static void Apply(object boxedInput)
        {
            foreach (var ops in Channels.Values)
            {
                for (int i = ops.Count - 1; i >= 0; i--)
                {
                    try { ops[i].Apply(boxedInput); }
                    catch (Exception e) { LastError = ops[i].Description + ": " + (e.InnerException ?? e).Message; }
                    if (ops[i].Once) ops.RemoveAt(i);
                }
            }
        }

        public static FieldInfo FindField(string[] candidates)
        {
            return StructJson.FindField(InputType, candidates);
        }

        public static InputOp FieldOp(FieldInfo field, object jsonValue)
        {
            var op = new InputOp();
            op.Field = field;
            op.Values = new[] { StructJson.FromJson(jsonValue, field.FieldType, "field " + field.Name) };
            op.Description = StructJson.FieldName(field) + " = " + MiniJson.Serialize(jsonValue);
            return op;
        }

        public static InputOp FieldOp(string name, object jsonValue)
        {
            var field = FindField(new[] { name });
            if (field == null)
                throw new BridgeException("unsupported", "ClientInput has no field '" + name + "'. " + DescribeMembers());
            return FieldOp(field, jsonValue);
        }

        public static InputOp CallOp(string name, List<object> jsonArgs)
        {
            int count = jsonArgs == null ? 0 : jsonArgs.Count;
            foreach (var method in InputType.GetMethods(Members))
            {
                if (!string.Equals(method.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                var parameters = method.GetParameters();
                if (parameters.Length != count) continue;
                var values = new object[count];
                for (int i = 0; i < count; i++)
                    values[i] = StructJson.FromJson(jsonArgs[i], parameters[i].ParameterType, name + "(" + parameters[i].Name + ")");
                var op = new InputOp();
                op.Method = method;
                op.Values = values;
                op.Description = method.Name + "(" + MiniJson.Serialize(jsonArgs ?? new List<object>()).Trim('[', ']') + ")";
                return op;
            }
            throw new BridgeException("unsupported",
                "ClientInput has no method '" + name + "' taking " + count + " argument(s). " + DescribeMembers());
        }

        /// <summary>
        /// A direction on the ground plane for a field that may be float2 (x, z) or float3 (x, 0, z).
        /// </summary>
        public static object GroundDirection(FieldInfo field, float dx, float dz)
        {
            var value = new Dictionary<string, object>();
            value["x"] = (double)dx;
            bool threeAxes = StructJson.FindField(field.FieldType, new[] { "z" }) != null;
            value["y"] = threeAxes ? 0.0 : (double)dz;
            if (threeAxes) value["z"] = (double)dz;
            return value;
        }

        public static List<InputOp> MoveOps(float dx, float dz)
        {
            var field = FindField(new[] { GameNames.MoveField });
            if (field == null)
                throw new BridgeException("unsupported", "ClientInput has no '" + GameNames.MoveField + "' field. " + DescribeMembers());
            var ops = new List<InputOp>();
            ops.Add(FieldOp(field, GroundDirection(field, dx, dz)));
            return ops;
        }

        public static string DescribeMembers()
        {
            var fields = new List<string>();
            foreach (var field in InputType.GetFields(Members)) fields.Add(StructJson.FieldName(field));
            var methods = new List<string>();
            foreach (var method in InputType.GetMethods(Members | BindingFlags.DeclaredOnly))
            {
                if (!method.IsSpecialName) methods.Add(method.Name);
            }
            return "Fields: " + string.Join(", ", fields.ToArray()) + ". Methods: " + string.Join(", ", methods.ToArray()) + ".";
        }

        public static Dictionary<string, object> Schema(object liveValues)
        {
            var fields = new List<object>();
            foreach (var field in InputType.GetFields(Members))
            {
                var entry = new Dictionary<string, object>();
                entry["name"] = StructJson.FieldName(field);
                entry["type"] = field.FieldType.Name;
                if (field.FieldType.IsEnum) entry["enumValues"] = StructJson.EnumNames(field.FieldType, 64);
                if (liveValues != null) entry["value"] = StructJson.ToJson(field.GetValue(liveValues));
                fields.Add(entry);
            }

            var methods = new List<object>();
            foreach (var method in InputType.GetMethods(Members | BindingFlags.DeclaredOnly))
            {
                if (method.IsSpecialName) continue;
                var parameters = new List<object>();
                foreach (var parameter in method.GetParameters())
                {
                    var entry = new Dictionary<string, object>();
                    entry["name"] = parameter.Name;
                    entry["type"] = parameter.ParameterType.Name;
                    if (parameter.ParameterType.IsEnum) entry["enumValues"] = StructJson.EnumNames(parameter.ParameterType, 64);
                    parameters.Add(entry);
                }
                var description = new Dictionary<string, object>();
                description["name"] = method.Name;
                description["returns"] = method.ReturnType.Name;
                description["params"] = parameters;
                methods.Add(description);
            }

            var schema = new Dictionary<string, object>();
            schema["type"] = InputType.Name;
            schema["fields"] = fields;
            schema["methods"] = methods;
            schema["valuesAreLive"] = liveValues != null;
            if (LastError != null) schema["lastInputError"] = LastError;
            return schema;
        }
    }

    /// <summary>
    /// Writes <see cref="InputOverride"/> into the local player's input every frame.
    /// Attributes, the ClientInputData/ClientInput cast and the GhostOwnerIsLocal filter are taken
    /// from InvertPlayerMovementSystem in the SDK's SystemExample.cs.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(RunSimulationSystemGroup), OrderLast = true)]
    [UpdateAfter(typeof(SendClientInputSystem))]
    public partial class McpInputInjectionSystem : SystemBase
    {
        private EntityQuery _localInput;

        protected override void OnCreate()
        {
            _localInput = GetEntityQuery(ComponentType.ReadWrite<ClientInputData>(), ComponentType.ReadOnly<GhostOwnerIsLocal>());
        }

        protected override void OnUpdate()
        {
            if (!InputOverride.Active) return;

            NativeArray<Entity> entities = _localInput.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                ClientInputData data = EntityManager.GetComponentData<ClientInputData>(entities[i]);
                object boxed = UnsafeUtility.As<ClientInputData, ClientInput>(ref data);
                InputOverride.Apply(boxed);
                ClientInput input = (ClientInput)boxed;
                EntityManager.SetComponentData(entities[i], UnsafeUtility.As<ClientInput, ClientInputData>(ref input));

                if (InputOverride.SnapshotRequested)
                {
                    InputOverride.Snapshot = boxed;
                    InputOverride.SnapshotRequested = false;
                }
            }
            entities.Dispose();
        }
    }
}
