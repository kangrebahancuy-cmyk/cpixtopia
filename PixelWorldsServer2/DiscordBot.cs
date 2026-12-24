using System;
using System.Threading.Tasks;
using Discord;
using Discord.Net;
using Discord.WebSocket;

namespace PixelWorldsServer2
{
    /// <summary>
    /// Optional embedded Discord bot.
    ///
    /// The bot used to be started unconditionally with a placeholder token, which threw an
    /// unobserved exception on every Release start. It is now opt-in
    /// (enable_discord_bot|true + discord_token|... in config.txt), every failure is logged
    /// and the game server keeps running without it.
    /// </summary>
    public class DiscordBot
    {
        private static readonly DiscordSocketClient _client = new DiscordSocketClient();
        private static string token = string.Empty;
        private static bool connected = false;

        public static bool hasInit = false;

        public static bool IsEnabled => hasInit && connected;

        public static void Init(string botToken)
        {
            if (string.IsNullOrWhiteSpace(botToken))
            {
                Util.LogWarning("Discord bot is enabled in the config but no token was configured - skipping it.");
                return;
            }

            token = botToken;
            hasInit = true;

            _client.Connected += OnConnected;
            _client.Log += OnLog;

            _ = StartAsync();
        }

        private static async Task StartAsync()
        {
            try
            {
                await _client.LoginAsync(TokenType.Bot, token).ConfigureAwait(false);
                await _client.StartAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                connected = false;
                Util.LogError("Discord bot could not be started (the game server keeps running): " + ex.Message);
            }
        }

        private static Task OnConnected()
        {
            connected = true;
            Util.Log("Discord bot connected successfully!");
            return Task.CompletedTask;
        }

        private static Task OnLog(LogMessage msg)
        {
            if (msg.Severity == LogSeverity.Error || msg.Severity == LogSeverity.Critical)
                Util.LogWarning("[discord] " + msg.Message);

            return Task.CompletedTask;
        }

        public static async Task UpdateStatus(string status)
        {
            if (!IsEnabled || string.IsNullOrEmpty(status))
                return;

            try
            {
                await _client.SetGameAsync(status).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // never let a status update break the game loop
            }
        }

        public static async Task ShutdownAsync()
        {
            if (!hasInit)
                return;

            try
            {
                await _client.StopAsync().ConfigureAwait(false);
                await _client.LogoutAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }
}
