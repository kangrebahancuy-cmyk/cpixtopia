using System;
using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace PixelWorldsServer2.Database
{
    /// <summary>
    /// SQLite access layer.
    ///
    /// The database file, its schema and the stored binary layouts are unchanged
    /// (players table: ID, Name, CognitoID, Token, IP, Country, Gems, ByteCoins, Settings,
    /// Inventory, Pass, OPStatus, BSON). Only the ADO.NET provider was migrated from
    /// System.Data.SQLite to Microsoft.Data.Sqlite, because System.Data.SQLite ships
    /// Windows-only native binaries and is not supported on .NET 10 / Linux.
    ///
    /// Every statement is executed on a single connection which is guarded by a lock; the
    /// server always calls into this class while holding <see cref="Networking.Server.PWServer.locker"/>,
    /// so a reader can never be invalidated by another thread.
    /// </summary>
    public class SQLiteManager : IDisposable
    {
        private SqliteConnection sqliteConn = null;
        private readonly object sync = new object();
        private string databasePath = "pixelworlds.db";

        public string DatabasePath => databasePath;

        public SqliteConnection GetConnection() => sqliteConn;

        public bool IsOpen
        {
            get
            {
                SqliteConnection conn = sqliteConn;
                return conn != null && conn.State == ConnectionState.Open;
            }
        }

        public bool Connect()
        {
            lock (sync)
            {
                if (IsOpen)
                    return true;

                try
                {
                    SqliteConnectionStringBuilder builder = new SqliteConnectionStringBuilder();
                    builder.DataSource = databasePath;
                    builder.Mode = SqliteOpenMode.ReadWriteCreate;
                    builder.Cache = SqliteCacheMode.Shared;
                    builder.Pooling = false; // one long lived connection is used on purpose

                    sqliteConn = new SqliteConnection(builder.ToString());
                    sqliteConn.Open();

                    // Durability + concurrency settings. WAL keeps readers/writers from
                    // blocking each other while busy_timeout avoids "database is locked"
                    // exceptions during autosaves.
                    ExecutePragma("PRAGMA journal_mode=WAL;");
                    ExecutePragma("PRAGMA synchronous=FULL;");
                    ExecutePragma("PRAGMA busy_timeout=5000;");
                    ExecutePragma("PRAGMA foreign_keys=ON;");
                }
                catch (Exception ex)
                {
                    Util.LogError("EXCEPTION upon SQLiteManager.Connect: " + ex.Message);
                    return false;
                }

                return true;
            }
        }

        private void ExecutePragma(string pragma)
        {
            try
            {
                using (SqliteCommand cmd = sqliteConn.CreateCommand())
                {
                    cmd.CommandText = pragma;
                    cmd.ExecuteNonQuery();
                }
            }
            catch (Exception ex)
            {
                Util.LogWarning($"PRAGMA failed ({pragma}): {ex.Message}");
            }
        }

        public long GetLastInsertID()
        {
            lock (sync)
            {
                if (!IsOpen)
                    return 0;

                try
                {
                    using (SqliteCommand cmd = sqliteConn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT last_insert_rowid();";
                        object result = cmd.ExecuteScalar();

                        if (result == null || result == DBNull.Value)
                            return 0;

                        return Convert.ToInt64(result, CultureInfo.InvariantCulture);
                    }
                }
                catch (Exception ex)
                {
                    Util.LogError("EXCEPTION during GetLastInsertID: " + ex.Message);
                    return 0;
                }
            }
        }

        public SqliteCommand Make(string q)
        {
            lock (sync)
            {
                if (sqliteConn == null)
                    return null;

                if (sqliteConn.State != ConnectionState.Open)
                {
                    if (!Connect())
                        return null;
                }

                if (sqliteConn.State != ConnectionState.Open)
                    return null;

                SqliteCommand sqliteCmd = sqliteConn.CreateCommand();
                sqliteCmd.CommandText = q;
                sqliteCmd.CommandTimeout = 30;
                return sqliteCmd;
            }
        }

        /// <summary>Creates a command that participates in <paramref name="transaction"/>.</summary>
        public SqliteCommand Make(string q, SqliteTransaction transaction)
        {
            SqliteCommand cmd = Make(q);

            if (cmd != null && transaction != null)
                cmd.Transaction = transaction;

            return cmd;
        }

        public int PreparedQuery(SqliteCommand cmd)
        {
            if (cmd == null)
                return -1;

            lock (sync)
            {
                try
                {
                    cmd.Prepare();
                    return cmd.ExecuteNonQuery();
                }
                catch (Exception ex)
                {
                    Util.LogError("EXCEPTION during SQLiteManager.PreparedQuery: " + ex.Message);
                    return -1;
                }
            }
        }

        public SqliteDataReader PreparedFetchQuery(SqliteCommand cmd)
        {
            if (cmd == null)
                return null;

            lock (sync)
            {
                try
                {
                    cmd.Prepare();
                    return cmd.ExecuteReader();
                }
                catch (Exception ex)
                {
                    Util.LogError("EXCEPTION during SQLiteManager.PreparedFetchQuery: " + ex.Message);
                }
            }

            return null;
        }

        public int Query(string q)
        {
            lock (sync)
            {
                if (!IsOpen && !Connect())
                    return -1;

                try
                {
                    using (SqliteCommand cmd = sqliteConn.CreateCommand())
                    {
                        cmd.CommandText = q;
                        cmd.CommandTimeout = 30;
                        return cmd.ExecuteNonQuery();
                    }
                }
                catch (Exception ex)
                {
                    Util.LogError("EXCEPTION during SQLiteManager.Query: " + ex.Message);
                }
            }

            return -1;
        }

        public SqliteDataReader FetchQuery(string q)
        {
            lock (sync)
            {
                if (!IsOpen && !Connect())
                    return null;

                try
                {
                    SqliteCommand cmd = sqliteConn.CreateCommand();
                    cmd.CommandText = q;
                    cmd.CommandTimeout = 30;
                    return cmd.ExecuteReader();
                }
                catch (Exception ex)
                {
                    Util.LogError("EXCEPTION during SQLiteManager.FetchQuery: " + ex.Message);
                }
            }

            return null;
        }

        /// <summary>Runs a parameterized command and returns the first column of the first row.</summary>
        public object Scalar(SqliteCommand cmd)
        {
            if (cmd == null)
                return null;

            lock (sync)
            {
                try
                {
                    cmd.Prepare();
                    return cmd.ExecuteScalar();
                }
                catch (Exception ex)
                {
                    Util.LogError("EXCEPTION during SQLiteManager.Scalar: " + ex.Message);
                    return null;
                }
            }
        }

        /// <summary>
        /// Executes <paramref name="work"/> inside a transaction. Either everything is
        /// committed or (on exception) everything is rolled back - used by /login so an
        /// account merge can never delete a row without linking the new one.
        /// </summary>
        public bool RunInTransaction(Func<SqliteTransaction, bool> work, out string error)
        {
            error = string.Empty;

            if (work == null)
            {
                error = "No work supplied.";
                return false;
            }

            lock (sync)
            {
                if (!IsOpen && !Connect())
                {
                    error = "Database is not open.";
                    return false;
                }

                try
                {
                    using (SqliteTransaction transaction = sqliteConn.BeginTransaction())
                    {
                        bool success = work(transaction);

                        if (success)
                        {
                            transaction.Commit();
                            return true;
                        }

                        transaction.Rollback();
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    Util.LogError("Transaction failed and was rolled back: " + ex.Message);
                    return false;
                }
            }
        }

        /// <summary>Creates the players table exactly as older versions did (idempotent).</summary>
        public bool EnsureSchema(out string error)
        {
            error = string.Empty;

            const string createPlayers =
                "CREATE TABLE IF NOT EXISTS players (ID INTEGER PRIMARY KEY NOT NULL, " +
                "Name varchar(24) NOT NULL DEFAULT '', " +
                "CognitoID varchar(64) DEFAULT NULL, " +
                "Token varchar(64) DEFAULT NULL, " +
                "IP char(20) NOT NULL DEFAULT '0.0.0.0'," +
                "Country char(3) NOT NULL DEFAULT '00'," +
                "Gems int NOT NULL DEFAULT '0'," +
                "ByteCoins int NOT NULL DEFAULT '0'," +
                "Settings int NOT NULL DEFAULT '0'," +
                "Inventory varbinary(6144) DEFAULT NULL," +
                "Pass varchar(32) NOT NULL DEFAULT ''," +
                "OPStatus int NOT NULL DEFAULT '0'," +
                "BSON MEDIUMBLOB DEFAULT NULL)";

            if (Query(createPlayers) < 0)
            {
                error = "Could not create the players table.";
                return false;
            }

            // Indexes are additive and do not change any stored data; they only keep
            // login/lookup queries fast on big player databases.
            Query("CREATE INDEX IF NOT EXISTS idx_players_name ON players (Name)");
            Query("CREATE INDEX IF NOT EXISTS idx_players_cognito ON players (CognitoID)");

            return true;
        }

        /// <summary>Flushes the WAL into the main database file (called on shutdown).</summary>
        public void Checkpoint()
        {
            lock (sync)
            {
                if (!IsOpen)
                    return;

                try
                {
                    using (SqliteCommand cmd = sqliteConn.CreateCommand())
                    {
                        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                        cmd.ExecuteNonQuery();
                    }
                }
                catch (Exception ex)
                {
                    Util.LogWarning("WAL checkpoint failed: " + ex.Message);
                }
            }
        }

        public void Close()
        {
            lock (sync)
            {
                if (sqliteConn == null)
                    return;

                try
                {
                    if (sqliteConn.State == ConnectionState.Open)
                    {
                        CheckpointOpenedConnection();

                        using (SqliteCommand cmd = sqliteConn.CreateCommand())
                        {
                            cmd.CommandText = "PRAGMA optimize;";
                            cmd.ExecuteNonQuery();
                        }
                    }

                    sqliteConn.Close();
                }
                catch (Exception ex)
                {
                    Util.LogWarning("Closing the SQLite connection failed: " + ex.Message);
                }
                finally
                {
                    try
                    {
                        sqliteConn.Dispose();
                    }
                    catch (Exception)
                    {
                    }

                    sqliteConn = null;
                }
            }
        }

        private void CheckpointOpenedConnection()
        {
            try
            {
                using (SqliteCommand cmd = sqliteConn.CreateCommand())
                {
                    cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    cmd.ExecuteNonQuery();
                }
            }
            catch (Exception)
            {
            }
        }

        public void Dispose() => Close();

        public static bool HasIllegalChar(string q)
        {
            if (string.IsNullOrEmpty(q))
                return true;

            return !Regex.IsMatch(q, @"^[a-zA-Z0-9]+$");
        }
    }
}
