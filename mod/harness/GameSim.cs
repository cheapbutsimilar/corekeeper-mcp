using System;
using System.Diagnostics;
using System.Threading;
using CoreKeeperMCP.Game;
using PugTilemap;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;
using UnityEngine;

namespace CoreKeeperMCP.Harness
{
    /// <summary>What the simulated game saw in the player's input; read by tests through inspect_entity.</summary>
    public struct SimDebugCD : IComponentData
    {
        public uint buttonsSeen;
        public float aimX;
        public float aimY;
        public int slot;
    }

    /// <summary>
    /// Runs the real mod (CoreKeeperMcpMod and everything under mod/CoreKeeperMCP) against the
    /// stub game API in mod/stubs, with a toy main loop. This checks the mod's own logic end to
    /// end; it cannot tell whether the stubs match the real game.
    /// </summary>
    public static class GameSim
    {
        private const float WalkSpeed = 6f; // tiles per second

        private static TileType TileAt(int x, int z)
        {
            int edge = Math.Max(Math.Abs(x), Math.Abs(z));
            if (edge > 12) return TileType.none;
            if (edge == 12) return TileType.wall;
            if (x == 5 && Math.Abs(z) <= 2) return z == 0 ? TileType.ore : TileType.wall;
            if (x <= -6 && x >= -8 && z <= -6 && z >= -8) return TileType.water;
            return TileType.ground;
        }

        private static bool Blocked(float x, float z)
        {
            return TileAt((int)Math.Round(x), (int)Math.Round(z)) != TileType.ground;
        }

        private static ContainedObjectsBuffer Item(ObjectID id, int amount)
        {
            return new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = id, amount = amount } };
        }

        public static int Run()
        {
            // A server world first, so picking "the client world" is actually exercised.
            new World("ServerWorld", false);
            var world = new World("ClientWorld", true);

            Entity playerEntity = world.StubCreateEntity(
                new ObjectDataCD { objectID = ObjectID.Player, amount = 1 },
                new LocalTransform { Scale = 1 },
                new HealthCD { health = 87, maxHealth = 100 },
                new FactionCD { faction = FactionID.Player },
                new ClientInputData(),
                new GhostOwnerIsLocal(),
                new SimDebugCD(),
                new[] { Item(ObjectID.WoodPickaxe, 1), Item(ObjectID.Torch, 20), Item(ObjectID.None, 0), Item(ObjectID.WallDirtBlock, 50) });
            world.StubCreateEntity(
                new ObjectDataCD { objectID = ObjectID.Cow, amount = 1 },
                new LocalTransform { Position = new float3(3, 0, 2), Scale = 1 },
                new HealthCD { health = 40, maxHealth = 40 },
                new CattleCD());
            world.StubCreateEntity(
                new ObjectDataCD { objectID = ObjectID.SlimeBlob, amount = 1 },
                new LocalTransform { Position = new float3(-4, 0, 5), Scale = 1 },
                new HealthCD { health = 30, maxHealth = 30 },
                new FactionCD { faction = FactionID.Enemy });
            world.StubCreateEntity(
                new ObjectDataCD { objectID = ObjectID.Torch, amount = 3 },
                new LocalTransform { Position = new float3(40, 0, 40), Scale = 1 });

            var player = new PlayerController { entity = playerEntity };
            Manager.main = new Manager { player = player };
            Manager.multiMap = new MultiMap { StubTiles = TileAt };

            Environment.SetEnvironmentVariable("CKMCP_PORT", "0");
            var mod = new CoreKeeperMcpMod();
            mod.EarlyInit();
            mod.Init();
            var injection = new McpInputInjectionSystem();
            injection.StubCreate(world);

            // CoreKeeperMcpMod logs "bridge listening on 127.0.0.1:<port>" to stderr; the test reads it there.
            Console.WriteLine("READY");
            Console.Out.Flush();

            EntityManager entityManager = world.EntityManager;
            var clock = Stopwatch.StartNew();
            double last = 0;
            while (true)
            {
                double now = clock.Elapsed.TotalSeconds;
                float dt = (float)(now - last);
                last = now;

                // 1. The game gathers this frame's input (nothing is physically pressed here).
                entityManager.SetComponentData(playerEntity, new ClientInputData());

                // 2. IMod.Update() on the main thread, then the ECS systems.
                mod.Update();
                injection.StubUpdate();

                // 3. The game consumes the input.
                ClientInputData data = entityManager.GetComponentData<ClientInputData>(playerEntity);
                ClientInput input = UnsafeUtility.As<ClientInputData, ClientInput>(ref data);

                if (player.StubQueuedAction.HasValue && player.StubQueuedAction.Value.action == UIInputAction.Teleport)
                {
                    player.WorldPosition = new Vector3(player.StubQueuedAction.Value.position.x, 0, player.StubQueuedAction.Value.position.y);
                    player.StubQueuedAction = null;
                }

                float nextX = player.WorldPosition.x + input.movementDirection.x * WalkSpeed * dt;
                float nextZ = player.WorldPosition.z + input.movementDirection.y * WalkSpeed * dt;
                if (!Blocked(nextX, player.WorldPosition.z)) player.WorldPosition.x = nextX;
                if (!Blocked(player.WorldPosition.x, nextZ)) player.WorldPosition.z = nextZ;
                entityManager.SetComponentData(playerEntity,
                    new LocalTransform { Position = new float3(player.WorldPosition.x, 0, player.WorldPosition.z), Scale = 1 });

                SimDebugCD debug = entityManager.GetComponentData<SimDebugCD>(playerEntity);
                debug.buttonsSeen |= input.buttons;
                if (input.aimDirection.x != 0 || input.aimDirection.y != 0)
                {
                    debug.aimX = input.aimDirection.x;
                    debug.aimY = input.aimDirection.y;
                }
                if (input.equippedSlotIndex != 0) debug.slot = input.equippedSlotIndex;
                entityManager.SetComponentData(playerEntity, debug);

                Thread.Sleep(5);
            }
        }
    }
}
