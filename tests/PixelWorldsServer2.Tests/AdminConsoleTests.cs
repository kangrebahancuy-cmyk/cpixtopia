using System;
using System.IO;
using Microsoft.Data.Sqlite;
using System.Collections.Generic;
using System.Threading;
using PixelWorldsServer2.DataManagement;
using PixelWorldsServer2.Networking.Server;

namespace PixelWorldsServer2.Tests
{
    /// <summary>Tests for the server console (admin console) commands.</summary>
    internal static class AdminConsoleTests
    {
        public static void Register(List<TestCase> tests)
        {
            tests.Add(new TestCase("console/help, list, worlds and getinfo run without errors", ConsoleReadOnlyCommands));
            tests.Add(new TestCase("console/givegems and setgems change and save gems", ConsoleGemCommands));
            tests.Add(new TestCase("console/setrank sets the rank", ConsoleSetRank));
            tests.Add(new TestCase("console/save persists players and worlds", ConsoleSave));
            tests.Add(new TestCase("console/invalid arguments are reported, not thrown", ConsoleInvalidArguments));
            tests.Add(new TestCase("console/stop shuts the server down cleanly", ConsoleStop));
        }

        private static TestClient LoginClient(ServerHarness harness)
        {
            TestClient client = new TestClient(harness.Port);
            client.VersionCheck();
            client.Login();
            client.JoinWorld("TUTORIAL2");
            client.LoadWorld("TUTORIAL2");

            return client;
        }

        private static void ConsoleReadOnlyCommands()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = LoginClient(harness))
            {
                harness.Server.Admin.Execute("help");
                harness.Server.Admin.Execute("?");
                harness.Server.Admin.Execute("list");
                harness.Server.Admin.Execute("worlds");
                harness.Server.Admin.Execute("getinfo " + client.Name);
                harness.Server.Admin.Execute("getinfo " + client.UserID);
                harness.Server.Admin.Execute("getinfo doesNotExist");

                Check.True(harness.Server.GetPlayersIngameCount() >= 1, "the player is still online after the read only commands");
                Check.True(harness.Server.GetWorldManager().GetWorlds().Count >= 1, "the world is still loaded");
            }
        }

        private static void ConsoleGemCommands()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = LoginClient(harness))
            {
                Player player = harness.Server.GetOnlinePlayerByName(client.Name);
                Check.NotNull(player, "the player is online");

                harness.Server.Admin.Execute($"givegems {client.Name} 250");
                Check.Equal(250, player.Data.Gems, "givegems added the gems");

                harness.Server.Admin.Execute($"givegems {client.UserID} -50");
                Check.Equal(200, player.Data.Gems, "a negative amount removes gems");

                harness.Server.Admin.Execute($"setgems {client.Name} 1234");
                Check.Equal(1234, player.Data.Gems, "setgems sets an absolute value");

                harness.Server.SaveAll("test");
                Check.Equal(1234L, Db.Long(harness.Server, "SELECT Gems FROM players WHERE ID=@ID", ("@ID", (long)client.UserID)), "the gems are stored in the database");

                harness.Server.Admin.Execute($"setgems {client.Name} 0");
                Check.Equal(0, player.Data.Gems, "setgems can reset to zero");
            }
        }

        private static void ConsoleSetRank()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = LoginClient(harness))
            {
                Player player = harness.Server.GetOnlinePlayerByName(client.Name);
                Check.NotNull(player, "the player is online");

                harness.Server.Admin.Execute($"setrank {client.Name} admin");
                Check.Equal(Ranks.ADMIN, player.pSettings.GetHighestRank(), "the player is an admin now");

                harness.Server.Admin.Execute($"setrank {client.UserID} moderator");
                Check.Equal(Ranks.MODERATOR, player.pSettings.GetHighestRank(), "the rank can be downgraded");

                harness.Server.Admin.Execute($"setrank {client.Name} influencer");
                Check.Equal(Ranks.INFLUENCER, player.pSettings.GetHighestRank(), "the influencer rank works");

                harness.Server.Admin.Execute($"setrank {client.Name} player");
                Check.Equal(Ranks.PLAYER, player.pSettings.GetHighestRank(), "the rank can be removed");

                harness.Server.SaveAll("test");
                long settings = Db.Long(harness.Server, "SELECT Settings FROM players WHERE ID=@ID", ("@ID", (long)client.UserID));
                Check.Equal(0L, settings, "the player rank is persisted");
            }
        }

        private static void ConsoleSave()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = LoginClient(harness))
            {
                Player player = harness.Server.GetOnlinePlayerByName(client.Name);
                Check.NotNull(player, "the player is online");

                harness.Server.Admin.Execute($"givegems {player.Data.Name} 99");
                harness.Server.Admin.Execute("save");

                Check.Equal(99L, Db.Long(harness.Server, "SELECT Gems FROM players WHERE ID=@ID", ("@ID", (long)player.Data.UserID)), "save writes the gems");

                harness.Server.Admin.Execute("worlds");
            }
        }

        private static void ConsoleInvalidArguments()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = LoginClient(harness))
            {
                harness.Server.Admin.Execute("givegems");
                harness.Server.Admin.Execute("givegems " + client.Name);
                harness.Server.Admin.Execute("givegems " + client.Name + " abc");
                harness.Server.Admin.Execute("givegems unknownplayer 100");
                harness.Server.Admin.Execute("setgems " + client.Name + " -5");
                harness.Server.Admin.Execute("setgems " + client.Name + " 12x");
                harness.Server.Admin.Execute("setrank " + client.Name);
                harness.Server.Admin.Execute("setrank " + client.Name + " superuser");
                harness.Server.Admin.Execute("getinfo");
                harness.Server.Admin.Execute("thiscommanddoesnotexist");
                harness.Server.Admin.Execute(string.Empty);

                Player player = harness.Server.GetOnlinePlayerByName(client.Name);
                Check.NotNull(player, "the player is still online");
                Check.Equal(0, player.Data.Gems, "invalid admin commands never change data");
                Check.True(!harness.Server.IsShuttingDown, "invalid commands never shut the server down");
            }
        }


        /// <summary>Reads the gem amount straight from pixelworlds.db (used after a shutdown).</summary>
        private static long ReadGemsFromDatabaseFile(string root, long userID)
        {
            string path = Path.Combine(root, "pixelworlds.db");

            using (SqliteConnection connection = new SqliteConnection("Data Source=" + path))
            {
                connection.Open();

                using (SqliteCommand command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT Gems FROM players WHERE ID=@ID";
                    command.Parameters.AddWithValue("@ID", userID);

                    object value = command.ExecuteScalar();

                    if (value == null || value == DBNull.Value)
                        return -1;

                    return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
                }
            }
        }

        private static void ConsoleStop()
        {
            ServerHarness harness = ServerHarness.Start();
            TestClient client = LoginClient(harness);

            try
            {
                Player player = harness.Server.GetOnlinePlayerByName(client.Name);
                Check.NotNull(player, "the player is online");

                harness.Server.Admin.Execute($"givegems {client.Name} 500");

                long userID = (long)player.Data.UserID;

                harness.Server.Admin.Execute("stop");

                Check.True(harness.Server.WaitForShutdown(10000), "the shutdown has to finish");

                // The server closed its SQLite connection, so read the file with a fresh one:
                // that is exactly what a restart would see.
                Check.Equal(500L, ReadGemsFromDatabaseFile(harness.Root, userID), "the data was saved before the server stopped");
            }
            finally
            {
                client.Dispose();
                harness.Dispose();
            }
        }
    }
}
