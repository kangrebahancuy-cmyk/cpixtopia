using System;
using System.Collections.Generic;
using System.Data;
using System.Text;
using FeatherNet;
using Kernys.Bson;
using Microsoft.Data.Sqlite;
using PixelWorldsServer2.DataManagement;
using PixelWorldsServer2.Networking.Server;

namespace PixelWorldsServer2
{
    public class Player
    {
        private PWServer pServer = null;
        public PlayerSettings pSettings = null;
        public bool isInGame = false; // when the player has logon and is inside.
        public bool sendPing = false;
        public bool isLoadingWorld = false;
        /// <summary>Set when the database row of this session no longer exists (account merge).</summary>
        public bool suppressSave = false;

        /// <summary>Set by /login: the session leaves the cache once its reply reached the socket.</summary>
        public bool removeFromCacheAfterReply = false;

        public bool IsOnline() => isInGame && Client != null;

        public struct PlayerData
        {
            public Player player;

            public uint UserID;
            public int Gems, Coins;
            public string CognitoID, Token;
            public string Name;
            public string LastIP;
            public PlayerInventory Inventory;
            public double PosX, PosY;
            public int Anim, Dir;
            public BSONObject BSON;
        }

        private PlayerData pData; // basically acts like a save, this is not the data that is assigned to the FeatherNet session itself.
        private FeatherClient fClient = null;
        private readonly List<BSONObject> packets = new List<BSONObject>();
        private readonly object packetLock = new object();
        public World.WorldSession world = null;

        public string GetWorldName()
        {
            if (world == null)
                return "[WORLD MENU]";

            return world.WorldName;
        }

        public Player(FeatherClient fClient = null)
        {
            InitializeDefaults();

            if (fClient != null)
            {
                this.fClient = fClient;
                pServer = fClient.link as PWServer;

                fClient.data = pData; // interlink
            }
        }

        private void InitializeDefaults()
        {
            pSettings = new PlayerSettings();

            pData.player = this;
            pData.UserID = 0;
            pData.Gems = 0;
            pData.Coins = 0;
            pData.CognitoID = string.Empty;
            pData.Token = string.Empty;
            pData.Name = string.Empty;
            pData.LastIP = "0.0.0.0";
            pData.Inventory = new PlayerInventory();
            pData.BSON = new BSONObject();
            pData.PosX = 0;
            pData.PosY = 0;
            pData.Anim = 0;
            pData.Dir = 0;
        }

        public Player(SqliteDataReader reader)
        {
            InitializeDefaults();

            pData.player = this;

            pSettings = new PlayerSettings(ReadInt(reader, "Settings"));
            pData.UserID = (uint)ReadLong(reader, "ID");
            pData.Gems = ReadInt(reader, "Gems");
            pData.Coins = ReadInt(reader, "ByteCoins");
            pData.Name = ReadString(reader, "Name");
            pData.LastIP = ReadString(reader, "IP");
            pData.CognitoID = ReadString(reader, "CognitoID");
            pData.Token = ReadString(reader, "Token");

            byte[] invData = ReadBlob(reader, "Inventory");
            byte[] bsonData = ReadBlob(reader, "BSON");

            if (bsonData != null && bsonData.Length > 0)
            {
                try
                {
                    pData.BSON = SimpleBSON.Load(bsonData);
                }
                catch (Exception ex)
                {
                    Util.LogWarning($"Stored BSON of player {pData.UserID} could not be parsed ({ex.Message}); starting with an empty document.");
                    pData.BSON = new BSONObject();
                }
            }

            if (pData.BSON == null)
                pData.BSON = new BSONObject();

            pData.Inventory = new PlayerInventory(invData);
        }

        private static object ReadRaw(SqliteDataReader reader, string column)
        {
            try
            {
                int ordinal = reader.GetOrdinal(column);

                if (reader.IsDBNull(ordinal))
                    return null;

                return reader.GetValue(ordinal);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static long ReadLong(SqliteDataReader reader, string column)
        {
            object raw = ReadRaw(reader, column);

            if (raw == null)
                return 0;

            try
            {
                return Convert.ToInt64(raw, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static int ReadInt(SqliteDataReader reader, string column)
        {
            long value = ReadLong(reader, column);

            if (value > int.MaxValue)
                return int.MaxValue;

            if (value < int.MinValue)
                return int.MinValue;

            return (int)value;
        }

        private static string ReadString(SqliteDataReader reader, string column)
        {
            object raw = ReadRaw(reader, column);
            return raw == null ? string.Empty : Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture);
        }

        private static byte[] ReadBlob(SqliteDataReader reader, string column)
        {
            object raw = ReadRaw(reader, column);

            if (raw is byte[] bytes)
                return bytes;

            return null;
        }

        public FeatherClient Client { get { return fClient; } }

        public ref PlayerData Data => ref pData;

        public void Tick()
        {
            FeatherClient client = Client;

            if (client == null)
                return;

            BSONObject[] pending;

            lock (packetLock)
            {
                if (packets.Count == 0)
                    return;

                pending = packets.ToArray();
                packets.Clear();
            }

            foreach (BSONObject packet in pending)
                client.Send(packet);
        }

        public void SendPing()
        {
            if (Client == null)
                return; // nothing to send to (the session is offline in the cache)

            lock (packetLock)
            {
                foreach (BSONObject pac in packets)
                {
                    if (pac != null && pac.TryGetValue("ID", out BSONValue id) && id != null && id.stringValue == MsgLabels.Ident.Ping)
                        return;
                }
            }

            Send(ref MsgLabels.pingBson);
        }

        public void SetClient(FeatherClient fClient)
        {
            this.fClient = fClient;

            if (fClient != null)
            {
                if (fClient.link != null)
                    pServer = fClient.link as PWServer;

                fClient.data = pData;
            }
        }

        public PWServer GetServer() => pServer;

        /// <summary>Attaches a server instance (used for players loaded from the database).</summary>
        public void SetServer(PWServer server)
        {
            if (server != null)
                pServer = server;
        }

        /// <summary>Asks the client to reload its player data (the original "DR" mechanism).</summary>
        public void ForceResync()
        {
            BSONObject dr = new BSONObject("DR");
            Send(ref dr);
        }

        public void SelfChat(string txt)
        {
            if (world == null)
                return;

            BSONObject c = new BSONObject("WCM");
            c[MsgLabels.ChatMessageBinary] = Util.CreateChatMessage("<color=#FF0000>System",
                world.WorldName,
                world.WorldName,
                1,
                txt);

            Send(ref c);
        }

        public void Send(ref BSONObject packet)
        {
            if (packet == null)
                return;

            lock (packetLock)
            {
                if (packets.Count > 512)
                {
                    Util.LogWarning($"Packet queue of player {pData.UserID} is overflowing, dropping the oldest entry.");
                    packets.RemoveAt(0);
                }

                packets.Add(packet);
            }
        }

        public void ClearPendingPackets()
        {
            lock (packetLock)
            {
                packets.Clear();
            }
        }

        public void RemoveGems(int amt)
        {
            if (amt <= 0)
                return;

            long result = (long)pData.Gems - amt;

            if (result < 0)
                result = 0;

            pData.Gems = (int)result;

            BSONObject bObj = new BSONObject("RG");
            bObj["Amt"] = amt;

            Send(ref bObj);
        }

        public void AddGems(int amt)
        {
            if (amt <= 0)
                return;

            long result = (long)pData.Gems + amt;

            if (result > int.MaxValue)
                result = int.MaxValue;

            pData.Gems = (int)result;

            BSONObject bObj = new BSONObject("GG");
            bObj["Amt"] = amt;

            Send(ref bObj);
        }

        /// <summary>Sets the gem amount to an absolute value (admin console). Client stays in sync.</summary>
        public void SetGems(int amount)
        {
            if (amount < 0)
                amount = 0;

            int diff = amount - pData.Gems;

            if (diff == 0)
                return;

            if (diff > 0)
                AddGems(diff);
            else
                RemoveGems(-diff);
        }

        public bool IsUnregistered()
        {
            return !string.IsNullOrEmpty(pData.Name) && pData.Name.StartsWith("Subject_", StringComparison.Ordinal);
        }

        public bool IsRegistered()
        {
            return !IsUnregistered();
        }

        public void Save()
        {
            Save(out _);
        }

        /// <summary>
        /// Persists gems, coins, inventory, settings, BSON and identity data.
        /// Player data is written through parameterized statements so names with special
        /// characters (and the migration from the old provider) can never break the query.
        /// </summary>
        public bool Save(out string error)
        {
            error = string.Empty;

            if (suppressSave)
            {
                error = "This session was merged into another account and is not saved.";
                return false;
            }

            if (pServer == null)
                pServer = Util.staticServer;

            if (pServer == null)
            {
                error = "Player is not attached to a server.";
                return false;
            }

            var sql = pServer.GetSQL();

            if (sql == null || !sql.IsOpen)
            {
                error = "Database connection is not open.";
                Util.LogError("Cannot save player: " + error);
                return false;
            }

            try
            {
                StringBuilder query = new StringBuilder();
                query.Append("UPDATE players SET ");
                query.Append("Gems=@Gems, ");
                query.Append("ByteCoins=@ByteCoins, ");
                query.Append("IP=@IP, ");
                query.Append("Inventory=@Inventory, ");
                query.Append("Settings=@Settings, ");
                query.Append("BSON=@BSON, ");
                query.Append("CognitoID=@CognitoID, ");
                query.Append("Token=@Token ");

                bool saveName = !string.IsNullOrEmpty(pData.Name);

                if (saveName)
                    query.Append(", Name=@Name ");

                query.Append("WHERE ID=@ID");

                SqliteCommand cmd = sql.Make(query.ToString());

                if (cmd == null)
                {
                    error = "Could not create SQL command.";
                    Util.LogError("Cannot save player: " + error);
                    return false;
                }

                cmd.Parameters.AddWithValue("@Gems", pData.Gems);
                cmd.Parameters.AddWithValue("@ByteCoins", pData.Coins);
                cmd.Parameters.AddWithValue("@IP", pData.LastIP ?? "0.0.0.0");
                cmd.Parameters.AddWithValue("@Settings", pSettings == null ? 0 : pSettings.GetSettings());

                if (pData.BSON == null)
                    pData.BSON = new BSONObject();

                byte[] bsonData = SimpleBSON.Dump(pData.BSON);
                cmd.Parameters.Add("@BSON", SqliteType.Blob).Value = bsonData ?? Array.Empty<byte>();

                byte[] invData = pData.Inventory == null ? Array.Empty<byte>() : pData.Inventory.Serialize();
                cmd.Parameters.Add("@Inventory", SqliteType.Blob).Value = invData;

                cmd.Parameters.AddWithValue("@CognitoID", pData.CognitoID ?? string.Empty);
                cmd.Parameters.AddWithValue("@Token", pData.Token ?? string.Empty);

                if (saveName)
                    cmd.Parameters.AddWithValue("@Name", pData.Name);

                cmd.Parameters.AddWithValue("@ID", (long)pData.UserID);

                int updated = sql.PreparedQuery(cmd);

                if (updated > 0)
                {
                    Util.Log($"Player ID: {pData.UserID} ('{pData.Name}') saved.");
                    return true;
                }

                error = $"No row was updated for player ID {pData.UserID}.";
                Util.LogError("Player save failed: " + error);

                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Util.LogError($"Player save failed for ID {pData.UserID}: {ex.Message}");
                return false;
            }
        }
    }
}
