using System;
using System.Globalization;
using Kernys.Bson;

namespace PixelWorldsServer2.Networking
{
    /// <summary>
    /// Defensive accessors for incoming BSON packets.
    ///
    /// The BSON implementation of the client (Kernys.Bson) throws KeyNotFoundException for
    /// unknown keys and silently returns type defaults for mismatched value types. Every
    /// access in the packet handlers used to be able to throw an unhandled exception that
    /// killed the whole connection or - worse - produced a wrong (null) string. These
    /// helpers never throw and never change the packet itself, so the v103 wire format is
    /// untouched.
    /// </summary>
    public static class BsonHelper
    {
        public static bool TryGet(BSONObject obj, string key, out BSONValue value)
        {
            value = null;

            if (obj == null || string.IsNullOrEmpty(key))
                return false;

            return obj.TryGetValue(key, out value) && value != null;
        }

        public static bool Has(BSONObject obj, string key)
        {
            return TryGet(obj, key, out _);
        }

        public static string GetString(BSONObject obj, string key, string fallback = "")
        {
            if (!TryGet(obj, key, out BSONValue value))
                return fallback;

            switch (value.valueType)
            {
                case BSONValue.ValueType.String:
                    return value.stringValue ?? fallback;

                case BSONValue.ValueType.Int32:
                    return value.int32Value.ToString(CultureInfo.InvariantCulture);

                case BSONValue.ValueType.Int64:
                    return value.int64Value.ToString(CultureInfo.InvariantCulture);

                case BSONValue.ValueType.Double:
                    return value.doubleValue.ToString(CultureInfo.InvariantCulture);

                default:
                    return fallback;
            }
        }

        public static int GetInt(BSONObject obj, string key, int fallback = 0)
        {
            if (!TryGet(obj, key, out BSONValue value))
                return fallback;

            switch (value.valueType)
            {
                case BSONValue.ValueType.Int32:
                    return value.int32Value;

                case BSONValue.ValueType.Int64:
                    if (value.int64Value > int.MaxValue)
                        return int.MaxValue;

                    if (value.int64Value < int.MinValue)
                        return int.MinValue;

                    return (int)value.int64Value;

                case BSONValue.ValueType.Double:
                    if (double.IsNaN(value.doubleValue) || double.IsInfinity(value.doubleValue))
                        return fallback;

                    return (int)value.doubleValue;

                case BSONValue.ValueType.String:
                    if (int.TryParse(value.stringValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                        return parsed;

                    return fallback;

                default:
                    return fallback;
            }
        }

        public static short GetShort(BSONObject obj, string key, short fallback = 0)
        {
            int value = GetInt(obj, key, fallback);

            if (value > short.MaxValue)
                return short.MaxValue;

            if (value < short.MinValue)
                return short.MinValue;

            return (short)value;
        }

        public static double GetDouble(BSONObject obj, string key, double fallback = 0.0)
        {
            if (!TryGet(obj, key, out BSONValue value))
                return fallback;

            switch (value.valueType)
            {
                case BSONValue.ValueType.Double:
                    return value.doubleValue;

                case BSONValue.ValueType.Int32:
                    return value.int32Value;

                case BSONValue.ValueType.Int64:
                    return value.int64Value;

                case BSONValue.ValueType.String:
                    if (double.TryParse(value.stringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                        return parsed;

                    return fallback;

                default:
                    return fallback;
            }
        }

        public static bool GetBool(BSONObject obj, string key, bool fallback = false)
        {
            if (!TryGet(obj, key, out BSONValue value))
                return fallback;

            switch (value.valueType)
            {
                case BSONValue.ValueType.Boolean:
                    return value.boolValue;

                case BSONValue.ValueType.Int32:
                    return value.int32Value != 0;

                case BSONValue.ValueType.Int64:
                    return value.int64Value != 0;

                case BSONValue.ValueType.String:
                    return bool.TryParse(value.stringValue, out bool parsed) && parsed;

                default:
                    return fallback;
            }
        }

        public static byte[] GetBinary(BSONObject obj, string key)
        {
            if (!TryGet(obj, key, out BSONValue value))
                return null;

            return value.valueType == BSONValue.ValueType.Binary ? value.binaryValue : null;
        }

        public static BSONObject GetObject(BSONObject obj, string key)
        {
            if (!TryGet(obj, key, out BSONValue value))
                return null;

            return value as BSONObject;
        }
    }
}
