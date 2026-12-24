/* The FeatherNet TCP wrapper is made by github.com/playingoDEERUX (a.k.a RynioBrothers#7761 on Discord).
 *
 * Hardened for .NET 10 / Pixel Worlds v103:
 *  - the wire format is untouched:  [int32 length][BSON]  where length = payload + 4 and
 *    outgoing packets are batched into a single BSON document with "mc" / "m0..mN",
 *  - the APM (BeginRead/BeginWrite) implementation that lost bytes on packets >= 8192 and
 *    that disconnected clients that simply filled the receive buffer was replaced by an
 *    exact-length asynchronous reader/writer pair,
 *  - every connection owns its reader and writer task; both are supervised (exceptions are
 *    reported, never silently swallowed) and both are cancelled by a single token,
 *  - the listener reports *why* it could not bind, so the server can exit with code 1
 *    instead of pretending to run.
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Kernys.Bson;

namespace FeatherNet
{
    public class FeatherUtil
    {
        public static long GetTimeSec()
        {
            return DateTimeOffset.Now.ToUnixTimeSeconds();
        }

        public static long GetTimeMs()
        {
            return DateTimeOffset.Now.ToUnixTimeMilliseconds();
        }
    }

    public struct FeatherDefaults
    {
        public const int PING_CLOCK_MS = 15; // Tickrate. Setting this too low will cause high cpu, 25ms (40 hz) is good.
        public const int PING_MULTIPLIER = 1;
        public const int BUFFER_SIZE = 8192;
        public const int MAX_PACKET_SIZE = 160000;
        public const int MIN_TRANSACTION_SIZE = 4;
        public const int TIMEOUT_DURATION = 15000;
        public const int MAX_PACKETS_PER_FLUSH = 256;
    }

    /// <summary>
    /// One client connection. Reading and writing happen on dedicated, supervised tasks.
    /// All public members are safe to call from any thread.
    /// </summary>
    public sealed class FeatherClient
    {
        private readonly TcpClient client;
        private readonly NetworkStream stream;
        private readonly FeatherServer server;
        private readonly CancellationTokenSource cts = new CancellationTokenSource();
        private readonly ConcurrentQueue<BSONObject> outgoingPackets = new ConcurrentQueue<BSONObject>();
        private readonly SemaphoreSlim outgoingSignal = new SemaphoreSlim(0);
        private readonly string ipString;

        private Task readTask;
        private Task writeTask;
        private int closed;
        private int disconnectRequested;
        private long lastResponseMs;

        /// <summary>Freely applicable data that the developer may or may not use (Player.PlayerData here).</summary>
        public object data = null;

        /// <summary>Link to the owner (PWServer).</summary>
        public object link = null;

        /// <summary>Raw payload of the last frame that arrived from this client.</summary>
        public byte[] lastPayload = null;

        /// <summary>
        /// Raw payloads in arrival order. Packets are processed in order per client, so the
        /// handler can take the exact bytes that belong to the packet it is working on (used to
        /// dump a rejected packet). Bounded, so a client cannot grow it without limit.
        /// </summary>
        public readonly ConcurrentQueue<byte[]> payloadHistory = new ConcurrentQueue<byte[]>();

        /// <summary>
        /// Number of consecutive packets from this client that could not be dispatched. Ten of
        /// them close the connection; a single odd packet (for example a heartbeat whose message
        /// counter is null) must never kill a logon in progress.
        /// </summary>
        public int badPackets = 0;

        /// <summary>Number of empty message batches ("mc": 0) received, used for a rate limited log.</summary>
        public int emptyBatches = 0;

        /// <summary>Timestamp (ms) of the first empty batch of the current reporting window.</summary>
        public long emptyBatchWindowStartMs = 0;

        public int pingMul = FeatherDefaults.PING_MULTIPLIER;

        /// <summary>Timestamp (ms) of the last "p" packet this server sent to the client.</summary>
        private long lastPingMs;

        /// <summary>How many "p" packets were sent on this connection (reported on disconnect).</summary>
        private int pingsSent;

        /// <summary>Timestamp (ms) when the connection was accepted.</summary>
        public readonly long ConnectedAtMs = FeatherUtil.GetTimeMs();

        /// <summary>Id of the last packet that arrived from this client (diagnostics only).</summary>
        public string lastPacketId = string.Empty;

        /// <summary>Why the connection ended (filled in by the reader before closing).</summary>
        public string closeReason = string.Empty;

        public FeatherClient(TcpClient client, FeatherServer server)
        {
            this.client = client;
            this.server = server;

            try
            {
                this.stream = client.GetStream();
            }
            catch (Exception)
            {
                this.stream = null;
            }

            try
            {
                IPEndPoint endPoint = client.Client.RemoteEndPoint as IPEndPoint;
                this.ipString = endPoint == null ? "0.0.0.0" : endPoint.Address.ToString();
            }
            catch (Exception)
            {
                this.ipString = "0.0.0.0";
            }

            this.lastResponseMs = FeatherUtil.GetTimeMs();
        }

        /// <summary>Starts the reader/writer tasks. Called by the server right after the connect callback.</summary>
        internal void Start()
        {
            if (stream == null)
            {
                Close();
                return;
            }

            readTask = Task.Run(() => ReadLoopAsync(cts.Token));
            writeTask = Task.Run(() => WriteLoopAsync(cts.Token));

            PixelWorldsServer2.Util.Log($"Client connected: {ipString}.");
        }

        public TcpClient GetClient() => client;

        public string GetIPString() => ipString;

        public bool isConnected()
        {
            if (Volatile.Read(ref closed) != 0)
                return false;

            try
            {
                return client.Connected;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public bool isDisconnecting() => Volatile.Read(ref disconnectRequested) != 0;

        public bool isTimedOut()
        {
            return FeatherUtil.GetTimeMs() - Interlocked.Read(ref lastResponseMs) > FeatherDefaults.TIMEOUT_DURATION;
        }

        /// <summary>True when there is anything queued for the socket.</summary>
        public bool areWeSending => !outgoingPackets.IsEmpty;

        public int PendingPacketCount => outgoingPackets.Count;

        /// <summary>
        /// Reserves the next "p" packet. Returns false while the previous one is still inside
        /// the configured interval, so a silent client is never flooded: the original server only
        /// pinged while it was already writing, the first port ticked one "p" every 15 ms.
        /// </summary>
        public bool TryStartPing(int intervalMs)
        {
            long now = FeatherUtil.GetTimeMs();

            if (now - Interlocked.Read(ref lastPingMs) < intervalMs)
                return false;

            Interlocked.Exchange(ref lastPingMs, now);
            Interlocked.Increment(ref pingsSent);
            return true;
        }

        public int PingsSent => Volatile.Read(ref pingsSent);

        public bool needsPing()
        {
            int mul = pingMul < 1 ? 1 : pingMul;
            return FeatherUtil.GetTimeMs() > Interlocked.Read(ref lastResponseMs) + (FeatherDefaults.PING_CLOCK_MS * mul);
        }

        public void UpdateLastResponse()
        {
            Interlocked.Exchange(ref lastResponseMs, FeatherUtil.GetTimeMs());
            pingMul = FeatherDefaults.PING_MULTIPLIER;
        }

        public long GetLastResponseMs() => Interlocked.Read(ref lastResponseMs);

        /// <summary>Queues a BSON packet. The writer task flushes it as soon as possible.</summary>
        public void Send(BSONObject bObj)
        {
            if (bObj == null)
                return;

            if (Volatile.Read(ref closed) != 0 || isDisconnecting())
                return;

            outgoingPackets.Enqueue(bObj);

            try
            {
                outgoingSignal.Release();
            }
            catch (SemaphoreFullException)
            {
                // impossible with an unbounded semaphore, but never crash a game handler
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void SendIfDoesNotContain(BSONObject bObj)
        {
            if (bObj == null)
                return;

            string id = BsonHelperGetId(bObj);

            foreach (BSONObject pending in outgoingPackets.ToArray())
            {
                if (BsonHelperGetId(pending) == id)
                    return;
            }

            Send(bObj);
        }

        private static string BsonHelperGetId(BSONObject obj)
        {
            if (obj == null)
                return string.Empty;

            if (obj.TryGetValue("ID", out BSONValue value) && value != null)
                return value.stringValue ?? string.Empty;

            return string.Empty;
        }

        /// <summary>
        /// Kept for source compatibility. Packets are written by the writer task, so there is
        /// nothing to do here anymore (calling it is harmless).
        /// </summary>
        public void Flush()
        {
            if (Volatile.Read(ref closed) != 0)
                return;

            try
            {
                outgoingSignal.Release();
            }
            catch (SemaphoreFullException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>Flushes pending packets and closes the connection afterwards.</summary>
        public void DisconnectLater()
        {
            Interlocked.Exchange(ref disconnectRequested, 1);
            Flush();
        }

        /// <summary>Immediately tears the connection down.</summary>
        public void Free()
        {
            Close();
        }

        private void Close()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0)
                return;

            long livedSeconds = (FeatherUtil.GetTimeMs() - ConnectedAtMs) / 1000;

            string reason = string.IsNullOrEmpty(closeReason) ? "closed by the server" : closeReason;
            string lastPacket = string.IsNullOrEmpty(lastPacketId) ? "none" : lastPacketId;

            PixelWorldsServer2.Util.Log(
                $"Client disconnected: {ipString} ({reason}; connected {livedSeconds}s, last packet '{lastPacket}', {PingsSent} ping(s) sent).");

            try
            {
                cts.Cancel();
            }
            catch (Exception)
            {
            }

            try
            {
                stream?.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                client.Close();
            }
            catch (Exception)
            {
            }

            try
            {
                server?.OnClientClosed(this);
            }
            catch (Exception)
            {
            }
        }

        private async Task ReadLoopAsync(CancellationToken token)
        {
            byte[] header = new byte[4];

            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (!await ReadExactAsync(header, 4, token).ConfigureAwait(false))
                    {
                        closeReason = "the client closed the connection";
                        break;
                    }

                    int frameLength = BitConverter.ToInt32(header, 0);

                    if (frameLength <= FeatherDefaults.MIN_TRANSACTION_SIZE || frameLength > FeatherDefaults.MAX_PACKET_SIZE)
                    {
                        closeReason = $"invalid frame length ({frameLength} bytes)";
                        server?.ReportFault(this, $"invalid frame length ({frameLength} bytes) - closing connection");
                        break;
                    }

                    int payloadLength = frameLength - 4;
                    byte[] payload = new byte[payloadLength];

                    if (!await ReadExactAsync(payload, payloadLength, token).ConfigureAwait(false))
                    {
                        closeReason = "the client closed the connection in the middle of a packet";
                        break;
                    }

                    Interlocked.Exchange(ref lastResponseMs, FeatherUtil.GetTimeMs());

                    lastPayload = payload;
                    payloadHistory.Enqueue(payload);

                    while (payloadHistory.Count > 32 && payloadHistory.TryDequeue(out _))
                    {
                    }

                    if (PixelWorldsServer2.Util.Verbose)
                    {
                        PixelWorldsServer2.Util.Trace(
                            $"<- {ipString} {frameLength}B {PixelWorldsServer2.Util.HexDump(payload, 4096)}");
                    }

                    BSONObject packet;

                    try
                    {
                        packet = SimpleBSON.Load(payload);
                    }
                    catch (Exception ex)
                    {
                        server?.ReportFault(this, "BSON decode failed: " + ex.Message);
                        continue;
                    }

                    if (packet == null)
                    {
                        server?.ReportFault(this, "BSON decode produced no document");
                        continue;
                    }

                    lastPacketId = DescribePacketId(packet);

                    server?.DeliverPacket(this, packet);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                server?.ReportFault(this, "read loop: " + ex.Message);
            }
            finally
            {
                Close();
            }
        }

        /// <summary>Best effort id of a received batch, e.g. "VChk" or "p,mP" (diagnostics only).</summary>
        private static string DescribePacketId(BSONObject packet)
        {
            try
            {
                System.Text.StringBuilder ids = new System.Text.StringBuilder();

                for (int i = 0; ; i++)
                {
                    if (!packet.TryGetValue("m" + i, out BSONValue value) || value == null)
                        break;

                    BSONObject inner = value as BSONObject;

                    if (inner != null && inner.TryGetValue("ID", out BSONValue idValue) && idValue != null)
                    {
                        if (ids.Length > 0)
                            ids.Append(',');

                        ids.Append(idValue.stringValue);
                    }
                }

                return ids.Length == 0 ? "mc=0 (heartbeat)" : ids.ToString();
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private async Task<bool> ReadExactAsync(byte[] buffer, int count, CancellationToken token)
        {
            int read = 0;

            while (read < count)
            {
                int got = await stream.ReadAsync(buffer, read, count - read, token).ConfigureAwait(false);

                if (got <= 0)
                    return false;

                read += got;
            }

            return true;
        }

        private async Task WriteLoopAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await outgoingSignal.WaitAsync(token).ConfigureAwait(false);

                    await WritePendingAsync(token).ConfigureAwait(false);

                    if (Volatile.Read(ref disconnectRequested) != 0 && outgoingPackets.IsEmpty)
                        break;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (IOException)
            {
            }
            catch (SocketException)
            {
            }
            catch (Exception ex)
            {
                server?.ReportFault(this, "write loop: " + ex.Message);
            }
            finally
            {
                Close();
            }
        }

        private async Task WritePendingAsync(CancellationToken token)
        {
            while (!outgoingPackets.IsEmpty && !token.IsCancellationRequested)
            {
                List<BSONObject> batch = new List<BSONObject>(FeatherDefaults.MAX_PACKETS_PER_FLUSH);

                while (batch.Count < FeatherDefaults.MAX_PACKETS_PER_FLUSH && outgoingPackets.TryDequeue(out BSONObject packet))
                {
                    if (packet != null)
                        batch.Add(packet);
                }

                if (batch.Count == 0)
                    return;

                // Same batching the original server used: one BSON document holding "mc" + m0..mN.
                BSONObject message = new BSONObject();

                for (int i = 0; i < batch.Count; i++)
                    message[$"m{i}"] = batch[i];

                message["mc"] = batch.Count;

                byte[] payload = SimpleBSON.Dump(message);

                if (payload == null || payload.Length == 0)
                    continue;

                int frameLength = payload.Length + 4;
                byte[] frame = new byte[frameLength];

                Array.Copy(BitConverter.GetBytes(frameLength), frame, 4);
                Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);

                if (PixelWorldsServer2.Util.Verbose)
                {
                    System.Text.StringBuilder ids = new System.Text.StringBuilder();

                    for (int i = 0; i < batch.Count; i++)
                    {
                        if (i > 0)
                            ids.Append(',');

                        ids.Append(BsonHelperGetId(batch[i]));
                    }

                    PixelWorldsServer2.Util.Trace($"-> {ipString} {frameLength}B [{ids}]");
                }

                await stream.WriteAsync(frame, 0, frame.Length, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
            }
        }

        internal void WaitForShutdown(int milliseconds)
        {
            try
            {
                Task[] tasks = new Task[] { readTask, writeTask }.Where(t => t != null).ToArray();

                if (tasks.Length > 0)
                    Task.WaitAll(tasks, milliseconds);
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>
    /// Accepts connections and raises events for the game server. No game logic lives here.
    /// </summary>
    public sealed class FeatherServer
    {
        private readonly int requestedPort;
        private readonly ConcurrentDictionary<FeatherClient, byte> clients = new ConcurrentDictionary<FeatherClient, byte>();

        private TcpListener listener;
        private CancellationTokenSource cts;
        private Task acceptTask;
        private int maxClients = 200;

        public FeatherServer(int port)
        {
            requestedPort = port;
        }

        /// <summary>Port the server really listens on (useful when port 0 was requested).</summary>
        public int Port { get; private set; }

        public string LastError { get; private set; } = string.Empty;

        public bool IsRunning => acceptTask != null && !acceptTask.IsCompleted && listener != null;

        public int ClientCount => clients.Count;

        public event Action<FeatherClient> ClientConnected;
        public event Action<FeatherClient> ClientDisconnected;
        public event Action<FeatherClient, BSONObject> PacketReceived;
        public event Action<FeatherClient, string> Fault;

        public void SetClientLimit(int max)
        {
            maxClients = max < 1 ? 1 : max;
        }

        public TcpListener GetListener() => listener;

        public FeatherClient[] GetClients() => clients.Keys.ToArray();

        /// <summary>
        /// Binds the listener. Returns false and fills <paramref name="error"/> with a human
        /// readable reason (port in use, permission denied, ...) when it cannot start.
        /// </summary>
        public bool Start(out string error)
        {
            error = string.Empty;

            if (listener != null)
            {
                error = "Server is already listening.";
                return false;
            }

            TcpListener newListener = null;

            try
            {
                newListener = new TcpListener(IPAddress.Any, requestedPort);
                newListener.Start(128);
                newListener.Server.NoDelay = true;

                Port = ((IPEndPoint)newListener.LocalEndpoint).Port;
            }
            catch (SocketException ex)
            {
                if (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                {
                    error = $"Port {requestedPort} is already in use by another process.";
                }
                else if (ex.SocketErrorCode == SocketError.AccessDenied)
                {
                    error = $"Access denied while binding port {requestedPort}. Try a port above 1024 or run with sufficient privileges.";
                }
                else
                {
                    error = $"Could not start TCP listener on port {requestedPort}: {ex.Message}";
                }

                try
                {
                    newListener?.Stop();
                }
                catch (Exception)
                {
                }

                LastError = error;
                listener = null;
                return false;
            }
            catch (Exception ex)
            {
                error = $"Could not start TCP listener on port {requestedPort}: {ex.Message}";
                LastError = error;

                try
                {
                    newListener?.Stop();
                }
                catch (Exception)
                {
                }

                listener = null;
                return false;
            }

            listener = newListener;
            cts = new CancellationTokenSource();
            acceptTask = Task.Run(() => AcceptLoopAsync(cts.Token));

            return true;
        }

        public void Stop()
        {
            try
            {
                cts?.Cancel();
            }
            catch (Exception)
            {
            }

            try
            {
                listener?.Stop();
            }
            catch (Exception)
            {
            }

            foreach (FeatherClient client in clients.Keys.ToArray())
            {
                try
                {
                    client.Free();
                }
                catch (Exception)
                {
                }
            }

            Task task = acceptTask;
            acceptTask = null;

            if (task != null)
            {
                try
                {
                    task.Wait(1000);
                }
                catch (Exception)
                {
                }
            }

            listener = null;
        }

        private async Task AcceptLoopAsync(CancellationToken token)
        {
            TcpListener activeListener = listener;

            while (!token.IsCancellationRequested && activeListener != null)
            {
                TcpClient socket;

                try
                {
                    socket = await activeListener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    if (token.IsCancellationRequested)
                        break;

                    ReportFault(null, "accept loop: " + ex.Message);
                    continue;
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested)
                        break;

                    ReportFault(null, "accept loop: " + ex.Message);
                    continue;
                }

                try
                {
                    if (clients.Count >= maxClients)
                    {
                        ReportFault(null, $"connection refused, server is full ({clients.Count}/{maxClients}).");
                        socket.Close();
                        continue;
                    }

                    socket.NoDelay = true;

                    FeatherClient client = new FeatherClient(socket, this);
                    client.link = null;

                    clients[client] = 0;

                    try
                    {
                        ClientConnected?.Invoke(client);
                    }
                    catch (Exception ex)
                    {
                        ReportFault(client, "connect handler: " + ex.Message);
                    }

                    client.Start();
                }
                catch (Exception ex)
                {
                    ReportFault(null, "accept: " + ex.Message);

                    try
                    {
                        socket.Close();
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        internal void DeliverPacket(FeatherClient client, BSONObject packet)
        {
            try
            {
                PacketReceived?.Invoke(client, packet);
            }
            catch (Exception ex)
            {
                ReportFault(client, "packet handler: " + ex.Message);
            }
        }

        internal void ReportFault(FeatherClient client, string message)
        {
            try
            {
                Fault?.Invoke(client, message);
            }
            catch (Exception)
            {
            }
        }

        internal void OnClientClosed(FeatherClient client)
        {
            clients.TryRemove(client, out _);

            try
            {
                ClientDisconnected?.Invoke(client);
            }
            catch (Exception ex)
            {
                ReportFault(client, "disconnect handler: " + ex.Message);
            }
        }
    }
}
