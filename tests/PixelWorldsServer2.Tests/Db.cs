using System;
using Microsoft.Data.Sqlite;
using PixelWorldsServer2.Networking.Server;

namespace PixelWorldsServer2.Tests
{
    /// <summary>Small helper to verify what really landed in the SQLite database.</summary>
    internal static class Db
    {
        public static object Scalar(PWServer server, string query, params (string name, object value)[] parameters)
        {
            var sql = server.GetSQL();
            SqliteCommand cmd = sql.Make(query);

            if (cmd == null)
                return null;

            if (parameters != null)
            {
                foreach ((string name, object value) in parameters)
                    cmd.Parameters.AddWithValue(name, value);
            }

            return sql.Scalar(cmd);
        }

        public static long Long(PWServer server, string query, params (string name, object value)[] parameters)
        {
            object value = Scalar(server, query, parameters);

            if (value == null || value == DBNull.Value)
                return -1;

            return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
        }

        public static string Text(PWServer server, string query, params (string name, object value)[] parameters)
        {
            object value = Scalar(server, query, parameters);

            if (value == null || value == DBNull.Value)
                return null;

            return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
        }

        public static byte[] Blob(PWServer server, string query, params (string name, object value)[] parameters)
        {
            object value = Scalar(server, query, parameters);

            if (value is byte[] bytes)
                return bytes;

            return null;
        }
    }
}
