using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using FeatherNet;
using Kernys.Bson;
using PixelWorldsServer2.Database;
using PixelWorldsServer2.DataManagement;
using PixelWorldsServer2.World;
using static PixelWorldsServer2.World.WorldInterface;

namespace PixelWorldsServer2.Networking.Server
{
    /// <summary>
    /// Decodes the BSON packets of the Pixel Worlds v103 client and answers them.
    ///
    /// Every packet identifier, field name and field order is identical to the original
    /// implementation - the migration only makes the decoding defensive:
    ///  * a malformed message can no longer throw out of the packet loop and kill the server,
    ///  * missing/typed-wrong fields fall back to sane defaults instead of null references,
    ///  * "mc" is validated, so a client cannot make the server loop a million times,
    ///  * chat commands are dispatched through <see cref="PlayerCommands"/>.
    /// </summary>
    public class MessageHandler
    {
        private const int MaxMessagesPerPacket = 128;

        private readonly PWServer pServer;
        private readonly PlayerCommands commands;

        private static byte[] playerDataTemplate = null;
        private static BSONObject playerDataPrototype = null;
        private static readonly object templateLock = new object();

        public MessageHandler(PWServer pwServer)
        {
            pServer = pwServer;
            commands = new PlayerCommands(pwServer);
        }

        public PlayerCommands Commands => commands;

        // ------------------------------------------------------------------ packet loop

        public void ProcessBSONPacket(FeatherClient client, BSONObject bObj)
        {
            if (pServer == null)
            {
                Util.LogError("Cannot process a BSON packet when pServer is null!");
                return;
            }

            if (client == null || bObj == null)
                return;

            // The exact bytes of this packet (packets are dispatched in arrival order per client).
            client.payloadHistory.TryDequeue(out byte[] rawPayload);

            if (!bObj.ContainsKey(MsgLabels.MessageCount))
            {
                Util.LogWarning($"Invalid BSON packet (no '{MsgLabels.MessageCount}') from {client.GetIPString()}: " +
                                $"keys=[{string.Join(",", bObj.Keys)}].");

                DumpRejectedPacket(client, rawPayload);

                if (TryDispatchWithoutCounter(client, bObj))
                    return;

                IgnoreUnusablePacket(client);
                return;
            }

            int messageCount = BsonHelper.GetInt(bObj, MsgLabels.MessageCount, 0);

            if (messageCount == 0)
            {
                // The v103 client really does send empty batches: on the wire it is
                // 17 00 00 00 | 0D 00 00 00 10 'm' 'c' 00 00 00 00 00 00, i.e. a valid BSON
                // document {"mc": 0}. The original server ignored those (its loop simply ran
                // zero times). Treating them as an error and closing the connection is what made
                // the client show "Critical login error...", so an empty batch is a no-op now.
                client.badPackets = 0;
                NoteEmptyBatch(client);
                return;
            }

            if (messageCount < 0 || messageCount > MaxMessagesPerPacket)
            {
                BsonHelper.TryGet(bObj, MsgLabels.MessageCount, out BSONValue counter);

                Util.LogWarning($"Invalid message count ({messageCount}, bson type {counter?.valueType}) from " +
                                $"{client.GetIPString()}: keys=[{string.Join(",", bObj.Keys)}].");

                // A v103 client whose counter cannot be read used to be disconnected right here,
                // which the client shows as "Critical login error...". The messages themselves
                // are usually still in the packet, so dispatch them instead of dropping the
                // session. Nothing is accepted that would not be accepted with a valid counter:
                // the same dispatch, the same ID whitelist.
                DumpRejectedPacket(client, rawPayload);

                if (TryDispatchWithoutCounter(client, bObj))
                    return;

                IgnoreUnusablePacket(client);
                return;
            }

            for (int i = 0; i < messageCount; i++)
            {
                BSONObject mObj = BsonHelper.GetObject(bObj, $"m{i}");

                if (mObj == null)
                {
                    Util.LogWarning($"Message object 'm{i}' is missing in a packet from {client.GetIPString()}.");
                    continue;
                }

                string mID = BsonHelper.GetString(mObj, MsgLabels.MessageID, string.Empty);

                if (mID.Length == 0)
                {
                    Util.LogWarning($"Message 'm{i}' has no ID (from {client.GetIPString()}).");
                    continue;
                }

                // The player object may be created by "GPd" inside the very same packet.
                Player p = client.data == null ? null : ((Player.PlayerData)client.data).player;

                try
                {
                    Dispatch(client, p, mID, mObj);
                }
                catch (Exception ex)
                {
                    Util.LogError($"Failed to handle message '{mID}' from {client.GetIPString()}: {ex.GetType().Name}: {ex.Message}");
                }
            }

            client.badPackets = 0;
        }

        /// <summary>
        /// Counts an empty batch ("mc": 0) and reports it once per 100 packets, so it stays visible
        /// in the log (a client that only sends empty batches never finishes its logon) without
        /// flooding it - the v103 client sends these continuously.
        /// </summary>
        private static void NoteEmptyBatch(FeatherClient client)
        {
            client.emptyBatches++;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            if (client.emptyBatchWindowStartMs == 0)
                client.emptyBatchWindowStartMs = now;

            if (client.emptyBatches % 100 != 0)
            {
                Util.Trace($"Empty message batch (heartbeat) from {client.GetIPString()}, ignored.");

                return;
            }

            double seconds = (now - client.emptyBatchWindowStartMs) / 1000.0;

            Util.Log($"{client.emptyBatches} empty message batches from {client.GetIPString()} " +
                     $"({(seconds > 0.0 ? (client.emptyBatches / seconds).ToString("0.0", CultureInfo.InvariantCulture) : "?")}/s) - " +
                     "the client is waiting for something, it has not sent any message yet.");

            client.emptyBatchWindowStartMs = now;
        }

        /// <summary>
        /// A single packet that cannot be dispatched is ignored (the client may simply have sent a
        /// keep-alive with a null counter); ten in a row close the connection so a broken client
        /// cannot sit in the cache forever.
        /// </summary>
        private static void IgnoreUnusablePacket(FeatherClient client)
        {
            client.badPackets++;

            if (client.badPackets >= 10)
            {
                Util.LogWarning($"{client.badPackets} unusable packets in a row from {client.GetIPString()}, closing the connection.");
                client.DisconnectLater();
                return;
            }

            Util.LogWarning($"Ignoring unusable packet from {client.GetIPString()} ({client.badPackets}/10 before the connection is closed).");
        }

        /// <summary>
        /// Stores the exact bytes of a packet that could not be processed (always, not only with
        /// --trace): a rejected login packet is otherwise impossible to diagnose remotely.
        /// </summary>
        private static void DumpRejectedPacket(FeatherClient client, byte[] payload)
        {
            try
            {
                if (payload == null || payload.Length == 0)
                    payload = client.lastPayload;

                if (payload == null || payload.Length == 0)
                    return;

                string file = "rejected-packet.bin";

                File.WriteAllBytes(file, payload);

                Util.LogWarning($"Rejected packet ({payload.Length} bytes) from {client.GetIPString()} written to {file}: " +
                                Util.HexDump(payload, 256));
            }
            catch (Exception ex)
            {
                Util.LogWarning("Could not write the rejected packet: " + ex.Message);
            }
        }

        /// <summary>
        /// Dispatches the message objects of a packet whose "mc" counter is missing/unreadable
        /// ("m0".."mN"), or the packet itself when it is a single, unwrapped message.
        /// Returns false when the packet contains nothing that can be dispatched.
        /// </summary>
        private bool TryDispatchWithoutCounter(FeatherClient client, BSONObject bObj)
        {
            int dispatched = 0;

            for (int i = 0; i < MaxMessagesPerPacket; i++)
            {
                BSONObject mObj = BsonHelper.GetObject(bObj, $"m{i}");

                if (mObj == null)
                    break;

                if (DispatchSingle(client, mObj, $"m{i} (no usable counter)"))
                    dispatched++;
            }

            if (dispatched == 0 && BsonHelper.GetString(bObj, MsgLabels.MessageID, string.Empty).Length > 0)
            {
                if (DispatchSingle(client, bObj, "unwrapped message"))
                    dispatched++;
            }

            if (dispatched == 0)
            {
                // Last resort: dispatch every embedded object that carries an "ID". The counter is
                // only a loop bound, the message IDs are what drives the protocol, and Dispatch
                // ignores everything it does not know.
                foreach (BSONValue value in bObj.Values)
                {
                    if (value == null || value.valueType != BSONValue.ValueType.Object)
                        continue;

                    BSONObject candidate = value as BSONObject;

                    if (candidate == null || BsonHelper.GetString(candidate, MsgLabels.MessageID, string.Empty).Length == 0)
                        continue;

                    if (DispatchSingle(client, candidate, "embedded message"))
                        dispatched++;
                }
            }

            if (dispatched == 0)
            {
                Util.LogWarning($"Packet from {client.GetIPString()} carried no usable message; closing the connection.");
                return false;
            }

            Util.LogWarning($"Recovered {dispatched} message(s) from a packet of {client.GetIPString()} without a usable message counter.");
            return true;
        }

        private bool DispatchSingle(FeatherClient client, BSONObject mObj, string where)
        {
            string mID = BsonHelper.GetString(mObj, MsgLabels.MessageID, string.Empty);

            if (mID.Length == 0)
            {
                Util.LogWarning($"Message {where} has no ID (from {client.GetIPString()}).");
                return false;
            }

            Player p = client.data == null ? null : ((Player.PlayerData)client.data).player;

            try
            {
                Dispatch(client, p, mID, mObj);
                return true;
            }
            catch (Exception ex)
            {
                Util.LogError($"Failed to handle message '{mID}' ({where}) from {client.GetIPString()}: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        private void Dispatch(FeatherClient client, Player p, string mID, BSONObject mObj)
        {
            Util.Trace($"dispatch '{mID}' from {client.GetIPString()} ({mObj.Count} field(s)){(p == null ? ", no player yet" : string.Empty)}");
            switch (mID)
            {
                case MsgLabels.Ident.VersionCheck:
                    {
                        BSONObject resp = new BSONObject();
                        resp[MsgLabels.MessageID] = MsgLabels.Ident.VersionCheck;
                        resp[MsgLabels.VersionNumberKey] = pServer.Version;
                        client.Send(resp);

                        Util.Log($"Version check from {client.GetIPString()} (answered {pServer.Version}).");
                        break;
                    }

                case MsgLabels.Ident.GetPlayerData:
                    HandlePlayerLogon(client, mObj);
                    break;

                case MsgLabels.Ident.TryToJoinWorld:
                    HandleTryToJoinWorld(p, mObj);
                    break;

                case "TTJWR":
                    HandleTryToJoinWorldRandom(p);
                    break;

                case MsgLabels.Ident.GetWorld:
                    HandleGetWorld(p, mObj);
                    break;

                // The reference server (example/fix-critical=login -> Server/Event/EventHandler.cs,
                // IgnoredPacket) does not answer any of these. Answering them is worse than
                // ignoring them: an echoed "GSb" (scoreboard data) makes the client throw while it
                // is still loading the world, and it drops back to the loading screen.
                case "GSb": // scoreboard data
                case "GFLi": // friend list
                case "A": // achievement progress
                case "iEC": // instruction event completed
                case "ULS": // update location status
                case "gLSI": // live stream info
                case "WREU": // world random event update
                case "BcsU":
                case "TState":
                    break;

                case "WCM":
                    HandleWorldChatMessage(p, mObj);
                    break;

                case "MWli":
                    HandleMoreWorldInfo(p, mObj);
                    break;

                case "PSicU":
                    HandlePlayerStatusChange(p, mObj);
                    break;

                case "BIPack":
                    HandleShopPurchase(p, mObj);
                    break;

                case "RenamePlayer":
                    HandleRenamePlayer(p, mObj);
                    break;

                case "rOP": // request other players
                    {
                        // The reference answers rOP with an empty packet of the same ID before it
                        // tells the other players about us, and the client waits for that one.
                        BSONObject rsp = new BSONObject("rOP");
                        p?.Send(ref rsp);

                        HandleSpawnPlayer(p, mObj);
                        HandleRequestOtherPlayers(p, mObj);
                        break;
                    }

                case "GM":
                    HandleGlobalMessage(p, mObj);
                    break;

                case "RtP":
                    break;

                case MsgLabels.Ident.LeaveWorld:
                    HandleLeaveWorld(p, mObj);
                    break;

                case "rAI": // request AI (bots, etc.)??
                    HandleRequestAI(p, mObj);
                    break;

                case "rAIp":
                    HandleRequestAIp(p, mObj);
                    break;

                case "Rez":
                    {
                        if (p == null || p.world == null)
                            break;

                        mObj[MsgLabels.UserID] = p.Data.UserID.ToString("X8");
                        p.world.Broadcast(ref mObj, p);
                        break;
                    }

                case MsgLabels.Ident.WearableUsed:
                    HandleWearableUsed(p, mObj);
                    break;

                case MsgLabels.Ident.WearableRemoved:
                    HandleWearableRemoved(p, mObj);
                    break;

                case "C":
                    HandleCollect(p, BsonHelper.GetInt(mObj, "CollectableID", -1));
                    break;

                case "RsP":
                    HandleRespawn(p, mObj);
                    break;

                case "GAW":
                    HandleGetActiveWorlds(p);
                    break;

                case "TDmg":
                    {
                        if (p != null && p.world != null)
                        {
                            BSONObject rsp = new BSONObject("UD");
                            rsp[MsgLabels.UserID] = p.Data.UserID.ToString("X8");
                            rsp["x"] = p.world.SpawnPointX;
                            rsp["y"] = p.world.SpawnPointY;
                            rsp["DBl"] = 0;

                            p.world.Broadcast(ref rsp);
                            p.Send(ref mObj);
                        }
                        break;
                    }

                case "XPCl":
                    break;

                case "PDC":
                    {
                        if (p != null && p.world != null)
                        {
                            BSONObject rsp = new BSONObject();
                            rsp[MsgLabels.MessageID] = "UD";
                            rsp[MsgLabels.UserID] = p.Data.UserID.ToString("X8");
                            rsp["x"] = p.world.SpawnPointX;
                            rsp["y"] = p.world.SpawnPointY;
                            rsp["DBl"] = 0;

                            p.world.Broadcast(ref rsp);
                            p.Send(ref mObj);
                        }
                        break;
                    }

                case "Di":
                    HandleDropItem(p, mObj);
                    break;

                case "mp":
                    // Not sure ^^
                    break;

                case MsgLabels.Ident.MovePlayer:
                    HandleMovePlayer(p, mObj);
                    break;

                case MsgLabels.Ident.SetBlock:
                    HandleSetBlock(p, mObj);
                    break;

                case MsgLabels.Ident.SetBackgroundBlock:
                    HandleSetBackgroundBlock(p, mObj);
                    break;

                case MsgLabels.Ident.HitBlock:
                    HandleHitBlock(p, mObj);
                    break;

                case MsgLabels.Ident.HitBackgroundBlock:
                    HandleHitBackground(p, mObj);
                    break;

                case MsgLabels.Ident.SyncTime:
                    HandleSyncTime(client);
                    break;

                default:
                    // Keeping the ping answer preserves the behaviour of the original server, but
                    // an unknown ID is now reported: silently answering a request the client is
                    // waiting for looks exactly like a hung login.
                    Util.LogWarning($"Unhandled message '{mID}' from {client.GetIPString()} (answered with a ping).");
                    pServer.OnPing(client, 1);
                    break;
            }
        }

        // ------------------------------------------------------------------ logon

        private static byte[] GetPlayerDataTemplate()
        {
            lock (templateLock)
            {
                if (playerDataTemplate != null)
                    return playerDataTemplate;

                // template for playerdata, too painful to reverse rn so I am just gonna modify whats needed.
                playerDataTemplate = File.ReadAllBytes("player.dat").Skip(4).ToArray();
                return playerDataTemplate;
            }
        }

        /// <summary>
        /// The captured v103 player data document (player.dat -> m0.pD). It already contains the
        /// fields the client knows about, so it is used as the base of the outgoing pD and every
        /// field this server manages is overwritten afterwards.
        /// </summary>
        private static BSONObject GetPlayerDataPrototype()
        {
            lock (templateLock)
            {
                if (playerDataPrototype != null)
                    return playerDataPrototype;

                try
                {
                    BSONObject wrapper = SimpleBSON.Load(GetPlayerDataTemplate())[MsgLabels.MessageIndex + "0"] as BSONObject;

                    if (wrapper == null)
                    {
                        Util.LogWarning("player.dat has no 'm0' player data wrapper; a minimal pD document is used.");
                        return null;
                    }

                    byte[] pdBytes = BsonHelper.GetBinary(wrapper, MsgLabels.PlayerDataBinary);

                    if (pdBytes == null || pdBytes.Length == 0)
                    {
                        Util.LogWarning("player.dat has no pD document; a minimal pD document is used.");
                        return null;
                    }

                    playerDataPrototype = SimpleBSON.Load(pdBytes);
                }
                catch (Exception ex)
                {
                    Util.LogWarning("Could not read the player data prototype from player.dat: " + ex.Message);
                    return null;
                }

                return playerDataPrototype;
            }
        }

        /// <summary>The captured "m0" document of player.dat (a real GPd reply), or null.</summary>
        private static BSONObject GetCapturedLogonReply()
        {
            lock (templateLock)
            {
                try
                {
                    return SimpleBSON.Load(GetPlayerDataTemplate())[MsgLabels.MessageIndex + "0"] as BSONObject;
                }
                catch (Exception ex)
                {
                    Util.LogWarning("Could not read the captured GPd reply from player.dat: " + ex.Message);
                    return null;
                }
            }
        }

        private static BSONObject ClonePlayerData(BSONObject source)
        {
            if (source == null)
                return new BSONObject("pD");

            try
            {
                BSONObject copy = SimpleBSON.Load(SimpleBSON.Dump(source));
                return copy ?? new BSONObject("pD");
            }
            catch (Exception ex)
            {
                Util.LogWarning("Could not copy the player data prototype: " + ex.Message);
                return new BSONObject("pD");
            }
        }

        /// <summary>The tutorial worlds the v103 client knows about (same order as the reference server).</summary>
        private static readonly string[] TutorialWorldNames = new string[11]
        {
            "TUTORIAL1", "TUTORIAL2", "TUTORIAL3", "TUTORIAL4", "TUTORIAL5", "TUTORIAL6",
            "TUTORIAL7", "TUTORIAL8", "TUTORIAL9", "TUTORIAL10", "TUTORIAL11"
        };

        /// <summary>
        /// Adds the pD fields that the v103 client expects but that the captured template
        /// (an older capture stored in player.dat) does not contain. The default values are the
        /// ones the reference v103 server sends (example/Pixel-Worlds-Server-main,
        /// PixelWorldsServer.Protocol/Packet/Response/PlayerDataResponse.cs).
        /// </summary>
        private static void EnsureV103PlayerDataFields(BSONObject pd)
        {
            if (!pd.ContainsKey("cZv")) pd["cZv"] = 0.0;                    // cameraZoomValue (float)
            if (!pd.ContainsKey("WGtKey")) pd["WGtKey"] = 0L;
            if (!pd.ContainsKey("WGiKey")) pd["WGiKey"] = 0;
            if (!pd.ContainsKey("alreadyBoughtOneTimeItems")) pd["alreadyBoughtOneTimeItems"] = new List<string>();
            if (!pd.ContainsKey("starter")) pd["starter"] = false;
            if (!pd.ContainsKey("cGFee")) pd["cGFee"] = false;
            if (!pd.ContainsKey("cGBee")) pd["cGBee"] = false;
            if (!pd.ContainsKey("Tutorial5InventorySizeKey")) pd["Tutorial5InventorySizeKey"] = 0;

            if (!pd.ContainsKey("ftueSoldItemIDsKey"))
            {
                BSONObject soldItems = new BSONObject();
                soldItems["Count"] = 0;
                pd["ftueSoldItemIDsKey"] = soldItems;
            }

            for (int step = 2; step <= 11; step++)
            {
                string current = "Tutorial" + step + "currentStep";
                string progress = "Tutorial" + step + "trackQuestStepProgress";

                if (!pd.ContainsKey(current))
                    pd[current] = 0;

                if (!pd.ContainsKey(progress))
                    pd[progress] = new List<int>();
            }

            if (!pd.ContainsKey("Tutorial8questVisitedWorldsListKey")) pd["Tutorial8questVisitedWorldsListKey"] = new List<int>();
            if (!pd.ContainsKey("Tutorial9questVisitedWorldsListKey")) pd["Tutorial9questVisitedWorldsListKey"] = new List<int>();
            if (!pd.ContainsKey("tutorialIDListKey")) pd["tutorialIDListKey"] = new List<string>(TutorialWorldNames);
        }

        /// <summary>The hotbar (spots) of the player as a BSON int array.</summary>
        private static List<int> GetSpots(PlayerInventory inventory)
        {
            List<int> spots = new List<int>();

            if (inventory == null || inventory.AnimHotSpots == null)
                return spots;

            foreach (Animation.HotSpots spot in inventory.AnimHotSpots)
                spots.Add((int)spot);

            return spots;
        }

        /// <summary>
        /// With <c>--trace</c>: stores the exact BSON that was sent back for <c>GPd</c>, so the
        /// reply can be inspected/compared offline when a real client rejects it.
        /// </summary>
        private static void DumpLogonReply(BSONObject response, BSONObject playerData)
        {
            try
            {
                File.WriteAllBytes("login-gpd.bin", SimpleBSON.Dump(response));
                File.WriteAllBytes("login-pd.bin", SimpleBSON.Dump(playerData));

                Util.Trace("The exact GPd reply was written to login-gpd.bin (and pD to login-pd.bin).");
            }
            catch (Exception ex)
            {
                Util.LogWarning("Could not write the logon dump: " + ex.Message);
            }
        }

        /// <summary>Describes a credential without revealing it (length + shape only).</summary>
        private static string Describe(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "empty";

            bool hex = true;

            foreach (char c in value)
            {
                if (!Uri.IsHexDigit(c))
                {
                    hex = false;
                    break;
                }
            }

            return $"{value.Length} chars ({(hex ? "hex" : "not-hex")})";
        }

        public void HandlePlayerLogon(FeatherClient client, BSONObject bObj)
        {
            if (client == null)
                return;

            string cogID = BsonHelper.GetString(bObj, MsgLabels.CognitoId, string.Empty);
            string cogToken = BsonHelper.GetString(bObj, MsgLabels.CognitoToken, string.Empty);
            string ip = client.GetIPString();

            // Never log the values themselves (they are credentials), only their shape: this is
            // exactly what tells the two v103 logon flows apart when a real client fails to log in.
            Util.Trace($"GPd request from {ip}: {bObj.Count} field(s), Tk={Describe(cogToken)}, CoID={Describe(cogID)}.");

            var accHelper = pServer.GetAccountHelper();
            string issuedToken = null;
            Player p;

            if (cogID.Length > 0)
            {
                // Classic flow: the client did the Cognito login itself.
                if (cogToken.Length == 0)
                {
                    cogToken = AccountHelper.GenerateToken();
                    issuedToken = cogToken;
                }

                p = accHelper.LoginPlayer(cogID, cogToken, ip);
            }
            else
            {
                // Token flow: the v103 client of the reference server (example/) does not use
                // Cognito. The server issues the token ("LoginTokenUpdate") on the first logon and
                // the client sends it back on every following logon.
                p = accHelper.LoginByToken(cogToken, ip, out issuedToken);
            }

            if (p == null)
            {
                Util.LogError("Player was null upon logon!");
                client.DisconnectLater();
                return;
            }

            uint userID = p.Data.UserID;
            bool alreadyCached = pServer.TryGetCachedPlayer(userID, out Player cached);

            if (alreadyCached && cached != null)
            {
                p = cached;

                // Someone is logging in with an account that is already online: drop the old
                // connection first so we never have two live sessions writing the same data.
                FeatherClient previous = p.Client;

                if (previous != null && !ReferenceEquals(previous, client))
                {
                    Util.Log($"Account {userID} is online already, disconnecting the previous client.");

                    try
                    {
                        if (previous.isConnected())
                        {
                            previous.Send(new BSONObject("DR"));
                            previous.DisconnectLater();
                        }
                    }
                    catch (Exception ex)
                    {
                        Util.LogWarning("Could not close the previous client: " + ex.Message);
                    }
                }
            }
            else
            {
                pServer.CachePlayer(p);
            }

            p.suppressSave = false;
            p.Data.player = p;

            if (cogID.Length > 0)
                p.Data.CognitoID = cogID;

            if (issuedToken != null)
                p.Data.Token = issuedToken;
            else if (cogToken.Length > 0)
                p.Data.Token = cogToken;

            p.SetServer(pServer);
            p.SetClient(client);
            client.data = p.Data;
            client.link = pServer;

            if (p.Data.Inventory == null)
                p.Data.Inventory = new PlayerInventory();

            // The starter set is granted once per account. Without this flag /clearinv would
            // be undone on the next login (the original code refilled any empty inventory).
            bool starterGranted = p.Data.BSON != null && BsonHelper.GetBool(p.Data.BSON, "starterGiven", false);

            if (!starterGranted && p.Data.Inventory.Items.Count == 0)
            {
                p.Data.Inventory.InitFirstSetup();

                if (p.Data.BSON == null)
                    p.Data.BSON = new BSONObject();

                p.Data.BSON["starterGiven"] = true;
                p.Save();
            }

            if (pServer.Config != null && pServer.Config.ReplayLogonReply)
            {
                // Diagnostic mode (--login-replay): send back the exact GPd packet that was
                // captured from a working server (player.dat) instead of a reply we build. If the
                // client still refuses to leave its logon screen with this packet, the problem is
                // not the content of our pD at all.
                BSONObject captured = GetCapturedLogonReply();

                if (captured != null)
                {
                    p.isInGame = true;
                    p.isLoadingWorld = false;

                    client.Send(captured);

                    Util.LogWarning(
                        $"--login-replay: answered GPd with the captured reply (U={(captured.TryGetValue(MsgLabels.UserID, out BSONValue cu) ? cu.stringValue : "?")}).");
                    return;
                }

                Util.LogWarning("--login-replay: player.dat contains no captured GPd reply, building the reply instead.");
            }

            bool fullPlayerData = pServer.Config != null && pServer.Config.FullPlayerData;

            // The captured reply of the original server (player.dat -> m0) is the packet this client
            // accepts, so it is the base of every answer: only the identity fields and the pD
            // document are replaced. That keeps Email/EmailVerified/WN/BPl/NV/WV/Wo exactly in the
            // shape the client verified against.
            BSONObject resp = ClonePlayerData(GetCapturedLogonReply());

            resp[MsgLabels.MessageID] = MsgLabels.Ident.GetPlayerData;
            resp[MsgLabels.UserID] = p.Data.UserID.ToString("X8");
            resp["UN"] = p.Data.Name.ToUpperInvariant();
            resp["rUN"] = p.Data.Name;

            if (!resp.ContainsKey("Email"))
                resp["Email"] = p.IsUnregistered() ? "Register via /register!" : "Registered!";

            if (!resp.ContainsKey("EmailVerified"))
                resp["EmailVerified"] = !p.IsUnregistered();

            if (!resp.ContainsKey("WN"))
                resp["WN"] = new List<string>();

            if (!resp.ContainsKey("BPl"))
                resp["BPl"] = 0;

            if (!resp.ContainsKey("NV"))
                resp["NV"] = 62;

            if (!resp.ContainsKey("WV"))
                resp["WV"] = 225;

            if (!resp.ContainsKey("Wo"))
                resp["Wo"] = string.Empty;

            BSONObject pd = ClonePlayerData(GetPlayerDataPrototype());

            if (fullPlayerData)
            {
                pd[MsgLabels.PlayerData.ByteCoinAmount] = p.Data.Coins;
                pd[MsgLabels.PlayerData.GemsAmount] = p.Data.Gems;
                pd[MsgLabels.PlayerData.Username] = p.Data.Name.ToUpperInvariant();
                pd[MsgLabels.PlayerData.PlayerOPStatus] = (int)p.pSettings.GetHighestRank();
                pd[MsgLabels.PlayerData.InventorySlots] = PlayerInventory.MaxSlots;
                pd[MsgLabels.PlayerData.inventoryBinary] = p.Data.Inventory.Serialize();
                pd["tutorialState"] = 3;
                pd["spots"] = GetSpots(p.Data.Inventory);

                EnsureV103PlayerDataFields(pd);

                resp["Email"] = p.IsUnregistered() ? "Register via /register!" : "Registered!";
                resp["EmailVerified"] = !p.IsUnregistered();
            }
            else
            {
                // Capture mode (default): the pD document is sent exactly as captured from the
                // original server (it carries no user name at all, the client uses the top level
                // "UN"). Every injected field and every overridden value is opt-in via --pd-full,
                // because this client stops after the logon packet when it receives them.
            }

            resp[MsgLabels.PlayerDataBinary] = SimpleBSON.Dump(pd);

            p.isInGame = true;
            p.isLoadingWorld = false;

            if (issuedToken != null)
            {
                BSONObject tokenUpdate = new BSONObject();
                tokenUpdate[MsgLabels.MessageID] = MsgLabels.Ident.LoginTokenUpdate;
                tokenUpdate[MsgLabels.CognitoToken] = issuedToken;
                client.Send(tokenUpdate);
            }

            client.Send(resp);

            if (Util.Verbose)
                DumpLogonReply(resp, pd);

            Util.Log($"Player '{p.Data.Name}' (ID {userID}) logged in from {ip}.");

            Util.Trace($"GPd answered: U={resp[MsgLabels.UserID].stringValue}, pD={resp[MsgLabels.PlayerDataBinary].binaryValue.Length} bytes/{pd.Count} fields, UN={resp["UN"].stringValue}, mode={(fullPlayerData ? "full" : "capture")}.");
        }

        // ------------------------------------------------------------------ worlds

        public void HandleTryToJoinWorld(Player p, BSONObject bObj)
        {
            if (p == null)
            {
                Util.LogWarning("HandleTryToJoinWorld called without a player.");
                return;
            }

            string worldName = BsonHelper.GetString(bObj, "W", string.Empty);
            int biome = BsonHelper.GetInt(bObj, MsgLabels.WorldBiome, 0);

            Util.Log($"Player with userID: {p.Data.UserID} is trying to join world '{worldName}' [{pServer.GetPlayersIngameCount()} players online]...");

            // The answer of the reference server carries the world name and the biome back
            // (TryToJoinWorldResponse in example/fix-critical=login). The client echoes them when
            // it asks for the world, and it stays on the loading screen when WN is missing.
            BSONObject resp = new BSONObject(MsgLabels.Ident.TryToJoinWorld);
            resp[MsgLabels.WorldName] = worldName;
            resp[MsgLabels.WorldBiome] = biome;
            resp[MsgLabels.JoinResult] = (int)MsgLabels.JR.UNAVAILABLE;

            if (biome != 0) // only BasicWorldBiome.Forest is generated
            {
                resp[MsgLabels.JoinResult] = (int)MsgLabels.JR.UNAVAILABLE;
                p.Send(ref resp);
                return;
            }

            if (worldName.Length == 0 || worldName.Length > 40 || SQLiteManager.HasIllegalChar(worldName))
            {
                resp[MsgLabels.JoinResult] = (int)MsgLabels.JR.INVALID_NAME;
                p.Send(ref resp);
                return;
            }

            var wmgr = pServer.GetWorldManager();
            WorldSession world = wmgr.GetByName(worldName, true);

            if (world != null)
            {
                resp[MsgLabels.JoinResult] = (int)MsgLabels.JR.SUCCESS;
            }
            else
            {
                resp[MsgLabels.JoinResult] = (int)MsgLabels.JR.UNAVAILABLE;
            }

            p.Send(ref resp);
        }

        public void HandleGetWorld(Player p, BSONObject bObj)
        {
            if (p == null)
                return;

            string worldName = BsonHelper.GetString(bObj, "W", string.Empty);

            if (worldName.Length == 0 || worldName.Length > 40 || SQLiteManager.HasIllegalChar(worldName))
            {
                p.SelfChat("That world name is not valid.");
                return;
            }

            HandleLeaveWorld(p, null);

            var wmgr = pServer.GetWorldManager();
            WorldSession world = wmgr.GetByName(worldName, true);

            if (world == null)
            {
                Util.LogError($"Could not load or generate world '{worldName}'.");
                p.SelfChat("That world could not be loaded.");
                return;
            }

            world.AddPlayer(p);

            BSONObject resp = new BSONObject();
            BSONObject wObj = world.Serialize();

            resp[MsgLabels.MessageID] = MsgLabels.Ident.GetWorldCompressed;
            resp["W"] = Util.LZMAHelper.CompressLZMA(SimpleBSON.Dump(wObj));

            p.Send(ref resp);

            // The reference server has no "loading" gate: it answers GWC and keeps ticking, so the
            // packets the client asks for right after the world (rOP, mP, ...) are sent. Leaving
            // isLoadingWorld set meant every queued packet stayed in the queue forever, because
            // the tick loop skips loading players.
            p.isLoadingWorld = false;
            p.Tick();
        }

        public void HandleLeaveWorld(Player p, BSONObject bObj)
        {
            if (p == null)
                return;

            WorldSession world = p.world;

            if (world == null)
                return;

            BSONObject resp = new BSONObject("PL");
            resp[MsgLabels.UserID] = p.Data.UserID.ToString("X8");

            world.Broadcast(ref resp, p);

            if (bObj != null)
                p.Send(ref bObj);

            world.RemovePlayer(p);
            p.isLoadingWorld = false;

            Util.Log($"Player with UserID {p.Data.UserID} left the world!");
        }

        public void HandleMoreWorldInfo(Player p, BSONObject bObj)
        {
            if (p == null)
                return;

            var w = pServer.GetWorldManager().GetByName(BsonHelper.GetString(bObj, "WN", string.Empty));

            bObj[MsgLabels.Count] = w == null ? 0 : w.Players.Count;
            p.Send(ref bObj);
        }

        public void HandleGetActiveWorlds(Player p)
        {
            if (p == null)
                return;

            BSONObject resp = new BSONObject("GAW");
            List<string> worldNames = new List<string>();
            List<int> playerCounts = new List<int>();

            foreach (var world in pServer.GetWorldManager().GetWorlds())
            {
                int pC = world.Players.Count;

                if (pC > 0)
                {
                    worldNames.Add(world.WorldName);
                    playerCounts.Add(pC);
                }
            }

            resp["W"] = worldNames;
            resp["WN"] = worldNames;
            resp[MsgLabels.Count] = playerCounts;
            p.Send(ref resp);
        }

        public void HandleTryToJoinWorldRandom(Player p)
        {
            if (p == null)
                return;

            var worlds = pServer.GetWorldManager().GetWorlds();

            if (worlds.Count > 0)
            {
                var w = worlds[Util.rand.Next(worlds.Count)];

                BSONObject bObj = new BSONObject();
                bObj["W"] = w.WorldName;

                HandleTryToJoinWorld(p, bObj);
            }
        }

        // ------------------------------------------------------------------ chat & commands

        public void HandleWorldChatMessage(Player p, BSONObject bObj)
        {
            if (p == null || bObj == null)
                return;

            string msg = BsonHelper.GetString(bObj, "msg", string.Empty);

            if (string.IsNullOrWhiteSpace(msg))
                return;

            if (msg.Length > 512)
            {
                Util.LogWarning($"Dropped an oversized chat message from player {p.Data.UserID}.");
                return;
            }

            if (PlayerCommandParser.LooksLikeCommand(msg))
            {
                if (!commands.TryConsumeBudget(p, out bool alreadyReported))
                {
                    if (!alreadyReported)
                        SendSystemChat(p, "You are sending commands too fast, please slow down.");

                    return;
                }

                string reply = commands.Execute(p, msg, out bool resyncAfterReply);

                if (!string.IsNullOrEmpty(reply))
                    SendSystemChat(p, reply);

                if (resyncAfterReply)
                    p.ForceResync();

                if (p.removeFromCacheAfterReply)
                {
                    // /login merged this guest into a real account: push the queued reply and the
                    // resync request to the socket *before* the session leaves the cache.
                    p.removeFromCacheAfterReply = false;

                    uint mergedID = p.Data.UserID;

                    try
                    {
                        p.Tick();
                    }
                    catch (Exception ex)
                    {
                        Util.LogWarning("Could not flush the login reply: " + ex.Message);
                    }

                    pServer.RemovePlayerFromCache(mergedID);
                }

                return;
            }

            if (p.world == null)
                return;

            bObj[MsgLabels.MessageID] = "WCM";
            bObj[MsgLabels.ChatMessageBinary] = Util.CreateChatMessage(
                p.Data.Name,
                p.Data.UserID.ToString("X8"),
                "#" + p.world.WorldName,
                0,
                msg);

            p.world.Broadcast(ref bObj, p);
        }

        /// <summary>Sends a "System" chat line to a single player (same packet the server always used).</summary>
        public void SendSystemChat(Player p, string message)
        {
            if (p == null || string.IsNullOrEmpty(message))
                return;

            string worldName = p.world == null ? string.Empty : p.world.WorldName;

            BSONObject reply = new BSONObject("WCM");
            reply[MsgLabels.ChatMessageBinary] = Util.CreateChatMessage(
                "<color=#FF0000>System",
                worldName,
                worldName,
                1,
                message);

            p.Send(ref reply);
        }

        // ------------------------------------------------------------------ players

        public void HandleRenamePlayer(Player p, BSONObject bObj)
        {
            if (p == null)
                return;

            p.Send(ref bObj);
        }

        public void HandlePlayerStatusChange(Player p, BSONObject bObj)
        {
            if (p == null || bObj == null)
                return;

            if (p.world == null)
                return;

            bObj[MsgLabels.UserID] = p.Data.UserID.ToString("X8");
            p.world.Broadcast(ref bObj, p);
        }

        public void HandleShopPurchase(Player p, BSONObject bObj)
        {
            if (p == null || bObj == null)
                return;

            string id = BsonHelper.GetString(bObj, "IPId", string.Empty);
            bObj["S"] = "PS";

            if (Shop.offers.TryGetValue(id, out ShopResult offer) && offer.items != null)
            {
                if (p.Data.Gems < offer.price)
                {
                    // Not enough gems: the original implementation returned without an answer,
                    // which left the client waiting. Send the (empty) answer instead.
                    bObj["IPRs"] = new List<int>();
                    bObj["IPRs2"] = new List<int>();
                    p.Send(ref bObj);
                    return;
                }

                if (p.Data.Inventory == null)
                    p.Data.Inventory = new PlayerInventory();

                // Capacity is checked before the gems are taken - the player never pays for
                // items that do not fit into the inventory.
                bool canFitAll = true;

                foreach (int item in offer.items)
                {
                    if (!p.Data.Inventory.CanFitItem(item, 1))
                    {
                        canFitAll = false;
                        break;
                    }
                }

                if (!canFitAll)
                {
                    p.SelfChat("Your inventory is too full for this pack!");
                    bObj["IPRs"] = new List<int>();
                    bObj["IPRs2"] = new List<int>();
                    p.Send(ref bObj);
                    return;
                }

                bObj["IPRs"] = offer.items;

                foreach (int item in offer.items)
                {
                    short flags = ItemDB.IsWearable(item) ? (short)ItemFlags.IS_WEARABLE : (short)0;
                    p.Data.Inventory.TryAdd(new InventoryItem((short)item, flags, 1), out _);
                }

                p.RemoveGems(offer.price);
                Util.Log($"Player {p.Data.UserID} bought '{id}' for {offer.price} gems.");
            }

            bObj["IPRs2"] = new List<int>();

            p.Send(ref bObj);
        }

        public void HandleSpawnPlayer(Player p, BSONObject bObj)
        {
            if (p == null || p.world == null)
                return;

            long kukTime = Util.GetKukouriTime();
            BSONObject pObj = new BSONObject();
            pObj[MsgLabels.MessageID] = "AnP";
            pObj["x"] = p.Data.PosX;
            pObj["y"] = p.Data.PosY;
            pObj["t"] = kukTime;
            pObj["a"] = p.Data.Anim;
            pObj["d"] = p.Data.Dir;
            List<int> spotsList = new List<int>();

            string prefix = string.Empty;

            if (p.pSettings != null && p.pSettings.GetHighestRank() == Ranks.ADMIN)
                prefix = "<color=#FF0000>";

            pObj["spots"] = spotsList;
            pObj["familiar"] = 0;
            pObj["familiarName"] = "";
            pObj["familiarLvl"] = 0;
            pObj["familiarAge"] = kukTime;
            pObj["isFamiliarMaxLevel"] = false;
            pObj["UN"] = prefix + p.Data.Name;
            pObj[MsgLabels.UserID] = p.Data.UserID.ToString("X8");
            pObj["Age"] = 69;
            pObj["LvL"] = 99;
            pObj["xpLvL"] = 99;
            pObj["pAS"] = 0;
            pObj["PlayerAdminEditMode"] = false;
            pObj[MsgLabels.PlayerData.PlayerOPStatus] = (int)p.pSettings.GetHighestRank();
            pObj["Ctry"] = 999;
            pObj["GAmt"] = p.Data.Gems;
            pObj["ACo"] = 0;
            pObj["QCo"] = 0;
            pObj["Gnd"] = 0;
            pObj["skin"] = 7;
            pObj["faceAnim"] = 0;
            pObj["inPortal"] = false;
            pObj["SIc"] = 0;
            pObj["VIPEndTimeAge"] = kukTime;
            pObj["IsVIP"] = false;

            p.world.Broadcast(ref pObj, p);

            BSONObject cObj = new BSONObject("WCM");
            cObj[MsgLabels.ChatMessageBinary] = Util.CreateChatMessage(
                "<color=#00FF00>Credits",
                p.world.WorldName,
                p.world.WorldName,
                1,
                "PWPS by Bytez, discord.gg/bxF65jx7Vs");

            p.Send(ref cObj);
        }

        public void HandleRequestOtherPlayers(Player p, BSONObject bObj)
        {
            if (p == null || p.world == null)
                return;

            long kukTime = Util.GetKukouriTime();

            foreach (var player in p.world.Players)
            {
                if (player.Data.UserID == p.Data.UserID)
                    continue;

                string prefix = string.Empty;

                if (player.pSettings != null && player.pSettings.GetHighestRank() == Ranks.ADMIN)
                    prefix = "<color=#FF0000>";

                BSONObject pObj = new BSONObject("AnP");
                pObj["x"] = player.Data.PosX;
                pObj["y"] = player.Data.PosY;
                pObj["t"] = kukTime;
                pObj["a"] = player.Data.Anim;
                pObj["d"] = player.Data.Dir;

                List<int> spotsList = new List<int>();

                pObj["spots"] = spotsList;
                pObj["familiar"] = 0;
                pObj["familiarName"] = "";
                pObj["familiarLvl"] = 0;
                pObj["familiarAge"] = kukTime;
                pObj["isFamiliarMaxLevel"] = false;
                pObj["UN"] = prefix + player.Data.Name;
                pObj[MsgLabels.UserID] = player.Data.UserID.ToString("X8");
                pObj["Age"] = 69;
                pObj["LvL"] = 99;
                pObj["xpLvL"] = 99;
                pObj["pAS"] = 0;
                pObj["PlayerAdminEditMode"] = false;
                pObj[MsgLabels.PlayerData.PlayerOPStatus] = player.pSettings == null ? 0 : (int)player.pSettings.GetHighestRank();
                pObj["Ctry"] = 999;
                pObj["GAmt"] = player.Data.Gems;
                pObj["ACo"] = 0;
                pObj["QCo"] = 0;
                pObj["Gnd"] = 0;
                pObj["skin"] = 7;
                pObj["faceAnim"] = 0;
                pObj["inPortal"] = false;
                pObj["SIc"] = 0;
                pObj["D"] = 0;
                pObj["VIPEndTimeAge"] = kukTime;
                pObj["IsVIP"] = false;

                p.Send(ref pObj);
            }

            p.Send(ref bObj);
        }

        public void HandleRequestAI(Player p, BSONObject bObj)
        {
            if (p == null)
                return;

            p.Send(ref bObj);
        }

        public void HandleRequestAIp(Player p, BSONObject bObj)
        {
            if (p == null)
                return;

            p.Send(ref bObj);
        }

        public void HandleWearableUsed(Player p, BSONObject bObj)
        {
            if (p == null || p.world == null || bObj == null)
                return;

            int id = BsonHelper.GetInt(bObj, "hBlock", -1);

            if (id < 0 || id >= ItemDB.ItemsCount())
                return;

            bObj[MsgLabels.UserID] = p.Data.UserID.ToString("X8");
            p.world.Broadcast(ref bObj, p);
        }

        public void HandleWearableRemoved(Player p, BSONObject bObj)
        {
            if (p == null || p.world == null || bObj == null)
                return;

            int id = BsonHelper.GetInt(bObj, "hBlock", -1);

            if (id < 0 || id >= ItemDB.ItemsCount())
                return;

            bObj[MsgLabels.UserID] = p.Data.UserID.ToString("X8");
            p.world.Broadcast(ref bObj, p);
        }

        // ------------------------------------------------------------------ collectables

        public void HandleCollect(Player p, int colID)
        {
            if (p == null || p.world == null)
                return;

            if (!p.world.collectables.ContainsKey(colID))
                return;

            if (p.Data.Inventory == null)
                p.Data.Inventory = new PlayerInventory();

            var c = p.world.collectables[colID];

            BSONObject resp = new BSONObject();
            resp[MsgLabels.MessageID] = "C";
            resp["CollectableID"] = colID;
            resp["BlockType"] = c.item;
            resp["Amount"] = c.amt;
            resp["InventoryType"] = ItemDB.GetByID(c.item).type;
            resp["PosX"] = c.posX;
            resp["PosY"] = c.posY;
            resp["IsGem"] = c.gemType > -1;
            resp["GemType"] = c.gemType < 0 ? 0 : c.gemType;

            if (c.gemType < 0)
            {
                short flags = ItemDB.IsWearable(c.item) ? (short)ItemFlags.IS_WEARABLE : (short)0;

                if (!p.Data.Inventory.CanFitItem(c.item, flags, c.amt))
                {
                    p.SelfChat("Your inventory is full!");
                    return;
                }

                p.Data.Inventory.TryAdd(new InventoryItem((short)c.item, flags, c.amt), out _);
            }
            else
            {
                int gemsToGive = 0;

                switch ((GemType)c.gemType)
                {
                    case GemType.Gem1:
                        gemsToGive = 1;
                        break;

                    case GemType.Gem2:
                        gemsToGive = 5;
                        break;

                    case GemType.Gem3:
                        gemsToGive = 20;
                        break;

                    case GemType.Gem4:
                        gemsToGive = 50;
                        break;

                    case GemType.Gem5:
                        gemsToGive = 100;
                        break;

                    default:
                        break;
                }

                if (gemsToGive > 0)
                    p.AddGems(gemsToGive);
            }

            p.world.RemoveCollectable(colID, p);
            p.Send(ref resp);
        }

        public void HandleDropItem(Player p, BSONObject bObj)
        {
            if (p == null || p.world == null || bObj == null)
                return;

            BSONObject dObj = BsonHelper.GetObject(bObj, "dI");

            if (dObj == null)
                return;

            int blockType = BsonHelper.GetInt(dObj, "BlockType", 0);
            int amount = BsonHelper.GetInt(dObj, "Amount", 0);

            if (blockType < 0 || amount <= 0 || p.Data.Inventory == null)
                return;

            var invItem = p.Data.Inventory.Get(blockType);

            if (invItem == null)
                return;

            if (invItem.amount >= amount)
            {
                p.Data.Inventory.Remove(blockType, 0, amount);
                p.world.Drop(blockType, amount, p.Data.PosX - 0.32d, p.Data.PosY);
            }
        }

        public void HandleMovePlayer(Player p, BSONObject bObj)
        {
            if (p == null || p.world == null || bObj == null)
                return;

            if (!bObj.ContainsKey("x") || !bObj.ContainsKey("y") || !bObj.ContainsKey("a") ||
                !bObj.ContainsKey("d") || !bObj.ContainsKey("t"))
                return;

            double x = BsonHelper.GetDouble(bObj, "x", p.Data.PosX);
            double y = BsonHelper.GetDouble(bObj, "y", p.Data.PosY);

            if (double.IsNaN(x) || double.IsInfinity(x) || double.IsNaN(y) || double.IsInfinity(y))
                return;

            p.Data.PosX = x;
            p.Data.PosY = y;
            p.Data.Anim = BsonHelper.GetInt(bObj, "a", p.Data.Anim);
            p.Data.Dir = BsonHelper.GetInt(bObj, "d", p.Data.Dir);

            bObj[MsgLabels.UserID] = p.Data.UserID.ToString("X8");

            if (bObj.ContainsKey("tp"))
                bObj.Remove("tp");

            p.world.Broadcast(ref bObj, p);
        }

        public void HandleRespawn(Player p, BSONObject bObj)
        {
            if (p == null || p.world == null)
                return;

            var w = p.world;

            BSONObject resp = new BSONObject();
            resp[MsgLabels.MessageID] = "UD";
            resp[MsgLabels.UserID] = p.Data.UserID.ToString("X8");
            resp["x"] = w.SpawnPointX;
            resp["y"] = w.SpawnPointY;
            resp["DBl"] = 0;

            w.Broadcast(ref resp);
            p.Send(ref bObj);
        }

        // ------------------------------------------------------------------ blocks

        public void HandleHitBackground(Player p, BSONObject bObj)
        {
            if (p == null || p.world == null || bObj == null)
                return;

            var w = p.world;

            int x = BsonHelper.GetInt(bObj, "x", -1);
            int y = BsonHelper.GetInt(bObj, "y", -1);
            var tile = w.GetTile(x, y);

            BSONObject resp = new BSONObject("DB");

            if (tile == null)
                return;

            if (tile.bg.id <= 0)
                return;

            if (w.OwnerID > 0 && w.OwnerID != p.Data.UserID)
            {
                p.SelfChat("World is owned by " + pServer.GetNameFromUserID(w.OwnerID));
                return;
            }

            if (Util.GetSec() > tile.bg.lastHit + 4)
                tile.bg.damage = 0;

            if (++tile.bg.damage > 2)
            {
                resp[MsgLabels.DestroyBlockBlockType] = (int)tile.bg.id;
                resp[MsgLabels.UserID] = p.Data.UserID.ToString("X8");
                resp["x"] = x;
                resp["y"] = y;
                w.Broadcast(ref resp);

                tile.bg.id = 0;
                tile.fg.damage = 0;

                double pX = x / Math.PI, pY = y / Math.PI;

                for (int i = 0; i < 5; i++)
                    w.Drop(0, 1, pX - 0.1 + Util.rand.NextDouble(0, 0.2), pY - 0.1 + Util.rand.NextDouble(0, 0.2), Util.rand.Next(5));
            }

            tile.bg.lastHit = Util.GetSec();
        }

        public void HandleHitBlock(Player p, BSONObject bObj)
        {
            if (p == null || p.world == null || bObj == null)
                return;

            var w = p.world;

            int x = BsonHelper.GetInt(bObj, "x", -1);
            int y = BsonHelper.GetInt(bObj, "y", -1);
            var tile = w.GetTile(x, y);

            BSONObject resp = new BSONObject("DB");

            if (tile == null)
                return;

            if (tile.fg.id <= 0 || tile.fg.id == 110)
                return;

            if (w.OwnerID > 0 && w.OwnerID != p.Data.UserID)
            {
                p.SelfChat("World is owned by " + pServer.GetNameFromUserID(w.OwnerID));
                return;
            }

            if (Util.GetSec() > tile.fg.lastHit + 4)
                tile.fg.damage = 0;

            if (++tile.fg.damage > 2)
            {
                resp[MsgLabels.DestroyBlockBlockType] = (int)tile.fg.id;
                resp[MsgLabels.UserID] = p.Data.UserID.ToString("X8");
                resp["x"] = x;
                resp["y"] = y;
                w.Broadcast(ref resp);

                double pX = x / Math.PI, pY = y / Math.PI;

                if (tile.fg.id == (short)BlockType.LockWorld)
                {
                    w.OwnerID = 0;

                    // Placing the lock consumed one from the inventory, so breaking it hands exactly
                    // one back. Anything that does not fit is dropped on the ground instead of vanishing.
                    if (p.Data.Inventory == null || p.Data.Inventory.TryAdd(new InventoryItem(tile.fg.id, 0, 1), out int lockLeftover) != PlayerInventory.AddResult.Added)
                        w.Drop(tile.fg.id, 1, pX, pY);
                    else if (lockLeftover > 0)
                        w.Drop(tile.fg.id, lockLeftover, pX, pY);
                }

                for (int i = 0; i < 5; i++)
                    w.Drop(0, 1, pX - 0.1 + Util.rand.NextDouble(0, 0.2), pY - 0.1 + Util.rand.NextDouble(0, 0.2), Util.rand.Next(5));

                tile.fg.id = 0;
                tile.fg.damage = 0;
            }

            tile.fg.lastHit = Util.GetSec();
        }

        public void HandleSetBlock(Player p, BSONObject bObj)
        {
            if (p == null || p.world == null || bObj == null)
                return;

            var w = p.world;

            int x = BsonHelper.GetInt(bObj, "x", -1);
            int y = BsonHelper.GetInt(bObj, "y", -1);
            short blockType = BsonHelper.GetShort(bObj, "BlockType", 0);

            if (blockType <= 0 || blockType == 273 || blockType >= ItemDB.ItemsCount())
                return;

            if (p.Data.Inventory == null)
                return;

            var invIt = p.Data.Inventory.Get(blockType);

            if (invIt == null || invIt.amount <= 0)
                return;

            if (w.OwnerID > 0 && w.OwnerID != p.Data.UserID)
            {
                p.SelfChat("World is owned by " + pServer.GetNameFromUserID(w.OwnerID));
                return;
            }

            var tile = w.GetTile(x, y);

            if (tile == null)
                return;

            if ((BlockType)blockType == BlockType.LockWorld)
                p.world.OwnerID = p.Data.UserID; // set world owner!

            Item it = ItemDB.GetByID(blockType);
            bObj[MsgLabels.UserID] = p.Data.UserID.ToString("X8");

            switch (it.type)
            {
                case 3:
                    {
                        bObj[MsgLabels.MessageID] = MsgLabels.Ident.SetBlockWater;

                        tile.water.id = blockType;
                        tile.water.damage = 0;
                        tile.water.lastHit = 0;

                        w.Broadcast(ref bObj);
                        break;
                    }

                default:
                    {
                        tile.fg.id = blockType;
                        tile.fg.damage = 0;
                        tile.fg.lastHit = 0;

                        w.Broadcast(ref bObj);
                        break;
                    }
            }

            p.Data.Inventory.Remove(blockType, 0, 1);
        }

        public void HandleSetBackgroundBlock(Player p, BSONObject bObj)
        {
            if (p == null || p.world == null || bObj == null)
                return;

            var w = p.world;

            if (w.OwnerID > 0 && w.OwnerID != p.Data.UserID)
            {
                p.SelfChat("World is owned by " + pServer.GetNameFromUserID(w.OwnerID));
                return;
            }

            int x = BsonHelper.GetInt(bObj, "x", -1);
            int y = BsonHelper.GetInt(bObj, "y", -1);
            short blockType = BsonHelper.GetShort(bObj, "BlockType", 0);

            if (blockType <= 0 || blockType >= ItemDB.ItemsCount())
                return;

            if (p.Data.Inventory == null)
                return;

            var invIt = p.Data.Inventory.Get(blockType);

            if (invIt == null || invIt.amount <= 0)
                return;

            var tile = w.GetTile(x, y);

            if (tile == null)
                return;

            bObj[MsgLabels.UserID] = p.Data.UserID.ToString("X8");

            tile.bg.id = blockType;
            tile.bg.damage = 0;
            tile.bg.lastHit = 0;

            w.Broadcast(ref bObj);

            p.Data.Inventory.Remove(blockType, 0, 1);
        }

        // ------------------------------------------------------------------ misc

        public void HandleGlobalMessage(Player p, BSONObject bObj)
        {
            if (p == null || bObj == null)
                return;

            if (p.world == null)
                return;

            string base64 = BsonHelper.GetString(bObj, "msg", string.Empty);

            if (base64.Length == 0)
                return;

            string message;

            try
            {
                BSONObject cmb = SimpleBSON.Load(Convert.FromBase64String(base64));
                message = cmb == null ? string.Empty : BsonHelper.GetString(cmb, "message", string.Empty);
            }
            catch (Exception ex)
            {
                Util.LogWarning("Global message packet could not be decoded: " + ex.Message);
                return;
            }

            if (message.Length == 0 || message.Length > 256)
                return;

            if (p.Data.Gems < 2500)
                return;

            // Only charge once the message is definitely going to be broadcast.
            p.RemoveGems(2500);

            BSONObject gObj = new BSONObject(MsgLabels.Ident.BroadcastGlobalMessage);
            gObj[MsgLabels.ChatMessageBinary] = Util.CreateChatMessage(
                $"<color=#00FFFF>Broadcast from {p.Data.Name}",
                p.world.WorldName,
                p.world.WorldName,
                1,
                message);

            pServer.Broadcast(ref gObj);
        }

        public void HandleSyncTime(FeatherClient client)
        {
            if (client == null)
                return;

            BSONObject resp = new BSONObject(MsgLabels.Ident.SyncTime);
            resp[MsgLabels.MessageID] = MsgLabels.Ident.SyncTime;
            resp[MsgLabels.TimeStamp] = Util.GetKukouriTime();
            resp[MsgLabels.SequencingInterval] = 60;

            client.Send(resp);
        }
    }
}
