using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Kernys.Bson;
using PixelWorldsServer2.Networking;

namespace PixelWorldsServer2.Tests
{
    /// <summary>
    /// A minimal Pixel Worlds v103 protocol client: it speaks exactly the same framing as the
    /// real client (4 byte little endian length + BSON document with "mc"/"m0..mN") and is
    /// used to drive the server over a real TCP socket.
    /// </summary>
    internal sealed class TestClient : IDisposable
    {
        private readonly TcpClient tcp;
        private readonly NetworkStream stream;
        private readonly Queue<BSONObject> messages = new Queue<BSONObject>();

        public string CogID = "test-cognito";
        public string CogToken = "test-token";
        public uint UserID;
        public string Name = string.Empty;

        public TestClient(int port, string cogID = null, string cogToken = null)
        {
            // Every client is its own account unless an identity is passed explicitly.
            CogID = cogID ?? "cognito-" + Guid.NewGuid().ToString("N");
            CogToken = cogToken ?? "token-" + Guid.NewGuid().ToString("N");

            tcp = new TcpClient();
            tcp.Connect(IPAddress.Loopback, port);
            tcp.NoDelay = true;
            stream = tcp.GetStream();
        }

        public bool IsConnected
        {
            get
            {
                try
                {
                    return tcp.Connected;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        public void Send(params BSONObject[] packets)
        {
            BSONObject batch = new BSONObject();

            for (int i = 0; i < packets.Length; i++)
                batch[$"m{i}"] = packets[i];

            batch["mc"] = packets.Length;

            byte[] payload = SimpleBSON.Dump(batch);
            int frameLength = payload.Length + 4;
            byte[] frame = new byte[frameLength];

            Array.Copy(BitConverter.GetBytes(frameLength), frame, 4);
            Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);

            stream.Write(frame, 0, frame.Length);
            stream.Flush();
        }

        private bool WaitForData(int timeoutMs)
        {
            long deadline = Environment.TickCount64 + timeoutMs;

            while (Environment.TickCount64 < deadline)
            {
                try
                {
                    if (tcp.Available > 0)
                        return true;
                }
                catch (Exception)
                {
                    return false;
                }

                Thread.Sleep(2);
            }

            return false;
        }

        private bool ReadExact(byte[] buffer, int offset, int count, int timeoutMs)
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            int read = 0;

            while (read < count)
            {
                if (Environment.TickCount64 > deadline)
                    return false;

                int got;

                try
                {
                    got = stream.Read(buffer, offset + read, count - read);
                }
                catch (Exception)
                {
                    return false;
                }

                if (got <= 0)
                    return false;

                read += got;
            }

            return true;
        }

        /// <summary>Reads one batch and appends its messages to the internal queue.</summary>
        public bool Pump(int timeoutMs)
        {
            if (!WaitForData(timeoutMs))
                return false;

            byte[] header = new byte[4];

            if (!ReadExact(header, 0, 4, 3000))
                return false;

            int frameLength = BitConverter.ToInt32(header, 0);

            if (frameLength <= 4 || frameLength > 200000)
                throw new InvalidOperationException($"The server sent an invalid frame length ({frameLength}).");

            byte[] payload = new byte[frameLength - 4];

            if (!ReadExact(payload, 0, payload.Length, 10000))
                return false;

            BSONObject batch = SimpleBSON.Load(payload);
            int count = BsonHelper.GetInt(batch, "mc", 0);

            for (int i = 0; i < count; i++)
            {
                BSONObject message = BsonHelper.GetObject(batch, $"m{i}");

                if (message != null)
                    messages.Enqueue(message);
            }

            return true;
        }

        /// <summary>Waits for a message. <paramref name="id"/> null = any message.</summary>
        public BSONObject WaitFor(string id, int timeoutMs = 5000)
        {
            return WaitFor(id, null, timeoutMs);
        }

        public BSONObject WaitFor(string id, Func<BSONObject, bool> predicate, int timeoutMs = 5000)
        {
            long deadline = Environment.TickCount64 + timeoutMs;

            while (Environment.TickCount64 < deadline)
            {
                while (messages.Count > 0)
                {
                    BSONObject message = messages.Dequeue();

                    if (id != null && BsonHelper.GetString(message, "ID", string.Empty) != id)
                        continue;

                    if (predicate != null && !predicate(message))
                        continue;

                    return message;
                }

                Pump(50);
            }

            return null;
        }

        // ------------------------------------------------------------------ protocol helpers

        public BSONObject VersionCheck()
        {
            Send(new BSONObject("VChk"));
            return WaitFor("VChk", 5000);
        }

        public BSONObject Login(string cogID = null, string cogToken = null, int timeoutMs = 8000)
        {
            if (cogID != null)
                CogID = cogID;

            if (cogToken != null)
                CogToken = cogToken;

            Send(BuildPlayerDataRequest());

            BSONObject response = WaitFor(null, m => BsonHelper.Has(m, "pD"), timeoutMs);

            if (response == null)
                throw new InvalidOperationException("The server did not answer the login (GPd) request.");

            ApplyLoginResponse(response);

            return response;
        }

        /// <summary>
        /// Login exactly like the v103 client of the reference server: no Cognito id, only the
        /// login token. The first login has an empty token and the server answers with
        /// "LoginTokenUpdate"; every following login sends that token back.
        /// Returns the token the server issued (null when a known token was reused).
        /// </summary>
        public string LoginWithToken(string token, int timeoutMs = 8000)
        {
            CogID = string.Empty;
            CogToken = token ?? string.Empty;

            Send(BuildPlayerDataRequest());

            string issued = null;
            BSONObject response = null;
            long deadline = Environment.TickCount64 + timeoutMs;

            // A first logon answers with LoginTokenUpdate + GPd, a known token only with GPd.
            // Both packets have to be consumed in arrival order, otherwise waiting for the token
            // packet would throw the GPd answer away.
            while (response == null && Environment.TickCount64 < deadline)
            {
                BSONObject message = WaitFor(null, 50);

                if (message == null)
                    continue;

                if (BsonHelper.GetString(message, "ID", string.Empty) == "LoginTokenUpdate")
                {
                    string value = BsonHelper.GetString(message, "Tk", string.Empty);

                    if (value.Length > 0)
                    {
                        issued = value;
                        CogToken = value;
                    }

                    continue;
                }

                if (BsonHelper.Has(message, "pD"))
                    response = message;
            }

            if (response == null)
                throw new InvalidOperationException("The server did not answer the login (GPd) request.");

            ApplyLoginResponse(response);

            return issued;
        }

        private BSONObject BuildPlayerDataRequest()
        {
            BSONObject gpd = new BSONObject("GPd");
            gpd["CoID"] = CogID;
            gpd["Tk"] = CogToken;
            return gpd;
        }

        private void ApplyLoginResponse(BSONObject response)
        {
            string userIDHex = BsonHelper.GetString(response, "U", string.Empty);

            if (userIDHex.Length > 0)
                UserID = uint.Parse(userIDHex, System.Globalization.NumberStyles.HexNumber);

            Name = BsonHelper.GetString(response, "rUN", string.Empty);
        }

        public bool JoinWorld(string worldName, int timeoutMs = 8000)
        {
            BSONObject request = new BSONObject("TTjW");
            request["W"] = worldName;
            Send(request);

            BSONObject response = WaitFor("TTjW", timeoutMs);

            if (response == null)
                return false;

            return BsonHelper.GetInt(response, "JR", -1) == 0;
        }

        public BSONObject LoadWorld(string worldName, int timeoutMs = 15000)
        {
            BSONObject request = new BSONObject("Gw");
            request["W"] = worldName;
            Send(request);

            BSONObject response = WaitFor("GWC", timeoutMs);

            if (response != null)
            {
                BSONObject loaded = new BSONObject("GSb");
                Send(loaded);
            }

            return response;
        }

        /// <summary>Sends a chat line and returns the "System" reply (null when there is none).</summary>
        public string Chat(string text, int timeoutMs = 5000)
        {
            BSONObject chat = new BSONObject("WCM");
            chat["msg"] = text;
            Send(chat);

            BSONObject reply = WaitFor("WCM", m =>
            {
                BSONObject cmb = BsonHelper.GetObject(m, "CmB");

                if (cmb == null)
                    return false;

                return BsonHelper.GetString(cmb, "nick", string.Empty).Contains("System", StringComparison.OrdinalIgnoreCase);
            }, timeoutMs);

            if (reply == null)
                return null;

            BSONObject payload = BsonHelper.GetObject(reply, "CmB");

            return payload == null ? null : BsonHelper.GetString(payload, "message", string.Empty);
        }

        /// <summary>Waits for a broadcast chat message that contains the given text.</summary>
        public string WaitForBroadcast(Func<string, bool> match, int timeoutMs = 5000)
        {
            BSONObject reply = WaitFor("BGM", m =>
            {
                BSONObject cmb = BsonHelper.GetObject(m, "CmB");

                if (cmb == null)
                    return false;

                return match(BsonHelper.GetString(cmb, "message", string.Empty));
            }, timeoutMs);

            if (reply == null)
                return null;

            BSONObject payload = BsonHelper.GetObject(reply, "CmB");

            return payload == null ? null : BsonHelper.GetString(payload, "message", string.Empty);
        }

        public void Move(double x, double y)
        {
            BSONObject move = new BSONObject("mP");
            move["x"] = x;
            move["y"] = y;
            move["a"] = 0;
            move["d"] = 0;
            move["t"] = 0L;
            Send(move);
        }

        public void Disconnect()
        {
            try
            {
                tcp.Client.Shutdown(SocketShutdown.Both);
            }
            catch (Exception)
            {
            }

            try
            {
                tcp.Close();
            }
            catch (Exception)
            {
            }
        }

        public void Dispose() => Disconnect();
    }
}
