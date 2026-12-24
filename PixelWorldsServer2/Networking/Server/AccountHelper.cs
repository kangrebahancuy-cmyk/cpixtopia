using System;
using System.Globalization;
using Microsoft.Data.Sqlite;
using PixelWorldsServer2.Database;

namespace PixelWorldsServer2.Networking.Server
{
    /// <summary>
    /// Creates/looks up the player record that belongs to a Cognito (Kukouri) identity.
    ///
    /// Hardened for the migration:
    ///  * lookups are parameterized (the old implementation built SQL with string
    ///    concatenation, which broke on names containing quotes),
    ///  * a rotated Cognito token no longer creates a *second* account (and therefore no
    ///    duplicate player with an empty inventory): the existing row is reused and the token
    ///    is refreshed,
    ///  * account creation is serialized and retries on a colliding generated name,
    ///  * readers are always disposed.
    /// </summary>
    public class AccountHelper
    {
        private readonly PWServer pServer;
        private readonly object loginLock = new object();

        public AccountHelper(PWServer pServer)
        {
            this.pServer = pServer;
        }

        /// <summary>
        /// forceRegister: register the player when the identity is unknown. When false, null
        /// can be returned.
        /// </summary>
        public Player LoginPlayer(string cogID, string cogToken, string ip, bool forceRegister = true)
        {
            if (string.IsNullOrEmpty(cogID) || string.IsNullOrEmpty(cogToken))
            {
                Util.LogWarning("LoginPlayer was called without a Cognito id/token.");
                return null;
            }

            var sql = pServer.GetSQL();

            if (sql == null || !sql.IsOpen)
            {
                Util.LogError("LoginPlayer cannot run without an open database.");
                return null;
            }

            lock (loginLock)
            {
                Player player = FindByCognito(sql, cogID, cogToken);

                if (player != null)
                    return player;

                // Token rotation: the identity is known but the client sent a new token. Reuse
                // the existing account instead of creating an empty duplicate.
                player = FindByCognitoID(sql, cogID);

                if (player != null)
                {
                    Util.Log($"Cognito token of player {player.Data.UserID} was refreshed (no duplicate account created).");

                    SqliteCommand refresh = sql.Make("UPDATE players SET Token=@Token, IP=@IP WHERE ID=@ID");

                    if (refresh != null)
                    {
                        refresh.Parameters.AddWithValue("@Token", cogToken);
                        refresh.Parameters.AddWithValue("@IP", ip ?? "0.0.0.0");
                        refresh.Parameters.AddWithValue("@ID", (long)player.Data.UserID);
                        sql.PreparedQuery(refresh);
                    }

                    player.Data.Token = cogToken;

                    return player;
                }

                if (!forceRegister)
                    return null;

                return CreateAccount(cogID, cogToken, ip);
            }
        }

        /// <summary>
        /// Login without Amazon Cognito, exactly like the reference v103 server does it
        /// (example/Pixel-Worlds-Server-main): the token the client sends is either a known
        /// player token or the account is created and a fresh token is issued through the
        /// "LoginTokenUpdate" packet.
        /// </summary>
        public Player LoginByToken(string token, string ip, out string issuedToken)
        {
            issuedToken = null;

            var sql = pServer.GetSQL();

            if (sql == null || !sql.IsOpen)
            {
                Util.LogError("LoginByToken cannot run without an open database.");
                return null;
            }

            lock (loginLock)
            {
                if (!string.IsNullOrEmpty(token))
                {
                    Player existing = FindByToken(sql, token);

                    if (existing != null)
                        return existing;
                }

                string newToken = GenerateToken();
                Player created = CreateAccount(string.Empty, newToken, ip);

                if (created == null)
                    return null;

                issuedToken = newToken;

                return created;
            }
        }

        /// <summary>A 24 character token, the same length the v103 reference server uses (Mongo ObjectId).</summary>
        public static string GenerateToken()
        {
            return Guid.NewGuid().ToString("N").Substring(0, 24);
        }

        private Player FindByToken(SQLiteManager sql, string token)
        {
            SqliteCommand cmd = sql.Make("SELECT * FROM players WHERE Token=@Token LIMIT 1");

            if (cmd == null)
                return null;

            cmd.Parameters.AddWithValue("@Token", token);

            using (SqliteDataReader reader = sql.PreparedFetchQuery(cmd))
            {
                if (reader != null && reader.Read())
                {
                    Player player = new Player(reader);
                    player.SetServer(pServer);
                    return player;
                }
            }

            return null;
        }

        private Player FindByCognito(SQLiteManager sql, string cogID, string cogToken)
        {
            SqliteCommand cmd = sql.Make("SELECT * FROM players WHERE CognitoID=@CognitoID AND Token=@Token LIMIT 1");

            if (cmd == null)
                return null;

            cmd.Parameters.AddWithValue("@CognitoID", cogID);
            cmd.Parameters.AddWithValue("@Token", cogToken);

            using (SqliteDataReader reader = sql.PreparedFetchQuery(cmd))
            {
                if (reader != null && reader.Read())
                {
                    Player player = new Player(reader);
                    player.SetServer(pServer);
                    return player;
                }
            }

            return null;
        }

        private Player FindByCognitoID(SQLiteManager sql, string cogID)
        {
            SqliteCommand cmd = sql.Make("SELECT * FROM players WHERE CognitoID=@CognitoID ORDER BY ID LIMIT 1");

            if (cmd == null)
                return null;

            cmd.Parameters.AddWithValue("@CognitoID", cogID);

            using (SqliteDataReader reader = sql.PreparedFetchQuery(cmd))
            {
                if (reader != null && reader.Read())
                {
                    Player player = new Player(reader);
                    player.SetServer(pServer);
                    return player;
                }
            }

            return null;
        }

        public Player CreateAccount(string cogID, string cogToken, string ip = "0.0.0.0")
        {
            var sql = pServer.GetSQL();

            if (sql == null || !sql.IsOpen)
            {
                Util.LogError("CreateAccount cannot run without an open database.");
                return null;
            }

            string name = GenerateUniqueName(sql);

            SqliteCommand cmd = sql.Make("INSERT INTO players (Name, CognitoID, Token, IP) VALUES (@Name, @CognitoID, @Token, @IP)");

            if (cmd == null)
                return null;

            cmd.Parameters.AddWithValue("@Name", name);
            cmd.Parameters.AddWithValue("@CognitoID", cogID);
            cmd.Parameters.AddWithValue("@Token", cogToken);
            cmd.Parameters.AddWithValue("@IP", ip ?? "0.0.0.0");

            if (sql.PreparedQuery(cmd) <= 0)
            {
                Util.LogError("Could not create a new player row.");
                return null;
            }

            long newID = sql.GetLastInsertID();

            Player p = new Player();
            p.SetServer(pServer);
            p.Data.player = p;
            p.Data.UserID = (uint)newID;
            p.Data.CognitoID = cogID;
            p.Data.Token = cogToken;
            p.Data.Name = name;
            p.Data.LastIP = ip ?? "0.0.0.0";
            p.pSettings = new PlayerSettings();
            p.Data.Inventory = new PlayerInventory();

            Util.Log($"Created a new account '{name}' (ID {newID}).");

            return p;
        }

        /// <summary>Generates a "Subject_XXXXXXXX" name that is not used yet.</summary>
        private static string GenerateUniqueName(SQLiteManager sql)
        {
            for (int attempt = 0; attempt < 25; attempt++)
            {
                string candidate = "Subject_" + Util.RandomString(8);

                SqliteCommand cmd = sql.Make("SELECT ID FROM players WHERE Name=@Name COLLATE NOCASE LIMIT 1");

                if (cmd == null)
                    return candidate;

                cmd.Parameters.AddWithValue("@Name", candidate);

                object existing = sql.Scalar(cmd);

                if (existing == null || existing == DBNull.Value)
                    return candidate;
            }

            // Extremely unlikely fallback that is guaranteed to be unique.
            return "Subject_" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
        }
    }
}
