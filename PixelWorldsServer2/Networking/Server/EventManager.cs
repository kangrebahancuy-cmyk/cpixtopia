using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using FeatherNet;

namespace PixelWorldsServer2.Networking.Server
{
    /// <summary>
    /// Serialized event queue of a single connection.
    ///
    /// Every connection gets exactly one of these, which means:
    ///  * events of one player are processed strictly in arrival order (no reordering between
    ///    "join world", "set block" and "chat message"),
    ///  * a slow/broken player never blocks the events of another player (each pump has its
    ///    own task and its own bounded queue),
    ///  * the shared game state is still mutated by only one thread at a time because the
    ///    worker takes the server wide lock for each event (same guarantee the original
    ///    single-threaded Host() loop gave, without its blocking side effects).
    /// </summary>
    internal sealed class ClientEventPump
    {
        private readonly PWServer server;
        private readonly FeatherClient client;
        private readonly Channel<Action> channel;
        private readonly Task worker;

        private int consecutiveErrors;
        private int queuedCount;

        public ClientEventPump(PWServer server, FeatherClient client, int capacity)
        {
            this.server = server;
            this.client = client;

            channel = Channel.CreateBounded<Action>(new BoundedChannelOptions(capacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false
            });

            worker = Task.Run(ProcessAsync);
        }

        public FeatherClient Client => client;

        public Task Worker => worker;

        public int QueuedCount => Volatile.Read(ref queuedCount);

        public bool TryEnqueue(Action work)
        {
            if (work == null)
                return true;

            if (!channel.Writer.TryWrite(work))
                return false;

            Interlocked.Increment(ref queuedCount);
            return true;
        }

        public void Complete()
        {
            try
            {
                channel.Writer.TryComplete();
            }
            catch (Exception)
            {
            }
        }

        private async Task ProcessAsync()
        {
            ChannelReader<Action> reader = channel.Reader;

            try
            {
                while (await reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    while (reader.TryRead(out Action work))
                    {
                        if (work == null)
                            continue;

                        long startedAt = Util.GetMs();

                        try
                        {
                            lock (server.locker)
                            {
                                work();
                            }

                            consecutiveErrors = 0;
                        }
                        catch (Exception ex)
                        {
                            consecutiveErrors++;

                            Util.LogError($"Event handler failed for client {client.GetIPString()}: {ex.GetType().Name}: {ex.Message}");

                            // A handler that keeps failing must not spin forever: drop the session.
                            if (consecutiveErrors >= 25)
                            {
                                Util.LogError($"Too many consecutive handler errors for {client.GetIPString()}, disconnecting.");
                                client.DisconnectLater();
                                consecutiveErrors = 0;
                            }
                        }
                        finally
                        {
                            Interlocked.Decrement(ref queuedCount);

                            long elapsed = Util.GetMs() - startedAt;

                            if (elapsed >= 2000)
                                Util.LogWarning($"Slow event handler detected ({elapsed} ms) for client {client.GetIPString()}.");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Util.LogError("Event pump terminated unexpectedly: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// Owns one <see cref="ClientEventPump"/> per connection, supervises its task and makes
    /// sure every pump is drained and stopped on shutdown (no orphaned tasks).
    /// </summary>
    public sealed class EventManager : IDisposable
    {
        private readonly PWServer server;
        private readonly ConcurrentDictionary<FeatherClient, ClientEventPump> pumps = new ConcurrentDictionary<FeatherClient, ClientEventPump>();
        private readonly int capacity;
        private int stopping;

        public EventManager(PWServer server, int queueCapacity)
        {
            this.server = server;
            capacity = queueCapacity < 16 ? 16 : queueCapacity;
        }

        public int PendingConnections => pumps.Count;

        public int TotalPendingEvents
        {
            get
            {
                int total = 0;

                foreach (ClientEventPump pump in pumps.Values)
                {
                    if (pump != null)
                        total += pump.QueuedCount;
                }

                return total;
            }
        }

        public bool IsStopping => Volatile.Read(ref stopping) != 0;

        private ClientEventPump EnsurePump(FeatherClient client)
        {
            if (client == null)
                return null;

            return pumps.GetOrAdd(client, c => new ClientEventPump(server, c, capacity));
        }

        /// <summary>Creates the pump of a connection (called on connect so ordering starts immediately).</summary>
        public void Attach(FeatherClient client)
        {
            EnsurePump(client);
        }

        /// <summary>Queues work for a connection. Returns false when the client is flooding.</summary>
        public bool Enqueue(FeatherClient client, Action work)
        {
            if (work == null)
                return true;

            if (IsStopping)
                return false;

            ClientEventPump pump = EnsurePump(client);

            if (pump == null)
                return false;

            if (pump.TryEnqueue(work))
                return true;

            Util.LogWarning($"Event queue overflow for {client.GetIPString()} - disconnecting to protect the server.");

            try
            {
                client.DisconnectLater();
            }
            catch (Exception)
            {
            }

            return false;
        }

        /// <summary>
        /// Runs the final work of a connection (the disconnect handler) after everything that
        /// is already queued, then completes the pump. The pump is supervised until it ends.
        /// </summary>
        public void Detach(FeatherClient client, Action finalWork)
        {
            if (client == null)
            {
                InvokeSafely(finalWork);
                return;
            }

            if (pumps.TryRemove(client, out ClientEventPump pump))
            {
                pump.TryEnqueue(finalWork);
                pump.Complete();

                _ = pump.Worker.ContinueWith(t =>
                {
                    if (t.IsFaulted && t.Exception != null)
                        Util.LogError("Event pump faulted: " + t.Exception.GetBaseException().Message);
                }, TaskContinuationOptions.ExecuteSynchronously);

                return;
            }

            InvokeSafely(finalWork);
        }

        private static void InvokeSafely(Action work)
        {
            if (work == null)
                return;

            try
            {
                work();
            }
            catch (Exception ex)
            {
                Util.LogError("Disconnect handler failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Stops accepting work and waits (bounded) until all pumps have drained.
        /// </summary>
        public async Task StopAsync(int timeoutMs = 5000)
        {
            Interlocked.Exchange(ref stopping, 1);

            foreach (KeyValuePair<FeatherClient, ClientEventPump> kv in pumps.ToArray())
            {
                if (pumps.TryRemove(kv.Key, out ClientEventPump pump))
                {
                    pump.Complete();

                    // Give the pump a chance to finish the events it already accepted.
                    Task completed = await Task.WhenAny(pump.Worker, Task.Delay(Math.Max(250, timeoutMs))).ConfigureAwait(false);

                    if (completed != pump.Worker)
                        Util.LogWarning($"Event pump for {kv.Key.GetIPString()} did not finish within {timeoutMs} ms.");
                }
            }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref stopping, 1);

            foreach (ClientEventPump pump in pumps.Values.ToArray())
                pump.Complete();

            pumps.Clear();
        }
    }
}
