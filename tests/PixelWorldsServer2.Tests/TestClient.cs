using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace PixelWorldsServer2.Tests
{
    /// <summary>
    /// Raw v103 client: speaks the real framing ([int32 length][BSON document with m0..mN, mc])
    /// over a real TCP socket and parses the documents with MongoDB.Bson, exactly like the server.
    /// </summary>
    internal sealed class TestClient : IDisposable
    {
        private readonly TcpClient socket;
        private readonly NetworkStream stream;
        private readonly Queue<BsonDocument> messages = new Queue<BsonDocument>();
        private readonly List<byte> pending = new List<byte>();
        private int messageIndex;
        private bool disposed;

        public string Name = string.Empty;
        public string Token = string.Empty;

        public TestClient(int port)
        {
            socket = new TcpClient();
            socket.NoDelay = true;
            socket.Connect("127.0.0.1", port);
            stream = socket.GetStream();
            stream.ReadTimeout = 1000;
        }

        public bool IsConnected => !disposed && socket.Connected;

        // ------------------------------------------------------------------ transport

        public void Send(params BsonDocument[] packets)
        {
            if (packets == null || packets.Length == 0)
                return;

            BsonDocument batch = new BsonDocument();

            for (int i = 0; i < packets.Length; i++)
            {
                if (packets[i] != null)
                    batch.Add($"m{i}", packets[i]);
            }

            batch.Add("mc", packets.Length);

            byte[] payload = batch.ToBson();
            byte[] frame = new byte[payload.Length + 4];
            BitConverter.GetBytes(payload.Length + 4).CopyTo(frame, 0);
            payload.CopyTo(frame, 4);

            stream.Write(frame, 0, frame.Length);
            stream.Flush();
        }

        public BsonDocument Packet(string id)
        {
            return new BsonDocument { { "ID", id } };
        }

        /// <summary>Reads whatever is available and queues every message of every frame.</summary>
        private void Pump(int timeoutMs)
        {
            if (disposed)
                return;

            try
            {
                if (!stream.DataAvailable)
                {
                    Thread.Sleep(10);
                    return;
                }

                byte[] buffer = new byte[8192];
                int read = stream.Read(buffer, 0, buffer.Length);

                if (read <= 0)
                    return;

                for (int i = 0; i < read; i++)
                    pending.Add(buffer[i]);
            }
            catch (Exception)
            {
                return;
            }

            // split every complete frame out of the buffer
            while (pending.Count >= 4)
            {
                int length = BitConverter.ToInt32(pending.ToArray(), 0);

                if (length < 5 || length > 4 * 1024 * 1024)
                {
                    pending.Clear();
                    return;
                }

                if (pending.Count < length)
                    return;

                byte[] payload = pending.GetRange(4, length - 4).ToArray();
                pending.RemoveRange(0, length);

                BsonDocument batch;

                try
                {
                    batch = BsonSerializer.Deserialize<BsonDocument>(payload);
                }
                catch (Exception)
                {
                    continue;
                }

                int count = batch.Contains("mc") && batch["mc"].IsNumeric ? batch["mc"].ToInt32() : 0;

                for (int i = 0; i < count; i++)
                {
                    if (batch.TryGetValue($"m{i}", out BsonValue value) && value.IsBsonDocument)
                        messages.Enqueue(value.AsBsonDocument);
                }
            }
        }

        /// <summary>Waits for a message with the given ID (null = any message).</summary>
        public BsonDocument WaitFor(string id, int timeoutMs = 5000)
        {
            long deadline = Environment.TickCount64 + timeoutMs;

            while (Environment.TickCount64 < deadline)
            {
                while (messages.Count > 0)
                {
                    BsonDocument message = messages.Dequeue();

                    if (id != null && GetId(message) != id)
                        continue;

                    return message;
                }

                Pump(10);
            }

            return null;
        }

        public bool WaitForNoMessage(string id, int timeoutMs = 400)
        {
            return WaitFor(id, timeoutMs) == null;
        }

        public static string GetId(BsonDocument message)
        {
            return message != null && message.TryGetValue("ID", out BsonValue id) && id.IsString ? id.AsString : string.Empty;
        }

        // ------------------------------------------------------------------ protocol helpers

        public BsonDocument VersionCheck()
        {
            BsonDocument request = Packet("VChk");
            request["OS"] = "Windows";
            request["OSt"] = 0;
            Send(request);

            return WaitFor("VChk");
        }

        /// <summary>Full logon: GPd (token flow) and the returned GPd answer.</summary>
        public BsonDocument Login(int timeoutMs = 8000)
        {
            BsonDocument request = Packet("GPd");
            request["Tk"] = Token ?? string.Empty;
            request["CoID"] = string.Empty;
            request["cgy"] = 877;
            Send(request);

            BsonDocument token = WaitFor("LoginTokenUpdate", timeoutMs);

            if (token != null && token.TryGetValue("Tk", out BsonValue tokenValue))
                Token = tokenValue.AsString;

            BsonDocument answer = WaitFor("GPd", timeoutMs);

            if (answer != null && answer.TryGetValue("UN", out BsonValue username))
                Name = username.AsString;

            return answer;
        }

        public BsonDocument JoinWorld(string worldName, int timeoutMs = 8000)
        {
            BsonDocument request = Packet("TTjW");
            request["W"] = worldName;
            request["WB"] = 0;
            request["Amt"] = 0;
            Send(request);

            return WaitFor("TTjW", timeoutMs);
        }

        public BsonDocument RequestWorld(string worldName, int timeoutMs = 15000)
        {
            BsonDocument request = Packet("Gw");
            request["W"] = worldName;
            request["WB"] = 0;
            request["eID"] = string.Empty;
            Send(request);

            return WaitFor("GWC", timeoutMs);
        }

        public BsonDocument SendAndWait(BsonDocument request, string expectedId, int timeoutMs = 5000)
        {
            Send(request);
            return WaitFor(expectedId, timeoutMs);
        }

        public void Dispose()
        {
            if (disposed)
                return;

            disposed = true;

            try
            {
                stream.Dispose();
            }
            catch (Exception)
            {
            }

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
