using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using CoreKeeperMCP.Bridge;

namespace CoreKeeperMCP.Harness
{
    /// <summary>
    /// Test host for the bridge core.
    ///   --selftest          run the MiniJson checks and exit non-zero on failure
    ///   --serve [--token T] run a BridgeServer with fake handlers; prints "PORT n" when ready.
    ///                       The MCP server's integration test connects to this.
    ///   --serve-game        run the real mod against the stub game API (see GameSim).
    /// </summary>
    public static class Program
    {
        public static int Main(string[] argv)
        {
            if (Array.IndexOf(argv, "--selftest") >= 0) return SelfTest();
            if (Array.IndexOf(argv, "--serve-game") >= 0) return GameSim.Run();
            if (Array.IndexOf(argv, "--serve") >= 0)
            {
                int tokenIndex = Array.IndexOf(argv, "--token");
                return Serve(tokenIndex >= 0 ? argv[tokenIndex + 1] : null);
            }
            Console.Error.WriteLine("usage: BridgeHarness --selftest | --serve [--token T] | --serve-game");
            return 2;
        }

        private static int Serve(string token)
        {
            int cancelled = 0;
            var server = new BridgeServer(0, token, "harness", message => Console.Error.WriteLine("[bridge] " + message));

            server.Register("echo", (args, context) =>
            {
                var result = new Dictionary<string, object>();
                result["value"] = args.Raw("value");
                return result;
            });
            server.Register("fail", (args, context) =>
            {
                throw new BridgeException("not_in_world", "No world is loaded.");
            });
            server.Register("crash", (args, context) =>
            {
                throw new InvalidOperationException("boom");
            });
            server.Register("slow", (args, context) =>
            {
                var watch = Stopwatch.StartNew();
                double wait = args.Number("ms", 100);
                context.Defer(() =>
                {
                    if (watch.ElapsedMilliseconds < wait) return null;
                    var result = new Dictionary<string, object>();
                    result["waitedMs"] = watch.ElapsedMilliseconds;
                    return result;
                }, () => Interlocked.Increment(ref cancelled));
                return null;
            });
            server.Register("cancelCount", (args, context) =>
            {
                var result = new Dictionary<string, object>();
                result["cancelled"] = cancelled;
                return result;
            });

            int port = server.Start();
            Console.WriteLine("PORT " + port);
            Console.Out.Flush();

            // Stand-in for the game's main loop: IMod.Update() calls Pump() once per frame.
            while (true)
            {
                server.Pump();
                Thread.Sleep(5);
            }
        }

        private static int failures;

        private static void Check(bool condition, string name)
        {
            if (condition) return;
            failures++;
            Console.Error.WriteLine("FAIL " + name);
        }

        private static bool Throws(string json)
        {
            try { MiniJson.Parse(json); return false; }
            catch (FormatException) { return true; }
        }

        private static int SelfTest()
        {
            var parsed = (Dictionary<string, object>)MiniJson.Parse(
                " {\"a\": 1, \"b\": [true, false, null, -2.5e1], \"c\": {\"d\": \"x\\n\\u00e9\\\"\"}, \"e\": \"\"} ");
            Check((double)parsed["a"] == 1, "number");
            var list = (List<object>)parsed["b"];
            Check(list.Count == 4 && (bool)list[0] && !(bool)list[1] && list[2] == null && (double)list[3] == -25, "array");
            Check((string)((Dictionary<string, object>)parsed["c"])["d"] == "x\n" + (char)0xe9 + "\"", "string escapes");
            Check((string)parsed["e"] == "", "empty string");

            Check(Throws("{"), "unterminated object");
            Check(Throws("{\"a\":1,}"), "trailing comma");
            Check(Throws("[1 2]"), "missing comma");
            Check(Throws("\"abc"), "unterminated string");
            Check(Throws("{} x"), "trailing garbage");
            Check(Throws("POST / HTTP/1.1"), "http request line");
            Check(Throws(new string('[', 200)), "depth limit");

            var value = new Dictionary<string, object>();
            value["text"] = "line1\nline2" + (char)0x2028 + "\t\"q\"\\";
            value["int"] = 42;
            value["float"] = 1.5f;
            value["nan"] = double.NaN;
            value["flag"] = true;
            value["nothing"] = null;
            value["day"] = DayOfWeek.Friday;
            value["items"] = new object[] { 1, "two", new List<object> { 3.25 } };
            string json = MiniJson.Serialize(value);
            Check(json.IndexOf('\n') < 0 && json.IndexOf((char)0x2028) < 0, "serialized message stays on one line");
            var back = (Dictionary<string, object>)MiniJson.Parse(json);
            Check((string)back["text"] == (string)value["text"], "roundtrip string");
            Check((double)back["int"] == 42 && (double)back["float"] == 1.5, "roundtrip numbers");
            Check(back["nan"] == null && back["nothing"] == null, "NaN and null become null");
            Check((bool)back["flag"] && (string)back["day"] == "Friday", "bool and enum");
            Check(((List<object>)back["items"]).Count == 3, "roundtrip list");

            var args = new Args(parsed);
            Check(args.Int("a", 0) == 1 && args.Int("missing", 7) == 7 && args.String("e", "z") == "", "args defaults");
            bool rejected = false;
            try { args.Number("e"); } catch (BridgeException e) { rejected = e.Code == "invalid_params"; }
            Check(rejected, "args type check");

            Console.WriteLine(failures == 0 ? "selftest ok" : "selftest FAILED (" + failures + ")");
            return failures == 0 ? 0 : 1;
        }
    }
}
