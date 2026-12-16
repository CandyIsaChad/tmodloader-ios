using System.Globalization;
using System.Reflection;

namespace ManagedProbe;

public static partial class IosDebugMenu
{
    // =========================================================================
    // Item Editor Reflection Handles
    // =========================================================================
    private static FieldInfo? s_itemKnockBackField;
    private static FieldInfo? s_itemUseTimeField;
    private static FieldInfo? s_itemUseAnimField;
    private static FieldInfo? s_itemShootField;
    private static FieldInfo? s_itemShootSpeedField;
    private static FieldInfo? s_itemScaleField;
    private static FieldInfo? s_itemManaField;
    private static FieldInfo? s_itemValueField;
    private static FieldInfo? s_itemBuffTypeField;
    private static FieldInfo? s_itemBuffTimeField;
    private static FieldInfo? s_itemAutoReuseField;
    private static FieldInfo? s_itemChannelField;
    private static FieldInfo? s_itemNoMeleeField;
    private static FieldInfo? s_itemNoUseGraphicField;
    private static FieldInfo? s_itemFavoritedField;

    // =========================================================================
    // Item Editor UI State
    // =========================================================================
    private static int s_editorSlot = -1; // -1 = currently HeldItem
    private static int s_editorScroll;
    private static string? s_editorFocusedKey;
    private static string s_editorInputBuf = string.Empty;
    private static bool s_editorSelectAll;
    private static Action<string>? s_editorCommitCallback;

    private static void ResolveItemEditorHandles(Type? itemType)
    {
        if (itemType == null) return;
        const BindingFlags BFI = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        s_itemKnockBackField = itemType.GetField("knockBack", BFI);
        s_itemUseTimeField = itemType.GetField("useTime", BFI);
        s_itemUseAnimField = itemType.GetField("useAnimation", BFI);
        s_itemShootField = itemType.GetField("shoot", BFI);
        s_itemShootSpeedField = itemType.GetField("shootSpeed", BFI);
        s_itemScaleField = itemType.GetField("scale", BFI);
        s_itemManaField = itemType.GetField("mana", BFI);
        s_itemValueField = itemType.GetField("value", BFI);
        s_itemBuffTypeField = itemType.GetField("buffType", BFI);
        s_itemBuffTimeField = itemType.GetField("buffTime", BFI);
        s_itemAutoReuseField = itemType.GetField("autoReuse", BFI);
        s_itemChannelField = itemType.GetField("channel", BFI);
        s_itemNoMeleeField = itemType.GetField("noMelee", BFI);
        s_itemNoUseGraphicField = itemType.GetField("noUseGraphic", BFI);
        s_itemFavoritedField = itemType.GetField("favorited", BFI);
    }

    // Hooks called by unified text input in IosDebugMenu.cs
    private static bool IsEditorFieldFocused() => s_editorFocusedKey != null;
    private static string GetEditorFieldText() => s_editorInputBuf;
    private static bool GetEditorFieldSelectAll() => s_editorSelectAll;

    private static void SetEditorFieldText(string value, bool selectAll)
    {
        s_editorInputBuf = value;
        s_editorSelectAll = selectAll;
    }

    private static void CancelEditorFieldFocus()
    {
        s_editorFocusedKey = null;
        s_editorInputBuf = string.Empty;
        s_editorSelectAll = false;
        s_editorCommitCallback = null;
    }

    private static void CommitFocusedEditorField()
    {
        Action<string>? cb = s_editorCommitCallback;
        string buf = s_editorInputBuf;
        CancelEditorFieldFocus();
        cb?.Invoke(buf);
    }

    private static (object? item, int slot) GetEditorTargetItem()
    {
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null) return (null, -1);

        Array? inv = s_plInventoryField?.GetValue(player) as Array;
        int slot = s_editorSlot >= 0 ? s_editorSlot : (int)(s_plSelectedItemField?.GetValue(player) ?? 0);
        if (inv == null || slot < 0 || slot >= inv.Length) return (null, -1);
        return (inv.GetValue(slot), slot);
    }

    private static void DrawItemEditorTab(
        object sb,
        int x,
        int y,
        int w,
        int h,
        int mx,
        int my,
        bool leftDown,
        bool justLeft,
        int scrollDelta)
    {
        (object? item, int slot) = GetEditorTargetItem();

        // --- Header Card (Target Item Preview + Slot Selector + Presets) ---
        int cardH = 62;
        DrawFilledRect(sb, x, y, w, cardH, ColHeaderBg);
        DrawBorder(sb, x, y, w, cardH, ColBorder);

        int itemType = item != null ? (int)(s_itemTypeField?.GetValue(item) ?? 0) : 0;
        bool hasItem = item != null && itemType > 0;

        // Slot controls (top-right of header)
        int slotCtrlW = 148;
        int slotCtrlX = x + w - slotCtrlW - 6;
        int slotCtrlY = y + 5;
        if (DrawButton(sb, "<", slotCtrlX, slotCtrlY, 22, 22, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            s_editorSlot = s_editorSlot <= 0 ? 49 : s_editorSlot - 1;
            CancelEditorFieldFocus();
        }
        string slotText = s_editorSlot < 0 ? $"Held (#{slot + 1})" : $"Slot #{slot + 1}";
        if (DrawButton(sb, slotText, slotCtrlX + 24, slotCtrlY, 98, 22, mx, my, justLeft, s_editorSlot < 0 ? ColAccentDim : ColBtn, ColAccent, 0.70f))
        {
            s_editorSlot = -1; // Snap back to Held item
            CancelEditorFieldFocus();
        }
        if (DrawButton(sb, ">", slotCtrlX + 124, slotCtrlY, 22, 22, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            s_editorSlot = s_editorSlot < 0 ? 0 : (s_editorSlot + 1) % 50;
            CancelEditorFieldFocus();
        }

        // Item icon & title (top-left)
        DrawFilledRect(sb, x + 8, y + 8, 46, 46, ColTileBg);
        DrawBorder(sb, x + 8, y + 8, 46, 46, hasItem ? ColAccent : ColBorder);
        if (hasItem)
        {
            DrawItemIcon(sb, itemType, x + 13, y + 13, 36);
            string itemName = (s_langGetItemNameMethod?.Invoke(null, new object[] { itemType }) as string) ?? $"Item #{itemType}";
            string modName = GetModDisplayName(s_getModItemMethod, ref s_modPropOnItem, itemType);
            int pfx = Convert.ToInt32(s_itemPrefixField?.GetValue(item) ?? 0);
            int rare = (int)(s_itemRareField?.GetValue(item) ?? 0);

            int titleMaxW = Math.Max(120, slotCtrlX - (x + 64) - 8);
            DrawText(sb, FitText($"{itemName} (#{itemType})", titleMaxW, 0.80f), x + 62, y + 6, GetRarityColor(rare), 0.80f);
            DrawText(sb, FitText($"[{modName}]  |  Prefix: {pfx}", titleMaxW, 0.68f), x + 62, y + 23, ColMuted, 0.68f);
        }
        else
        {
            DrawText(sb, "Empty Slot (Hold an item or pick a slot)", x + 62, y + 12, ColMuted, 0.78f);
        }

        // Action row inside bottom of header card
        int actY = y + 36;
        int actX = x + 62;
        int actAvailW = w - 68;
        int btnW = (actAvailW - 16) / 5;
        if (DrawButton(sb, "OP Preset", actX, actY, btnW, 21, mx, my, justLeft, ColAccentDim, ColAccent, 0.68f) && hasItem)
        {
            ApplyOpItemPreset(item!, slot);
        }
        if (DrawButton(sb, "Duplicate", actX + (btnW + 4), actY, btnW, 21, mx, my, justLeft, ColBtn, ColBtnHover, 0.68f) && hasItem)
        {
            DuplicateEditorItem(item!);
        }
        if (DrawButton(sb, "Max Stack", actX + (btnW + 4) * 2, actY, btnW, 21, mx, my, justLeft, ColBtn, ColBtnHover, 0.68f) && hasItem)
        {
            int maxStk = Math.Max(1, (int)(s_itemMaxStackField?.GetValue(item!) ?? 1));
            s_itemStackField?.SetValue(item!, maxStk);
            SyncInventorySlotIfMp(slot, item!);
            SetToast($"Stack -> {maxStk}");
        }
        if (DrawButton(sb, "Reset Item", actX + (btnW + 4) * 3, actY, btnW, 21, mx, my, justLeft, ColBtn, ColBtnHover, 0.68f) && hasItem)
        {
            InvokeWithDefaults(s_itemSetDefaultsMethod, item!, itemType);
            SyncInventorySlotIfMp(slot, item!);
            SetToast("Reset item to defaults");
        }
        if (DrawButton(sb, "Clear Slot", actX + (btnW + 4) * 4, actY, w - (actX + (btnW + 4) * 4 - x) - 6, 21, mx, my, justLeft, ColDanger, ColDangerHover, 0.68f) && hasItem)
        {
            InvokeWithDefaults(s_itemTurnToAirMethod, item!);
            SyncInventorySlotIfMp(slot, item!);
            SetToast($"Cleared slot #{slot + 1}");
            return;
        }

        // --- Scrollable Editor Body ---
        int bodyY = y + cardH + 6;
        int bodyH = h - cardH - 6;
        DrawFilledRect(sb, x, bodyY, w, bodyH, ColInputBg);
        DrawBorder(sb, x, bodyY, w, bodyH, ColBorder);

        if (!hasItem)
        {
            // Even on an empty slot, let the user type an Item ID to spawn directly into this slot!
            DrawTextCentered(sb, "Hold any item (or use < > to pick a slot) to edit all stats, prefixes & flags.", x, bodyY, w, bodyH - 40, ColMuted, 0.78f);
            if (DrawButton(sb, "Spawn Item #1 (Iron Pickaxe) Into Slot", x + (w - 280) / 2, bodyY + bodyH / 2 + 6, 280, 28, mx, my, justLeft, ColAccentDim, ColAccent, 0.74f))
            {
                if (item != null)
                {
                    InvokeWithDefaults(s_itemSetDefaultsMethod, item, 1);
                    SyncInventorySlotIfMp(slot, item);
                    SetToast($"Spawned Iron Pickaxe in slot #{slot + 1}");
                }
            }
            return;
        }

        // Build rows dynamically: 12 pairs of numeric rows + Prefix Pills + 8 Flag Toggles
        // Each logical "row" is 28px tall -> total ~16 logical rows.
        const int totalLogicalRows = 16;
        const int rowH = 28;
        int visibleRows = Math.Max(1, (bodyH - 6) / rowH);
        int maxScroll = Math.Max(0, totalLogicalRows - visibleRows);

        if (scrollDelta != 0 && mx >= x && mx <= x + w && my >= bodyY && my <= bodyY + bodyH)
        {
            s_editorScroll += scrollDelta > 0 ? -2 : 2;
        }
        s_editorScroll = Math.Clamp(s_editorScroll, 0, maxScroll);

        int scrollW = 10;
        int innerW = w - scrollW - 10;
        int colW = (innerW - 10) / 2;
        int col1X = x + 6;
        int col2X = x + 6 + colW + 10;
        bool shift = IsShiftDown();

        for (int vis = 0; vis < visibleRows; vis++)
        {
            int r = s_editorScroll + vis;
            if (r >= totalLogicalRows) break;
            int ry = bodyY + 4 + vis * rowH;

            switch (r)
            {
                case 0:
                    DrawIntEditorRow(sb, "id_morph", "Item ID (Morph)", itemType, 1, shift ? 100 : 1, 1, 999999, col1X, ry, colW, mx, my, justLeft, v =>
                    {
                        InvokeWithDefaults(s_itemSetDefaultsMethod, item!, v);
                        SyncInventorySlotIfMp(slot, item!);
                        SetToast($"Morphed into item #{v}");
                    });
                    DrawIntEditorRow(sb, "raw_type", "Raw Type", itemType, 1, shift ? 100 : 1, 0, 999999, col2X, ry, colW, mx, my, justLeft, v =>
                    {
                        s_itemTypeField?.SetValue(item!, v);
                        SyncInventorySlotIfMp(slot, item!);
                        SetToast($"Raw type -> {v}");
                    });
                    break;

                case 1:
                    DrawIntFieldRow(sb, "stack", "Stack", s_itemStackField, item!, slot, shift ? 100 : 1, 1, 999999, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "maxStack", "Max Stack", s_itemMaxStackField, item!, slot, shift ? 100 : 10, 1, 999999, col2X, ry, colW, mx, my, justLeft);
                    break;

                case 2:
                    DrawIntFieldRow(sb, "damage", "Damage", s_itemDamageField, item!, slot, shift ? 100 : 10, -1, 999999, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "crit", "Crit Bonus %", s_itemCritField, item!, slot, shift ? 25 : 5, 0, 1000, col2X, ry, colW, mx, my, justLeft);
                    break;

                case 3:
                    DrawIntFieldRow(sb, "useTime", "Use Time", s_itemUseTimeField, item!, slot, shift ? 5 : 1, 1, 600, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "useAnim", "Use Animation", s_itemUseAnimField, item!, slot, shift ? 5 : 1, 1, 600, col2X, ry, colW, mx, my, justLeft);
                    break;

                case 4:
                    DrawIntFieldRow(sb, "shoot", "Shoot Proj ID", s_itemShootField, item!, slot, shift ? 50 : 1, 0, 99999, col1X, ry, colW, mx, my, justLeft);
                    DrawFloatFieldRow(sb, "shootSpeed", "Shoot Speed", s_itemShootSpeedField, item!, slot, shift ? 10f : 1f, 0f, 100f, col2X, ry, colW, mx, my, justLeft);
                    break;

                case 5:
                    DrawFloatFieldRow(sb, "scale", "Scale", s_itemScaleField, item!, slot, shift ? 1f : 0.25f, 0.1f, 25f, col1X, ry, colW, mx, my, justLeft);
                    DrawFloatFieldRow(sb, "knockBack", "Knockback", s_itemKnockBackField, item!, slot, shift ? 5f : 1f, 0f, 100f, col2X, ry, colW, mx, my, justLeft);
                    break;

                case 6:
                    DrawIntFieldRow(sb, "defense", "Defense", s_itemDefenseField, item!, slot, shift ? 25 : 5, 0, 9999, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "mana", "Mana Cost", s_itemManaField, item!, slot, shift ? 10 : 1, 0, 9999, col2X, ry, colW, mx, my, justLeft);
                    break;

                case 7:
                    DrawIntFieldRow(sb, "pick", "Pick Power %", s_itemPickField, item!, slot, shift ? 100 : 25, 0, 5000, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "axe", "Axe (x5%)", s_itemAxeField, item!, slot, shift ? 20 : 5, 0, 1000, col2X, ry, colW, mx, my, justLeft);
                    break;

                case 8:
                    DrawIntFieldRow(sb, "hammer", "Hammer Power", s_itemHammerField, item!, slot, shift ? 50 : 10, 0, 5000, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "rare", "Rarity", s_itemRareField, item!, slot, 1, -13, 20, col2X, ry, colW, mx, my, justLeft);
                    break;

                case 9:
                    DrawIntFieldRow(sb, "healLife", "Heal Life", s_itemHealLifeField, item!, slot, shift ? 100 : 25, 0, 99999, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "healMana", "Heal Mana", s_itemHealManaField, item!, slot, shift ? 100 : 25, 0, 99999, col2X, ry, colW, mx, my, justLeft);
                    break;

                case 10:
                    DrawIntFieldRow(sb, "buffType", "Buff ID", s_itemBuffTypeField, item!, slot, shift ? 10 : 1, 0, 99999, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "value", "Value (Copper)", s_itemValueField, item!, slot, shift ? 100000 : 10000, 0, int.MaxValue / 2, col2X, ry, colW, mx, my, justLeft);
                    break;

                case 11:
                {
                    int curPfx = Convert.ToInt32(s_itemPrefixField?.GetValue(item!) ?? 0);
                    DrawIntEditorRow(sb, "prefix", "Prefix ID", curPfx, 0, 1, 0, 255, col1X, ry, colW, mx, my, justLeft, v =>
                    {
                        ApplyExactPrefix(item!, slot, v);
                    });
                    int curTile = (int)(s_itemCreateTileField?.GetValue(item!) ?? -1);
                    DrawIntFieldRow(sb, "createTile", "Create Tile ID", s_itemCreateTileField, item!, slot, shift ? 20 : 1, -1, 99999, col2X, ry, colW, mx, my, justLeft);
                    _ = curTile;
                    break;
                }

                case 12:
                    DrawPrefixQuickBar(sb, item!, slot, col1X, ry, innerW, mx, my, justLeft);
                    break;

                case 13:
                    DrawBoolFlagRow(sb, col1X, ry, innerW, mx, my, justLeft, item!, slot,
                        ("AutoReuse", s_itemAutoReuseField),
                        ("Consumable", s_itemConsumableField),
                        ("Accessory", s_itemAccessoryField),
                        ("Material", s_itemMaterialField));
                    break;

                case 14:
                    DrawBoolFlagRow(sb, col1X, ry, innerW, mx, my, justLeft, item!, slot,
                        ("Channel", s_itemChannelField),
                        ("NoMelee", s_itemNoMeleeField),
                        ("NoUseGfx", s_itemNoUseGraphicField),
                        ("Favorited", s_itemFavoritedField));
                    break;

                case 15:
                {
                    int curBuffTicks = (int)(s_itemBuffTimeField?.GetValue(item!) ?? 0);
                    DrawIntEditorRow(sb, "buffSec", "Buff Dur (sec)", curBuffTicks / 60, 0, shift ? 300 : 60, 0, 360000, col1X, ry, colW, mx, my, justLeft, sec =>
                    {
                        s_itemBuffTimeField?.SetValue(item!, sec * 60);
                        SetToast($"Buff duration -> {sec}s");
                    });
                    DrawIntFieldRow(sb, "createWall", "Create Wall ID", s_itemCreateWallField, item!, slot, shift ? 20 : 1, -1, 99999, col2X, ry, colW, mx, my, justLeft);
                    break;
                }
            }
        }

        s_editorScroll = DrawInteractiveScrollbar(
            sb, x + w - scrollW - 2, bodyY + 2, scrollW, bodyH - 4,
            s_editorScroll, visibleRows, totalLogicalRows, mx, my, leftDown, justLeft);
    }

    private static void DrawPrefixQuickBar(object sb, object item, int slot, int x, int y, int w, int mx, int my, bool justLeft)
    {
        DrawText(sb, "Prefix:", x + 2, y + 5, ColMuted, 0.70f);
        ReadOnlySpan<(string name, int id)> prefixes = new[]
        {
            ("None", 0),
            ("Legend", 81),
            ("Mythic", 83),
            ("Unreal", 82),
            ("Godly", 59),
            ("Ward", 65),
            ("Menace", 69),
            ("Lucky", 68),
            ("Quick", 71),
            ("Rand", -2),
        };
        int px = x + 52;
        int avail = w - 52;
        int pw = Math.Max(36, (avail - (prefixes.Length - 1) * 3) / prefixes.Length);
        int curPfx = Convert.ToInt32(s_itemPrefixField?.GetValue(item) ?? 0);

        for (int i = 0; i < prefixes.Length; i++)
        {
            bool active = prefixes[i].id >= 0 && curPfx == prefixes[i].id;
            uint bg = active ? ColAccent : ColBtn;
            if (DrawButton(sb, prefixes[i].name, px, y + 2, pw, 22, mx, my, justLeft, bg, ColBtnHover, 0.64f))
            {
                ApplyExactPrefix(item, slot, prefixes[i].id);
            }
            px += pw + 3;
        }
    }

    private static void ApplyExactPrefix(object item, int slot, int prefixId)
    {
        if (prefixId == 0)
        {
            if (s_itemPrefixField != null)
            {
                s_itemPrefixField.SetValue(item, s_itemPrefixField.FieldType == typeof(byte) ? (object)(byte)0 : 0);
            }
            SyncInventorySlotIfMp(slot, item);
            SetToast("Prefix cleared");
            return;
        }

        object? ok = InvokeWithDefaults(s_itemPrefixMethod, item, prefixId);
        if (ok is bool b && b)
        {
            SyncInventorySlotIfMp(slot, item);
            int actual = Convert.ToInt32(s_itemPrefixField?.GetValue(item) ?? prefixId);
            SetToast($"Applied prefix #{actual}");
        }
        else if (prefixId > 0 && s_itemPrefixField != null)
        {
            // Force-assign prefix ID if standard Prefix() declined it
            object val = s_itemPrefixField.FieldType == typeof(byte) ? (byte)Math.Clamp(prefixId, 0, 255) : prefixId;
            s_itemPrefixField.SetValue(item, val);
            SyncInventorySlotIfMp(slot, item);
            SetToast($"Forced prefix #{prefixId}");
        }
        else
        {
            SetToast("Item rejected random prefix");
        }
    }

    private static void DrawBoolFlagRow(
        object sb,
        int x,
        int y,
        int w,
        int mx,
        int my,
        bool justLeft,
        object item,
        int slot,
        params (string label, FieldInfo? field)[] flags)
    {
        int bw = (w - (flags.Length - 1) * 6) / flags.Length;
        for (int i = 0; i < flags.Length; i++)
        {
            FieldInfo? f = flags[i].field;
            bool cur = f != null && (bool)(f.GetValue(item) ?? false);
            int bx = x + i * (bw + 6);
            if (DrawToggleButton(sb, flags[i].label, cur, bx, y + 1, bw, 24, mx, my, justLeft) && f != null)
            {
                f.SetValue(item, !cur);
                SyncInventorySlotIfMp(slot, item);
                SetToast($"{flags[i].label} -> {(!cur ? "ON" : "OFF")}");
            }
        }
    }

    private static void DrawIntFieldRow(
        object sb,
        string key,
        string label,
        FieldInfo? field,
        object item,
        int slot,
        int step,
        int min,
        int max,
        int x,
        int y,
        int w,
        int mx,
        int my,
        bool justLeft)
    {
        int cur = field != null ? Convert.ToInt32(field.GetValue(item) ?? 0) : 0;
        DrawIntEditorRow(sb, key, label, cur, min, step, min, max, x, y, w, mx, my, justLeft, v =>
        {
            if (field == null) return;
            object boxed = field.FieldType == typeof(byte) ? (byte)Math.Clamp(v, 0, 255)
                : field.FieldType == typeof(short) ? (short)Math.Clamp(v, short.MinValue, short.MaxValue)
                : v;
            field.SetValue(item, boxed);
            SyncInventorySlotIfMp(slot, item);
            SetToast($"{label} -> {v}");
        });
    }

    private static void DrawIntEditorRow(
        object sb,
        string key,
        string label,
        int value,
        int defaultVal,
        int step,
        int min,
        int max,
        int x,
        int y,
        int w,
        int mx,
        int my,
        bool justLeft,
        Action<int> onSet)
    {
        _ = defaultVal;
        int labelW = Math.Min(126, w / 2 - 10);
        int ctrlX = x + labelW;
        int ctrlW = w - labelW;
        int stepW = 24;
        int boxW = Math.Max(46, ctrlW - stepW * 2 - 6);

        DrawText(sb, FitText(label, labelW - 4, 0.72f), x + 2, y + 5, ColText, 0.72f);

        if (DrawButton(sb, "-", ctrlX, y + 2, stepW, 22, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
        {
            CancelEditorFieldFocus();
            onSet(Math.Clamp(value - step, min, max));
        }

        int boxX = ctrlX + stepW + 3;
        bool focused = s_editorFocusedKey == key;
        bool hoverBox = mx >= boxX && mx <= boxX + boxW && my >= y + 2 && my <= y + 24;

        if (justLeft && hoverBox)
        {
            if (s_editorFocusedKey != null && s_editorFocusedKey != key)
            {
                CommitFocusedEditorField();
            }
            s_searchFocused = false;
            s_searchSelectAll = false;
            s_editorFocusedKey = key;
            s_editorInputBuf = value.ToString(CultureInfo.InvariantCulture);
            s_editorSelectAll = true;
            s_editorCommitCallback = raw =>
            {
                if (int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                {
                    onSet(Math.Clamp(parsed, min, max));
                }
            };
        }

        DrawFilledRect(sb, boxX, y + 2, boxW, 22, ColTileBg);
        DrawBorder(sb, boxX, y + 2, boxW, 22, focused ? ColAccent : (hoverBox ? ColBtnHover : ColBorder));

        string shown = focused ? s_editorInputBuf : value.ToString(CultureInfo.InvariantCulture);
        if (focused && s_editorSelectAll && shown.Length > 0)
        {
            float sw = MeasureTextWidth(shown, 0.72f);
            DrawFilledRect(sb, boxX + 4, y + 4, Math.Clamp((int)sw + 4, 8, boxW - 8), 18, ColSelectBg);
        }
        if (focused && !s_editorSelectAll && (Environment.TickCount64 / 450) % 2 == 0)
        {
            shown += "|";
        }
        DrawText(sb, FitText(shown, boxW - 8, 0.72f), boxX + 5, y + 5, ColText, 0.72f);

        int plusX = boxX + boxW + 3;
        if (DrawButton(sb, "+", plusX, y + 2, stepW, 22, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
        {
            CancelEditorFieldFocus();
            onSet(Math.Clamp(value + step, min, max));
        }
    }

    private static void DrawFloatFieldRow(
        object sb,
        string key,
        string label,
        FieldInfo? field,
        object item,
        int slot,
        float step,
        float min,
        float max,
        int x,
        int y,
        int w,
        int mx,
        int my,
        bool justLeft)
    {
        float value = field != null ? Convert.ToSingle(field.GetValue(item) ?? 0f) : 0f;
        int labelW = Math.Min(126, w / 2 - 10);
        int ctrlX = x + labelW;
        int ctrlW = w - labelW;
        int stepW = 24;
        int boxW = Math.Max(46, ctrlW - stepW * 2 - 6);

        void Apply(float v)
        {
            if (field == null) return;
            float clamped = Math.Clamp(v, min, max);
            field.SetValue(item, clamped);
            SyncInventorySlotIfMp(slot, item);
            SetToast($"{label} -> {clamped:0.##}");
        }

        DrawText(sb, FitText(label, labelW - 4, 0.72f), x + 2, y + 5, ColText, 0.72f);

        if (DrawButton(sb, "-", ctrlX, y + 2, stepW, 22, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
        {
            CancelEditorFieldFocus();
            Apply(value - step);
        }

        int boxX = ctrlX + stepW + 3;
        bool focused = s_editorFocusedKey == key;
        bool hoverBox = mx >= boxX && mx <= boxX + boxW && my >= y + 2 && my <= y + 24;

        if (justLeft && hoverBox)
        {
            if (s_editorFocusedKey != null && s_editorFocusedKey != key)
            {
                CommitFocusedEditorField();
            }
            s_searchFocused = false;
            s_searchSelectAll = false;
            s_editorFocusedKey = key;
            s_editorInputBuf = value.ToString("0.##", CultureInfo.InvariantCulture);
            s_editorSelectAll = true;
            s_editorCommitCallback = raw =>
            {
                if (float.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
                {
                    Apply(parsed);
                }
            };
        }

        DrawFilledRect(sb, boxX, y + 2, boxW, 22, ColTileBg);
        DrawBorder(sb, boxX, y + 2, boxW, 22, focused ? ColAccent : (hoverBox ? ColBtnHover : ColBorder));

        string shown = focused ? s_editorInputBuf : value.ToString("0.##", CultureInfo.InvariantCulture);
        if (focused && s_editorSelectAll && shown.Length > 0)
        {
            float sw = MeasureTextWidth(shown, 0.72f);
            DrawFilledRect(sb, boxX + 4, y + 4, Math.Clamp((int)sw + 4, 8, boxW - 8), 18, ColSelectBg);
        }
        if (focused && !s_editorSelectAll && (Environment.TickCount64 / 450) % 2 == 0)
        {
            shown += "|";
        }
        DrawText(sb, FitText(shown, boxW - 8, 0.72f), boxX + 5, y + 5, ColText, 0.72f);

        int plusX = boxX + boxW + 3;
        if (DrawButton(sb, "+", plusX, y + 2, stepW, 22, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
        {
            CancelEditorFieldFocus();
            Apply(value + step);
        }
    }

    private static void ApplyOpItemPreset(object item, int slot)
    {
        try
        {
            int curDmg = (int)(s_itemDamageField?.GetValue(item) ?? 0);
            int curUse = (int)(s_itemUseTimeField?.GetValue(item) ?? 20);
            int curAnim = (int)(s_itemUseAnimField?.GetValue(item) ?? 20);

            if (curDmg > 0) s_itemDamageField?.SetValue(item, Math.Max(curDmg * 5, 500));
            s_itemCritField?.SetValue(item, 100);
            s_itemUseTimeField?.SetValue(item, Math.Clamp(Math.Min(curUse, 6), 1, 6));
            s_itemUseAnimField?.SetValue(item, Math.Clamp(Math.Min(curAnim, 6), 1, 6));
            s_itemAutoReuseField?.SetValue(item, true);
            s_itemManaField?.SetValue(item, 0);
            s_itemConsumableField?.SetValue(item, false);

            int curPick = (int)(s_itemPickField?.GetValue(item) ?? 0);
            if (curPick > 0) s_itemPickField?.SetValue(item, Math.Max(curPick, 500));

            SyncInventorySlotIfMp(slot, item);
            PlayGrabSound();
            SetToast("Applied OP Preset to item!");
        }
        catch (Exception ex)
        {
            SetToast($"OP Preset failed: {ex.Message}");
        }
    }

    private static void DuplicateEditorItem(object sourceItem)
    {
        try
        {
            object? player = s_mainLocalPlayerProp?.GetValue(null);
            Array? inv = s_plInventoryField?.GetValue(player) as Array;
            if (player == null || inv == null) return;

            int limit = Math.Min(50, inv.Length);
            for (int i = 0; i < limit; i++)
            {
                object? slotObj = inv.GetValue(i);
                bool isAir = slotObj == null || (s_itemIsAirProp != null
                    ? (bool)(s_itemIsAirProp.GetValue(slotObj) ?? false)
                    : ((int)(s_itemTypeField?.GetValue(slotObj) ?? 0) <= 0));
                if (!isAir) continue;

                object? clone = s_itemCloneMethod?.Invoke(sourceItem, null);
                if (clone == null) return;
                inv.SetValue(clone, i);
                SyncInventorySlotIfMp(i, clone);
                PlayGrabSound();
                SetToast($"Duplicated item into slot #{i + 1}");
                return;
            }
            SetToast("Inventory full!");
        }
        catch (Exception ex)
        {
            SetToast($"Duplicate failed: {ex.Message}");
        }
    }
}
