using System;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace RatopiaCoop.Network
{
    public class CoopNetManager : MonoBehaviour, INetEventListener
    {
        public static CoopNetManager Instance { get; private set; } = null!;

        public const int DEFAULT_PORT = 7777;
        public const string CONNECTION_KEY = "RatopiaCoop_v5_assignments";
        private const int ProtocolVersion = 5;
        private bool _compatible;
        private float _handshakeDeadline;
        private bool _stopping;
        private string Compatibility => $"{ProtocolVersion}:{Application.version}";

        private LiteNetLib.NetManager? _netManager;
        private NetPeer? _serverPeer; // Set on Client
        private NetPeer? _clientPeer; // Set on Host

        public bool IsHost { get; private set; }
        public int SessionGeneration { get; private set; }
        public bool IsClient { get; private set; }
        public bool IsClientActive => IsClient && _serverPeer != null && _serverPeer.ConnectionState != ConnectionState.Disconnected;
        public bool IsConnected => _compatible && (IsHost ? (_clientPeer != null && _clientPeer.ConnectionState == ConnectionState.Connected)
                                          : (_serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected));

        public int Ping => IsHost ? (_clientPeer?.Ping ?? 0) : (_serverPeer?.Ping ?? 0);
        public string StatusMessage { get; set; } = "Offline";

        // Callbacks
        public event Action? OnConnectedEvent;
        public event Action? OnDisconnectedEvent;
        public event Action<PacketType, NetDataReader>? OnPacketReceivedEvent;

        private void Awake()
        {
            if (Instance == null)
            {
                Instance = this;
                DontDestroyOnLoad(gameObject);
            }
            else if (Instance != this)
            {
                Destroy(this);
            }
        }

        private void Update()
        {
            _netManager?.PollEvents();
            if (!_compatible && _handshakeDeadline > 0 && Time.unscaledTime > _handshakeDeadline)
            {
                Stop();
                StatusMessage = "Compatibility handshake timed out.";
            }
        }

        public bool StartHost(int port = DEFAULT_PORT)
        {
            Stop();
            if (Sync.SaveTransferManager.IsClientWorld) return false;

            _netManager = new LiteNetLib.NetManager(this)
            {
                AutoRecycle = true,
                BroadcastReceiveEnabled = true,
                UnconnectedMessagesEnabled = true,
                IPv6Enabled = false
            };

            bool success = _netManager.Start(port);
            if (success)
            {
                IsHost = true;
                IsClient = false;
                StatusMessage = $"Hosting on port {port}. Waiting for player...";
                Plugin.Log.LogInfo($"[CoopNetManager] Host started on port {port}");
            }
            else
            {
                StatusMessage = $"Failed to bind port {port}";
                Plugin.Log.LogError($"[CoopNetManager] Failed to start host on port {port}");
                Stop();
            }

            return success;
        }

        public bool Connect(string hostIp, int port = DEFAULT_PORT)
        {
            Stop();
            if (Sync.SaveTransferManager.IsClientWorld) return false;

            _netManager = new LiteNetLib.NetManager(this)
            {
                AutoRecycle = true,
                IPv6Enabled = false
            };

            if (!_netManager.Start())
            {
                StatusMessage = "Failed to start network client";
                Plugin.Log.LogError("[CoopNetManager] Failed to start network client");
                Stop();
                return false;
            }

            IsHost = false;
            IsClient = true;
            StatusMessage = $"Connecting to {hostIp}:{port}...";
            Plugin.Log.LogInfo($"[CoopNetManager] Connecting to {hostIp}:{port}...");

            _serverPeer = _netManager.Connect(hostIp, port, CONNECTION_KEY);
            return _serverPeer != null;
        }

        public void Stop()
        {
            if (_stopping) return;
            _stopping = true;
            try
            {
                bool hadSession = _netManager != null || _serverPeer != null || _clientPeer != null || IsHost || IsClient;
                SessionGeneration++;
                // Capture the last host-owned inventory before role flags and Queens are cleared.
                try { Sync.CompanionPersistence.Checkpoint(); }
                catch (Exception ex) { Plugin.Log.LogError($"[CoopNetManager] Final profile capture failed: {ex}"); }
                _compatible = false;
                _handshakeDeadline = 0;
                if (_netManager != null)
                {
                    _netManager.Stop();
                    _netManager = null;
                }

                _serverPeer = null;
                _clientPeer = null;
                IsHost = false;
                IsClient = false;
                StatusMessage = "Offline";
                if (hadSession) OnDisconnectedEvent?.Invoke();
            }
            finally { _stopping = false; }
        }

        public void SendPacket(PacketType type, NetDataWriter writer, DeliveryMethod deliveryMethod = DeliveryMethod.ReliableOrdered)
        {
            if (writer == null) return;
            try
            {
                NetDataWriter finalWriter = new NetDataWriter();
                finalWriter.Put((byte)type);
                finalWriter.Put(writer.Data, 0, writer.Length);

                // If non-reliable delivery method exceeds single-packet MTU limit, promote to ReliableOrdered so LiteNetLib fragments it safely
                if (deliveryMethod != DeliveryMethod.ReliableOrdered && deliveryMethod != DeliveryMethod.ReliableUnordered)
                {
                    if (finalWriter.Length > 900)
                    {
                        deliveryMethod = DeliveryMethod.ReliableOrdered;
                    }
                }

                if (IsHost)
                {
                    _clientPeer?.Send(finalWriter, deliveryMethod);
                }
                else if (IsClient)
                {
                    _serverPeer?.Send(finalWriter, deliveryMethod);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[CoopNetManager] Failed to send packet {type} ({writer.Length} bytes, {deliveryMethod}): {ex.Message}");
            }
        }

        // --- INetEventListener Callbacks ---

        public void OnConnectionRequest(ConnectionRequest request)
        {
            if (IsHost && _clientPeer == null)
            {
                request.AcceptIfKey(CONNECTION_KEY);
                Plugin.Log.LogInfo($"[CoopNetManager] Connection request accepted from {request.RemoteEndPoint}");
            }
            else
            {
                request.Reject();
                Plugin.Log.LogWarning($"[CoopNetManager] Connection request rejected from {request.RemoteEndPoint}");
            }
        }

        public void OnPeerConnected(NetPeer peer)
        {
            Plugin.Log.LogInfo($"[CoopNetManager] Peer connected: {peer}");
            if (IsHost)
            {
                _clientPeer = peer;
                StatusMessage = $"Player connected ({peer})";
            }
            else
            {
                _serverPeer = peer;
                StatusMessage = $"Connected to Host ({peer})";
            }

            _compatible = false;
            _handshakeDeadline = Time.unscaledTime + 10f;
            if (IsClient)
            {
                var writer = new NetDataWriter();
                writer.Put(Compatibility);
                SendPacket(PacketType.HandshakeRequest, writer);
            }
        }

        public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            if (_stopping) return;
            SessionGeneration++;
            _compatible = false;
            _handshakeDeadline = 0;
            Plugin.Log.LogInfo($"[CoopNetManager] Peer disconnected: {peer}, reason: {disconnectInfo.Reason}");
            if (IsHost && _clientPeer == peer)
            {
                _clientPeer = null;
                StatusMessage = "Client disconnected. Waiting for player...";
            }
            else if (IsClient && _serverPeer == peer)
            {
                _serverPeer = null;
                StatusMessage = $"Disconnected: {disconnectInfo.Reason}";
            }

            OnDisconnectedEvent?.Invoke();
        }

        public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            if (reader.AvailableBytes < 1) return;

            byte typeByte = reader.GetByte();
            PacketType type = (PacketType)typeByte;

            if (type == PacketType.HandshakeRequest || type == PacketType.HandshakeResponse)
            {
                try
                {
                    if (_compatible || (IsHost != (type == PacketType.HandshakeRequest))) return;
                    if (reader.GetString(256) != Compatibility)
                    {
                        Stop();
                        StatusMessage = "Incompatible game or co-op protocol version.";
                        return;
                    }
                    if (IsHost)
                    {
                        var response = new NetDataWriter();
                        response.Put(Compatibility);
                        SendPacket(PacketType.HandshakeResponse, response);
                    }
                    _compatible = true;
                    _handshakeDeadline = 0;
                    OnConnectedEvent?.Invoke();
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogError($"[CoopNetManager] Handshake failed: {ex}");
                    Stop();
                }
                return;
            }
            if (!_compatible) return;

            // Each subscriber gets its own reader. One failed subsystem must not consume
            // another subsystem's payload or abort PollEvents for all following packets.
            byte[] payload = new byte[reader.AvailableBytes];
            reader.GetBytes(payload, payload.Length);
            var handlers = OnPacketReceivedEvent;
            if (handlers == null) return;
            foreach (Action<PacketType, NetDataReader> handler in handlers.GetInvocationList())
            {
                try { handler(type, new NetDataReader(payload)); }
                catch (Exception ex)
                {
                    Plugin.Log.LogError($"[Network] {type} -> {handler.Method.DeclaringType?.Name}.{handler.Method.Name}: {ex}");
                }
            }
        }

        public void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
        {
            Plugin.Log.LogError($"[CoopNetManager] Network error from {endPoint}: {socketError}");
        }

        public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
        {
            // LAN Discovery responder
            if (IsHost && messageType == UnconnectedMessageType.Broadcast)
            {
                string msg = reader.GetString();
                if (msg == "RATOPIA_LAN_DISCOVER")
                {
                    NetDataWriter resp = new NetDataWriter();
                    resp.Put("RATOPIA_LAN_HOST");
                    resp.Put(Environment.MachineName);
                    _netManager?.SendUnconnectedMessage(resp, remoteEndPoint);
                }
            }
        }

        public void OnNetworkLatencyUpdate(NetPeer peer, int latency) { }

        private void OnDestroy()
        {
            Stop();
        }
    }
}
