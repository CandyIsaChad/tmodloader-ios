using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using System.Collections;
using System.Linq.Expressions;
using System.Reflection;

namespace ManagedProbe;

/// <summary>
/// In-game ImGui-style debug/mod menu toggled with the F10 key (SDL_SCANCODE_F10).
/// Rendered directly in Terraria's SpriteBatch so it works seamlessly with the WiFi KBM bridge,
/// USB/Bluetooth KBM, and touch input.
///
/// Access policy:
/// - Singleplayer (Main.netMode == 0): Full access (Items, Player, World, NPCs, Buffs).
/// - Multiplayer  (Main.netMode == 1): Item Spawner only; all other tabs/cheats are locked off.
/// </summary>
public static class IosDebugMenu
{
    private enum DebugTab
    {
        Items = 0,
        Player = 1,
        World = 2,
        Npcs = 3,
        Buffs = 4,
    }

    private enum SourceFilter
    {
        All = 0,
        Modded = 1,
        Vanilla = 2,
    }

    private enum StackPreset
    {
        One = 0,
        Ten = 1,
        Max = 2,
    }

    private sealed class ItemEntry
    {
        public int Id;
        public string Name = string.Empty;
        public string ModName = "Vanilla";
        public bool IsModded;
        public int MaxStack = 1;
        public string SearchBlob = string.Empty;
    }

    private sealed class NpcEntry
    {
        public int Id;
        public string Name = string.Empty;
        public string ModName = "Vanilla";
        public bool IsModded;
        public bool IsBoss;
        public string SearchBlob = string.Empty;
    }

    private sealed class BuffEntry
    {
        public int Id;
        public string Name = string.Empty;
        public string ModName = "Vanilla";
        public bool IsModded;
        public bool IsDebuff;
        public string SearchBlob = string.Empty;
    }

    // =========================================================================
    // UI State
    // =========================================================================
    private static bool s_installed;
    private static bool s_visible;
    private static DebugTab s_tab = DebugTab.Items;
    private static bool s_prevToggleDown;
    private static bool s_prevEscapeDown;
    private static bool s_prevEnterDown;
    private static bool s_prevMouseLeft;
    private static bool s_prevMouseRight;

    // Window geometry (UI coordinates)
    private static int s_winX = -1;
    private static int s_winY = -1;
    private static int s_lastDrawMx = -1;
    private static int s_lastDrawMy = -1;
    private const int WinW = 640;
    private const int WinH = 470;
    private const int TitleH = 30;
    private const int TabBarH = 30;
    private const int FooterH = 26;
    private static bool s_dragging;
    private static int s_dragOffsetX;
    private static int s_dragOffsetY;

    // Search & list filters
    private static string s_itemSearch = string.Empty;
    private static string s_npcSearch = string.Empty;
    private static string s_buffSearch = string.Empty;
    private static bool s_searchFocused;
    private static SourceFilter s_itemSourceFilter = SourceFilter.All;
    private static StackPreset s_stackPreset = StackPreset.One;
    private static bool s_npcBossOnly;
    private static int s_itemScroll;
    private static int s_npcScroll;
    private static int s_buffScroll;

    // Singleplayer cheats (forcibly cleared when Main.netMode != 0)
    private static bool s_godMode;
    private static bool s_infFlight;
    private static bool s_infMana;
    private static bool s_noClip;
    private static bool s_freezeTime;
    private static double s_frozenTime;
    private static bool s_frozenDayTime = true;
    private static int s_speedMult = 1; // 1, 2, 3
    private static bool s_pendingCursorTeleport;

    // Status toast
    private static string s_statusText = string.Empty;
    private static long s_statusExpireTickMs;

    // Catalogs (built lazily in-world, cleared on ModLoader.Unload)
    private static readonly Dictionary<object, string> s_modNameCache = new();
    private static List<ItemEntry>? s_allItems;
    private static List<ItemEntry>? s_filteredItems;
    private static string s_lastItemQueryKey = string.Empty;

    private static List<NpcEntry>? s_allNpcs;
    private static List<NpcEntry>? s_filteredNpcs;
    private static string s_lastNpcQueryKey = string.Empty;

    private static List<BuffEntry>? s_allBuffs;
    private static List<BuffEntry>? s_filteredBuffs;
    private static string s_lastBuffQueryKey = string.Empty;

    private static int s_errorCount;
    private static Action<string>? s_log;

    // =========================================================================
    // Reflection & Compiled Fast Delegates
    // =========================================================================
    private static Type? s_mainType;
    private static Type? s_playerType;
    private static Type? s_itemType;
    private static Type? s_npcType;
    private static Type? s_projType;
    private static Type? s_entityType;
    private static Type? s_langType;
    private static Type? s_netMessageType;
    private static Type? s_playerInputType;
    private static Type? s_itemLoaderType;
    private static Type? s_npcLoaderType;
    private static Type? s_buffLoaderType;
    private static Type? s_contentSamplesType;
    private static Type? s_npcIdSetsType;
    private static Type? s_sandstormType;
    private static Type? s_soundEngineType;
    private static Type? s_soundIdType;

    // Main members
    private static FieldInfo? s_mainNetModeField;
    private static FieldInfo? s_mainGameMenuField;
    private static FieldInfo? s_mainGamePausedField;
    private static FieldInfo? s_mainDrawingChatField;
    private static FieldInfo? s_mainMyPlayerField;
    private static PropertyInfo? s_mainLocalPlayerProp;
    private static FieldInfo? s_mainMouseItemField;
    private static FieldInfo? s_mainMouseXField;
    private static FieldInfo? s_mainMouseYField;
    private static FieldInfo? s_mainMouseLeftField;
    private static FieldInfo? s_mainMouseRightField;
    private static FieldInfo? s_mainMouseLeftRelField;
    private static FieldInfo? s_mainMouseRightRelField;
    private static FieldInfo? s_mainScreenWField;
    private static FieldInfo? s_mainScreenHField;
    private static PropertyInfo? s_mainUiScaleProp;
    private static FieldInfo? s_mainUiScaleField;
    private static FieldInfo? s_mainKeyStateField;
    private static FieldInfo? s_mainInstanceField;
    private static FieldInfo? s_mainTimeField;
    private static FieldInfo? s_mainDayTimeField;
    private static FieldInfo? s_mainRainingField;
    private static FieldInfo? s_mainNpcArrayField;
    private static FieldInfo? s_mainProjArrayField;
    private static FieldInfo? s_mainItemArrayField;
    private static FieldInfo? s_mainDebuffArrayField;
    private static FieldInfo? s_mainItemAnimationsField;
    private static FieldInfo? s_mainMapField;
    private static FieldInfo? s_mainMaxTilesXField;
    private static FieldInfo? s_mainMaxTilesYField;
    private static FieldInfo? s_mainRefreshMapField;
    private static FieldInfo? s_mainUpdateMapField;
    private static FieldInfo? s_mainSpawnTileXField;
    private static FieldInfo? s_mainSpawnTileYField;
    private static FieldInfo? s_mainScreenPosField;
    private static PropertyInfo? s_mainMouseWorldProp;

    private static MethodInfo? s_mainGetInputTextMethod;
    private static MethodInfo? s_mainHandleImeMethod;
    private static MethodInfo? s_mainLoadItemMethod;
    private static MethodInfo? s_mainStartRainMethod;
    private static MethodInfo? s_mainStopRainMethod;

    // PlayerInput / MouseState
    private static FieldInfo? s_piMouseInfoField;
    private static PropertyInfo? s_piMouseInfoProp;
    private static PropertyInfo? s_msXProp;
    private static PropertyInfo? s_msYProp;
    private static FieldInfo? s_msXField;
    private static FieldInfo? s_msYField;
    private static FieldInfo? s_piMouseXField;
    private static PropertyInfo? s_piMouseXProp;
    private static FieldInfo? s_piMouseYField;
    private static PropertyInfo? s_piMouseYProp;
    private static FieldInfo? s_piScrollWheelUiField;
    private static PropertyInfo? s_piScrollWheelUiProp;
    private static FieldInfo? s_piWritingTextField;
    private static PropertyInfo? s_piWritingTextProp;
    private static MethodInfo? s_piLockScrollMethod;

    // Type-matched Assets / Textures / Fonts
    private static FieldInfo? s_magicPixelField;
    private static FieldInfo? s_itemTexArrayField;
    private static FieldInfo? s_mouseTextFontField;
    private static PropertyInfo? s_texAssetValueProp;
    private static PropertyInfo? s_texAssetIsLoadedProp;
    private static PropertyInfo? s_itemAssetValueProp;
    private static PropertyInfo? s_itemAssetIsLoadedProp;
    private static PropertyInfo? s_fontAssetValueProp;
    private static PropertyInfo? s_fontAssetIsLoadedProp;
    private static MethodInfo? s_drawAnimGetFrameMethod;
    private static FieldInfo? s_rectXField;
    private static FieldInfo? s_rectYField;
    private static FieldInfo? s_rectWField;
    private static FieldInfo? s_rectHField;
    private static PropertyInfo? s_texWProp;
    private static PropertyInfo? s_texHProp;

    // Keyboard & Keys
    private static MethodInfo? s_kbIsKeyDownMethod;
    private static object? s_keyToggle;
    private static object? s_keyEscape;
    private static object? s_keyEnter;
    private static object? s_keyShiftLeft;

    // Player members
    private static FieldInfo? s_plMouseInterfaceField;
    private static FieldInfo? s_plInventoryField;
    private static PropertyInfo? s_plCenterProp;
    private static FieldInfo? s_plPositionField;
    private static FieldInfo? s_plVelocityField;
    private static FieldInfo? s_plStatLifeField;
    private static FieldInfo? s_plStatLifeMax2Field;
    private static FieldInfo? s_plStatManaField;
    private static FieldInfo? s_plStatManaMax2Field;
    private static FieldInfo? s_plImmuneField;
    private static FieldInfo? s_plImmuneTimeField;
    private static FieldInfo? s_plNoFallDmgField;
    private static FieldInfo? s_plFallStartField;
    private static FieldInfo? s_plFallStart2Field;
    private static FieldInfo? s_plBreathField;
    private static FieldInfo? s_plBreathMaxField;
    private static FieldInfo? s_plWingTimeField;
    private static FieldInfo? s_plWingTimeMaxField;
    private static FieldInfo? s_plRocketTimeField;
    private static FieldInfo? s_plRocketTimeMaxField;
    private static FieldInfo? s_plMoveSpeedField;
    private static FieldInfo? s_plMaxRunSpeedField;
    private static FieldInfo? s_plAccRunSpeedField;
    private static FieldInfo? s_plRunAccelField;
    private static FieldInfo? s_plBuffTypeField;
    private static FieldInfo? s_plCtrlUpField;
    private static FieldInfo? s_plCtrlDownField;
    private static FieldInfo? s_plCtrlLeftField;
    private static FieldInfo? s_plCtrlRightField;
    private static FieldInfo? s_plSpawnXField;
    private static FieldInfo? s_plSpawnYField;
    private static MethodInfo? s_plDelBuffMethod;
    private static MethodInfo? s_plAddBuffMethod;
    private static MethodInfo? s_plTeleportMethod;
    private static MethodInfo? s_plGetSourceMiscMethod;
    private static MethodInfo? s_entityNaturalSourceMethod;

    // Item / NPC / Proj / Lang / Loader / NetMessage
    private static FieldInfo? s_itemTypeField;
    private static FieldInfo? s_itemStackField;
    private static FieldInfo? s_itemMaxStackField;
    private static FieldInfo? s_itemPrefixField;
    private static PropertyInfo? s_itemIsAirProp;
    private static MethodInfo? s_itemSetDefaultsMethod;
    private static MethodInfo? s_itemTurnToAirMethod;
    private static FieldInfo? s_entityActiveField;

    private static FieldInfo? s_npcActiveField;
    private static FieldInfo? s_npcFriendlyField;
    private static FieldInfo? s_npcTownField;
    private static FieldInfo? s_npcLifeField;
    private static FieldInfo? s_npcBossField;
    private static MethodInfo? s_npcStrikeKillMethod;
    private static MethodInfo? s_npcNewNpcMethod;

    private static FieldInfo? s_projActiveField;

    private static MethodInfo? s_langGetItemNameMethod;
    private static MethodInfo? s_langGetNpcNameMethod;
    private static MethodInfo? s_langGetBuffNameMethod;

    private static PropertyInfo? s_itemCountProp;
    private static FieldInfo? s_itemCountField;
    private static MethodInfo? s_getModItemMethod;
    private static PropertyInfo? s_npcCountProp;
    private static FieldInfo? s_npcCountField;
    private static MethodInfo? s_getModNpcMethod;
    private static PropertyInfo? s_buffCountProp;
    private static FieldInfo? s_buffCountField;
    private static MethodInfo? s_getModBuffMethod;

    private static PropertyInfo? s_modPropOnItem;
    private static PropertyInfo? s_modPropOnNpc;
    private static PropertyInfo? s_modPropOnBuff;
    private static PropertyInfo? s_modDispCleanProp;
    private static PropertyInfo? s_modDispProp;
    private static PropertyInfo? s_modNameProp;

    private static FieldInfo? s_samplesItemsByTypeField;
    private static FieldInfo? s_samplesNpcsByNetIdField;
    private static FieldInfo? s_npcSetBossBestiaryField;
    private static MethodInfo? s_netSendDataMethod;
    private static MethodInfo? s_soundPlayMethod;
    private static object? s_soundGrabValue;

    // Vector2 helpers
    private static FieldInfo? s_vec2XField;
    private static FieldInfo? s_vec2YField;
    private static ConstructorInfo? s_vec2Ctor;

    // Sandstorm
    private static PropertyInfo? s_sandHappeningProp;
    private static FieldInfo? s_sandHappeningField;
    private static MethodInfo? s_sandStartMethod;
    private static MethodInfo? s_sandStopMethod;

    // Compiled rendering & map delegates (zero boxing/Invoke allocations per frame)
    private static Action<object, int, int, int, int, uint>? s_drawRectFn;
    private static Action<object, object, int, int, int, int, int, int, int, int, uint>? s_drawTexSrcDestFn;
    private static Action<object, object, string, float, float, uint, float>? s_drawTextFn;
    private static Func<object, string, float>? s_measureTextWidthFn;
    private static Action<object, int, int, byte>? s_mapUpdateFn;

    private static object? s_cachedMagicPixelTex;
    private static object? s_cachedFont;

    // ImGui-style colors (packed XNA ABGR uint: (A<<24) | (B<<16) | (G<<8) | R)
    private static uint Rgba(byte r, byte g, byte b, byte a = 255)
        => ((uint)a << 24) | ((uint)b << 16) | ((uint)g << 8) | r;

    private static readonly uint ColWindowBg = Rgba(20, 22, 28, 232);
    private static readonly uint ColTitleBg = Rgba(31, 36, 48, 248);
    private static readonly uint ColHeaderBg = Rgba(26, 30, 40, 240);
    private static readonly uint ColBorder = Rgba(58, 66, 84, 240);
    private static readonly uint ColAccent = Rgba(59, 130, 246, 255);
    private static readonly uint ColAccentDim = Rgba(42, 86, 160, 235);
    private static readonly uint ColBtn = Rgba(40, 46, 60, 230);
    private static readonly uint ColBtnHover = Rgba(55, 65, 86, 245);
    private static readonly uint ColRowEven = Rgba(25, 28, 36, 190);
    private static readonly uint ColRowOdd = Rgba(30, 34, 44, 190);
    private static readonly uint ColInputBg = Rgba(14, 16, 22, 245);
    private static readonly uint ColText = Rgba(235, 240, 248, 255);
    private static readonly uint ColMuted = Rgba(156, 163, 175, 255);
    private static readonly uint ColDanger = Rgba(195, 58, 58, 235);
    private static readonly uint ColDangerHover = Rgba(220, 72, 72, 250);
    private static readonly uint ColMpBadge = Rgba(217, 119, 6, 245);
    private static readonly uint ColSpBadge = Rgba(16, 185, 129, 240);
    private static readonly uint ColActiveGreen = Rgba(34, 139, 94, 240);

    // =========================================================================
    // Public Installation Entry Point
    // =========================================================================
    public static void Install(
        Assembly tml,
        List<Hook> hooks,
        List<ILHook> ilHooks,
        Action<string> log)
    {
        if (s_installed) return;
        s_log = log;

        try
        {
            if (!ResolveHandles(tml, log))
            {
                log("[DebugMenu] Warning: Required tML/FNA types not found; F10 menu disabled.");
                return;
            }

            Type? sysLoaderType = tml.GetType("Terraria.ModLoader.SystemLoader", throwOnError: false);
            Type? playerLoaderType = tml.GetType("Terraria.ModLoader.PlayerLoader", throwOnError: false);
            Type? modLoaderType = tml.GetType("Terraria.ModLoader.ModLoader", throwOnError: false);

            // 1. ILHook on SystemLoader.PostDrawInterface(SpriteBatch) -> calls IosDebugMenu.DrawOverlay(object)
            MethodInfo? postDrawInterface = sysLoaderType?.GetMethod(
                "PostDrawInterface",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static
            );
            MethodInfo? drawOverlayMethod = typeof(IosDebugMenu).GetMethod(
                nameof(DrawOverlay),
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(object) },
                null
            );

            if (postDrawInterface == null || drawOverlayMethod == null)
            {
                log("[DebugMenu] Warning: SystemLoader.PostDrawInterface not found; F10 menu disabled.");
                return;
            }

            ilHooks.Add(new ILHook(postDrawInterface, il =>
            {
                var c = new ILCursor(il);
                while (c.TryGotoNext(MoveType.Before, instr => instr.OpCode == OpCodes.Ret))
                {
                    c.Emit(OpCodes.Ldarg_0);
                    c.Emit(OpCodes.Call, drawOverlayMethod);
                    c.Index++;
                }
            }));

            // 2. ILHook on PlayerLoader.PostUpdateRunSpeeds(Player) for Singleplayer Move Speed Boost
            MethodInfo? postUpdateRunSpeeds = playerLoaderType?.GetMethod(
                "PostUpdateRunSpeeds",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static
            );
            MethodInfo? onRunSpeedsMethod = typeof(IosDebugMenu).GetMethod(
                nameof(OnPostUpdateRunSpeeds),
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(object) },
                null
            );
            if (postUpdateRunSpeeds != null && onRunSpeedsMethod != null)
            {
                ilHooks.Add(new ILHook(postUpdateRunSpeeds, il =>
                {
                    var c = new ILCursor(il);
                    while (c.TryGotoNext(MoveType.Before, instr => instr.OpCode == OpCodes.Ret))
                    {
                        c.Emit(OpCodes.Ldarg_0);
                        c.Emit(OpCodes.Call, onRunSpeedsMethod);
                        c.Index++;
                    }
                }));
            }

            // 3. Hook SystemLoader.PreUpdatePlayers() to isolate menu/teleport clicks and apply God Mode pre-hit
            MethodInfo? preUpdatePlayers = sysLoaderType?.GetMethod(
                "PreUpdatePlayers",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                Type.EmptyTypes,
                null
            );
            if (preUpdatePlayers != null)
            {
                hooks.Add(new Hook(preUpdatePlayers, new Action<Action>(orig =>
                {
                    PreUpdateInputBlock();
                    orig();
                })));
            }

            // 4. Hook SystemLoader.PostUpdateEverything() to poll F10/Escape, enforce MP lockout, and apply SP cheats
            MethodInfo? postUpdateEverything = sysLoaderType?.GetMethod(
                "PostUpdateEverything",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                Type.EmptyTypes,
                null
            );
            if (postUpdateEverything != null)
            {
                hooks.Add(new Hook(postUpdateEverything, new Action<Action>(orig =>
                {
                    orig();
                    TickInWorld();
                })));
            }
            else
            {
                log("[DebugMenu] Warning: SystemLoader.PostUpdateEverything not found; menu hotkeys limited.");
            }

            // 5. Hook ModLoader.Unload() to invalidate cached item/NPC/buff catalogs cleanly
            MethodInfo? unloadMethod = modLoaderType?.GetMethod(
                "Unload",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                Type.EmptyTypes,
                null
            );
            if (unloadMethod != null)
            {
                hooks.Add(new Hook(unloadMethod, new Action<Action>(orig =>
                {
                    ClearCatalogs();
                    orig();
                })));
            }

            s_installed = true;
            log("[DebugMenu] Installed In-Game Debug Menu (press F10 in-world; SP=Full, MP=Items Only).");
        }
        catch (Exception ex)
        {
            log($"[DebugMenu] Failed to install debug menu: {ex}");
        }
    }

    // =========================================================================
    // Reflection Setup & Fast Delegate Compilation
    // =========================================================================
    private static MethodInfo? FindMethodByPrefix(Type? type, string name, BindingFlags flags, params Type[] prefixTypes)
    {
        if (type == null) return null;
        return type.GetMethods(flags)
            .Where(m => m.Name == name)
            .Where(m =>
            {
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length < prefixTypes.Length) return false;
                for (int i = 0; i < prefixTypes.Length; i++)
                {
                    if (ps[i].ParameterType != prefixTypes[i]) return false;
                }
                return true;
            })
            .OrderBy(m => m.GetParameters().Length)
            .FirstOrDefault();
    }

    private static bool ResolveHandles(Assembly tml, Action<string> log)
    {
        s_mainType = tml.GetType("Terraria.Main", throwOnError: false);
        s_playerType = tml.GetType("Terraria.Player", throwOnError: false);
        s_itemType = tml.GetType("Terraria.Item", throwOnError: false);
        s_npcType = tml.GetType("Terraria.NPC", throwOnError: false);
        s_projType = tml.GetType("Terraria.Projectile", throwOnError: false);
        s_entityType = tml.GetType("Terraria.Entity", throwOnError: false);
        s_langType = tml.GetType("Terraria.Lang", throwOnError: false);
        s_netMessageType = tml.GetType("Terraria.NetMessage", throwOnError: false);
        s_playerInputType = tml.GetType("Terraria.GameInput.PlayerInput", throwOnError: false);
        s_itemLoaderType = tml.GetType("Terraria.ModLoader.ItemLoader", throwOnError: false);
        s_npcLoaderType = tml.GetType("Terraria.ModLoader.NPCLoader", throwOnError: false);
        s_buffLoaderType = tml.GetType("Terraria.ModLoader.BuffLoader", throwOnError: false);
        s_contentSamplesType = tml.GetType("Terraria.ID.ContentSamples", throwOnError: false);
        s_npcIdSetsType = tml.GetType("Terraria.ID.NPCID+Sets", throwOnError: false);
        s_sandstormType = tml.GetType("Terraria.GameContent.Events.Sandstorm", throwOnError: false);
        s_soundEngineType = tml.GetType("Terraria.Audio.SoundEngine", throwOnError: false);
        s_soundIdType = tml.GetType("Terraria.ID.SoundID", throwOnError: false);

        Type? texAssetsType = tml.GetType("Terraria.GameContent.TextureAssets", throwOnError: false);
        Type? fontAssetsType = tml.GetType("Terraria.GameContent.FontAssets", throwOnError: false);
        Type? drawAnimType = tml.GetType("Terraria.DataStructures.DrawAnimation", throwOnError: false);

        if (s_mainType == null || s_playerType == null || s_itemType == null ||
            texAssetsType == null || fontAssetsType == null)
        {
            return false;
        }

        const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        const BindingFlags BFI = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        s_mainNetModeField = s_mainType.GetField("netMode", BF);
        s_mainGameMenuField = s_mainType.GetField("gameMenu", BF);
        s_mainGamePausedField = s_mainType.GetField("gamePaused", BF);
        s_mainDrawingChatField = s_mainType.GetField("drawingPlayerChat", BF);
        s_mainMyPlayerField = s_mainType.GetField("myPlayer", BF);
        s_mainLocalPlayerProp = s_mainType.GetProperty("LocalPlayer", BF);
        s_mainMouseItemField = s_mainType.GetField("mouseItem", BF);
        s_mainMouseXField = s_mainType.GetField("mouseX", BF);
        s_mainMouseYField = s_mainType.GetField("mouseY", BF);
        s_mainMouseLeftField = s_mainType.GetField("mouseLeft", BF);
        s_mainMouseRightField = s_mainType.GetField("mouseRight", BF);
        s_mainMouseLeftRelField = s_mainType.GetField("mouseLeftRelease", BF);
        s_mainMouseRightRelField = s_mainType.GetField("mouseRightRelease", BF);
        s_mainScreenWField = s_mainType.GetField("screenWidth", BF);
        s_mainScreenHField = s_mainType.GetField("screenHeight", BF);
        s_mainUiScaleProp = s_mainType.GetProperty("UIScale", BF);
        s_mainUiScaleField = s_mainType.GetField("UIScale", BF);
        s_mainKeyStateField = s_mainType.GetField("keyState", BF);
        s_mainInstanceField = s_mainType.GetField("instance", BF);
        s_mainTimeField = s_mainType.GetField("time", BF);
        s_mainDayTimeField = s_mainType.GetField("dayTime", BF);
        s_mainRainingField = s_mainType.GetField("raining", BF);
        s_mainNpcArrayField = s_mainType.GetField("npc", BF);
        s_mainProjArrayField = s_mainType.GetField("projectile", BF);
        s_mainItemArrayField = s_mainType.GetField("item", BF);
        s_mainDebuffArrayField = s_mainType.GetField("debuff", BF);
        s_mainItemAnimationsField = s_mainType.GetField("itemAnimations", BF);
        s_mainMapField = s_mainType.GetField("Map", BF);
        s_mainMaxTilesXField = s_mainType.GetField("maxTilesX", BF);
        s_mainMaxTilesYField = s_mainType.GetField("maxTilesY", BF);
        s_mainRefreshMapField = s_mainType.GetField("refreshMap", BF);
        s_mainUpdateMapField = s_mainType.GetField("updateMap", BF);
        s_mainSpawnTileXField = s_mainType.GetField("spawnTileX", BF);
        s_mainSpawnTileYField = s_mainType.GetField("spawnTileY", BF);
        s_mainScreenPosField = s_mainType.GetField("screenPosition", BF);
        s_mainMouseWorldProp = s_mainType.GetProperty("MouseWorld", BF);

        s_mainGetInputTextMethod = FindMethodByPrefix(s_mainType, "GetInputText", BF, typeof(string));
        s_mainHandleImeMethod = s_mainType.GetMethod("HandleIME", BFI, null, Type.EmptyTypes, null);
        s_mainLoadItemMethod = s_mainType.GetMethod("LoadItem", BFI, null, new[] { typeof(int) }, null);
        s_mainStartRainMethod = s_mainType.GetMethod("StartRain", BF, null, Type.EmptyTypes, null);
        s_mainStopRainMethod = s_mainType.GetMethod("StopRain", BF, null, Type.EmptyTypes, null);

        if (s_mainKeyStateField == null) return false;

        Assembly fnaAsm = s_mainKeyStateField.FieldType.Assembly;
        Type? spriteBatchType = fnaAsm.GetType("Microsoft.Xna.Framework.Graphics.SpriteBatch", throwOnError: false);
        Type? tex2dType = fnaAsm.GetType("Microsoft.Xna.Framework.Graphics.Texture2D", throwOnError: false);
        Type? rectType = fnaAsm.GetType("Microsoft.Xna.Framework.Rectangle", throwOnError: false);
        Type? vec2Type = fnaAsm.GetType("Microsoft.Xna.Framework.Vector2", throwOnError: false);
        Type? colorType = fnaAsm.GetType("Microsoft.Xna.Framework.Color", throwOnError: false);
        Type? spriteFxType = fnaAsm.GetType("Microsoft.Xna.Framework.Graphics.SpriteEffects", throwOnError: false);
        Type? keysType = fnaAsm.GetType("Microsoft.Xna.Framework.Input.Keys", throwOnError: false);

        if (spriteBatchType == null || tex2dType == null || rectType == null ||
            vec2Type == null || colorType == null || keysType == null)
        {
            return false;
        }

        s_kbIsKeyDownMethod = s_mainKeyStateField.FieldType.GetMethod("IsKeyDown", BFI, null, new[] { keysType }, null);
        s_keyToggle = Enum.Parse(keysType, "F10");
        s_keyEscape = Enum.Parse(keysType, "Escape");
        s_keyEnter = Enum.Parse(keysType, "Enter");
        s_keyShiftLeft = Enum.Parse(keysType, "LeftShift");

        s_vec2XField = vec2Type.GetField("X", BFI);
        s_vec2YField = vec2Type.GetField("Y", BFI);
        s_vec2Ctor = vec2Type.GetConstructor(new[] { typeof(float), typeof(float) });

        s_rectXField = rectType.GetField("X", BFI);
        s_rectYField = rectType.GetField("Y", BFI);
        s_rectWField = rectType.GetField("Width", BFI);
        s_rectHField = rectType.GetField("Height", BFI);
        s_texWProp = tex2dType.GetProperty("Width", BFI);
        s_texHProp = tex2dType.GetProperty("Height", BFI);

        // PlayerInput & MouseState
        if (s_playerInputType != null)
        {
            s_piMouseInfoField = s_playerInputType.GetField("MouseInfo", BF);
            s_piMouseInfoProp = s_playerInputType.GetProperty("MouseInfo", BF);
            Type? msType = s_piMouseInfoField?.FieldType ?? s_piMouseInfoProp?.PropertyType;
            if (msType != null)
            {
                s_msXProp = msType.GetProperty("X", BFI);
                s_msYProp = msType.GetProperty("Y", BFI);
                s_msXField = msType.GetField("X", BFI);
                s_msYField = msType.GetField("Y", BFI);
            }
            s_piMouseXField = s_playerInputType.GetField("MouseX", BF);
            s_piMouseXProp = s_playerInputType.GetProperty("MouseX", BF);
            s_piMouseYField = s_playerInputType.GetField("MouseY", BF);
            s_piMouseYProp = s_playerInputType.GetProperty("MouseY", BF);
            s_piScrollWheelUiField = s_playerInputType.GetField("ScrollWheelDeltaForUI", BF);
            s_piScrollWheelUiProp = s_playerInputType.GetProperty("ScrollWheelDeltaForUI", BF);
            s_piWritingTextField = s_playerInputType.GetField("WritingText", BF);
            s_piWritingTextProp = s_playerInputType.GetProperty("WritingText", BF);
            s_piLockScrollMethod = s_playerInputType.GetMethod("LockVanillaMouseScroll", BF, null, new[] { typeof(string) }, null);
        }

        // Type-matched Assets (Asset<Texture2D> vs Asset<DynamicSpriteFont>)
        s_magicPixelField = texAssetsType.GetField("MagicPixel", BF);
        s_itemTexArrayField = texAssetsType.GetField("Item", BF);
        s_mouseTextFontField = fontAssetsType.GetField("MouseText", BF);
        if (s_magicPixelField == null || s_mouseTextFontField == null) return false;

        s_texAssetValueProp = s_magicPixelField.FieldType.GetProperty("Value", BFI);
        s_texAssetIsLoadedProp = s_magicPixelField.FieldType.GetProperty("IsLoaded", BFI);

        Type? itemAssetElemType = s_itemTexArrayField?.FieldType.GetElementType();
        s_itemAssetValueProp = itemAssetElemType?.GetProperty("Value", BFI) ?? s_texAssetValueProp;
        s_itemAssetIsLoadedProp = itemAssetElemType?.GetProperty("IsLoaded", BFI) ?? s_texAssetIsLoadedProp;

        s_fontAssetValueProp = s_mouseTextFontField.FieldType.GetProperty("Value", BFI);
        s_fontAssetIsLoadedProp = s_mouseTextFontField.FieldType.GetProperty("IsLoaded", BFI);

        if (s_texAssetValueProp == null || s_fontAssetValueProp == null) return false;

        s_drawAnimGetFrameMethod = drawAnimType?.GetMethod("GetFrame", BFI, null, new[] { tex2dType, typeof(int) }, null);

        Type? dynFontType = s_mouseTextFontField.FieldType.IsGenericType
            ? s_mouseTextFontField.FieldType.GetGenericArguments()[0]
            : null;
        if (dynFontType == null) return false;

        // Player members
        s_plMouseInterfaceField = s_playerType.GetField("mouseInterface", BFI);
        s_plInventoryField = s_playerType.GetField("inventory", BFI);
        s_plCenterProp = s_playerType.GetProperty("Center", BFI);
        s_plPositionField = s_playerType.GetField("position", BFI);
        s_plVelocityField = s_playerType.GetField("velocity", BFI);
        s_plStatLifeField = s_playerType.GetField("statLife", BFI);
        s_plStatLifeMax2Field = s_playerType.GetField("statLifeMax2", BFI);
        s_plStatManaField = s_playerType.GetField("statMana", BFI);
        s_plStatManaMax2Field = s_playerType.GetField("statManaMax2", BFI);
        s_plImmuneField = s_playerType.GetField("immune", BFI);
        s_plImmuneTimeField = s_playerType.GetField("immuneTime", BFI);
        s_plNoFallDmgField = s_playerType.GetField("noFallDmg", BFI);
        s_plFallStartField = s_playerType.GetField("fallStart", BFI);
        s_plFallStart2Field = s_playerType.GetField("fallStart2", BFI);
        s_plBreathField = s_playerType.GetField("breath", BFI);
        s_plBreathMaxField = s_playerType.GetField("breathMax", BFI);
        s_plWingTimeField = s_playerType.GetField("wingTime", BFI);
        s_plWingTimeMaxField = s_playerType.GetField("wingTimeMax", BFI);
        s_plRocketTimeField = s_playerType.GetField("rocketTime", BFI);
        s_plRocketTimeMaxField = s_playerType.GetField("rocketTimeMax", BFI);
        s_plMoveSpeedField = s_playerType.GetField("moveSpeed", BFI);
        s_plMaxRunSpeedField = s_playerType.GetField("maxRunSpeed", BFI);
        s_plAccRunSpeedField = s_playerType.GetField("accRunSpeed", BFI);
        s_plRunAccelField = s_playerType.GetField("runAcceleration", BFI);
        s_plBuffTypeField = s_playerType.GetField("buffType", BFI);
        s_plCtrlUpField = s_playerType.GetField("controlUp", BFI);
        s_plCtrlDownField = s_playerType.GetField("controlDown", BFI);
        s_plCtrlLeftField = s_playerType.GetField("controlLeft", BFI);
        s_plCtrlRightField = s_playerType.GetField("controlRight", BFI);
        s_plSpawnXField = s_playerType.GetField("SpawnX", BFI);
        s_plSpawnYField = s_playerType.GetField("SpawnY", BFI);
        s_plDelBuffMethod = s_playerType.GetMethod("DelBuff", BFI, null, new[] { typeof(int) }, null);
        s_plAddBuffMethod = FindMethodByPrefix(s_playerType, "AddBuff", BFI, typeof(int), typeof(int));
        s_plTeleportMethod = FindMethodByPrefix(s_playerType, "Teleport", BFI, vec2Type);
        s_plGetSourceMiscMethod =
            s_playerType.GetMethod("GetSource_Misc", BFI | BindingFlags.FlattenHierarchy, null, new[] { typeof(string) }, null)
            ?? s_playerType.GetMethod("GetSource_FromThis", BFI | BindingFlags.FlattenHierarchy, null, new[] { typeof(string) }, null);
        s_entityNaturalSourceMethod = s_entityType?.GetMethod("GetSource_NaturalSpawn", BF, null, Type.EmptyTypes, null);

        // Item / NPC / Proj / Loaders (using prefix-parameter matching so optional-parameter variants resolve cleanly)
        s_itemTypeField = s_itemType.GetField("type", BFI);
        s_itemStackField = s_itemType.GetField("stack", BFI);
        s_itemMaxStackField = s_itemType.GetField("maxStack", BFI);
        s_itemPrefixField = s_itemType.GetField("prefix", BFI);
        s_itemIsAirProp = s_itemType.GetProperty("IsAir", BFI);
        s_itemSetDefaultsMethod = FindMethodByPrefix(s_itemType, "SetDefaults", BFI, typeof(int));
        s_itemTurnToAirMethod = FindMethodByPrefix(s_itemType, "TurnToAir", BFI);
        s_entityActiveField = s_itemType.GetField("active", BFI | BindingFlags.FlattenHierarchy)
            ?? s_entityType?.GetField("active", BFI);

        if (s_npcType != null)
        {
            s_npcActiveField = s_npcType.GetField("active", BFI | BindingFlags.FlattenHierarchy);
            s_npcFriendlyField = s_npcType.GetField("friendly", BFI);
            s_npcTownField = s_npcType.GetField("townNPC", BFI);
            s_npcLifeField = s_npcType.GetField("life", BFI);
            s_npcBossField = s_npcType.GetField("boss", BFI);
            s_npcStrikeKillMethod = s_npcType.GetMethod("StrikeInstantKill", BFI, null, Type.EmptyTypes, null);
            s_npcNewNpcMethod = s_npcType.GetMethods(BF)
                .Where(m => m.Name == "NewNPC")
                .Where(m =>
                {
                    ParameterInfo[] ps = m.GetParameters();
                    return ps.Length >= 4 &&
                           ps[1].ParameterType == typeof(int) &&
                           ps[2].ParameterType == typeof(int) &&
                           ps[3].ParameterType == typeof(int);
                })
                .OrderBy(m => m.GetParameters().Length)
                .FirstOrDefault();
        }

        if (s_projType != null)
        {
            s_projActiveField = s_projType.GetField("active", BFI | BindingFlags.FlattenHierarchy);
        }

        s_langGetItemNameMethod = FindMethodByPrefix(s_langType, "GetItemNameValue", BF, typeof(int));
        s_langGetNpcNameMethod = FindMethodByPrefix(s_langType, "GetNPCNameValue", BF, typeof(int));
        s_langGetBuffNameMethod = FindMethodByPrefix(s_langType, "GetBuffName", BF, typeof(int));

        s_itemCountProp = s_itemLoaderType?.GetProperty("ItemCount", BF);
        s_itemCountField = s_itemLoaderType?.GetField("ItemCount", BF);
        s_getModItemMethod = s_itemLoaderType?.GetMethod("GetItem", BF, null, new[] { typeof(int) }, null);
        s_npcCountProp = s_npcLoaderType?.GetProperty("NPCCount", BF);
        s_npcCountField = s_npcLoaderType?.GetField("NPCCount", BF);
        s_getModNpcMethod = s_npcLoaderType?.GetMethod("GetNPC", BF, null, new[] { typeof(int) }, null);
        s_buffCountProp = s_buffLoaderType?.GetProperty("BuffCount", BF);
        s_buffCountField = s_buffLoaderType?.GetField("BuffCount", BF);
        s_getModBuffMethod = s_buffLoaderType?.GetMethod("GetBuff", BF, null, new[] { typeof(int) }, null);

        s_samplesItemsByTypeField = s_contentSamplesType?.GetField("ItemsByType", BF);
        s_samplesNpcsByNetIdField = s_contentSamplesType?.GetField("NpcsByNetId", BF);
        s_npcSetBossBestiaryField = s_npcIdSetsType?.GetField("ShouldBeCountedAsBossForBestiary", BF);

        s_netSendDataMethod = s_netMessageType?.GetMethods(BF)
            .Where(m => m.Name == "SendData")
            .Where(m =>
            {
                ParameterInfo[] ps = m.GetParameters();
                return ps.Length >= 7 && ps[0].ParameterType == typeof(int) && ps[4].ParameterType == typeof(int);
            })
            .OrderBy(m => m.GetParameters().Length)
            .FirstOrDefault();

        if (s_soundEngineType != null && s_soundIdType != null)
        {
            s_soundGrabValue = s_soundIdType.GetField("Grab", BF)?.GetValue(null);
            if (s_soundGrabValue != null)
            {
                s_soundPlayMethod = s_soundEngineType.GetMethods(BF)
                    .Where(m => m.Name == "PlaySound" && m.GetParameters().Length >= 1 && m.GetParameters()[0].ParameterType.Name.Contains("SoundStyle"))
                    .OrderBy(m => m.GetParameters().Length)
                    .FirstOrDefault();
            }
        }

        if (s_sandstormType != null)
        {
            s_sandHappeningProp = s_sandstormType.GetProperty("Happening", BF);
            s_sandHappeningField = s_sandstormType.GetField("Happening", BF);
            s_sandStartMethod = s_sandstormType.GetMethod("StartSandstorm", BF, null, Type.EmptyTypes, null);
            s_sandStopMethod = s_sandstormType.GetMethod("StopSandstorm", BF, null, Type.EmptyTypes, null);
        }

        CompileFastRenderDelegates(spriteBatchType, tex2dType, rectType, vec2Type, colorType, spriteFxType, dynFontType, log);
        return s_drawRectFn != null && s_drawTextFn != null;
    }

    private static void CompileFastRenderDelegates(
        Type spriteBatchType,
        Type tex2dType,
        Type rectType,
        Type vec2Type,
        Type colorType,
        Type? spriteFxType,
        Type dynFontType,
        Action<string> log)
    {
        ConstructorInfo? rectCtor = rectType.GetConstructor(new[] { typeof(int), typeof(int), typeof(int), typeof(int) });
        PropertyInfo? packedValueProp = colorType.GetProperty("PackedValue", BindingFlags.Public | BindingFlags.Instance);
        MethodInfo? sbDrawRect = spriteBatchType.GetMethod("Draw", new[] { tex2dType, rectType, colorType });
        MethodInfo? sbDrawSrcDest = spriteBatchType.GetMethod("Draw", new[] { tex2dType, rectType, typeof(Nullable<>).MakeGenericType(rectType), colorType });

        if (rectCtor == null || packedValueProp == null || sbDrawRect == null)
        {
            log("[DebugMenu] Warning: SpriteBatch.Draw / Rectangle / Color members missing.");
            return;
        }

        if (sbDrawSrcDest != null)
        {
            var sbP = Expression.Parameter(typeof(object), "sb");
            var texP = Expression.Parameter(typeof(object), "tex");
            var dx = Expression.Parameter(typeof(int), "dx");
            var dy = Expression.Parameter(typeof(int), "dy");
            var dw = Expression.Parameter(typeof(int), "dw");
            var dh = Expression.Parameter(typeof(int), "dh");
            var sx = Expression.Parameter(typeof(int), "sx");
            var sy = Expression.Parameter(typeof(int), "sy");
            var sw = Expression.Parameter(typeof(int), "sw");
            var sh = Expression.Parameter(typeof(int), "sh");
            var colP = Expression.Parameter(typeof(uint), "packed");

            var colVar = Expression.Variable(colorType, "col");
            var destRect = Expression.New(rectCtor, dx, dy, dw, dh);
            Type nullableRectType = typeof(Nullable<>).MakeGenericType(rectType);
            ConstructorInfo? nullableRectCtor = nullableRectType.GetConstructor(new[] { rectType });
            Expression srcNullable = nullableRectCtor != null
                ? Expression.Condition(
                    Expression.GreaterThan(sw, Expression.Constant(0)),
                    Expression.New(nullableRectCtor, Expression.New(rectCtor, sx, sy, sw, sh)),
                    Expression.Default(nullableRectType))
                : Expression.Default(nullableRectType);

            var block = Expression.Block(
                new[] { colVar },
                Expression.Assign(colVar, Expression.Default(colorType)),
                Expression.Assign(Expression.Property(colVar, packedValueProp), colP),
                Expression.Call(
                    Expression.Convert(sbP, spriteBatchType),
                    sbDrawSrcDest,
                    Expression.Convert(texP, tex2dType),
                    destRect,
                    srcNullable,
                    colVar)
            );
            s_drawTexSrcDestFn = Expression.Lambda<Action<object, object, int, int, int, int, int, int, int, int, uint>>(
                block, sbP, texP, dx, dy, dw, dh, sx, sy, sw, sh, colP
            ).Compile();
        }

        {
            var sbP = Expression.Parameter(typeof(object), "sb");
            var xP = Expression.Parameter(typeof(int), "x");
            var yP = Expression.Parameter(typeof(int), "y");
            var wP = Expression.Parameter(typeof(int), "w");
            var hP = Expression.Parameter(typeof(int), "h");
            var colP = Expression.Parameter(typeof(uint), "packed");

            MethodInfo? getPixel = typeof(IosDebugMenu).GetMethod(nameof(GetMagicPixelObject), BindingFlags.NonPublic | BindingFlags.Static);
            var colVar = Expression.Variable(colorType, "col");
            var block = Expression.Block(
                new[] { colVar },
                Expression.Assign(colVar, Expression.Default(colorType)),
                Expression.Assign(Expression.Property(colVar, packedValueProp), colP),
                Expression.Call(
                    Expression.Convert(sbP, spriteBatchType),
                    sbDrawRect,
                    Expression.Convert(Expression.Call(getPixel!), tex2dType),
                    Expression.New(rectCtor, xP, yP, wP, hP),
                    colVar)
            );
            s_drawRectFn = Expression.Lambda<Action<object, int, int, int, int, uint>>(
                block, sbP, xP, yP, wP, hP, colP
            ).Compile();
        }

        Type? fontExtType = dynFontType.Assembly.GetType("ReLogic.Graphics.DynamicSpriteFontExtensionMethods", throwOnError: false);
        MethodInfo? drawString10 = (spriteFxType != null && fontExtType != null)
            ? fontExtType.GetMethod("DrawString", BindingFlags.Public | BindingFlags.Static, null,
                new[] { spriteBatchType, dynFontType, typeof(string), vec2Type, colorType, typeof(float), vec2Type, typeof(float), spriteFxType, typeof(float) }, null)
            : null;
        MethodInfo? drawString5 = fontExtType?.GetMethod("DrawString", BindingFlags.Public | BindingFlags.Static, null,
            new[] { spriteBatchType, dynFontType, typeof(string), vec2Type, colorType }, null);

        if (drawString10 != null && s_vec2Ctor != null)
        {
            var sbP = Expression.Parameter(typeof(object), "sb");
            var fontP = Expression.Parameter(typeof(object), "font");
            var textP = Expression.Parameter(typeof(string), "text");
            var xP = Expression.Parameter(typeof(float), "x");
            var yP = Expression.Parameter(typeof(float), "y");
            var colP = Expression.Parameter(typeof(uint), "packed");
            var scaleP = Expression.Parameter(typeof(float), "scale");

            var colVar = Expression.Variable(colorType, "col");
            var block = Expression.Block(
                new[] { colVar },
                Expression.Assign(colVar, Expression.Default(colorType)),
                Expression.Assign(Expression.Property(colVar, packedValueProp), colP),
                Expression.Call(
                    drawString10,
                    Expression.Convert(sbP, spriteBatchType),
                    Expression.Convert(fontP, dynFontType),
                    textP,
                    Expression.New(s_vec2Ctor, xP, yP),
                    colVar,
                    Expression.Constant(0f),
                    Expression.Default(vec2Type),
                    scaleP,
                    Expression.Constant(Enum.ToObject(spriteFxType!, 0), spriteFxType!),
                    Expression.Constant(0f)
                )
            );
            s_drawTextFn = Expression.Lambda<Action<object, object, string, float, float, uint, float>>(
                block, sbP, fontP, textP, xP, yP, colP, scaleP
            ).Compile();
        }
        else if (drawString5 != null && s_vec2Ctor != null)
        {
            var sbP = Expression.Parameter(typeof(object), "sb");
            var fontP = Expression.Parameter(typeof(object), "font");
            var textP = Expression.Parameter(typeof(string), "text");
            var xP = Expression.Parameter(typeof(float), "x");
            var yP = Expression.Parameter(typeof(float), "y");
            var colP = Expression.Parameter(typeof(uint), "packed");
            var scaleP = Expression.Parameter(typeof(float), "scale");

            var colVar = Expression.Variable(colorType, "col");
            var block = Expression.Block(
                new[] { colVar },
                Expression.Assign(colVar, Expression.Default(colorType)),
                Expression.Assign(Expression.Property(colVar, packedValueProp), colP),
                Expression.Call(
                    drawString5,
                    Expression.Convert(sbP, spriteBatchType),
                    Expression.Convert(fontP, dynFontType),
                    textP,
                    Expression.New(s_vec2Ctor, xP, yP),
                    colVar
                )
            );
            s_drawTextFn = Expression.Lambda<Action<object, object, string, float, float, uint, float>>(
                block, sbP, fontP, textP, xP, yP, colP, scaleP
            ).Compile();
        }

        MethodInfo? measureStr = dynFontType.GetMethod("MeasureString", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(string) }, null);
        if (measureStr != null && s_vec2XField != null)
        {
            var fontP = Expression.Parameter(typeof(object), "font");
            var textP = Expression.Parameter(typeof(string), "text");
            var call = Expression.Call(Expression.Convert(fontP, dynFontType), measureStr, textP);
            s_measureTextWidthFn = Expression.Lambda<Func<object, string, float>>(
                Expression.Field(call, s_vec2XField), fontP, textP
            ).Compile();
        }
    }

    private static object? InvokeWithDefaults(MethodInfo? method, object? instance, params object?[] leadingArgs)
    {
        if (method == null) return null;
        ParameterInfo[] ps = method.GetParameters();
        object?[] args = new object?[ps.Length];
        for (int i = 0; i < ps.Length; i++)
        {
            if (i < leadingArgs.Length)
            {
                args[i] = leadingArgs[i];
            }
            else
            {
                args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : null;
            }
        }
        return method.Invoke(instance, args);
    }

    private static object GetMagicPixelObject()
    {
        if (s_cachedMagicPixelTex != null) return s_cachedMagicPixelTex;
        object? asset = s_magicPixelField?.GetValue(null);
        if (asset == null) return null!;
        if (s_texAssetIsLoadedProp != null && !(bool)(s_texAssetIsLoadedProp.GetValue(asset) ?? false))
        {
            return null!;
        }
        s_cachedMagicPixelTex = s_texAssetValueProp?.GetValue(asset);
        return s_cachedMagicPixelTex!;
    }

    private static object? GetMouseFont()
    {
        if (s_cachedFont != null) return s_cachedFont;
        object? asset = s_mouseTextFontField?.GetValue(null);
        if (asset == null) return null;
        if (s_fontAssetIsLoadedProp != null && !(bool)(s_fontAssetIsLoadedProp.GetValue(asset) ?? false))
        {
            return null;
        }
        s_cachedFont = s_fontAssetValueProp?.GetValue(asset);
        return s_cachedFont;
    }

    // =========================================================================
    // Hotkeys, Multiplayer Lockout & Singleplayer Tick
    // =========================================================================
    private static bool IsMultiplayer()
    {
        int netMode = (int)(s_mainNetModeField?.GetValue(null) ?? 0);
        return netMode != 0;
    }

    private static bool IsGameMenu() => (bool)(s_mainGameMenuField?.GetValue(null) ?? true);
    private static bool IsGamePaused() => (bool)(s_mainGamePausedField?.GetValue(null) ?? false);
    private static bool IsDrawingChat() => (bool)(s_mainDrawingChatField?.GetValue(null) ?? false);

    private static bool IsKeyDown(object? key)
    {
        if (key == null || s_mainKeyStateField == null || s_kbIsKeyDownMethod == null) return false;
        object? ks = s_mainKeyStateField.GetValue(null);
        if (ks == null) return false;
        return (bool)(s_kbIsKeyDownMethod.Invoke(ks, new[] { key }) ?? false);
    }

    private static void PollHotkeys()
    {
        if (IsGameMenu())
        {
            s_visible = false;
            s_searchFocused = false;
            s_dragging = false;
            s_pendingCursorTeleport = false;
            s_lastDrawMx = -1;
            s_lastDrawMy = -1;
            s_prevToggleDown = IsKeyDown(s_keyToggle);
            s_prevEscapeDown = IsKeyDown(s_keyEscape);
            s_prevEnterDown = IsKeyDown(s_keyEnter);
            return;
        }

        bool toggleDown = IsKeyDown(s_keyToggle);
        bool escapeDown = IsKeyDown(s_keyEscape);

        // F10 toggles menu anywhere in-world (unless actively typing in vanilla chat)
        if (toggleDown && !s_prevToggleDown && !IsDrawingChat())
        {
            s_pendingCursorTeleport = false;
            s_visible = !s_visible;
            if (!s_visible)
            {
                s_searchFocused = false;
                s_dragging = false;
            }
            else if (IsMultiplayer())
            {
                s_tab = DebugTab.Items;
            }
        }

        if (escapeDown && !s_prevEscapeDown)
        {
            if (s_pendingCursorTeleport)
            {
                s_pendingCursorTeleport = false;
                SetToast("Click-Teleport cancelled");
            }
            else if (s_visible)
            {
                if (s_searchFocused)
                {
                    s_searchFocused = false;
                }
                else
                {
                    s_visible = false;
                    s_dragging = false;
                }
            }
        }

        s_prevToggleDown = toggleDown;
        s_prevEscapeDown = escapeDown;
    }

    private static void EnforceMultiplayerLockout()
    {
        if (!IsMultiplayer()) return;

        // Strictly Item Spawner only in Multiplayer; reset every SP cheat state.
        if (s_tab != DebugTab.Items)
        {
            s_tab = DebugTab.Items;
        }
        s_godMode = false;
        s_infFlight = false;
        s_infMana = false;
        s_noClip = false;
        s_freezeTime = false;
        s_speedMult = 1;
        s_pendingCursorTeleport = false;
    }

    private static void PreUpdateInputBlock()
    {
        if (IsGameMenu()) return;

        try
        {
            object? player = s_mainLocalPlayerProp?.GetValue(null);
            if (player == null) return;

            // Apply God Mode before Player.Update() checks damage collisions
            if (!IsMultiplayer() && s_godMode)
            {
                s_plImmuneField?.SetValue(player, true);
                s_plImmuneTimeField?.SetValue(player, 10);
                s_plNoFallDmgField?.SetValue(player, true);
            }

            if (!IsMultiplayer() && s_pendingCursorTeleport)
            {
                s_plMouseInterfaceField?.SetValue(player, true);
            }

            if (!s_visible) return;

            (int mx, int my) = GetPreUpdateUiMouse();
            bool inside = s_winX >= 0 && mx >= s_winX && mx <= s_winX + WinW && my >= s_winY && my <= s_winY + WinH;
            if (inside || s_dragging || s_searchFocused)
            {
                s_plMouseInterfaceField?.SetValue(player, true);
                s_piLockScrollMethod?.Invoke(null, new object?[] { "IosDebugMenu" });
            }

            if (s_searchFocused)
            {
                if (s_piWritingTextProp != null) s_piWritingTextProp.SetValue(null, true);
                else s_piWritingTextField?.SetValue(null, true);
            }
        }
        catch
        {
            // Keep pre-update fault-tolerant
        }
    }

    public static void OnPostUpdateRunSpeeds(object? playerObj)
    {
        try
        {
            if (IsMultiplayer() || s_speedMult <= 1 || playerObj == null || IsGameMenu()) return;
            object? localPlayer = s_mainLocalPlayerProp?.GetValue(null);
            if (!ReferenceEquals(playerObj, localPlayer)) return;

            float factor = s_speedMult == 2 ? 1.75f : 2.5f;

            if (s_plMaxRunSpeedField != null)
            {
                float v = Convert.ToSingle(s_plMaxRunSpeedField.GetValue(playerObj) ?? 3f);
                s_plMaxRunSpeedField.SetValue(playerObj, Math.Max(3f, v) * factor);
            }
            if (s_plAccRunSpeedField != null)
            {
                float v = Convert.ToSingle(s_plAccRunSpeedField.GetValue(playerObj) ?? 3f);
                s_plAccRunSpeedField.SetValue(playerObj, Math.Max(3f, v) * factor);
            }
            if (s_plRunAccelField != null)
            {
                float v = Convert.ToSingle(s_plRunAccelField.GetValue(playerObj) ?? 0.08f);
                s_plRunAccelField.SetValue(playerObj, Math.Max(0.12f, v) * factor);
            }
            if (s_plMoveSpeedField != null)
            {
                float v = Convert.ToSingle(s_plMoveSpeedField.GetValue(playerObj) ?? 1f);
                s_plMoveSpeedField.SetValue(playerObj, v * factor);
            }
        }
        catch
        {
            // Keep player run speed hook fault-tolerant
        }
    }

    private static void TickInWorld()
    {
        try
        {
            PollHotkeys();
            EnforceMultiplayerLockout();

            if (!IsMultiplayer() && !IsGameMenu())
            {
                ApplySingleplayerCheats();
            }
        }
        catch (Exception ex)
        {
            LogThrottled($"TickInWorld error: {ex.Message}");
        }
    }

    private static void ApplySingleplayerCheats()
    {
        if (IsMultiplayer()) return;

        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null) return;

        if (s_godMode)
        {
            s_plImmuneField?.SetValue(player, true);
            s_plImmuneTimeField?.SetValue(player, 10);
            s_plNoFallDmgField?.SetValue(player, true);
            int maxHp = (int)(s_plStatLifeMax2Field?.GetValue(player) ?? 100);
            s_plStatLifeField?.SetValue(player, maxHp);
            if (s_plBreathField != null && s_plBreathMaxField != null)
            {
                s_plBreathField.SetValue(player, s_plBreathMaxField.GetValue(player));
            }
        }

        if (s_infFlight)
        {
            if (s_plWingTimeField != null && s_plWingTimeMaxField != null)
            {
                float maxWing = Convert.ToSingle(s_plWingTimeMaxField.GetValue(player) ?? 0f);
                if (maxWing > 0f) s_plWingTimeField.SetValue(player, maxWing);
            }
            if (s_plRocketTimeField != null && s_plRocketTimeMaxField != null)
            {
                int maxRocket = (int)(s_plRocketTimeMaxField.GetValue(player) ?? 0);
                if (maxRocket > 0) s_plRocketTimeField.SetValue(player, maxRocket);
            }
        }

        if (s_infMana && s_plStatManaField != null && s_plStatManaMax2Field != null)
        {
            s_plStatManaField.SetValue(player, s_plStatManaMax2Field.GetValue(player));
        }

        if (s_noClip && s_plPositionField != null && s_plVelocityField != null && s_vec2XField != null && s_vec2YField != null)
        {
            object? pos = s_plPositionField.GetValue(player);
            if (pos != null)
            {
                float px = Convert.ToSingle(s_vec2XField.GetValue(pos));
                float py = Convert.ToSingle(s_vec2YField.GetValue(pos));
                float speed = IsKeyDown(s_keyShiftLeft) ? 26f : 12f;

                if ((bool)(s_plCtrlUpField?.GetValue(player) ?? false)) py -= speed;
                if ((bool)(s_plCtrlDownField?.GetValue(player) ?? false)) py += speed;
                if ((bool)(s_plCtrlLeftField?.GetValue(player) ?? false)) px -= speed;
                if ((bool)(s_plCtrlRightField?.GetValue(player) ?? false)) px += speed;

                s_vec2XField.SetValue(pos, px);
                s_vec2YField.SetValue(pos, py);
                s_plPositionField.SetValue(player, pos);

                object zeroVel = s_vec2Ctor != null ? s_vec2Ctor.Invoke(new object[] { 0f, 0f }) : pos;
                s_plVelocityField.SetValue(player, zeroVel);
                s_plNoFallDmgField?.SetValue(player, true);

                int tileY = (int)(py / 16f);
                s_plFallStartField?.SetValue(player, tileY);
                s_plFallStart2Field?.SetValue(player, tileY);
            }
        }

        if (s_freezeTime)
        {
            s_mainTimeField?.SetValue(null, s_frozenTime);
            s_mainDayTimeField?.SetValue(null, s_frozenDayTime);
        }
    }

    // =========================================================================
    // ImGui-Style Overlay Rendering (Called inside SpriteBatch Begin..End)
    // =========================================================================
    public static void DrawOverlay(object? spriteBatch)
    {
        if (spriteBatch == null || IsGameMenu()) return;

        try
        {
            // When Singleplayer Autopause freezes DoUpdateInWorld, poll hotkeys here so F10/Esc always respond.
            if (IsGamePaused())
            {
                PollHotkeys();
            }

            EnforceMultiplayerLockout();
            bool mp = IsMultiplayer();

            bool leftDown = (bool)(s_mainMouseLeftField?.GetValue(null) ?? false);
            bool rightDown = (bool)(s_mainMouseRightField?.GetValue(null) ?? false);
            bool justLeft = leftDown && !s_prevMouseLeft;
            bool justRight = rightDown && !s_prevMouseRight;
            s_prevMouseLeft = leftDown;
            s_prevMouseRight = rightDown;

            if (!mp && s_pendingCursorTeleport)
            {
                int sw = (int)(s_mainScreenWField?.GetValue(null) ?? 1280);
                int bannerW = 460;
                int bx = Math.Max(8, (sw - bannerW) / 2);
                int by = 18;
                DrawFilledRect(spriteBatch, bx, by, bannerW, 28, ColTitleBg);
                DrawBorder(spriteBatch, bx, by, bannerW, 28, ColAccent);
                DrawTextCentered(spriteBatch, "Click-Teleport Armed - Click anywhere to teleport (Esc to cancel)", bx, by, bannerW, 28, ColText, 0.76f);

                if (justLeft)
                {
                    s_mainMouseLeftRelField?.SetValue(null, false);
                    ExecuteTeleportToCursor();
                    s_pendingCursorTeleport = false;
                }
                return;
            }

            if (!s_visible) return;

            int screenW = (int)(s_mainScreenWField?.GetValue(null) ?? 1280);
            int screenH = (int)(s_mainScreenHField?.GetValue(null) ?? 800);
            if (s_winX < 0 || s_winY < 0)
            {
                s_winX = Math.Max(16, (screenW - WinW) / 2);
                s_winY = Math.Max(16, (screenH - WinH) / 2);
            }

            (int mx, int my) = GetUiMouseInDraw();

            // Title-bar dragging
            bool inTitle = mx >= s_winX && mx <= s_winX + WinW - 34 && my >= s_winY && my <= s_winY + TitleH;
            if (justLeft && inTitle)
            {
                s_dragging = true;
                s_dragOffsetX = mx - s_winX;
                s_dragOffsetY = my - s_winY;
            }
            if (!leftDown)
            {
                s_dragging = false;
            }
            if (s_dragging)
            {
                s_winX = mx - s_dragOffsetX;
                s_winY = my - s_dragOffsetY;
            }

            s_winX = Math.Clamp(s_winX, 4, Math.Max(4, screenW - WinW - 4));
            s_winY = Math.Clamp(s_winY, 4, Math.Max(4, screenH - WinH - 4));

            bool insideWindow = mx >= s_winX && mx <= s_winX + WinW && my >= s_winY && my <= s_winY + WinH;
            int scrollDelta = 0;
            if (insideWindow)
            {
                object? player = s_mainLocalPlayerProp?.GetValue(null);
                if (player != null) s_plMouseInterfaceField?.SetValue(player, true);

                scrollDelta = ReadAndConsumeScrollDelta();
                if (justLeft) s_mainMouseLeftRelField?.SetValue(null, false);
                if (justRight) s_mainMouseRightRelField?.SetValue(null, false);
            }
            else if (justLeft || justRight)
            {
                s_searchFocused = false;
            }

            // Update IME / Text input for active search box
            UpdateSearchTextInput();

            // --- Draw Panel Shell ---
            DrawFilledRect(spriteBatch, s_winX, s_winY, WinW, WinH, ColWindowBg);
            DrawBorder(spriteBatch, s_winX, s_winY, WinW, WinH, ColBorder);

            // Title bar
            DrawFilledRect(spriteBatch, s_winX, s_winY, WinW, TitleH, ColTitleBg);
            DrawFilledRect(spriteBatch, s_winX, s_winY + TitleH - 1, WinW, 1, ColBorder);
            DrawText(spriteBatch, "tML iOS Debug Menu [F10]", s_winX + 10, s_winY + 6, ColText, 0.85f);

            string modeLabel = mp ? "MP: Items Only" : "SP: Full Access";
            uint modeCol = mp ? ColMpBadge : ColSpBadge;
            int badgeW = mp ? 124 : 132;
            int badgeX = s_winX + WinW - 36 - badgeW - 6;
            DrawFilledRect(spriteBatch, badgeX, s_winY + 5, badgeW, 20, modeCol);
            DrawTextCentered(spriteBatch, modeLabel, badgeX, s_winY + 5, badgeW, 20, ColText, 0.72f);

            // Close [X]
            int closeX = s_winX + WinW - 30;
            int closeY = s_winY + 4;
            if (DrawButton(spriteBatch, "X", closeX, closeY, 24, 22, mx, my, justLeft, ColDanger, ColDangerHover, 0.78f))
            {
                s_visible = false;
                s_searchFocused = false;
                s_dragging = false;
                return;
            }

            // --- Tab Bar ---
            int tabY = s_winY + TitleH;
            DrawFilledRect(spriteBatch, s_winX + 1, tabY, WinW - 2, TabBarH, ColHeaderBg);
            DrawFilledRect(spriteBatch, s_winX + 1, tabY + TabBarH - 1, WinW - 2, 1, ColBorder);

            if (mp)
            {
                DrawTabButton(spriteBatch, "Items", DebugTab.Items, s_winX + 8, tabY + 4, 84, 22, mx, my, justLeft);
                DrawText(spriteBatch, "Other tools locked in Multiplayer", s_winX + 104, tabY + 7, ColMuted, 0.76f);
            }
            else
            {
                int tx = s_winX + 8;
                tx += DrawTabButton(spriteBatch, "Items", DebugTab.Items, tx, tabY + 4, 78, 22, mx, my, justLeft) + 6;
                tx += DrawTabButton(spriteBatch, "Player", DebugTab.Player, tx, tabY + 4, 78, 22, mx, my, justLeft) + 6;
                tx += DrawTabButton(spriteBatch, "World", DebugTab.World, tx, tabY + 4, 78, 22, mx, my, justLeft) + 6;
                tx += DrawTabButton(spriteBatch, "NPCs", DebugTab.Npcs, tx, tabY + 4, 78, 22, mx, my, justLeft) + 6;
                DrawTabButton(spriteBatch, "Buffs", DebugTab.Buffs, tx, tabY + 4, 78, 22, mx, my, justLeft);
            }

            // --- Body Content Area ---
            int bodyX = s_winX + 10;
            int bodyY = tabY + TabBarH + 8;
            int bodyW = WinW - 20;
            int bodyH = WinH - TitleH - TabBarH - FooterH - 14;

            switch (s_tab)
            {
                case DebugTab.Items:
                    DrawItemsTab(spriteBatch, bodyX, bodyY, bodyW, bodyH, mx, my, justLeft, justRight, scrollDelta);
                    break;
                case DebugTab.Player:
                    if (!mp) DrawPlayerTab(spriteBatch, bodyX, bodyY, bodyW, bodyH, mx, my, justLeft);
                    break;
                case DebugTab.World:
                    if (!mp) DrawWorldTab(spriteBatch, bodyX, bodyY, bodyW, bodyH, mx, my, justLeft);
                    break;
                case DebugTab.Npcs:
                    if (!mp) DrawNpcsTab(spriteBatch, bodyX, bodyY, bodyW, bodyH, mx, my, justLeft, scrollDelta);
                    break;
                case DebugTab.Buffs:
                    if (!mp) DrawBuffsTab(spriteBatch, bodyX, bodyY, bodyW, bodyH, mx, my, justLeft, scrollDelta);
                    break;
            }

            // --- Footer Status Bar ---
            int footY = s_winY + WinH - FooterH;
            DrawFilledRect(spriteBatch, s_winX + 1, footY, WinW - 2, FooterH - 1, ColTitleBg);
            DrawFilledRect(spriteBatch, s_winX + 1, footY, WinW - 2, 1, ColBorder);

            bool hasToast = !string.IsNullOrEmpty(s_statusText) && Environment.TickCount64 < s_statusExpireTickMs;
            string footMsg = hasToast
                ? s_statusText
                : (s_tab == DebugTab.Items
                    ? "L-Click: Spawn Stack | R-Click: Spawn x1 | Wheel: Scroll"
                    : "F10 / Esc: Close | Drag title bar to move");
            uint footCol = hasToast ? ColSpBadge : ColMuted;
            DrawText(spriteBatch, footMsg, s_winX + 10, footY + 5, footCol, 0.72f);
        }
        catch (Exception ex)
        {
            LogThrottled($"DrawOverlay error: {ex.Message}");
        }
    }

    // =========================================================================
    // Tab 1: Items (Available in Singleplayer & Multiplayer)
    // =========================================================================
    private static void DrawItemsTab(
        object sb,
        int x,
        int y,
        int w,
        int h,
        int mx,
        int my,
        bool justLeft,
        bool justRight,
        int scrollDelta)
    {
        EnsureItemCatalog();

        int barH = 26;
        int qtyBtnW = 74;
        int srcBtnW = 84;
        int clearW = 24;
        int searchW = w - qtyBtnW - srcBtnW - clearW - 18;

        DrawSearchBox(sb, x, y, searchW, barH, s_itemSearch, "Search items by name, mod, or #id...", mx, my, justLeft);

        if (DrawButton(sb, "C", x + searchW + 4, y, clearW, barH, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            s_itemSearch = string.Empty;
            s_itemScroll = 0;
        }

        string srcLabel = s_itemSourceFilter switch
        {
            SourceFilter.Modded => "Src: Mod",
            SourceFilter.Vanilla => "Src: Van",
            _ => "Src: All"
        };
        if (DrawButton(sb, srcLabel, x + searchW + clearW + 10, y, srcBtnW, barH, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            s_itemSourceFilter = (SourceFilter)(((int)s_itemSourceFilter + 1) % 3);
            s_itemScroll = 0;
        }

        string qtyLabel = s_stackPreset switch
        {
            StackPreset.Ten => "Qty: x10",
            StackPreset.Max => "Qty: Max",
            _ => "Qty: x1"
        };
        if (DrawButton(sb, qtyLabel, x + w - qtyBtnW, y, qtyBtnW, barH, mx, my, justLeft, ColAccentDim, ColAccent, 0.74f))
        {
            s_stackPreset = (StackPreset)(((int)s_stackPreset + 1) % 3);
        }

        List<ItemEntry> filtered = GetFilteredItems();
        int listY = y + barH + 8;
        int listH = h - barH - 8;
        int rowH = 30;
        int visibleRows = Math.Max(1, listH / rowH);
        int maxScroll = Math.Max(0, filtered.Count - visibleRows);

        if (scrollDelta != 0 && mx >= x && mx <= x + w && my >= listY && my <= listY + listH)
        {
            s_itemScroll += scrollDelta > 0 ? -3 : 3;
        }
        s_itemScroll = Math.Clamp(s_itemScroll, 0, maxScroll);

        DrawFilledRect(sb, x, listY, w, listH, ColInputBg);
        DrawBorder(sb, x, listY, w, listH, ColBorder);

        int scrollW = 8;
        int rowW = w - scrollW - 4;

        for (int i = 0; i < visibleRows; i++)
        {
            int idx = s_itemScroll + i;
            if (idx >= filtered.Count) break;

            ItemEntry entry = filtered[idx];
            int ry = listY + 2 + i * rowH;
            bool hover = mx >= x + 2 && mx <= x + 2 + rowW && my >= ry && my < ry + rowH - 1;
            uint rowCol = hover ? ColBtnHover : (i % 2 == 0 ? ColRowEven : ColRowOdd);

            DrawFilledRect(sb, x + 2, ry, rowW, rowH - 2, rowCol);
            DrawItemIcon(sb, entry.Id, x + 6, ry + 2, 24);

            string title = $"{entry.Name}  #{entry.Id}";
            DrawText(sb, Truncate(title, 44), x + 36, ry + 5, ColText, 0.78f);
            DrawTextRight(sb, $"[{entry.ModName}]", x + rowW - 8, ry + 6, entry.IsModded ? ColMuted : Rgba(125, 175, 255), 0.70f);

            if (hover && justLeft)
            {
                int stack = s_stackPreset switch
                {
                    StackPreset.Ten => 10,
                    StackPreset.Max => entry.MaxStack,
                    _ => 1
                };
                SpawnItem(entry.Id, stack);
            }
            else if (hover && justRight)
            {
                SpawnItem(entry.Id, 1);
            }
        }

        if (filtered.Count == 0)
        {
            DrawTextCentered(sb, "No matching items", x, listY, w, listH, ColMuted, 0.85f);
        }
        else
        {
            DrawScrollbar(sb, x + w - scrollW - 2, listY + 2, scrollW, listH - 4, s_itemScroll, visibleRows, filtered.Count);
        }
    }

    // =========================================================================
    // Tab 2: Player (Singleplayer Only)
    // =========================================================================
    private static void DrawPlayerTab(object sb, int x, int y, int w, int h, int mx, int my, bool justLeft)
    {
        if (IsMultiplayer()) return;

        DrawText(sb, "Toggles (Singleplayer Only)", x + 2, y, ColMuted, 0.76f);
        int colW = (w - 10) / 2;
        int btnH = 32;
        int cy = y + 22;

        if (DrawToggleButton(sb, "God Mode", s_godMode, x, cy, colW, btnH, mx, my, justLeft))
        {
            s_godMode = !s_godMode;
            SetToast(s_godMode ? "God Mode ON" : "God Mode OFF");
        }
        if (DrawToggleButton(sb, "Infinite Flight", s_infFlight, x + colW + 10, cy, colW, btnH, mx, my, justLeft))
        {
            s_infFlight = !s_infFlight;
            SetToast(s_infFlight ? "Infinite Flight ON" : "Infinite Flight OFF");
        }

        cy += btnH + 8;
        if (DrawToggleButton(sb, "Infinite Mana", s_infMana, x, cy, colW, btnH, mx, my, justLeft))
        {
            s_infMana = !s_infMana;
            SetToast(s_infMana ? "Infinite Mana ON" : "Infinite Mana OFF");
        }
        if (DrawToggleButton(sb, "No-Clip (WASD / Shift)", s_noClip, x + colW + 10, cy, colW, btnH, mx, my, justLeft))
        {
            s_noClip = !s_noClip;
            SetToast(s_noClip ? "No-Clip ON" : "No-Clip OFF");
        }

        cy += btnH + 8;
        string speedLabel = $"Move Speed Boost: {s_speedMult}x";
        if (DrawToggleButton(sb, speedLabel, s_speedMult > 1, x, cy, colW, btnH, mx, my, justLeft))
        {
            s_speedMult = s_speedMult == 1 ? 2 : (s_speedMult == 2 ? 3 : 1);
            SetToast($"Move Speed {s_speedMult}x");
        }

        cy += btnH + 18;
        DrawText(sb, "Quick Actions", x + 2, cy, ColMuted, 0.76f);
        cy += 22;

        if (DrawButton(sb, "Full Heal & Mana", x, cy, colW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.80f))
        {
            HealPlayer();
        }
        if (DrawButton(sb, "Clear Debuffs", x + colW + 10, cy, colW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.80f))
        {
            ClearPlayerDebuffs();
        }

        cy += btnH + 8;
        if (DrawButton(sb, "Teleport to Spawn", x, cy, colW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.80f))
        {
            TeleportToSpawn();
        }
        if (DrawButton(sb, "Click-Teleport (Next Click)", x + colW + 10, cy, colW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.80f))
        {
            ArmClickTeleport();
        }

        cy += btnH + 8;
        if (DrawButton(sb, "Reveal Full Map", x, cy, w, btnH, mx, my, justLeft, ColAccentDim, ColAccent, 0.82f))
        {
            RevealFullMap();
        }
    }

    // =========================================================================
    // Tab 3: World (Singleplayer Only)
    // =========================================================================
    private static void DrawWorldTab(object sb, int x, int y, int w, int h, int mx, int my, bool justLeft)
    {
        if (IsMultiplayer()) return;

        DrawText(sb, "Time Control", x + 2, y, ColMuted, 0.76f);
        int cy = y + 22;
        int qW = (w - 30) / 4;
        int btnH = 32;

        if (DrawButton(sb, "Dawn", x, cy, qW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            SetWorldTime(true, 0.0, "Time -> Dawn");
        if (DrawButton(sb, "Noon", x + (qW + 10), cy, qW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            SetWorldTime(true, 27000.0, "Time -> Noon");
        if (DrawButton(sb, "Dusk", x + (qW + 10) * 2, cy, qW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            SetWorldTime(false, 0.0, "Time -> Dusk");
        if (DrawButton(sb, "Midnight", x + (qW + 10) * 3, cy, qW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            SetWorldTime(false, 16200.0, "Time -> Midnight");

        cy += btnH + 8;
        if (DrawToggleButton(sb, "Freeze Time", s_freezeTime, x, cy, w, btnH, mx, my, justLeft))
        {
            s_freezeTime = !s_freezeTime;
            if (s_freezeTime)
            {
                s_frozenTime = Convert.ToDouble(s_mainTimeField?.GetValue(null) ?? 0.0);
                s_frozenDayTime = (bool)(s_mainDayTimeField?.GetValue(null) ?? true);
            }
            SetToast(s_freezeTime ? "Time Frozen" : "Time Resumed");
        }

        cy += btnH + 18;
        DrawText(sb, "Weather", x + 2, cy, ColMuted, 0.76f);
        cy += 22;
        int tW = (w - 20) / 3;
        bool raining = (bool)(s_mainRainingField?.GetValue(null) ?? false);
        bool sandstorm = GetSandstormHappening();

        if (DrawToggleButton(sb, raining ? "Rain: ON" : "Rain: OFF", raining, x, cy, tW, btnH, mx, my, justLeft))
            ToggleRain();
        if (DrawToggleButton(sb, sandstorm ? "Sandstorm: ON" : "Sandstorm: OFF", sandstorm, x + tW + 10, cy, tW, btnH, mx, my, justLeft))
            ToggleSandstorm();
        if (DrawButton(sb, "Clear Weather", x + (tW + 10) * 2, cy, tW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            ClearWeather();

        cy += btnH + 18;
        DrawText(sb, "Entity Cleanup", x + 2, cy, ColMuted, 0.76f);
        cy += 22;

        if (DrawButton(sb, "Butcher Hostiles", x, cy, tW, btnH, mx, my, justLeft, ColDanger, ColDangerHover, 0.78f))
            ButcherHostileNpcs();
        if (DrawButton(sb, "Clear Projectiles", x + tW + 10, cy, tW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            ClearAllProjectiles();
        if (DrawButton(sb, "Clear Dropped Items", x + (tW + 10) * 2, cy, tW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            ClearDroppedItems();
    }

    // =========================================================================
    // Tab 4: NPCs / Bosses (Singleplayer Only)
    // =========================================================================
    private static void DrawNpcsTab(object sb, int x, int y, int w, int h, int mx, int my, bool justLeft, int scrollDelta)
    {
        if (IsMultiplayer()) return;
        EnsureNpcCatalog();

        int barH = 26;
        int bossBtnW = 100;
        int clearW = 24;
        int searchW = w - bossBtnW - clearW - 12;

        DrawSearchBox(sb, x, y, searchW, barH, s_npcSearch, "Search NPCs / Bosses by name, mod, or #id...", mx, my, justLeft);

        if (DrawButton(sb, "C", x + searchW + 4, y, clearW, barH, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            s_npcSearch = string.Empty;
            s_npcScroll = 0;
        }

        if (DrawToggleButton(sb, s_npcBossOnly ? "Filter: Bosses" : "Filter: All", s_npcBossOnly, x + w - bossBtnW, y, bossBtnW, barH, mx, my, justLeft))
        {
            s_npcBossOnly = !s_npcBossOnly;
            s_npcScroll = 0;
        }

        List<NpcEntry> filtered = GetFilteredNpcs();
        int listY = y + barH + 8;
        int listH = h - barH - 8;
        int rowH = 28;
        int visibleRows = Math.Max(1, listH / rowH);
        int maxScroll = Math.Max(0, filtered.Count - visibleRows);

        if (scrollDelta != 0 && mx >= x && mx <= x + w && my >= listY && my <= listY + listH)
        {
            s_npcScroll += scrollDelta > 0 ? -3 : 3;
        }
        s_npcScroll = Math.Clamp(s_npcScroll, 0, maxScroll);

        DrawFilledRect(sb, x, listY, w, listH, ColInputBg);
        DrawBorder(sb, x, listY, w, listH, ColBorder);

        int scrollW = 8;
        int rowW = w - scrollW - 4;

        for (int i = 0; i < visibleRows; i++)
        {
            int idx = s_npcScroll + i;
            if (idx >= filtered.Count) break;

            NpcEntry entry = filtered[idx];
            int ry = listY + 2 + i * rowH;
            bool hover = mx >= x + 2 && mx <= x + 2 + rowW && my >= ry && my < ry + rowH - 1;
            DrawFilledRect(sb, x + 2, ry, rowW, rowH - 2, hover ? ColBtnHover : (i % 2 == 0 ? ColRowEven : ColRowOdd));

            string prefix = entry.IsBoss ? "[BOSS] " : "";
            string title = $"{prefix}{entry.Name}  #{entry.Id}";
            uint nameCol = entry.IsBoss ? Rgba(251, 191, 36) : ColText;
            DrawText(sb, Truncate(title, 46), x + 10, ry + 5, nameCol, 0.78f);
            DrawTextRight(sb, $"[{entry.ModName}]", x + rowW - 8, ry + 6, entry.IsModded ? ColMuted : Rgba(125, 175, 255), 0.70f);

            if (hover && justLeft)
            {
                SpawnNpc(entry);
            }
        }

        if (filtered.Count == 0)
        {
            DrawTextCentered(sb, "No matching NPCs", x, listY, w, listH, ColMuted, 0.85f);
        }
        else
        {
            DrawScrollbar(sb, x + w - scrollW - 2, listY + 2, scrollW, listH - 4, s_npcScroll, visibleRows, filtered.Count);
        }
    }

    // =========================================================================
    // Tab 5: Buffs (Singleplayer Only)
    // =========================================================================
    private static void DrawBuffsTab(object sb, int x, int y, int w, int h, int mx, int my, bool justLeft, int scrollDelta)
    {
        if (IsMultiplayer()) return;
        EnsureBuffCatalog();

        int barH = 26;
        int clearBuffsW = 104;
        int clearW = 24;
        int searchW = w - clearBuffsW - clearW - 12;

        DrawSearchBox(sb, x, y, searchW, barH, s_buffSearch, "Search buffs by name, mod, or #id...", mx, my, justLeft);

        if (DrawButton(sb, "C", x + searchW + 4, y, clearW, barH, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            s_buffSearch = string.Empty;
            s_buffScroll = 0;
        }

        if (DrawButton(sb, "Clear All Buffs", x + w - clearBuffsW, y, clearBuffsW, barH, mx, my, justLeft, ColDanger, ColDangerHover, 0.74f))
        {
            ClearAllPlayerBuffs();
        }

        List<BuffEntry> filtered = GetFilteredBuffs();
        int listY = y + barH + 8;
        int listH = h - barH - 8;
        int rowH = 28;
        int visibleRows = Math.Max(1, listH / rowH);
        int maxScroll = Math.Max(0, filtered.Count - visibleRows);

        if (scrollDelta != 0 && mx >= x && mx <= x + w && my >= listY && my <= listY + listH)
        {
            s_buffScroll += scrollDelta > 0 ? -3 : 3;
        }
        s_buffScroll = Math.Clamp(s_buffScroll, 0, maxScroll);

        DrawFilledRect(sb, x, listY, w, listH, ColInputBg);
        DrawBorder(sb, x, listY, w, listH, ColBorder);

        int scrollW = 8;
        int rowW = w - scrollW - 4;

        for (int i = 0; i < visibleRows; i++)
        {
            int idx = s_buffScroll + i;
            if (idx >= filtered.Count) break;

            BuffEntry entry = filtered[idx];
            int ry = listY + 2 + i * rowH;
            bool hover = mx >= x + 2 && mx <= x + 2 + rowW && my >= ry && my < ry + rowH - 1;
            DrawFilledRect(sb, x + 2, ry, rowW, rowH - 2, hover ? ColBtnHover : (i % 2 == 0 ? ColRowEven : ColRowOdd));

            string tag = entry.IsDebuff ? "[Debuff] " : "";
            string title = $"{tag}{entry.Name}  #{entry.Id}";
            uint nameCol = entry.IsDebuff ? Rgba(248, 113, 113) : ColText;
            DrawText(sb, Truncate(title, 46), x + 10, ry + 5, nameCol, 0.78f);
            DrawTextRight(sb, $"[{entry.ModName}]", x + rowW - 8, ry + 6, entry.IsModded ? ColMuted : Rgba(125, 175, 255), 0.70f);

            if (hover && justLeft)
            {
                ApplyPlayerBuff(entry);
            }
        }

        if (filtered.Count == 0)
        {
            DrawTextCentered(sb, "No matching buffs", x, listY, w, listH, ColMuted, 0.85f);
        }
        else
        {
            DrawScrollbar(sb, x + w - scrollW - 2, listY + 2, scrollW, listH - 4, s_buffScroll, visibleRows, filtered.Count);
        }
    }

    // =========================================================================
    // Catalog Builders & Filter Caches
    // =========================================================================
    private static void ClearCatalogs()
    {
        s_visible = false;
        s_searchFocused = false;
        s_dragging = false;
        s_pendingCursorTeleport = false;
        s_lastDrawMx = -1;
        s_lastDrawMy = -1;
        s_modNameCache.Clear();
        s_allItems = null;
        s_filteredItems = null;
        s_lastItemQueryKey = string.Empty;
        s_allNpcs = null;
        s_filteredNpcs = null;
        s_lastNpcQueryKey = string.Empty;
        s_allBuffs = null;
        s_filteredBuffs = null;
        s_lastBuffQueryKey = string.Empty;
        s_cachedMagicPixelTex = null;
        s_cachedFont = null;
        s_mapUpdateFn = null;
    }

    private static string GetModDisplayName(MethodInfo? getModEntityMethod, ref PropertyInfo? modPropCache, int id)
    {
        if (getModEntityMethod == null) return "Vanilla";
        try
        {
            object? modEntity = getModEntityMethod.Invoke(null, new object[] { id });
            if (modEntity == null) return "Vanilla";

            modPropCache ??= modEntity.GetType().GetProperty("Mod");
            object? mod = modPropCache?.GetValue(modEntity);
            if (mod == null) return "Mod";

            if (s_modNameCache.TryGetValue(mod, out string? cached))
            {
                return cached;
            }

            Type modType = mod.GetType();
            s_modDispCleanProp ??= modType.GetProperty("DisplayNameClean");
            s_modDispProp ??= modType.GetProperty("DisplayName");
            s_modNameProp ??= modType.GetProperty("Name");

            string? disp = s_modDispCleanProp?.GetValue(mod) as string
                ?? s_modDispProp?.GetValue(mod) as string
                ?? s_modNameProp?.GetValue(mod) as string;
            string result = string.IsNullOrWhiteSpace(disp) ? "Mod" : disp;
            s_modNameCache[mod] = result;
            return result;
        }
        catch
        {
            return "Vanilla";
        }
    }

    private static void EnsureItemCatalog()
    {
        if (s_allItems != null) return;

        int count = (int)(s_itemCountProp?.GetValue(null) ?? s_itemCountField?.GetValue(null) ?? 0);
        if (count <= 1) return;

        var list = new List<ItemEntry>(count);
        IDictionary? samples = s_samplesItemsByTypeField?.GetValue(null) as IDictionary;

        for (int id = 1; id < count; id++)
        {
            string name = (s_langGetItemNameMethod?.Invoke(null, new object[] { id }) as string) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name)) continue;

            string modName = GetModDisplayName(s_getModItemMethod, ref s_modPropOnItem, id);
            bool isModded = modName != "Vanilla";
            int maxStack = 9999;

            if (samples != null && samples.Contains(id))
            {
                object? sampleItem = samples[id];
                if (sampleItem != null && s_itemMaxStackField != null)
                {
                    maxStack = Math.Max(1, (int)(s_itemMaxStackField.GetValue(sampleItem) ?? 1));
                }
            }

            list.Add(new ItemEntry
            {
                Id = id,
                Name = name,
                ModName = modName,
                IsModded = isModded,
                MaxStack = maxStack,
                SearchBlob = $"{name} {modName} {id}".ToLowerInvariant(),
            });
        }

        s_allItems = list;
        s_lastItemQueryKey = string.Empty;
    }

    private static List<ItemEntry> GetFilteredItems()
    {
        if (s_allItems == null) return new List<ItemEntry>();
        string key = $"{s_itemSearch}|{(int)s_itemSourceFilter}";
        if (s_filteredItems != null && s_lastItemQueryKey == key) return s_filteredItems;

        string q = s_itemSearch.Trim().ToLowerInvariant();
        var res = new List<ItemEntry>(q.Length == 0 ? s_allItems.Count : 128);
        foreach (ItemEntry item in s_allItems)
        {
            if (s_itemSourceFilter == SourceFilter.Modded && !item.IsModded) continue;
            if (s_itemSourceFilter == SourceFilter.Vanilla && item.IsModded) continue;
            if (q.Length > 0 && !item.SearchBlob.Contains(q, StringComparison.Ordinal)) continue;
            res.Add(item);
        }

        s_filteredItems = res;
        s_lastItemQueryKey = key;
        return res;
    }

    private static void EnsureNpcCatalog()
    {
        if (s_allNpcs != null) return;

        int count = (int)(s_npcCountProp?.GetValue(null) ?? s_npcCountField?.GetValue(null) ?? 0);
        if (count <= 1) return;

        var list = new List<NpcEntry>(count);
        IDictionary? samples = s_samplesNpcsByNetIdField?.GetValue(null) as IDictionary;
        bool[]? bestiaryBoss = s_npcSetBossBestiaryField?.GetValue(null) as bool[];

        for (int id = 1; id < count; id++)
        {
            string name = (s_langGetNpcNameMethod?.Invoke(null, new object[] { id }) as string) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name)) continue;

            string modName = GetModDisplayName(s_getModNpcMethod, ref s_modPropOnNpc, id);
            bool isBoss = bestiaryBoss != null && id < bestiaryBoss.Length && bestiaryBoss[id];
            if (!isBoss && samples != null && samples.Contains(id))
            {
                object? sampleNpc = samples[id];
                if (sampleNpc != null && s_npcBossField != null)
                {
                    isBoss = (bool)(s_npcBossField.GetValue(sampleNpc) ?? false);
                }
            }

            list.Add(new NpcEntry
            {
                Id = id,
                Name = name,
                ModName = modName,
                IsModded = modName != "Vanilla",
                IsBoss = isBoss,
                SearchBlob = $"{name} {modName} {id}".ToLowerInvariant(),
            });
        }

        s_allNpcs = list;
        s_lastNpcQueryKey = string.Empty;
    }

    private static List<NpcEntry> GetFilteredNpcs()
    {
        if (s_allNpcs == null) return new List<NpcEntry>();
        string key = $"{s_npcSearch}|{(s_npcBossOnly ? 1 : 0)}";
        if (s_filteredNpcs != null && s_lastNpcQueryKey == key) return s_filteredNpcs;

        string q = s_npcSearch.Trim().ToLowerInvariant();
        var res = new List<NpcEntry>(q.Length == 0 ? s_allNpcs.Count : 64);
        foreach (NpcEntry npc in s_allNpcs)
        {
            if (s_npcBossOnly && !npc.IsBoss) continue;
            if (q.Length > 0 && !npc.SearchBlob.Contains(q, StringComparison.Ordinal)) continue;
            res.Add(npc);
        }

        s_filteredNpcs = res;
        s_lastNpcQueryKey = key;
        return res;
    }

    private static void EnsureBuffCatalog()
    {
        if (s_allBuffs != null) return;

        int count = (int)(s_buffCountProp?.GetValue(null) ?? s_buffCountField?.GetValue(null) ?? 0);
        if (count <= 1) return;

        bool[]? debuffs = s_mainDebuffArrayField?.GetValue(null) as bool[];
        var list = new List<BuffEntry>(count);

        for (int id = 1; id < count; id++)
        {
            string name = (s_langGetBuffNameMethod?.Invoke(null, new object[] { id }) as string) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name)) continue;

            string modName = GetModDisplayName(s_getModBuffMethod, ref s_modPropOnBuff, id);
            bool isDebuff = debuffs != null && id < debuffs.Length && debuffs[id];

            list.Add(new BuffEntry
            {
                Id = id,
                Name = name,
                ModName = modName,
                IsModded = modName != "Vanilla",
                IsDebuff = isDebuff,
                SearchBlob = $"{name} {modName} {id}".ToLowerInvariant(),
            });
        }

        s_allBuffs = list;
        s_lastBuffQueryKey = string.Empty;
    }

    private static List<BuffEntry> GetFilteredBuffs()
    {
        if (s_allBuffs == null) return new List<BuffEntry>();
        string key = s_buffSearch;
        if (s_filteredBuffs != null && s_lastBuffQueryKey == key) return s_filteredBuffs;

        string q = s_buffSearch.Trim().ToLowerInvariant();
        var res = new List<BuffEntry>(q.Length == 0 ? s_allBuffs.Count : 64);
        foreach (BuffEntry buff in s_allBuffs)
        {
            if (q.Length > 0 && !buff.SearchBlob.Contains(q, StringComparison.Ordinal)) continue;
            res.Add(buff);
        }

        s_filteredBuffs = res;
        s_lastBuffQueryKey = key;
        return res;
    }

    // =========================================================================
    // Actions (Item Spawning + Singleplayer-Guarded Actions)
    // =========================================================================
    private static void SpawnItem(int itemId, int desiredStack)
    {
        try
        {
            object? player = s_mainLocalPlayerProp?.GetValue(null);
            Array? inv = s_plInventoryField?.GetValue(player) as Array;
            if (player == null || inv == null || s_itemType == null) return;

            int targetSlot = -1;
            object? targetItem = null;

            // Search main inventory + hotbar (slots 0..49)
            int limit = Math.Min(50, inv.Length);
            for (int i = 0; i < limit; i++)
            {
                object? slotObj = inv.GetValue(i);
                if (slotObj == null)
                {
                    slotObj = Activator.CreateInstance(s_itemType);
                    if (slotObj == null) continue;
                    inv.SetValue(slotObj, i);
                }
                bool isAir = s_itemIsAirProp != null
                    ? (bool)(s_itemIsAirProp.GetValue(slotObj) ?? false)
                    : ((int)(s_itemTypeField?.GetValue(slotObj) ?? 0) <= 0);
                if (isAir)
                {
                    targetSlot = i;
                    targetItem = slotObj;
                    break;
                }
            }

            // Fallback to mouseItem (network slot 58)
            if (targetItem == null)
            {
                object? mouseItem = s_mainMouseItemField?.GetValue(null);
                if (mouseItem != null)
                {
                    bool isAir = s_itemIsAirProp != null
                        ? (bool)(s_itemIsAirProp.GetValue(mouseItem) ?? false)
                        : ((int)(s_itemTypeField?.GetValue(mouseItem) ?? 0) <= 0);
                    if (isAir)
                    {
                        targetSlot = 58;
                        targetItem = mouseItem;
                    }
                }
            }

            if (targetItem == null)
            {
                SetToast("Inventory full!");
                return;
            }

            InvokeWithDefaults(s_itemSetDefaultsMethod, targetItem, itemId);

            int maxStack = Math.Max(1, (int)(s_itemMaxStackField?.GetValue(targetItem) ?? 1));
            int finalStack = Math.Clamp(desiredStack, 1, maxStack);
            s_itemStackField?.SetValue(targetItem, finalStack);

            if (targetSlot == 58 && inv.Length > 58)
            {
                inv.SetValue(targetItem, 58);
            }

            // Sync slot to server when in Multiplayer
            if (IsMultiplayer() && s_netSendDataMethod != null)
            {
                int myPlayer = (int)(s_mainMyPlayerField?.GetValue(null) ?? 0);
                int prefix = Convert.ToInt32(s_itemPrefixField?.GetValue(targetItem) ?? 0);
                InvokeWithDefaults(s_netSendDataMethod, null, 5, -1, -1, null, myPlayer, (float)targetSlot, (float)prefix);
            }

            PlayGrabSound();
            string itemName = (s_langGetItemNameMethod?.Invoke(null, new object[] { itemId }) as string) ?? $"Item #{itemId}";
            SetToast($"Spawned {itemName} x{finalStack} (slot {targetSlot})");
        }
        catch (Exception ex)
        {
            SetToast($"Spawn failed: {ex.Message}");
        }
    }

    private static void HealPlayer()
    {
        if (IsMultiplayer()) return;
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null) return;
        if (s_plStatLifeField != null && s_plStatLifeMax2Field != null)
            s_plStatLifeField.SetValue(player, s_plStatLifeMax2Field.GetValue(player));
        if (s_plStatManaField != null && s_plStatManaMax2Field != null)
            s_plStatManaField.SetValue(player, s_plStatManaMax2Field.GetValue(player));
        SetToast("Restored full Health & Mana");
    }

    private static void ClearPlayerDebuffs()
    {
        if (IsMultiplayer()) return;
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null || s_plDelBuffMethod == null) return;
        int[]? buffTypes = s_plBuffTypeField?.GetValue(player) as int[];
        bool[]? debuffs = s_mainDebuffArrayField?.GetValue(null) as bool[];
        if (buffTypes == null || debuffs == null) return;

        int removed = 0;
        for (int i = buffTypes.Length - 1; i >= 0; i--)
        {
            int bt = buffTypes[i];
            if (bt > 0 && bt < debuffs.Length && debuffs[bt])
            {
                s_plDelBuffMethod.Invoke(player, new object[] { i });
                removed++;
            }
        }
        SetToast($"Cleared {removed} debuff(s)");
    }

    private static void ClearAllPlayerBuffs()
    {
        if (IsMultiplayer()) return;
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null || s_plDelBuffMethod == null) return;
        int[]? buffTypes = s_plBuffTypeField?.GetValue(player) as int[];
        if (buffTypes == null) return;

        int removed = 0;
        for (int i = buffTypes.Length - 1; i >= 0; i--)
        {
            if (buffTypes[i] > 0)
            {
                s_plDelBuffMethod.Invoke(player, new object[] { i });
                removed++;
            }
        }
        SetToast($"Cleared {removed} buff(s)");
    }

    private static void ApplyPlayerBuff(BuffEntry entry)
    {
        if (IsMultiplayer()) return;
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null || s_plAddBuffMethod == null) return;
        InvokeWithDefaults(s_plAddBuffMethod, player, entry.Id, 30 * 60 * 60);
        SetToast($"Applied {entry.Name} (30m)");
    }

    private static void TeleportToSpawn()
    {
        if (IsMultiplayer()) return;
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null || s_plTeleportMethod == null || s_vec2Ctor == null) return;

        int sx = (int)(s_plSpawnXField?.GetValue(player) ?? -1);
        int sy = (int)(s_plSpawnYField?.GetValue(player) ?? -1);
        if (sx < 0 || sy < 0)
        {
            sx = (int)(s_mainSpawnTileXField?.GetValue(null) ?? 0);
            sy = (int)(s_mainSpawnTileYField?.GetValue(null) ?? 0);
        }
        object pos = s_vec2Ctor.Invoke(new object[] { sx * 16f, (sy - 3) * 16f });
        InvokeWithDefaults(s_plTeleportMethod, player, pos, 1, 0);
        SetToast($"Teleported to Spawn ({sx}, {sy})");
    }

    private static void ArmClickTeleport()
    {
        if (IsMultiplayer()) return;
        s_pendingCursorTeleport = true;
        s_visible = false;
        s_searchFocused = false;
        s_dragging = false;
        SetToast("Click-Teleport armed");
    }

    private static void ExecuteTeleportToCursor()
    {
        if (IsMultiplayer()) return;
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null || s_plTeleportMethod == null || s_vec2Ctor == null ||
            s_vec2XField == null || s_vec2YField == null) return;

        object? mouseWorld = s_mainMouseWorldProp?.GetValue(null);
        object dest;
        if (mouseWorld != null)
        {
            float wx = Convert.ToSingle(s_vec2XField.GetValue(mouseWorld));
            float wy = Convert.ToSingle(s_vec2YField.GetValue(mouseWorld));
            dest = s_vec2Ctor.Invoke(new object[] { wx - 10f, wy - 21f });
        }
        else
        {
            object? screenPos = s_mainScreenPosField?.GetValue(null);
            if (screenPos == null) return;
            float spX = Convert.ToSingle(s_vec2XField.GetValue(screenPos));
            float spY = Convert.ToSingle(s_vec2YField.GetValue(screenPos));
            dest = s_vec2Ctor.Invoke(new object[] { spX + GetRawMouseX() - 10f, spY + GetRawMouseY() - 21f });
        }
        InvokeWithDefaults(s_plTeleportMethod, player, dest, 1, 0);
        SetToast("Teleported to Cursor");
    }

    private static void RevealFullMap()
    {
        if (IsMultiplayer()) return;
        try
        {
            object? map = s_mainMapField?.GetValue(null);
            if (map == null) return;

            if (s_mapUpdateFn == null)
            {
                MethodInfo? updateMethod = map.GetType().GetMethod("Update", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(int), typeof(int), typeof(byte) }, null);
                if (updateMethod == null) return;

                var mP = Expression.Parameter(typeof(object), "map");
                var xP = Expression.Parameter(typeof(int), "x");
                var yP = Expression.Parameter(typeof(int), "y");
                var lP = Expression.Parameter(typeof(byte), "light");
                s_mapUpdateFn = Expression.Lambda<Action<object, int, int, byte>>(
                    Expression.Call(Expression.Convert(mP, map.GetType()), updateMethod, xP, yP, lP),
                    mP, xP, yP, lP
                ).Compile();
            }

            int maxX = (int)(s_mainMaxTilesXField?.GetValue(null) ?? 0);
            int maxY = (int)(s_mainMaxTilesYField?.GetValue(null) ?? 0);
            for (int x = 0; x < maxX; x++)
            {
                for (int y = 0; y < maxY; y++)
                {
                    s_mapUpdateFn(map, x, y, 255);
                }
            }
            s_mainUpdateMapField?.SetValue(null, true);
            s_mainRefreshMapField?.SetValue(null, true);
            SetToast($"Revealed full map ({maxX}x{maxY})");
        }
        catch (Exception ex)
        {
            SetToast($"Reveal map failed: {ex.Message}");
        }
    }

    private static void SetWorldTime(bool dayTime, double time, string label)
    {
        if (IsMultiplayer()) return;
        s_mainDayTimeField?.SetValue(null, dayTime);
        s_mainTimeField?.SetValue(null, time);
        if (s_freezeTime)
        {
            s_frozenDayTime = dayTime;
            s_frozenTime = time;
        }
        SetToast(label);
    }

    private static bool GetSandstormHappening()
    {
        if (s_sandHappeningProp != null) return (bool)(s_sandHappeningProp.GetValue(null) ?? false);
        if (s_sandHappeningField != null) return (bool)(s_sandHappeningField.GetValue(null) ?? false);
        return false;
    }

    private static void ToggleRain()
    {
        if (IsMultiplayer()) return;
        bool raining = (bool)(s_mainRainingField?.GetValue(null) ?? false);
        if (raining)
        {
            s_mainStopRainMethod?.Invoke(null, null);
            SetToast("Rain stopped");
        }
        else
        {
            s_mainStartRainMethod?.Invoke(null, null);
            SetToast("Rain started");
        }
    }

    private static void ToggleSandstorm()
    {
        if (IsMultiplayer()) return;
        if (GetSandstormHappening())
        {
            s_sandStopMethod?.Invoke(null, null);
            SetToast("Sandstorm stopped");
        }
        else
        {
            s_sandStartMethod?.Invoke(null, null);
            SetToast("Sandstorm started");
        }
    }

    private static void ClearWeather()
    {
        if (IsMultiplayer()) return;
        s_mainStopRainMethod?.Invoke(null, null);
        s_sandStopMethod?.Invoke(null, null);
        SetToast("Weather cleared");
    }

    private static void ButcherHostileNpcs()
    {
        if (IsMultiplayer()) return;
        Array? npcs = s_mainNpcArrayField?.GetValue(null) as Array;
        if (npcs == null) return;

        int killed = 0;
        for (int i = 0; i < npcs.Length; i++)
        {
            object? npc = npcs.GetValue(i);
            if (npc == null) continue;
            bool active = (bool)(s_npcActiveField?.GetValue(npc) ?? false);
            if (!active) continue;
            bool friendly = (bool)(s_npcFriendlyField?.GetValue(npc) ?? false);
            bool town = (bool)(s_npcTownField?.GetValue(npc) ?? false);
            if (friendly || town) continue;

            if (s_npcStrikeKillMethod != null)
            {
                s_npcStrikeKillMethod.Invoke(npc, null);
            }
            else
            {
                s_npcLifeField?.SetValue(npc, 0);
                s_npcActiveField?.SetValue(npc, false);
            }
            killed++;
        }
        SetToast($"Butchered {killed} hostile NPC(s)");
    }

    private static void ClearAllProjectiles()
    {
        if (IsMultiplayer()) return;
        Array? projs = s_mainProjArrayField?.GetValue(null) as Array;
        if (projs == null) return;

        int cleared = 0;
        for (int i = 0; i < projs.Length; i++)
        {
            object? proj = projs.GetValue(i);
            if (proj == null) continue;
            bool active = (bool)(s_projActiveField?.GetValue(proj) ?? false);
            if (!active) continue;
            s_projActiveField?.SetValue(proj, false);
            cleared++;
        }
        SetToast($"Cleared {cleared} projectile(s)");
    }

    private static void ClearDroppedItems()
    {
        if (IsMultiplayer()) return;
        Array? items = s_mainItemArrayField?.GetValue(null) as Array;
        if (items == null) return;

        int cleared = 0;
        for (int i = 0; i < items.Length; i++)
        {
            object? item = items.GetValue(i);
            if (item == null) continue;
            int type = (int)(s_itemTypeField?.GetValue(item) ?? 0);
            if (type <= 0) continue;

            if (s_itemTurnToAirMethod != null)
            {
                InvokeWithDefaults(s_itemTurnToAirMethod, item);
            }
            else
            {
                s_itemTypeField?.SetValue(item, 0);
                s_itemStackField?.SetValue(item, 0);
            }
            s_entityActiveField?.SetValue(item, false);
            cleared++;
        }
        SetToast($"Cleared {cleared} dropped item(s)");
    }

    private static void SpawnNpc(NpcEntry entry)
    {
        if (IsMultiplayer()) return;
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null || s_npcNewNpcMethod == null || s_plCenterProp == null ||
            s_vec2XField == null || s_vec2YField == null) return;

        object? center = s_plCenterProp.GetValue(player);
        if (center == null) return;

        int sx = (int)Convert.ToSingle(s_vec2XField.GetValue(center)) + 160;
        int sy = (int)Convert.ToSingle(s_vec2YField.GetValue(center)) - 40;
        object? source = s_plGetSourceMiscMethod?.Invoke(player, new object[] { "IosDebugMenu" })
            ?? s_entityNaturalSourceMethod?.Invoke(null, null);

        InvokeWithDefaults(s_npcNewNpcMethod, null, source, sx, sy, entry.Id);
        SetToast($"Spawned NPC: {entry.Name}");
    }

    private static void PlayGrabSound()
    {
        try
        {
            if (s_soundPlayMethod == null || s_soundGrabValue == null) return;
            InvokeWithDefaults(s_soundPlayMethod, null, s_soundGrabValue);
        }
        catch
        {
            // Audio feedback is best-effort
        }
    }

    // =========================================================================
    // ImGui-Style Drawing Primitives & Input Helpers
    // =========================================================================
    private static int GetRawMouseX()
    {
        if (s_piMouseXProp != null) return (int)(s_piMouseXProp.GetValue(null) ?? 0);
        if (s_piMouseXField != null) return (int)(s_piMouseXField.GetValue(null) ?? 0);
        return 0;
    }

    private static int GetRawMouseY()
    {
        if (s_piMouseYProp != null) return (int)(s_piMouseYProp.GetValue(null) ?? 0);
        if (s_piMouseYField != null) return (int)(s_piMouseYField.GetValue(null) ?? 0);
        return 0;
    }

    private static float GetUiScale()
    {
        float scale = 1f;
        if (s_mainUiScaleProp != null) scale = Convert.ToSingle(s_mainUiScaleProp.GetValue(null) ?? 1f);
        else if (s_mainUiScaleField != null) scale = Convert.ToSingle(s_mainUiScaleField.GetValue(null) ?? 1f);
        return scale > 0.01f ? scale : 1f;
    }

    private static (int x, int y) GetUiMouseInDraw()
    {
        // Inside PostDrawInterface, PlayerInput.SetZoom_UI() has already divided Main.mouseX/Y by UIScale.
        if (s_mainMouseXField != null && s_mainMouseYField != null)
        {
            s_lastDrawMx = (int)(s_mainMouseXField.GetValue(null) ?? 0);
            s_lastDrawMy = (int)(s_mainMouseYField.GetValue(null) ?? 0);
            return (s_lastDrawMx, s_lastDrawMy);
        }

        float scale = GetUiScale();
        s_lastDrawMx = (int)(GetRawMouseX() / scale);
        s_lastDrawMy = (int)(GetRawMouseY() / scale);
        return (s_lastDrawMx, s_lastDrawMy);
    }

    private static (int x, int y) GetPreUpdateUiMouse()
    {
        object? ms = s_piMouseInfoProp?.GetValue(null) ?? s_piMouseInfoField?.GetValue(null);
        if (ms != null)
        {
            float scale = GetUiScale();
            int rawX = s_msXProp != null ? (int)(s_msXProp.GetValue(ms) ?? 0) : (int)(s_msXField?.GetValue(ms) ?? 0);
            int rawY = s_msYProp != null ? (int)(s_msYProp.GetValue(ms) ?? 0) : (int)(s_msYField?.GetValue(ms) ?? 0);
            return ((int)(rawX / scale), (int)(rawY / scale));
        }

        if (s_lastDrawMx >= 0 && s_lastDrawMy >= 0)
        {
            return (s_lastDrawMx, s_lastDrawMy);
        }

        float s = GetUiScale();
        return ((int)(GetRawMouseX() / s), (int)(GetRawMouseY() / s));
    }

    private static int ReadAndConsumeScrollDelta()
    {
        int delta = 0;
        if (s_piScrollWheelUiProp != null)
        {
            delta = (int)(s_piScrollWheelUiProp.GetValue(null) ?? 0);
            if (delta != 0) s_piScrollWheelUiProp.SetValue(null, 0);
        }
        else if (s_piScrollWheelUiField != null)
        {
            delta = (int)(s_piScrollWheelUiField.GetValue(null) ?? 0);
            if (delta != 0) s_piScrollWheelUiField.SetValue(null, 0);
        }
        return delta;
    }

    private static void UpdateSearchTextInput()
    {
        bool enterDown = IsKeyDown(s_keyEnter);
        if (!s_searchFocused)
        {
            s_prevEnterDown = enterDown;
            return;
        }

        if (enterDown && !s_prevEnterDown)
        {
            s_searchFocused = false;
            s_prevEnterDown = enterDown;
            return;
        }
        s_prevEnterDown = enterDown;

        if (s_mainGetInputTextMethod == null) return;

        if (s_piWritingTextProp != null) s_piWritingTextProp.SetValue(null, true);
        else s_piWritingTextField?.SetValue(null, true);

        object? mainInst = s_mainInstanceField?.GetValue(null);
        if (mainInst != null) s_mainHandleImeMethod?.Invoke(mainInst, null);

        if (s_tab == DebugTab.Items)
        {
            string updated = (InvokeWithDefaults(s_mainGetInputTextMethod, null, s_itemSearch) as string) ?? s_itemSearch;
            if (updated != s_itemSearch)
            {
                s_itemSearch = updated;
                s_itemScroll = 0;
            }
        }
        else if (s_tab == DebugTab.Npcs)
        {
            string updated = (InvokeWithDefaults(s_mainGetInputTextMethod, null, s_npcSearch) as string) ?? s_npcSearch;
            if (updated != s_npcSearch)
            {
                s_npcSearch = updated;
                s_npcScroll = 0;
            }
        }
        else if (s_tab == DebugTab.Buffs)
        {
            string updated = (InvokeWithDefaults(s_mainGetInputTextMethod, null, s_buffSearch) as string) ?? s_buffSearch;
            if (updated != s_buffSearch)
            {
                s_buffSearch = updated;
                s_buffScroll = 0;
            }
        }
    }

    private static void DrawSearchBox(
        object sb,
        int x,
        int y,
        int w,
        int h,
        string text,
        string placeholder,
        int mx,
        int my,
        bool justLeft)
    {
        bool hover = mx >= x && mx <= x + w && my >= y && my <= y + h;
        if (justLeft)
        {
            s_searchFocused = hover;
        }

        DrawFilledRect(sb, x, y, w, h, ColInputBg);
        DrawBorder(sb, x, y, w, h, s_searchFocused ? ColAccent : (hover ? ColBtnHover : ColBorder));

        bool empty = string.IsNullOrEmpty(text);
        string shown = empty && !s_searchFocused ? placeholder : text;
        if (s_searchFocused && (Environment.TickCount64 / 450) % 2 == 0)
        {
            shown += "|";
        }
        uint col = empty && !s_searchFocused ? ColMuted : ColText;
        DrawText(sb, Truncate(shown, 46), x + 8, y + 4, col, 0.78f);
    }

    private static int DrawTabButton(
        object sb,
        string label,
        DebugTab tab,
        int x,
        int y,
        int w,
        int h,
        int mx,
        int my,
        bool justLeft)
    {
        bool active = s_tab == tab;
        bool hover = mx >= x && mx <= x + w && my >= y && my <= y + h;
        uint bg = active ? ColAccent : (hover ? ColBtnHover : ColBtn);
        DrawFilledRect(sb, x, y, w, h, bg);
        DrawBorder(sb, x, y, w, h, active ? ColAccent : ColBorder);
        DrawTextCentered(sb, label, x, y, w, h, ColText, 0.78f);

        if (hover && justLeft)
        {
            s_tab = tab;
            s_searchFocused = false;
        }
        return w;
    }

    private static bool DrawButton(
        object sb,
        string label,
        int x,
        int y,
        int w,
        int h,
        int mx,
        int my,
        bool justLeft,
        uint normalBg,
        uint hoverBg,
        float textScale = 0.78f)
    {
        bool hover = mx >= x && mx <= x + w && my >= y && my <= y + h;
        DrawFilledRect(sb, x, y, w, h, hover ? hoverBg : normalBg);
        DrawBorder(sb, x, y, w, h, ColBorder);
        DrawTextCentered(sb, label, x, y, w, h, ColText, textScale);
        return hover && justLeft;
    }

    private static bool DrawToggleButton(
        object sb,
        string label,
        bool active,
        int x,
        int y,
        int w,
        int h,
        int mx,
        int my,
        bool justLeft)
    {
        bool hover = mx >= x && mx <= x + w && my >= y && my <= y + h;
        uint bg = active ? ColActiveGreen : (hover ? ColBtnHover : ColBtn);
        DrawFilledRect(sb, x, y, w, h, bg);
        DrawBorder(sb, x, y, w, h, active ? ColSpBadge : ColBorder);
        DrawTextCentered(sb, label, x, y, w, h, ColText, 0.78f);
        return hover && justLeft;
    }

    private static void DrawScrollbar(object sb, int x, int y, int w, int h, int scroll, int visible, int total)
    {
        DrawFilledRect(sb, x, y, w, h, Rgba(20, 22, 28, 200));
        if (total <= visible || total <= 0) return;

        int thumbH = Math.Max(18, (int)((double)visible / total * h));
        int maxScroll = Math.Max(1, total - visible);
        int thumbY = y + (int)((double)scroll / maxScroll * (h - thumbH));
        DrawFilledRect(sb, x + 1, thumbY, w - 2, thumbH, ColAccent);
    }

    private static void DrawItemIcon(object sb, int itemId, int x, int y, int boxSize)
    {
        if (s_drawTexSrcDestFn == null || s_itemTexArrayField == null) return;

        Array? itemAssets = s_itemTexArrayField.GetValue(null) as Array;
        if (itemAssets == null || itemId <= 0 || itemId >= itemAssets.Length) return;

        object? asset = itemAssets.GetValue(itemId);
        if (asset == null) return;

        bool loaded = (bool)(s_itemAssetIsLoadedProp?.GetValue(asset) ?? false);
        if (!loaded)
        {
            object? mainInst = s_mainInstanceField?.GetValue(null);
            if (mainInst != null) s_mainLoadItemMethod?.Invoke(mainInst, new object[] { itemId });
            loaded = (bool)(s_itemAssetIsLoadedProp?.GetValue(asset) ?? false);
            if (!loaded) return;
        }

        object? tex = s_itemAssetValueProp?.GetValue(asset);
        if (tex == null) return;

        int srcX = 0, srcY = 0, srcW = 0, srcH = 0;
        Array? anims = s_mainItemAnimationsField?.GetValue(null) as Array;
        object? anim = (anims != null && itemId < anims.Length) ? anims.GetValue(itemId) : null;
        if (anim != null && s_drawAnimGetFrameMethod != null)
        {
            try
            {
                object? rect = s_drawAnimGetFrameMethod.Invoke(anim, new object[] { tex, -1 });
                if (rect != null)
                {
                    srcX = (int)(s_rectXField?.GetValue(rect) ?? 0);
                    srcY = (int)(s_rectYField?.GetValue(rect) ?? 0);
                    srcW = (int)(s_rectWField?.GetValue(rect) ?? 0);
                    srcH = (int)(s_rectHField?.GetValue(rect) ?? 0);
                }
            }
            catch
            {
                srcW = 0;
            }
        }

        if (srcW <= 0 || srcH <= 0)
        {
            srcX = 0;
            srcY = 0;
            srcW = (int)(s_texWProp?.GetValue(tex) ?? 0);
            srcH = (int)(s_texHProp?.GetValue(tex) ?? 0);
        }

        if (srcW <= 0 || srcH <= 0) return;

        float fit = Math.Min((float)boxSize / srcW, (float)boxSize / srcH);
        int dw = Math.Max(1, (int)MathF.Round(srcW * fit));
        int dh = Math.Max(1, (int)MathF.Round(srcH * fit));
        int dx = x + (boxSize - dw) / 2;
        int dy = y + (boxSize - dh) / 2;

        s_drawTexSrcDestFn(sb, tex, dx, dy, dw, dh, srcX, srcY, srcW, srcH, 0xFFFFFFFFu);
    }

    private static void DrawFilledRect(object sb, int x, int y, int w, int h, uint packedColor)
    {
        if (w <= 0 || h <= 0 || s_drawRectFn == null || GetMagicPixelObject() == null) return;
        s_drawRectFn(sb, x, y, w, h, packedColor);
    }

    private static void DrawBorder(object sb, int x, int y, int w, int h, uint packedColor)
    {
        if (w <= 1 || h <= 1 || s_drawRectFn == null || GetMagicPixelObject() == null) return;
        s_drawRectFn(sb, x, y, w, 1, packedColor);
        s_drawRectFn(sb, x, y + h - 1, w, 1, packedColor);
        s_drawRectFn(sb, x, y, 1, h, packedColor);
        s_drawRectFn(sb, x + w - 1, y, 1, h, packedColor);
    }

    private static void DrawText(object sb, string text, float x, float y, uint packedColor, float scale)
    {
        object? font = GetMouseFont();
        if (font == null || string.IsNullOrEmpty(text)) return;
        s_drawTextFn?.Invoke(sb, font, text, x, y, packedColor, scale);
    }

    private static void DrawTextCentered(object sb, string text, int x, int y, int w, int h, uint packedColor, float scale)
    {
        object? font = GetMouseFont();
        if (font == null || string.IsNullOrEmpty(text)) return;
        float textW = (s_measureTextWidthFn?.Invoke(font, text) ?? (text.Length * 9f)) * scale;
        float textH = 22f * scale;
        float tx = x + Math.Max(2f, (w - textW) * 0.5f);
        float ty = y + Math.Max(1f, (h - textH) * 0.5f);
        s_drawTextFn?.Invoke(sb, font, text, tx, ty, packedColor, scale);
    }

    private static void DrawTextRight(object sb, string text, int rightX, float y, uint packedColor, float scale)
    {
        object? font = GetMouseFont();
        if (font == null || string.IsNullOrEmpty(text)) return;
        float textW = (s_measureTextWidthFn?.Invoke(font, text) ?? (text.Length * 9f)) * scale;
        s_drawTextFn?.Invoke(sb, font, text, rightX - textW, y, packedColor, scale);
    }

    private static string Truncate(string s, int maxChars)
    {
        if (s.Length <= maxChars) return s;
        return string.Concat(s.AsSpan(0, maxChars - 3), "...");
    }

    private static void SetToast(string msg)
    {
        s_statusText = msg;
        s_statusExpireTickMs = Environment.TickCount64 + 3200;
    }

    private static void LogThrottled(string msg)
    {
        if (s_errorCount < 10)
        {
            s_errorCount++;
            s_log?.Invoke($"[DebugMenu] {msg}");
        }
    }
}
