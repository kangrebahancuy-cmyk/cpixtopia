using System;
using System.Collections.Generic;
using System.Linq;
using PixelWorldsServer2.Networking.Server;

namespace PixelWorldsServer2.World
{
    /// <summary>
    /// Keeps the loaded worlds in memory and saves/unloads them.
    ///
    /// Fixed during the migration:
    ///  * CheckAll() built a list of worlds to unload but never added anything to it, so
    ///    worlds were never unloaded (the server kept growing until it ran out of memory),
    ///  * worlds are now saved one by one with error isolation: one broken world file no
    ///    longer prevents the other worlds from being persisted,
    ///  * all list access is guarded, because the game loop, the console and the shutdown
    ///    path can touch the world list.
    /// </summary>
    public class WorldManager
    {
        private readonly PWServer pServer;
        private readonly List<WorldSession> worlds = new List<WorldSession>();
        private readonly object sync = new object();

        public WorldManager(PWServer pServer)
        {
            this.pServer = pServer;
        }

        public List<WorldSession> GetWorlds()
        {
            lock (sync)
            {
                return worlds.ToList();
            }
        }

        private readonly int UNLOAD_WORLDS_MB_THRESHOLD = 768;

        /// <summary>Unloads worlds without players when the process uses a lot of memory.</summary>
        public void CheckAll()
        {
            long totalMemMB = GC.GetTotalMemory(false) / (1024 * 1024);

            if (totalMemMB < UNLOAD_WORLDS_MB_THRESHOLD)
                return;

            List<WorldSession> toRemove = new List<WorldSession>();

            lock (sync)
            {
                foreach (WorldSession w in worlds)
                {
                    if (w.Players.Count > 0)
                        continue;

                    try
                    {
                        w.Save();
                        toRemove.Add(w);
                    }
                    catch (Exception ex)
                    {
                        Util.LogError($"Could not unload world '{w.WorldName}': {ex.Message}");
                    }
                }

                foreach (WorldSession w in toRemove)
                    worlds.Remove(w);
            }

            if (toRemove.Count > 0)
            {
                Util.Log($"Unloaded {toRemove.Count} idle world(s) to free memory ({totalMemMB} MB in use).");
                GC.Collect();
            }
        }

        public void Clear()
        {
            lock (sync)
            {
                worlds.Clear();
            }
        }

        public void SaveAll()
        {
            Util.Log("Saving all worlds...");

            foreach (WorldSession w in GetWorlds())
            {
                try
                {
                    Util.Log($"Found cached world: {w.WorldName}, saving it...");
                    w.Save();
                }
                catch (Exception ex)
                {
                    Util.LogError($"Saving world '{w.WorldName}' failed: {ex.Message}");
                }
            }
        }

        public WorldSession GetByName(string name, bool forceGen = false)
        {
            if (string.IsNullOrEmpty(name))
                return null;

            string worldName = name.ToUpperInvariant();

            lock (sync)
            {
                foreach (WorldSession s in worlds)
                {
                    if (string.Equals(s.WorldName, name, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(s.WorldName.ToUpperInvariant(), worldName, StringComparison.Ordinal))
                        return s;
                }
            }

            if (!forceGen)
                return null;

            WorldSession created;

            try
            {
                created = new WorldSession(pServer, name); // load or generate.
            }
            catch (Exception ex)
            {
                Util.LogError($"Could not load/generate world '{name}': {ex.Message}");
                return null;
            }

            Add(created);

            return created;
        }

        public WorldSession GetByID(uint ID)
        {
            lock (sync)
            {
                foreach (WorldSession s in worlds)
                {
                    if (s.WorldID == ID)
                        return s;
                }
            }

            return null;
        }

        public void Remove(WorldSession world)
        {
            lock (sync)
            {
                worlds.Remove(world);
            }
        }

        public void Add(WorldSession world)
        {
            if (world == null)
                return;

            lock (sync)
            {
                foreach (WorldSession existing in worlds)
                {
                    if (string.Equals(existing.WorldName, world.WorldName, StringComparison.OrdinalIgnoreCase))
                        return; // already loaded
                }

                worlds.Add(world);
            }
        }

        public int Count
        {
            get
            {
                lock (sync)
                {
                    return worlds.Count;
                }
            }
        }
    }
}
