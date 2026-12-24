using System;
using System.Collections.Generic;
using System.IO;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using PixelWorldsServer.Protocol;
using PixelWorldsServer.Protocol.Utils;

namespace PixelWorldsServer2.Tests
{
    /// <summary>
    /// End to end tests against the real v103 server: a real TCP socket, the real BSON framing,
    /// the real event pipeline and the real JSON storage. These cover the packets the client sends
    /// from the logon screen into a world (VChk, GPd, TTjW, Gw, GSb, MWli, rOP, ST, p).
    /// </summary>
    internal static class ProtocolIntegrationTests
    {
        public static void Register(List<TestCase> tests)
        {
            tests.Add(new TestCase("integration/VChk answers protocol 103", VersionCheckIsAnswered));
            tests.Add(new TestCase("integration/GPd creates an account and sends the player data", LoginCreatesAccount));
            tests.Add(new TestCase("integration/GPd with the handed out token reuses the account", LoginTokenReusesAccount));
            tests.Add(new TestCase("integration/TTjW answers WN + JR + WB", TryToJoinWorld));
            tests.Add(new TestCase("integration/Gw sends the compressed v103 world", GetWorldSendsReferencePacket));
            tests.Add(new TestCase("integration/MWli reports the world player count", MenuWorldLoadInfo));
            tests.Add(new TestCase("integration/ignored requests stay unanswered", IgnoredRequestsStaySilent));
            tests.Add(new TestCase("integration/ST is answered with the server time", SyncTimeIsAnswered));
            tests.Add(new TestCase("integration/p is echoed as p", PingIsEchoed));
            tests.Add(new TestCase("integration/rOP adds the player to the world", RequestOtherPlayerAddsSelf));
            tests.Add(new TestCase("integration/players and worlds are stored as JSON files", DataIsPersisted));
        }

        // ------------------------------------------------------------------ helpers

        private static BsonDocument LoginPayload(BsonDocument loginAnswer)
        {
            Check.NotNull(loginAnswer, "the login answer has to arrive");
            Check.True(loginAnswer.Contains("pD"), "the login answer contains the pD payload");

            BsonDocument playerData = BsonSerializer.Deserialize<BsonDocument>(loginAnswer["pD"].AsByteArray);
            Check.NotNull(playerData, "the pD payload has to decode");

            return playerData;
        }

        private static BsonDocument LoadWorld(TestClient client, string worldName)
        {
            BsonDocument worldPacket = client.RequestWorld(worldName);
            Check.NotNull(worldPacket, "the world has to be sent (GWC)");
            Check.True(worldPacket.Contains("W"), "the world packet contains the compressed world");

            byte[] compressed = worldPacket["W"].AsByteArray;
            Check.True(compressed.Length > 0, "the compressed world is not empty");

            using (MemoryStream stream = new MemoryStream(compressed))
                return BsonSerializer.Deserialize<BsonDocument>(LZMATools.Decompress(stream));
        }

        // ------------------------------------------------------------------ tests

        private static void VersionCheckIsAnswered()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = new TestClient(harness.Port))
            {
                BsonDocument answer = client.VersionCheck();

                Check.NotNull(answer, "the server has to answer VChk");
                Check.Equal("VChk", TestClient.GetId(answer), "the answer keeps the packet id");
                Check.Equal(103, answer["VN"].ToInt32(), "the protocol version is 103");
            }
        }

        private static void LoginCreatesAccount()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = new TestClient(harness.Port))
            {
                Check.NotNull(client.VersionCheck(), "VChk has to be answered");

                BsonDocument login = client.Login();
                Check.NotNull(login, "GPd has to be answered");
                Check.True(client.Name.StartsWith("SUBJECT_", StringComparison.Ordinal), "a new account gets a SUBJECT_ name: " + client.Name);

                string[] keys = { "ID", "U", "UN", "rUN", "pD", "Email", "EmailVerified", "WN", "BPl", "NV", "WV", "Wo" };

                foreach (string key in keys)
                    Check.True(login.Contains(key), "the GPd answer carries '" + key + "'");

                Check.Equal(client.Name, login["UN"].AsString, "UN is the account name");
                Check.True(login["U"].AsString.Length > 0, "U carries the account id");

                BsonDocument playerData = LoginPayload(login);
                Check.True(playerData["gems"].ToInt32() >= 0, "gems are part of pD");
                Check.True(playerData["slots"].ToInt32() > 0, "slots are part of pD");
                Check.True(playerData.Contains("inv"), "the inventory blob is part of pD");
                Check.True(playerData.Contains("tutorialState"), "the tutorial state is part of pD");
            }
        }

        private static void LoginTokenReusesAccount()
        {
            string root = ServerHarness.CreateRoot();
            string firstToken;
            string firstName;

            using (ServerHarness harness = ServerHarness.Start(root))
            {
                using (TestClient client = new TestClient(harness.Port))
                {
                    Check.NotNull(client.VersionCheck(), "VChk has to be answered");
                    Check.NotNull(client.Login(), "GPd has to be answered");

                    firstToken = client.Token;
                    firstName = client.Name;

                    Check.True(firstToken.Length > 0, "the server hands out a login token");
                }
            }

            using (ServerHarness harness = ServerHarness.Start(root))
            {
                using (TestClient client = new TestClient(harness.Port))
                {
                    client.Token = firstToken;

                    Check.NotNull(client.VersionCheck(), "VChk has to be answered");
                    BsonDocument login = client.Login();

                    Check.NotNull(login, "GPd has to be answered with the stored token");
                    Check.Equal(firstName, client.Name, "the token maps to the same account");
                    Check.Equal(firstName, login["UN"].AsString, "the account name survived the restart");
                }
            }
        }

        private static void TryToJoinWorld()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = new TestClient(harness.Port))
            {
                Check.NotNull(client.VersionCheck(), "VChk has to be answered");
                Check.NotNull(client.Login(), "GPd has to be answered");

                BsonDocument answer = client.JoinWorld("PIXELSTATION");

                Check.NotNull(answer, "TTjW has to be answered");
                Check.Equal("PIXELSTATION", answer["WN"].AsString, "the answer echoes the world name");
                Check.Equal(0, answer["JR"].ToInt32(), "the join result is Ok (0)");
                Check.Equal(0, answer["WB"].ToInt32(), "the answer echoes the biome");
            }
        }

        /// <summary>
        /// The world document has to be the one the v103 client understands: the size lives in
        /// "WorldSizeSettingsType", the layers are 2 bytes per tile and all four hit buffers are
        /// present. A missing key makes the client drop back to the loading screen.
        /// </summary>
        private static void GetWorldSendsReferencePacket()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = new TestClient(harness.Port))
            {
                Check.NotNull(client.VersionCheck(), "VChk has to be answered");
                Check.NotNull(client.Login(), "GPd has to be answered");
                Check.NotNull(client.JoinWorld("PIXELSTATION"), "TTjW has to be answered");

                BsonDocument world = LoadWorld(client, "PIXELSTATION");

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
                    Check.True(world.Contains(key), "the world payload carries '" + key + "' like the reference server");

                Check.Equal("Gw", world["ID"].AsString, "the world document is a Gw packet");
                Check.Equal("PIXELSTATION", world["World"].AsString, "the world name is inside the payload");

                BsonDocument size = world["WorldSizeSettingsType"].AsBsonDocument;
                Check.Equal(80, size["WorldSizeX"].ToInt32(), "world width");
                Check.Equal(60, size["WorldSizeY"].ToInt32(), "world height");

                const int tiles = 80 * 60;

                Check.Equal(tiles * 2, world["BlockLayer"].AsByteArray.Length, "the block layer is 2 bytes per tile");
                Check.Equal(tiles * 2, world["BackgroundLayer"].AsByteArray.Length, "the background layer is 2 bytes per tile");

                foreach (string buffer in new[] { "BlockLayerHitBuffers", "BackgroundLayerHitBuffers", "WaterLayerHitBuffers", "WiringLayerHitBuffers" })
                    Check.Equal(tiles, world[buffer].AsBsonArray.Count, buffer + " has one entry per tile");

                Check.True(world["Collectables"].AsBsonDocument.Contains("Count"), "Collectables carries a Count field");
                Check.True(world["WorldStartPoint"].AsBsonDocument.Contains("x"), "the start point is part of the payload");
                Check.Equal(0, world["WorldGravityMode"].AsBsonDocument["GM"].ToInt32(), "the gravity mode is normal");
            }
        }

        private static void MenuWorldLoadInfo()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = new TestClient(harness.Port))
            {
                Check.NotNull(client.VersionCheck(), "VChk has to be answered");
                Check.NotNull(client.Login(), "GPd has to be answered");
                Check.NotNull(client.JoinWorld("PIXELSTATION"), "TTjW has to be answered");
                Check.NotNull(LoadWorld(client, "PIXELSTATION"), "the world has to arrive");

                BsonDocument request = client.Packet("MWli");
                request["WN"] = "PIXELSTATION";

                BsonDocument answer = client.SendAndWait(request, "MWli");

                Check.NotNull(answer, "MWli has to be answered");
                Check.Equal("PIXELSTATION", answer["WN"].AsString, "the answer echoes the world name");
                Check.Equal(1, answer["Ct"].ToInt32(), "the player is inside the world");
            }
        }

        /// <summary>
        /// The reference server ignores GSb/A/iEC/ULS/gLSI/WREU/TState/GFLi. Answering them (an
        /// echoed GSb in particular) makes the client throw while it loads the world.
        /// </summary>
        private static void IgnoredRequestsStaySilent()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = new TestClient(harness.Port))
            {
                Check.NotNull(client.VersionCheck(), "VChk has to be answered");
                Check.NotNull(client.Login(), "GPd has to be answered");

                foreach (string id in new[] { "GSb", "A", "iEC", "ULS", "gLSI", "WREU", "TState", "GFLi" })
                {
                    client.Send(client.Packet(id));
                    Check.True(client.WaitForNoMessage(id, 300), "the server must not answer '" + id + "'");
                }
            }
        }

        private static void SyncTimeIsAnswered()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = new TestClient(harness.Port))
            {
                Check.NotNull(client.VersionCheck(), "VChk has to be answered");
                Check.NotNull(client.Login(), "GPd has to be answered");

                BsonDocument request = client.Packet("ST");
                request["ST"] = DateTime.UtcNow.Ticks;

                BsonDocument answer = client.SendAndWait(request, "ST");

                Check.NotNull(answer, "ST has to be answered");
                Check.True(answer.Contains("STime"), "the answer carries the server time");
                Check.True(answer.Contains("SSlp"), "the answer carries the server sleep interval");
            }
        }

        private static void PingIsEchoed()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = new TestClient(harness.Port))
            {
                BsonDocument answer = client.SendAndWait(client.Packet("p"), "p", 4000);

                Check.NotNull(answer, "p has to be answered with p");
            }
        }

        private static void RequestOtherPlayerAddsSelf()
        {
            using (ServerHarness harness = ServerHarness.Start())
            using (TestClient client = new TestClient(harness.Port))
            {
                Check.NotNull(client.VersionCheck(), "VChk has to be answered");
                Check.NotNull(client.Login(), "GPd has to be answered");
                Check.NotNull(client.JoinWorld("PIXELSTATION"), "TTjW has to be answered");
                Check.NotNull(LoadWorld(client, "PIXELSTATION"), "the world has to arrive");

                client.Send(client.Packet("rOP"));

                BsonDocument reply = client.WaitFor("rOP");

                Check.NotNull(reply, "rOP has to be answered");
                Check.Equal("rOP", TestClient.GetId(reply), "the answer keeps the packet id");
            }
        }

        private static void DataIsPersisted()
        {
            using (ServerHarness harness = ServerHarness.Start())
            {
                using (TestClient client = new TestClient(harness.Port))
                {
                    Check.NotNull(client.VersionCheck(), "VChk has to be answered");
                    Check.NotNull(client.Login(), "GPd has to be answered");
                    Check.NotNull(client.JoinWorld("PIXELSTATION"), "TTjW has to be answered");
                    Check.NotNull(LoadWorld(client, "PIXELSTATION"), "the world has to arrive");

                    string players = Path.Combine(harness.SaveDataPath, "Players");
                    Check.True(Directory.Exists(players), "SaveData/Players exists");
                    Check.True(Directory.GetFiles(players, "*.json").Length > 0, "the account was written as a JSON file");
                }

                harness.Stop();

                string worlds = Path.Combine(harness.SaveDataPath, "Worlds");
                Check.True(Directory.Exists(worlds), "SaveData/Worlds exists");
                Check.True(File.Exists(Path.Combine(worlds, "PIXELSTATION.json")), "the world was written as a JSON file");
            }
        }
    }
}
