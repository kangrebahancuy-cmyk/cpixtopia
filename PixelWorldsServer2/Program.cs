using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using PixelWorldsServer2.Database;
using PixelWorldsServer2.DataManagement;
using PixelWorldsServer2.Networking.Server;

namespace PixelWorldsServer2
{
    /// <summary>
    /// Entry point.
    ///
    /// Startup rules kept from the original server (and hardened):
    ///  * config.txt is read from the working directory, created on first run,
    ///  * default port is 10001, "port" in config.txt and "--port" on the command line override it,
    ///  * the server can be started from the repository root (items.txt/player.dat next to the
    ///    sources) or from a build output folder (assets are copied there by the csproj),
    ///  * a port that is already in use produces a clear message and exit code 1 (the process
    ///    never pretends to be running),
    ///  * Ctrl+C / SIGTERM perform the ordered shutdown (listener -> events -> players ->
    ///    save -> database -> exit) and the process exits with 0 only when the shutdown
    ///    completed.
    /// </summary>
    internal static class Program
    {
        /// <summary>
        /// Fingerprint of this build. It only lists behaviour that exists in the current sources,
        /// so a log that does not show this exact line was produced by an older checkout - which
        /// is the single most common reason for "the fix did not change anything".
        /// </summary>
        private const string BuildFeatures =
            "Build features: client-login-registry-fix, empty-batch-ok, no-pre-login-ping, ping-throttle, --game-version, --login-replay, --no-ping, --pd-full, world-size-settings-type, reference-world-packet, silent-ignored-requests, --trace, --no-client-identity";
        private const string Version = "0.1.7";

        private static int Main(string[] args)
        {
            int exitCode = 0;

            try
            {
                StartupOptions options = StartupOptions.Parse(args);

                if (options.ShowHelp)
                {
                    PrintUsage();
                    return 0;
                }

                Util.Verbose = options.Trace;

                Util.StartLogger();

                Util.Log("Pixel Worlds Server by playingo (C) 2021");
                Util.Log($"Build for .NET 10 / Pixel Worlds v103 (server {Version})");
                Util.Log(BuildFeatures);

                string root = ResolveWorkingRoot(options.RootDirectory);

                if (root == null)
                    return 1;

                Util.Log($"Working directory: {Directory.GetCurrentDirectory()}");
                Util.Log("Checking config...");

                ServerConfig config = ServerConfig.LoadOrCreate("config.txt");

                int port = options.Port ?? config.Port;

                if (port <= 0 || port > 65535)
                {
                    Util.LogError($"Port {port} is not a valid TCP port (1-65535).");
                    return 1;
                }

                config.Port = port;

                if (options.PingIntervalMs.HasValue)
                {
                    config.PingIntervalMs = options.PingIntervalMs.Value < 0 ? 0 : options.PingIntervalMs.Value;
                    Util.Log($"Ping interval override: {(config.PingIntervalMs > 0 ? config.PingIntervalMs + "ms" : "disabled")} (command line).");
                }

                if (options.ReplayLogon)
                {
                    config.ReplayLogonReply = true;
                    Util.LogWarning("--login-replay is ON: GPd is answered with the captured packet from player.dat. Diagnostic only.");
                }

                if (options.FullPlayerData)
                {
                    config.FullPlayerData = true;
                    Util.LogWarning("--pd-full is ON: GPd answers with the full database backed player data document.");
                }

                if (options.GameVersion.HasValue)
                {
                    config.GameVersion = options.GameVersion.Value;
                    Util.Log($"Game version override: {config.GameVersion} (command line).");
                }
                Util.Log($"Server port: {port}{(options.Port.HasValue ? " (command line override)" : string.Empty)}");

                if (Util.Verbose)
                    Util.Log("Packet tracing is ON (--trace): every packet in/out is written to the console and log.txt.");
                Util.Log($"Beta Msg: {config.EnableBetaMessage}");
                Util.Log("Configuration:\n" + config.Describe());

                if (!ValidateAssets())
                    return 1;

                Util.Log("Checking SQLite db...");
                Util.Log("Item database is being loaded...");

                if (!ItemDB.Initialize("items.txt"))
                {
                    Util.LogError("The item database could not be initialised - aborting startup.");
                    return 1;
                }

                Util.Log("ItemDB initialized!");

                // "Critical login error..." of the v103 PC client: its cached Cognito identity is
                // empty, so it fails before it ever sends GPd. Seeding a local identity fixes it.
                if (options.SkipClientIdentityFix)
                    Util.Log("Client login fix disabled (--no-client-identity).");
                else
                    ClientLoginCompatibility.EnsureLocalClientIdentity();

                if (!Directory.Exists("maps"))
                    Directory.CreateDirectory("maps");

                using (PWServer server = new PWServer(port, config))
                {
                    Util.staticServer = server;
                    RegisterShutdownHooks(server);

                    Util.Log("Starting Pixel Worlds Server...");

                    if (!server.Start(out string startError))
                    {
                        Util.LogError("ERROR! Could not start Pixel Worlds Server: " + startError);
                        Util.LogError("Exit code 1.");

                        CleanupLogger();
                        return 1;
                    }

                    Util.Log($"Pixel Worlds Server ({Version}) has been started. Hosting now at port {server.Port}!");

                    Util.Log("Initializing Shop...");
                    Shop.Init();
                    Util.Log($"Shop OK! ({Shop.offers.Count} offers)");

                    if (config.EnableDiscordBot)
                    {
                        Util.Log("Initializing Discord bot...");
                        DiscordBot.Init(config.DiscordToken);
                    }

                    server.Admin.Start();

                    Util.Log($"Server is ready. {server.Config.MaxPlayers} max players, protocol version {server.Version}.");
                    Util.Log("Type 'help' in the console to see the admin commands.");

                    server.WaitForShutdown();

                    exitCode = server.ExitCode;
                }
            }
            catch (Exception ex)
            {
                Util.LogError("FATAL: " + ex.GetType().Name + ": " + ex.Message);
                Util.LogError(ex.StackTrace ?? string.Empty);
                exitCode = 1;
            }
            finally
            {
                try
                {
                    DiscordBot.ShutdownAsync().GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                }

                CleanupLogger();
            }

            return exitCode;
        }

        private static void CleanupLogger()
        {
            try
            {
                Util.StopLogger();
            }
            catch (Exception)
            {
            }
        }

        private static void RegisterShutdownHooks(PWServer server)
        {
            AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
            {
                Util.LogError("Unhandled exception: " + (e.ExceptionObject as Exception)?.Message);
            };

            TaskScheduler.UnobservedTaskException += (sender, e) =>
            {
                Util.LogError("Unobserved task exception: " + e.Exception?.GetBaseException().Message);
                e.SetObserved();
            };

            Console.CancelKeyPress += (sender, e) =>
            {
                e.Cancel = true; // do not let the runtime kill us before the data is saved

                Util.Log("Ctrl+C received, shutting down...");

                try
                {
                    server.ShutdownAsync("Ctrl+C").GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Util.LogError("Shutdown after Ctrl+C failed: " + ex.Message);
                }
            };

            TryRegisterPosixSignal(server);
        }

        private static void TryRegisterPosixSignal(PWServer server)
        {
            try
            {
                PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
                {
                    context.Cancel = true;

                    Util.Log("SIGTERM received, shutting down...");

                    try
                    {
                        server.ShutdownAsync("SIGTERM").GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        Util.LogError("Shutdown after SIGTERM failed: " + ex.Message);
                    }
                });
            }
            catch (Exception ex)
            {
                Util.LogWarning("Could not register SIGTERM handler (not supported on this platform?): " + ex.Message);
            }
        }

        /// <summary>
        /// Resolves the directory that contains config.txt / items.txt / player.dat.
        /// The current directory wins (starts from the repository root), the build output
        /// directory is used as a fallback (starts from a published build).
        /// </summary>
        private static string ResolveWorkingRoot(string requestedRoot)
        {
            if (!string.IsNullOrEmpty(requestedRoot))
            {
                try
                {
                    string full = Path.GetFullPath(requestedRoot);

                    if (!Directory.Exists(full))
                    {
                        Util.LogError($"The directory '{full}' does not exist.");

                        CleanupLogger();
                        return null;
                    }

                    Directory.SetCurrentDirectory(full);
                    return full;
                }
                catch (Exception ex)
                {
                    Util.LogError($"Could not switch to the requested directory '{requestedRoot}': {ex.Message}");

                    CleanupLogger();
                    return null;
                }
            }

            try
            {
                string current = Directory.GetCurrentDirectory();

                if (HasGameAssets(current))
                    return current;

                string baseDirectory = AppContext.BaseDirectory;

                if (HasGameAssets(baseDirectory))
                {
                    Util.Log($"Game assets found in the build output folder, switching to '{baseDirectory}'.");
                    Directory.SetCurrentDirectory(baseDirectory);
                    return baseDirectory;
                }

                return current;
            }
            catch (Exception ex)
            {
                Util.LogError("Could not determine the working directory: " + ex.Message);
                return null;
            }
        }

        private static bool HasGameAssets(string directory)
        {
            if (string.IsNullOrEmpty(directory))
                return false;

            try
            {
                return File.Exists(Path.Combine(directory, "items.txt")) ||
                       File.Exists(Path.Combine(directory, "config.txt"));
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool ValidateAssets()
        {
            bool ok = true;

            if (!File.Exists("items.txt"))
            {
                Util.LogError("'items.txt' is missing. Copy it next to the server executable (or into the repository root).");
                ok = false;
            }

            if (!File.Exists("player.dat"))
            {
                Util.LogError("'player.dat' is missing. Copy it next to the server executable (or into the repository root).");
                ok = false;
            }

            return ok;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("PixelWorldsServer2 - Pixel Worlds v103 compatible server");
            Console.WriteLine();
            Console.WriteLine("Usage: PixelWorldsServer2 [options]");
            Console.WriteLine();
            Console.WriteLine("  --port <port>    Override the port from config.txt (default 10001)");
            Console.WriteLine("  --root <dir>     Directory that contains config.txt, items.txt, player.dat");
            Console.WriteLine("  --trace          Log every packet in and out (use this when a client misbehaves)");
            Console.WriteLine("  --game-version <n>  Protocol version answered to VChk (default: gameversion in config.txt)");
            Console.WriteLine("  --ping-interval-ms <n>  Minimum time between two 'p' keep-alives per client (default 1000)");
            Console.WriteLine("  --no-ping        Never send 'p' keep-alives (same as --ping-interval-ms 0)");
            Console.WriteLine("  --login-replay   Diagnostic: answer GPd with the captured reply from player.dat");
            Console.WriteLine("  --pd-full        Send the database backed player data (inventory, coins, gems, FTUE)");
            Console.WriteLine("                   instead of the minimal capture compatible document (default)");
            Console.WriteLine("  --no-client-identity");
            Console.WriteLine("                   Do not touch the Pixel Worlds client registry (see docs/SETUP-WINDOWS.md 8.2)");
            Console.WriteLine("  --help           Show this help");
            Console.WriteLine();
            Console.WriteLine("The server is controlled through the admin console (type 'help'):");
            Console.WriteLine("  list, getinfo, givegems, setgems, setrank, save, worlds, stop");
        }

        /// <summary>Command line options of the server.</summary>
        private sealed class StartupOptions
        {
            public int? Port;
            public string RootDirectory;
            public bool ShowHelp;
            public bool Trace;
            public bool SkipClientIdentityFix;
            public int? GameVersion;
            public int? PingIntervalMs;
            public bool FullPlayerData;
            public bool ReplayLogon;

            public static StartupOptions Parse(string[] args)
            {
                StartupOptions options = new StartupOptions();

                if (args == null)
                    return options;

                bool skipValue = false;

                for (int i = 0; i < args.Length; i++)
                {
                    string arg = args[i] ?? string.Empty;
                    string lower = arg.ToLowerInvariant();

                    if (skipValue)
                    {
                        // Belongs to the option handled in the previous iteration.
                        skipValue = false;
                        continue;
                    }

                    switch (lower)
                    {
                        case "--help":
                        case "-h":
                        case "/?":
                            options.ShowHelp = true;
                            break;

                        case "--port":
                        case "-p":
                            if (i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int port))
                            {
                                options.Port = port;
                                i++;
                            }
                            else
                            {
                                Util.LogWarning("--port needs a numeric value, ignoring it.");
                            }
                            break;

                        case "--trace":
                        case "--verbose":
                        case "-t":
                            options.Trace = true;
                            break;

                        case "--no-client-identity":
                            options.SkipClientIdentityFix = true;
                            break;

                        case "--ping-interval-ms":
                            if (i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pingInterval))
                            {
                                options.PingIntervalMs = pingInterval;
                                i++;
                            }
                            else
                            {
                                Util.LogWarning("--ping-interval-ms needs a numeric value, ignoring it.");
                            }
                            break;

                        case "--no-ping":
                            options.PingIntervalMs = 0;
                            break;

                        case "--login-replay":
                            options.ReplayLogon = true;
                            break;

                        case "--pd-full":
                            options.FullPlayerData = true;
                            break;

                        case "--game-version":
                        case "--version":
                            if (i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int gameVersion))
                            {
                                options.GameVersion = gameVersion;
                                i++;
                            }
                            else
                            {
                                Util.LogWarning("--game-version needs a numeric value, ignoring it.");
                            }
                            break;

                        case "--root":
                            if (i + 1 < args.Length)
                            {
                                options.RootDirectory = args[i + 1];
                                i++;
                            }
                            else
                            {
                                Util.LogWarning("--root needs a directory, ignoring it.");
                            }
                            break;

                        default:
                            if (arg.StartsWith("-", StringComparison.Ordinal) || arg.StartsWith("/", StringComparison.Ordinal))
                            {
                                // An unknown option must never turn into the port: the old parser
                                // happily read "run.bat --game-version 92" as "port 92" and started
                                // the server on the wrong port.
                                Util.LogWarning($"Unknown option '{arg}' (ignored). Use --help for the options.");

                                skipValue = i + 1 < args.Length &&
                                            !args[i + 1].StartsWith("-", StringComparison.Ordinal) &&
                                            !args[i + 1].StartsWith("/", StringComparison.Ordinal);
                            }
                            else if (int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int numericPort))
                            {
                                // Backwards compatible: "PixelWorldsServer2 10002" also worked.
                                options.Port = numericPort;
                            }
                            else if (!string.IsNullOrEmpty(arg))
                            {
                                Util.LogWarning($"Unknown argument '{arg}' (ignored). Use --help for the options.");
                            }
                            break;
                    }
                }

                return options;
            }
        }
    }
}
