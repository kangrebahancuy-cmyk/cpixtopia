using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PixelWorldsServer.DataAccess;
using PixelWorldsServer.DataAccess.Models;
using PixelWorldsServer.Protocol.Constants;
using PixelWorldsServer.Server.Players;
using PixelWorldsServer.Server.Worlds;

namespace PixelWorldsServer.Server.Admin
{
    public class AdminConsole
    {
        private readonly ILogger<AdminConsole> m_Logger;
        private readonly PlayerManager m_PlayerManager;
        private readonly Database m_Database;
        private readonly WorldManager m_WorldManager;
        private readonly IHostApplicationLifetime m_Lifetime;

        public AdminConsole(
            ILogger<AdminConsole> logger,
            PlayerManager playerManager,
            Database database,
            WorldManager worldManager,
            IHostApplicationLifetime lifetime)
        {
            m_Logger = logger;
            m_PlayerManager = playerManager;
            m_Database = database;
            m_WorldManager = worldManager;
            m_Lifetime = lifetime;
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            m_Logger.LogInformation("Admin console ready. Type 'help' for available commands.");
            WritePrompt();

            while (!cancellationToken.IsCancellationRequested)
            {
                string? line = await ReadConsoleLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                line = line.Trim();
                if (line.Length > 0)
                {
                    try
                    {
                        await ExecuteAsync(line, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        m_Logger.LogError(ex, "Console command failed: {0}", ex.Message);
                    }
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                WritePrompt();
            }
        }

        private async Task<string?> ReadConsoleLineAsync(CancellationToken cancellationToken)
        {
            // Console.ReadLine cannot be cancelled directly. WaitAsync lets the console
            // loop exit when the host is stopping; the abandoned read is still fully
            // observed by ObserveReadTaskAsync so no exception is left unobserved.
            var readTask = Task.Run(Console.ReadLine);
            try
            {
                return await readTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _ = ObserveReadTaskAsync(readTask);
                return null;
            }
        }

        private async Task ObserveReadTaskAsync(Task<string?> readTask)
        {
            try
            {
                await readTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                m_Logger.LogError(ex, "Failed to read from console input.");
            }
        }

        private static void WritePrompt()
        {
            if (!Console.IsInputRedirected && !Console.IsOutputRedirected)
            {
                Console.Write("Admin Console > ");
            }
        }

        public async Task ExecuteAsync(string input, CancellationToken cancellationToken)
        {
            string[] args = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (args.Length == 0)
            {
                return;
            }

            switch (args[0].ToLowerInvariant())
            {
                case "help":
                case "?":
                    PrintHelp();
                    break;

                case "stop":
                case "shutdown":
                    m_Logger.LogInformation("Shutdown requested from admin console...");
                    m_Lifetime.StopApplication();
                    break;

                case "list":
                case "players":
                    ListOnlinePlayers();
                    break;

                case "worlds":
                    ListWorlds();
                    break;

                case "getinfo":
                    if (args.Length < 2)
                    {
                        m_Logger.LogWarning("Usage: getinfo <playerName|playerId>");
                        break;
                    }
                    await ShowPlayerInfoAsync(args[1]).ConfigureAwait(false);
                    break;

                case "givegems":
                case "addgems":
                    if (args.Length < 3)
                    {
                        m_Logger.LogWarning("Usage: givegems <playerName|playerId> <amount>");
                        break;
                    }
                    await ChangeGemsAsync(args[1], args[2]).ConfigureAwait(false);
                    break;

                case "setgems":
                    if (args.Length < 3)
                    {
                        m_Logger.LogWarning("Usage: setgems <playerName|playerId> <amount>");
                        break;
                    }
                    await SetGemsAsync(args[1], args[2]).ConfigureAwait(false);
                    break;

                case "setrank":
                    if (args.Length < 3)
                    {
                        m_Logger.LogWarning("Usage: setrank <playerName|playerId> <none|moderator|admin|influencer>");
                        break;
                    }
                    await SetRankAsync(args[1], args[2]).ConfigureAwait(false);
                    break;

                case "setadmin":
                    await SetRankByNameAsync(args, AdminStatus.Admin).ConfigureAwait(false);
                    break;

                case "setmod":
                    await SetRankByNameAsync(args, AdminStatus.Moderator).ConfigureAwait(false);
                    break;

                case "setvip":
                    await SetRankByNameAsync(args, AdminStatus.Influencer).ConfigureAwait(false);
                    break;

                case "save":
                    await SaveAllAsync().ConfigureAwait(false);
                    break;

                default:
                    m_Logger.LogWarning("Unknown console command '{0}'. Type 'help' for a list of commands.", args[0]);
                    break;
            }
        }

        private void PrintHelp()
        {
            m_Logger.LogInformation(
                "Admin Console commands:\n" +
                "  help / ?                         Show this help\n" +
                "  list / players                   List online players\n" +
                "  worlds                           List loaded worlds\n" +
                "  getinfo <name|id>                Show player details\n" +
                "  givegems <name|id> <amount>      Add/remove gems (negative removes)\n" +
                "  setgems <name|id> <amount>       Set gems to an exact amount\n" +
                "  setadmin <name|id>               Set AdminStatus to Admin\n" +
                "  setmod <name|id>                 Set AdminStatus to Moderator\n" +
                "  setvip <name|id>                 Set AdminStatus to Influencer\n" +
                "  setrank <name|id> <rank>         Set rank: none, moderator, admin, influencer\n" +
                "  save                             Save all online players and worlds\n" +
                "  stop / shutdown                  Save and stop the server");
        }

        private void ListOnlinePlayers()
        {
            var players = m_PlayerManager.OnlinePlayers;
            if (players.Count == 0)
            {
                m_Logger.LogInformation("No online players.");
                return;
            }

            m_Logger.LogInformation("Online players ({0}):", players.Count);
            foreach (var player in players)
            {
                m_Logger.LogInformation(
                    "  {0} | {1} | Gems: {2} | Rank: {3} | World: {4} | IP: {5}",
                    player.Id,
                    player.Name,
                    player.Gems,
                    player.AdminStatus,
                    player.World?.Name ?? "[WORLD MENU]",
                    player.IP);
            }
        }

        private void ListWorlds()
        {
            var worlds = m_WorldManager.GetWorlds();
            if (worlds.Count == 0)
            {
                m_Logger.LogInformation("No loaded worlds.");
                return;
            }

            m_Logger.LogInformation("Loaded worlds ({0}):", worlds.Count);
            foreach (var world in worlds)
            {
                m_Logger.LogInformation(
                    "  {0} | Players: {1} | Size: {2}x{3} | Layout: {4}",
                    world.Name,
                    world.Players.Count,
                    world.Size.X,
                    world.Size.Y,
                    world.LayoutType);
            }
        }

        private async Task ShowPlayerInfoAsync(string query)
        {
            var online = m_PlayerManager.FindPlayer(query);
            if (online is not null)
            {
                m_Logger.LogInformation(
                    "UserID: {0} | Name: {1} | Gems: {2} | ByteCoins: {3} | XP: {4} | Level: {5} | Slots: {6} | Rank: {7} | Tutorial: {8} | World: {9} | IP: {10}",
                    online.Id,
                    online.Name,
                    online.Gems,
                    online.ByteCoins,
                    online.XP,
                    online.Level,
                    online.Slots,
                    online.AdminStatus,
                    online.TutorialState,
                    online.World?.Name ?? "[WORLD MENU]",
                    online.IP);
                return;
            }

            PlayerModel? offline = null;
            if (query.Length == 24)
            {
                offline = await m_Database.GetPlayerByIdAsync(query).ConfigureAwait(false);
            }

            offline ??= await m_Database.GetPlayerByNameAsync(query).ConfigureAwait(false);
            if (offline is null)
            {
                m_Logger.LogWarning("Player '{0}' was not found.", query);
                return;
            }

            m_Logger.LogInformation(
                "UserID: {0} | Name: {1} | Gems: {2} | ByteCoins: {3} | XP: {4} | Level: {5} | Slots: {6} | Rank: {7} | Tutorial: {8} | Status: offline",
                offline.Id,
                offline.Name,
                offline.Gems,
                offline.ByteCoins,
                offline.XP,
                offline.Level,
                offline.Slots,
                offline.AdminStatus,
                offline.TutorialState);
        }

        private async Task ChangeGemsAsync(string query, string amountText)
        {
            if (!int.TryParse(amountText, out int amount))
            {
                m_Logger.LogWarning("Invalid gem amount '{0}'.", amountText);
                return;
            }

            var player = RequireOnlinePlayer(query);
            if (player is null)
            {
                return;
            }

            int newAmount = Math.Max(0, player.Gems + amount);
            int actualChange = newAmount - player.Gems;
            player.Gems = newAmount;
            await SavePlayerAsync(player).ConfigureAwait(false);
            m_Logger.LogInformation(
                "Player '{0}' gems changed by {1} (now {2}).",
                player.Name,
                actualChange,
                player.Gems);
        }

        private async Task SetGemsAsync(string query, string amountText)
        {
            if (!int.TryParse(amountText, out int amount) || amount < 0)
            {
                m_Logger.LogWarning("Invalid gem amount '{0}'.", amountText);
                return;
            }

            var player = RequireOnlinePlayer(query);
            if (player is null)
            {
                return;
            }

            player.Gems = amount;
            await SavePlayerAsync(player).ConfigureAwait(false);
            m_Logger.LogInformation("Player '{0}' gems set to {1}.", player.Name, player.Gems);
        }

        private async Task SetRankByNameAsync(string[] args, AdminStatus rank)
        {
            if (args.Length < 2)
            {
                m_Logger.LogWarning("Usage: {0} <playerName|playerId>", args[0]);
                return;
            }

            await SetRankAsync(args[1], rank.ToString()).ConfigureAwait(false);
        }

        private async Task SetRankAsync(string query, string rankText)
        {
            if (!Enum.TryParse<AdminStatus>(rankText, true, out var rank))
            {
                m_Logger.LogWarning("Invalid rank '{0}'. Use: none, moderator, admin, influencer.", rankText);
                return;
            }

            var player = RequireOnlinePlayer(query);
            if (player is null)
            {
                return;
            }

            player.AdminStatus = rank;
            await SavePlayerAsync(player).ConfigureAwait(false);
            m_Logger.LogInformation("Player '{0}' rank set to {1}.", player.Name, rank);
        }

        private Player? RequireOnlinePlayer(string query)
        {
            var player = m_PlayerManager.FindPlayer(query);
            if (player is null)
            {
                m_Logger.LogWarning("Online player '{0}' was not found.", query);
            }

            return player;
        }

        private async Task SavePlayerAsync(Player player)
        {
            await m_Database.SavePlayerAsync(PlayerModel.CreateCopy(player)).ConfigureAwait(false);
        }

        private async Task SaveAllAsync()
        {
            await m_PlayerManager.SaveAllPlayersAsync().ConfigureAwait(false);
            await m_WorldManager.SaveAllWorldsAsync().ConfigureAwait(false);
            m_Logger.LogInformation("All online players and worlds have been saved.");
        }
    }
}
