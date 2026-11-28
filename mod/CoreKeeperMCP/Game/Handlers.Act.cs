using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using CoreKeeperMCP.Bridge;

namespace CoreKeeperMCP.Game
{
    /// <summary>Bridge methods that move the player or press inputs.</summary>
    internal static partial class Handlers
    {
        private const double StuckProgress = 0.05; // tiles
        private const long StuckAfterMs = 750;

        // Bumped whenever a new movement command takes over, so an older one can tell it lost control.
        private static int moveGeneration;

        // Same idea for held input: the latest request on a channel owns it, and only the owner may clear it.
        private static readonly Dictionary<string, int> holdGenerations = new Dictionary<string, int>();

        private static int HoldGeneration(string channel)
        {
            int generation;
            return holdGenerations.TryGetValue(channel, out generation) ? generation : 0;
        }

        private static void RegisterMovement(BridgeServer server)
        {
            server.Register("player.stop", (args, context) =>
            {
                moveGeneration++;
                foreach (var channel in new List<string>(holdGenerations.Keys)) holdGenerations[channel]++;
                InputOverride.ClearAll();
                var result = new Dictionary<string, object>();
                result["stopped"] = true;
                return result;
            });

            server.Register("player.teleport", (args, context) =>
            {
                GameAccess.RequirePlayer();
                float x = (float)args.Number("x");
                float z = (float)args.Number("z");
                moveGeneration++;
                InputOverride.Clear(InputOverride.MoveChannel);
                GameAccess.Teleport(x, z);
                var result = new Dictionary<string, object>();
                result["queued"] = true;
                result["target"] = Tile((int)Math.Round(x), (int)Math.Round(z));
                result["note"] = "Teleport is requested from the server; read get_player to confirm the new position.";
                return result;
            });

            server.Register("player.move", Move);
            server.Register("player.moveTo", MoveTo);
        }

        private static object Move(Args args, CommandContext context)
        {
            PlayerInfo start = GameAccess.RequirePlayer();
            double dx = args.Number("dx");
            double dz = args.Number("dz");
            double length = Math.Sqrt(dx * dx + dz * dz);
            if (length < 1e-6) throw new BridgeException("invalid_params", "Direction must not be zero");
            long durationMs = Math.Max(50, Math.Min(args.Int("durationMs", 500), 5000));

            int generation = ++moveGeneration;
            InputOverride.Set(InputOverride.MoveChannel, InputOverride.MoveOps((float)(dx / length), (float)(dz / length)));
            var watch = Stopwatch.StartNew();

            context.Defer(() =>
            {
                PlayerInfo now;
                bool inWorld = GameAccess.TryGetPlayer(out now);
                bool interrupted = generation != moveGeneration;
                if (inWorld && !interrupted && watch.ElapsedMilliseconds < durationMs) return null;

                if (!interrupted) InputOverride.Clear(InputOverride.MoveChannel);
                if (!inWorld) throw new BridgeException("not_in_world", "The world was closed while moving.");
                var result = new Dictionary<string, object>();
                result["position"] = Vec(now.Position.x, now.Position.y, now.Position.z);
                result["moved"] = Math.Round(Distance(now.Position.x - start.Position.x, now.Position.z - start.Position.z), 3);
                if (interrupted) result["interrupted"] = true;
                return result;
            }, () =>
            {
                if (generation == moveGeneration) InputOverride.Clear(InputOverride.MoveChannel);
            });
            return null;
        }

        private static object MoveTo(Args args, CommandContext context)
        {
            GameAccess.RequirePlayer();
            double targetX = args.Number("x");
            double targetZ = args.Number("z");
            double tolerance = Math.Max(0.05, Math.Min(args.Number("tolerance", 0.3), 5));
            long timeoutMs = Math.Max(100, Math.Min(args.Int("timeoutMs", 10000), 30000));

            int generation = ++moveGeneration;
            var watch = Stopwatch.StartNew();
            double best = double.MaxValue;
            long bestAtMs = 0;

            context.Defer(() =>
            {
                PlayerInfo now;
                if (!GameAccess.TryGetPlayer(out now))
                {
                    InputOverride.Clear(InputOverride.MoveChannel);
                    throw new BridgeException("not_in_world", "The world was closed while moving.");
                }

                double dx = targetX - now.Position.x;
                double dz = targetZ - now.Position.z;
                double remaining = Distance(dx, dz);
                if (remaining < best - StuckProgress)
                {
                    best = remaining;
                    bestAtMs = watch.ElapsedMilliseconds;
                }

                string reason = null;
                if (generation != moveGeneration) reason = "interrupted";
                else if (remaining <= tolerance) reason = "arrived";
                else if (watch.ElapsedMilliseconds - bestAtMs >= StuckAfterMs) reason = "stuck";
                else if (watch.ElapsedMilliseconds >= timeoutMs) reason = "timeout";

                if (reason == null)
                {
                    InputOverride.Set(InputOverride.MoveChannel, InputOverride.MoveOps((float)(dx / remaining), (float)(dz / remaining)));
                    return null;
                }

                if (reason != "interrupted") InputOverride.Clear(InputOverride.MoveChannel);
                var result = new Dictionary<string, object>();
                result["arrived"] = reason == "arrived";
                result["reason"] = reason;
                result["position"] = Vec(now.Position.x, now.Position.y, now.Position.z);
                result["distanceRemaining"] = Math.Round(remaining, 3);
                return result;
            }, () =>
            {
                if (generation == moveGeneration) InputOverride.Clear(InputOverride.MoveChannel);
            });
            return null;
        }

        private static double Distance(double dx, double dz)
        {
            return Math.Sqrt(dx * dx + dz * dz);
        }

        // ---- Actions: EXPERIMENTAL -----------------------------------------------------------
        // Everything below drives ClientInput members that the SDK examples do not show. The
        // names tried are listed in GameNames; nothing here has been run against the real game.

        private static void RegisterActions(BridgeServer server)
        {
            server.Register("player.act", Act);
            server.Register("input.raw", RawInput);
            server.Register("input.schema", InputSchema);
        }

        private static object Act(Args args, CommandContext context)
        {
            PlayerInfo player = GameAccess.RequirePlayer();
            string action = args.String("action", null);
            long durationMs = Math.Max(50, Math.Min(args.Int("durationMs", 300), 5000));
            var warnings = new List<object>();
            var ops = new List<InputOp>();

            if (action == "mine") AddButton(ops, action, GameNames.PrimaryHeld, GameNames.PrimaryPressed, GameNames.PrimaryFields);
            else if (action == "place") AddButton(ops, action, GameNames.SecondaryHeld, GameNames.SecondaryPressed, GameNames.SecondaryFields);
            else if (action == "interact") AddButton(ops, action, GameNames.UseObjectHeld, GameNames.UseObjectPressed, GameNames.UseObjectFields);
            else throw new BridgeException("invalid_params", "'action' must be mine, place or interact");

            Args target = args.Object("target");
            if (target != null)
            {
                double dx = target.Number("x") - player.Position.x;
                double dz = target.Number("z") - player.Position.z;
                double length = Distance(dx, dz);
                FieldInfo aim = InputOverride.FindField(GameNames.AimFields);
                if (aim == null)
                    warnings.Add("No aim field found on ClientInput, so the action uses the direction the player already faces.");
                else if (length > 1e-6)
                    ops.Add(InputOverride.FieldOp(aim, InputOverride.GroundDirection(aim, (float)(dx / length), (float)(dz / length))));
            }

            if (args.Has("slot"))
            {
                FieldInfo slot = InputOverride.FindField(GameNames.SlotFields);
                if (slot == null) warnings.Add("No equipped-slot field found on ClientInput, so the currently equipped item is used.");
                else ops.Add(InputOverride.FieldOp(slot, args.Number("slot")));
            }

            var applied = new List<object>();
            foreach (var op in ops) applied.Add(op.Description + (op.Once ? " (first frame)" : ""));
            return HoldOps(context, InputOverride.ActChannel, ops, durationMs, result =>
            {
                result["action"] = action;
                result["applied"] = applied;
                result["warnings"] = warnings;
            });
        }

        /// <summary>
        /// Adds the op(s) that hold a logical button: preferably through a SetButton(enum, bool)
        /// style method, otherwise through a plain bool field.
        /// </summary>
        private static void AddButton(List<InputOp> ops, string action, string[] held, string[] pressed, string[] boolFields)
        {
            const BindingFlags members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (var method in InputOverride.InputType.GetMethods(members))
            {
                var parameters = method.GetParameters();
                if (parameters.Length != 2 || !parameters[0].ParameterType.IsEnum || parameters[1].ParameterType != typeof(bool)) continue;
                if (Array.FindIndex(GameNames.SetButtonMethods, name => string.Equals(name, method.Name, StringComparison.OrdinalIgnoreCase)) < 0) continue;

                string heldName = FirstEnumName(parameters[0].ParameterType, held);
                string pressedName = FirstEnumName(parameters[0].ParameterType, pressed);
                if (heldName == null && pressedName == null) continue;
                if (pressedName != null)
                {
                    var press = InputOverride.CallOp(method.Name, new List<object> { pressedName, true });
                    press.Once = true;
                    ops.Add(press);
                }
                if (heldName != null) ops.Add(InputOverride.CallOp(method.Name, new List<object> { heldName, true }));
                return;
            }

            FieldInfo field = InputOverride.FindField(boolFields);
            if (field != null && field.FieldType == typeof(bool))
            {
                ops.Add(InputOverride.FieldOp(field, true));
                return;
            }

            throw new BridgeException("unsupported",
                "Could not find how to press the button for '" + action + "' on ClientInput. Call get_input_schema to see its real " +
                "members, try them with raw_input, then update GameNames.cs. " + InputOverride.DescribeMembers());
        }

        private static string FirstEnumName(Type enumType, string[] candidates)
        {
            foreach (var candidate in candidates)
            {
                foreach (var name in Enum.GetNames(enumType))
                {
                    if (string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase)) return name;
                }
            }
            return null;
        }

        private static object RawInput(Args args, CommandContext context)
        {
            GameAccess.RequirePlayer();
            List<object> rawOps = args.List("ops");
            if (rawOps == null || rawOps.Count == 0) throw new BridgeException("invalid_params", "'ops' must be a non-empty array");
            long durationMs = Math.Max(50, Math.Min(args.Int("durationMs", 200), 5000));

            var ops = new List<InputOp>();
            var applied = new List<object>();
            foreach (var raw in rawOps)
            {
                var op = new Args(raw as Dictionary<string, object>);
                InputOp built;
                if (op.Has("field")) built = InputOverride.FieldOp(op.String("field", null), op.Raw("value"));
                else if (op.Has("call")) built = InputOverride.CallOp(op.String("call", null), op.List("args"));
                else throw new BridgeException("invalid_params", "Each op needs 'field' or 'call'");
                ops.Add(built);
                applied.Add(built.Description);
            }

            return HoldOps(context, InputOverride.RawChannel, ops, durationMs, result => result["applied"] = applied);
        }

        private static object HoldOps(CommandContext context, string channel, List<InputOp> ops, long durationMs,
            Action<Dictionary<string, object>> describe)
        {
            // Taking the channel replaces whatever an earlier request was holding on it. That
            // request notices the generation change and must leave the channel alone.
            int generation = HoldGeneration(channel) + 1;
            holdGenerations[channel] = generation;
            InputOverride.LastError = null;
            InputOverride.Set(channel, ops);
            var watch = Stopwatch.StartNew();
            context.Defer(() =>
            {
                bool interrupted = generation != HoldGeneration(channel);
                if (!interrupted && watch.ElapsedMilliseconds < durationMs) return null;
                if (!interrupted) InputOverride.Clear(channel);
                var result = new Dictionary<string, object>();
                result["durationMs"] = interrupted ? watch.ElapsedMilliseconds : durationMs;
                describe(result);
                if (interrupted) result["interrupted"] = true;
                else if (InputOverride.LastError != null) result["inputError"] = InputOverride.LastError;
                return result;
            }, () =>
            {
                if (generation == HoldGeneration(channel)) InputOverride.Clear(channel);
            });
            return null;
        }

        private static object InputSchema(Args args, CommandContext context)
        {
            PlayerInfo player;
            if (!GameAccess.TryGetPlayer(out player)) return InputOverride.Schema(null);

            // Ask the injection system for a copy of this frame's real input, so the caller can see
            // which members change while a key is physically held. Give up after a short wait.
            InputOverride.Snapshot = null;
            InputOverride.SnapshotRequested = true;
            var watch = Stopwatch.StartNew();
            context.Defer(() =>
            {
                if (InputOverride.Snapshot == null && watch.ElapsedMilliseconds < 500) return null;
                InputOverride.SnapshotRequested = false;
                return InputOverride.Schema(InputOverride.Snapshot);
            }, () => InputOverride.SnapshotRequested = false);
            return null;
        }
    }
}
