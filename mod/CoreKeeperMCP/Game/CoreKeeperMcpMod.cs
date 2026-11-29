using System;
using CoreKeeperMCP.Bridge;
using PugMod;
using UnityEngine;

namespace CoreKeeperMCP.Game
{
    /// <summary>
    /// Mod entry point. Core Keeper creates one instance of every IMod and calls Update() on the
    /// main thread each frame, which is where queued bridge commands are executed.
    /// </summary>
    public class CoreKeeperMcpMod : IMod
    {
        public const int DefaultPort = 8765;

        private BridgeServer _server;

        public void EarlyInit()
        {
        }

        public void Init()
        {
            int port = DefaultPort;
            string configuredPort = Environment.GetEnvironmentVariable("CKMCP_PORT");
            if (!string.IsNullOrEmpty(configuredPort) && !int.TryParse(configuredPort, out port))
            {
                Debug.LogError("[CoreKeeperMCP] CKMCP_PORT is not a number: " + configuredPort);
                port = DefaultPort;
            }

            try
            {
                _server = new BridgeServer(port, Environment.GetEnvironmentVariable("CKMCP_TOKEN"), Handlers.ModVersion,
                    message => Debug.Log("[CoreKeeperMCP] " + message));
                Handlers.Register(_server);
                _server.Start();
            }
            catch (Exception e)
            {
                // Typically the port is taken. Leave the game running without the bridge.
                Debug.LogError("[CoreKeeperMCP] could not start the bridge on port " + port + ": " + e.Message);
                _server = null;
            }
        }

        public void ModObjectLoaded(UnityEngine.Object obj)
        {
        }

        public void Update()
        {
            if (_server != null) _server.Pump();
        }

        public void Shutdown()
        {
            InputOverride.ClearAll();
            if (_server != null) _server.Stop();
            _server = null;
        }
    }
}
