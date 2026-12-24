using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Kernys.Bson;
using PixelWorldsServer2.DataManagement;
using PixelWorldsServer2.Networking;
using PixelWorldsServer2.Networking.Server;

namespace PixelWorldsServer2.Tests
{
    /// <summary>
    /// End to end tests: a real TCP socket speaks the v103 BSON framing against a real
    /// server instance with a real SQLite database. These cover login (VChk/GPd), world
    /// entry (TTjW/Gw/GSb), every player chat command, reconnects and restarts.
    /// </summary>
    internal static class ProtocolIntegrationTests
    {
        public static void Register(List<TestCase> tests)
        {
            tests.Add(new TestCase("integration/VChk + GPd + TUTORIAL2 world load", LoginAndWorldFlow));
            tests.Add(new TestCase("integration//help lists the player commands", HelpCommand));
            tests.Add(new TestCase("integration//find finds and reports nothing", FindCommand));
            tests.Add(new TestCase("integration//item drops items and validates ids", ItemCommand));
            tests.Add(new TestCase("integration//spin returns a value in 0..35", SpinCommand));
            tests.Add(new TestCase("integration//pay validates and transfers gems", PayCommand));
            tests.Add(new TestCase("integration//gm costs 100 gems and reaches other players", GlobalMessageCommand));
            tests.Add(new TestCase("integration//clearinv empties the inventory", ClearInventoryCommand));
            tests.Add(new TestCase("integration//register and /login", RegisterAndLoginCommand));
            tests.Add(new TestCase("integration/normal chat is still broadcast", NormalChat));
            tests.Add(new TestCase("integration/reconnect keeps the account", ReconnectKeepsAccount));
            tests.Add(new TestCase("integration/restart keeps gems and inventory", RestartKeepsData));
            tests.Add(new TestCase("integration/port in use fails with a clear error", PortInUseFails));
            tests.Add(new TestCase("integration/invalid commands do not crash the server", InvalidInputs));
            tests.Add(new TestCase("integration/GPd answers the v103 field set", PlayerDataFields));
            tests.Add(new TestCase("integration/token login without Cognito (reference v103 client)", TokenLoginFlow));
            tests.Add(new TestCase("integration/pings are throttled to the configured interval", PingsAreThrottled));
            tests.Add(new TestCase("integration/--no-ping sends no ping at all", PingsCanBeDisabled));
            tests.Add(new TestCase("integration/default GPd reply keeps the captured packet shape", CapturePlayerDataMode));
            tests.Add(new TestCase("integration/ignored requests stay unanswered (GSb, A, ULS, ...)", IgnoredRequestsStaySilent));
        }

        // ------------------------------------------------------------------ helpers

        private static int CountPings(TestClient client, int windowMs)
        {
            int pings = 0;
            long deadline = Environment.TickCount64 + windowMs;

            while (Environment.TickCount64 < deadline)
            {
                if (client.WaitFor("p", 100) != null)
                    pings++;
            }

            return pings;
        }

        /// <summary>
        /// A silent client must not be flooded: the first port sent one "p" per 15 ms tick
        /// (30-60 packets per second). With the default 1000 ms interval a 2.5 s window may
        /// only contain a handful.
        /// </summary>
        private static void PingsAreThrottled()
        {
            using (ServerHarness harness = ServerHarness.Start())
            {
                Check.Equal(ServerConfig.DefaultPingIntervalMs, harness.Server.Config.PingIntervalMs,
                    "the default ping interval has to be 1000 ms");

                using (TestClient client = new TestClient(harness.Port))
                {
                    client.VersionCheck();
                    Check.NotNull(client.Login(), "the login has to be answered");

                    int pings = CountPings(client, 2500);

                    Check.InRange(pings, 0, 6, "at most one ping per 1000 ms (2.5 s window)");
                }
            }
        }

        /// <summary>--no-ping (PingIntervalMs = 0) must keep the socket completely quiet.</summary>
        private static void PingsCanBeDisabled()
        {
            using (ServerHarness harness = ServerHarness.Start())
            {
                harness.Server.Config.PingIntervalMs = 0;

                using (TestClient client = new TestClient(harness.Port))
                {
                    client.VersionCheck();
                    Check.NotNull(client.Login(), "the login has to be answered");

                    Check.Equal(0, CountPings(client, 2000), "no ping may be sent when the interval is 0");
                }
            }
        }

        private static TestClient LoginAndJoin(ServerHarness harness, string world = "TUTORIAL2")
        {
            TestClient client = new TestClient(harness.Port);
            client.VersionCheck();
            client.Login();

            Check.True(client.JoinWorld(world), $"the player has to join '{world}'");

            BSONObject worldPayload = client.LoadWorld(world);
            Check.NotNull(worldPayload, "the world payload has to arrive");

            return client;
        }

        private static BSONObject LoginPayload(BSONObject loginResponse)
        {
            byte[] pdBytes = BsonHelper.GetBinary(loginResponse, "pD");
            Check.NotNull(pdBytes, "the login answer contains the pD payload");
            Check.True(pdBytes.Length > 0, "the pD payload is not empty");

            BSONObject pd = SimpleBSON.Load(pdBytes);
            Check.NotNull(pd, "the pD payload has to decode");

            return pd;
        }

        // ------------------------------------------------------------------ tests

        private static void LoginAndWorldFlow()
        {
            using (ServerHarness harness = ServerHarness.Start())
            {
                using (TestClient client = new TestClient(harness.Port))
                {
                    BSONObject vchk = client.VersionCheck();
                    Check.NotNull(vchk, "the server has to answer VChk");
                    Check.Equal(ServerConfig.DefaultProtocolVersion, BsonHelper.GetInt(vchk, "VN", -1), "protocol version (v103 expects 103)");

                    BSONObject login = client.Login();
                    Check.True(client.UserID > 0, "a user id has to be assigned");
                    Check.Contains(client.Name, "Subject_", "new players get a Subject_ name");

                    BSONObject pd = LoginPayload(login);
                    Check.Equal(client.Name.ToUpperInvariant(), BsonHelper.GetString(pd, "UN", string.Empty), "the username is sent to the client");
                    Check.True(BsonHelper.GetInt(pd, "slots", 0) > 0, "the inventory slot count is sent to the client");
                    Check.NotNull(BsonHelper.GetBinary(pd, "inv"), "the inventory is sent to the client");

                    BSONObject joinRequest = new BSONObject("TTjW");
                    joinRequest["W"] = "TUTORIAL2";
                    joinRequest["WB"] = 0;
                    joinRequest["Amt"] = 0;
                    client.Send(joinRequest);

                    BSONObject joinReply = client.WaitFor("TTjW", 8000);
                    Check.NotNull(joinReply, "TTjW has to be answered");
                    Check.Equal(0, BsonHelper.GetInt(joinReply, "JR", -1), "the join result is Ok (0)");
                    Check.Equal("TUTORIAL2", BsonHelper.GetString(joinReply, "WN", string.Empty), "the reply echoes the world name like the reference TryToJoinWorldResponse");
                    Check.Equal(0, BsonHelper.GetInt(joinReply, "WB", -1), "the reply echoes the biome");

                    BSONObject worldPacket = client.LoadWorld("TUTORIAL2");
                    Check.NotNull(worldPacket, "the world has to be sent (GWC)");

                    byte[] compressed = BsonHelper.GetBinary(worldPacket, "W");
                    Check.NotNull(compressed, "the world packet contains the compressed world");
                    Check.True(compressed.Length > 0, "the compressed world is not empty");

                    BSONObject world = SimpleBSON.Load(Util.LZMAHelper.DecompressLZMA(compressed));
                    Check.NotNull(world, "the world payload has to decompress");
                    Check.Equal("TUTORIAL2", BsonHelper.GetString(world, "World", string.Empty), "world name inside the payload");

                    // The v103 client reads the size from "WorldSizeSettingsType"; without it the
                    // layer arrays it allocates are empty and loading the world throws.
                    BSONObject sizeType = BsonHelper.GetObject(world, "WorldSizeSettingsType");
                    Check.NotNull(sizeType, "the payload carries the v103 WorldSizeSettingsType block");
                    Check.Equal(80, BsonHelper.GetInt(sizeType, "WorldSizeX", 0), "v103 world width");
                    Check.Equal(60, BsonHelper.GetInt(sizeType, "WorldSizeY", 0), "v103 world height");

                    BSONObject gravity = BsonHelper.GetObject(world, "WorldGravityMode");
                    Check.NotNull(gravity, "the payload carries WorldGravityMode");
                    Check.Equal(0, BsonHelper.GetInt(gravity, "GM", -1), "gravity mode normal");

                    // The whole key set of the reference GetWorldResponse: a missing key makes the
                    // client drop back to the loading screen.
                    string[] referenceKeys =
                    {
                        "ID", "World", "WorldLayoutType", "WorldBackgroundType", "WorldWeatherType",
                        "WorldLightingType", "WorldMusicIndex", "WorldGravityMode", "WorldStartPoint",
                        "WorldSizeSettingsType", "BlockLayer", "BackgroundLayer", "WaterLayer",
                        "WiringLayer", "BlockLayerHits", "BackgroundLayerHits", "WaterLayerHits",
                        "WiringLayerHits", "BlockLayerHitBuffers", "BackgroundLayerHitBuffers",
                        "WaterLayerHitBuffers", "WiringLayerHitBuffers", "Collectables",
                        "WorldRandomEvents", "PlantedSeeds", "WorldItems", "InventoryId", "WorldItemId"
                    };

                    foreach (string key in referenceKeys)
                    {
                        Check.True(world.ContainsKey(key), "the world payload carries '" + key + "' like the reference server");
                    }

                    Check.Equal("Gw", BsonHelper.GetString(world, "ID", string.Empty), "the world document is a Gw packet");

                    BSONObject startPoint = BsonHelper.GetObject(world, "WorldStartPoint");
                    Check.NotNull(startPoint, "the payload carries WorldStartPoint");

                    BSONObject layout = BsonHelper.GetObject(world, "WorldLayoutType");
                    Check.NotNull(layout, "the payload carries WorldLayoutType");
                    Check.Equal(0, BsonHelper.GetInt(layout, "Count", -1), "layout type Basic is stored in Count");

                    // 80 * 60 tiles, two bytes per layer entry.
                    Check.Equal(9600, BsonHelper.GetBinary(world, "BlockLayer").Length, "block layer size");

                    string[] hitBuffers = { "BlockLayerHitBuffers", "BackgroundLayerHitBuffers", "WaterLayerHitBuffers", "WiringLayerHitBuffers" };

                    foreach (string hitBuffer in hitBuffers)
                    {
                        BSONValue buffer = null;
                        Check.True(world.TryGetValue(hitBuffer, out buffer), "the payload carries " + hitBuffer);
                        Check.NotNull(buffer, hitBuffer + " is not null");
                        Check.Equal(4800, buffer.int32ListValue.Count, hitBuffer + " has one entry per tile");
                    }

                    // The world has to exist in memory now.
                    Check.NotNull(harness.Server.GetWorldManager().GetByName("TUTORIAL2"), "the world is loaded on the server");
                }
            }
        }

        /// <summary>
        /// The shipped default (capture mode) has to answer with the same packet shape that was
        /// captured from the original server: pD is forwarded unchanged and only the identity
        /// fields (U/UN/rUN) come from our account. This is the combination the v103 client was
        /// confirmed to accept.
        /// </summary>
        private static void CapturePlayerDataMode()
        {
            using (ServerHarness harness = ServerHarness.Start(fullPlayerData: false))
            using (TestClient client = new TestClient(harness.Port))
            {
                BSONObject login = client.Login();
                Check.NotNull(login, "the server has to answer GPd");

                string[] capturedKeys = { "ID", "U", "UN", "pD", "Email", "EmailVerified", "rUN", "WN", "BPl", "NV", "WV", "Wo" };

                foreach (string key in capturedKeys)
                {
                    Check.True(BsonHelper.Has(login, key), "the GPd reply contains the captured key '" + key + "'");
                }

                BSONObject captured = SimpleBSON.Load(File.ReadAllBytes("player.dat").Skip(4).ToArray())["m0"] as BSONObject;
                Check.NotNull(captured, "player.dat contains the captured GPd reply");
                BSONObject capturedData = SimpleBSON.Load(BsonHelper.GetBinary(captured, "pD"));

                BSONObject pd = LoginPayload(login);

                Check.Equal(capturedData.Count, pd.Count, "capture mode does not inject extra pD fields");

                foreach (string key in capturedData.Keys)
                {
                    Check.True(pd.ContainsKey(key), "the captured pD field '" + key + "' is passed through");
                }
                Check.Equal(BsonHelper.GetInt(captured, "NV", 0), BsonHelper.GetInt(login, "NV", 0), "NV is passed through unchanged");
                Check.Equal(BsonHelper.GetString(captured, "Wo", "-"), BsonHelper.GetString(login, "Wo", "-"), "Wo is passed through unchanged");
                Check.Equal(client.UserID.ToString("X8"), BsonHelper.GetString(login, "U", string.Empty), "U carries our account id");
            }
        }

        /// <summary>
        /// The reference server ignores GSb/A/iEC/ULS/gLSI/WREU/TState (IgnoredPacket) and answers
        /// nothing. Echoing GSb back was what made the client throw while it was still loading the
        /// world: it reads it as scoreboard data.
        /// </summary>
        private static void IgnoredRequestsStaySilent()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = LoginAndJoin(harness))
            {
                string[] ignored = { "GSb", "A", "iEC", "ULS", "gLSI", "WREU", "TState", "GFLi" };

                foreach (string id in ignored)
                {
                    client.Send(new BSONObject(id));
                    BSONObject reply = client.WaitFor(id, 400);
                    Check.True(reply == null, "the server must not answer '" + id + "' (the reference ignores it)");
                }
            }
        }

        private static void HelpCommand()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = LoginAndJoin(harness))
            {
                string reply = client.Chat("/help");

                Check.NotNull(reply, "/help has to answer");
                Check.Contains(reply, "Commands >>", "the help header");
                Check.Contains(reply, "/clearinv", "/clearinv has to be listed");
                Check.Contains(reply, "/item", "/item has to be listed");
                Check.Contains(reply, "/find", "/find has to be listed");
                Check.Contains(reply, "/register", "/register has to be listed");
                Check.Contains(reply, "/login", "/login has to be listed");
                Check.Contains(reply, "/gm", "/gm has to be listed");
                Check.Contains(reply, "/spin", "/spin has to be listed");
                Check.Contains(reply, "/pay", "/pay has to be listed");
                Check.DoesNotContain(reply, "givegems", "admin console commands are not shown to players");
                Check.DoesNotContain(reply, "setrank", "admin console commands are not shown to players");
            }
        }

        private static void FindCommand()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = LoginAndJoin(harness))
            {
                string found = client.Chat("/find stone");
                Check.NotNull(found, "/find has to answer");
                Check.Contains(found, "Found items", "items containing 'stone' have to be found");

                string notFound = client.Chat("/find xyzitemnotfound");
                Check.NotNull(notFound, "/find has to answer for unknown names");
                Check.Contains(notFound, "No item containing", "unknown names are reported");

                string upper = client.Chat("/FIND STONE");
                Check.NotNull(upper, "/find is case insensitive");

                string multiWord = client.Chat("/find   stone    block");
                Check.NotNull(multiWord, "repeated spaces are handled");

                string usage = client.Chat("/find");
                Check.Contains(usage, "Usage: /find", "missing arguments show the usage");
            }
        }

        private static void ItemCommand()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = LoginAndJoin(harness))
            {
                Item item = ItemDB.GetByID(1);
                Check.True(item.IsValid, "item id 1 exists in items.txt");

                string reply = client.Chat("/item 1");
                Check.NotNull(reply, "/item has to answer");
                Check.Contains(reply, "Given 999", "the item is dropped");

                Player player = harness.Server.GetOnlinePlayerByName(client.Name);
                Check.NotNull(player, "the player is online");
                Check.True(player.world != null && player.world.collectables.Count > 0, "the dropped item exists in the world");

                string invalid = client.Chat("/item 999999");
                Check.Contains(invalid, "not found", "invalid ids are reported");

                string nonNumeric = client.Chat("/item abc");
                Check.Contains(nonNumeric, "not a valid item ID", "non numeric ids are reported");

                string usage = client.Chat("/item");
                Check.Contains(usage, "Usage: /item", "missing arguments show the usage");

                // /give is the historical alias documented in the README.
                string alias = client.Chat("/give 1");
                Check.Contains(alias, "Given 999", "/give is an alias of /item");

                // Shop items may not be spawned with /item.
                string shopItem = client.Chat("/item 413");
                Check.Contains(shopItem, "must be bought", "shop items cannot be dropped for free");
            }
        }

        private static void SpinCommand()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = LoginAndJoin(harness))
            {
                string reply = client.Chat("/spin");
                Check.NotNull(reply, "/spin has to answer");
                Check.Contains(reply, "SPIN", "/spin confirms the spin");
            }
        }

        private static void PayCommand()
        {
            using (ServerHarness harness = ServerHarness.Start())
            {
                using (TestClient sender = LoginAndJoin(harness))
                using (TestClient receiver = LoginAndJoin(harness))
                {
                    Check.NotEqual(sender.UserID, receiver.UserID, "two clients have to be two accounts");

                    string notEnough = sender.Chat($"/pay {receiver.Name} 50");
                    Check.Contains(notEnough, "Not enough gems", "a transfer without gems is rejected");

                    harness.Server.Admin.Execute($"givegems {sender.Name} 500");

                    Player senderPlayer = harness.Server.GetOnlinePlayerByName(sender.Name);
                    Player receiverPlayer = harness.Server.GetOnlinePlayerByName(receiver.Name);
                    Check.NotNull(senderPlayer, "sender is online");
                    Check.NotNull(receiverPlayer, "receiver is online");

                    string transferred = sender.Chat($"/pay {receiver.Name} 50");
                    Check.Contains(transferred, "Transferred 50", "the transfer succeeds");
                    Check.Equal(450, senderPlayer.Data.Gems, "sender paid 50 gems");
                    Check.Equal(50, receiverPlayer.Data.Gems, "receiver got 50 gems");

                    string tooSmall = sender.Chat($"/pay {receiver.Name} 10");
                    Check.Contains(tooSmall, "between 50 and 9999999", "amounts below the minimum are rejected");

                    string negative = sender.Chat($"/pay {receiver.Name} -50");
                    Check.Contains(negative, "positive number", "negative amounts are rejected");

                    string notANumber = sender.Chat($"/pay {receiver.Name} abc");
                    Check.Contains(notANumber, "positive number", "non numeric amounts are rejected");

                    string toSelf = sender.Chat($"/pay {sender.Name} 50");
                    Check.Contains(toSelf, "yourself", "transfers to yourself are rejected");

                    string offline = sender.Chat("/pay NoSuchPlayerHere 50");
                    Check.Contains(offline, "offline", "unknown receivers are reported");

                    string usage = sender.Chat("/pay");
                    Check.Contains(usage, "Usage: /pay", "missing arguments show the usage");

                    Check.Equal(450, senderPlayer.Data.Gems, "failed transfers never changed the balance");
                    Check.Equal(50, receiverPlayer.Data.Gems, "failed transfers never credited the receiver");
                }
            }
        }

        private static void GlobalMessageCommand()
        {
            using (ServerHarness harness = ServerHarness.Start())
            {
                using (TestClient sender = LoginAndJoin(harness))
                using (TestClient receiver = LoginAndJoin(harness))
                {
                    string poor = sender.Chat("/gm hello everybody");
                    Check.Contains(poor, "Not enough gems", "broadcasts need 100 gems");

                    harness.Server.Admin.Execute($"givegems {sender.Name} 250");

                    Player senderPlayer = harness.Server.GetOnlinePlayerByName(sender.Name);
                    Check.NotNull(senderPlayer, "sender is online");

                    string reply = sender.Chat("/gm hello everybody");
                    Check.Contains(reply, "Sent message to everybody", "the broadcast is confirmed");
                    Check.Equal(150, senderPlayer.Data.Gems, "the broadcast costs exactly 100 gems");

                    string received = receiver.WaitForBroadcast(message => message.Contains("hello everybody"), 5000);
                    Check.NotNull(received, "the other player has to receive the global message");

                    string usage = sender.Chat("/gm");
                    Check.Contains(usage, "Usage: /gm", "an empty broadcast shows the usage");
                    Check.Equal(150, senderPlayer.Data.Gems, "an invalid broadcast costs nothing");
                }
            }
        }

        private static void ClearInventoryCommand()
        {
            using (ServerHarness harness = ServerHarness.Start())
            {
                TestClient client = LoginAndJoin(harness);
                Player player = harness.Server.GetOnlinePlayerByName(client.Name);
                Check.NotNull(player, "the player is online");
                Check.True(player.Data.Inventory.UsedSlots > 0, "a fresh player has a starter inventory");

                string reply = client.Chat("/clearinv");
                Check.Contains(reply, "Cleared inventory", "the command confirms the clean up");
                Check.Equal(0, player.Data.Inventory.UsedSlots, "the inventory is empty");

                harness.Server.SaveAll("test");

                byte[] stored = Db.Blob(harness.Server, "SELECT Inventory FROM players WHERE ID=@ID", ("@ID", (long)client.UserID));
                Check.True(stored == null || stored.Length == 0, "the empty inventory is persisted");

                client.Dispose();
            }
        }

        private static void RegisterAndLoginCommand()
        {
            using (ServerHarness harness = ServerHarness.Start())
            {
                string userName = "Bob" + Util.RandomString(4);
                string password = "pass1234";

                uint accountID;

                using (TestClient first = LoginAndJoin(harness))
                {
                    string reply = first.Chat($"/register {userName} {password}");
                    Check.Contains(reply, "registered", "the account is created");

                    accountID = first.UserID;

                    Check.Equal(userName, Db.Text(harness.Server, "SELECT Name FROM players WHERE ID=@ID", ("@ID", (long)accountID)), "the new name is stored");
                    Check.Equal(password, Db.Text(harness.Server, "SELECT Pass FROM players WHERE ID=@ID", ("@ID", (long)accountID)), "the password is stored");
                }

                string secondCogID;
                string secondCogToken;

                using (TestClient second = new TestClient(harness.Port))
                {
                    second.VersionCheck();
                    second.Login();

                    secondCogID = second.CogID;
                    secondCogToken = second.CogToken;

                    Check.NotEqual(accountID, second.UserID, "the second client starts with a temporary account");

                    string duplicate = second.Chat($"/register {userName} otherpass");
                    Check.Contains(duplicate, "already exists", "duplicate usernames are rejected");

                    string wrongPassword = second.Chat($"/login {userName} wrongpass");
                    Check.Contains(wrongPassword, "password is wrong", "wrong passwords are rejected");

                    string login = second.Chat($"/login {userName} {password}");
                    Check.Contains(login, "Logged in as", "the account login succeeds");

                    Check.Equal(0L, Db.Long(harness.Server, "SELECT COUNT(*) FROM players WHERE ID=@ID", ("@ID", (long)second.UserID)), "the temporary account was removed");
                    Check.Equal(secondCogToken, Db.Text(harness.Server, "SELECT Token FROM players WHERE Name=@Name", ("@Name", userName)), "the account is linked to the new Cognito identity");
                    Check.Equal(1L, Db.Long(harness.Server, "SELECT COUNT(*) FROM players WHERE Name=@Name COLLATE NOCASE", ("@Name", userName)), "the account exists exactly once");
                }

                // After the merge the old account must be usable with the new identity.
                using (TestClient third = new TestClient(harness.Port, secondCogID, secondCogToken))
                {
                    third.VersionCheck();
                    third.Login();

                    Check.Equal(accountID, third.UserID, "the merged account keeps its user id");
                    Check.Equal(userName, third.Name, "the merged account keeps its name");
                }
            }
        }

        private static void NormalChat()
        {
            using (ServerHarness harness = ServerHarness.Start())
            {
                using (TestClient speaker = LoginAndJoin(harness))
                using (TestClient listener = LoginAndJoin(harness))
                {
                    BSONObject chat = new BSONObject("WCM");
                    chat["msg"] = "hello world";
                    speaker.Send(chat);

                    BSONObject broadcast = listener.WaitFor("WCM", m =>
                    {
                        BSONObject cmb = BsonHelper.GetObject(m, "CmB");
                        return cmb != null && BsonHelper.GetString(cmb, "userID", string.Empty).Length > 0 &&
                               BsonHelper.GetString(cmb, "message", string.Empty) == "hello world";
                    }, 5000);

                    Check.NotNull(broadcast, "normal chat is broadcast to the other players");
                }
            }
        }

        private static void ReconnectKeepsAccount()
        {
            using (ServerHarness harness = ServerHarness.Start())
            {
                uint userID;
                string name;
                string cogID = "reconnect-cognito";
                string cogToken = "reconnect-token";

                using (TestClient first = new TestClient(harness.Port, cogID, cogToken))
                {
                    first.VersionCheck();
                    first.Login();
                    userID = first.UserID;
                    name = first.Name;

                    harness.Server.Admin.Execute($"givegems {name} 777");

                    Player player = harness.Server.GetOnlinePlayerByName(name);
                    Check.NotNull(player, "the player is online");
                    player.Data.Inventory.TryAdd(new InventoryItem(1, 0, 42), out _);

                    harness.Server.SaveAll("test");
                    first.Disconnect();
                }

                Thread.Sleep(250);

                using (TestClient second = new TestClient(harness.Port, cogID, cogToken))
                {
                    second.VersionCheck();
                    BSONObject login = second.Login();

                    Check.Equal(userID, second.UserID, "the reconnect lands on the same account");
                    Check.Equal(name, second.Name, "the reconnect keeps the name");

                    BSONObject pd = LoginPayload(login);
                    Check.Equal(777, BsonHelper.GetInt(pd, "gems", -1), "the gems survived the reconnect");

                    byte[] inv = BsonHelper.GetBinary(pd, "inv");
                    Check.NotNull(inv, "the inventory is sent on reconnect");

                    PlayerInventory restored = new PlayerInventory(inv);
                    Check.True(restored.Get(1) != null && restored.Get(1).amount >= 42, "the inventory survived the reconnect");
                }
            }
        }

        private static void RestartKeepsData()
        {
            string root = ServerHarness.CreateRoot();
            uint userID;
            string name;
            string cogID = "restart-cognito";
            string cogToken = "restart-token";

            using (ServerHarness first = ServerHarness.Start(root))
            {
                using (TestClient client = new TestClient(first.Port, cogID, cogToken))
                {
                    client.VersionCheck();
                    client.Login();
                    userID = client.UserID;
                    name = client.Name;

                    first.Server.Admin.Execute($"givegems {name} 1234");
                    first.Server.Admin.Execute($"getinfo {name}");

                    Player player = first.Server.GetOnlinePlayerByName(name);
                    Check.NotNull(player, "the player is online");
                    Check.Equal(1234, player.Data.Gems, "the admin command changed the gems");

                    player.Data.Inventory.TryAdd(new InventoryItem(2, 0, 77), out _);
                    first.Server.SaveAll("test");

                    client.Disconnect();
                }
            }

            using (ServerHarness second = ServerHarness.Start(root))
            {
                using (TestClient client = new TestClient(second.Port, cogID, cogToken))
                {
                    client.VersionCheck();
                    BSONObject login = client.Login();

                    Check.Equal(userID, client.UserID, "the account is the same after a restart");
                    Check.Equal(name, client.Name, "the name survived the restart");

                    BSONObject pd = LoginPayload(login);
                    Check.Equal(1234, BsonHelper.GetInt(pd, "gems", -1), "the gems survived the restart");

                    PlayerInventory inv = new PlayerInventory(BsonHelper.GetBinary(pd, "inv"));
                    Check.True(inv.Get(2) != null && inv.Get(2).amount >= 77, "the inventory survived the restart");
                }
            }
        }

        private static void PortInUseFails()
        {
            using (ServerHarness harness = ServerHarness.Start())
            {
                ServerConfig config = new ServerConfig();
                config.Port = harness.Port;

                using (PWServer second = new PWServer(harness.Port, config))
                {
                    bool started = second.Start(out string error);

                    Check.False(started, "a second server on the same port must not start");
                    Check.Contains(error, "already in use", "the error explains that the port is taken");
                }

                // The first server has to be unaffected.
                using (TestClient client = new TestClient(harness.Port))
                {
                    Check.NotNull(client.VersionCheck(), "the original server still answers");
                }
            }
        }

        private static void InvalidInputs()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = LoginAndJoin(harness))
            {
                string unknown = client.Chat("/definitelynotacommand");
                Check.Contains(unknown, "Unknown command", "unknown commands are reported");

                string registerShort = client.Chat("/register ab cd");
                Check.Contains(registerShort, "too short", "short names are rejected");

                string registerIllegal = client.Chat("/register bad!name pass123");
                Check.Contains(registerIllegal, "illegal character", "illegal characters are rejected");

                string loginUsage = client.Chat("/login");
                Check.Contains(loginUsage, "Usage: /login", "missing arguments show the usage");

                string longCommand = client.Chat("/find " + new string('a', 400));
                Check.NotNull(longCommand, "an oversized command gets an answer instead of a crash");
                Check.Contains(longCommand, "too long", "oversized commands are reported");

                // The server has to stay alive and responsive after all that.
                Check.NotNull(client.Chat("/help"), "the server still answers after invalid input");
                Check.True(harness.Server.GetPlayersIngameCount() >= 1, "the player is still online");
            }
        }

        /// <summary>
        /// The v103 client reads these fields. Every key below is also sent by the reference v103
        /// server (example/Pixel-Worlds-Server-main), so it has to be present here too.
        /// </summary>
        private static void PlayerDataFields()
        {
            using (ServerHarness harness = ServerHarness.Start())
            {
                using (TestClient client = new TestClient(harness.Port))
                {
                    client.VersionCheck();
                    BSONObject login = client.Login();

                    foreach (string key in new string[] { "ID", "U", "UN", "rUN", "pD", "Email", "EmailVerified", "WN", "BPl", "NV", "WV", "Wo" })
                        Check.True(BsonHelper.Has(login, key), $"the GPd answer contains '{key}'");

                    Check.Equal("GPd", BsonHelper.GetString(login, "ID", string.Empty), "the answer keeps the GPd id");

                    BSONObject pd = LoginPayload(login);

                    string[] required =
                    {
                        "UN", "tutorialState", "cameraZoomLevel", "cZv", "gems", "bcs", "slots", "inv", "invData",
                        "belt1", "spots", "fam", "pCosT", "pCosET", "famName", "isFamMaxLvl", "faceAnim", "skin",
                        "gender", "statistics", "accountAge", "countryCode", "VIPendTime", "nameChangeCounter",
                        "experienceAmount", "xpAmount", "playerAdminStatusKey", "showLocation", "showOnlineStatus",
                        "gV", "pEffs", "playerAmounts", "instructionStates", "achievementCurrentValues",
                        "achievementsCompletedStates", "achievementRewardsClaimed", "questListCountKey",
                        "questCurrentIDKey", "questCurrentPhaseKey", "faceExpressionListIDKey",
                        "boughtExpressionsListKey", "alreadyBoughtOneTimeItems", "dailyQuestNextAvailListKey",
                        "previousThreeDailyQuestIdsKey", "tutorialQuestCompleteState", "Tutorial1currentStep",
                        "Tutorial2currentStep", "Tutorial5currentStep", "Tutorial11currentStep",
                        "Tutorial5InventorySizeKey", "Tutorial8questVisitedWorldsListKey",
                        "Tutorial9questVisitedWorldsListKey", "tutorialIDListKey", "limitedOffersKey",
                        "limitedOffersUsedKey", "starter", "cGFee", "cGBee", "ftueSoldItemIDsKey", "skinBO"
                    };

                    foreach (string key in required)
                        Check.True(BsonHelper.Has(pd, key), $"the pD payload contains '{key}'");

                    Check.True(BsonHelper.GetInt(pd, "gems", -1) >= 0, "gems are part of pD");
                    Check.True(BsonHelper.GetInt(pd, "slots", 0) > 0, "slots are part of pD");
                    Check.NotNull(BsonHelper.GetBinary(pd, "inv"), "the inventory blob is part of pD");
                }
            }
        }

        /// <summary>
        /// The reference v103 client (example/Pixel-Worlds-Server-main) does not use Amazon
        /// Cognito: the server issues the token on the first logon and the client sends it back.
        /// </summary>
        private static void TokenLoginFlow()
        {
            using (ServerHarness harness = ServerHarness.Start())
            {
                uint firstUserID;
                string userName;
                string token;

                using (TestClient client = new TestClient(harness.Port, string.Empty, string.Empty))
                {
                    client.VersionCheck();

                    token = client.LoginWithToken(string.Empty);

                    Check.NotNull(token, "the server issues a login token for a client without Cognito");
                    Check.Equal(24, token.Length, "the issued token has the length the v103 client uses");
                    Check.True(client.UserID > 0, "a user id is assigned");
                    Check.Contains(client.Name, "Subject_", "a new token account gets a Subject_ name");

                    firstUserID = client.UserID;
                    userName = client.Name;

                    Check.True(client.JoinWorld("TUTORIAL2"), "a token account can join a world");
                    Check.NotNull(client.LoadWorld("TUTORIAL2"), "the world payload arrives for a token account");

                    Check.Contains(client.Chat("/item 1"), "Given", "the account works right after the token login");
                }

                using (TestClient again = new TestClient(harness.Port, string.Empty, string.Empty))
                {
                    again.VersionCheck();

                    string issuedAgain = again.LoginWithToken(token);

                    Check.True(issuedAgain == null, "a known token is not replaced");
                    Check.Equal(firstUserID, again.UserID, "the token maps to the same account");
                    Check.Equal(userName, again.Name, "the account keeps its name");

                    Check.Equal(token, Db.Text(harness.Server, "SELECT Token FROM players WHERE ID=@ID", ("@ID", (long)firstUserID)),
                        "the token stays in the database");
                }
            }
        }
    }
}
