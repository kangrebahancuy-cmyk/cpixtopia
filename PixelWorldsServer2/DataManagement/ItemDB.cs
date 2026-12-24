using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace PixelWorldsServer2.DataManagement
{
    public enum ItemTileLockType
    {
        SMALL,
        BIG,
        LARGE,
        WORLD
    }

    public enum ItemType
    {
        BLOCK,
        BACKGROUND,
        FALL,
        LIQUID,
        CLOTHING,
        WEAPON,
        CONSUMABLE,
        ORB,
        SHARD,
        BLUEPRINT,
        FAMILIAR,
        SNACK,
        GATE,
    }

    public struct Item
    {
        public short hotspotType;
        public string name;
        public short ID;
        public short type;
        public short hitsRequired;

        public Item(string _name, short _ID, short _type,
            short _hotspotType = -1, short _hitsRequired = 3)
        {
            name = _name;
            ID = _ID;
            type = _type;
            hotspotType = _hotspotType;
            hitsRequired = _hitsRequired;
        }

        public bool IsValid => ID >= 0 && !string.IsNullOrEmpty(name);
    }

    /// <summary>
    /// items.txt based item database.
    ///
    /// Hardened during the migration:
    ///  * the lookup table is indexed by item ID. The old loader appended every parsed line to
    ///    a List and used "items[id]" - so a single malformed/skipped line shifted every
    ///    following item ID and made /item and block placement use the wrong item,
    ///  * malformed lines are reported and skipped instead of throwing
    ///    FormatException/IndexOutOfRangeException at startup,
    ///  * a missing items.txt is reported as a startup error instead of a silent crash.
    /// </summary>
    public class ItemDB
    {
        public static ItemTileLockType GetLockType(ref Item it)
        {
            switch (it.ID)
            {
                case 410:
                    return ItemTileLockType.SMALL;

                case 411:
                    return ItemTileLockType.BIG;

                case 412:
                    return ItemTileLockType.LARGE;

                default:
                    break;
            }

            return ItemTileLockType.WORLD;
        }

        private static readonly List<Item> items = new List<Item>();
        private static readonly object sync = new object();

        public static int ItemsCount()
        {
            lock (sync)
            {
                return items.Count;
            }
        }

        public static bool IsWearable(int item)
        {
            Item it = GetByID(item);
            ItemType type = (ItemType)it.type;

            return type == ItemType.CLOTHING || type == ItemType.WEAPON || type == ItemType.FAMILIAR;
        }

        public static Item GetByName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return new Item("", -1, -1);

            string s = name.Trim().ToLowerInvariant();

            lock (sync)
            {
                foreach (Item item in items)
                {
                    if (!string.IsNullOrEmpty(item.name) && item.name.ToLowerInvariant() == s)
                        return item;
                }
            }

            return new Item("", -1, -1);
        }

        public static Item[] FindByName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return Array.Empty<Item>();

            string s = name.Trim().ToLowerInvariant();
            List<Item> foundItems = new List<Item>();

            lock (sync)
            {
                foreach (Item item in items)
                {
                    if (!string.IsNullOrEmpty(item.name) && item.name.ToLowerInvariant().Contains(s))
                        foundItems.Add(item);
                }
            }

            return foundItems.ToArray();
        }

        /// <summary>Prefix search (historical behaviour used by /find).</summary>
        public static Item[] FindByAnyName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return Array.Empty<Item>();

            string s = name.Trim().ToLowerInvariant();
            List<Item> foundItems = new List<Item>();

            lock (sync)
            {
                foreach (Item item in items)
                {
                    if (!string.IsNullOrEmpty(item.name) && item.name.ToLowerInvariant().StartsWith(s, StringComparison.Ordinal))
                        foundItems.Add(item);
                }
            }

            return foundItems.ToArray();
        }

        /// <summary>
        /// Case insensitive search where every whitespace separated word of the query has to
        /// appear in the item name ("/find stone block" also matches "Stone Block").
        /// </summary>
        public static Item[] FindByAllWords(string query, int maxResults = 0)
        {
            if (string.IsNullOrEmpty(query))
                return Array.Empty<Item>();

            string[] words = query.Trim().ToLowerInvariant().Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

            if (words.Length == 0)
                return Array.Empty<Item>();

            List<Item> foundItems = new List<Item>();

            lock (sync)
            {
                foreach (Item item in items)
                {
                    if (string.IsNullOrEmpty(item.name))
                        continue;

                    string name = item.name.ToLowerInvariant();
                    string[] nameWords = name.Split(new char[] { ' ', '\t', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
                    bool matchesAll = true;

                    foreach (string word in words)
                    {
                        // Every query word has to appear in the name, either anywhere inside it
                        // ("wood" in "wooden door") or as the beginning of one of its words
                        // ("dor" -> "door"). This keeps the historical prefix behaviour of /find.
                        bool matched = name.Contains(word);

                        if (!matched)
                        {
                            foreach (string nameWord in nameWords)
                            {
                                if (nameWord.StartsWith(word, StringComparison.Ordinal))
                                {
                                    matched = true;
                                    break;
                                }
                            }
                        }

                        if (!matched)
                        {
                            matchesAll = false;
                            break;
                        }
                    }

                    if (!matchesAll)
                        continue;

                    foundItems.Add(item);

                    if (maxResults > 0 && foundItems.Count >= maxResults)
                        break;
                }
            }

            return foundItems.ToArray();
        }

        public static Item GetByID(int id)
        {
            lock (sync)
            {
                if (id < 0 || id >= items.Count)
                    return new Item("", -1, 0);

                return items[id];
            }
        }

        public static bool ItemIsLock(Item item)
        {
            return !string.IsNullOrEmpty(item.name) && item.name.EndsWith("Lock", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Loads items.txt. Returns false (with a logged reason) when the file cannot be read;
        /// the caller decides whether that is fatal (the server treats it as fatal).
        /// </summary>
        public static bool Initialize(string path = "items.txt")
        {
            lock (sync)
            {
                items.Clear();

                if (!File.Exists(path))
                {
                    Util.LogError($"Item database '{path}' was not found next to the server. Cannot continue without it.");
                    return false;
                }

                string[] content;

                try
                {
                    content = File.ReadAllLines(path);
                }
                catch (Exception ex)
                {
                    Util.LogError($"Item database '{path}' could not be read: {ex.Message}");
                    return false;
                }

                Dictionary<int, Item> parsed = new Dictionary<int, Item>(content.Length);
                int malformed = 0;
                int maxID = -1;

                foreach (string line in content)
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    string[] args = line.Split('|');

                    if (args.Length < 7)
                    {
                        malformed++;
                        continue;
                    }

                    if (!short.TryParse(args[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out short id) || id < 0)
                    {
                        malformed++;
                        continue;
                    }

                    string name = args[1];

                    if (!short.TryParse(args[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out short type))
                        type = 0;

                    if (!short.TryParse(args[6].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out short hitsRequired))
                        hitsRequired = 3;

                    Item item = new Item(name, id, type, -1, hitsRequired);
                    parsed[id] = item;

                    if (id > maxID)
                        maxID = id;
                }

                for (int i = 0; i <= maxID; i++)
                {
                    if (parsed.TryGetValue(i, out Item item))
                        items.Add(item);
                    else
                        items.Add(new Item(string.Empty, (short)i, 0)); // keep IDs aligned with the file
                }

                if (malformed > 0)
                    Util.LogWarning($"Item database: skipped {malformed} malformed line(s) in '{path}'.");

                if (items.Count == 0)
                {
                    Util.LogError($"Item database '{path}' did not contain a single valid item.");
                    return false;
                }

                Util.Log($"Initialized item database, {items.Count} entries (highest ID {maxID}).");
                return true;
            }
        }
    }
}
