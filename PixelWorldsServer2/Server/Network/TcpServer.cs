using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using PixelWorldsServer.DataAccess;
using PixelWorldsServer.DataAccess.Models;
using PixelWorldsServer.Protocol.Packet;
using PixelWorldsServer.Protocol.Utils;
using PixelWorldsServer.Server.Event;
using PixelWorldsServer.Server.Players;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace PixelWorldsServer.Server.Network;

public class TcpServer
{
    private const int MaxPacketSize = 1024 * 1024;

    private readonly ILogger m_Logger;
    private readonly Database m_Database;
    private readonly TcpListener m_TcpListener;
    private readonly EventManager m_EventManager;
    private readonly PlayerManager m_PlayerManager;

    private readonly object m_ConnectionsLock = new();
    private readonly Dictionary<long, Task> m_ConnectionTasks = new();
    private long m_NextConnectionId;
    private bool m_Bound;
    private volatile bool m_Stopping;

    // IDs de heartbeat e ping para ignorar no log
    private static readonly HashSet<string> s_IgnoredPacketIds = new(StringComparer.Ordinal)
    {
        "p", "P", "mp", "Mp", "mP", "ST"
    };

    public TcpServer(ILogger<TcpServer> logger, EventManager eventManager, Database database, PlayerManager playerManager)
    {
        m_Logger = logger;
        m_Database = database;
        m_TcpListener = new TcpListener(new IPEndPoint(IPAddress.Any, ServerRuntime.Port));
        m_EventManager = eventManager;
        m_PlayerManager = playerManager;
    }

    private static bool ShouldIgnorePacket(BsonDocument message)
    {
        if (message.TryGetValue(NetStrings.ID_KEY, out var idVal) && idVal.IsString)
        {
            return s_IgnoredPacketIds.Contains(idVal.AsString);
        }

        if (message.TryGetValue("ID", out var upperIdVal) && upperIdVal.IsString)
        {
            return s_IgnoredPacketIds.Contains(upperIdVal.AsString);
        }

        return false;
    }

    private void LogIncomingPackets(BsonDocument document, Player player)
    {
        if (!document.TryGetValue("mc", out var mcVal) || !mcVal.IsNumeric)
        {
            return;
        }

        int messageCount = mcVal.ToInt32();
        for (int i = 0; i < messageCount; ++i)
        {
            string key = $"m{i}";
            if (document.TryGetValue(key, out var msgVal) && msgVal.IsBsonDocument)
            {
                var msg = msgVal.AsBsonDocument;
                if (!ShouldIgnorePacket(msg))
                {
                    m_Logger.LogInformation("[IN] [{Player}] {Packet}",
                        string.IsNullOrEmpty(player.Name) ? player.IP : player.Name,
                        msg.ToJson());
                }
            }
        }
    }

    private void LogOutgoingPackets(BsonDocument document, Player player)
    {
        if (!document.TryGetValue("mc", out var mcVal) || !mcVal.IsNumeric)
        {
            return;
        }

        int messageCount = mcVal.ToInt32();
        for (int i = 0; i < messageCount; ++i)
        {
            string key = $"m{i}";
            if (document.TryGetValue(key, out var msgVal) && msgVal.IsBsonDocument)
            {
                var msg = msgVal.AsBsonDocument;
                if (!ShouldIgnorePacket(msg))
                {
                    m_Logger.LogInformation("[OUT] [{Player}] {Packet}",
                        string.IsNullOrEmpty(player.Name) ? player.IP : player.Name,
                        msg.ToJson());
                }
            }
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int count, CancellationToken token)
    {
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), token).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    private static string? GetPacketId(BsonDocument document)
    {
        if (document.TryGetValue(NetStrings.ID_KEY, out var idVal) && idVal.IsString)
        {
            return idVal.AsString;
        }

        return null;
    }

    private static bool IsNormalDisconnect(Exception exception)
    {
        if (exception is IOException)
        {
            return true;
        }

        if (exception is SocketException socketException)
        {
            return socketException.SocketErrorCode is SocketError.ConnectionReset
                or SocketError.ConnectionAborted
                or SocketError.OperationAborted
                or SocketError.Shutdown
                or SocketError.NotConnected
                or SocketError.TimedOut;
        }

        return exception is ObjectDisposedException;
    }

    public async Task HandleConnectionAsync(TcpClient client, Player player, CancellationToken token)
    {
        var stream = client.GetStream();
        byte[] lengthBuffer = new byte[sizeof(int)];

        while (!token.IsCancellationRequested)
        {
            if (!await ReadExactAsync(stream, lengthBuffer, lengthBuffer.Length, token).ConfigureAwait(false))
            {
                return;
            }

            int packetLength = BinaryPrimitives.ReadInt32LittleEndian(lengthBuffer) - sizeof(int);
            if (packetLength <= 0 || packetLength > MaxPacketSize)
            {
                m_Logger.LogWarning("Client {EndPoint} sent invalid packet length: {Length}", player.IP, packetLength);
                return;
            }

            byte[] packetData = new byte[packetLength];
            if (!await ReadExactAsync(stream, packetData, packetData.Length, token).ConfigureAwait(false))
            {
                return;
            }

            BsonDocument document;
            try
            {
                document = BsonSerializer.Deserialize<BsonDocument>(packetData);
            }
            catch (Exception ex)
            {
                m_Logger.LogWarning(ex, "Client {EndPoint} sent invalid BSON packet", player.IP);
                return;
            }

            LogIncomingPackets(document, player);

            if (!document.TryGetValue("mc", out var mcVal) || !mcVal.IsNumeric)
            {
                m_Logger.LogWarning("Packet from {EndPoint} has no valid message count", player.IP);
                return;
            }

            int messageCount = mcVal.ToInt32();
            if (messageCount < 0 || messageCount > 4096)
            {
                m_Logger.LogWarning("Packet from {EndPoint} has invalid message count {Count}", player.IP, messageCount);
                return;
            }

            bool isPing = messageCount == 1
                && document.TryGetValue("m0", out var firstMessageValue)
                && firstMessageValue.IsBsonDocument
                && GetPacketId(firstMessageValue.AsBsonDocument) == NetStrings.PING_KEY;

            if (isPing)
            {
                player.SendPacket(new PacketBase()
                {
                    ID = NetStrings.PING_KEY
                });
            }
            else
            {
                var packetTasks = new List<Task>(messageCount);
                for (int i = 0; i < messageCount; ++i)
                {
                    if (!document.TryGetValue($"m{i}", out var messageValue) || !messageValue.IsBsonDocument)
                    {
                        m_Logger.LogWarning("Packet from {EndPoint} is missing message m{Index}", player.IP, i);
                        return;
                    }

                    packetTasks.Add(m_EventManager.QueuePacket(messageValue.AsBsonDocument, player));
                }

                // Each task completes only after its handler has fully finished.
                // The player's dedicated event worker guarantees ordering.
                foreach (var packetTask in packetTasks)
                {
                    await packetTask.ConfigureAwait(false);
                }
            }

            if (token.IsCancellationRequested || player.IsDisconnected())
            {
                return;
            }

            await SendRespondAsync(player, stream, token).ConfigureAwait(false);
        }
    }

    private async Task SendRespondAsync(Player player, NetworkStream stream, CancellationToken token)
    {
        var responseDocument = player.ConsumePackets();

        LogOutgoingPackets(responseDocument, player);

        var responseBytes = responseDocument.ToBson();
        byte[] frame = new byte[responseBytes.Length + sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(frame, frame.Length);
        Buffer.BlockCopy(responseBytes, 0, frame, sizeof(int), responseBytes.Length);

        await stream.WriteAsync(frame, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    /// Binds the TCP listener synchronously so startup fails immediately if the
    /// configured port is already in use or cannot be bound.
    /// </summary>
    public void Bind()
    {
        if (m_Bound)
        {
            return;
        }

        try
        {
            m_TcpListener.Start();
            m_Bound = true;
            m_Logger.LogInformation("Server is running on port {0}!", ServerRuntime.Port);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            throw new InvalidOperationException(
                $"Cannot start server: port {ServerRuntime.Port} is already in use. Stop the other process or choose another port in config.txt.",
                ex);
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException(
                $"Cannot start server: failed to bind TCP port {ServerRuntime.Port} ({ex.Message}).",
                ex);
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!m_Bound)
        {
            Bind();
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested && !m_Stopping)
            {
                TcpClient client;
                try
                {
                    client = await m_TcpListener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested || m_Stopping)
                {
                    break;
                }
                catch (SocketException) when (cancellationToken.IsCancellationRequested || m_Stopping)
                {
                    break;
                }
                catch (Exception ex)
                {
                    m_Logger.LogError(ex, "TCP accept loop failed on port {0}.", ServerRuntime.Port);
                    throw;
                }

                TrackConnection(client, cancellationToken);
            }
        }
        finally
        {
            await WaitForConnectionsAsync().ConfigureAwait(false);
        }
    }

    private void TrackConnection(TcpClient client, CancellationToken cancellationToken)
    {
        long connectionId;
        lock (m_ConnectionsLock)
        {
            connectionId = ++m_NextConnectionId;
        }

        var connectionTask = RunTrackedConnectionAsync(connectionId, client, cancellationToken);
        lock (m_ConnectionsLock)
        {
            m_ConnectionTasks[connectionId] = connectionTask;
            if (connectionTask.IsCompleted)
            {
                m_ConnectionTasks.Remove(connectionId);
            }
        }
    }

    private async Task RunTrackedConnectionAsync(long connectionId, TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            await HandleClientAsync(client, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            m_Logger.LogError(ex, "Unhandled error in client connection task {ConnectionId}.", connectionId);
        }
        finally
        {
            lock (m_ConnectionsLock)
            {
                m_ConnectionTasks.Remove(connectionId);
            }
        }
    }

    private async Task WaitForConnectionsAsync()
    {
        while (true)
        {
            Task[] pending;
            lock (m_ConnectionsLock)
            {
                var completedIds = new List<long>();
                foreach (var entry in m_ConnectionTasks)
                {
                    if (entry.Value.IsCompleted)
                    {
                        completedIds.Add(entry.Key);
                    }
                }

                foreach (var completedId in completedIds)
                {
                    m_ConnectionTasks.Remove(completedId);
                }

                pending = m_ConnectionTasks.Values.ToArray();
            }

            if (pending.Length == 0)
            {
                return;
            }

            await Task.WhenAll(pending).ConfigureAwait(false);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        IPEndPoint? endPoint = null;
        Player? player = null;

        try
        {
            endPoint = client.Client.RemoteEndPoint as IPEndPoint;
            if (endPoint is null)
            {
                return;
            }

            m_Logger.LogInformation("Client {0} connected", endPoint);

            player = m_PlayerManager.AddOrReplacePlayer(endPoint);
            await HandleConnectionAsync(client, player, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (IOException ex) when (token.IsCancellationRequested || IsNormalDisconnect(ex))
        {
            m_Logger.LogInformation("Client {0} disconnected: {1}", endPoint, ex.Message);
        }
        catch (SocketException ex) when (token.IsCancellationRequested || IsNormalDisconnect(ex))
        {
            m_Logger.LogInformation("Client {0} disconnected: {1}", endPoint, ex.Message);
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested)
            {
                m_Logger.LogDebug("Client {0} connection ended during shutdown: {1}", endPoint, ex.Message);
            }
            else
            {
                m_Logger.LogError(ex, "Connection handler failed for client {}.", endPoint);
            }
        }
        finally
        {
            if (player is not null && endPoint is not null)
            {
                await CleanupClientAsync(endPoint, player).ConfigureAwait(false);
            }

            try
            {
                client.Close();
                client.Dispose();
            }
            catch (Exception ex)
            {
                m_Logger.LogDebug("Error disposing client {0}: {1}", endPoint, ex.Message);
            }
        }
    }

    private async Task CleanupClientAsync(IPEndPoint endPoint, Player player)
    {
        // Wait for any handlers that were queued for this player before removing
        // the player or saving its final state.
        try
        {
            await m_EventManager.CompletePlayerAsync(player).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            m_Logger.LogError(ex, "Failed to finish pending events for client {}.", endPoint);
        }

        if (!m_PlayerManager.RemovePlayer(endPoint, player))
        {
            m_Logger.LogDebug("Player for client {0} was already replaced or removed.", endPoint);
        }

        var world = player.World;
        if (world is not null && !world.RemovePlayer(player))
        {
            m_Logger.LogWarning("Failed to remove player {0} from world {1}.", player.Id, world.Name);
        }

        if (!string.IsNullOrEmpty(player.Id))
        {
            try
            {
                await m_Database.SavePlayerAsync(PlayerModel.CreateCopy(player)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                m_Logger.LogError(ex, "Failed to save player {} while disconnecting {}.", player.Id, endPoint);
            }
        }

        m_Logger.LogInformation("Client {0} disconnected", endPoint);
    }

    public void Stop()
    {
        if (m_Stopping)
        {
            return;
        }

        m_Stopping = true;
        m_Logger.LogInformation("Stopping server..");
        try
        {
            m_TcpListener.Stop();
        }
        catch (Exception ex)
        {
            m_Logger.LogDebug("Error while stopping TCP listener: {0}", ex.Message);
        }
    }
}
