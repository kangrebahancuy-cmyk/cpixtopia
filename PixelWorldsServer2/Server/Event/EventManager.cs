using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using PixelWorldsServer.Protocol.Utils;
using PixelWorldsServer.Server.Players;
using PixelWorldsServer.Server.Worlds;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Channels;

namespace PixelWorldsServer.Server.Event;

public class EventContext
{
    public World? World { get; set; }
    public Player Player { get; set; } = null!;
}

public class EventManager
{
    private static readonly TimeSpan s_SlowEventThreshold = TimeSpan.FromSeconds(10);

    private readonly ILogger m_Logger;
    private readonly EventHandler m_EventHandler;
    private readonly ConcurrentDictionary<Player, PlayerPacketQueue> m_PlayerQueues = new();
    private readonly Dictionary<string, MethodInfo> m_RegisteredEvents = new();

    public EventManager(ILogger<EventManager> logger, EventHandler eventHandler)
    {
        m_Logger = logger;
        m_EventHandler = eventHandler;

        Initialize();
    }

    private void Initialize()
    {
        m_Logger.LogInformation("Registering events...");

        foreach (var method in m_EventHandler.GetType().GetMethods())
        {
            var attributes = method.GetCustomAttributes<EventAttribute>();
            foreach (var attribute in attributes)
            {
                m_RegisteredEvents.Add(attribute.Id, method);
            }
        }

        m_Logger.LogInformation("Registered {0} events", m_RegisteredEvents.Count);
    }

    /// <summary>
    /// Queues a packet for the player's own sequential worker.
    /// The returned task completes only after the handler has completely finished.
    /// </summary>
    public Task QueuePacket(BsonDocument document, Player player)
    {
        var queue = m_PlayerQueues.GetOrAdd(
            player,
            p => new PlayerPacketQueue(p, ProcessPacketAsync, m_Logger));
        return queue.Enqueue(document);
    }

    /// <summary>
    /// Stops accepting packets for a disconnected player, waits until every
    /// already queued packet has finished, and removes the worker.
    /// </summary>
    public async Task CompletePlayerAsync(Player player)
    {
        if (m_PlayerQueues.TryRemove(player, out var queue))
        {
            await queue.CompleteAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Drains every remaining player worker. Used during shutdown after the
    /// TCP server has stopped accepting/reading connections.
    /// </summary>
    public async Task CompleteAllAsync()
    {
        while (!m_PlayerQueues.IsEmpty)
        {
            foreach (var entry in m_PlayerQueues.ToArray())
            {
                if (m_PlayerQueues.TryRemove(entry.Key, out var queue))
                {
                    await queue.CompleteAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private static string DescribePlayer(Player player)
    {
        return string.IsNullOrEmpty(player.Name) ? player.IP : player.Name;
    }

    private async Task ProcessPacketAsync(Player player, BsonDocument document)
    {
        string packetId = "<unknown>";
        try
        {
            if (!document.TryGetValue(NetStrings.ID_KEY, out var idValue) || !idValue.IsString)
            {
                m_Logger.LogWarning("Received packet without a valid ID from {Player}", DescribePlayer(player));
                return;
            }

            packetId = idValue.AsString;
            if (!m_RegisteredEvents.TryGetValue(packetId, out var method))
            {
                m_Logger.LogWarning("Unhandled packet {PacketId} from {Player}: {Packet}", packetId, DescribePlayer(player), document.ToJson());
                return;
            }

            var context = new EventContext()
            {
                World = player.World,
                Player = player
            };

            var methodParameters = method.GetParameters();
            object[] parameters;
            if (methodParameters.Length > 1)
            {
                var parameterType = methodParameters[1].ParameterType;
                object? serialized;
                try
                {
                    serialized = BsonSerializer.Deserialize(document, parameterType);
                }
                catch (Exception ex)
                {
                    m_Logger.LogWarning(ex, "Failed to deserialize packet {PacketId} from {Player}", packetId, DescribePlayer(player));
                    return;
                }

                parameters = new[] { context, serialized };
            }
            else
            {
                parameters = new[] { context };
            }

            Task handlerTask;
            try
            {
                if (method.Invoke(m_EventHandler, parameters) is not Task task)
                {
                    m_Logger.LogError("Event handler for {PacketId} did not return a Task", packetId);
                    return;
                }

                handlerTask = task;
            }
            catch (TargetInvocationException ex)
            {
                m_Logger.LogError(ex.InnerException ?? ex, "Event handler for {PacketId} threw for {Player}", packetId, DescribePlayer(player));
                return;
            }
            catch (Exception ex)
            {
                m_Logger.LogError(ex, "Failed to invoke event handler for {PacketId} from {Player}", packetId, DescribePlayer(player));
                return;
            }

            using var timeoutCts = new CancellationTokenSource();
            var timeoutTask = Task.Delay(s_SlowEventThreshold, timeoutCts.Token);
            var completedTask = await Task.WhenAny(handlerTask, timeoutTask).ConfigureAwait(false);
            if (completedTask != handlerTask)
            {
                // A handler cannot be safely aborted in .NET. Keep waiting for it so it
                // never continues mutating player/world state while a later packet is
                // already being processed or while shutdown is saving data.
                m_Logger.LogWarning(
                    "Event {PacketId} for {Player} is taking longer than {Seconds} seconds; waiting for it to finish before processing the next packet.",
                    packetId,
                    DescribePlayer(player),
                    s_SlowEventThreshold.TotalSeconds);
                await handlerTask.ConfigureAwait(false);
            }
            else
            {
                timeoutCts.Cancel();
                await handlerTask.ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            m_Logger.LogError(ex, "Error processing packet {PacketId} for {Player}", packetId, DescribePlayer(player));
        }
    }

    private sealed class PacketWorkItem
    {
        public PacketWorkItem(BsonDocument document)
        {
            Document = document;
        }

        public BsonDocument Document { get; }

        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class PlayerPacketQueue
    {
        private readonly Player m_Player;
        private readonly Func<Player, BsonDocument, Task> m_ProcessPacket;
        private readonly ILogger m_Logger;
        private readonly Channel<PacketWorkItem> m_Channel;
        private readonly Task m_WorkerTask;

        public PlayerPacketQueue(Player player, Func<Player, BsonDocument, Task> processPacket, ILogger logger)
        {
            m_Player = player;
            m_ProcessPacket = processPacket;
            m_Logger = logger;
            m_Channel = Channel.CreateUnbounded<PacketWorkItem>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });
            m_WorkerTask = Task.Run(RunAsync);
        }

        public Task Enqueue(BsonDocument document)
        {
            var item = new PacketWorkItem(document);
            if (!m_Channel.Writer.TryWrite(item))
            {
                return Task.CompletedTask;
            }

            return item.Completion.Task;
        }

        public async Task CompleteAsync()
        {
            m_Channel.Writer.TryComplete();
            await m_WorkerTask.ConfigureAwait(false);
        }

        private async Task RunAsync()
        {
            await foreach (var item in m_Channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    await m_ProcessPacket(m_Player, item.Document).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    m_Logger.LogError(ex, "Unhandled event worker error for player {Player}", m_Player.IP);
                }
                finally
                {
                    item.Completion.TrySetResult(true);
                }
            }
        }
    }
}
