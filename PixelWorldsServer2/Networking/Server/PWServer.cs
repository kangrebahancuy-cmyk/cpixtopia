using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatherNet;
using Kernys.Bson;
using Microsoft.Data.Sqlite;
using PixelWorldsServer2.Database;
using PixelWorldsServer2.DataManagement;
using PixelWorldsServer2.World;

namespace PixelWorldsServer2.Networking.Server
{
    /// <summary>
    /// The game server: owns the listener, the player cache, the world manager, the event
    /// manager, the database and the admin console.
    ///
    /// Lifecycle (migration hardening):
    ///  * Start() reports *why* it failed instead of silently returning false; the caller can
    ///    exit with code 1,
    ///  * the game loop runs on its own supervised task (PeriodicTimer) instead of a
    ///    System.Timers.Timer raising events on a thread pool thread,
    ///  * shutdown is idempotent and ordered: stop accepting connections -> stop the game
    ///    loop -> drain event queues -> close players -> save players and worlds ->
    ///    checkpoint and close the database -> signal termination,
    ///  * every player is saved when he disconnects and periodically (autosave), so a crash
    ///    or a restart can no longer lose inventory/gem changes.
    /// </summary>
    public class PWServer : IDisposable
    {
        public bool wantsShutdown = false;
        public int Port;
        public Dictionary<uint, Player> players = new Dictionary<uint, Player>();
        public object locker = new object();

        /// <summary>Serializes gem transfers so two players can never spend the same gems.</summary>
        public readonly object transferLock = new object();

        private readonly ServerConfig config;
        private FeatherServer fServer = null;
        private MessageHandler msgHandler = null;
        private SQLiteManager sqlManager = null;
        private WorldManager worldManager = null;
        private AccountHelper accountHelper = null;
        private EventManager eventManager = null;
        private AdminConsole adminConsole = null;

        private Task tickTask = null;
        private CancellationTokenSource tickCts = null;

        private readonly TaskCompletionSource<bool> shutdownComplete =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        private int shutdownStarted = 0;
        private long lastAutosaveMs = 0;
        private long lastDiscordUpdateTime = 0;

        /// <summary>
        /// Protocol version announced to the client ("VChk"). Comes from "gameversion" in
        /// config.txt (default 103, the value the v103 reference server answers) and can be
        /// overridden with --game-version.
        /// </summary>
        public int Version = ServerConfig.DefaultProtocolVersion;

        public int ExitCode { get; private set; }

        public PWServer(int port, ServerConfig serverConfig = null)
        {
            Port = port;
            config = serverConfig ?? new ServerConfig();
            Version = config.GameVersion;

            fServer = new FeatherServer(Port);
            fServer.SetClientLimit(config.MaxPlayers);

            sqlManager = new SQLiteManager();
            msgHandler = new MessageHandler(this);
            worldManager = new WorldManager(this);
            accountHelper = new AccountHelper(this);
            eventManager = new EventManager(this, config.MaxQueuedEventsPerPlayer);
            adminConsole = new AdminConsole(this);

            fServer.ClientConnected += OnClientConnected;
            fServer.ClientDisconnected += OnClientDisconnected;
            fServer.PacketReceived += OnPacketReceived;
            fServer.Fault += OnNetworkFault;
        }

        /// <summary>Releases listener, event pumps and the database handle.</summary>
        public void Dispose()
        {
            try
            {
                if (!IsShuttingDown)
                    ShutdownAsync("dispose").GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Util.LogWarning("Dispose could not finish the shutdown: " + ex.Message);
            }

            try
            {
                eventManager?.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                adminConsole?.Dispose();
            }
            catch (Exception)
            {
            }
        }

        public ServerConfig Config => config;

        public EventManager Events => eventManager;

        public AdminConsole Admin => adminConsole;

        public FeatherServer GetServer() => fServer;

        public MessageHandler GetMessageHandler() => msgHandler;

        public WorldManager GetWorldManager() => worldManager;

        public AccountHelper GetAccountHelper() => accountHelper;

        public SQLiteManager GetSQL() => sqlManager;

        // ------------------------------------------------------------------ lifecycle

        public bool Start()
        {
            return Start(out _);
        }

        /// <summary>Starts the database, the listener and the game loop.</summary>
        public bool Start(out string error)
        {
            error = string.Empty;

            if (!sqlManager.Connect())
            {
                error = "Could not open the SQLite database (pixelworlds.db).";
                return false;
            }

            if (!sqlManager.EnsureSchema(out string schemaError))
            {
                error = schemaError;
                return false;
            }

            if (!fServer.Start(out error))
            {
                sqlManager.Close();
                return false;
            }

            Port = fServer.Port;

            tickCts = new CancellationTokenSource();
            tickTask = Task.Run(() => TickLoopAsync(tickCts.Token));
            lastAutosaveMs = Util.GetMs();

            return true;
        }

        /// <summary>Blocks until the server finished shutting down.</summary>
        public void WaitForShutdown()
        {
            shutdownComplete.Task.GetAwaiter().GetResult();
        }

        /// <summary>
        /// Blocking bounded wait for the shutdown. Returns false on timeout.
        /// Used by the console test runner and by callers that are not async.
        /// </summary>
        public bool WaitForShutdown(int timeoutMs)
        {
            return WaitForShutdownAsync(timeoutMs).GetAwaiter().GetResult();
        }

        /// <summary>Waits (bounded) for the shutdown to finish. Returns false on timeout.</summary>
        public async Task<bool> WaitForShutdownAsync(int timeoutMs)
        {
            Task completed = await Task.WhenAny(shutdownComplete.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
            return completed == shutdownComplete.Task && shutdownComplete.Task.Status == TaskStatus.RanToCompletion;
        }

        public bool IsShuttingDown => Volatile.Read(ref shutdownStarted) != 0;

        /// <summary>Requests an orderly shutdown (used by Ctrl+C, SIGTERM and the "stop" command).</summary>
        public void RequestShutdown(string reason, int exitCode = 0)
        {
            ExitCode = exitCode;

            Task.Run(async () =>
            {
                try
                {
                    await ShutdownAsync(reason).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Util.LogError("Shutdown failed: " + ex.Message);
                    wantsShutdown = true;
                    shutdownComplete.TrySetResult(true);
                }
            });
        }

        /// <summary>Compatibility wrapper: blocks until the shutdown is complete.</summary>
        public void Shutdown()
        {
            try
            {
                ShutdownAsync("manual shutdown").GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Util.LogError("Shutdown failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Ordered shutdown. Safe to call multiple times and from any thread.
        /// </summary>
        public async Task ShutdownAsync(string reason)
        {
            if (Interlocked.Exchange(ref shutdownStarted, 1) != 0)
            {
                await shutdownComplete.Task.ConfigureAwait(false);
                return;
            }

            Util.Log($"Server is shutting down ({reason})...");
            long startedAt = Util.GetMs();

            // 1) Stop accepting new connections (this also closes the live sockets).
            try
            {
                fServer?.Stop();
            }
            catch (Exception ex)
            {
                Util.LogWarning("Stopping the listener failed: " + ex.Message);
            }

            // 2) Stop the periodic game loop.
            try
            {
                tickCts?.Cancel();
            }
            catch (Exception)
            {
            }

            Task ticker = tickTask;
            tickTask = null;

            if (ticker != null)
            {
                try
                {
                    await Task.WhenAny(ticker, Task.Delay(3000)).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }

            // 3) Drain and stop the per-player event processing.
            try
            {
                if (eventManager != null)
                    await eventManager.StopAsync(5000).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Util.LogWarning("Stopping the event manager failed: " + ex.Message);
            }

            // 4) Persist players and worlds.
            SaveAll("shutdown");

            // 5) Release the world cache and close the database.
            try
            {
                lock (locker)
                {
                    worldManager?.Clear();
                }
            }
            catch (Exception)
            {
            }

            try
            {
                sqlManager?.Checkpoint();
                sqlManager?.Close();
            }
            catch (Exception ex)
            {
                Util.LogWarning("Closing the database failed: " + ex.Message);
            }

            try
            {
                eventManager?.Dispose();
            }
            catch (Exception)
            {
            }

            wantsShutdown = true;

            Util.Log($"Shutdown finished in {Util.GetMs() - startedAt} ms.");

            shutdownComplete.TrySetResult(true);
        }

        /// <summary>Saves every cached player and every loaded world.</summary>
        public void SaveAll(string reason = "manual save")
        {
            lock (locker)
            {
                Util.Log($"Saving all player and world data ({reason})...");

                try
                {
                    worldManager?.SaveAll();
                }
                catch (Exception ex)
                {
                    Util.LogError("Saving worlds failed: " + ex.Message);
                }

                int saved = 0;
                int failed = 0;

                foreach (Player player in players.Values.ToArray())
                {
                    try
                    {
                        if (player.Save(out string error))
                        {
                            saved++;
                        }
                        else
                        {
                            failed++;

                            if (!player.suppressSave && !string.IsNullOrEmpty(error))
                                Util.LogWarning($"Player {player.Data.UserID} could not be saved: {error}");
                        }
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        Util.LogError($"Saving player {player.Data.UserID} failed: {ex.Message}");
                    }
                }

                Util.Log($"Save finished ({saved} player(s) saved, {failed} skipped/failed).");
            }
        }

        /// <summary>Flushes players and worlds; used by the periodic autosave and the console.</summary>
        public void Autosave()
        {
            SaveAll("autosave");
            lastAutosaveMs = Util.GetMs();
        }

        // ------------------------------------------------------------------ player cache

        public bool TryGetCachedPlayer(uint userID, out Player player)
        {
            lock (locker)
            {
                return players.TryGetValue(userID, out player) && player != null;
            }
        }

        public void CachePlayer(Player player)
        {
            if (player == null)
                return;

            lock (locker)
            {
                players[player.Data.UserID] = player;
            }
        }

        public void RemovePlayerFromCache(uint userID)
        {
            lock (locker)
            {
                players.Remove(userID);
            }
        }

        // return null if non existent:
        public Player GetPlayerByUserID(uint userID)
        {
            lock (locker)
            {
                if (players.TryGetValue(userID, out Player cached) && cached != null)
                    return cached;

                SqliteCommand cmd = sqlManager.Make("SELECT * FROM players WHERE ID=@ID");

                if (cmd == null)
                    return null;

                cmd.Parameters.AddWithValue("@ID", (long)userID);

                using (SqliteDataReader reader = sqlManager.PreparedFetchQuery(cmd))
                {
                    if (reader != null && reader.Read())
                    {
                        Player player = new Player(reader);
                        player.SetServer(this);
                        players[player.Data.UserID] = player;
                        return player;
                    }
                }

                return null;
            }
        }

        public string GetNameFromUserID(uint userID)
        {
            var p = GetPlayerByUserID(userID);

            return p == null ? "DeletedUser" : p.Data.Name;
        }

        public Player GetOnlinePlayerByName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return null;

            string nameLower = name.ToLowerInvariant();

            lock (locker)
            {
                foreach (var p in players.Values)
                {
                    if (!p.IsOnline())
                        continue;

                    if (!string.IsNullOrEmpty(p.Data.Name) && p.Data.Name.ToLowerInvariant() == nameLower)
                        return p;
                }
            }

            return null;
        }

        public Player GetOnlinePlayerByUserID(uint userID)
        {
            lock (locker)
            {
                foreach (var p in players.Values)
                {
                    if (!p.IsOnline())
                        continue;

                    if (p.Data.UserID == userID)
                        return p;
                }
            }

            return null;
        }

        public int GetPlayersIngameCount()
        {
            lock (locker)
            {
                int count = 0;

                foreach (Player player in players.Values)
                {
                    if (player.isInGame)
                        count++;
                }

                return count;
            }
        }

        public List<Player> GetPlayersIngame()
        {
            List<Player> ingame = new List<Player>();

            lock (locker)
            {
                foreach (Player player in players.Values)
                {
                    if (player.isInGame)
                        ingame.Add(player);
                }
            }

            return ingame;
        }

        public List<Player> GetAllCachedPlayers()
        {
            lock (locker)
            {
                return players.Values.ToList();
            }
        }

        // ------------------------------------------------------------------ console

        public void ConsoleCommand(string[] cmd)
        {
            adminConsole?.Execute(cmd);
        }

        public void ConsoleCommand(string line)
        {
            adminConsole?.Execute(line);
        }

        // ------------------------------------------------------------------ networking callbacks

        private void OnClientConnected(FeatherClient client)
        {
            if (client == null)
                return;

            client.link = this;

            // Create the per-connection event pump immediately so the events of this client
            // are ordered from the very first packet on.
            eventManager.Attach(client);

            Util.Log($"Client connected from {client.GetIPString()} ({fServer.ClientCount} connection(s) open).");
        }

        private void OnClientDisconnected(FeatherClient client)
        {
            if (client == null)
                return;

            // Runs the disconnect logic after every packet that is still queued for this
            // client, so an item pickup is never lost because the socket closed first.
            eventManager.Detach(client, () => HandleClientDisconnect(client));
        }

        private void HandleClientDisconnect(FeatherClient client)
        {
            lock (locker)
            {
                if (!(client.data is Player.PlayerData data))
                    return;

                Player p = data.player;

                if (p == null)
                    return;

                // Another live session of the same account may still exist (relog/reconnect).
                int instances = 0;

                foreach (FeatherClient other in fServer.GetClients())
                {
                    if (other == null || ReferenceEquals(other, client))
                        continue;

                    if (other.data is Player.PlayerData otherData && otherData.UserID == p.Data.UserID && other.isConnected())
                        instances++;
                }

                if (instances > 0)
                {
                    Util.Log($"Player '{p.Data.Name}' still has {instances} other session(s) - keeping the player session alive.");
                    return;
                }

                p.isInGame = false;
                p.isLoadingWorld = false;

                try
                {
                    msgHandler.HandleLeaveWorld(p, null);
                }
                catch (Exception ex)
                {
                    Util.LogWarning("Leaving the world during disconnect failed: " + ex.Message);
                }

                p.SetClient(null);
                p.ClearPendingPackets();

                if (!p.suppressSave)
                    p.Save();

                Util.Log($"Player '{p.Data.Name}' (ID {p.Data.UserID}) disconnected.");
            }
        }

        private void OnPacketReceived(FeatherClient client, BSONObject packet)
        {
            if (client == null || packet == null)
                return;

            bool queued = eventManager.Enqueue(client, () => msgHandler.ProcessBSONPacket(client, packet));

            if (!queued)
                Util.LogWarning($"Dropped a packet from {client.GetIPString()} (queue full or server stopping).");
        }

        private void OnNetworkFault(FeatherClient client, string message)
        {
            if (client == null)
                Util.LogWarning("[network] " + message);
            else
                Util.LogWarning($"[network {client.GetIPString()}] {message}");
        }

        // ------------------------------------------------------------------ broadcast / ping

        public void Broadcast(ref BSONObject bObj, params Player[] ignored)
        {
            Player[] snapshot;

            lock (locker)
            {
                snapshot = players.Values.ToArray();
            }

            foreach (var p in snapshot)
            {
                if (ignored != null && ignored.Contains(p))
                    continue;

                if (p.isInGame)
                    p.Send(ref bObj);
            }
        }

        /// <summary>onPing is used for other stuff too so it's public here...</summary>
        public void OnPing(FeatherClient client, int flags)
        {
            if (client == null)
                return;

            Player p = client.data == null ? null : ((Player.PlayerData)client.data).player;

            if (p == null)
            {
                // No player yet (the client is still in its own logon: version check, Cognito,
                // GPd). The reference server (example/fix-critical=login -> PWServer.OnPing) does
                // nothing at all in this case; sending "p" packets into a logon in progress is what
                // made the v103 client answer with empty batches forever instead of sending GPd.
                return;
            }

            if (flags == 0)
                p.sendPing = true;
            else
                p.SendPing();
        }

        // ------------------------------------------------------------------ game loop

        private async Task TickLoopAsync(CancellationToken token)
        {
            TimeSpan interval = TimeSpan.FromMilliseconds(FeatherDefaults.PING_CLOCK_MS);

            using (var timer = new PeriodicTimer(interval))
            {
                try
                {
                    while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                    {
                        try
                        {
                            Tick();
                        }
                        catch (Exception ex)
                        {
                            Util.LogError("Tick failed: " + ex.GetType().Name + ": " + ex.Message);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    Util.LogError("Game loop terminated unexpectedly: " + ex.Message);
                }
            }
        }

        public void Tick()
        {
            lock (locker)
            {
                int playersOn = 0;

                foreach (var p in players.Values.ToArray())
                {
                    if (!p.isInGame)
                        continue;

                    playersOn++;

                    if (!p.isLoadingWorld)
                        p.Tick();
                }

                FeatherClient[] clients = fServer.GetClients();

                foreach (FeatherClient client in clients)
                {
                    if (client == null)
                        continue;

                    if (!client.isConnected())
                    {
                        client.Free();
                        continue;
                    }

                    if (client.isTimedOut())
                    {
                        Util.Log($"Client {client.GetIPString()} timed out.");
                        client.DisconnectLater();
                        continue;
                    }

                    // Keep-alive: at most one "p" per config.PingIntervalMs (0 = never). The
                    // first port sent one "p" every tick (15 ms) - 30 to 60 packets per second -
                    // while the reference server only ever pinged a client that was being written
                    // to. A flooding server is the last thing a client in its logon needs.
                    if (config.PingIntervalMs > 0 && client.needsPing() && client.TryStartPing(config.PingIntervalMs))
                    {
                        client.pingMul++;

                        Player p = client.data == null ? null : ((Player.PlayerData)client.data).player;

                        // Only a logged in player is pinged. Before the logon finishes the client
                        // must not receive anything it did not ask for.
                        if (p != null)
                            p.SendPing();
                        else
                            Util.Trace($"No ping for {client.GetIPString()}: the client has not logged in yet.");
                    }
                }

                // Unload idle worlds when the process gets big (the original CheckAll() was
                // broken: it never filled the removal list).
                worldManager.CheckAll();

                long now = Util.GetMs();

                if (config.AutoSaveIntervalSeconds > 0 && now - lastAutosaveMs >= config.AutoSaveIntervalSeconds * 1000L)
                {
                    lastAutosaveMs = now;
                    SaveAll("autosave");
                }

                if (config.EnableDiscordBot && Util.GetSec() > lastDiscordUpdateTime + 29)
                {
                    lastDiscordUpdateTime = Util.GetSec();
                    _ = DiscordBot.UpdateStatus($"Join {playersOn} other players!");
                }
            }
        }
    }
}
