#nullable enable

using HarmonyLib;
using System;
using System.Collections.Generic;

namespace SilverpineMods.VendorInventoryManager;

// Only the vendor's own loot table is filtered. Preserve the previous context
// across nested calls, including exceptional exits and Harmony-skipped originals.
[HarmonyPatch(typeof(Vendor), "OnNewDay")]
internal static class VendorRestockPatch
{
    [ThreadStatic] internal static NativeRestock? Current;

    private static void Prefix(Vendor __instance, LootTable ___restockLootTable,
        out NativeRestock? __state)
    {
        __state = Current;
        Current = null;
        var npc = __instance.GetComponent<NeuralNPC>();
        if (npc == null) return;
        string? id = VendorStockService.GetVendorId(npc);
        Current = new NativeRestock(___restockLootTable, id ?? npc.npcName.ToString(),
            id == null ? null : VendorStockStore.ForVendor(id)?.Exclusions);
    }

    private static void Postfix(Vendor __instance)
    {
        Current = null;
        VendorStockService.Apply(__instance, "daily restock");
    }

    private static void Finalizer(NativeRestock? __state) => Current = __state;
}

internal sealed class NativeRestock
{
    private static readonly HashSet<string> Warned = new(StringComparer.OrdinalIgnoreCase);
    internal readonly LootTable Table;
    private readonly string vendor;
    private readonly HashSet<string>? exclusions;
    internal bool Generating;

    internal NativeRestock(LootTable table, string vendorId, HashSet<string>? exclusions)
    {
        Table = table;
        vendor = vendorId;
        this.exclusions = exclusions;
    }

    internal Predicate<Item> Guard(Predicate<Item> original) => item =>
    {
        try
        {
            if (item != null && !string.IsNullOrWhiteSpace(item.name))
                return original(item);
        }
        catch (NullReferenceException)
        {
            // Some native predicates dereference optional item components.
        }
        string name = item?.name ?? "<null>";
        if (Warned.Add(vendor + "|" + name + "|" + original.Method.Name))
            Plugin.Log.LogWarning($"Skipped malformed automatic-stock candidate '{name}' " +
                $"for '{vendor}' while evaluating '{original.Method.Name}'.");
        return false;
    };

    internal void FilterChoices(List<Item> choices)
    {
        if (exclusions == null || exclusions.Count == 0 || choices.Count == 0) return;
        // Silverpine indexes RandomElement without an empty check. Rosalyn
        // also narrows the alchemy results *after* the library predicate.
        // Leave a real fallback for an exhausted draw and drop it at GetLoot,
        // before inventory events, capacity checks and other mods see it.
        Item fallback = choices[0];
        bool hasCheapAlchemy = false;
        bool hasAllowedCheapAlchemy = false;
        int kept = 0;
        for (int index = 0; index < choices.Count; index++)
        {
            var item = choices[index];
            bool allowed = !exclusions.Contains(item.name);
            if (item.itemCategory == ItemCategory.Alchemy && item.value < 10 &&
                item.name != "Strange Plant")
            {
                hasCheapAlchemy = true;
                hasAllowedCheapAlchemy |= allowed;
                fallback = item;
            }
            if (allowed) choices[kept++] = item;
        }
        if (kept == 0 || (hasCheapAlchemy && !hasAllowedCheapAlchemy))
            choices[kept++] = fallback;
        if (kept < choices.Count) choices.RemoveRange(kept, choices.Count - kept);
    }

    internal void FilterLoot(List<Item> loot)
    {
        if (exclusions == null || exclusions.Count == 0) return;
        int count = loot.RemoveAll(item => item != null && exclusions.Contains(item.name));
        if (count > 0)
            Plugin.Log.LogInfo($"Withheld {count} excluded automatic item(s) from '{vendor}'.");
    }
}

[HarmonyPatch(typeof(LootTable), nameof(LootTable.GetLoot))]
internal static class VendorLootPatch
{
    private static void Prefix(LootTable __instance, out bool __state)
    {
        var current = VendorRestockPatch.Current;
        __state = current?.Generating == true;
        if (current != null) current.Generating = ReferenceEquals(current.Table, __instance);
    }

    private static void Postfix(List<Item> __result)
    {
        var current = VendorRestockPatch.Current;
        if (current?.Generating == true && __result != null) current.FilterLoot(__result);
    }

    private static void Finalizer(bool __state)
    {
        var current = VendorRestockPatch.Current;
        if (current != null) current.Generating = __state;
    }
}

[HarmonyPatch(typeof(ItemLibrary), nameof(ItemLibrary.GetItemsByPredicate))]
internal static class AutomaticStockPredicateSafetyPatch
{
    private static void Prefix(ref Predicate<Item> predicate)
    {
        var current = VendorRestockPatch.Current;
        if (current?.Generating == true) predicate = current.Guard(predicate);
    }

    private static void Postfix(List<Item> __result)
    {
        var current = VendorRestockPatch.Current;
        if (current?.Generating == true && __result != null) current.FilterChoices(__result);
    }
}
