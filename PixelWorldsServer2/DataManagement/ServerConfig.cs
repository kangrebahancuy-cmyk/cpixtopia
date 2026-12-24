using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace PixelWorldsServer2.DataManagement
{
    /// <summary>
    /// Runtime configuration of the server, loaded from config.txt.
    ///
    /// The original server read config.txt through <see cref="Util.TextScanner"/> with the
    /// '|' separator. Old configuration files must keep working, therefore both separators
    /// ('|' as used by the original loader and '=' as written by <see cref="ConfigManager"/>)
    /// are accepted. Unknown keys are reported instead of silently ignored, missing keys
    /// fall back to the defaults used by the reference v103 server (port 10001, protocol version 103).
    /// </summary>
    public sealed class ServerConfig
    {
        public const int DefaultPort = 10001;

        /// <summary>Protocol/game version announced in the "VChk" answer.</summary>
        public const int DefaultProtocolVersion = 103;

        public int Port = DefaultPort;
        public int GameVersion = DefaultProtocolVersion;
        public bool EnableBetaMessage = false;
        public bool EnableDiscordBot = false;
        public string DiscordToken = string.Empty;
        public int AutoSaveIntervalSeconds = 60;
        public int MaxQueuedEventsPerPlayer = 256;

        /// <summary>
        /// Minimum time between two "p" keep-alive packets for the same client. 0 disables the
        /// server ping completely. The original server only pinged while it was already writing,
        /// so a silent client was never flooded with one ping per tick.
        /// </summary>
        public int PingIntervalMs = DefaultPingIntervalMs;

        /// <summary>Diagnostic switch (--login-replay): answer GPd with the captured reply in player.dat.</summary>
        public bool ReplayLogonReply = false;

        /// <summary>
        /// --pd-full: send the complete database backed player data document (inventory, coins,
        /// gems, slots, tutorial/FTUE fields, ...). Off by default: the client of this build only
        /// leaves its logon screen when it receives the plain captured document, so the default
        /// reply is "capture" mode - the captured pD forwarded unchanged, with U/UN/rUN filled in
        /// from our account.
        /// </summary>
        public bool FullPlayerData = false;

        public const int DefaultPingIntervalMs = 1000;
        public int MaxPlayers = 200;

        public string SourcePath = "config.txt";

        public string Describe()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"\tPort: {Port}");
            sb.AppendLine($"\tGame version (VChk): {GameVersion}");
            sb.AppendLine($"\tMax players: {MaxPlayers}");
            sb.AppendLine($"\tAutosave interval: {AutoSaveIntervalSeconds}s");
            sb.AppendLine($"\tPing interval: {(PingIntervalMs > 0 ? PingIntervalMs + "ms" : "disabled")}");
            sb.AppendLine($"\tPlayer data: {(FullPlayerData ? "full (database backed)" : "capture (minimal, client compatible)")}");
            sb.AppendLine($"\tBeta message: {EnableBetaMessage}");
            sb.AppendLine($"\tDiscord bot: {EnableDiscordBot}");
            return sb.ToString();
        }

        /// <summary>
        /// Loads config.txt. When the file does not exist a default configuration file is
        /// created so that the historical "first run" behaviour is preserved.
        /// </summary>
        public static ServerConfig LoadOrCreate(string path)
        {
            ServerConfig cfg = new ServerConfig();
            cfg.SourcePath = path;

            if (!File.Exists(path))
            {
                Util.Log($"NOTE: '{path}' was not present, creating a default configuration file.");
                try
                {
                    File.WriteAllText(path, CreateDefaultFileText());
                }
                catch (Exception ex)
                {
                    Util.LogError($"Could not create '{path}': {ex.Message}");
                }

                return cfg;
            }

            string[] lines;

            try
            {
                lines = File.ReadAllLines(path);
            }
            catch (Exception ex)
            {
                Util.LogError($"Could not read '{path}': {ex.Message}. Using defaults.");
                return cfg;
            }

            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();

                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";"))
                    continue;

                int separator = line.IndexOf('|');

                if (separator < 0)
                    separator = line.IndexOf('=');

                if (separator <= 0)
                {
                    Util.LogWarning($"Ignoring malformed config line: '{rawLine}'");
                    continue;
                }

                string key = line.Substring(0, separator).Trim().ToLowerInvariant();
                string value = line.Substring(separator + 1).Trim();

                // Allow trailing comments written as "port|10001 # comment".
                int comment = value.IndexOf('#');

                if (comment >= 0)
                    value = value.Substring(0, comment).Trim();

                if (value.Length >= 2 && value.StartsWith("\"") && value.EndsWith("\""))
                    value = value.Substring(1, value.Length - 2);

                try
                {
                    switch (key)
                    {
                        case "port":
                            cfg.Port = ParseInt(value, cfg.Port, key);
                            break;

                        case "gameversion":
                        case "protocol_version":
                            cfg.GameVersion = ParseInt(value, cfg.GameVersion, key);
                            break;

                        case "enable_beta_message":
                        case "beta_message":
                            cfg.EnableBetaMessage = ParseBool(value, cfg.EnableBetaMessage, key);
                            break;

                        case "enable_discord_bot":
                        case "discord_enabled":
                            cfg.EnableDiscordBot = ParseBool(value, cfg.EnableDiscordBot, key);
                            break;

                        case "discord_token":
                        case "token":
                            cfg.DiscordToken = value;
                            break;

                        case "autosave_seconds":
                        case "autosave_interval":
                            cfg.AutoSaveIntervalSeconds = ParseInt(value, cfg.AutoSaveIntervalSeconds, key);
                            break;

                        case "max_queued_events":
                            cfg.MaxQueuedEventsPerPlayer = ParseInt(value, cfg.MaxQueuedEventsPerPlayer, key);
                            break;

                        case "maxplayers":
                        case "max_players":
                            cfg.MaxPlayers = ParseInt(value, cfg.MaxPlayers, key);
                            break;

                        default:
                            Util.LogWarning($"Unknown config key '{key}' in '{path}' (ignored).");
                            break;
                    }
                }
                catch (FormatException ex)
                {
                    Util.LogWarning(ex.Message + $" (default is kept for '{key}').");
                }
            }

            if (cfg.Port <= 0 || cfg.Port > 65535)
            {
                Util.LogWarning($"Configured port {cfg.Port} is out of range, falling back to {DefaultPort}.");
                cfg.Port = DefaultPort;
            }

            if (cfg.AutoSaveIntervalSeconds < 5)
                cfg.AutoSaveIntervalSeconds = 5;

            if (cfg.MaxQueuedEventsPerPlayer < 16)
                cfg.MaxQueuedEventsPerPlayer = 16;

            return cfg;
        }

        public static string CreateDefaultFileText()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# Pixel Worlds Server 2 - configuration");
            sb.AppendLine("# Lines are 'key<separator>value'. Both '|' and '=' are accepted.");
            sb.AppendLine("#");
            sb.AppendLine("# Port the game client connects to (default 10001).");
            sb.AppendLine("port|10001");
            sb.AppendLine("# Protocol version answered to the client 'VChk' packet (v103 client expects 103).");
            sb.AppendLine("gameversion|103");
            sb.AppendLine("# Maximum amount of simultaneously logged in players.");
            sb.AppendLine("maxplayers|200");
            sb.AppendLine("# Interval (seconds) used to flush players/worlds to disk.");
            sb.AppendLine("autosave_seconds|60");
            sb.AppendLine("# Optional embedded Discord bot (disabled by default).");
            sb.AppendLine("enable_discord_bot|false");
            sb.AppendLine("discord_token|");
            sb.AppendLine("enable_beta_message|false");
            return sb.ToString();
        }

        private static int ParseInt(string value, int fallback, string key)
        {
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                return parsed;

            throw new FormatException($"Invalid integer '{value}' for config key '{key}'");
        }

        private static bool ParseBool(string value, bool fallback, string key)
        {
            if (bool.TryParse(value, out bool parsed))
                return parsed;

            if (value == "1")
                return true;

            if (value == "0")
                return false;

            throw new FormatException($"Invalid boolean '{value}' for config key '{key}'");
        }

        public static IEnumerable<string> Validate(ServerConfig cfg)
        {
            if (cfg == null)
                yield return "Configuration is null.";

            if (cfg != null && (cfg.Port < 1 || cfg.Port > 65535))
                yield return $"Port {cfg.Port} is out of range (1-65535).";
        }
    }
}
