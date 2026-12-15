#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Random = UnityEngine.Random;

namespace SilverpineMods.VendorInventoryManager;

// One short-lived index per application batch. A later batch sees registrations,
// replacements and changes made by other mods even when the item count is unchanged.
internal sealed class StockCatalog
{
    private readonly List<Item> items;
    private Dictionary<string, Item>? byName;
    internal StockCatalog(List<Item> items) => this.items = items;
    internal Dictionary<string, Item> ByName
    {
        get
        {
            if (byName != null) return byName;
            var index = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
            foreach (Item item in items)
                if (item != null && !string.IsNullOrWhiteSpace(item.name))
                    index.TryAdd(item.name, item);
            return byName = index;
        }
    }
}

internal readonly struct RequestedStock
{
    internal readonly Item Template;
    internal readonly Quality? Quality;

    internal RequestedStock(Item template, Quality? quality)
    {
        Template = template;
        Quality = quality;
    }
}

internal static class StockPlanner
{
    private static readonly HashSet<string> Missing = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Unsupported = new(StringComparer.OrdinalIgnoreCase);

    internal static List<RequestedStock> Collect(
        List<Item> inventory, string vendor, EffectiveStock stock,
        StockCatalog catalog, bool random, string reason,
        Func<int, int>? chooseIndex = null)
    {
        chooseIndex ??= static count => Random.Range(0, count);
        var requests = new List<RequestedStock>();
        bool roll = random && stock.Pools.Count > 0;
        if (stock.Fixed.Count == 0 && !roll) return requests;

        var byName = new Dictionary<string, List<Item>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in inventory)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.name) ||
                !item.TryGetItemComponent<ItemComponent_VendorItem>(out _)) continue;
            if (!byName.TryGetValue(item.name, out var bucket))
                byName.Add(item.name, bucket = new List<Item>());
            bucket.Add(item);
        }

        // Same-name entries are contiguous, with specific qualities before
        // Template. Reserve each actual vendor copy at most once.
        List<(string Name, int Quantity)>? flexible = null;
        int fallbackTarget = 0;
        string? lastName = null;
        foreach (var entry in stock.Fixed)
        {
            if (!catalog.ByName.TryGetValue(entry.itemName, out var template))
            {
                if (Missing.Add(vendor + "|" + entry.itemName))
                    Plugin.Log.LogWarning($"Vendor rule '{vendor}' references missing item '{entry.itemName}'.");
                continue;
            }
            if (!string.Equals(lastName, template.name, StringComparison.OrdinalIgnoreCase))
            {
                lastName = template.name;
                fallbackTarget = 0;
            }
            int needed = entry.quantity;
            var quality = PoolFilter.ParseQuality(entry.quality);
            if (!template.TryGetItemComponent<IQualityItemComponent>(out _))
            {
                if (quality.HasValue && Unsupported.Add(vendor + "|" + template.name + "|" + quality))
                    Plugin.Log.LogWarning($"'{template.name}' for '{vendor}' does not support " +
                        $"{quality} quality. Using Template.");
                quality = null;
                // Unsupported quality overrides become the same minimum.
                needed -= fallbackTarget;
                fallbackTarget = Math.Max(fallbackTarget, entry.quantity);
            }
            if (byName.TryGetValue(template.name, out var copies))
            {
                // If several copies can satisfy a Template minimum, let the
                // allocator choose which ones. Greedily taking the last copy
                // could consume the sole Legendary needed by another pool.
                if (roll && !quality.HasValue && needed > 0 && copies.Count > needed)
                {
                    flexible ??= new List<(string, int)>();
                    flexible.Add((template.name, needed));
                    continue;
                }
                for (int i = copies.Count - 1; i >= 0 && needed > 0; i--)
                {
                    if (quality.HasValue &&
                        (!copies[i].TryGetItemComponent<IQualityItemComponent>(out var actual) ||
                         actual.Quality != quality.Value)) continue;
                    copies.RemoveAt(i);
                    needed--;
                }
            }
            while (needed-- > 0) requests.Add(new RequestedStock(template, quality));
        }
        if (!roll) return requests;

        var existing = byName.Values.SelectMany(items => items).ToArray();
        var rolls = new List<PoolFilter>();
        var targets = new List<int>();
        var eligible = new List<bool[]>();
        if (flexible != null)
        {
            foreach (var reservation in flexible)
            {
                targets.Add(reservation.Quantity);
                eligible.Add(Array.ConvertAll(existing, item =>
                    string.Equals(item.name, reservation.Name, StringComparison.OrdinalIgnoreCase)));
            }
        }
        int offset = targets.Count;
        foreach (var filter in stock.Pools)
        {
            var pool = filter.Rule;
            if (pool.chancePercent <= 0f ||
                (pool.chancePercent < 100f && Random.value * 100f >= pool.chancePercent))
            {
                Plugin.Log.LogInfo($"Random stock pool '{pool.id}' for '{vendor}' after " +
                    $"{reason}: chance roll skipped ({pool.chancePercent:0.##}%).");
                continue;
            }
            int target = pool.minQuantity == pool.maxQuantity ? pool.minQuantity :
                Random.Range(pool.minQuantity, pool.maxQuantity + 1);
            var row = new bool[existing.Length];
            if (target > 0)
                for (int i = 0; i < existing.Length; i++)
                    row[i] = filter.Matches(existing[i], stock.Exclusions, existing: true);
            rolls.Add(filter);
            targets.Add(target);
            eligible.Add(row);
        }
        if (rolls.Count == 0) return requests;
        int[] allocated = StockAllocation.Allocate(targets, eligible);
        var distinct = new List<int>();
        var deficits = new int[rolls.Count];
        for (int i = 0; i < rolls.Count; i++)
        {
            deficits[i] = targets[offset + i] - allocated[offset + i];
            if (deficits[i] > 0 && !rolls[i].Rule.allowDuplicates)
                distinct.Add(i);
        }

        var queued = new int[rolls.Count];
        var hasMatch = new bool[rolls.Count];
        if (distinct.Count > 0)
        {
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in inventory)
                if (item != null) taken.Add(item.name);
            foreach (var request in requests) taken.Add(request.Template.name);

            // Shuffle once, then assign each unused name to at most one pool.
            // A narrow pool can displace a broad pick if another name fits.
            var names = new List<Item>();
            foreach (Item item in catalog.ByName.Values)
            {
                bool include = false;
                foreach (int i in distinct)
                {
                    if (!rolls[i].Matches(item, stock.Exclusions, existing: false)) continue;
                    hasMatch[i] = true;
                    include = true;
                }
                if (include && !taken.Contains(item.name)) names.Add(item);
            }
            if (distinct.Count == 1)
            {
                int i = distinct[0];
                queued[i] = Math.Min(deficits[i], names.Count);
                for (int j = 0; j < queued[i]; j++)
                {
                    int pick = names.Count == 1 ? 0 : chooseIndex(names.Count);
                    requests.Add(new RequestedStock(names[pick], rolls[i].RequiredQuality));
                    names[pick] = names[names.Count - 1];
                    names.RemoveAt(names.Count - 1);
                }
            }
            else
            {
                for (int i = names.Count - 1; i > 0; i--)
                {
                    int swap = chooseIndex(i + 1);
                    (names[i], names[swap]) = (names[swap], names[i]);
                }

                var rows = new bool[distinct.Count][];
                var needed = new int[distinct.Count];
                for (int row = 0; row < distinct.Count; row++)
                {
                    int i = distinct[row];
                    needed[row] = deficits[i];
                    rows[row] = new bool[names.Count];
                    for (int j = 0; j < names.Count; j++)
                        rows[row][j] = rolls[i].Matches(names[j], stock.Exclusions, existing: false);
                }
                StockAllocation.Allocate(needed, rows, out var owners);
                for (int j = 0; j < owners.Length; j++)
                {
                    if (owners[j] < 0) continue;
                    int i = distinct[owners[j]];
                    requests.Add(new RequestedStock(names[j], rolls[i].RequiredQuality));
                    queued[i]++;
                }
            }
        }

        var candidates = new List<Item>();
        for (int i = 0; i < rolls.Count; i++)
        {
            var filter = rolls[i];
            var pool = filter.Rule;
            if (pool.allowDuplicates && deficits[i] > 0)
            {
                candidates.Clear();
                foreach (var item in catalog.ByName.Values)
                    if (filter.Matches(item, stock.Exclusions, existing: false))
                        candidates.Add(item);
                hasMatch[i] = candidates.Count > 0;
                while (queued[i] < deficits[i] && candidates.Count > 0)
                {
                    int pick = candidates.Count == 1 ? 0 : chooseIndex(candidates.Count);
                    requests.Add(new RequestedStock(candidates[pick], filter.RequiredQuality));
                    queued[i]++;
                }
            }
            if (queued[i] < deficits[i])
                Plugin.Log.LogWarning($"Random stock pool '{pool.id}' for '{vendor}' is " +
                    $"short by {deficits[i] - queued[i]} item(s): " +
                    (hasMatch[i] ? "duplicate-name restrictions." :
                        $"no matching registered items (source: {pool.source}, " +
                        $"category: {pool.category}, quality: {pool.quality})."));
            Plugin.Log.LogInfo($"Random stock pool '{pool.id}' for '{vendor}' after {reason}: " +
                $"target {targets[offset + i]}, existing stock allocated {allocated[offset + i]}, " +
                $"queued {queued[i]} (quality: {pool.quality}).");
        }
        return requests;
    }
}
