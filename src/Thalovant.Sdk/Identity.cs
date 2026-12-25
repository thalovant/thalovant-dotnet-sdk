using System;
using System.IO;
using System.Runtime.Serialization;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Thalovant
{
    /// <summary>
    /// Client-scoped MQTT broker credentials
    /// (<c>mqtt.{endpoint,username,password,topic_prefix,tls}</c> per the API clients schema).
    /// </summary>
    /// <remarks>
    /// Intentionally a plain <c>sealed class</c> with no <c>ToString()</c> override
    /// so its human-readable form is the default type name and never renders the
    /// broker <c>Password</c>/<c>Username</c>. Do not convert it to a
    /// <c>record</c>: the synthesized <c>ToString()</c> would print every property
    /// and leak the credentials. <see cref="ToJsonObject(bool)"/> is the only path
    /// that emits them, and only when <c>includeSecrets</c> is set.
    /// </remarks>
    public sealed class MqttBrokerCredentials
    {
        [JsonIgnore, IgnoreDataMember]
        public string Endpoint { get; }
        [JsonIgnore, IgnoreDataMember]
        public string Username { get; }
        [JsonIgnore, IgnoreDataMember]
        public string Password { get; }
        [JsonIgnore, IgnoreDataMember]
        public string? TopicPrefix { get; }
        public int Qos { get; }
        public bool Tls { get; }

        public MqttBrokerCredentials(JsonObject json)
        {
            Endpoint = Required(json, "mqtt.endpoint", "endpoint", "broker_url", "brokerUrl");
            Username = Required(json, "mqtt.username", "username", "broker_username", "brokerUsername");
            Password = Required(json, "mqtt.password", "password", "broker_password", "brokerPassword");
            TopicPrefix = JsonUtil.OptionalString(JsonUtil.First(json, "topic_prefix", "topicPrefix"));
            Qos = JsonUtil.GetInt(json["qos"]) ?? 1;
            Tls = JsonUtil.EnabledValue(json["tls"], fallback: Endpoint.StartsWith("mqtts://", StringComparison.Ordinal));
        }

        private static string Required(JsonObject json, string field, params string[] keys)
        {
            var value = JsonUtil.OptionalString(JsonUtil.First(json, keys));
            if (value is null)
            {
                throw new ThalovantIdentityException($"Missing required identity field: {field}");
            }
            return value;
        }

        public static MqttBrokerCredentials? From(JsonNode? node)
        {
            if (JsonUtil.AsObject(node) is not JsonObject json)
            {
                return null;
            }
            try
            {
                return new MqttBrokerCredentials(json);
            }
            catch (ThalovantIdentityException)
            {
                return null;
            }
        }

        public JsonObject ToJsonObject(bool includeSecrets = false)
        {
            var data = new JsonObject
            {
                // As default_master: a broker address can carry user:pass@ too.
                ["endpoint"] = includeSecrets ? Endpoint : HubEndpoints.RedactedCredentials(Endpoint),
                ["tls"] = Tls,
            };
            if (includeSecrets)
            {
                data["username"] = Username;
                data["password"] = Password;
                if (TopicPrefix is not null)
                {
                    data["topic_prefix"] = TopicPrefix;
                }
                if (Qos != 1)
                {
                    data["qos"] = Qos;
                }
            }
            return data;
        }
    }

    /// <summary>
    /// A client identity provisioned by the control plane
    /// (<c>access_key</c>, <c>password</c>, <c>crypto_key</c>, <c>site_id</c>,
    /// <c>default_port</c>, <c>default_master</c>, and optional <c>mqtt</c> credentials
    /// per the API clients schema).
    /// </summary>
    /// <remarks>
    /// Intentionally a plain <c>sealed class</c> with no <c>ToString()</c> override
    /// so its human-readable form is the default type name and never renders the
    /// <c>AccessKey</c>/<c>Password</c>/<c>CryptoKey</c> secrets. Do not convert it
    /// to a <c>record</c>: the synthesized <c>ToString()</c> would print every
    /// property and leak them. <see cref="ToJsonObject(bool)"/> is the only path
    /// that emits secrets, and only when <c>includeSecrets</c> is set.
    /// </remarks>
    public sealed class ThalovantIdentity
    {
        [JsonIgnore, IgnoreDataMember]
        public string AccessKey { get; }
        [JsonIgnore, IgnoreDataMember]
        public string Password { get; }
        // A hub address can carry user:pass@; ToJsonObject() strips it.
        [JsonIgnore, IgnoreDataMember]
        public string DefaultMaster { get; }
        public int DefaultPort { get; }
        public string DefaultPath { get; }
        public string SiteId { get; }
        [JsonIgnore, IgnoreDataMember]
        public string? CryptoKey { get; }
        [JsonIgnore, IgnoreDataMember]
        public HubDataPlaneEndpoints DataPlaneEndpoints { get; }
        public HubProtocolSettings Protocols { get; }
        public string? PublicKey { get; }
        [JsonIgnore, IgnoreDataMember]
        public JsonObject Metadata { get; }
        [JsonIgnore, IgnoreDataMember]
        public MqttBrokerCredentials? Mqtt { get; }

        /// <summary>
        /// The file this identity was read from, as a full path, when it was read
        /// from one (<see cref="FromFile"/>). Not identity material: never
        /// serialized.
        /// </summary>
        /// <remarks>
        /// A client given no Noise store keeps this identity's Noise key in a
        /// <c>noise</c> folder beside this file, so every program that reads the
        /// same file presents the same key to the hub, which pins the first key a
        /// connection shows it. Set it on an identity built another way to opt
        /// into the same rule.
        /// </remarks>
        public string? SourcePath { get; init; }

        public ThalovantIdentity(JsonObject json)
        {
            AccessKey = Required(json, "access_key", "access_key", "accessKey", "api_key", "key");
            Password = Required(json, "password", "password");
            var master = Required(json, "default_master", "default_master", "defaultMaster", "hub_http_host", "host", "master");
            SiteId = Required(json, "site_id", "site_id", "siteId", "site");
            DefaultMaster = HubEndpoints.TrimTrailingSlashes(master);
            DefaultPort = Port(json, fallback: 5679);
            DefaultPath = NormalizeIdentityPath(
                JsonUtil.OptionalString(JsonUtil.First(json, "default_path", "defaultPath", "hub_http_path", "path", "uri_path")));
            CryptoKey = JsonUtil.OptionalString(JsonUtil.First(json, "crypto_key", "cryptoKey"));
            DataPlaneEndpoints = HubDataPlaneEndpoints.From(json);
            Protocols = HubProtocolSettings.From(json);
            PublicKey = JsonUtil.OptionalString(JsonUtil.First(json, "public_key", "publicKey"));
            Metadata = JsonUtil.CloneObject(JsonUtil.AsObject(json["metadata"]));
            Mqtt = MqttBrokerCredentials.From(json["mqtt"]);
        }

        /// <summary>Parses an identity from a JSON document.</summary>
        public static ThalovantIdentity FromJson(string json) => FromJson(json, sourcePath: null);

        private static ThalovantIdentity FromJson(string json, string? sourcePath)
        {
            JsonObject parsed;
            try
            {
                parsed = JsonUtil.ParseObject(json);
            }
            catch (Exception)
            {
                throw new ThalovantIdentityException("Identity document is not a valid JSON object.");
            }
            return new ThalovantIdentity(parsed) { SourcePath = sourcePath };
        }

        /// <summary>
        /// Loads an identity from a JSON file. On POSIX platforms (net8.0 target) the
        /// file must not be group- or world-accessible; run <c>chmod 600 &lt;path&gt;</c>
        /// first. The check is skipped on Windows and on the netstandard2.1 (Unity)
        /// build, which has no portable file-mode API. <see cref="SourcePath"/> is
        /// the file's full path.
        /// </summary>
        public static ThalovantIdentity FromFile(string path)
        {
            AssertSecureIdentityFile(path);
            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new ThalovantIdentityException($"Unable to read identity file: {path}");
            }
            try
            {
                return FromJson(text, Path.GetFullPath(path));
            }
            catch (ThalovantIdentityException) when (!IsValidJsonObject(text))
            {
                throw new ThalovantIdentityException($"Identity file is not valid JSON: {path}");
            }
        }

        private static bool IsValidJsonObject(string text)
        {
            try
            {
                JsonUtil.ParseObject(text);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void AssertSecureIdentityFile(string path)
        {
            if (!File.Exists(path))
            {
                throw new ThalovantIdentityException($"Unable to read identity file: {path}");
            }
#if NET8_0_OR_GREATER
            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode groupOrWorld = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
                UnixFileMode mode;
                try
                {
                    mode = File.GetUnixFileMode(path);
                }
                catch (Exception)
                {
                    throw new ThalovantIdentityException($"Unable to read identity file: {path}");
                }
                if ((mode & groupOrWorld) != 0)
                {
                    throw new ThalovantIdentityException(
                        $"Identity file is too permissive: {path}. Run `chmod 600 {path}`.");
                }
            }
#else
            // netstandard2.1 (Unity) intentionally performs no permission check:
            // there is no portable file-mode API before net7.0's
            // File.GetUnixFileMode, and P/Invoking stat would be unsafe across the
            // platforms this target ships to (Windows, consoles, iOS/Android). The
            // caller is still responsible for `chmod 600 <path>` on POSIX hosts;
            // this is documented on FromFile so it cannot be mistaken for a check.
#endif
        }

        /// <summary>Base URL used by the HTTP(S) data plane for this identity.</summary>
        public string EndpointBase()
        {
            return DataPlaneEndpoints.HttpBase(DefaultMaster, DefaultPort, DefaultPath);
        }

        /// <summary>Endpoint for a protocol, or null when the identity does not expose one.</summary>
        public string? EndpointFor(HubProtocol hubProtocol)
        {
            if (hubProtocol == HubProtocol.Https)
            {
                return EndpointBase();
            }
            var endpoint = DataPlaneEndpoints.EndpointFor(hubProtocol);
            if (endpoint is not null)
            {
                return endpoint;
            }
            if (hubProtocol == HubProtocol.Wss
                && (DefaultMaster.StartsWith("wss://", StringComparison.OrdinalIgnoreCase)
                    || DefaultMaster.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)))
            {
                return DefaultMaster;
            }
            return null;
        }

        public System.Collections.Generic.IReadOnlyList<HubProtocol> EnabledProtocols()
        {
            return Protocols.EnabledProtocols();
        }

        public bool SupportsProtocol(HubProtocol hubProtocol)
        {
            return Protocols.IsEnabled(hubProtocol);
        }

        /// <summary>Serializes the identity; secrets are redacted unless <paramref name="includeSecrets"/> is set.</summary>
        public JsonObject ToJsonObject(bool includeSecrets = false)
        {
            var data = new JsonObject
            {
                ["site_id"] = SiteId,
                // A hub address can carry user:pass@; only includeSecrets keeps it.
                ["default_master"] = includeSecrets ? DefaultMaster : HubEndpoints.RedactedCredentials(DefaultMaster),
                ["default_port"] = DefaultPort,
                ["default_path"] = DefaultPath,
            };
            var endpoints = DataPlaneEndpoints.ToJsonObject(redactCredentials: !includeSecrets);
            if (endpoints.Count > 0)
            {
                data["data_plane_endpoints"] = endpoints;
            }
            if (Metadata.Count > 0)
            {
                var metadata = JsonUtil.CloneObject(Metadata);
                if (!includeSecrets)
                {
                    // Metadata is arbitrary pass-through: scrub any secret-named
                    // keys and embedded URL credentials from the redacted view.
                    JsonUtil.RedactSecretsInPlace(metadata);
                }
                data["metadata"] = metadata;
            }
            if (includeSecrets)
            {
                data["access_key"] = AccessKey;
                data["password"] = Password;
                if (CryptoKey is not null)
                {
                    data["crypto_key"] = CryptoKey;
                }
            }
            if (Mqtt is not null)
            {
                data["mqtt"] = Mqtt.ToJsonObject(includeSecrets);
            }
            return data;
        }

        private static string Required(JsonObject json, string field, params string[] keys)
        {
            var value = JsonUtil.OptionalString(JsonUtil.First(json, keys));
            if (value is null)
            {
                throw new ThalovantIdentityException($"Missing required identity field: {field}");
            }
            return value;
        }

        /// <summary>The port under the first of its spellings that holds one: a blank one hides no other.</summary>
        private static int Port(JsonObject json, int fallback)
        {
            foreach (var name in new[] { "default_port", "defaultPort", "port", "hub_http_port" })
            {
                if (!(json[name] is JsonNode node) || string.IsNullOrWhiteSpace(node.ToString()))
                {
                    continue;
                }
                if (!(JsonUtil.GetInt(node) is int port)
                    && !int.TryParse(node.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out port))
                {
                    throw new ThalovantIdentityException($"Identity field must be an integer: {name}");
                }
                return port > 0 ? port : fallback;
            }
            return fallback;
        }

        private static string NormalizeIdentityPath(string? value)
        {
            var trimmed = value?.Trim('/');
            return string.IsNullOrEmpty(trimmed) ? "" : "/" + trimmed;
        }
    }
}
