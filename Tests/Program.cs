using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using SilverpineMods.VendorInventoryManager;
using Store = SilverpineMods.VendorInventoryManager.VendorStockStore;

static void Check(bool result, string name)
{
    if (!result) throw new Exception(name);
    Console.WriteLine("PASS " + name);
}

static Item Stock(string name, Quality? quality = null, bool tagged = true)
{
    var item = new Item { name = name };
    if (quality.HasValue)
        item.AddItemComponent(new ItemComponent_Clothing { Quality = quality.Value });
    if (tagged) item.AddItemComponent(new ItemComponent_VendorItem(NPCName.Aldric));
    return item;
}

Plugin.Log = new ManualLogSource("Vendor checks");
var temp = Directory.CreateTempSubdirectory("VendorInventoryChecks-");
Plugin.ConfigDirectory = temp.FullName;
Plugin.StockPath = Path.Combine(temp.FullName, "vendor-stock.json");
try
{
    Check(Store.Load() && Store.Document.packs.Count == 1 && !Store.HasRules, "first run");
    File.WriteAllText(Plugin.StockPath, """
        {"version":1,"vendors":[null,{"vendorId":" base:Aldric ","items":[
            null,{"itemName":" Cloak ","quantity":2},
            {"itemName":"cloak","quantity":1,"quality":"legendary"},
            {"itemName":"CLOAK","quantity":1,"quality":"Template"}],
            "automaticStockExclusions":[" Hay ",null,"hay"],
            "randomPools":[null,{"id":"a","category":"9999","quality":"999"},
            {"id":"A","source":" Pack:alpha ","chancePercent":-2,"maxQuantity":-5},
            {"id":"off","enabled":false}]}]}
        """);
    Check(Store.Load(), "legacy document load");
    var draft = Store.Document.packs.Single().vendors.Single();
    var active = Store.ForVendor("base:aldric")!;
    Check(active.Fixed.Count == 2 && active.Fixed[0].quality == "Legendary" &&
          active.Fixed[1].quantity == 2, "per-quality normalization and ordering");
    Check(active.Exclusions.SetEquals(new[] { "HAY" }) && active.Pools.Count == 2 &&
          active.Pools[0].Rule.quality == "Template" && active.Pools[0].Rule.category == "Any" &&
          active.Pools[1].Rule.source == "Pack:alpha" && active.Pools[1].Rule.chancePercent == 0 &&
          active.Pools[1].Rule.id != "A", "migration, choice validation, duplicate IDs and disabled rules");
    draft.items.Clear();
    draft.randomPools[0].quality = "Legendary";
    draft.automaticStockExclusions.Clear();
    Check(active.Fixed.Count == 2 && active.Exclusions.Contains("hay") &&
          active.Pools[0].Rule.quality == "Template", "unsaved edits cannot affect gameplay");
    Store.Save();
    Check(Store.ForVendor("base:Aldric")!.Fixed.Count == 0 &&
          Store.ForVendor("base:Aldric")!.Pools[0].RequiredQuality == Quality.Legendary &&
          temp.GetFiles().Length == 1, "atomic replace and snapshot publication");
    var saved = File.ReadAllText(Plugin.StockPath);
    var last = Store.Document;
    foreach (string broken in new[] { "{", "null", "{\"version\":5}" })
    {
        File.WriteAllText(Plugin.StockPath, broken);
        Check(!Store.Load() && Store.Document == last && Store.HasRules, "failed reload retains active rules");
        bool blocked = false;
        try { Store.Save(); }
        catch (InvalidOperationException) { blocked = true; }
        Check(blocked && File.ReadAllText(Plugin.StockPath) == broken, "failed load cannot overwrite source");
    }
    File.WriteAllText(Plugin.StockPath, saved);
    Check(Store.Load() && Store.LoadError == null, "recovery after repair");
    var cloak = Stock("Cloak", Quality.Normal, false);
    var catalog = new StockCatalog(new() { null!, new Item { name = null! }, cloak });
    var bag = new List<Item> { Stock("Cloak", Quality.Legendary), Stock("Cloak", Quality.Normal),
        Stock("cloak", Quality.Normal, false) };
    var requests = StockPlanner.Collect(bag, "test", active, catalog, true, "test");
    Check(requests.Count == 2 && requests.All(r => r.Quality == null),
        "exact, wildcard and random targets do not reuse stock or count personal items");
    var flexible = new EffectiveStock();
    flexible.Fixed.Add(new VendorStockEntry { itemName = "Cloak" });
    flexible.Pools.Add(new PoolFilter(new VendorRandomStockRule { quality = "Legendary" }));
    var mixed = new List<Item> { Stock("Cloak", Quality.Normal), Stock("Cloak", Quality.Legendary) };
    Check(StockPlanner.Collect(mixed, "test", flexible, catalog, true, "test").Count == 0,
        "wildcard fixed minimum leaves the only Legendary for the random pool");
    var brier = new EffectiveStock();
    var furniture = new[] { "Bed", "Bookshelf", "Chair", "Simple Bed" };
    var templates = furniture.Select(n => Stock(n, tagged: false)).ToList();
    templates.Add(cloak);
    foreach (string name in furniture)
        brier.Fixed.Add(new VendorStockEntry { itemName = name });
    for (int i = 0; i < 5; i++)
        brier.Pools.Add(new PoolFilter(new VendorRandomStockRule
        {
            id = i.ToString(), quality = i == 0 ? "Legendary" : "Template"
        }));
    var inventory = furniture.Select(n => Stock(n)).ToList();
    inventory.Add(Stock("Cloak", Quality.Legendary));
    inventory.AddRange(Enumerable.Range(0, 4).Select(_ => Stock("Bed")));
    Check(StockPlanner.Collect(inventory, "Brier", brier, new(templates), true, "test").Count == 0,
        "five overlapping pools and four fixed targets are stable");
    brier.Exclusions.UnionWith(furniture);
    Check(StockPlanner.Collect(inventory, "Brier", brier, new(templates), true, "test").Count == 4,
        "excluded surplus cannot satisfy a pool, fixed stock is still reserved");
    var filter = new PoolFilter(new VendorRandomStockRule
    {
        source = "Pack:abc", nameContains = "loa", nameExcludes = "old", pickupable = "VendorCarryable",
        quality = "Legendary", minValue = 5, maxValue = 5
    });
    cloak.spriteName = "custom:ABC:cloak";
    cloak.value = 5;
    cloak.AddItemComponent(new ItemComponent_Pickupable { vendorCanCarry = true });
    Check(filter.Matches(cloak, new(), false) && !filter.Matches(cloak, new(), true),
        "source, inclusive value, pickup and quality filters");
    cloak.spriteName = "custom:abcd:cloak";
    Check(!filter.Matches(cloak, new(), false), "pack ID requires an exact match");
    var unique = new EffectiveStock();
    unique.Pools.Add(new PoolFilter(new VendorRandomStockRule { allowDuplicates = false, minQuantity = 3, maxQuantity = 3 }));
    Check(StockPlanner.Collect(new(), "test", unique, catalog, true, "test").Count == 1,
        "duplicate restriction caps a single candidate");
    var constrained = new EffectiveStock();
    constrained.Pools.Add(new PoolFilter(new VendorRandomStockRule { allowDuplicates = false }));
    constrained.Pools.Add(new PoolFilter(new VendorRandomStockRule { allowDuplicates = false, quality = "Legendary" }));
    var duo = new StockCatalog(new() { cloak, Stock("Hat", tagged: false) });
    foreach (int order in new[] { 0, 1 })
    {
        var picks = StockPlanner.Collect(new(), "test", constrained, duo, true, "test", _ => order);
        Check(picks.Count == 2 && picks.Single(p => p.Quality == Quality.Legendary).Template == cloak &&
            picks.Single(p => p.Quality == null).Template.name == "Hat", "overlapping distinct new picks, order " + order);
    }
    var native = new NativeRestock(new LootTable(PredefinedLootTableType.Aldric),
        "test", new(StringComparer.OrdinalIgnoreCase) { "Chair", "Cheap" });
    var choices = new List<Item> { Stock("Chair") };
    native.FilterChoices(choices);
    Check(choices.Count > 0, "fully excluded native category remains drawable");
    native.FilterLoot(choices);
    Check(choices.Count == 0, "fallback never reaches inventory");
    choices.Add(Stock("Chair"));
    choices.Add(Stock("Table"));
    native.FilterChoices(choices);
    Check(choices.Single().name == "Table", "nonexcluded native options take priority");
    choices = new() { new Item { name = "Cheap", value = 2, itemCategory = ItemCategory.Alchemy },
        new Item { name = "Rare", value = 20, itemCategory = ItemCategory.Alchemy } };
    native.FilterChoices(choices);
    Check(choices.Any(i => i.value < 10), "Rosalyn's downstream filter remains drawable");
    var safe = native.Guard(i => i.GetItemComponent<ItemComponent_Pickupable>().vendorCanCarry);
    Check(!safe(null!) && !safe(Stock("Bad")) && safe(cloak), "malformed native predicate isolation");
    Check(typeof(Vendor).GetField("restockLootTable", BindingFlags.NonPublic | BindingFlags.Instance)?.FieldType == typeof(LootTable),
        "native Harmony field binding");
    StockAllocationTests.Run();
    const int count = 2048;
    var deep = new bool[count][];
    for (int i = 0; i < count; i++)
    {
        deep[i] = new bool[count];
        if (i == count - 1) deep[i][0] = true;
        else deep[i][i] = deep[i][i + 1] = true;
    }
    var units = Enumerable.Repeat(1, count).ToArray();
    long before = GC.GetAllocatedBytesForCurrentThread();
    var solved = StockAllocation.Allocate(units, deep);
    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    Check(solved.All(n => n == 1) && bytes < 100000,
        $"2,048-rule reallocation chain, {bytes:N0} bytes of workspace without recursion");
}
finally
{
    File.Delete(Plugin.StockPath);
    temp.Delete();
}
