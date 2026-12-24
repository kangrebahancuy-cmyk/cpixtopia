using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson.Serialization;
using PixelWorldsServer.DataAccess;
using PixelWorldsServer.DataAccess.Models;
using PixelWorldsServer.Protocol;
using PixelWorldsServer.Protocol.Packet.Response;
using PixelWorldsServer.Protocol.Utils;
using PixelWorldsServer.Server;
using PixelWorldsServer.Server.Event;
using PixelWorldsServer.Server.Network;
using PixelWorldsServer.Server.Players;
using PixelWorldsServer.Server.Worlds;

namespace PixelWorldsServer2.Tests
{
    /// <summary>
    /// Starts the real v103 server (ServerHostedService + TcpServer + EventManager) in an
    /// isolated temporary directory on a free port. Everything the tests do goes through the real
    /// TCP stack with the real BSON framing, the real event pipeline and the real JSON storage.
    /// </summary>
    internal sealed class ServerHarness : IDisposable
    {
        private static readonly object initLock = new object();
        private static bool initialized;

        public int Port;
        public string Root;
        public string SaveDataPath;
        public Database Database;
        public WorldManager WorldManager;
        public PlayerManager PlayerManager;

        private ServerHostedService service;
        private TcpServer tcpServer;

        public static string FindRepoRoot()
        {
            string dir = AppContext.BaseDirectory;

            for (int i = 0; i < 12 && !string.IsNullOrEmpty(dir); i++)
            {
                if (Directory.Exists(Path.Combine(dir, "PixelWorldsServer2")))
                    return dir;

                DirectoryInfo parent = Directory.GetParent(dir);
                dir = parent == null ? null : parent.FullName;
            }

            throw new InvalidOperationException("Could not locate the repository root (PixelWorldsServer2 folder not found).");
        }

        /// <summary>Creates a temporary working directory with the runtime Data folder.</summary>
        public static string CreateRoot()
        {
            string repoRoot = FindRepoRoot();
            string source = Path.Combine(repoRoot, "PixelWorldsServer2", "Data");

            if (!Directory.Exists(source))
                throw new InvalidOperationException("The server Data folder is missing: " + source);

            string root = Path.Combine(Path.GetTempPath(), "pwps-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);

            CopyDirectory(source, Path.Combine(root, "Data"));
            File.WriteAllText(Path.Combine(root, "config.txt"), "port = 10001\n");

            return root;
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);

            foreach (string file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);

            foreach (string dir in Directory.GetDirectories(source))
                CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }

        private static int FindFreePort()
        {
            TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();

            try
            {
                return ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            finally
            {
                probe.Stop();
            }
        }

        private static void InitOnce()
        {
            lock (initLock)
            {
                if (initialized)
                    return;

                BsonSerializer.RegisterSerializationProvider(new WorldItemDataSerializationProvider());
                BsonSerializer.RegisterSerializationProvider(new GetWorldResponseSerializationProvider());

                if (!ConfigData.Init())
                    throw new InvalidOperationException("ConfigData.Init() failed (Data/blocks-config.csv).");

                initialized = true;
            }
        }

        public static ServerHarness Start(string existingRoot = null)
        {
            string root = string.IsNullOrEmpty(existingRoot) ? CreateRoot() : existingRoot;

            Directory.SetCurrentDirectory(root);
            InitOnce();

            ServerHarness harness = new ServerHarness();
            harness.Root = root;
            harness.SaveDataPath = Path.Combine(root, "SaveData");

            IOptions<DatabaseSettings> settings = Options.Create(new DatabaseSettings { DataPath = harness.SaveDataPath });

            harness.Database = new Database(NullLogger<Database>.Instance, settings);
            harness.WorldManager = new WorldManager(NullLogger<WorldManager>.Instance, harness.Database);
            harness.PlayerManager = new PlayerManager(harness.Database);

            EventHandler eventHandler = new EventHandler(harness.Database, harness.WorldManager);
            EventManager eventManager = new EventManager(NullLogger<EventManager>.Instance, eventHandler);

            harness.Port = FindFreePort();
            ServerRuntime.Port = harness.Port;

            harness.tcpServer = new TcpServer(NullLogger<TcpServer>.Instance, eventManager, harness.Database, harness.PlayerManager);
            harness.service = new ServerHostedService(
                harness.tcpServer,
                harness.WorldManager,
                eventManager,
                harness.PlayerManager,
                NullLogger<ServerHostedService>.Instance,
                new TestLifetime());

            harness.service.StartAsync(CancellationToken.None).GetAwaiter().GetResult();

            return harness;
        }

        /// <summary>Stops the server and keeps the data on disk (used by the restart test).</summary>
        public void Stop()
        {
            if (service != null)
            {
                try
                {
                    service.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                }

                service = null;
            }

            if (tcpServer != null)
            {
                try
                {
                    tcpServer.Stop();
                }
                catch (Exception)
                {
                }

                tcpServer = null;
            }
        }

        public void Dispose()
        {
            Stop();
        }

        private sealed class TestLifetime : IHostApplicationLifetime
        {
            public CancellationToken ApplicationStarted => CancellationToken.None;

            public CancellationToken ApplicationStopping => CancellationToken.None;

            public CancellationToken ApplicationStopped => CancellationToken.None;

            public void StopApplication()
            {
            }
        }
    }
}
