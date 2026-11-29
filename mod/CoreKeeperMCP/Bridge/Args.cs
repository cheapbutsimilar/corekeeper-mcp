using System;
using System.Collections.Generic;
using System.Globalization;

namespace CoreKeeperMCP.Bridge
{
    /// <summary>An error that is reported to the caller as { ok: false, error: { code, message } }.</summary>
    public sealed class BridgeException : Exception
    {
        public readonly string Code;

        public BridgeException(string code, string message) : base(message)
        {
            Code = code;
        }
    }

    /// <summary>Typed access to the "params" object of a request.</summary>
    public sealed class Args
    {
        private readonly Dictionary<string, object> _values;

        public Args(Dictionary<string, object> values)
        {
            _values = values ?? new Dictionary<string, object>();
        }

        public bool Has(string key)
        {
            object v;
            return _values.TryGetValue(key, out v) && v != null;
        }

        public object Raw(string key)
        {
            object v;
            return _values.TryGetValue(key, out v) ? v : null;
        }

        public double Number(string key)
        {
            object v = Raw(key);
            if (!(v is double)) throw new BridgeException("invalid_params", "'" + key + "' must be a number");
            return (double)v;
        }

        public double Number(string key, double fallback)
        {
            return Has(key) ? Number(key) : fallback;
        }

        public int Int(string key, int fallback)
        {
            return Has(key) ? (int)Math.Round(Number(key)) : fallback;
        }

        public string String(string key, string fallback)
        {
            object v = Raw(key);
            if (v == null) return fallback;
            if (!(v is string)) throw new BridgeException("invalid_params", "'" + key + "' must be a string");
            return (string)v;
        }

        public bool Bool(string key, bool fallback)
        {
            object v = Raw(key);
            if (v == null) return fallback;
            if (!(v is bool)) throw new BridgeException("invalid_params", "'" + key + "' must be a boolean");
            return (bool)v;
        }

        public Args Object(string key)
        {
            var v = Raw(key) as Dictionary<string, object>;
            return v == null ? null : new Args(v);
        }

        public List<object> List(string key)
        {
            return Raw(key) as List<object>;
        }

        public static string Describe(object value)
        {
            return value == null ? "null" : Convert.ToString(value, CultureInfo.InvariantCulture);
        }
    }
}
