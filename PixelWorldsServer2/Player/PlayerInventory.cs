using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PixelWorldsServer2
{
    public enum ItemFlags
    {
        IS_SEED = 1 << 9,
        IS_WEARABLE = 1 << 10
    }

    public class InventoryItem
    {
        public short itemID;
        public short flags;
        public short amount;

        public InventoryItem(short itemID = 0, short flags = 0, short amount = 1)
        {
            this.itemID = itemID;
            this.flags = flags;
            this.amount = amount;
        }

        public InventoryItem Clone()
        {
            return new InventoryItem(itemID, flags, amount);
        }

        public override string ToString()
        {
            return $"{itemID}x{amount} (flags {flags})";
        }
    }

    /// <summary>
    /// Player inventory.
    ///
    /// The binary layout stored in the database and sent to the client is untouched:
    ///   short itemID, short flags, short amount   (6 bytes per item, little endian)
    ///
    /// Fixed during the migration:
    ///  * <see cref="CanFitItem"/> is a pure check. It used to be implemented as
    ///    "IfInventory.TryGetValue(...) { Inventory[key] += currentAmount; }" in the reference
    ///    source, i.e. every capacity test silently doubled the stack it was testing and made
    ///    the following capacity test wrong (and could overflow the 999 stack limit).
    ///  * adding an item now reports whether it really fit instead of silently dropping the
    ///    overflow, so gems/items are only deducted when the reward is actually granted.
    ///  * Remove() always returns the removed amount and removes empty stacks, so item counts
    ///    can never go negative.
    /// </summary>
    public class PlayerInventory
    {
        /// <summary>Slot count announced to the client ("pD" -> "slots").</summary>
        public const int MaxSlots = 400;

        /// <summary>Maximum amount of one stack (same limit the client enforces).</summary>
        public const int MaxStackAmount = 999;

        private readonly List<InventoryItem> itemList = new List<InventoryItem>();

        public List<InventoryItem> Items => itemList;

        public Animation.HotSpots[] AnimHotSpots = new Animation.HotSpots[(int)Animation.HotSpots.END_OF_THE_ENUM + 1];

        public int UsedSlots => itemList.Count;

        public bool HasFreeSlot => itemList.Count < MaxSlots;

        public InventoryItem Get(int id, short flags = 0)
        {
            foreach (InventoryItem i in itemList)
            {
                if (i.itemID == id && i.flags == flags)
                    return i;
            }

            return null;
        }

        public bool HasItem(int id, short flags = 0) => Get(id, flags) != null;

        /// <summary>
        /// Pure capacity check - it never modifies the inventory.
        /// Returns true when <paramref name="amount"/> more of that item is storable.
        /// </summary>
        public bool CanFitItem(int itemID, short flags, int amount)
        {
            if (amount <= 0)
                return false;

            if (itemID < 0 || itemID > short.MaxValue)
                return false;

            InventoryItem existing = Get(itemID, flags);

            if (existing != null)
                return existing.amount + amount <= MaxStackAmount;

            return itemList.Count < MaxSlots && amount <= MaxStackAmount;
        }

        /// <summary>Pure capacity check with default flags.</summary>
        public bool CanFitItem(int itemID, int amount)
        {
            return CanFitItem(itemID, 0, amount);
        }

        public enum AddResult
        {
            Added = 0,
            PartiallyAdded = 1,
            InventoryFull = 2,
            Invalid = 3
        }

        /// <summary>
        /// Adds an item without ever exceeding the client limits. The leftover that did not
        /// fit is reported through <paramref name="leftover"/>.
        /// </summary>
        public AddResult TryAdd(InventoryItem invItem, out int leftover)
        {
            leftover = 0;

            if (invItem == null || invItem.amount <= 0)
                return AddResult.Invalid;

            InventoryItem existing = Get(invItem.itemID, invItem.flags);

            if (existing != null)
            {
                int space = MaxStackAmount - existing.amount;

                if (space <= 0)
                {
                    leftover = invItem.amount;
                    return AddResult.InventoryFull;
                }

                int toAdd = Math.Min(space, (int)invItem.amount);
                existing.amount = (short)(existing.amount + toAdd);
                leftover = invItem.amount - toAdd;

                return leftover == 0 ? AddResult.Added : AddResult.PartiallyAdded;
            }

            if (itemList.Count >= MaxSlots)
            {
                leftover = invItem.amount;
                return AddResult.InventoryFull;
            }

            int stack = Math.Min((int)invItem.amount, MaxStackAmount);
            itemList.Add(new InventoryItem(invItem.itemID, invItem.flags, (short)stack));
            leftover = invItem.amount - stack;

            return leftover == 0 ? AddResult.Added : AddResult.PartiallyAdded;
        }

        public AddResult TryAdd(int itemID, short flags, int amount)
        {
            return TryAdd(new InventoryItem((short)itemID, flags, (short)Math.Min(amount, short.MaxValue)), out _);
        }

        /// <summary>
        /// Legacy helper. Returns 0 on success, -1 on invalid input and the amount that did not
        /// fit otherwise (that was the historical contract).
        /// </summary>
        public int Add(InventoryItem invItem)
        {
            AddResult result = TryAdd(invItem, out int leftover);

            if (result == AddResult.Added)
                return 0;

            if (result == AddResult.Invalid)
                return -1;

            return leftover;
        }

        /// <summary>Removes up to <paramref name="amount"/> items and returns how many were removed.</summary>
        public int Remove(int itemID, short flags, int amount)
        {
            if (amount <= 0)
                return 0;

            InventoryItem item = Get(itemID, flags);

            if (item == null)
                return 0;

            int removed = Math.Min(item.amount, amount);
            item.amount = (short)(item.amount - removed);

            if (item.amount <= 0)
                itemList.Remove(item);

            return removed;
        }

        public int Remove(InventoryItem invItem)
        {
            if (invItem == null)
                return 0;

            return Remove(invItem.itemID, invItem.flags, invItem.amount);
        }

        public void ClearItems()
        {
            itemList.Clear();
        }

        public byte[] Serialize()
        {
            using (MemoryStream stream = new MemoryStream())
            {
                using (BinaryWriter bw = new BinaryWriter(stream))
                {
                    foreach (InventoryItem item in itemList)
                    {
                        if (item == null || item.amount <= 0)
                            continue;

                        bw.Write(item.itemID);
                        bw.Write(item.flags);
                        bw.Write(item.amount);
                    }
                }

                return stream.ToArray();
            }
        }

        public PlayerInventory(byte[] data = null)
        {
            if (data != null)
                Load(data);
        }

        public void Load(byte[] data)
        {
            if (data == null)
                return;

            if (data.Length % 6 != 0)
            {
                Util.LogWarning($"Inventory data doesn't have the correct length ({data.Length} bytes)?! May be corrupted, ignoring it.");
                return;
            }

            int items = data.Length / 6;

            using (MemoryStream stream = new MemoryStream(data))
            {
                using (BinaryReader br = new BinaryReader(stream))
                {
                    for (int i = 0; i < items; i++)
                    {
                        short id = br.ReadInt16();
                        short flags = br.ReadInt16();
                        short amount = br.ReadInt16();

                        if (id < 0 || amount <= 0)
                            continue;

                        if (itemList.Count >= MaxSlots)
                        {
                            Util.LogWarning($"Inventory contains more than {MaxSlots} slots, extra entries were ignored.");
                            break;
                        }

                        TryAdd(new InventoryItem(id, flags, amount), out _);
                    }
                }
            }
        }

        public void InitFirstSetup()
        {
            // bunch of cool items (same starter set as before, merged into stacks)
            InventoryItem[] starterItems = new InventoryItem[]
            {
                new InventoryItem(605, 0, 999),
                new InventoryItem(869, (short)ItemFlags.IS_WEARABLE, 999),
                new InventoryItem(870, (short)ItemFlags.IS_WEARABLE, 999),
                new InventoryItem(871, (short)ItemFlags.IS_WEARABLE, 999),
                new InventoryItem(890, (short)ItemFlags.IS_WEARABLE, 999),
                new InventoryItem(1018, (short)ItemFlags.IS_WEARABLE, 999),
                new InventoryItem(1019, (short)ItemFlags.IS_WEARABLE, 999),
                new InventoryItem(4266, (short)ItemFlags.IS_WEARABLE, 999),
                new InventoryItem(4267, (short)ItemFlags.IS_WEARABLE, 999),
                new InventoryItem(4268, (short)ItemFlags.IS_WEARABLE, 999),
                new InventoryItem(4269, (short)ItemFlags.IS_WEARABLE, 999),
                new InventoryItem(4093, (short)ItemFlags.IS_WEARABLE, 999),
                new InventoryItem(2152, (short)ItemFlags.IS_WEARABLE, 999),
                new InventoryItem(1412, (short)ItemFlags.IS_WEARABLE, 999),
                new InventoryItem(3175, (short)ItemFlags.IS_WEARABLE, 999)
            };

            foreach (InventoryItem item in starterItems)
                TryAdd(item, out _);
        }
    }
}
