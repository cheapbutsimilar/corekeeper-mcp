using CoreKeeperMCP.Bridge;
using PugMod;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using UnityEngine;

namespace CoreKeeperMCP.Game
{
    internal struct PlayerInfo
    {
        public Vector3 Position;
        public Entity Entity;
    }

    /// <summary>
    /// The only place (together with InputInjectionSystem and the entity scan) that calls game
    /// API directly. Every call here mirrors a line in the official Mod SDK examples; the source
    /// example is named next to each one.
    /// </summary>
    internal static class GameAccess
    {
        public static bool TryGetPlayer(out PlayerInfo info)
        {
            info = default(PlayerInfo);
            if (Manager.main == null) return false;
            var player = Manager.main.player; // SDK: SpawnStuffFromTiles.cs
            if (player == null) return false;
            info.Position = player.WorldPosition; // SDK: MyNewCommand.cs
            info.Entity = player.entity; // SDK: TeleportAfterEating.cs
            return true;
        }

        public static PlayerInfo RequirePlayer()
        {
            PlayerInfo info;
            if (!TryGetPlayer(out info))
                throw new BridgeException("not_in_world", "No world is loaded. Load a world in Core Keeper first.");
            return info;
        }

        /// <summary>The NetCode client world, where the local player's entity and nearby ghosts live.</summary>
        public static World RequireClientWorld()
        {
            foreach (var world in World.All)
            {
                if (world.IsCreated && world.IsClient() && !world.IsThinClient()) return world;
            }
            throw new BridgeException("not_in_world", "No client world exists yet. Load a world in Core Keeper first.");
        }

        public static bool IsHost()
        {
            return API.Server.World != null; // SDK: SpawnStuffFromTiles.cs
        }

        /// <summary>Asks the server to teleport the local player. SDK: TeleportAfterEating.cs</summary>
        public static void Teleport(float x, float z)
        {
            var player = Manager.main.player;
            player.QueueInputAction(new UIInputActionData
            {
                action = UIInputAction.Teleport,
                position = new float2(x, z),
            });
        }

        /// <summary>
        /// Fills <paramref name="grid"/> (row-major, first row = lowest z) with indices into
        /// <paramref name="types"/>. SDK: TeleportAfterEating.cs (GetTileLayerLookup / GetTopTile / tileType)
        /// </summary>
        public static void ReadTopTiles(int originX, int originZ, int width, int height,
            System.Collections.Generic.List<string> types, System.Collections.Generic.List<object> grid)
        {
            var lookup = Manager.multiMap.GetTileLayerLookup();
            var indexByName = new System.Collections.Generic.Dictionary<string, int>();
            for (int z = originZ; z < originZ + height; z++)
            {
                for (int x = originX; x < originX + width; x++)
                {
                    string name = lookup.GetTopTile(new int2(x, z)).tileType.ToString();
                    int index;
                    if (!indexByName.TryGetValue(name, out index))
                    {
                        index = types.Count;
                        types.Add(name);
                        indexByName[name] = index;
                    }
                    grid.Add(index);
                }
            }
        }
    }
}
