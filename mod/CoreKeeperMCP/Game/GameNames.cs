namespace CoreKeeperMCP.Game
{
    /// <summary>
    /// Every game-internal name that the mod looks up BY STRING at runtime.
    ///
    /// None of these appear in the official Mod SDK examples, so they are best guesses that have
    /// NOT been checked against a real game build. A wrong name never breaks compilation or the
    /// other tools: the affected value is simply reported as unavailable, with a note. To find the
    /// real names in a running game use the inspect_entity and get_input_schema tools, then fix
    /// them here.
    /// </summary>
    internal static class GameNames
    {
        // --- Components on the player / creatures -------------------------------------------
        public const string HealthComponent = "HealthCD";
        public static readonly string[] HealthFields = { "health", "currentHealth" };
        public static readonly string[] MaxHealthFields = { "maxHealth", "maxHealthValue" };

        public const string FactionComponent = "FactionCD";
        public static readonly string[] FactionFields = { "faction", "originalFaction" };

        // --- Inventory ----------------------------------------------------------------------
        public const string InventoryBuffer = "ContainedObjectsBuffer";
        /// <summary>Field of a buffer element that holds the item (an ObjectDataCD-like struct).</summary>
        public const string InventoryItemField = "objectData";
        public static readonly string[] ItemIdFields = { "objectID" };
        public static readonly string[] ItemAmountFields = { "amount" };
        public static readonly string[] ItemVariationFields = { "variation" };
        /// <summary>Enum name used for an empty slot.</summary>
        public const string EmptyItemName = "None";

        // --- Tags reported by scan_entities: component type name -> tag ----------------------
        // CattleCD and PlayerGhost are used in the SDK's own SystemExample.cs; the rest are guesses.
        public static readonly string[,] TagComponents =
        {
            { "CattleCD", "cattle" },
            { "PlayerGhost", "player" },
            { "EnemyCD", "enemy" },
            { "PickUpObjectCD", "pickup" },
            { "InteractableCD", "interactable" },
            { "PlantCD", "plant" },
            { "MerchantCD", "merchant" },
        };

        // --- ClientInput (per-tick player input) --------------------------------------------
        /// <summary>Confirmed by the SDK's SystemExample.cs.</summary>
        public const string MoveField = "movementDirection";
        public static readonly string[] AimFields = { "aimDirection", "targetingDirection", "lookDirection", "facingDirection" };
        public static readonly string[] SlotFields = { "equippedSlotIndex", "equippedSlot", "equipmentSlotIndex", "selectedSlotIndex" };
        /// <summary>Methods shaped like (enum button, bool value) that set a button flag.</summary>
        public static readonly string[] SetButtonMethods = { "SetButtonState", "SetButton", "SetInputButton" };

        // For each action: button enum value names to try, then plain bool field names to try.
        public static readonly string[] PrimaryHeld = { "Interact_HeldDown", "InteractHeldDown", "Interact" };
        public static readonly string[] PrimaryPressed = { "Interact_Pressed", "InteractPressed" };
        public static readonly string[] PrimaryFields = { "interactHeldDown", "interactIsHeldDown", "interact" };

        public static readonly string[] SecondaryHeld = { "SecondInteract_HeldDown", "SecondInteractHeldDown", "SecondInteract" };
        public static readonly string[] SecondaryPressed = { "SecondInteract_Pressed", "SecondInteractPressed" };
        public static readonly string[] SecondaryFields = { "secondInteractHeldDown", "secondInteractIsHeldDown", "secondInteract" };

        public static readonly string[] UseObjectHeld = { "InteractWithObject_HeldDown", "InteractWithObjectHeldDown", "InteractWithObject" };
        public static readonly string[] UseObjectPressed = { "InteractWithObject_Pressed", "InteractWithObjectPressed" };
        public static readonly string[] UseObjectFields = { "interactWithObject", "interactWithObjectPressed" };
    }
}
