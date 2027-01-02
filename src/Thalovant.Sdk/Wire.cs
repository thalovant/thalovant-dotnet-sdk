using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Thalovant
{
    /// <summary>
    /// A HiveMind wire frame. Field names and null placeholders match the frames
    /// produced by the Node SDK's WSS transport byte-for-byte in structure:
    /// <c>msg_type</c>, <c>payload</c>, <c>metadata</c>, <c>route</c>, <c>node</c>,
    /// <c>target_site_id</c>, <c>target_pubkey</c>, <c>source_peer</c> are always present.
    /// </summary>
    public sealed class HiveMessage
    {
        public string MsgType { get; }
        public JsonObject Payload { get; }
        public JsonObject Metadata { get; }
        public JsonArray Route { get; }
        public string? Node { get; }
        public string? TargetSiteId { get; }
        public string? TargetPubkey { get; }
        public string? SourcePeer { get; }

        /// <summary>
        /// Set only on a BINARY frame, whose payload is bytes rather than JSON.
        /// Not part of the wire encoding: there is no JSON shape for it.
        /// </summary>
        public ThalovantBinary? Binary { get; }

        /// <summary>The frame constructor as it has always been.</summary>
        /// <remarks>
        /// Adding an optional parameter changes the CLR signature, so an
        /// assembly compiled against the previous constructor would fail with
        /// MissingMethodException after a package upgrade even though the
        /// source still compiles. The binary payload gets its own overload
        /// instead, and this signature is preserved exactly.
        /// </remarks>
        public HiveMessage(
            string msgType,
            JsonObject? payload = null,
            JsonObject? metadata = null,
            JsonArray? route = null,
            string? node = null,
            string? targetSiteId = null,
            string? targetPubkey = null,
            string? sourcePeer = null)
            : this(msgType, payload, metadata, route, node, targetSiteId, targetPubkey, sourcePeer, null)
        {
        }

        /// <summary>A frame carrying a decoded WIRE-1 binary payload.</summary>
        /// <remarks>
        /// A factory rather than an overload: giving the binary constructor
        /// optional parameters would make `new HiveMessage(type, metadata: x)`
        /// ambiguous against the public one above.
        /// </remarks>
        internal static HiveMessage WithBinary(
            string msgType, JsonObject? metadata, ThalovantBinary? binary) =>
            new HiveMessage(msgType, null, metadata, null, null, null, null, null, binary);

        private HiveMessage(
            string msgType,
            JsonObject? payload,
            JsonObject? metadata,
            JsonArray? route,
            string? node,
            string? targetSiteId,
            string? targetPubkey,
            string? sourcePeer,
            ThalovantBinary? binary)
        {
            Binary = binary;
            MsgType = msgType;
            Payload = payload ?? new JsonObject();
            Metadata = metadata ?? new JsonObject();
            Route = route ?? new JsonArray();
            Node = node;
            TargetSiteId = targetSiteId;
            TargetPubkey = targetPubkey;
            SourcePeer = sourcePeer;
        }

        /// <summary>Serializes the frame with the full field set and explicit nulls.</summary>
        public JsonObject ToJsonObject()
        {
            return new JsonObject
            {
                ["msg_type"] = MsgType,
                ["payload"] = JsonUtil.CloneObject(Payload),
                ["metadata"] = JsonUtil.CloneObject(Metadata),
                ["route"] = JsonUtil.CloneArray(Route),
                // Explicit nulls: the runtime expects these keys on every frame.
                ["node"] = Node is null ? null : JsonValue.Create(Node),
                ["target_site_id"] = TargetSiteId is null ? null : JsonValue.Create(TargetSiteId),
                ["target_pubkey"] = TargetPubkey is null ? null : JsonValue.Create(TargetPubkey),
                ["source_peer"] = SourcePeer is null ? null : JsonValue.Create(SourcePeer),
            };
        }

        /// <summary>Parses a frame, tolerating missing optional fields.</summary>
        public static HiveMessage FromJsonObject(JsonObject frame)
        {
            var msgType = JsonUtil.GetString(frame["msg_type"]);
            if (msgType is null)
            {
                throw new ThalovantConnectionException("HiveMind frame is missing msg_type.");
            }
            return new HiveMessage(
                msgType,
                JsonUtil.CloneObject(JsonUtil.AsObject(frame["payload"])),
                JsonUtil.CloneObject(JsonUtil.AsObject(frame["metadata"])),
                JsonUtil.CloneArray(frame["route"] as JsonArray),
                JsonUtil.GetString(frame["node"]),
                JsonUtil.GetString(frame["target_site_id"]),
                JsonUtil.GetString(frame["target_pubkey"]),
                JsonUtil.GetString(frame["source_peer"]));
        }
    }

    /// <summary>Pure encode/decode helpers for the HiveMind WSS wire protocol.</summary>
    public static partial class HiveWire
    {
        /// <summary>
        /// The <c>authorization</c> credential sent on connect:
        /// <c>base64("&lt;user agent&gt;:&lt;access key&gt;")</c>.
        /// </summary>
        public static string Authorization(string userAgent, string accessKey)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(userAgent + ":" + accessKey));
        }

        /// <summary>
        /// Appends the <c>authorization</c> query parameter to a <c>wss://</c>
        /// endpoint, or to a <c>ws://</c> one on this computer.
        /// </summary>
        /// <remarks>
        /// The access key travels in that query, so a plain <c>ws://</c> link
        /// shows it to anyone on the path. <c>ws://</c> is refused with
        /// <see cref="ThalovantCleartextRefusedException"/> unless the host is
        /// <c>localhost</c>, an address in 127.0.0.0/8 or <c>::1</c>. Use the
        /// overload with <c>allowCleartext</c> to dial another host anyway.
        /// </remarks>
        public static Uri AuthorizedEndpoint(string endpoint, string authorization)
        {
            return AuthorizedEndpoint(endpoint, authorization, allowCleartext: false);
        }

        /// <summary>
        /// Appends the <c>authorization</c> query parameter to a <c>ws://</c> or
        /// <c>wss://</c> endpoint.
        /// </summary>
        /// <param name="endpoint">The hub's WebSocket address.</param>
        /// <param name="authorization">The credential <see cref="Authorization(string, string)"/> built.</param>
        /// <param name="allowCleartext">
        /// True to accept <c>ws://</c> to a host that is not this computer. The
        /// access key then crosses the network unencrypted: only for a network
        /// you trust. <c>wss://</c> and loopback <c>ws://</c> never need it.
        /// </param>
        /// <exception cref="ThalovantCleartextRefusedException">
        /// The endpoint is <c>ws://</c>, its host is not loopback, and
        /// <paramref name="allowCleartext"/> is false.
        /// </exception>
        public static Uri AuthorizedEndpoint(string endpoint, string authorization, bool allowCleartext)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
                || (!string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase)))
            {
                throw new ThalovantConnectionException("WSS endpoint must start with ws:// or wss://.");
            }
            if (!allowCleartext
                && string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase)
                && !IsLoopbackHost(uri.Host))
            {
                // Only the host is named: the query may already hold a key.
                throw new ThalovantCleartextRefusedException(uri.Host);
            }
            var query = uri.Query.StartsWith("?", StringComparison.Ordinal) ? uri.Query.Substring(1) : uri.Query;
            var kept = new List<string>();
            foreach (var pair in query.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var name = pair.Split(new[] { '=' }, 2)[0];
                if (!string.Equals(Uri.UnescapeDataString(name), "authorization", StringComparison.Ordinal))
                {
                    kept.Add(pair);
                }
            }
            kept.Add("authorization=" + Uri.EscapeDataString(authorization));
            var builder = new UriBuilder(uri) { Query = string.Join("&", kept) };
            return builder.Uri;
        }

        /// <summary>
        /// Whether a host is this computer: <c>localhost</c>, an IPv4 address
        /// in 127.0.0.0/8, or <c>::1</c>. Nothing else is, neither
        /// <c>name.localhost</c> nor an IPv4-mapped IPv6 address: a cleartext
        /// link is allowed without a word only where no network is crossed.
        /// </summary>
        internal static bool IsLoopbackHost(string host)
        {
            var name = host.Trim();
            if (name.Length > 2 && name[0] == '[' && name[name.Length - 1] == ']')
            {
                name = name.Substring(1, name.Length - 2);
            }
            if (string.Equals(name, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!IPAddress.TryParse(name, out var address) || address is null)
            {
                return false;
            }
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                return address.GetAddressBytes()[0] == 127;
            }
            return address.Equals(IPAddress.IPv6Loopback);
        }

        /// <summary>
        /// Whether <paramref name="url"/> is a plain <c>ws://</c> address on this
        /// computer, by the test of <see cref="IsLoopbackHost"/>: cleartext is
        /// allowed there because the access key does not leave the computer, so
        /// no proxy may carry it.
        /// </summary>
        internal static bool IsCleartextLoopback(Uri url) =>
            string.Equals(url.Scheme, "ws", StringComparison.OrdinalIgnoreCase) && IsLoopbackHost(url.Host);

        /// <summary>The <c>hello</c> frame answering a preshared-key handshake.</summary>
        public static HiveMessage HelloMessage(string siteId, string? publicKey, string sessionId)
        {
            return new HiveMessage(
                "hello",
                new JsonObject
                {
                    ["pubkey"] = publicKey ?? "",
                    ["session"] = new JsonObject { ["session_id"] = sessionId },
                    ["site_id"] = siteId,
                });
        }

        /// <summary>A <c>bus</c> frame carrying a <c>{type, data, context}</c> event payload.</summary>
        public static HiveMessage BusMessage(string type, JsonObject? data = null, JsonObject? context = null)
        {
            return new HiveMessage(
                "bus",
                new JsonObject
                {
                    ["type"] = type,
                    ["data"] = JsonUtil.CloneObject(data),
                    ["context"] = JsonUtil.CloneObject(context),
                });
        }

        /// <summary>
        /// Serializes a frame for the socket. When <paramref name="encrypt"/> is set and a
        /// crypto key is available the JSON is wrapped in the AES-128-GCM envelope.
        /// </summary>
        public static string Encode(HiveMessage message, string? cryptoKey = null, bool encrypt = false)
        {
            var serialized = message.ToJsonObject().ToJsonString();
            if (!encrypt || cryptoKey is null || ThalovantCrypto.RuntimeKey(cryptoKey) is null)
            {
                return serialized;
            }
            return ThalovantCrypto.EncryptJson(cryptoKey, serialized);
        }

        /// <summary>
        /// Parses an incoming text frame, transparently decrypting
        /// <c>{"ciphertext": ...}</c> envelopes when a crypto key is available.
        /// </summary>
        public static HiveMessage Decode(string text, string? cryptoKey = null)
        {
            JsonObject frame;
            try
            {
                frame = JsonUtil.ParseObject(text);
            }
            catch (JsonException)
            {
                throw new ThalovantConnectionException("HiveMind frame is not valid JSON.");
            }
            if (frame.ContainsKey("ciphertext") && cryptoKey is not null)
            {
                var plaintext = ThalovantCrypto.DecryptJson(cryptoKey, frame);
                try
                {
                    frame = JsonUtil.ParseObject(plaintext);
                }
                catch (JsonException)
                {
                    throw new ThalovantConnectionException("Decrypted HiveMind frame is not valid JSON.");
                }
            }
            return HiveMessage.FromJsonObject(frame);
        }

        /// <summary>Parses an incoming binary frame by treating it as UTF-8 JSON.</summary>
        public static HiveMessage Decode(byte[] data, string? cryptoKey = null)
        {
            string text;
            try
            {
                text = Encoding.UTF8.GetString(data);
            }
            catch (Exception)
            {
                throw new ThalovantConnectionException("HiveMind binary frame is not UTF-8 JSON.");
            }
            return Decode(text, cryptoKey);
        }

        /// <summary>
        /// True when a <c>handshake</c>/<c>shake</c> payload is a preshared-key challenge
        /// (the only handshake style the SDK supports).
        /// </summary>
        public static bool IsPresharedKeyHandshake(JsonObject payload)
        {
            return JsonUtil.IsTruthy(payload["preshared_key"])
                && !JsonUtil.IsTruthy(payload["handshake"])
                && !JsonUtil.IsTruthy(payload["envelope"]);
        }
    }
}
