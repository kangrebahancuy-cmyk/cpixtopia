using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson.Serialization;
using PixelWorldsServer.DataAccess;
using PixelWorldsServer.DataAccess.Models;
using PixelWorldsServer.Protocol.Packet.Response;
using PixelWorldsServer.Protocol.Utils;
using PixelWorldsServer.Server;
using PixelWorldsServer.Server.Admin;
using PixelWorldsServer.Server.Event;
using PixelWorldsServer.Server.Network;
using PixelWorldsServer.Server.Players;
using PixelWorldsServer.Server.Worlds;
using GameDatabase = PixelWorldsServer.DataAccess.Database;
using EventHandler = PixelWorldsServer.Server.Event.EventHandler;

namespace PixelWorldsServer2
{
    class Program
    {
        private const int DefaultPort = 10001;

        private static bool Init(ILogger logger)
        {
            BsonSerializer.RegisterSerializationProvider(new WorldItemDataSerializationProvider());
            BsonSerializer.RegisterSerializationProvider(new GetWorldResponseSerializationProvider());

            logger.LogInformation("Loading blocks config...");

            var start = DateTime.Now;
            if (!ConfigData.Init())
            {
                logger.LogError("Failed to load blocks config!");
                return false;
            }

            logger.LogInformation("Blocks config successfully loaded in {0} milliseconds", (DateTime.Now - start).TotalMilliseconds);
            return true;
        }

        private static void EnsureWorkingDirectory()
        {
            // Support launching from the repository root (dotnet run) as well as from the build output.
            if (!File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "Data", "blocks-config.csv")))
            {
                string baseDir = AppContext.BaseDirectory;
                if (File.Exists(Path.Combine(baseDir, "Data", "blocks-config.csv")))
                {
                    Directory.SetCurrentDirectory(baseDir);
                }
            }
        }

        private static int ReadConfiguredPort(ILogger logger, string? configPath)
        {
            if (string.IsNullOrEmpty(configPath))
            {
                return DefaultPort;
            }

            try
            {
                string conf = File.ReadAllText(configPath);
                if (string.IsNullOrWhiteSpace(conf))
                {
                    return DefaultPort;
                }

                var scanner = new Util.TextScanner(conf);
                int port = scanner.GetValueFromKey<int>("port");
                if (port < 1 || port > 65535)
                {
                    logger.LogWarning("Invalid port {0} in config.txt; using default port {1}.", port, DefaultPort);
                    return DefaultPort;
                }

                logger.LogInformation("Using port {0} from config.txt.", port);
                return port;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to read port from config.txt ({0}); using default port {1}.", ex.Message, DefaultPort);
                return DefaultPort;
            }
        }

        private static string? ResolveConfigFile(string originalDirectory)
        {
            var candidates = new[]
            {
                Path.Combine(originalDirectory, "config.txt"),
                Path.Combine(Directory.GetCurrentDirectory(), "config.txt"),
                Path.Combine(AppContext.BaseDirectory, "config.txt")
            };

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        private static async System.Threading.Tasks.Task<int> Main(string[] args)
        {
            string originalDirectory = Directory.GetCurrentDirectory();
            EnsureWorkingDirectory();

            using var host = Host.CreateDefaultBuilder(args)
                .ConfigureServices((hostContext, services) =>
                {
                    services
                        .AddLogging(logger =>
                        {
                            logger.ClearProviders();
                            logger.SetMinimumLevel(LogLevel.Debug);
                            logger.AddLog4Net("log4net.config");
                        })
                        .Configure<DatabaseSettings>(hostContext.Configuration.GetSection("Database"))
                        .AddSingleton<GameDatabase>()
                        .AddSingleton<TcpServer>()
                        .AddSingleton<EventManager>()
                        .AddSingleton<EventHandler>()
                        .AddSingleton<PlayerManager>()
                        .AddSingleton<WorldManager>()
                        .AddSingleton<AdminConsole>()
                        .AddHostedService<ServerHostedService>()
                        .AddHostedService<AdminConsoleService>();
                })
                .Build();

            var logger = host.Services.GetService<ILogger<ServerHostedService>>()!;

            // The client identity is intentionally NOT seeded here. Writing the local Cognito
            // identity into the client registry logs the game into one fixed account (that is the
            // "auto login" of the reference build) and it also means the server edits the user's
            // registry. If the client cannot log in because its cached identity is empty, run
            // scripts\fix-client-login.bat once (see docs/SETUP-WINDOWS.md 8.2).
            ServerRuntime.Port = ReadConfiguredPort(logger, ResolveConfigFile(originalDirectory));

            logger.LogInformation("Pixel Worlds Server v0.0.1 (protocol v103)");
            logger.LogInformation("Server listening on port {0}", ServerRuntime.Port);

            if (!Init(logger))
            {
                return 1;
            }

            try
            {
                await host.RunAsync().ConfigureAwait(false);
                return 0;
            }
            catch (Exception ex)
            {
                logger.LogCritical("Server failed to start or terminated with a fatal error: {0}", ex.Message);
                logger.LogDebug(ex, "Startup/termination failure details");
                return 1;
            }
        }
    }
}
