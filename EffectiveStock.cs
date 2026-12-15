#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace SilverpineMods.VendorInventoryManager;

// Never expose editor objects to restock callbacks. Merge once per publication,
// not once per vendor per callback.
internal sealed class EffectiveStock
{
    internal readonly List<VendorStockEntry> Fixed = new();
    internal readonly HashSet<string> Exclusions = new(StringComparer.OrdinalIgnoreCase);
    internal readonly List<PoolFilter> Pools = new();

    internal static Dictionary<string, EffectiveStock> Build(VendorStockDocument document)
    {
        var result = new Dictionary<string, EffectiveStock>(StringComparer.OrdinalIgnoreCase);
        var groups = document.packs.Where(pack => pack.enabled)
            .SelectMany(pack => pack.vendors)
            .GroupBy(rule => rule.vendorId, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var stock = new EffectiveStock();
            foreach (var rule in group)
            {
                stock.Exclusions.UnionWith(rule.automaticStockExclusions);
                foreach (var pool in rule.randomPools)
                    if (pool.enabled)
                        stock.Pools.Add(new PoolFilter(pool.Snapshot()));
            }
            foreach (var entries in group.SelectMany(rule => rule.items)
                         .GroupBy(entry => entry.itemName + "\u001f" + entry.quality,
                             StringComparer.OrdinalIgnoreCase))
            {
                var first = entries.First();
                stock.Fixed.Add(new VendorStockEntry
                {
                    itemName = first.itemName,
                    quantity = entries.Max(entry => entry.quantity),
                    quality = first.quality
                });
            }
            // Consume exact quality requirements before wildcard Template.
            stock.Fixed.Sort((a, b) =>
            {
                int order = StringComparer.OrdinalIgnoreCase.Compare(a.itemName, b.itemName);
                if (order != 0) return order;
                return (a.quality == "Template").CompareTo(b.quality == "Template");
            });
            if (stock.Fixed.Count + stock.Exclusions.Count + stock.Pools.Count != 0)
                result.Add(group.Key, stock);
        }
        return result;
    }
}

internal sealed class PoolFilter
{
    internal readonly VendorRandomStockRule Rule;
    internal readonly Quality? RequiredQuality;
    private readonly string? packPrefix;
    private readonly VendorRandomItemSource source;
    private readonly ItemCategory? category;
    private readonly VendorPickupableFilter pickup;

    internal PoolFilter(VendorRandomStockRule rule)
    {
        Rule = rule;
        if (rule.source.StartsWith("Pack:", StringComparison.OrdinalIgnoreCase))
            packPrefix = "custom:" + rule.source.Substring(5) + ":";
        else
            Enum.TryParse(rule.source, true, out source);
        if (Enum.TryParse(rule.category, true, out ItemCategory parsed))
            category = parsed;
        Enum.TryParse(rule.pickupable, true, out pickup);
        RequiredQuality = ParseQuality(rule.quality);
    }

    internal static Quality? ParseQuality(string? value) =>
        Enum.TryParse(value, true, out Quality quality) &&
        Enum.IsDefined(typeof(Quality), quality) ? quality : null;

    internal bool Matches(Item item, HashSet<string> exclusions, bool existing)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.name) ||
            exclusions.Contains(item.name) ||
            (category.HasValue && item.itemCategory != category.Value) ||
            item.value < Rule.minValue || item.value > Rule.maxValue)
            return false;
        if (packPrefix != null)
        {
            if (item.spriteName?.StartsWith(packPrefix, StringComparison.OrdinalIgnoreCase) != true)
                return false;
        }
        else if (source != VendorRandomItemSource.Any &&
                 (source == VendorRandomItemSource.Custom) !=
                 (item.spriteName?.StartsWith("custom:", StringComparison.OrdinalIgnoreCase) == true))
            return false;
        if ((Rule.nameContains.Length > 0 &&
             item.name.IndexOf(Rule.nameContains, StringComparison.OrdinalIgnoreCase) < 0) ||
            (Rule.nameExcludes.Length > 0 &&
             item.name.IndexOf(Rule.nameExcludes, StringComparison.OrdinalIgnoreCase) >= 0))
            return false;
        if (pickup != VendorPickupableFilter.Any &&
            (!item.TryGetItemComponent<ItemComponent_Pickupable>(out var component) ||
             (pickup == VendorPickupableFilter.VendorCarryable && !component.vendorCanCarry)))
            return false;
        return !RequiredQuality.HasValue ||
               (item.TryGetItemComponent<IQualityItemComponent>(out var quality) &&
                (!existing || quality.Quality == RequiredQuality.Value));
    }
}
