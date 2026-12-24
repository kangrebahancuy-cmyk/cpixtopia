using System;
using System.Collections.Generic;
using System.Text;
using PixelWorldsServer2.Networking.Server;
using System.IO;
using Kernys.Bson;
using PixelWorldsServer2.DataManagement;
using System.Linq;
using static PixelWorldsServer2.World.WorldInterface;
using System.Threading;

namespace PixelWorldsServer2.World
{
    public class WorldSession
    {
        private PWServer pServer = null;
        private byte version = 0x1;
        private List<Player> players = new List<Player>();
        public Dictionary<int, Collectable> collectables = new Dictionary<int, Collectable>();
        public int colID = 0;
        public uint WorldID = 0;
        public short SpawnPointX = 36, SpawnPointY = 24;
        public string WorldName = string.Empty;
        private WorldTile[,] tiles = null;
        public int GetSizeX() => tiles == null ? 0 : tiles.GetUpperBound(0) + 1;
        public int GetSizeY() => tiles == null ? 0 : tiles.GetUpperBound(1) + 1;

        /// <summary>Upper bound for dropped items per world (protects the server from flooding).</summary>
        public const int MaxCollectables = 4000;

        public uint OwnerID = 0;
        public List<Player> Players => players;
        public void AddPlayer(Player p)
        {
            if (p == null)
                return;

            if (HasPlayer(p) == -1)
                players.Add(p);

            p.world = this;
        }

        public int HasPlayer(Player p)
        {
            for (int i = 0; i < players.Count; i++)
            {
                if (p.Data.UserID == players[i].Data.UserID)
                    return i;
            }

            return -1;
        }
        public void RemovePlayer(Player p)
        {
            int idx = HasPlayer(p);

            if (idx >= 0)
                players.RemoveAt(idx);

            p.world = null;
        }

        public void RemoveCollectable(int colID, Player toIgnore = null)
        {
            if (!collectables.Remove(colID))
                return;

            BSONObject bObj = new BSONObject("RC");
            bObj["CollectableID"] = colID;

            Broadcast(ref bObj, toIgnore);
        }

        public void Broadcast(ref BSONObject bObj, params Player[] ignored) // ignored player can be used to ignore packet being sent to player itself.
        {
            foreach (var p in players)
            {
                if (ignored.Contains(p))
                    continue;

                p.Send(ref bObj);
            }
        }

        public void Drop(int id, int amt, double posX, double posY, int gem = -1)
        {
            if (collectables.Count >= MaxCollectables)
                return; // world is full of dropped items, ignore instead of growing forever

            if (amt <= 0)
                return;

            int cId = ++colID;
            BSONObject cObj = new BSONObject("nCo");
            cObj["CollectableID"] = cId;
            cObj["BlockType"] = id;
            cObj["Amount"] = amt;
            cObj["InventoryType"] = gem < 0 ? ItemDB.GetByID(id).type : 0;

            Collectable c = new Collectable();
            c.amt = (short)amt;
            c.item = (short)id;
            c.posX = posX * Math.PI;
            c.posY = posY * Math.PI;
            c.gemType = (short)gem;

            cObj["PosX"] = c.posX;
            cObj["PosY"] = c.posY;
            cObj["IsGem"] = c.gemType > -1;
            cObj["GemType"] = c.gemType < 0 ? 0 : c.gemType;
            
            collectables[cId] = c;

            Broadcast(ref cObj);
        }

        public WorldSession(PWServer pServer, string worldName = "")
        {
            if (worldName == "")
                return;

            // load from SQL and File, if it doesn't exist, then generate.
            // first retrieve worldID, name, metadata... if fail, then generate world.
            this.pServer = pServer;
            string path = $"maps/{worldName}.map";

            if (!File.Exists(path))
            {
#if DEBUG
                Util.Log("Generating new world with name: " + worldName);
#endif
                // generate world
                Generate(worldName);
                return;
            }

            Util.Log("Attempting to load world from file...");

            try
            {
                Deserialize(Util.LZMAHelper.DecompressLZMA(File.ReadAllBytes(path)));
                this.WorldName = worldName;
            }
            catch (Exception ex)
            {
                Util.LogError($"World file '{path}' is corrupted ({ex.Message}). The file is kept for recovery, a new world is generated.");

                try
                {
                    string backup = path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                    File.Move(path, backup, true);
                    Util.LogWarning($"Corrupted world file was moved to '{backup}'.");
                }
                catch (Exception moveError)
                {
                    Util.LogWarning("Could not move the corrupted world file: " + moveError.Message);
                }

                Generate(worldName);
            }
        }

        public void Generate(string name)
        {
            // first, add new entry to sql:
            // todo filter the name from bad shit b4 release...
            SpawnPointX = (short)(1 + new Random().Next(79));
            WorldName = name;

            SetupTerrain();
        }

        public void Save()
        {
            if (string.IsNullOrEmpty(WorldName) || tiles == null)
                return;

            string path = $"maps/{WorldName}.map";
            string tempPath = path + ".tmp";

            try
            {
                if (!Directory.Exists("maps"))
                    Directory.CreateDirectory("maps");

                using (MemoryStream ms = new MemoryStream())
                {
                    ms.WriteByte(0x1); // version
                    ms.Write(BitConverter.GetBytes(OwnerID));

                    int sizeX = GetSizeX();
                    int sizeY = GetSizeY();

                    for (int y = 0; y < sizeY; y++)
                    {
                        for (int x = 0; x < sizeX; x++)
                        {
                            var tile = GetTile(x, y);

                            if (tile == null)
                            {
                                ms.Write(BitConverter.GetBytes((short)0));
                                ms.Write(BitConverter.GetBytes((short)0));
                                ms.Write(BitConverter.GetBytes((short)0));
                                ms.Write(BitConverter.GetBytes((short)0));
                                continue;
                            }

                            ms.Write(BitConverter.GetBytes(tile.fg.id));
                            ms.Write(BitConverter.GetBytes(tile.bg.id));
                            ms.Write(BitConverter.GetBytes(tile.water.id));
                            ms.Write(BitConverter.GetBytes(tile.wire.id));
                        }
                    }

                    Collectable[] dropped = collectables.Values.ToArray();

                    ms.Write(BitConverter.GetBytes(dropped.Length));

                    foreach (Collectable col in dropped)
                    {
                        ms.Write(BitConverter.GetBytes(col.item));
                        ms.Write(BitConverter.GetBytes(col.amt));
                        ms.Write(BitConverter.GetBytes(col.posX));
                        ms.Write(BitConverter.GetBytes(col.posY));
                        ms.Write(BitConverter.GetBytes(col.gemType));
                    }

                    File.WriteAllBytes(tempPath, Util.LZMAHelper.CompressLZMA(ms.ToArray()));

                    // Atomic replace: a crash during the write can never destroy the old map.
                    if (File.Exists(path))
                        File.Move(tempPath, path, true);
                    else
                        File.Move(tempPath, path, false);
                }
            }
            catch (Exception ex)
            {
                Util.LogError($"Could not save world '{WorldName}': {ex.Message}");

                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (Exception)
                {
                }
            }
        }

        public void SetupTerrain()
        {
            Util.Log("Setting up world terrain...");
            // empty world for now
            tiles = new WorldTile[80, 60];

            for (int i = 0; i < tiles.GetLength(1); i++)
            {
                for (int j = 0; j < tiles.GetLength(0); j++)
                {
                    tiles[j, i] = new WorldTile();
                }
            }

            for (int y = 0; y < SpawnPointY; y++)
            {
                for (int x = 0; x < GetSizeX(); x++)
                {
                    tiles[x, y].fg.id = 1;
                    tiles[x, y].bg.id = 2;
                }
            }
        }

        public WorldTile GetTile(int x, int y)
        {
            if (x >= GetSizeX() || y >= GetSizeY() || x < 0 || y < 0)
                return null;

            return tiles[x, y];
        }

        public BSONObject Serialize()
        {
            BSONObject wObj = new BSONObject();

            int tileLen = tiles.Length;
            int allocLen = tileLen * 2;

            byte[] blockLayerData = new byte[allocLen];
            byte[] backgroundLayerData = new byte[allocLen];
            byte[] waterLayerData = new byte[allocLen];
            byte[] wiringLayerData = new byte[allocLen];

            int width = GetSizeX();
            int height = GetSizeY();

            Util.Log($"Serializing world '{WorldName}' with width: {width} and height: {height}.");

            int pos = 0;
            for (int i = 0; i < tiles.Length; ++i)
            {
                int x = i % width;
                int y = i / width;

                if (x == SpawnPointX && y == SpawnPointY)
                    tiles[x, y].fg.id = 110;

                if (tiles[x, y].fg.id != 0) Buffer.BlockCopy(BitConverter.GetBytes(tiles[x, y].fg.id), 0, blockLayerData, pos, 2);
                if (tiles[x, y].bg.id != 0) Buffer.BlockCopy(BitConverter.GetBytes(tiles[x, y].bg.id), 0, backgroundLayerData, pos, 2);
                if (tiles[x, y].water.id != 0) Buffer.BlockCopy(BitConverter.GetBytes(tiles[x, y].water.id), 0, waterLayerData, pos, 2);
                if (tiles[x, y].wire.id != 0) Buffer.BlockCopy(BitConverter.GetBytes(tiles[x, y].wire.id), 0, wiringLayerData, pos, 2);
                pos += 2;
            }

            wObj[MsgLabels.MessageID] = MsgLabels.Ident.GetWorld;
            wObj["World"] = WorldName;
            wObj["BlockLayer"] = blockLayerData;
            wObj["BackgroundLayer"] = backgroundLayerData;
            wObj["WaterLayer"] = waterLayerData;
            wObj["WiringLayer"] = wiringLayerData;

            BSONObject cObj = new BSONObject();
            cObj["Count"] = collectables.Values.Count;

            for (int i = 0; i < collectables.Values.Count; i++)
            {
                var col = collectables.ElementAt(i).Value.GetAsBSON();
                var kv = collectables.ElementAt(i);

                col["CollectableID"] = kv.Key;
                cObj[$"C{i}"] = col;
            }

            List<int>[] layerHits = new List<int>[4];
            for (int j = 0; j < layerHits.Length; j++)
            {
                layerHits[j] = new List<int>();
                layerHits[j].AddRange(Enumerable.Repeat(0, tileLen));
            }

            List<int>[] layerHitBuffers = new List<int>[4];
            for (int j = 0; j < layerHitBuffers.Length; j++)
            {
                layerHitBuffers[j] = new List<int>();
                layerHitBuffers[j].AddRange(Enumerable.Repeat(0, tileLen));
            }

            wObj["BlockLayerHits"] = layerHits[0];
            wObj["BackgroundLayerHits"] = layerHits[1];
            wObj["WaterLayerHits"] = layerHits[2];
            wObj["WiringLayerHits"] = layerHits[3];

            wObj["BlockLayerHitBuffers"] = layerHitBuffers[0];
            wObj["BackgroundLayerHitBuffers"] = layerHitBuffers[1];
            wObj["WaterLayerHitBuffers"] = layerHitBuffers[2];

            // This used to write "WiringLayerHits" a second time, so the wiring hit buffers were
            // never sent and the client received the hit array twice.
            wObj["WiringLayerHitBuffers"] = layerHitBuffers[3];

            // change to template null count for optimization soon...
            BSONObject wLayoutType = new BSONObject();
            wLayoutType["Count"] = 0;
            BSONObject wBackgroundType = new BSONObject();
            wBackgroundType["Count"] = 0;
            BSONObject wMusicSettings = new BSONObject();
            wMusicSettings["Count"] = 0;

            BSONObject wStartPoint = new BSONObject();
            wStartPoint["x"] = (int)SpawnPointX; wStartPoint["y"] = (int)SpawnPointY;

            BSONObject wSizeSettings = new BSONObject();
            wSizeSettings["WorldSizeX"] = width; wSizeSettings["WorldSizeY"] = height;
            BSONObject wGravityMode = new BSONObject();
            wGravityMode["GM"] = 0; // v103 reads the gravity mode from "GM", not from "Count"
            BSONObject wRatings = new BSONObject();
            wRatings["Count"] = 0;
            BSONObject wRaceScores = new BSONObject();
            wRaceScores["Count"] = 0;
            BSONObject wLightingType = new BSONObject();
            wLightingType["Count"] = 0;


            wObj["WorldLayoutType"] = wLayoutType;
            wObj["WorldBackgroundType"] = wBackgroundType;
            wObj["WorldMusicIndex"] = wMusicSettings;
            wObj["WorldStartPoint"] = wStartPoint;
            wObj["WorldItemId"] = 0;

            // The v103 client reads the world size from "WorldSizeSettingsType" (see
            // example/Pixel-Worlds-Server-main -> GetWorldResponse). Sending only
            // "WorldSizeSettings" leaves the client with a 0x0 world, and the layer arrays it
            // then copies into are zero length - which is exactly the client side
            // "Destination array was not long enough" crash on world load. Both keys are sent so
            // older readers keep working.
            wObj["WorldSizeSettingsType"] = wSizeSettings;
            wObj["WorldSizeSettings"] = wSizeSettings;

            wObj["WorldGravityMode"] = wGravityMode;
            wObj["WorldRatingsKey"] = wRatings;
            wObj["WorldItemId"] = 1;
            wObj["InventoryId"] = 1;
            wObj["RatingBoardCountKey"] = 0;
            wObj["QuestStarterItemSummerCountKey"] = 0;
            wObj["WorldRaceScoresKey"] = wRaceScores;
            wObj["WorldTagKey"] = 0;
            wObj["PlayerMaxDeathsCountKey"] = 0;
            wObj["RatingBoardDateTimeKey"] = DateTimeOffset.UtcNow.Date;
            wObj["WorldLightingType"] = wLightingType;
            wObj["WorldWeatherType"] = wLightingType;
            wObj["WorldItems"] = new BSONObject();

            BSONObject pObj = new BSONObject();

            wObj["PlantedSeeds"] = pObj;
            wObj["Collectables"] = cObj;

            BSONObject wRandomEvents = new BSONObject();
            wRandomEvents["Count"] = 0;
            wObj["WorldRandomEvents"] = wRandomEvents;

            return wObj;
        }

        public void Deserialize(byte[] binary)
        {
            if (binary == null || binary.Length < 5)
                throw new InvalidDataException("World file is too short.");

            // load binary from file
            tiles = new WorldTile[80, 60]; // only this dimension is supported anyways
            for (int i = 0; i < tiles.GetLength(1); i++)
            {
                for (int j = 0; j < tiles.GetLength(0); j++)
                {
                    tiles[j, i] = new WorldTile();
                }
            }

            version = binary[0];
            OwnerID = BitConverter.ToUInt32(binary, 1);

            int pos = 5;
            for (int y = 0; y < GetSizeY(); y++)
            {
                for (int x = 0; x < GetSizeX(); x++)
                {
                    var tile = tiles[x, y];

                    tile.fg.id = BitConverter.ToInt16(binary, pos);
                    tile.bg.id = BitConverter.ToInt16(binary, pos + 2);
                    tile.water.id = BitConverter.ToInt16(binary, pos + 4);
                    tile.wire.id = BitConverter.ToInt16(binary, pos + 6);

                    if (tile.fg.id == 110)
                    {
                        SpawnPointX = (short)x;
                        SpawnPointY = (short)y;
                    }

                    pos += 8;
                }
            }

            int dropCount = 0;

            // Save() always wrote the drop count as Int32; older readers consumed Int16 and
            // then skipped 4 bytes, which only worked by accident. Read it as Int32 (the
            // stored format) and validate it against the remaining file size.
            if (pos + 4 <= binary.Length)
            {
                dropCount = BitConverter.ToInt32(binary, pos);
                pos += 4;
            }

            if (dropCount < 0)
                dropCount = 0;

            int maxDrops = (binary.Length - pos) / 22;

            if (dropCount > maxDrops)
            {
                Util.LogWarning($"World file contains {dropCount} drops but only {maxDrops} fit into the file - ignoring the rest.");
                dropCount = maxDrops;
            }

            for (int i = 0; i < dropCount; i++)
            {
                Collectable c = new Collectable();
                c.item = BitConverter.ToInt16(binary, pos);
                c.amt = BitConverter.ToInt16(binary, pos + 2);
                c.posX = BitConverter.ToDouble(binary, pos + 4);
                c.posY = BitConverter.ToDouble(binary, pos + 12);
                c.gemType = BitConverter.ToInt16(binary, pos + 20);
                collectables[++colID] = c;
                pos += 22;
            }
        }

    }
}
