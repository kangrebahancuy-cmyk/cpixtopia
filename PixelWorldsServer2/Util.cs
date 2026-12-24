using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Kernys.Bson;
using PixelWorldsServer2.DataManagement;
using SevenZip;

namespace PixelWorldsServer2
{
    public static class RandomExtensions
    {
        public static double NextDouble(
            this Random random,
            double minValue,
            double maxValue)
        {
            return random.NextDouble() * (maxValue - minValue) + minValue;
        }
    }

    /// <summary>
    /// Logging, console and misc helpers.
    ///
    /// Hardened during the .NET 10 migration:
    ///  * the logger never touches the console cursor/buffer size (that crashed as soon as
    ///    stdout was redirected, e.g. when running as a service or in a container),
    ///  * log.txt is written through a single long lived writer instead of opening and
    ///    closing the file for every single line,
    ///  * the logger thread is a background thread, so shutdown can never hang on it,
    ///  * console input is no longer read inside the logger loop (that is what the original
    ///    implementation did with Console.KeyAvailable + Console.ReadLine, which blocked the
    ///    logger and made the admin console unusable).
    /// </summary>
    public class Util
    {
        public static Networking.Server.PWServer staticServer = null;

        private const string LogFilePath = "log.txt";

        private static readonly ConcurrentQueue<string> logQueue = new ConcurrentQueue<string>();
        private static readonly object logFileLock = new object();
        private static StreamWriter logWriter = null;
        private static Thread loggerThread = null;
        private static volatile bool runningLogger = false;

        public static void Log(string text)
        {
            logQueue.Enqueue($"[SERVER at {DateTime.Now.ToString("MM/dd/yyyy HH:mm:ss", CultureInfo.InvariantCulture)}]: {text}");
        }

        public static void LogWarning(string text) => Log("[WARN] " + text);

        public static void LogError(string text) => Log("[ERROR] " + text);

        /// <summary>
        /// Packet tracing (command line: <c>--trace</c>). Off by default because it makes the
        /// log grow quickly; enable it when a real client misbehaves so the last packets that
        /// arrived can be inspected.
        /// </summary>
        public static volatile bool Verbose = false;

        /// <summary>Writes a line only when tracing is enabled (<c>--trace</c>).</summary>
        public static void Trace(string text)
        {
            if (!Verbose)
                return;

            Log("[TRACE] " + text);
        }

        /// <summary>Short hex dump used by the packet trace (never throws).</summary>
        public static string HexDump(byte[] data, int maxBytes)
        {
            if (data == null || data.Length == 0)
                return string.Empty;

            int count = data.Length < maxBytes ? data.Length : maxBytes;

            System.Text.StringBuilder builder = new System.Text.StringBuilder(count * 3);

            for (int i = 0; i < count; i++)
            {
                if (i > 0)
                    builder.Append(' ');

                builder.Append(data[i].ToString("X2", CultureInfo.InvariantCulture));
            }

            if (data.Length > count)
                builder.Append($" ... (+{data.Length - count} bytes)");

            return builder.ToString();
        }

        /// <summary>Starts the asynchronous logger thread (idempotent).</summary>
        public static void StartLogger(Networking.Server.PWServer pServer)
        {
            staticServer = pServer;
            StartLogger();
        }

        /// <summary>Starts the asynchronous logger thread (idempotent).</summary>
        public static void StartLogger()
        {
            if (loggerThread != null)
                return;

            runningLogger = true;
            loggerThread = new Thread(LoggerLoop)
            {
                IsBackground = true,
                Name = "PWPS-Logger"
            };
            loggerThread.Start();
        }

        public static void StopLogger()
        {
            runningLogger = false;

            Thread thread = loggerThread;
            loggerThread = null;

            if (thread != null && thread.IsAlive)
                thread.Join(2000);

            // Flush whatever is left in the queue before closing the file handle.
            DrainLogQueue();

            lock (logFileLock)
            {
                if (logWriter != null)
                {
                    try
                    {
                        logWriter.Flush();
                        logWriter.Dispose();
                    }
                    catch (Exception)
                    {
                        // nothing sensible to do while shutting down
                    }

                    logWriter = null;
                }
            }
        }

        private static void LoggerLoop()
        {
            while (runningLogger)
            {
                DrainLogQueue();
                Thread.Sleep(25);
            }

            DrainLogQueue();
        }

        private static void DrainLogQueue()
        {
            if (logQueue.IsEmpty)
                return;

            StringBuilder sb = new StringBuilder();

            while (logQueue.TryDequeue(out string line))
                sb.AppendLine(line);

            if (sb.Length == 0)
                return;

            string text = sb.ToString();

            try
            {
                Console.Write(text);
                Console.Out.Flush();
            }
            catch (Exception)
            {
                // Console may be closed/redirected to a broken pipe - never let logging crash.
            }

            lock (logFileLock)
            {
                try
                {
                    if (logWriter == null)
                    {
                        FileStream fs = new FileStream(LogFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                        logWriter = new StreamWriter(fs, Encoding.UTF8) { AutoFlush = true };
                    }

                    logWriter.Write(text);
                    logWriter.Flush();
                }
                catch (Exception)
                {
                    // Disk full / read-only directory: logging must not take the server down.
                }
            }
        }

        public static bool IsFileReady(string filename)
        {
            // If the file can be opened for exclusive access it means that the file
            // is no longer locked by another process.
            try
            {
                using (FileStream inputStream = File.Open(filename, FileMode.Open, FileAccess.Read, FileShare.None))
                    return inputStream.Length > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static Random rand = new Random();

        public static BSONObject CreateChatMessage(string nickname, string userID, string channel, int channelIndex, string message)
        {
            BSONObject bObj = new BSONObject();
            bObj[MsgLabels.ChatMessage.Nickname] = nickname;
            bObj[MsgLabels.ChatMessage.UserID] = userID;
            bObj[MsgLabels.ChatMessage.Channel] = channel;
            bObj["channelIndex"] = channelIndex;
            bObj[MsgLabels.ChatMessage.Message] = message;
            bObj[MsgLabels.ChatMessage.ChatTime] = DateTime.UtcNow;
            return bObj;
        }

        public static string RandomString(int length)
        {
            const string allowedChars = "ABCDEFGHJKLMNOPQRSTUVWXYZ0123456789";

            char[] letters = new char[length];
            for (int i = 0; i < length; i++)
            {
                letters[i] = allowedChars[rand.Next(allowedChars.Length)];
            }
            return new string(letters);
        }

        public static void LogBinary(byte[] bin)
        {
            if (bin == null)
            {
                Log("(null binary)");
                return;
            }

            StringBuilder sb = new StringBuilder(bin.Length * 2);

            foreach (byte b in bin)
                sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));

            Log(sb.ToString());
        }

        /// <summary>Kukouri/game time used by the client (ticks since 0001-01-01 UTC).</summary>
        public static long GetKukouriTime()
        {
            return (DateTime.UtcNow - default(TimeSpan)).Ticks;
        }

        public static long GetMs()
        {
            return DateTimeOffset.Now.ToUnixTimeMilliseconds();
        }

        public static long GetSec()
        {
            return DateTimeOffset.Now.ToUnixTimeSeconds();
        }

        public class TextScanner
        {
            private readonly List<string[]> table = new List<string[]>();

            public TextScanner(string str, char separator = '|')
            {
                if (str == null)
                    return;

                string[] lines = str.Split('\n');

                foreach (string line in lines)
                {
                    string[] rows = line.TrimEnd('\r').Split(separator);
                    table.Add(rows);
                }
            }

            public string[] GetRows(int column = 0)
            {
                return column < table.Count ? table[column] : null;
            }

            public string Get(int row = 0, int column = 0)
            {
                string[] rows = GetRows(column);

                if (rows == null)
                    return string.Empty;

                return rows.Length > row ? rows[row] : string.Empty;
            }

            public string[] Get(string key, int offset = 0)
            {
                int cur = 0;
                foreach (string[] arr in table)
                {
                    if (arr.Length < 1)
                        continue;

                    if (arr[0].Trim() == key && offset == cur)
                    {
                        return arr.Skip(1).ToArray();
                    }
                    else if (arr[0].Trim() == key)
                    {
                        cur++;
                    }
                }

                return null;
            }

            /// <summary>Returns true when the key exists and could be converted to T.</summary>
            public bool TryGetValueFromKey<T>(string key, out T value, int offset = 0)
            {
                value = default(T);

                string[] v = Get(key, offset);

                if (v == null || v.Length == 0)
                    return false;

                try
                {
                    switch (Type.GetTypeCode(typeof(T)))
                    {
                        case TypeCode.Double:
                            value = (T)(object)double.Parse(v[0].Trim(), CultureInfo.InvariantCulture);
                            return true;

                        case TypeCode.Int32:
                            value = (T)(object)int.Parse(v[0].Trim(), CultureInfo.InvariantCulture);
                            return true;

                        case TypeCode.Int64:
                            value = (T)(object)long.Parse(v[0].Trim(), CultureInfo.InvariantCulture);
                            return true;

                        case TypeCode.Boolean:
                            value = (T)(object)bool.Parse(v[0].Trim());
                            return true;

                        case TypeCode.String:
                            value = (T)(object)v[0].Trim();
                            return true;

                        default:
                            return false;
                    }
                }
                catch (Exception)
                {
                    return false;
                }
            }

            // Kept for backwards compatibility: throws when the key is missing.
            public T GetValueFromKey<T>(string key, int offset = 0)
            {
                if (TryGetValueFromKey(key, out T value, offset))
                    return value;

                throw new Exception($"Non existing key or bad offset (key: '{key}').");
            }
        }

        public static void LogBSONInDepth(BSONObject bObj, bool appendToFile = false)
        {
            if (bObj == null)
                return;

            string data = "====================\n";
            foreach (string key in bObj.Keys)
            {
                BSONValue bVal = bObj[key];

                switch (bVal.valueType)
                {
                    case BSONValue.ValueType.String:
                        data += "\t[BSON] >> KEY: " + key + " VALUE: " + bVal.stringValue + "\n";
                        break;

                    case BSONValue.ValueType.Object:
                        {
                            if (bVal is BSONObject)
                            {
                                data += "\t[BSON] >> KEY: " + key + " VALUE: (is bsonobject)\n";
                                LogBSONInDepth(bVal as BSONObject, true);
                            }
                            else
                            {
                                data += "\t[BSON] >> KEY: " + key + " VALUE: (is object)\n";
                            }
                            break;
                        }

                    case BSONValue.ValueType.Array:
                        data += "\t[BSON] >> KEY: " + key + " VALUE: (is array)\n";
                        break;

                    case BSONValue.ValueType.Int32:
                        data += "\t[BSON] >> KEY: " + key + " VALUE: " + bVal.int32Value.ToString(CultureInfo.InvariantCulture) + "\n";
                        break;

                    case BSONValue.ValueType.Int64:
                        data += "\t[BSON] >> KEY: " + key + " VALUE: " + bVal.int64Value.ToString(CultureInfo.InvariantCulture) + "\n";
                        break;

                    case BSONValue.ValueType.Double:
                        data += "\t[BSON] >> KEY: " + key + " VALUE: " + bVal.doubleValue.ToString(CultureInfo.InvariantCulture) + "\n";
                        break;

                    case BSONValue.ValueType.Boolean:
                        data += "\t[BSON] >> KEY: " + key + " VALUE: " + bVal.boolValue.ToString() + "\n";
                        break;

                    default:
                        data += "\t[BSON] >> KEY: " + key + " VALUE TYPE: " + bVal.valueType.ToString() + "\n";
                        break;
                }
            }
            data += "====================\n";
            Log(data);

            if (appendToFile)
            {
                try
                {
                    File.AppendAllText("bsonlogs.txt", data);
                }
                catch (Exception)
                {
                    // debugging helper only
                }
            }
        }

        public class LZMAHelper
        {
            public static void CompressFileLZMA(string inFile, string outFile)
            {
                SevenZip.Compression.LZMA.Encoder coder = new SevenZip.Compression.LZMA.Encoder();

                using (FileStream input = new FileStream(inFile, FileMode.Open, FileAccess.Read))
                using (FileStream output = new FileStream(outFile, FileMode.Create, FileAccess.Write))
                {
                    // Write the encoder properties
                    coder.WriteCoderProperties(output);

                    // Write the decompressed file size.
                    output.Write(BitConverter.GetBytes(input.Length), 0, 8);

                    // Encode the file.
                    coder.Code(input, output, input.Length, -1, null);
                    output.Flush();
                }
            }

            public static byte[] CompressLZMA(byte[] uncompressed)
            {
                if (uncompressed == null)
                    return Array.Empty<byte>();

                // Exactly what the reference server does (example/fix-critical=login ->
                // Protocol/Utils/LZMATools.cs): default encoder properties, 5 bytes of coder
                // properties, then the uncompressed size as Int64. The old code forced
                // DictionarySize = 512000, which changes the properties the client has to accept.
                SevenZip.Compression.LZMA.Encoder encoder = new SevenZip.Compression.LZMA.Encoder();

                using (Stream input = new MemoryStream(uncompressed))
                {
                    using (MemoryStream output = new MemoryStream())
                    {
                        using (BinaryWriter writer = new BinaryWriter(output, Encoding.UTF8, true))
                        {
                            encoder.WriteCoderProperties(output);
                            writer.Write((long)uncompressed.Length);
                            writer.Flush();

                            encoder.Code(input, output, uncompressed.Length, -1L, null);
                            writer.Flush();

                            return output.ToArray();
                        }
                    }
                }
            }

            public static byte[] DecompressLZMA(byte[] compressed)
            {
                if (compressed == null || compressed.Length < 13)
                    throw new InvalidDataException("LZMA stream is too short to be valid.");

                SevenZip.Compression.LZMA.Decoder coder = new SevenZip.Compression.LZMA.Decoder();

                long fileLength = BitConverter.ToInt64(compressed, 5);

                if (fileLength < 0 || fileLength > int.MaxValue)
                    throw new InvalidDataException("LZMA header contains an invalid length.");

                using (Stream input = new MemoryStream(compressed))
                {
                    using (Stream output = new MemoryStream((int)fileLength))
                    {
                        byte[] properties = new byte[5];
                        ReadExact(input, properties, properties.Length);

                        byte[] sig = new byte[8]; // the uncompressed length, stored again
                        ReadExact(input, sig, sig.Length);

                        coder.SetDecoderProperties(properties);
                        coder.Code(input, output, input.Length, fileLength, null);
                        output.Flush();

                        return ((MemoryStream)output).ToArray();
                    }
                }
            }

            public static void DecompressFileLZMA(string inFile, string outFile)
            {
                SevenZip.Compression.LZMA.Decoder coder = new SevenZip.Compression.LZMA.Decoder();

                using (FileStream input = new FileStream(inFile, FileMode.Open, FileAccess.Read))
                using (FileStream output = new FileStream(outFile, FileMode.Create, FileAccess.Write))
                {
                    byte[] properties = new byte[5];
                    ReadExact(input, properties, properties.Length);

                    byte[] fileLengthBytes = new byte[8];
                    ReadExact(input, fileLengthBytes, fileLengthBytes.Length);

                    long fileLength = BitConverter.ToInt64(fileLengthBytes, 0);

                    coder.SetDecoderProperties(properties);
                    coder.Code(input, output, input.Length, fileLength, null);
                    output.Flush();
                }
            }

            private static void ReadExact(Stream stream, byte[] buffer, int count)
            {
                int read = 0;

                while (read < count)
                {
                    int got = stream.Read(buffer, read, count - read);

                    if (got <= 0)
                        throw new EndOfStreamException("Unexpected end of LZMA stream.");

                    read += got;
                }
            }
        }
    }
}
