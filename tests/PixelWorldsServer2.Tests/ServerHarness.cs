using System;
using System.IO;
using PixelWorldsServer2.Database;
using PixelWorldsServer2.DataManagement;
using PixelWorldsServer2.Networking.Server;

namespace PixelWorldsServer2.Tests
{
    /// <summary>
    /// Starts a real <see cref="PWServer"/> in an isolated temporary directory (own
    /// pixelworlds.db, maps folder, copy of items.txt/player.dat) on an ephemeral port.
    /// Everything the integration tests do goes through the real TCP stack, the real BSON
    /// framing and the real database.
    /// </summary>
    internal sealed class ServerHarness : IDisposable
    {
        public PWServer Server;
        public int Port;
        public string Root;

        public static string FindRepoRoot()
        {
            string dir = AppContext.BaseDirectory;

            for (int i = 0; i < 12 && !string.IsNullOrEmpty(dir); i++)
            {
                if (File.Exists(Path.Combine(dir, "items.txt")) && File.Exists(Path.Combine(dir, "player.dat")))
                    return dir;

                DirectoryInfo parent = Directory.GetParent(dir);
                dir = parent == null ? null : parent.FullName;
            }

            throw new InvalidOperationException("Could not locate the repository root (items.txt / player.dat not found).");
        }

        public static string CreateRoot()
        {
            string repoRoot = FindRepoRoot();
            string root = Path.Combine(Path.GetTempPath(), "pwps-test-" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "maps"));

            File.Copy(Path.Combine(repoRoot, "items.txt"), Path.Combine(root, "items.txt"), true);
            File.Copy(Path.Combine(repoRoot, "player.dat"), Path.Combine(root, "player.dat"), true);
            File.WriteAllText(Path.Combine(root, "config.txt"), ServerConfig.CreateDefaultFileText());

            return root;
        }

        public static ServerHarness Start(string existingRoot = null, bool fullPlayerData = true)
        {
            string root = string.IsNullOrEmpty(existingRoot) ? CreateRoot() : existingRoot;

            Directory.SetCurrentDirectory(root);

            if (!ItemDB.Initialize("items.txt"))
                throw new InvalidOperationException("The item database could not be initialised.");

            Shop.Init();
            Util.StartLogger();

            ServerConfig config = new ServerConfig();
            config.Port = 0; // ephemeral port
            config.AutoSaveIntervalSeconds = 0;
            config.GameVersion = ServerConfig.DefaultProtocolVersion;
            config.EnableDiscordBot = false;
            config.MaxQueuedEventsPerPlayer = 256;

            // Most tests cover the database backed player data document (inventory, gems, ...).
            // The shipped default is the minimal capture compatible reply (see --pd-full).
            config.FullPlayerData = fullPlayerData;

            PWServer server = new PWServer(0, config);

            if (!server.Start(out string error))
                throw new InvalidOperationException("The server did not start: " + error);

            Util.staticServer = server;

            ServerHarness harness = new ServerHarness();
            harness.Server = server;
            harness.Port = server.Port;
            harness.Root = root;

            return harness;
        }

        public void Dispose()
        {
            try
            {
                if (Server != null)
                    Server.ShutdownAsync("test finished").GetAwaiter().GetResult();
            }
            catch (Exception)
            {
            }

            try
            {
                Server?.Dispose();
            }
            catch (Exception)
            {
            }
        }
    }
}
