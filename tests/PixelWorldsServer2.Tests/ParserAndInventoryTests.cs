using System;
using System.Collections.Generic;
using System.IO;
using PixelWorldsServer2.DataManagement;
using PixelWorldsServer2.Networking.Server;

namespace PixelWorldsServer2.Tests
{
    /// <summary>Unit tests for the command parser, the command registry and the inventory.</summary>
    internal static class ParserAndInventoryTests
    {
        public static void Register(List<TestCase> tests)
        {
            tests.Add(new TestCase("parser/accepts repeated spaces and tabs", ParserAcceptsWhitespace));
            tests.Add(new TestCase("parser/lowercases command but keeps argument case", ParserCaseHandling));
            tests.Add(new TestCase("parser/ignores plain chat", ParserIgnoresChat));
            tests.Add(new TestCase("parser/rejects oversized input", ParserRejectsLongInput));
            tests.Add(new TestCase("parser/strips control characters", ParserStripsControlCharacters));
            tests.Add(new TestCase("parser/caps the argument count", ParserCapsArguments));
            tests.Add(new TestCase("parser/empty argument list", ParserEmptyArguments));
            tests.Add(new TestCase("registry/dispatch and unknown command", RegistryDispatch));
            tests.Add(new TestCase("registry/rejects duplicates and supports aliases", RegistryDuplicatesAndAliases));
            tests.Add(new TestCase("registry/help hides non usable commands", RegistryHelp));
            tests.Add(new TestCase("inventory/CanFitItem does not mutate", InventoryCanFitIsPure));
            tests.Add(new TestCase("inventory/stack limit and leftover", InventoryStackLimit));
            tests.Add(new TestCase("inventory/slot limit", InventorySlotLimit));
            tests.Add(new TestCase("inventory/remove semantics", InventoryRemove));
            tests.Add(new TestCase("inventory/serialize + load roundtrip", InventoryRoundtrip));
            tests.Add(new TestCase("itemdb/ids stay aligned with malformed lines", ItemDBAidAlignment));
            tests.Add(new TestCase("itemdb/multi word case insensitive search", ItemDBSearch));
        }

        // ------------------------------------------------------------------ parser

        private static void ParserAcceptsWhitespace()
        {
            Check.True(PlayerCommandParser.TryParse("   /pay    Bob   50   ", out PlayerCommandContext context, out _), "the command has to parse");
            Check.Equal("pay", context.CommandName, "command name");
            Check.Equal(2, context.ArgumentCount, "argument count");
            Check.Equal("Bob", context.GetArg(0), "first argument");
            Check.Equal("50", context.GetArg(1), "second argument");
            Check.Equal("Bob 50", context.ArgumentText, "argument text is normalised");

            Check.True(PlayerCommandParser.TryParse("/gm\thello\t\tworld", out PlayerCommandContext tabbed, out _), "tabs have to be accepted");
            Check.Equal("hello world", tabbed.ArgumentText, "tabs are normalised to single spaces");
        }

        private static void ParserCaseHandling()
        {
            Check.True(PlayerCommandParser.TryParse("/PAY Bob 50", out PlayerCommandContext context, out _), "upper case command has to parse");
            Check.Equal("pay", context.CommandName, "command name is lower case");
            Check.Equal("Bob", context.GetArg(0), "arguments keep their case");
        }

        private static void ParserIgnoresChat()
        {
            Check.False(PlayerCommandParser.LooksLikeCommand("hello world"), "normal chat is not a command");
            Check.False(PlayerCommandParser.TryParse("hello world", out _, out string error), "normal chat does not parse");
            Check.Equal("Not a command.", error, "normal chat reports the expected error");
            Check.False(PlayerCommandParser.LooksLikeCommand(""), "empty message is not a command");
            Check.False(PlayerCommandParser.LooksLikeCommand(null), "null message is not a command");
        }

        private static void ParserRejectsLongInput()
        {
            string longCommand = "/gm " + new string('a', PlayerCommandParser.MaxCommandLength + 10);
            Check.False(PlayerCommandParser.TryParse(longCommand, out _, out string error), "oversized command has to be rejected");
            Check.Contains(error, "too long", "the error explains the problem");
        }

        private static void ParserStripsControlCharacters()
        {
            string message = "/pay Bo\u0007b 50";
            Check.True(PlayerCommandParser.TryParse(message, out PlayerCommandContext context, out _), "command with control character has to parse");
            Check.Equal("Bob", context.GetArg(0), "control characters are removed");
        }

        private static void ParserCapsArguments()
        {
            string command = "/find " + new string('x', 1);

            for (int i = 0; i < PlayerCommandParser.MaxArguments + 5; i++)
                command += " arg" + i;

            Check.True(PlayerCommandParser.TryParse(command, out PlayerCommandContext context, out _), "command has to parse");
            Check.Equal(PlayerCommandParser.MaxArguments, context.ArgumentCount, "argument count is capped");
        }

        private static void ParserEmptyArguments()
        {
            Check.True(PlayerCommandParser.TryParse("/help", out PlayerCommandContext context, out _), "/help has to parse");
            Check.Equal(0, context.ArgumentCount, "/help has no arguments");
            Check.Equal(string.Empty, context.ArgumentText, "/help has no argument text");

            Check.True(PlayerCommandParser.TryParse("/help     ", out PlayerCommandContext trailing, out _), "trailing spaces are fine");
            Check.Equal(0, trailing.ArgumentCount, "trailing spaces do not create arguments");
        }

        // ------------------------------------------------------------------ registry

        private static void RegistryDispatch()
        {
            PlayerCommandRegistry registry = new PlayerCommandRegistry();
            Check.True(registry.Register("ping", "/ping", "answers pong", (p, c) => "pong"), "register has to succeed");
            Check.True(registry.IsRegistered("PING"), "lookup is case insensitive");

            string result = registry.Execute(new Player(), "/ping");
            Check.Equal("pong", result, "the registered handler is executed");

            string unknown = registry.Execute(new Player(), "/nope");
            Check.Contains(unknown, "Unknown command", "unknown commands are reported");

            string tooLong = registry.Execute(new Player(), "/" + new string('x', PlayerCommandParser.MaxCommandLength + 5));
            Check.Contains(tooLong, "too long", "oversized commands are reported");
        }

        private static void RegistryDuplicatesAndAliases()
        {
            PlayerCommandRegistry registry = new PlayerCommandRegistry();
            Check.True(registry.Register("item", "/item (ID)", "drop item", (p, c) => "item", true, "give"), "first registration works");
            Check.False(registry.Register("item", "/item (ID)", "drop item", (p, c) => "item"), "duplicate registration is rejected");

            Check.Equal("item", registry.Execute(new Player(), "/give 5"), "the alias dispatches to the same command");
            Check.Equal(1, registry.Count, "aliases do not create extra commands");
        }

        private static void RegistryHelp()
        {
            PlayerCommandRegistry registry = new PlayerCommandRegistry();
            registry.Register("help", "/help", "show this list", (p, c) => "help");
            registry.Register("clearinv", "/clearinv", "delete everything", (p, c) => "cleared");
            registry.Register("seed", "/seed", "not available", (p, c) => string.Empty, false);

            string help = registry.BuildHelp();

            Check.Contains(help, "/help", "help lists /help");
            Check.Contains(help, "/clearinv", "help lists /clearinv");
            Check.DoesNotContain(help, "/seed", "hidden commands are not listed");
        }

        // ------------------------------------------------------------------ inventory

        private static void InventoryCanFitIsPure()
        {
            PlayerInventory inventory = new PlayerInventory();
            Check.True(inventory.TryAdd(new InventoryItem(100, 0, 500), out _) == PlayerInventory.AddResult.Added, "initial add works");

            InventoryItem stack = inventory.Get(100);
            Check.NotNull(stack, "the stack exists");
            Check.Equal((short)500, stack.amount, "the stack has 500 items");

            // The bug that was fixed: a capacity check must not change the amount.
            Check.True(inventory.CanFitItem(100, 400), "400 more items fit");
            Check.Equal((short)500, inventory.Get(100).amount, "the check did not modify the stack");

            Check.False(inventory.CanFitItem(100, 500), "500 more items do not fit");
            Check.Equal((short)500, inventory.Get(100).amount, "a failed check did not modify the stack either");

            Check.True(inventory.CanFitItem(101, 1), "a new item fits into an empty slot");
            Check.Equal(1, inventory.UsedSlots, "the check did not add a slot");
            Check.False(inventory.CanFitItem(100, 0), "zero amount never fits");
            Check.False(inventory.CanFitItem(100, -5), "negative amount never fits");
            Check.False(inventory.CanFitItem(-1, 5), "invalid item ids never fit");
        }

        private static void InventoryStackLimit()
        {
            PlayerInventory inventory = new PlayerInventory();
            PlayerInventory.AddResult result = inventory.TryAdd(new InventoryItem(200, 0, 1200), out int leftover);

            Check.Equal(PlayerInventory.AddResult.PartiallyAdded, result, "only 999 fit into one stack");
            Check.Equal(201, leftover, "the leftover is reported");
            Check.Equal((short)PlayerInventory.MaxStackAmount, inventory.Get(200).amount, "the stack is capped at 999");

            Check.Equal(PlayerInventory.AddResult.InventoryFull, inventory.TryAdd(new InventoryItem(200, 0, 5), out int leftover2), "a full stack rejects more items");
            Check.Equal(5, leftover2, "the whole amount is leftover");
        }

        private static void InventorySlotLimit()
        {
            PlayerInventory inventory = new PlayerInventory();

            for (int i = 0; i < PlayerInventory.MaxSlots; i++)
            {
                PlayerInventory.AddResult result = inventory.TryAdd(new InventoryItem((short)(i + 1), 0, 1), out _);
                Check.Equal(PlayerInventory.AddResult.Added, result, $"slot {i} has to accept an item");
            }

            Check.Equal(PlayerInventory.MaxSlots, inventory.UsedSlots, "all slots are used");
            Check.False(inventory.HasFreeSlot, "no free slot left");
            Check.False(inventory.CanFitItem(9999, 1), "no new stack fits");
            Check.Equal(PlayerInventory.AddResult.InventoryFull, inventory.TryAdd(new InventoryItem(9999, 0, 1), out _), "adding to a full inventory is rejected");

            // Stacking an existing item must still work when all slots are taken.
            Check.True(inventory.CanFitItem(1, 1), "stacking an existing item still fits");
        }

        private static void InventoryRemove()
        {
            PlayerInventory inventory = new PlayerInventory();
            inventory.TryAdd(new InventoryItem(300, 0, 10), out _);

            Check.Equal(4, inventory.Remove(300, 0, 4), "removing 4 returns 4");
            Check.Equal((short)6, inventory.Get(300).amount, "6 items are left");

            Check.Equal(6, inventory.Remove(300, 0, 50), "removing more than available returns what was there");
            Check.True(inventory.Get(300) == null, "an empty stack is removed");

            Check.Equal(0, inventory.Remove(300, 0, 1), "removing a missing item returns 0");
            Check.Equal(0, inventory.Remove(300, 0, -5), "negative removals are ignored");
            Check.Equal(0, inventory.UsedSlots, "the inventory is empty");
        }

        private static void InventoryRoundtrip()
        {
            PlayerInventory inventory = new PlayerInventory();
            inventory.TryAdd(new InventoryItem(11, 0, 5), out _);
            inventory.TryAdd(new InventoryItem(22, (short)ItemFlags.IS_WEARABLE, 999), out _);

            byte[] data = inventory.Serialize();
            Check.Equal(12, data.Length, "two items are 12 bytes");

            PlayerInventory restored = new PlayerInventory(data);
            Check.Equal(2, restored.UsedSlots, "two stacks were restored");
            Check.Equal((short)5, restored.Get(11).amount, "amount of item 11");
            Check.Equal((short)999, restored.Get(22, (short)ItemFlags.IS_WEARABLE).amount, "amount of item 22");

            PlayerInventory corrupt = new PlayerInventory(new byte[] { 1, 2, 3, 4 });
            Check.Equal(0, corrupt.UsedSlots, "corrupt data is ignored instead of crashing");

            PlayerInventory invalidAmount = new PlayerInventory(new byte[] { 5, 0, 0, 0, 0, 0 });
            Check.Equal(0, invalidAmount.UsedSlots, "items with a non positive amount are ignored");
        }

        // ------------------------------------------------------------------ item db

        private static void ItemDBAidAlignment()
        {
            string path = Path.Combine(Path.GetTempPath(), "pwps-items-" + Guid.NewGuid().ToString("N") + ".txt");

            File.WriteAllLines(path, new string[]
            {
                "0|None|0|False|missing|0|6|False|False|False|0|0|-1",
                "1|Soil Block|0|False|ground|0|1|False|False|False|1|0|1",
                "this line is broken and must be skipped",
                "2|Cave Wall|1|False|wall|0|0|False|False|False|1|0|1",
                "3|Bedrock|0|False|hard|0|5|False|False|False|0|0|-1"
            });

            try
            {
                Check.True(ItemDB.Initialize(path), "the item database has to load");
                Check.Equal(4, ItemDB.ItemsCount(), "4 item ids (0..3) are available");
                Check.Equal("Cave Wall", ItemDB.GetByID(2).name, "item id 2 stays 'Cave Wall'");
                Check.Equal("Bedrock", ItemDB.GetByID(3).name, "item id 3 stays 'Bedrock'");
                Check.False(ItemDB.GetByID(4).IsValid, "id 4 does not exist");
                Check.False(ItemDB.GetByID(-1).IsValid, "negative ids do not exist");
                Check.False(ItemDB.GetByID(999999).IsValid, "out of range ids do not exist");
            }
            finally
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception)
                {
                }
            }
        }

        private static void ItemDBSearch()
        {
            string path = Path.Combine(Path.GetTempPath(), "pwps-items-" + Guid.NewGuid().ToString("N") + ".txt");

            File.WriteAllLines(path, new string[]
            {
                "0|None|0|False|missing|0|6|False|False|False|0|0|-1",
                "1|Stone Block|0|False|block|0|1|False|False|False|1|0|1",
                "2|Stone Wall|1|False|wall|0|0|False|False|False|1|0|1",
                "3|Wooden Door|13|False|door|0|0|False|False|False|1|0|1"
            });

            try
            {
                ItemDB.Initialize(path);

                Check.Equal(2, ItemDB.FindByAllWords("STONE").Length, "search is case insensitive");
                Check.Equal(1, ItemDB.FindByAllWords("stone wall").Length, "all words have to match");
                Check.Equal(0, ItemDB.FindByAllWords("stone door").Length, "no item matches both words");
                // Matching is "word appears inside the name" OR "word is the beginning of a name
                // word". A typo such as "dor" for "door" is not matched (no fuzzy search).
                Check.True(ItemDB.FindByAllWords("wood doo").Length > 0, "partial word matching still works");
                Check.True(ItemDB.FindByAllWords("woode doo").Length > 0, "prefixes of the name words match");
                Check.Equal(0, ItemDB.FindByAllWords("wood dor").Length, "typos are not guessed");
                Check.Equal(0, ItemDB.FindByAllWords("zzz").Length, "unknown names find nothing");
                Check.Equal(1, ItemDB.FindByAnyName("stone b").Length, "the historical prefix search still works");
            }
            finally
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception)
                {
                }
            }
        }
    }
}
