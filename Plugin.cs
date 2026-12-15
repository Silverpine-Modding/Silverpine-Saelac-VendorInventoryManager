#nullable enable

using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json;
using Silverpine.ModdingTools;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace SilverpineMods.VendorInventoryManager;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
[BepInDependency(
    Silverpine.ModdingTools.Plugin.PluginGuid,
    BepInDependency.DependencyFlags.HardDependency)]
[BepInDependency(
    "renegadex.silverpine.customitemloader",
    BepInDependency.DependencyFlags.SoftDependency)]
public sealed class Plugin : BaseUnityPlugin
{
    public const string PluginGuid =
        "renegadex.silverpine.vendorinventorymanager";
    public const string PluginName = "Vendor Inventory Manager";
    public const string PluginVersion = "1.4.4";

    internal static ManualLogSource Log = null!;
    internal static string ConfigDirectory = "";
    internal static string StockPath = "";

    private Harmony? harmony;

    private void Awake()
    {
        Log = Logger;
        ConfigDirectory = Path.Combine(
            Paths.ConfigPath,
            "VendorInventoryManager");
        StockPath = Path.Combine(ConfigDirectory, "vendor-stock.json");
        VendorStockStore.Load();
        ModdingToolsMenu.RegisterSession(
            PluginGuid + ".editor",
            "Vendor Inventory Manager",
            (_, session) => VendorInventoryEditorUI.Open(session),
            order: 320);
        InventoryModTools.RegisterSession(
            PluginGuid + ".game-editor",
            "Vendor Inventory Manager",
            (_, session) => VendorInventoryEditorUI.Open(session),
            order: 320);
        Logger.LogInfo(
            "Registered Vendor Inventory Manager with the Modding Tools " +
            "main menu and in-game Mods tab.");

        harmony = new Harmony(PluginGuid);
        harmony.PatchAll();
        SerializationManager.OnFinishedLoadingSave += OnFinishedLoadingSave;
    }

    private static void OnFinishedLoadingSave()
    {
        VendorStockService.ApplyAll("save load");
    }

    private void OnDestroy()
    {
        // Silverpine destroys BepInEx's bootstrap plugin host while the game
        // continues running. Harmony patches and static framework callbacks
        // must survive that destruction so daily restocks keep working.
        Logger.LogInfo(
            "Main-menu plugin host destroyed during Silverpine's gameplay " +
            "bootstrap; Vendor Inventory Manager patches and save hook " +
            "remain installed.");
    }
}

internal sealed class VendorStockDocument
{
    public int version = 4;
    public List<VendorStockPack> packs = new();

    // Version 1 compatibility. Normalize moves these rules into Default and
    // clears this field before the document is saved again.
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public List<VendorStockRule>? vendors;
}

internal sealed class VendorStockPack
{
    public string id = "";
    public string name = "";
    public bool enabled = true;
    public List<VendorStockRule> vendors = new();
}

internal sealed class VendorStockRule
{
    public string vendorId = "";
    public List<VendorStockEntry> items = new();
    public List<string> automaticStockExclusions = new();
    public List<VendorRandomStockRule> randomPools = new();
}

internal sealed class VendorStockEntry
{
    public string itemName = "";
    public int quantity = 1;
    public string quality = "Template";
}

internal sealed class VendorRandomStockRule
{
    public string id = "";
    public bool enabled = true;
    public string source = nameof(VendorRandomItemSource.Any);
    public string category = "Any";
    public string pickupable = nameof(VendorPickupableFilter.Any);
    public string quality = "Template";
    public string nameContains = "";
    public string nameExcludes = "";
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public int? minValue;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public int? maxValue;
    public int minQuantity = 1;
    public int maxQuantity = 1;
    public float chancePercent = 100f;
    public bool allowDuplicates = true;

    // All fields are scalar values or immutable strings.
    internal VendorRandomStockRule Snapshot() => (VendorRandomStockRule)MemberwiseClone();
}

internal enum VendorRandomItemSource
{
    Any,
    BaseGame,
    Custom
}

internal enum VendorPickupableFilter
{
    Any,
    Pickupable,
    VendorCarryable
}

internal static class VendorStockStore
{
    internal static VendorStockDocument Document { get; private set; } = new();

    // Only a successful save or load publishes a new gameplay snapshot.
    internal static bool Dirty { get; set; }
    internal static string? LoadError { get; private set; }
    private static Dictionary<string, EffectiveStock> active = new(StringComparer.OrdinalIgnoreCase);
    internal static bool HasRules => active.Count != 0;
    internal static EffectiveStock? ForVendor(string id) =>
        active.TryGetValue(id, out var stock) ? stock : null;

    internal static bool Load()
    {
        try
        {
            if (!File.Exists(Plugin.StockPath))
            {
                if (Document.packs.Count != 0)
                    throw new FileNotFoundException("vendor-stock.json is missing. Restore it before reloading.");
                Save();
                return true;
            }

            var loaded = JsonConvert.DeserializeObject<VendorStockDocument>(
                File.ReadAllText(Plugin.StockPath)) ??
                throw new InvalidDataException("Empty vendor stock document.");
            if (loaded.version < 1 || loaded.version > 4)
                throw new InvalidDataException($"Unsupported vendor stock version {loaded.version}.");
            Normalize(loaded);
            var next = EffectiveStock.Build(loaded);
            Document = loaded;
            active = next;
            Dirty = false;
            LoadError = null;
            int rules = Document.packs.Sum(pack => pack.vendors.Count);
            Plugin.Log.LogInfo(
                $"Loaded {Document.packs.Count} vendor stock pack(s), " +
                $"{Document.packs.Count(pack => pack.enabled)} enabled, " +
                $"containing {rules} vendor rule(s).");
            return true;
        }
        catch (Exception exception)
        {
            LoadError = exception.Message;
            if (Document.packs.Count == 0)
                Normalize(Document);
            Plugin.Log.LogError(
                $"Could not load '{Plugin.StockPath}'; previous rules retained: {exception}");
            return false;
        }
    }

    internal static void Save()
    {
        if (LoadError != null)
            throw new InvalidOperationException("Repair vendor-stock.json and reload before saving: " + LoadError);
        Normalize(Document);
        var next = EffectiveStock.Build(Document);
        Directory.CreateDirectory(Plugin.ConfigDirectory);
        string temporary = Plugin.StockPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonConvert.SerializeObject(Document, Formatting.Indented));
            if (File.Exists(Plugin.StockPath))
                File.Replace(temporary, Plugin.StockPath, null);
            else
                File.Move(temporary, Plugin.StockPath);
            active = next;
            Dirty = false;
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }


    internal static VendorStockPack CreatePack(string? preferredName = null)
    {
        int sequence = 1;
        string id;
        do
        {
            id = "pack-" + sequence++;
        }
        while (Document.packs.Any(pack => pack.id.Equals(
                   id,
                   StringComparison.OrdinalIgnoreCase)));

        var pack = new VendorStockPack
        {
            id = id,
            name = string.IsNullOrWhiteSpace(preferredName)
                ? "Pack " + (sequence - 1)
                : preferredName.Trim(),
            enabled = true
        };
        Document.packs.Add(pack);
        return pack;
    }

    internal static VendorStockPack? FindPack(string? packId) =>
        string.IsNullOrWhiteSpace(packId)
            ? null
            : Document.packs.FirstOrDefault(candidate =>
                candidate.id.Equals(
                    packId,
                    StringComparison.OrdinalIgnoreCase));

    internal static VendorStockRule GetOrCreate(
        VendorStockPack pack,
        string vendorId)
    {
        VendorStockRule? rule = pack.vendors.FirstOrDefault(candidate =>
            candidate.vendorId.Equals(
                vendorId,
                StringComparison.OrdinalIgnoreCase));
        if (rule != null)
            return rule;

        rule = new VendorStockRule { vendorId = vendorId };
        pack.vendors.Add(rule);
        return rule;
    }

    internal static VendorStockRule? Find(
        VendorStockPack pack,
        string vendorId) =>
        pack.vendors.FirstOrDefault(candidate =>
            candidate.vendorId.Equals(
                vendorId,
                StringComparison.OrdinalIgnoreCase));

    internal static IEnumerable<VendorStockRule> GetAllRules() =>
        Document.packs.SelectMany(pack => pack.vendors);

    internal static VendorRandomStockRule CreateRandomPool(
        VendorStockRule rule)
    {
        int sequence = 1;
        string id;
        do
        {
            id = "random-" + sequence++;
        }
        while (rule.randomPools.Any(pool => pool.id.Equals(
                   id,
                   StringComparison.OrdinalIgnoreCase)));

        var pool = new VendorRandomStockRule { id = id };
        rule.randomPools.Add(pool);
        return pool;
    }

    private static void Normalize(VendorStockDocument document)
    {
        document.version = 4;
        document.packs ??= new List<VendorStockPack>();
        document.packs = document.packs
            .Where(pack => pack != null)
            .ToList();
        if (document.vendors != null)
        {
            VendorStockPack defaultPack = document.packs.FirstOrDefault(pack =>
                string.Equals(
                    pack.id,
                    "default",
                    StringComparison.OrdinalIgnoreCase)) ??
                new VendorStockPack
                {
                    id = "default",
                    name = "Default",
                    enabled = true
                };
            if (!document.packs.Contains(defaultPack))
                document.packs.Insert(0, defaultPack);
            defaultPack.vendors ??= new List<VendorStockRule>();
            defaultPack.vendors.AddRange(document.vendors);
            document.vendors = null;
        }

        if (document.packs.Count == 0)
        {
            document.packs.Add(new VendorStockPack
            {
                id = "default",
                name = "Default",
                enabled = true
            });
        }

        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int sequence = 1;
        foreach (VendorStockPack pack in document.packs)
        {
            string requestedId = pack.id?.Trim() ?? "";
            if (requestedId.Length == 0 || !usedIds.Add(requestedId))
            {
                do
                {
                    requestedId = "pack-" + sequence++;
                }
                while (!usedIds.Add(requestedId));
            }

            pack.id = requestedId;
            pack.name = string.IsNullOrWhiteSpace(pack.name)
                ? pack.id
                : pack.name.Trim();
            pack.vendors = NormalizeRules(pack.vendors);
        }
    }


    private static List<VendorStockRule> NormalizeRules(
        List<VendorStockRule>? source)
    {
        source ??= new List<VendorStockRule>();
        var normalized = new List<VendorStockRule>();
        var vendors = new Dictionary<string, VendorStockRule>(StringComparer.OrdinalIgnoreCase);
        var fixedItems = new Dictionary<VendorStockRule, Dictionary<string, VendorStockEntry>>();
        foreach (VendorStockRule? candidate in source)
        {
            if (candidate == null ||
                string.IsNullOrWhiteSpace(candidate.vendorId))
                continue;

            string id = candidate.vendorId.Trim();
            if (!vendors.TryGetValue(id, out var rule))
            {
                rule = new VendorStockRule { vendorId = id };
                vendors.Add(id, rule);
                normalized.Add(rule);
                fixedItems.Add(rule, new Dictionary<string, VendorStockEntry>(StringComparer.OrdinalIgnoreCase));
            }


            candidate.items ??= new List<VendorStockEntry>();
            foreach (VendorStockEntry? entry in candidate.items)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.itemName))
                    continue;
                string normalizedQuality = NormalizeQuality(entry.quality);
                string name = entry.itemName.Trim();
                string key = name + "\u001f" + normalizedQuality;
                if (!fixedItems[rule].TryGetValue(key, out var existing))
                {
                    existing = new VendorStockEntry { itemName = name, quality = normalizedQuality };
                    rule.items.Add(existing);
                    fixedItems[rule].Add(key, existing);
                }
                existing.quantity = Math.Max(existing.quantity, Math.Clamp(entry.quantity, 1, 99));
            }


            candidate.automaticStockExclusions ??= new List<string>();
            rule.automaticStockExclusions.AddRange(
                candidate.automaticStockExclusions);

            candidate.randomPools ??= new List<VendorRandomStockRule>();
            rule.randomPools.AddRange(
                candidate.randomPools.Where(pool => pool != null));
        }

        foreach (VendorStockRule rule in normalized)
        {
            rule.items = rule.items
                .OrderBy(value => value.itemName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            rule.automaticStockExclusions = rule.automaticStockExclusions
                .Where(itemName => !string.IsNullOrWhiteSpace(itemName))
                .Select(itemName => itemName.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(itemName => itemName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            rule.randomPools = NormalizeRandomPools(rule.randomPools);
        }

        return normalized
            .OrderBy(value => value.vendorId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<VendorRandomStockRule> NormalizeRandomPools(
        List<VendorRandomStockRule>? source)
    {
        source ??= new List<VendorRandomStockRule>();
        var normalized = new List<VendorRandomStockRule>();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int sequence = 1;
        foreach (VendorRandomStockRule? pool in source)
        {
            if (pool == null)
                continue;

            string requestedId = pool.id?.Trim() ?? "";
            if (requestedId.Length == 0 || !usedIds.Add(requestedId))
            {
                do
                {
                    requestedId = "random-" + sequence++;
                }
                while (!usedIds.Add(requestedId));
            }

            pool.id = requestedId;
            pool.source = NormalizeRandomSource(pool.source);
            pool.category = NormalizeChoice<ItemCategory>(pool.category, "Any");

            pool.pickupable = NormalizeChoice<VendorPickupableFilter>(
                pool.pickupable,
                nameof(VendorPickupableFilter.Any));
            pool.quality = NormalizeQuality(pool.quality);
            pool.nameContains = pool.nameContains?.Trim() ?? "";
            pool.nameExcludes = pool.nameExcludes?.Trim() ?? "";
            if (pool.minValue < 0)
                pool.minValue = 0;
            if (pool.maxValue < 0)
                pool.maxValue = 0;
            if (pool.minValue.HasValue && pool.maxValue.HasValue &&
                pool.maxValue.Value < pool.minValue.Value)
                pool.maxValue = pool.minValue;
            pool.minQuantity = Mathf.Clamp(pool.minQuantity, 0, 99);
            pool.maxQuantity = Mathf.Clamp(
                Math.Max(pool.maxQuantity, pool.minQuantity),
                0,
                99);
            pool.chancePercent = float.IsNaN(pool.chancePercent) ||
                                 float.IsInfinity(pool.chancePercent)
                ? 100f
                : Mathf.Clamp(pool.chancePercent, 0f, 100f);
            normalized.Add(pool);
        }

        return normalized;
    }

    private static string NormalizeChoice<T>(string? value, string fallback)
        where T : struct
    {
        return Enum.TryParse(value, true, out T parsed) && Enum.IsDefined(typeof(T), parsed)
            ? parsed.ToString()!
            : fallback;
    }

    private static string NormalizeRandomSource(string? value)
    {
        value = value?.Trim();
        if (Enum.TryParse(value, true, out VendorRandomItemSource source) &&
            Enum.IsDefined(typeof(VendorRandomItemSource), source))
            return source.ToString();

        const string packPrefix = "Pack:";
        if (value?.StartsWith(
                packPrefix,
                StringComparison.OrdinalIgnoreCase) == true)
        {
            string packId = value.Substring(packPrefix.Length).Trim();
            if (packId.Length > 0)
                return packPrefix + packId;
        }

        return nameof(VendorRandomItemSource.Any);
    }

    internal static string NormalizeQuality(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Equals("Template", StringComparison.OrdinalIgnoreCase))
            return "Template";
        return NormalizeChoice<Quality>(value, "Template");
    }
}

internal sealed class VendorDescriptor
{
    internal string Id = "";
    internal string Name = "";
    internal bool IsCustom;
    internal bool IsAvailable;
    internal string Detail = "";
}

internal static class VendorCatalog
{
    private static readonly NPCName[] KnownBaseVendors =
    {
        NPCName.Aldric,
        NPCName.Gareth,
        NPCName.Hayden,
        NPCName.Rosalyn
    };

    internal static List<VendorDescriptor> Discover()
    {
        var results = new Dictionary<string, VendorDescriptor>(
            StringComparer.OrdinalIgnoreCase);

        foreach (NPCName npcName in KnownBaseVendors)
            AddOrUpdate(
                results,
                "base:" + npcName,
                npcName.ToString(),
                isCustom: false,
                isAvailable: IsBaseVendorAvailable(npcName),
                "Base-game vendor");

        // The game's live registry excludes prefab assets. Avoid scanning all
        // loaded Unity resources and searching every handler for each definition.
        foreach (NeuralNPC npc in NeuralNPC.neuralNPCs.Values)
        {
            if (npc == null || npc.GetComponent<Vendor>() == null)
                continue;
            string? id = VendorStockService.GetVendorId(npc);
            if (id == null) continue;
            bool custom = id.StartsWith("custom:", StringComparison.OrdinalIgnoreCase);
            AddOrUpdate(results, id, custom ? id.Substring(7) : npc.GetFinalName(),
                custom, true, custom ? "Custom character with a live Vendor component" : "Base-game vendor");
        }


        foreach (CustomContentDefinition_NPC definition in
                 CustomContentDefinition_NPC.loaded.Values)
        {
            if (definition == null ||
                !definition.enabled ||
                string.IsNullOrWhiteSpace(definition.customContentName) ||
                !HasVendorRoutine(definition))
                continue;

            if (definition.overrideExisting &&
                Enum.TryParse(
                    definition.customContentName,
                    ignoreCase: true,
                    out NPCName baseNpc) && baseNpc != NPCName.None && !IsCustomSlot(baseNpc) &&
                Enum.IsDefined(typeof(NPCName), baseNpc))
            {
                AddOrUpdate(
                    results,
                    "base:" + baseNpc,
                    definition.customContentName,
                    isCustom: false,
                    isAvailable: IsBaseVendorAvailable(baseNpc),
                    "Base character with a vendor-flagged custom routine");
            }
            else if (!definition.overrideExisting)
            {
                AddOrUpdate(
                    results,
                    "custom:" + definition.customContentName,
                    definition.customContentName,
                    isCustom: true,
                    isAvailable: false,
                    "Custom character with a vendor-flagged routine");
            }
        }

        foreach (VendorStockRule configured in
                 VendorStockStore.GetAllRules())
        {
            if (results.ContainsKey(configured.vendorId))
                continue;
            bool custom = configured.vendorId.StartsWith(
                "custom:",
                StringComparison.OrdinalIgnoreCase);
            string name = configured.vendorId.Contains(":")
                ? configured.vendorId.Substring(
                    configured.vendorId.IndexOf(':') + 1)
                : configured.vendorId;
            AddOrUpdate(
                results,
                configured.vendorId,
                name,
                custom,
                isAvailable: false,
                "Configured vendor is not currently discoverable");
        }

        return results.Values
            .OrderBy(value => value.IsCustom)
            .ThenBy(value => value.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static bool HasVendorRoutine(
        CustomContentDefinition_NPC definition) =>
        definition.possibleRoutines != null &&
        definition.possibleRoutines.Any(routine =>
            routine != null &&
            routine.routineArguments != null &&
            routine.routineArguments.Any(argument =>
                argument is RoutineArgument_BeVendor));

    internal static bool IsVendorCustomNpc(string customContentName)
    {
        if (string.IsNullOrWhiteSpace(customContentName))
            return false;

        CustomContentDefinition_NPC? definition = null;
        if (!CustomContentDefinition_NPC.loaded.TryGetValue(
                customContentName,
                out definition))
        {
            definition = CustomContentDefinition_NPC.loaded.Values
                .FirstOrDefault(candidate =>
                    candidate != null &&
                    string.Equals(candidate.customContentName,
                        customContentName,
                        StringComparison.OrdinalIgnoreCase));
        }

        return definition != null &&
               definition.enabled &&
               !definition.overrideExisting &&
               HasVendorRoutine(definition);
    }

    private static bool IsBaseVendorAvailable(NPCName npcName) =>
        NeuralNPC.neuralNPCs.TryGetValue(npcName, out var npc) &&
        npc != null &&
        npc.GetComponent<Vendor>() != null;

    private static bool IsCustomSlot(NPCName npcName) =>
        (int)npcName >= (int)NPCName.CustomNPCSlot1;

    private static void AddOrUpdate(
        IDictionary<string, VendorDescriptor> results,
        string id,
        string name,
        bool isCustom,
        bool isAvailable,
        string detail)
    {
        if (!results.TryGetValue(id, out var descriptor))
        {
            descriptor = new VendorDescriptor
            {
                Id = id,
                Name = name,
                IsCustom = isCustom,
                IsAvailable = isAvailable,
                Detail = detail
            };
            results.Add(id, descriptor);
            return;
        }

        descriptor.IsAvailable |= isAvailable;
        if (isAvailable || string.IsNullOrWhiteSpace(descriptor.Detail))
            descriptor.Detail = detail;
    }
}

internal static class VendorStockService
{
    internal static void ApplyAll(
        string reason,
        bool rollRandomForCustomVendors = false,
        bool rollRandomForAllVendors = false)
    {
        if (!VendorStockStore.HasRules) return;
        int vendors = 0;
        int items = 0;
        var catalog = new StockCatalog(ItemLibrary.Items);
        foreach (Vendor vendor in UnityEngine.Object.FindObjectsOfType<Vendor>(includeInactive: true))
        {
            int added = Apply(vendor, reason, catalog, rollRandomForAllVendors, rollRandomForCustomVendors);
            if (added <= 0) continue;
            vendors++;
            items += added;
        }
        if (items > 0)
            Plugin.Log.LogInfo($"Added {items} configured stock item(s) to {vendors} vendor(s) after {reason}.");
    }

    internal static int Apply(
        Vendor vendor, string reason, StockCatalog? catalog = null,
        bool rollRandom = true, bool customOnly = false)
    {
        if (vendor == null || !VendorStockStore.HasRules) return 0;
        string? vendorId = null;
        try
        {
            NeuralNPC? npc = vendor.GetComponent<NeuralNPC>();
            if (npc == null || (vendorId = GetVendorId(npc)) == null) return 0;
            var stock = VendorStockStore.ForVendor(vendorId);
            if (stock == null) return 0;
            rollRandom |= customOnly && vendorId.StartsWith("custom:", StringComparison.OrdinalIgnoreCase);
            if (stock.Fixed.Count == 0 && (!rollRandom || stock.Pools.Count == 0)) return 0;
            var world = vendor.GetComponent<WorldInventory>();
            if (world == null || world.inventory?.items == null) return 0;
            Inventory inventory = world.inventory;
            var requests = StockPlanner.Collect(inventory.items, vendorId, stock,
                catalog ?? new StockCatalog(ItemLibrary.Items), rollRandom, reason);
            int added = requests.Count == 0 ? 0 :
                Insert(inventory, requests, npc.npcName, vendorId, reason);
            if (reason == "daily restock")
                Plugin.Log.LogInfo($"Processed daily configured stock for '{vendorId}': " +
                    $"{stock.Fixed.Count} fixed, {stock.Pools.Count} random, {added} item(s) added.");
            return added;
        }
        catch (Exception exception)
        {
            // A third-party component must not cancel the rest of the daily event.
            Plugin.Log.LogError($"Stock for '{vendorId ?? "unknown vendor"}' failed after {reason}: {exception}");
            return 0;
        }
    }

    private static int Insert(Inventory inventory, List<RequestedStock> requests,
        NPCName owner, string vendorId, string reason)
    {
        bool originalAllowEncumbered = inventory.allowEncumbered;
        int originalMaxItems = inventory.maxItems;
        int added = 0;
        try
        {
            inventory.allowEncumbered = true;
            inventory.maxItems = Math.Max(originalMaxItems, inventory.items.Count + requests.Count);
            foreach (RequestedStock request in requests)
            {
                Item? stock = null;
                try
                {
                    stock = request.Template.DeepClone();
                    if (stock == null || ReferenceEquals(stock, request.Template))
                        throw new InvalidDataException("Invalid item clone.");
                    if (request.Quality.HasValue)
                        stock.SetQuality(request.Quality.Value);
                    stock.RemoveItemComponentsOfType<ItemComponent_VendorItem>();
                    stock.AddItemComponent(new ItemComponent_VendorItem(owner));
                    if (!inventory.TryAddItem(stock))
                        throw new InvalidOperationException("Inventory refused the item.");
                    added++;
                }
                catch (Exception exception)
                {
                    // TryAddItem appends before dispatching component callbacks.
                    // Roll back only the new copy if a callback failed midway.
                    if (stock != null && !ReferenceEquals(stock, request.Template) &&
                        inventory.items.Remove(stock))
                        stock.inventory = null;
                    Plugin.Log.LogWarning($"Could not stock '{request.Template.name}' for " +
                        $"'{vendorId}' after {reason}: {exception.Message}");
                }
            }
        }
        finally
        {
            inventory.allowEncumbered = originalAllowEncumbered;
            inventory.maxItems = originalMaxItems;
            inventory.UpdateEncumbered();
        }
        if (added > 0) inventory.Sort();
        return added;
    }

    internal static bool TryGetCustomPackId(Item? item, out string packId)
    {
        packId = "";
        string? spriteName = item?.spriteName;
        const string prefix = "custom:";
        if (spriteName?.StartsWith(
                prefix,
                StringComparison.OrdinalIgnoreCase) != true)
            return false;

        int separator = spriteName.IndexOf(':', prefix.Length);
        if (separator <= prefix.Length)
            return false;

        packId = spriteName.Substring(
            prefix.Length,
            separator - prefix.Length);
        return packId.Length > 0;
    }


    internal static string? GetVendorId(NeuralNPC npc)
    {
        CustomNPCHandler? handler = npc.GetComponent<CustomNPCHandler>();
        if (handler != null &&
            !string.IsNullOrWhiteSpace(handler.customContentName))
        {
            if (VendorCatalog.IsVendorCustomNpc(handler.customContentName))
                return "custom:" + handler.customContentName;
            // A base-character override still uses the base NPC's stable ID.
        }
        if (npc.npcName == NPCName.None || (int)npc.npcName >= (int)NPCName.CustomNPCSlot1)
            return null;
        return "base:" + npc.npcName;
    }
}

[HarmonyPatch(typeof(CustomNPCManager), "SpawnInNPCs")]
internal static class CustomNpcVendorRegistrationPatch
{
    [HarmonyPriority(Priority.Last)]
    private static void Postfix()
    {
        VendorStockService.ApplyAll(
            "custom NPC registration",
            rollRandomForCustomVendors: true);
    }
}
