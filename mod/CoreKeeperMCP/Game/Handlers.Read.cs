using System;
using System.Collections.Generic;
using System.Globalization;
using CoreKeeperMCP.Bridge;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;

namespace CoreKeeperMCP.Game
{
    /// <summary>Bridge methods that only read game state.</summary>
    internal static partial class Handlers
    {
        public const string ModVersion = "0.1.0";

        private static World queryWorld;
        private static EntityQuery objectQuery;

        public static void Register(BridgeServer server)
        {
            server.Register("status", (args, context) => Status(server));
            server.Register("player.get", (args, context) => PlayerGet());
            server.Register("player.inventory", (args, context) => PlayerInventory());
            server.Register("world.tiles", (args, context) => WorldTiles(args));
            server.Register("world.entities", (args, context) => WorldEntities(args));
            server.Register("entity.inspect", (args, context) => EntityInspect(args));
            RegisterMovement(server);
            RegisterActions(server);
        }

        private static Dictionary<string, object> Vec(double x, double y, double z)
        {
            var result = new Dictionary<string, object>();
            result["x"] = Math.Round(x, 3);
            result["y"] = Math.Round(y, 3);
            result["z"] = Math.Round(z, 3);
            return result;
        }

        private static Dictionary<string, object> Tile(int x, int z)
        {
            var result = new Dictionary<string, object>();
            result["x"] = x;
            result["z"] = z;
            return result;
        }

        private static object Status(BridgeServer server)
        {
            PlayerInfo player;
            bool inWorld = GameAccess.TryGetPlayer(out player);
            var result = new Dictionary<string, object>();
            result["inWorld"] = inWorld;
            result["modVersion"] = ModVersion;
            result["protocol"] = BridgeServer.ProtocolVersion;
            result["methods"] = new List<string>(server.Methods);
            if (inWorld) result["isHost"] = GameAccess.IsHost();
            return result;
        }

        private static object PlayerGet()
        {
            PlayerInfo player = GameAccess.RequirePlayer();
            var notes = new List<object>();
            var result = new Dictionary<string, object>();
            result["position"] = Vec(player.Position.x, player.Position.y, player.Position.z);
            result["tile"] = Tile(Mathf.RoundToInt(player.Position.x), Mathf.RoundToInt(player.Position.z));
            result["entity"] = StructJson.FormatEntity(player.Entity.Index, player.Entity.Version);

            EntityManager entityManager = GameAccess.RequireClientWorld().EntityManager;
            object health = EcsReflection.TryReadComponent(entityManager, player.Entity, GameNames.HealthComponent);
            result["health"] = StructJson.ReadField(health, GameNames.HealthFields);
            result["maxHealth"] = StructJson.ReadField(health, GameNames.MaxHealthFields);
            if (health == null)
            {
                notes.Add("Health unavailable: the player has no readable '" + GameNames.HealthComponent +
                          "' component. Use inspect_entity to find the right one.");
            }
            if (notes.Count > 0) result["notes"] = notes;
            return result;
        }

        private static object PlayerInventory()
        {
            PlayerInfo player = GameAccess.RequirePlayer();
            EntityManager entityManager = GameAccess.RequireClientWorld().EntityManager;
            Type elementType = EcsReflection.FindType(GameNames.InventoryBuffer);
            if (elementType == null || !EcsReflection.Has(entityManager, player.Entity, elementType))
            {
                throw new BridgeException("unsupported",
                    "The player has no '" + GameNames.InventoryBuffer + "' buffer. Use inspect_entity with id \"player\" to find " +
                    "the inventory buffer, then update GameNames.InventoryBuffer.");
            }

            Array elements = EcsReflection.ReadBuffer(entityManager, player.Entity, elementType);
            var slots = new List<object>();
            for (int i = 0; i < elements.Length; i++)
            {
                object element = elements.GetValue(i);
                // The item is either nested in a field or the element itself.
                object item = StructJson.ReadField(element, new[] { GameNames.InventoryItemField }) ?? element;
                object id = StructJson.ReadField(item, GameNames.ItemIdFields);
                if (id == null) continue;
                string name = id.ToString();
                if (name == GameNames.EmptyItemName || name == "0") continue;

                var slot = new Dictionary<string, object>();
                slot["slot"] = i;
                slot["name"] = name;
                slot["objectId"] = id is Enum ? Convert.ToInt32(id, CultureInfo.InvariantCulture) : id;
                slot["amount"] = StructJson.ReadField(item, GameNames.ItemAmountFields);
                slot["variation"] = StructJson.ReadField(item, GameNames.ItemVariationFields);
                slots.Add(slot);
            }

            var result = new Dictionary<string, object>();
            result["size"] = elements.Length;
            result["slots"] = slots;
            return result;
        }

        private static object WorldTiles(Args args)
        {
            PlayerInfo player = GameAccess.RequirePlayer();
            int radius = Math.Max(1, Math.Min(args.Int("radius", 8), 24));
            Args center = args.Object("center");
            int centerX = center != null ? (int)Math.Round(center.Number("x")) : Mathf.RoundToInt(player.Position.x);
            int centerZ = center != null ? (int)Math.Round(center.Number("z")) : Mathf.RoundToInt(player.Position.z);
            int size = radius * 2 + 1;

            var types = new List<string>();
            var grid = new List<object>(size * size);
            GameAccess.ReadTopTiles(centerX - radius, centerZ - radius, size, size, types, grid);

            var result = new Dictionary<string, object>();
            result["origin"] = Tile(centerX - radius, centerZ - radius);
            result["width"] = size;
            result["height"] = size;
            result["types"] = types;
            result["grid"] = grid;
            return result;
        }

        private sealed class Candidate
        {
            public Entity Entity;
            public ObjectDataCD Data;
            public Vector3 Position;
            public double Distance;
        }

        private static object WorldEntities(Args args)
        {
            PlayerInfo player = GameAccess.RequirePlayer();
            World world = GameAccess.RequireClientWorld();
            EntityManager entityManager = world.EntityManager;
            double radius = Math.Max(1, Math.Min(args.Number("radius", 16), 64));
            int limit = Math.Max(1, Math.Min(args.Int("limit", 50), 200));
            string filter = args.String("nameContains", null);
            Args center = args.Object("center");
            double centerX = center != null ? center.Number("x") : player.Position.x;
            double centerZ = center != null ? center.Number("z") : player.Position.z;

            if (queryWorld != world)
            {
                // SDK: SystemExample.cs queries ObjectDataCD together with LocalTransform.
                objectQuery = entityManager.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>());
                queryWorld = world;
            }

            NativeArray<Entity> entities = objectQuery.ToEntityArray(Allocator.Temp);
            NativeArray<ObjectDataCD> objects = objectQuery.ToComponentDataArray<ObjectDataCD>(Allocator.Temp);
            NativeArray<LocalTransform> transforms = objectQuery.ToComponentDataArray<LocalTransform>(Allocator.Temp);

            var matches = new List<Candidate>();
            for (int i = 0; i < entities.Length; i++)
            {
                if (entities[i] == player.Entity) continue;
                var position = transforms[i].Position;
                double dx = position.x - centerX;
                double dz = position.z - centerZ;
                double distance = Math.Sqrt(dx * dx + dz * dz);
                if (distance > radius) continue;
                if (filter != null && objects[i].objectID.ToString().IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;

                var candidate = new Candidate();
                candidate.Entity = entities[i];
                candidate.Data = objects[i];
                candidate.Position = new Vector3(position.x, position.y, position.z);
                candidate.Distance = distance;
                matches.Add(candidate);
            }
            entities.Dispose();
            objects.Dispose();
            transforms.Dispose();

            matches.Sort((a, b) => a.Distance.CompareTo(b.Distance));

            var list = new List<object>();
            for (int i = 0; i < matches.Count && i < limit; i++) list.Add(DescribeEntity(entityManager, matches[i]));

            var result = new Dictionary<string, object>();
            result["entities"] = list;
            result["total"] = matches.Count;
            result["truncated"] = matches.Count > limit;
            return result;
        }

        private static Dictionary<string, object> DescribeEntity(EntityManager entityManager, Candidate candidate)
        {
            var entry = new Dictionary<string, object>();
            entry["id"] = StructJson.FormatEntity(candidate.Entity.Index, candidate.Entity.Version);
            entry["name"] = candidate.Data.objectID.ToString(); // SDK: SystemExample.cs (objectData.objectID)
            entry["objectId"] = Convert.ToInt32(candidate.Data.objectID, CultureInfo.InvariantCulture);
            entry["position"] = Vec(candidate.Position.x, candidate.Position.y, candidate.Position.z);
            entry["distance"] = Math.Round(candidate.Distance, 2);

            object amount = StructJson.ReadField(candidate.Data, GameNames.ItemAmountFields);
            if (amount != null) entry["amount"] = amount;

            var tags = new List<object>();
            for (int i = 0; i < GameNames.TagComponents.GetLength(0); i++)
            {
                Type tagType = EcsReflection.FindType(GameNames.TagComponents[i, 0]);
                if (tagType != null && EcsReflection.Has(entityManager, candidate.Entity, tagType)) tags.Add(GameNames.TagComponents[i, 1]);
            }
            entry["tags"] = tags;

            object health = EcsReflection.TryReadComponent(entityManager, candidate.Entity, GameNames.HealthComponent);
            if (health != null)
            {
                entry["health"] = StructJson.ReadField(health, GameNames.HealthFields);
                entry["maxHealth"] = StructJson.ReadField(health, GameNames.MaxHealthFields);
            }

            object faction = StructJson.ReadField(
                EcsReflection.TryReadComponent(entityManager, candidate.Entity, GameNames.FactionComponent), GameNames.FactionFields);
            if (faction != null) entry["faction"] = faction.ToString();
            return entry;
        }

        private static Entity ResolveEntity(EntityManager entityManager, string id)
        {
            if (id == "player") return GameAccess.RequirePlayer().Entity;
            string[] parts = id.Split(':');
            int index, version;
            if (parts.Length != 2 ||
                !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out index) ||
                !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out version))
            {
                throw new BridgeException("invalid_params", "Entity id must be \"player\" or \"index:version\"");
            }
            var entity = new Entity();
            entity.Index = index;
            entity.Version = version;
            if (!entityManager.Exists(entity)) throw new BridgeException("not_found", "No entity with id '" + id + "' (it may have despawned).");
            return entity;
        }

        private static object EntityInspect(Args args)
        {
            EntityManager entityManager = GameAccess.RequireClientWorld().EntityManager;
            string id = args.String("id", "player");
            Entity entity = ResolveEntity(entityManager, id);
            string componentName = args.String("component", null);

            var result = new Dictionary<string, object>();
            result["id"] = id;
            if (componentName == null)
            {
                result["components"] = EcsReflection.ComponentNames(entityManager, entity);
                return result;
            }

            Type type = EcsReflection.FindType(componentName);
            if (type == null || !EcsReflection.Has(entityManager, entity, type))
                throw new BridgeException("not_found", "Entity has no readable component '" + componentName + "'.");

            result["component"] = type.Name;
            var componentType = ComponentType.ReadOnly(type);
            if (componentType.IsBuffer)
            {
                Array elements = EcsReflection.ReadBuffer(entityManager, entity, type);
                result["kind"] = "buffer";
                result["length"] = elements.Length;
                result["data"] = StructJson.ToJson(elements);
            }
            else if (componentType.IsZeroSized)
            {
                result["kind"] = "tag";
                result["data"] = new Dictionary<string, object>();
            }
            else
            {
                result["kind"] = "component";
                result["data"] = StructJson.ToJson(EcsReflection.ReadComponent(entityManager, entity, type));
            }
            return result;
        }
    }
}
