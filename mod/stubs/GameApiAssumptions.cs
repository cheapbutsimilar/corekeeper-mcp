// TEST-ONLY stand-ins for the Core Keeper game API. NOT shipped with the mod.
//
// This file doubles as the list of everything the mod assumes about the game:
//
//   [SDK]   The member is used the same way in the official Mod SDK examples
//           (Assets/Examples.zip in Pugstorm/CoreKeeperModSDK), so it should compile.
//           The mod calls these directly.
//   [GUESS] Not shown in any SDK example. The mod only looks these up by name at runtime
//           (see Game/GameNames.cs), so a wrong guess degrades one feature instead of
//           breaking the build. The shapes below exist to test that lookup logic and are
//           NOT evidence of what the real game looks like.
//
// None of it has been compiled or run against the real game assemblies.
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace PugMod
{
    // [SDK] every example mod implements exactly these five methods.
    public interface IMod
    {
        void EarlyInit();
        void Init();
        void Shutdown();
        void ModObjectLoaded(UnityEngine.Object obj);
        void Update();
    }

    public static class API
    {
        // [SDK] SpawnStuffFromTiles.cs: `if (API.Server.World != null)`
        public static class Server
        {
            public static World World;
        }
    }
}

namespace PugTilemap
{
    // [SDK] TeleportAfterEating.cs uses TileType.none / water / pit. Other members are illustrative.
    public enum TileType { none, ground, wall, water, pit, ore }
}

// [SDK] SpawnStuffFromTiles.cs: `Manager.main.player`; TeleportAfterEating.cs: `Manager.multiMap.GetTileLayerLookup()`
public class Manager
{
    public static Manager main;
    public static MultiMap multiMap;
    public PlayerController player;
}

public class PlayerController
{
    public Vector3 WorldPosition; // [SDK] MyNewCommand.cs: `Vector3 position = player.WorldPosition;`
    public Entity entity; // [SDK] TeleportAfterEating.cs: `equipmentUpdateAspect.entity != player.entity`
    public UIInputActionData? StubQueuedAction;

    // [SDK] TeleportAfterEating.cs
    public void QueueInputAction(UIInputActionData action) { StubQueuedAction = action; }
}

public enum UIInputAction { None, Teleport } // [SDK] UIInputAction.Teleport

public struct UIInputActionData
{
    public UIInputAction action; // [SDK]
    public float2 position; // [SDK] assigned from a float2 in TeleportAfterEating.cs
}

public delegate PugTilemap.TileType StubTileSource(int x, int z);

public class MultiMap
{
    public StubTileSource StubTiles;
    public TileLayerLookup GetTileLayerLookup() { return new TileLayerLookup { Tiles = StubTiles }; } // [SDK]
}

public struct TileLayerLookup
{
    public StubTileSource Tiles;
    public TileInfo GetTopTile(int2 position) { return new TileInfo { tileType = Tiles(position.x, position.y) }; } // [SDK]
}

public struct TileInfo
{
    public PugTilemap.TileType tileType; // [SDK] `GetTopTile(...).tileType`
}

public enum ObjectID { None = 0, Player = 1, Cow = 100, SlimeBlob = 200, WoodPickaxe = 300, Torch = 301, WallDirtBlock = 302 } // [SDK] ObjectID.Cow

public struct ObjectDataCD : IComponentData
{
    public ObjectID objectID; // [SDK] SystemExample.cs: `objectData.objectID != ObjectID.Cow`
    public int amount; // [GUESS]
    public int variation; // [GUESS]
}

public struct CattleCD : IComponentData { } // [SDK] SystemExample.cs: WithAll<CattleCD>()

// [SDK] SystemExample.cs casts between these two with UnsafeUtility.As and reads `movementDirection`.
// Every other member of ClientInput is a [GUESS].
public struct ClientInputData : IComponentData
{
    public float2 a;
    public float2 b;
    public int c;
    public uint d;
}

public enum CommandInputButtonStateNames // [GUESS]
{
    Interact_Pressed,
    Interact_HeldDown,
    SecondInteract_Pressed,
    SecondInteract_HeldDown,
    InteractWithObject_Pressed,
}

public struct ClientInput
{
    public float2 movementDirection; // [SDK] name only; the type is detected at runtime
    public float2 aimDirection; // [GUESS]
    public int equippedSlotIndex; // [GUESS]
    public uint buttons; // [GUESS]

    public void SetButtonState(CommandInputButtonStateNames button, bool value) // [GUESS]
    {
        uint bit = 1u << (int)button;
        buttons = value ? buttons | bit : buttons & ~bit;
    }

    public bool IsButtonStateSet(CommandInputButtonStateNames button) { return (buttons & (1u << (int)button)) != 0; } // [GUESS]
}

// [SDK] SystemExample.cs: [UpdateInGroup(typeof(RunSimulationSystemGroup), OrderLast = true)], [UpdateAfter(typeof(SendClientInputSystem))]
public class RunSimulationSystemGroup { }
public class SendClientInputSystem { }

public struct HealthCD : IComponentData // [GUESS]
{
    public int health;
    public int maxHealth;
}

public enum FactionID { Player, Enemy, Neutral } // [GUESS]

public struct FactionCD : IComponentData // [GUESS]
{
    public FactionID faction;
}

public struct ContainedObjectsBuffer : IBufferElementData // [GUESS]
{
    public ObjectDataCD objectData;
}
