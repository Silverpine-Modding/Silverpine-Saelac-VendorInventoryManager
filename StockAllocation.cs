#nullable enable

using System;
using System.Collections.Generic;

namespace SilverpineMods.VendorInventoryManager;

/// <summary>
/// Assigns individual existing stock items to minimum quantities without
/// counting any item twice. Put fixed entries before random pools so their
/// allocations take priority. Compatible assignments may move to make room
/// for a more restrictive later rule, but a filled minimum is never reduced.
/// </summary>
internal static class StockAllocation
{
    internal static int[] Allocate(
        IReadOnlyList<int> targets,
        IReadOnlyList<bool[]> eligibleItems) =>
        Allocate(targets, eligibleItems, out _);

    internal static int[] Allocate(
        IReadOnlyList<int> targets,
        IReadOnlyList<bool[]> eligibleItems,
        out int[] owners)
    {
        if (targets.Count != eligibleItems.Count)
            throw new ArgumentException("Each stock rule needs an eligibility row.");
        int itemCount = targets.Count == 0 ? 0 : eligibleItems[0].Length;
        for (int rule = 0; rule < targets.Count; rule++)
        {
            if (targets[rule] < 0 || eligibleItems[rule].Length != itemCount)
                throw new ArgumentException("Invalid stock-allocation input.");
        }

        var counts = new int[targets.Count];
        owners = new int[itemCount];
        if (itemCount == 0) return counts;
        Array.Fill(owners, -1);
        var queue = new int[targets.Count];
        var reached = new int[targets.Count];
        var viaItem = new int[targets.Count];
        var parent = new int[targets.Count];
        int assigned = 0;
        int search = 0;
        for (int rule = 0; rule < targets.Count && assigned < itemCount; rule++)
        {
            while (counts[rule] < targets[rule] && assigned < itemCount)
            {
                // Each rule is visited once per search, even when it owns
                // many identical items. Walk back only after finding a free
                // item, so failed searches never disturb earlier assignments.
                queue[0] = rule;
                reached[rule] = ++search;
                int tail = 1;
                bool found = false;
                for (int head = 0; head < tail && !found; head++)
                {
                    int current = queue[head];
                    var row = eligibleItems[current];
                    for (int item = 0; item < itemCount; item++)
                    {
                        if (!row[item]) continue;
                        int owner = owners[item];
                        if (owner < 0)
                        {
                            owners[item] = current;
                            while (current != rule)
                            {
                                owners[viaItem[current]] = parent[current];
                                current = parent[current];
                            }
                            found = true;
                            break;
                        }
                        if (reached[owner] == search) continue;
                        reached[owner] = search;
                        viaItem[owner] = item;
                        parent[owner] = current;
                        queue[tail++] = owner;
                    }
                }
                if (!found) break;
                counts[rule]++;
                assigned++;
            }
        }
        return counts;
    }
}
