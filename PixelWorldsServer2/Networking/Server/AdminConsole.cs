using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Data.Sqlite;
using PixelWorldsServer2.DataManagement;

namespace PixelWorldsServer2.Networking.Server
{
    /// <summary>
    /// Server console ("Admin Console >") with the full command set.
    ///
    /// The console itself existed before, but it was driven from inside the logger loop with
    /// "Console.KeyAvailable + Console.ReadLine()". KeyAvailable is false while a line is
    /// being typed on a redirected/piped stdin (and ReadLine blocks the logger thread), so in
    /// practice the console never reacted. It now has its own background reader thread, works
    /// for interactive consoles and for piped input, validates every argument and never lets
    /// a broken command take the server down.
    ///
    /// Commands: help, list, getinfo, givegems, setgems, setrank, save, worlds, stop.
    /// </summary>
    public sealed class AdminConsole : IDisposable
    {
        private const string Prompt = "Admin Console > ";

        private readonly PWServer server;

        private Thread readerThread = null;
        private volatile bool running = false;

        public AdminConsole(PWServer server)
        {
            this.server = server;
        }

        public void Start()
        {
            if (running)
                return;

            running = true;
            readerThread = new Thread(ReadLoop)
            {
                IsBackground = true,
                Name = "PWPS-AdminConsole"
            };
            readerThread.Start();
        }

        public void Stop()
        {
            running = false;
        }

        public void Dispose()
        {
            Stop();
        }

        private void ReadLoop()
        {
            bool inputRedirected = false;

            try
            {
                inputRedirected = Console.IsInputRedirected;
            }
            catch (Exception)
            {
            }

            while (running)
            {
                string line;

                try
                {
                    if (!inputRedirected)
                        PrintPrompt();

                    line = Console.ReadLine();
                }
                catch (Exception)
                {
                    break;
                }

                if (line == null)
                {
                    if (inputRedirected)
                    {
                        // stdin reached EOF (piped script finished): stop reading, keep serving.
                        Util.Log("Admin console input closed (EOF), continuing without console input.");
                        break;
                    }

                    Thread.Sleep(100);
                    continue;
                }

                try
                {
                    Execute(line);
                }
                catch (Exception ex)
                {
                    Util.LogError("Admin console command failed: " + ex.Message);
                }
            }

            running = false;
        }

        private static void PrintPrompt()
        {
            try
            {
                if (!Console.IsOutputRedirected)
                {
                    Console.Write(Prompt);
                    Console.Out.Flush();
                }
            }
            catch (Exception)
            {
            }
        }

        // ------------------------------------------------------------------ parsing / dispatch

        public void Execute(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;

            string trimmed = line.Trim();

            Util.Log("Admin Console > '" + trimmed + "'");

            string[] parts = trimmed.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

            Execute(parts);
        }

        public void Execute(string[] parts)
        {
            if (parts == null || parts.Length == 0)
                return;

            string command = parts[0].Trim().TrimStart('/').ToLowerInvariant();

            try
            {
                switch (command)
                {
                    case "help":
                    case "?":
                        CommandHelp();
                        break;

                    case "list":
                        CommandList();
                        break;

                    case "getinfo":
                        CommandGetInfo(parts);
                        break;

                    case "givegems":
                        CommandGiveGems(parts);
                        break;

                    case "setgems":
                        CommandSetGems(parts);
                        break;

                    case "setrank":
                    case "setvip":
                    case "setmod":
                    case "setadmin":
                        CommandSetRank(command, parts);
                        break;

                    case "save":
                        CommandSave();
                        break;

                    case "worlds":
                        CommandWorlds();
                        break;

                    case "stop":
                    case "exit":
                    case "quit":
                        CommandStop();
                        break;

                    default:
                        Util.Log($"Unknown command '{parts[0]}'. Type 'help' for a list of commands.");
                        break;
                }
            }
            catch (Exception ex)
            {
                Util.LogError($"Console command '{command}' failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ------------------------------------------------------------------ commands

        private void CommandHelp()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("Commands:");
            sb.AppendLine("  help                             - show this list");
            sb.AppendLine("  list                             - list all players that are online");
            sb.AppendLine("  getinfo <name|id>                - show database info of a player");
            sb.AppendLine("  givegems <name|id> <amount>      - add gems (negative amount removes gems)");
            sb.AppendLine("  setgems <name|id> <amount>       - set the gem amount to an absolute value");
            sb.AppendLine("  setrank <name|id> <rank>         - rank: player, influencer/vip, moderator/mod, admin");
            sb.AppendLine("  save                             - save all players and worlds now");
            sb.AppendLine("  worlds                           - list the currently loaded worlds");
            sb.AppendLine("  stop                             - save everything and shut the server down");
            Util.Log(sb.ToString());
        }

        private void CommandList()
        {
            List<Player> online = server.GetAllCachedPlayers().Where(p => p.IsOnline()).ToList();

            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"Players online: {online.Count}");

            foreach (Player p in online)
            {
                string rank = p.pSettings == null ? "PLAYER" : p.pSettings.GetHighestRank().ToString();

                sb.AppendLine($"  ID {p.Data.UserID,-6} {p.Data.Name,-24} world: {p.GetWorldName(),-16} gems: {p.Data.Gems,-10} rank: {rank} ip: {p.Data.LastIP}");
            }

            int cached = server.GetAllCachedPlayers().Count;

            if (cached > online.Count)
                sb.AppendLine($"({cached - online.Count} offline session(s) still cached in memory)");

            Util.Log(sb.ToString());
        }

        private void CommandGetInfo(string[] parts)
        {
            if (parts.Length < 2)
            {
                Util.Log("Usage: getinfo <name|id>");
                return;
            }

            string who = parts[1];
            long startedAt = Util.GetMs();

            Player player;

            try
            {
                player = LoadPlayerRecord(who);
            }
            catch (Exception ex)
            {
                Util.LogError("getinfo failed: " + ex.Message);
                return;
            }

            if (player == null)
            {
                Util.Log($"No record found for '{who}'.");
                return;
            }

            server.TryGetCachedPlayer(player.Data.UserID, out Player cached);

            if (cached != null)
                player = cached;

            string state = player.IsOnline()
                ? $"yes (world: {player.GetWorldName()})"
                : "no";

            string registered = player.IsUnregistered() ? "no (Subject_ account)" : "yes";

            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"UserID: {player.Data.UserID}");
            sb.AppendLine($"Name: {player.Data.Name}");
            sb.AppendLine($"Gems: {player.Data.Gems}");
            sb.AppendLine($"ByteCoins: {player.Data.Coins}");
            sb.AppendLine($"Rank: {(player.pSettings == null ? Ranks.PLAYER.ToString() : player.pSettings.GetHighestRank().ToString())}");
            sb.AppendLine($"Registered: {registered}");
            sb.AppendLine($"IP: {player.Data.LastIP}");
            sb.AppendLine($"Online: {state}");
            sb.AppendLine($"Inventory stacks: {(player.Data.Inventory == null ? 0 : player.Data.Inventory.UsedSlots)}");
            sb.AppendLine($"Search took {Util.GetMs() - startedAt} ms.");

            Util.Log(sb.ToString());
        }

        private void CommandGiveGems(string[] parts)
        {
            if (parts.Length < 3)
            {
                Util.Log("Usage: givegems <name|id> <amount>");
                return;
            }

            if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int amount) || amount == 0)
            {
                Util.Log("Invalid amount: the amount has to be a non zero number.");
                return;
            }

            Player player = ResolveOnlinePlayer(parts[1]);

            if (player == null)
            {
                Util.Log($"'{parts[1]}' is not online. Use 'list' for online players or 'getinfo <name>' for their user ID.");
                return;
            }

            if (amount > 0)
            {
                player.AddGems(amount);
                Util.Log($"Gave {amount} gems to '{player.Data.Name}' (ID {player.Data.UserID}). New balance: {player.Data.Gems}.");
            }
            else
            {
                player.RemoveGems(-amount);
                Util.Log($"Removed {-amount} gems from '{player.Data.Name}' (ID {player.Data.UserID}). New balance: {player.Data.Gems}.");
            }

            player.Save();
        }

        private void CommandSetGems(string[] parts)
        {
            if (parts.Length < 3)
            {
                Util.Log("Usage: setgems <name|id> <amount>");
                return;
            }

            if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int amount) || amount < 0)
            {
                Util.Log("Invalid amount: the amount has to be a positive number.");
                return;
            }

            Player player = ResolveOnlinePlayer(parts[1]);

            if (player == null)
            {
                Util.Log($"'{parts[1]}' is not online. Use 'list' for online players or 'getinfo <name>' for their user ID.");
                return;
            }

            player.SetGems(amount);
            player.Save();

            Util.Log($"Set the gems of '{player.Data.Name}' (ID {player.Data.UserID}) to {player.Data.Gems}.");
        }

        private void CommandSetRank(string command, string[] parts)
        {
            Ranks rank;
            string who;

            if (command == "setvip")
            {
                rank = Ranks.INFLUENCER;
                who = parts.Length > 1 ? parts[1] : string.Empty;
            }
            else if (command == "setmod")
            {
                rank = Ranks.MODERATOR;
                who = parts.Length > 1 ? parts[1] : string.Empty;
            }
            else if (command == "setadmin")
            {
                rank = Ranks.ADMIN;
                who = parts.Length > 1 ? parts[1] : string.Empty;
            }
            else
            {
                if (parts.Length < 3)
                {
                    Util.Log("Usage: setrank <name|id> <player|influencer|moderator|admin>");
                    return;
                }

                who = parts[1];

                if (!TryParseRank(parts[2], out rank))
                {
                    Util.Log($"Unknown rank '{parts[2]}'. Use: player, influencer (vip), moderator (mod) or admin.");
                    return;
                }
            }

            if (string.IsNullOrEmpty(who))
            {
                Util.Log("Usage: setrank <name|id> <player|influencer|moderator|admin>");
                return;
            }

            Player player = ResolveOnlinePlayer(who);

            if (player == null)
            {
                Util.Log($"'{who}' is not online. Use 'getinfo <name>' to grab the user ID of a player.");
                return;
            }

            if (player.pSettings == null)
                player.pSettings = new PlayerSettings();

            // Set the rank absolutely: previous rank bits are cleared first.
            player.pSettings.Unset(PlayerSettings.Bit.SET_VIP);
            player.pSettings.Unset(PlayerSettings.Bit.SET_MOD);
            player.pSettings.Unset(PlayerSettings.Bit.SET_ADMIN);
            player.pSettings.Unset(PlayerSettings.Bit.SET_INFLUENCER);

            switch (rank)
            {
                case Ranks.ADMIN:
                    player.pSettings.Set(PlayerSettings.Bit.SET_ADMIN);
                    break;

                case Ranks.MODERATOR:
                    player.pSettings.Set(PlayerSettings.Bit.SET_MOD);
                    break;

                case Ranks.INFLUENCER:
                    player.pSettings.Set(PlayerSettings.Bit.SET_VIP);
                    break;

                default:
                    break;
            }

            player.Save();

            Util.Log($"Rank of '{player.Data.Name}' (ID {player.Data.UserID}) set to {player.pSettings.GetHighestRank()}. Requesting the client to reconnect...");

            // The client only shows a changed rank after reloading its player data.
            player.ForceResync();
        }

        private void CommandSave()
        {
            server.SaveAll("console");
        }

        private void CommandWorlds()
        {
            var worlds = server.GetWorldManager().GetWorlds();

            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"Loaded worlds: {worlds.Count}");

            foreach (var world in worlds)
            {
                sb.AppendLine($"  {world.WorldName,-20} players: {world.Players.Count,-4} owner: {world.OwnerID,-8} size: {world.GetSizeX()}x{world.GetSizeY()}");
            }

            Util.Log(sb.ToString());
        }

        private void CommandStop()
        {
            Util.Log("Shutdown requested from the admin console...");
            server.SaveAll("console stop");

            // Finish the shutdown on a background thread so this console command returns
            // immediately and the console thread is never part of the shutdown chain.
            server.RequestShutdown("console stop", 0);
        }

        // ------------------------------------------------------------------ helpers

        private Player ResolveOnlinePlayer(string token)
        {
            if (string.IsNullOrEmpty(token))
                return null;

            if (uint.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint userID))
            {
                Player byID = server.GetOnlinePlayerByUserID(userID);

                if (byID != null)
                    return byID;
            }

            return server.GetOnlinePlayerByName(token);
        }

        /// <summary>Loads a player record (online or offline) from the database.</summary>
        private Player LoadPlayerRecord(string token)
        {
            var sql = server.GetSQL();

            if (sql == null || !sql.IsOpen)
            {
                Util.LogError("The database is not open.");
                return null;
            }

            SqliteCommand cmd;

            if (uint.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint userID))
            {
                cmd = sql.Make("SELECT * FROM players WHERE ID=@ID");
                cmd.Parameters.AddWithValue("@ID", (long)userID);
            }
            else
            {
                cmd = sql.Make("SELECT * FROM players WHERE Name=@Name COLLATE NOCASE");
                cmd.Parameters.AddWithValue("@Name", token);
            }

            if (cmd == null)
                return null;

            using (SqliteDataReader reader = sql.PreparedFetchQuery(cmd))
            {
                if (reader == null || !reader.Read())
                    return null;

                Player player = new Player(reader);
                player.SetServer(server);
                return player;
            }
        }

        private static bool TryParseRank(string value, out Ranks rank)
        {
            rank = Ranks.PLAYER;

            switch ((value ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "player":
                case "none":
                case "user":
                    rank = Ranks.PLAYER;
                    return true;

                case "vip":
                case "influencer":
                    rank = Ranks.INFLUENCER;
                    return true;

                case "mod":
                case "moderator":
                    rank = Ranks.MODERATOR;
                    return true;

                case "admin":
                case "administrator":
                    rank = Ranks.ADMIN;
                    return true;

                default:
                    return false;
            }
        }
    }
}
