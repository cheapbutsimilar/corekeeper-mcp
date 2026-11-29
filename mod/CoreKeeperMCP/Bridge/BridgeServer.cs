using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace CoreKeeperMCP.Bridge
{
    /// <summary>
    /// Handles one command. Runs on the thread that calls <see cref="BridgeServer.Pump"/> (the game's
    /// main thread). Return the result object, or call <see cref="CommandContext.Defer"/> for
    /// commands that take several frames.
    /// </summary>
    public delegate object CommandHandler(Args args, CommandContext context);

    public sealed class CommandContext
    {
        internal Func<object> PollFn;
        internal Action CancelFn;

        /// <summary>
        /// Turns the command into a long-running one. <paramref name="poll"/> is called once per
        /// Pump and must return null while the work is still going on, or the result when done.
        /// <paramref name="cancel"/> runs if the client disconnects first.
        /// </summary>
        public void Defer(Func<object> poll, Action cancel)
        {
            PollFn = poll;
            CancelFn = cancel;
        }
    }

    /// <summary>
    /// Line-delimited JSON over loopback TCP. All socket I/O, reads and writes, happens on
    /// background threads; commands are queued and executed only inside <see cref="Pump"/>, so
    /// handlers may touch game state and a slow or stalled client can never block a game frame.
    ///
    /// Wire format (one JSON object per line, UTF-8):
    ///   client -> {"hello":"corekeeper-mcp","protocol":1,"token":"..."}     (must be the first line)
    ///   server -> {"event":"hello","protocol":1,"mod":"0.1.0"}
    ///   client -> {"id":1,"method":"player.get","params":{}}
    ///   server -> {"id":1,"ok":true,"result":{...}}
    ///   server -> {"id":1,"ok":false,"error":{"code":"not_in_world","message":"..."}}
    /// </summary>
    public sealed class BridgeServer
    {
        public const int ProtocolVersion = 1;
        public const string HelloMagic = "corekeeper-mcp";
        public const int MaxLineBytes = 1024 * 1024;
        public const int MaxCommandsPerPump = 32;
        /// <summary>Responses waiting to be written to one client; beyond this the client is dropped.</summary>
        public const int MaxPendingSendBytes = 4 * 1024 * 1024;
        /// <summary>A single socket write that makes no progress for this long drops the client.</summary>
        public const int SendTimeoutMs = 5000;

        private readonly int _requestedPort;
        private readonly string _token;
        private readonly string _modVersion;
        private readonly Action<string> _log;
        private readonly Dictionary<string, CommandHandler> _handlers = new Dictionary<string, CommandHandler>();
        private readonly ConcurrentQueue<Pending> _inbox = new ConcurrentQueue<Pending>();
        private readonly List<Pending> _deferred = new List<Pending>();
        private readonly List<Client> _clients = new List<Client>();
        private readonly object _clientsLock = new object();

        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running;

        public BridgeServer(int port, string token, string modVersion, Action<string> log)
        {
            _requestedPort = port;
            _token = string.IsNullOrEmpty(token) ? null : token;
            _modVersion = modVersion;
            _log = log ?? (_ => { });
        }

        public int Port { get; private set; }

        public IEnumerable<string> Methods { get { return _handlers.Keys; } }

        public void Register(string method, CommandHandler handler)
        {
            _handlers[method] = handler;
        }

        /// <summary>Starts listening on 127.0.0.1 only. Returns the bound port (useful with port 0).</summary>
        public int Start()
        {
            if (_running) return Port;
            _listener = new TcpListener(IPAddress.Loopback, _requestedPort);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _running = true;
            _acceptThread = new Thread(AcceptLoop);
            _acceptThread.IsBackground = true;
            _acceptThread.Name = "CoreKeeperMCP accept";
            _acceptThread.Start();
            _log("bridge listening on 127.0.0.1:" + Port);
            return Port;
        }

        public void Stop()
        {
            if (!_running) return;
            _running = false;
            try { _listener.Stop(); } catch (Exception) { }
            Client[] clients;
            lock (_clientsLock)
            {
                clients = _clients.ToArray();
                _clients.Clear();
            }
            foreach (var client in clients) client.Close();
            foreach (var pending in _deferred) SafeCancel(pending);
            _deferred.Clear();
            _log("bridge stopped");
        }

        /// <summary>Call once per frame from the main thread.</summary>
        public void Pump()
        {
            // Continue long-running commands first so their order relative to new ones is stable.
            for (int i = _deferred.Count - 1; i >= 0; i--)
            {
                var pending = _deferred[i];
                if (pending.Client.Closed)
                {
                    SafeCancel(pending);
                    _deferred.RemoveAt(i);
                    continue;
                }

                object result;
                try
                {
                    result = pending.Context.PollFn();
                }
                catch (Exception e)
                {
                    _deferred.RemoveAt(i);
                    SendError(pending, e);
                    continue;
                }

                if (result != null)
                {
                    _deferred.RemoveAt(i);
                    SendResult(pending, result);
                }
            }

            Pending request;
            int handled = 0;
            while (handled < MaxCommandsPerPump && _inbox.TryDequeue(out request))
            {
                handled++;
                if (request.Client.Closed) continue;

                CommandHandler handler;
                if (!_handlers.TryGetValue(request.Method, out handler))
                {
                    SendError(request, new BridgeException("unknown_method", "Unknown method '" + request.Method + "'"));
                    continue;
                }

                try
                {
                    request.Context = new CommandContext();
                    object result = handler(request.Args, request.Context);
                    if (request.Context.PollFn != null) _deferred.Add(request);
                    else SendResult(request, result ?? new Dictionary<string, object>());
                }
                catch (Exception e)
                {
                    SendError(request, e);
                }
            }
        }

        private void SafeCancel(Pending pending)
        {
            if (pending.Context == null || pending.Context.CancelFn == null) return;
            try { pending.Context.CancelFn(); }
            catch (Exception e) { _log("cancel failed: " + e.Message); }
        }

        private void SendResult(Pending request, object result)
        {
            var message = new Dictionary<string, object>();
            message["id"] = request.Id;
            message["ok"] = true;
            message["result"] = result;
            request.Client.Send(message);
        }

        private void SendError(Pending request, Exception e)
        {
            var bridgeError = e as BridgeException;
            // Reflection wraps the real failure; unwrap so the caller sees the useful message.
            if (bridgeError == null && e.InnerException is BridgeException) bridgeError = (BridgeException)e.InnerException;
            if (bridgeError == null) _log("handler for '" + request.Method + "' threw: " + e);
            request.Client.Send(ErrorMessage(
                request.Id,
                bridgeError != null ? bridgeError.Code : "internal_error",
                bridgeError != null ? bridgeError.Message : e.GetType().Name + ": " + e.Message));
        }

        private static Dictionary<string, object> ErrorMessage(object id, string code, string text)
        {
            var error = new Dictionary<string, object>();
            error["code"] = code;
            error["message"] = text;
            var message = new Dictionary<string, object>();
            message["id"] = id;
            message["ok"] = false;
            message["error"] = error;
            return message;
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                TcpClient tcp;
                try
                {
                    tcp = _listener.AcceptTcpClient();
                }
                catch (Exception)
                {
                    if (_running) Thread.Sleep(100);
                    continue;
                }

                var client = new Client(tcp);
                lock (_clientsLock) _clients.Add(client);
                var thread = new Thread(() => ReadLoop(client));
                thread.IsBackground = true;
                thread.Name = "CoreKeeperMCP client";
                thread.Start();
            }
        }

        private void ReadLoop(Client client)
        {
            try
            {
                bool greeted = false;
                string line;
                while (_running && (line = client.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;

                    if (!greeted)
                    {
                        // The first line must be our handshake. Anything else (for example an HTTP
                        // request sent by a web page to this local port) is dropped without a reply.
                        if (!TryHandshake(client, line)) return;
                        greeted = true;
                        continue;
                    }

                    Dictionary<string, object> request;
                    try
                    {
                        request = MiniJson.Parse(line) as Dictionary<string, object>;
                    }
                    catch (FormatException e)
                    {
                        client.Send(ErrorMessage(null, "parse_error", e.Message));
                        continue;
                    }

                    object id = null;
                    if (request != null) request.TryGetValue("id", out id);
                    object method = null;
                    if (request != null) request.TryGetValue("method", out method);
                    if (!(method is string))
                    {
                        client.Send(ErrorMessage(id, "invalid_request", "Request needs a string 'method'"));
                        continue;
                    }

                    object rawParams;
                    request.TryGetValue("params", out rawParams);
                    var pending = new Pending();
                    pending.Client = client;
                    pending.Id = id;
                    pending.Method = (string)method;
                    pending.Args = new Args(rawParams as Dictionary<string, object>);
                    _inbox.Enqueue(pending);
                }
            }
            catch (Exception e)
            {
                if (_running && !client.Closed) _log("client error: " + e.Message);
            }
            finally
            {
                // Let replies that are already queued (such as a handshake error) go out first.
                client.CloseAfterFlush();
                lock (_clientsLock) _clients.Remove(client);
            }
        }

        private bool TryHandshake(Client client, string line)
        {
            Dictionary<string, object> hello;
            try
            {
                hello = MiniJson.Parse(line) as Dictionary<string, object>;
            }
            catch (FormatException)
            {
                return false;
            }

            object magic;
            if (hello == null || !hello.TryGetValue("hello", out magic) || !HelloMagic.Equals(magic)) return false;

            object protocol;
            hello.TryGetValue("protocol", out protocol);
            if (!(protocol is double) || (int)(double)protocol != ProtocolVersion)
            {
                client.Send(Event("error", "protocol_mismatch",
                    "This mod speaks bridge protocol " + ProtocolVersion + "; update the mod or the MCP server so they match."));
                return false;
            }

            if (_token != null)
            {
                object token;
                hello.TryGetValue("token", out token);
                if (!(token is string) || !FixedTimeEquals((string)token, _token))
                {
                    client.Send(Event("error", "unauthorized", "Missing or wrong token (CKMCP_TOKEN)."));
                    return false;
                }
            }

            var reply = new Dictionary<string, object>();
            reply["event"] = "hello";
            reply["protocol"] = ProtocolVersion;
            reply["mod"] = _modVersion;
            client.Send(reply);
            return true;
        }

        private static Dictionary<string, object> Event(string name, string code, string text)
        {
            var message = new Dictionary<string, object>();
            message["event"] = name;
            message["code"] = code;
            message["message"] = text;
            return message;
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            int diff = a.Length ^ b.Length;
            for (int i = 0; i < a.Length && i < b.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private sealed class Pending
        {
            public Client Client;
            public object Id;
            public string Method;
            public Args Args;
            public CommandContext Context;
        }

        private sealed class Client
        {
            private readonly TcpClient _tcp;
            private readonly NetworkStream _stream;
            private readonly byte[] _buffer = new byte[8192];
            private readonly MemoryStream _line = new MemoryStream();
            private int _bufferStart;
            private int _bufferEnd;

            // Outgoing messages. Guarded by _outbox; written only by the writer thread.
            private readonly Queue<byte[]> _outbox = new Queue<byte[]>();
            private int _pendingBytes;
            private bool _closeWhenDrained;
            private volatile bool _closed;

            public Client(TcpClient tcp)
            {
                _tcp = tcp;
                _tcp.NoDelay = true;
                _tcp.SendTimeout = SendTimeoutMs;
                _stream = tcp.GetStream();
                var writer = new Thread(WriteLoop);
                writer.IsBackground = true;
                writer.Name = "CoreKeeperMCP writer";
                writer.Start();
            }

            /// <summary>True once the client is gone or is only flushing its last replies.</summary>
            public bool Closed
            {
                get
                {
                    if (_closed) return true;
                    lock (_outbox) return _closeWhenDrained;
                }
            }

            /// <summary>Returns the next line without its terminator, or null when the peer is gone.</summary>
            public string ReadLine()
            {
                while (true)
                {
                    while (_bufferStart < _bufferEnd)
                    {
                        byte b = _buffer[_bufferStart++];
                        if (b == (byte)'\n')
                        {
                            string text = Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length);
                            _line.SetLength(0);
                            if (text.Length > 0 && text[text.Length - 1] == '\r') text = text.Substring(0, text.Length - 1);
                            return text;
                        }
                        if (_line.Length >= MaxLineBytes) throw new IOException("line exceeds " + MaxLineBytes + " bytes");
                        _line.WriteByte(b);
                    }

                    int read = _stream.Read(_buffer, 0, _buffer.Length);
                    if (read <= 0) return null;
                    _bufferStart = 0;
                    _bufferEnd = read;
                }
            }

            /// <summary>
            /// Queues a message for the writer thread and returns immediately; it never touches the
            /// socket, so it is safe to call from the game's main thread. A client that lets more
            /// than <see cref="MaxPendingSendBytes"/> pile up is disconnected.
            /// </summary>
            public void Send(Dictionary<string, object> message)
            {
                if (_closed) return;

                byte[] bytes;
                try
                {
                    bytes = Encoding.UTF8.GetBytes(MiniJson.Serialize(message) + "\n");
                }
                catch (Exception)
                {
                    Close();
                    return;
                }

                bool overflow;
                lock (_outbox)
                {
                    if (_closed || _closeWhenDrained) return;
                    overflow = _pendingBytes + bytes.Length > MaxPendingSendBytes;
                    if (!overflow)
                    {
                        _outbox.Enqueue(bytes);
                        _pendingBytes += bytes.Length;
                        Monitor.Pulse(_outbox);
                    }
                }
                if (overflow) Close();
            }

            private void WriteLoop()
            {
                try
                {
                    while (true)
                    {
                        byte[] bytes;
                        lock (_outbox)
                        {
                            while (_outbox.Count == 0)
                            {
                                if (_closed || _closeWhenDrained) return;
                                Monitor.Wait(_outbox);
                            }
                            bytes = _outbox.Dequeue();
                        }

                        // May block while the peer is slow; only this thread waits. SendTimeout bounds it.
                        _stream.Write(bytes, 0, bytes.Length);

                        // Counted until written, so the limit also covers the message in flight.
                        lock (_outbox) _pendingBytes -= bytes.Length;
                    }
                }
                catch (Exception)
                {
                    // Peer gone, write timed out, or the socket was closed under us.
                }
                finally
                {
                    Close();
                }
            }

            /// <summary>Stops accepting messages and closes once everything already queued is written.</summary>
            public void CloseAfterFlush()
            {
                lock (_outbox)
                {
                    _closeWhenDrained = true;
                    Monitor.PulseAll(_outbox);
                }
            }

            public void Close()
            {
                if (_closed) return;
                _closed = true;
                lock (_outbox)
                {
                    _outbox.Clear();
                    Monitor.PulseAll(_outbox);
                }
                try { _tcp.Close(); } catch (Exception) { }
            }
        }
    }
}
