using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Kernys.Bson;
using Microsoft.Data.Sqlite;
using PixelWorldsServer2.DataManagement;
using PixelWorldsServer2.Database;
using PixelWorldsServer2.World;

namespace PixelWorldsServer2.Networking.Server
{
    /// <summary>A parsed player chat command ("/pay Bob 50").</summary>
    public sealed class PlayerCommandContext
    {
        public string RawMessage = string.Empty;

        /// <summary>Lower case command name without the leading slash.</summary>
        public string CommandName = string.Empty;

        /// <summary>Whitespace separated arguments, empty arguments are removed.</summary>
        public string[] Args = Array.Empty<string>();

        /// <summary>All arguments as one string with normalised single spaces.</summary>
        public string ArgumentText = string.Empty;

        /// <summary>Set by a handler when the client has to reload its data after the reply.</summary>
        public bool ResyncAfterReply = false;

        public int ArgumentCount => Args.Length;

        public string GetArg(int index)
        {
            if (index < 0 || index >= Args.Length)
                return string.Empty;

            return Args[index];
        }
    }

    /// <summary>
    /// Command parser for player chat commands.
    ///
    /// The original implementation used "msg.Split(' ')" which produced empty tokens for
    /// repeated/leading/trailing spaces and therefore matched nothing ("/pay  Bob 50",
    /// "/help " ...). This parser:
    ///  * ignores leading/trailing and repeated whitespace (spaces and tabs),
    ///  * lower cases the command name only (arguments keep their case),
    ///  * drops control characters that could break the chat packet,
    ///  * bounds the message (220 chars) and the argument count (32),
    ///  * never throws - invalid input yields a readable error instead.
    /// Normal chat messages are not touched at all (they never start with '/').
    /// </summary>
    public static class PlayerCommandParser
    {
        public const int MaxCommandLength = 220;
        public const int MaxArguments = 32;

        public static bool LooksLikeCommand(string message)
        {
            if (string.IsNullOrEmpty(message))
                return false;

            string trimmed = message.TrimStart();
            return trimmed.Length > 0 && trimmed[0] == '/';
        }

        public static bool TryParse(string message, out PlayerCommandContext context, out string error)
        {
            context = null;
            error = string.Empty;

            if (!LooksLikeCommand(message))
            {
                error = "Not a command.";
                return false;
            }

            string trimmed = message.Trim();

            if (trimmed.Length > MaxCommandLength)
            {
                error = $"That command is too long (max {MaxCommandLength} characters).";
                return false;
            }

            StringBuilder clean = new StringBuilder(trimmed.Length);

            foreach (char c in trimmed)
            {
                // Whitespace control characters (tab, CR, LF) are separators like a space;
                // everything else that is a control character is dropped.
                if (c == '\t' || c == '\r' || c == '\n')
                    clean.Append(' ');
                else if (!char.IsControl(c))
                    clean.Append(c);
            }

            trimmed = clean.ToString();

            int index = 1;

            while (index < trimmed.Length && !char.IsWhiteSpace(trimmed[index]))
                index++;

            string name = trimmed.Substring(1, index - 1).ToLowerInvariant();

            if (name.Length == 0)
            {
                error = "Unknown command. Type /help for a list of commands.";
                return false;
            }

            List<string> args = new List<string>();
            StringBuilder argumentText = new StringBuilder();

            while (index < trimmed.Length)
            {
                while (index < trimmed.Length && char.IsWhiteSpace(trimmed[index]))
                    index++;

                if (index >= trimmed.Length)
                    break;

                int start = index;

                while (index < trimmed.Length && !char.IsWhiteSpace(trimmed[index]))
                    index++;

                string argument = trimmed.Substring(start, index - start);

                if (argument.Length == 0)
                    continue;

                if (args.Count >= MaxArguments)
                    break;

                args.Add(argument);

                if (argumentText.Length > 0)
                    argumentText.Append(' ');

                argumentText.Append(argument);
            }

            context = new PlayerCommandContext
            {
                RawMessage = trimmed,
                CommandName = name,
                Args = args.ToArray(),
                ArgumentText = argumentText.ToString()
            };

            return true;
        }
    }

    /// <summary>One registered player command.</summary>
    public sealed class PlayerCommand
    {
        public string Name { get; }

        public string[] Aliases { get; }

        public string Usage { get; }

        public string Description { get; }

        public bool ShowInHelp { get; }

        internal Func<Player, PlayerCommandContext, string> Handler { get; }

        internal PlayerCommand(string name, string usage, string description, bool showInHelp,
            Func<Player, PlayerCommandContext, string> handler, string[] aliases)
        {
            Name = name;
            Usage = usage;
            Description = description;
            ShowInHelp = showInHelp;
            Handler = handler;
            Aliases = aliases ?? Array.Empty<string>();
        }
    }

    /// <summary>Command registry: registration, lookup and dispatch (case insensitive).</summary>
    public sealed class PlayerCommandRegistry
    {
        private readonly Dictionary<string, PlayerCommand> lookup = new Dictionary<string, PlayerCommand>(StringComparer.OrdinalIgnoreCase);
        private readonly List<PlayerCommand> ordered = new List<PlayerCommand>();

        public IReadOnlyList<PlayerCommand> Commands => ordered;

        public int Count => ordered.Count;

        public bool Register(string name, string usage, string description,
            Func<Player, PlayerCommandContext, string> handler, bool showInHelp = true, params string[] aliases)
        {
            if (string.IsNullOrWhiteSpace(name) || handler == null)
                return false;

            string normalized = Normalize(name);

            if (lookup.ContainsKey(normalized))
            {
                Util.LogWarning($"Command '/{normalized}' is already registered - ignoring the duplicate.");
                return false;
            }

            PlayerCommand command = new PlayerCommand(normalized, usage, description, showInHelp, handler, aliases);

            lookup[normalized] = command;
            ordered.Add(command);

            if (aliases != null)
            {
                foreach (string alias in aliases)
                {
                    if (string.IsNullOrWhiteSpace(alias))
                        continue;

                    string aliasName = Normalize(alias);

                    if (lookup.ContainsKey(aliasName))
                    {
                        Util.LogWarning($"Alias '/{aliasName}' is already registered - ignoring it.");
                        continue;
                    }

                    lookup[aliasName] = command;
                }
            }

            return true;
        }

        public bool TryGet(string name, out PlayerCommand command)
        {
            command = null;

            if (string.IsNullOrWhiteSpace(name))
                return false;

            return lookup.TryGetValue(Normalize(name), out command);
        }

        public bool IsRegistered(string name) => TryGet(name, out _);

        public string BuildHelp()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("Commands >>");

            foreach (PlayerCommand command in ordered)
            {
                if (!command.ShowInHelp)
                    continue;

                sb.Append("\n");
                sb.Append(command.Usage);

                if (!string.IsNullOrEmpty(command.Description))
                {
                    sb.Append(" - ");
                    sb.Append(command.Description);
                }
            }

            return sb.ToString();
        }

        /// <summary>Parses and dispatches a raw chat line. Returns the reply ("" = no reply).</summary>
        public string Execute(Player player, string message)
        {
            return Execute(player, message, out _);
        }

        /// <summary>
        /// Parses and dispatches a raw chat line. <paramref name="resyncAfterReply"/> is true
        /// when the handler wants the client to reload its data after the reply was sent.
        /// </summary>
        public string Execute(Player player, string message, out bool resyncAfterReply)
        {
            resyncAfterReply = false;

            if (!PlayerCommandParser.TryParse(message, out PlayerCommandContext context, out string error))
                return error == "Not a command." ? string.Empty : error;

            if (!TryGet(context.CommandName, out PlayerCommand command))
                return "Unknown command. Type /help for a list of commands.";

            string result;

            try
            {
                result = command.Handler(player, context);
            }
            catch (Exception ex)
            {
                Util.LogError($"Command '/{context.CommandName}' failed: {ex.GetType().Name}: {ex.Message}");
                result = "That command could not be executed right now.";
            }

            resyncAfterReply = context.ResyncAfterReply;

            return result ?? string.Empty;
        }

        private static string Normalize(string name)
        {
            string normalized = name.Trim();

            if (normalized.StartsWith("/", StringComparison.Ordinal))
                normalized = normalized.Substring(1);

            return normalized.ToLowerInvariant();
        }
    }

    /// <summary>Name/password rules shared by /register and /login.</summary>
    public static class PlayerNameValidator
    {
        public const int MinLength = 3;
        public const int MaxLength = 24;

        private static readonly Regex Allowed = new Regex("^[a-zA-Z0-9]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static bool IsValidName(string name, out string error)
        {
            error = string.Empty;

            if (string.IsNullOrEmpty(name))
            {
                error = "Please enter a username.";
                return false;
            }

            if (name.Length < MinLength)
            {
                error = $"Username is too short (minimum {MinLength} characters).";
                return false;
            }

            if (name.Length > MaxLength)
            {
                error = $"Username is too long (maximum {MaxLength} characters).";
                return false;
            }

            if (!Allowed.IsMatch(name))
            {
                error = "Username has an illegal character! Only letters and numbers are allowed.";
                return false;
            }

            if (name.StartsWith("Subject_", StringComparison.OrdinalIgnoreCase))
            {
                error = "This username is reserved by the server.";
                return false;
            }

            return true;
        }

        public static bool IsValidPassword(string password, out string error)
        {
            error = string.Empty;

            if (string.IsNullOrEmpty(password))
            {
                error = "Please enter a password.";
                return false;
            }

            if (password.Length < MinLength)
            {
                error = $"Password is too short (minimum {MinLength} characters).";
                return false;
            }

            if (password.Length > MaxLength)
            {
                error = $"Password is too long (maximum {MaxLength} characters).";
                return false;
            }

            if (!Allowed.IsMatch(password))
            {
                error = "Password has an illegal character! Only letters and numbers are allowed.";
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Implementation of all in-game player chat commands.
    ///
    /// These are player commands only. Admin commands live in the server console
    /// (see <see cref="AdminConsole"/>) and are never exposed to players.
    /// </summary>
    public sealed class PlayerCommands
    {
        public const int GlobalMessageCost = 100;
        public const int MinimumTransfer = 50;
        public const int MaximumTransfer = 9999999;
        public const int SpinNumbers = 36; // 0..35, same range as the original /spin

        private const int MaxFindResults = 10;
        private const int GlobalMessageCooldownMs = 5000;
        private const int TransferCooldownMs = 1000;
        private const int SpinCooldownMs = 1000;

        /// <summary>Anti flood budget: at most 40 commands per 10 seconds and player.</summary>
        private const int BudgetWindowMs = 10000;
        private const int BudgetCommands = 40;

        private sealed class CommandBudget
        {
            public long WindowStartMs;
            public int Count;
        }

        private readonly PWServer server;
        private readonly ConcurrentDictionary<string, long> cooldowns = new ConcurrentDictionary<string, long>();
        private readonly ConcurrentDictionary<uint, CommandBudget> budgets = new ConcurrentDictionary<uint, CommandBudget>();

        public PlayerCommandRegistry Registry { get; }

        public PlayerCommands(PWServer server)
        {
            this.server = server;

            Registry = new PlayerCommandRegistry();
            RegisterBuiltInCommands();
        }

        private void RegisterBuiltInCommands()
        {
            Registry.Register("help", "/help", "show this list", HandleHelp);
            Registry.Register("item", "/item (ID)", "drop 999 of an item next to you", HandleItem, true, "give");
            Registry.Register("find", "/find (name)", "search the item database", HandleFind);
            Registry.Register("register", "/register (username) (password)", "create an account", HandleRegister);
            Registry.Register("login", "/login (username) (password)", "log into an existing account", HandleLogin);
            Registry.Register("gm", "/gm (message)", $"global broadcast, costs {GlobalMessageCost} gems", HandleGlobalMessage);
            Registry.Register("spin", "/spin", "spin the wheel and show the result to your world", HandleSpin);
            Registry.Register("pay", "/pay (username) (gems)", $"transfer gems ({MinimumTransfer}-{MaximumTransfer})", HandlePay);
            Registry.Register("clearinv", "/clearinv", "delete everything in your inventory", HandleClearInventory);

            // /seed exists as a case in the original source but was never implemented (empty
            // case, no reference implementation in the repository or the reference sources).
            // It stays registered so the behaviour is explicit instead of silently ignored,
            // and it is hidden from /help because it cannot do anything.
            Registry.Register("seed", "/seed", "not available in this build", HandleSeed, false);
        }

        // ------------------------------------------------------------------ dispatch helpers

        /// <summary>True while the player still has to wait for the given command.</summary>
        private bool IsOnCooldown(Player p, string command, int cooldownMs)
        {
            if (p == null)
                return true;

            PruneCooldowns();

            string key = p.Data.UserID.ToString(CultureInfo.InvariantCulture) + ":" + command;

            if (cooldowns.TryGetValue(key, out long last))
                return Util.GetMs() - last < cooldownMs;

            return false;
        }

        private void MarkCooldown(Player p, string command)
        {
            if (p == null)
                return;

            cooldowns[p.Data.UserID.ToString(CultureInfo.InvariantCulture) + ":" + command] = Util.GetMs();
        }

        /// <summary>
        /// Anti spam protection: a token bucket per player. Returns false when the player is
        /// flooding; <paramref name="alreadyReported"/> is true when the flood message was
        /// already sent in this window, so the client is not spammed with warnings.
        /// </summary>
        public bool TryConsumeBudget(Player p, out bool alreadyReported)
        {
            alreadyReported = false;

            if (p == null)
                return false;

            CommandBudget budget = budgets.GetOrAdd(p.Data.UserID, _ => new CommandBudget { WindowStartMs = Util.GetMs() });

            lock (budget)
            {
                long now = Util.GetMs();

                if (now - budget.WindowStartMs >= BudgetWindowMs)
                {
                    budget.WindowStartMs = now;
                    budget.Count = 0;
                }

                if (budget.Count >= BudgetCommands)
                {
                    alreadyReported = budget.Count > BudgetCommands;
                    budget.Count++;
                    return false;
                }

                budget.Count++;
                return true;
            }
        }

        private void PruneCooldowns()
        {
            if (cooldowns.Count < 4096)
                return;

            long threshold = Util.GetMs() - 60000;

            foreach (KeyValuePair<string, long> kv in cooldowns)
            {
                if (kv.Value < threshold)
                    cooldowns.TryRemove(kv.Key, out _);
            }
        }

        private string GetWorldName(Player p)
        {
            return p == null || p.world == null ? string.Empty : p.world.WorldName;
        }

        // ------------------------------------------------------------------ /help

        private string HandleHelp(Player p, PlayerCommandContext context)
        {
            return Registry.BuildHelp();
        }

        // ------------------------------------------------------------------ /item (alias /give)

        private string HandleItem(Player p, PlayerCommandContext context)
        {
            if (p == null)
                return string.Empty;

            if (p.world == null)
                return "You must be in a world to use this command.";

            if (context.ArgumentCount < 1)
                return "Usage: /item (ITEM ID)";

            string rawID = context.GetArg(0);

            if (!int.TryParse(rawID, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
                return $"'{rawID}' is not a valid item ID.";

            if (id <= 0 || id >= ItemDB.ItemsCount())
                return $"Item {id} not found!";

            Item item = ItemDB.GetByID(id);

            if (!item.IsValid)
                return $"Item {id} not found!";

            // Same rule as the original implementation: items sold in the shop must be bought.
            if (Shop.ContainsItem(id))
                return "This item must be bought!";

            WorldSession world = p.world;
            double posX = p.Data.PosX;
            double posY = p.Data.PosY;

            if (posX <= 0 || posY <= 0 || posX >= world.GetSizeX() || posY >= world.GetSizeY())
            {
                posX = world.SpawnPointX;
                posY = world.SpawnPointY;
            }

            world.Drop(id, 999, posX, posY);

            return $"Given 999 {item.name}  (ID {id}).";
        }

        // ------------------------------------------------------------------ /find

        private string HandleFind(Player p, PlayerCommandContext context)
        {
            if (context.ArgumentCount < 1)
                return "Usage: /find (ITEM NAME)";

            string query = context.ArgumentText;

            if (query.Length < 2)
                return "Please enter an item name with more than 2 characters!";

            Item[] items;

            try
            {
                items = ItemDB.FindByAllWords(query, MaxFindResults + 1);
            }
            catch (Exception ex)
            {
                Util.LogError("/find failed to query the item database: " + ex.Message);
                return "The item database is not available right now.";
            }

            if (items == null || items.Length == 0)
                return $"No item containing '{query}' was found.";

            StringBuilder sb = new StringBuilder();
            sb.Append("Found items:");

            int shown = 0;

            foreach (Item item in items)
            {
                if (shown >= MaxFindResults)
                    break;

                sb.Append("\nItem Name: ");
                sb.Append(item.name);
                sb.Append("   ID: ");
                sb.Append(item.ID.ToString(CultureInfo.InvariantCulture));

                shown++;
            }

            if (items.Length > MaxFindResults)
                sb.Append("\n... and more results, please refine your search.");

            return sb.ToString();
        }

        // ------------------------------------------------------------------ /register

        private string HandleRegister(Player p, PlayerCommandContext context)
        {
            if (p == null)
                return string.Empty;

            if (context.ArgumentCount < 2)
                return "Usage: /register (NAME) (PASS)";

            string name = context.GetArg(0);
            string pass = context.GetArg(1);

            if (!PlayerNameValidator.IsValidName(name, out string nameError))
                return nameError;

            if (!PlayerNameValidator.IsValidPassword(pass, out string passError))
                return passError;

            if (!p.IsUnregistered())
                return "You are registered already!";

            var sql = server.GetSQL();

            if (sql == null || !sql.IsOpen)
                return "Registration is not available right now, please try again later.";

            try
            {
                SqliteCommand exists = sql.Make("SELECT ID FROM players WHERE Name=@Name COLLATE NOCASE LIMIT 1");

                if (exists == null)
                    return "Registration is not available right now, please try again later.";

                exists.Parameters.AddWithValue("@Name", name);

                object existing = sql.Scalar(exists);

                if (existing != null && existing != DBNull.Value)
                    return "An account with this name already exists.";

                SqliteCommand update = sql.Make("UPDATE players SET Name=@Name, Pass=@Pass WHERE ID=@ID");

                if (update == null)
                    return "Registration is not available right now, please try again later.";

                update.Parameters.AddWithValue("@Name", name);
                update.Parameters.AddWithValue("@Pass", pass);
                update.Parameters.AddWithValue("@ID", (long)p.Data.UserID);

                if (sql.PreparedQuery(update) <= 0)
                    return "Couldn't register right now, try again!";

                p.Data.Name = name;
                p.Save();

                Util.Log($"Player {p.Data.UserID} registered the username '{name}'.");

                // The client has to reload its player data to show the new name; this is the
                // same mechanism the original server used for renames.
                context.ResyncAfterReply = true;

                return $"Account '{name}' has been registered!";
            }
            catch (Exception ex)
            {
                Util.LogError("Registration failed: " + ex.Message);
                return "Couldn't register right now, try again!";
            }
        }

        // ------------------------------------------------------------------ /login

        private string HandleLogin(Player p, PlayerCommandContext context)
        {
            if (p == null)
                return string.Empty;

            if (context.ArgumentCount < 2)
                return "Usage: /login (NAME) (PASS)";

            string name = context.GetArg(0);
            string pass = context.GetArg(1);

            if (!PlayerNameValidator.IsValidName(name, out string nameError))
                return nameError;

            if (!PlayerNameValidator.IsValidPassword(pass, out string passError))
                return passError;

            if (!p.IsUnregistered())
                return "You are logged on already!";

            var sql = server.GetSQL();

            if (sql == null || !sql.IsOpen)
                return "Login is not available right now, please try again later.";

            uint currentID = p.Data.UserID;

            try
            {
                SqliteCommand find = sql.Make("SELECT ID FROM players WHERE Name=@Name COLLATE NOCASE AND Pass=@Pass LIMIT 1");

                if (find == null)
                    return "Login is not available right now, please try again later.";

                find.Parameters.AddWithValue("@Name", name);
                find.Parameters.AddWithValue("@Pass", pass);

                object found = sql.Scalar(find);

                if (found == null || found == DBNull.Value)
                    return "Account does not exist or password is wrong!";

                uint targetID = (uint)Convert.ToInt64(found, CultureInfo.InvariantCulture);

                if (targetID == currentID)
                    return "You are logged on already!";

                if (server.GetOnlinePlayerByUserID(targetID) != null)
                    return "That account is already logged in.";

                bool moved = sql.RunInTransaction(transaction =>
                {
                    SqliteCommand link = sql.Make("UPDATE players SET CognitoID=@CognitoID, Token=@Token WHERE ID=@ID", transaction);

                    if (link == null)
                        return false;

                    link.Parameters.AddWithValue("@CognitoID", p.Data.CognitoID ?? string.Empty);
                    link.Parameters.AddWithValue("@Token", p.Data.Token ?? string.Empty);
                    link.Parameters.AddWithValue("@ID", (long)targetID);

                    if (sql.PreparedQuery(link) <= 0)
                        return false;

                    SqliteCommand delete = sql.Make("DELETE FROM players WHERE ID=@ID", transaction);

                    if (delete == null)
                        return false;

                    delete.Parameters.AddWithValue("@ID", (long)currentID);
                    return sql.PreparedQuery(delete) > 0;
                }, out string transactionError);

                if (!moved)
                {
                    Util.LogError("Account login failed and was rolled back: " + transactionError);
                    return "Couldn't login right now, try again!";
                }

                // The temporary guest row is gone; never write that deleted row again (e.g. on
                // disconnect). The session is removed from the cache by the caller *after* the
                // reply was flushed - removing it here would silently drop the "Logged in as"
                // message, because queued packets are only flushed from the cache tick.
                p.suppressSave = true;
                p.removeFromCacheAfterReply = true;

                Util.Log($"Account merge succeeded: temporary account {currentID} is now account {targetID}.");

                context.ResyncAfterReply = true;

                return $"Logged in as '{name}'! Reconnecting...";
            }
            catch (Exception ex)
            {
                Util.LogError("Login failed: " + ex.Message);
                return "Couldn't login right now, try again!";
            }
        }

        // ------------------------------------------------------------------ /gm

        private string HandleGlobalMessage(Player p, PlayerCommandContext context)
        {
            if (p == null)
                return string.Empty;

            if (context.ArgumentCount < 1 || context.ArgumentText.Length == 0)
                return "Usage: /gm (message to broadcast)";

            string message = context.ArgumentText;

            if (message.Length > 256)
                return "Your message is too long (maximum 256 characters).";

            if (p.Data.Gems < GlobalMessageCost)
                return $"Not enough gems to send a Global Message to everybody! (You need {GlobalMessageCost} at least).";

            if (IsOnCooldown(p, "gm", GlobalMessageCooldownMs))
                return "Please wait a moment before sending another global message.";

            string worldName = GetWorldName(p);

            // Gems are only taken when the broadcast is really queued.
            p.RemoveGems(GlobalMessageCost);

            BSONObject gObj = new BSONObject(MsgLabels.Ident.BroadcastGlobalMessage);
            gObj[MsgLabels.ChatMessageBinary] = Util.CreateChatMessage(
                $"<color=#00FFFF>Broadcast from {p.Data.Name}",
                worldName,
                worldName,
                1,
                message);

            server.Broadcast(ref gObj);
            MarkCooldown(p, "gm");

            Util.Log($"Global message from '{p.Data.Name}' ({p.Data.UserID}): {message}");

            return "Sent message to everybody.";
        }

        // ------------------------------------------------------------------ /spin

        private string HandleSpin(Player p, PlayerCommandContext context)
        {
            if (p == null)
                return string.Empty;

            if (p.world == null)
                return "You must be in a world to spin the wheel.";

            if (IsOnCooldown(p, "spin", SpinCooldownMs))
                return "The wheel is still spinning, please wait a moment.";

            // Server side roll, exactly the original range: 0..35.
            int spin = Util.rand.Next(0, SpinNumbers);

            BSONObject gObj = new BSONObject(MsgLabels.Ident.BroadcastGlobalMessage);
            gObj[MsgLabels.ChatMessageBinary] = Util.CreateChatMessage(
                $"<color=#00FAFA>{p.Data.Name}",
                p.world.WorldName,
                p.world.WorldName,
                1,
                $"Spun the wheel and got {spin}");

            p.world.Broadcast(ref gObj);
            MarkCooldown(p, "spin");

            return "Everybody saw you SPIN!";
        }

        // ------------------------------------------------------------------ /pay

        private string HandlePay(Player p, PlayerCommandContext context)
        {
            if (p == null)
                return string.Empty;

            if (context.ArgumentCount < 2)
                return "Usage: /pay (NAME) (GEMS)";

            string targetName = context.GetArg(0);
            string amountText = context.GetArg(1);

            if (!IsDigitsOnly(amountText))
                return "The amount has to be a positive number.";

            if (!int.TryParse(amountText, NumberStyles.None, CultureInfo.InvariantCulture, out int amount))
                return "The amount is too big.";

            if (amount < MinimumTransfer || amount > MaximumTransfer)
                return $"Can only send gems between {MinimumTransfer} and {MaximumTransfer}!";

            Player target = server.GetOnlinePlayerByName(targetName);

            if (target == null)
                return $">> {targetName} is offline.";

            if (ReferenceEquals(target, p) || target.Data.UserID == p.Data.UserID)
                return "Cannot transfer gems to yourself, duh!";

            if (IsOnCooldown(p, "pay", TransferCooldownMs))
                return "Please wait a moment before sending gems again.";

            // Serialize the whole transfer: two simultaneous transfers can never spend the
            // same gems twice.
            lock (server.transferLock)
            {
                if (!p.IsOnline())
                    return "You are not online anymore.";

                if (!target.IsOnline())
                    return $">> {targetName} went offline.";

                if (p.Data.Gems < amount)
                    return "Not enough gems to transfer.";

                p.RemoveGems(amount);
                target.AddGems(amount);

                MarkCooldown(p, "pay");

                p.Save();
                target.Save();

                Util.Log($"Transferred {amount} gems from {p.Data.UserID} to {target.Data.UserID}.");
            }

            return $"Transferred {amount} Gems to Account {target.Data.Name}!";
        }

        // ------------------------------------------------------------------ /clearinv

        private string HandleClearInventory(Player p, PlayerCommandContext context)
        {
            if (p == null)
                return string.Empty;

            if (p.Data.Inventory == null)
                return "Your inventory is empty already.";

            int removed = p.Data.Inventory.UsedSlots;

            p.Data.Inventory.ClearItems();
            p.Save();

            Util.Log($"Cleared the inventory of player {p.Data.UserID} ({removed} stack(s)).");

            // The client only refreshes its inventory on login; the original server used the
            // "DR" packet to force that refresh and so do we (sent after the chat reply).
            context.ResyncAfterReply = true;

            return "Cleared inventory!";
        }

        // ------------------------------------------------------------------ /seed

        private string HandleSeed(Player p, PlayerCommandContext context)
        {
            // There is no verifiable implementation of a "/seed" chat command in this
            // repository, in the "example" reference dumps or in the v103 protocol tables
            // (seeds are planted through the seed packet/item flow, not through chat).
            // Instead of faking a success message the command says what it is.
            return "/seed is not implemented in this build: plants are placed through the normal seed item flow.";
        }

        private static bool IsDigitsOnly(string value)
        {
            if (string.IsNullOrEmpty(value))
                return false;

            foreach (char c in value)
            {
                if (c < '0' || c > '9')
                    return false;
            }

            return true;
        }

        // ------------------------------------------------------------------ legacy entry points

        /// <summary>Parses and dispatches a chat line (see <see cref="PlayerCommandRegistry.Execute(Player, string, out bool)"/>).</summary>
        public string Execute(Player player, string message, out bool resyncAfterReply)
        {
            return Registry.Execute(player, message, out resyncAfterReply);
        }

        public string Execute(Player player, string message)
        {
            return Registry.Execute(player, message);
        }

        /// <summary>
        /// Wraps the historical "string[] tokens" API (tokens[0] = "/command") around the
        /// registry, so older call sites keep working.
        /// </summary>
        public string ExecuteTokens(Player p, string[] tokens)
        {
            if (tokens == null || tokens.Length == 0)
                return string.Empty;

            PlayerCommandContext context = FromTokens(tokens);

            if (!Registry.TryGet(context.CommandName, out PlayerCommand command))
                return "Unknown command. Type /help for a list of commands.";

            try
            {
                string legacyResult = command.Handler(p, context) ?? string.Empty;

                if (context.ResyncAfterReply && p != null)
                    p.ForceResync();

                return legacyResult;
            }
            catch (Exception ex)
            {
                Util.LogError($"Command '/{context.CommandName}' failed: {ex.Message}");
                return "That command could not be executed right now.";
            }
        }

        public static PlayerCommandContext FromTokens(string[] tokens)
        {
            List<string> normalized = new List<string>();

            if (tokens != null)
            {
                foreach (string token in tokens)
                {
                    if (!string.IsNullOrWhiteSpace(token))
                        normalized.Add(token.Trim());
                }
            }

            string name = normalized.Count > 0 ? normalized[0].TrimStart('/').ToLowerInvariant() : string.Empty;
            string[] args = normalized.Count > 1 ? normalized.Skip(1).ToArray() : Array.Empty<string>();

            return new PlayerCommandContext
            {
                RawMessage = string.Join(" ", normalized),
                CommandName = name,
                Args = args,
                ArgumentText = string.Join(" ", args)
            };
        }

        public string HandleCommandGlobalMessage(Player p, string[] tokens) => ExecuteTokens(p, tokens);

        public string HandleCommandPay(Player p, string[] tokens) => ExecuteTokens(p, tokens);

        public string HandleCommandRegister(Player p, string[] tokens) => ExecuteTokens(p, tokens);

        public string HandleCommandLogin(Player p, string[] tokens) => ExecuteTokens(p, tokens);

        public string HandleCommandClearInventory(Player p) => ExecuteTokens(p, new string[] { "/clearinv" });
    }
}
