using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Thalovant
{
    /// <summary>Base type for every exception thrown by the Thalovant SDK.</summary>
    public abstract class ThalovantException : Exception
    {
        protected ThalovantException(string message) : base(message)
        {
        }

        protected ThalovantException(string message, Exception innerException) : base(message, innerException)
        {
        }
    }

    /// <summary>The Thalovant control API rejected a request or returned an unusable response.</summary>
    /// <remarks>
    /// <para>
    /// <see cref="Exception.Message"/> is one bounded line for display. It can
    /// be shortened, so it is never where to read what the API said: read
    /// <see cref="ErrorCode"/>, <see cref="Detail"/> and <see cref="Problem"/>
    /// instead. A value the body echoed back from the request (a validation
    /// error repeats what it was sent) never reaches the message, only
    /// <see cref="Problem"/> and <see cref="Body"/>.
    /// </para>
    /// <para>
    /// A refused image, for example, answers HTTP 403 with
    /// <c>platform_image_required</c>, a sentence longer than the message keeps,
    /// and <c>refused_images</c>, <c>allowed_images</c> and
    /// <c>allowed_repositories</c>; a plan limit answers <c>plan_limit</c> with
    /// <c>resource</c>, <c>limit</c>, <c>used</c> and <c>plan</c>. All of them
    /// are on <see cref="Problem"/>.
    /// </para>
    /// <para>
    /// A refusal a caller can act on arrives as a subclass, so it can be caught
    /// on its own: <see cref="ThalovantAuthenticationException"/> (sign in
    /// again), <see cref="ThalovantPlanException"/> (the plan does not allow
    /// it), <see cref="ThalovantAlreadyLinkedException"/> (the hub already has
    /// its one link of that kind), <see cref="ThalovantUnsupportedConnectionTypeException"/>,
    /// and the three device sign-in outcomes. Every one of them is still a
    /// <see cref="ThalovantApiException"/> carrying the fields above.
    /// </para>
    /// </remarks>
    public class ThalovantApiException : ThalovantException
    {
        /// <summary>
        /// The body parsed once, kept private: <see cref="Problem"/> hands out
        /// copies of it, so no caller can change what the next one reads.
        /// </summary>
        private readonly JsonObject? _problem;

        /// <summary>HTTP status code, when the server produced a response.</summary>
        public int? StatusCode { get; }

        /// <summary>Raw response body, when the server produced a response.</summary>
        public string? Body { get; }

        /// <summary>
        /// The body's machine-readable code, such as <c>platform_image_required</c>
        /// or <c>plan_limit</c>, or null. It is the body's <c>code</c> when that is
        /// a string with a non-whitespace character; otherwise, when the body's
        /// <c>detail</c> is itself an object (FastAPI's own envelope, for example
        /// <c>mfa_required</c>), that object's <c>code</c> under the same rule.
        /// Returned exactly as sent. A code passed to the constructor wins.
        /// </summary>
        public string? ErrorCode { get; }

        /// <summary>
        /// The API's own sentence, whole and exactly as sent -- never trimmed,
        /// collapsed or shortened, unlike the message -- or null. It is the
        /// body's <c>detail</c> when that is a string with a non-whitespace
        /// character; otherwise, when <c>detail</c> is itself an object, that
        /// object's <c>detail</c> under the same rule; otherwise the body's
        /// <c>message</c>, then the <c>message</c> inside an object <c>detail</c>
        /// (the intercom refusals carry their sentence in <c>message</c>). A
        /// <c>detail</c> sentence always wins over a <c>message</c>.
        /// </summary>
        public string? Detail { get; }

        /// <summary>
        /// The whole error body parsed, exactly when it is a JSON object (the
        /// Problem+JSON document every Thalovant API refusal is), or null for a
        /// body that is empty, not JSON, or JSON that is not an object. Every
        /// structured field the API sends is here, including ones added after
        /// this SDK was released. The body is read as UTF-8 whatever the
        /// response's Content-Type says, and a name the body repeats keeps its
        /// last value.
        /// </summary>
        /// <remarks>
        /// Each read returns a new copy, so changing what one read returned
        /// never changes what the next read, or another caller, sees. Keep the
        /// copy in a local when reading several fields.
        /// </remarks>
        public JsonObject? Problem => _problem is null ? null : (JsonObject)_problem.DeepClone();

        /// <summary>
        /// How long the API asked the caller to wait before trying again, when it
        /// said: a 429's <c>retry_after_seconds</c> (at the top of the problem or
        /// inside its <c>detail</c> object, where the API puts it), else its
        /// <c>Retry-After</c> header in seconds, else <c>RateLimit-Reset</c>, which
        /// is all the API's own rate limiter sends with its plain-text 429. Null
        /// otherwise.
        /// </summary>
        public TimeSpan? RetryAfter { get; private set; }

        /// <summary>
        /// What a refusal is about, by name, never by value: the strings of the
        /// problem's <c>fields</c> list (at its top, or inside a <c>detail</c>
        /// that is itself an object, where FastAPI's envelope puts it), in
        /// order. Empty when the body names none, and for a failure with no
        /// answer.
        /// </summary>
        public IReadOnlyList<string> Fields { get; } = Array.Empty<string>();

        public ThalovantApiException(string message, int? statusCode = null, string? body = null, string? errorCode = null)
            : this(message, statusCode, body, errorCode, ParseProblem(body))
        {
        }

        /// <summary>A failure with no answer from the API at all, and the reason it had none.</summary>
        private protected ThalovantApiException(string message, Exception innerException)
            : base(message, innerException)
        {
        }

        private protected ThalovantApiException(string message, int? statusCode, string? body, string? errorCode, JsonObject? problem)
            : base(message)
        {
            StatusCode = statusCode;
            Body = body;
            _problem = problem;
            ErrorCode = errorCode ?? ProblemText(problem, "code");
            Detail = SentenceIn(problem);
            RetryAfter = RetryAfterIn(problem);
            Fields = FieldNamesIn(problem);
        }

        /// <summary>The strings of a problem's <c>fields</c> list, at its top or inside a <c>detail</c> object.</summary>
        private static IReadOnlyList<string> FieldNamesIn(JsonObject? problem)
        {
            if (problem is null)
            {
                return Array.Empty<string>();
            }
            foreach (var source in new[] { problem, problem["detail"] as JsonObject })
            {
                if (source?["fields"] is JsonArray items)
                {
                    var names = new List<string>();
                    foreach (var item in items)
                    {
                        if (StringIn(item) is string name)
                        {
                            names.Add(name);
                        }
                    }
                    return names.AsReadOnly();
                }
            }
            return Array.Empty<string>();
        }

        /// <summary>A problem's <c>retry_after_seconds</c>, at its top or inside a <c>detail</c> object.</summary>
        private static TimeSpan? RetryAfterIn(JsonObject? problem)
        {
            if (problem is null)
            {
                return null;
            }
            foreach (var source in new[] { problem, problem["detail"] as JsonObject })
            {
                if (source?["retry_after_seconds"] is JsonValue value
                    && value.GetValueKind() == JsonValueKind.Number
                    && value.TryGetValue<double>(out var seconds)
                    && seconds >= 0 && seconds <= TimeSpan.MaxValue.TotalSeconds)
                {
                    return TimeSpan.FromSeconds(seconds);
                }
            }
            return null;
        }

        /// <summary>The header's wait, when the body named none.</summary>
        internal ThalovantApiException WithRetryAfterHeader(TimeSpan? header)
        {
            RetryAfter ??= header;
            return this;
        }

        /// <summary>
        /// The error for a response the API answered with a failure status,
        /// from the body the caller already parsed with <see cref="ParseProblem"/>
        /// so that it is parsed once. The class says what kind of refusal it
        /// is; every one of them is a <see cref="ThalovantApiException"/>.
        /// </summary>
        internal static ThalovantApiException FromResponse(string message, int statusCode, string body, JsonObject? problem)
        {
            var code = ProblemText(problem, "code");
            var detail = ProblemText(problem, "detail");
            // A token that is unknown, expired or revoked; an account locked;
            // or a token without the scope: signing in again is the way out of
            // each, and of nothing else.
            if (statusCode == 401 || statusCode == 423 || (statusCode == 403 && detail == "Insufficient scopes"))
            {
                return new ThalovantAuthenticationException(message, statusCode, body, problem);
            }
            if (statusCode == 402 || (statusCode == 403 && code == "plan_limit"))
            {
                return new ThalovantPlanException(message, statusCode, body, problem);
            }
            if (statusCode == 409 && code == ThalovantAlreadyLinkedException.Code)
            {
                return new ThalovantAlreadyLinkedException(message, statusCode, body, problem, LinkedClientId(problem));
            }
            switch (statusCode, code)
            {
                case (422, ConnectionProblemCode.ConnectionTypeUnavailable):
                    return new ThalovantConnectionTypeUnavailableException(message, statusCode, body, problem);
                case (422, ConnectionProblemCode.ConnectorsInvalid):
                    return new ThalovantConnectorsInvalidException(message, statusCode, body, problem);
                case (403, ConnectionProblemCode.DeviceOwnerOnly):
                case (403, ConnectionProblemCode.SetupSessionOwnerOnly):
                case (403, ConnectionProblemCode.DeviceIdentityOwnerOnly):
                    return new ThalovantOwnerOnlyBesideLinkException(message, statusCode, body, problem);
                case (409, ConnectionProblemCode.HubScaleOutBreaksLinks):
                    return new ThalovantHubScaleOutBreaksLinksException(message, statusCode, body, problem);
                case (409, ConnectionProblemCode.IdempotencyKeySpent):
                    return new ThalovantIdempotencyKeySpentException(message, statusCode, body, problem);
                case (422, ConnectionProblemCode.SkillConfigPrivateHubOnly):
                    return new ThalovantPrivateHubOnlyException(message, statusCode, body, problem);
            }
            if (statusCode == 429)
            {
                return new ThalovantRateLimitedException(message, statusCode, body, problem);
            }
            return new ThalovantApiException(message, statusCode, body, null, problem);
        }

        /// <summary>A member of the problem, at its top or inside its <c>detail</c> object; null when absent or JSON null.</summary>
        private protected JsonNode? ProblemMember(string member)
        {
            if (_problem is null)
            {
                return null;
            }
            return _problem[member] ?? (_problem["detail"] as JsonObject)?[member];
        }

        /// <summary>A string member of the problem (see <see cref="ProblemMember"/>), or null.</summary>
        private protected string? ProblemString(string member) => Text(ProblemMember(member));

        /// <summary>The strings of an array member of the problem; empty when it is not an array.</summary>
        private protected IReadOnlyList<string> ProblemStrings(string member)
        {
            var list = new List<string>();
            if (ProblemMember(member) is JsonArray items)
            {
                foreach (var item in items)
                {
                    if (StringIn(item) is string text)
                    {
                        list.Add(text);
                    }
                }
            }
            return list;
        }

        /// <summary>The connection a <c>home_assistant_already_linked</c> refusal names, when it names one.</summary>
        private static string? LinkedClientId(JsonObject? problem)
        {
            if (problem is null)
            {
                return null;
            }
            foreach (var source in new[] { problem, problem["detail"] as JsonObject })
            {
                if (source is null)
                {
                    continue;
                }
                foreach (var key in new[] { "client_id", "existing_client_id", "connection_id" })
                {
                    if (StringIn(source[key]) is string id && id.Length > 0)
                    {
                        return id;
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// The API's own sentence: the body's <c>detail</c> string, else the
        /// <c>detail</c> string inside an object <c>detail</c>, else the body's
        /// <c>message</c>, else the <c>message</c> inside an object
        /// <c>detail</c>; each a string with a non-whitespace character, exactly
        /// as sent.
        /// </summary>
        internal static string? SentenceIn(JsonObject? problem) =>
            ProblemText(problem, "detail") ?? ProblemText(problem, "message");

        /// <summary>
        /// A member of an error body that is a string with a non-whitespace
        /// character, exactly as sent; otherwise the same member of a
        /// <c>detail</c> that is itself an object; otherwise null.
        /// </summary>
        internal static string? ProblemText(JsonObject? problem, string member)
        {
            if (problem is null)
            {
                return null;
            }
            return Text(problem[member]) ?? Text((problem["detail"] as JsonObject)?[member]);
        }

        private static string? Text(JsonNode? node) => StringIn(node) is string text && !string.IsNullOrWhiteSpace(text) ? text : null;

        /// <summary>
        /// The string in <paramref name="node"/>, or null when it is something
        /// else or a string that cannot be read: a lone surrogate escape
        /// (<c>"\ud800"</c>) is valid JSON and no text, and reading it throws.
        /// </summary>
        private static string? StringIn(JsonNode? node)
        {
            try
            {
                return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        /// <summary>
        /// An error body parsed, exactly when it is a JSON object; null for a
        /// body that is empty, is not JSON, or is JSON that is not an object.
        /// </summary>
        /// <remarks>
        /// Built node by node from a <see cref="JsonDocument"/> rather than by
        /// <c>JsonNode.Parse</c>, whose objects are filled lazily: a name
        /// repeated in the body then throws <see cref="ArgumentException"/> on
        /// first access, out of whatever was reading it -- a property getter,
        /// or the constructor of this exception. Here a repeated name keeps its
        /// last value, as the other SDKs' decoders do, and the whole tree is
        /// built before it is returned.
        /// </remarks>
        internal static JsonObject? ParseProblem(string? body)
        {
            if (string.IsNullOrWhiteSpace(body))
            {
                return null;
            }
            try
            {
                using var document = JsonDocument.Parse(body!);
                return document.RootElement.ValueKind == JsonValueKind.Object
                    ? (JsonObject?)Materialize(document.RootElement)
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static JsonNode? Materialize(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    var map = new JsonObject();
                    foreach (var property in element.EnumerateObject())
                    {
                        // The indexer replaces: a repeated name keeps its last value.
                        map[property.Name] = Materialize(property.Value);
                    }
                    return map;
                case JsonValueKind.Array:
                    var list = new JsonArray();
                    foreach (var item in element.EnumerateArray())
                    {
                        list.Add(Materialize(item));
                    }
                    return list;
                case JsonValueKind.Null:
                    return null;
                default:
                    // A string, number or boolean, backed by its element as
                    // JsonNode.Parse would leave it, so a number stays exactly
                    // as written; cloned, because the document it came from is
                    // disposed on return.
                    return JsonValue.Create(element.Clone());
            }
        }
    }

    /// <summary>
    /// The control API could not be reached at all: DNS, the connection, TLS or a
    /// proxy failed, so there is no status, code, detail or problem. Trying again
    /// later can succeed.
    /// </summary>
    /// <remarks>
    /// Before 0.9.0 this was a plain <see cref="ThalovantApiException"/>, which it
    /// still is, so every existing handler still catches it; the type is what tells
    /// "the API is out of reach" from "the API answered no".
    /// </remarks>
    public sealed class ThalovantApiUnreachableException : ThalovantApiException
    {
        /// <summary>
        /// An API that never answered, with no transport error attached: the
        /// <see cref="System.Net.Http.HttpRequestException"/> can hold the
        /// request, and an announcement's text is in its body.
        /// </summary>
        public ThalovantApiUnreachableException(string message)
            : base(message)
        {
        }

        /// <summary>An API that never answered, with the error the caller chose to attach (the SDK itself attaches none).</summary>
        public ThalovantApiUnreachableException(string message, Exception? innerException)
            : base(message, innerException!)
        {
        }
    }

    /// <summary>
    /// The control API turned the credential itself away: sign in again.
    /// </summary>
    /// <remarks>
    /// HTTP 401 (the token is unknown, expired or revoked), 423 (the account is
    /// locked), or 403 <c>Insufficient scopes</c> (the token lacks the scope the
    /// call needs). Signing in again is the way out of each, which is true of no
    /// other refusal.
    /// </remarks>
    public sealed class ThalovantAuthenticationException : ThalovantApiException
    {
        public ThalovantAuthenticationException(string message, int? statusCode = null, string? body = null, string? errorCode = null)
            : base(message, statusCode, body, errorCode)
        {
        }

        internal ThalovantAuthenticationException(string message, int statusCode, string body, JsonObject? problem)
            : base(message, statusCode, body, null, problem)
        {
        }
    }

    /// <summary>
    /// Too many requests (HTTP 429): wait <see cref="ThalovantApiException.RetryAfter"/>
    /// before asking again.
    /// </summary>
    /// <remarks>
    /// <see cref="ThalovantApiException.RetryAfter"/> is the problem's
    /// <c>retry_after_seconds</c> (at its top or inside its <c>detail</c>
    /// object), else the <c>Retry-After</c> header in seconds, else
    /// <c>RateLimit-Reset</c>; null when the answer named no wait. Before 0.11.3
    /// a 429 was a plain <see cref="ThalovantApiException"/>, which this still
    /// is, so a handler that catches that, or tests <c>StatusCode == 429</c>,
    /// keeps working.
    /// </remarks>
    public class ThalovantRateLimitedException : ThalovantApiException
    {
        public ThalovantRateLimitedException(string message, int? statusCode = 429, string? body = null, string? errorCode = null)
            : base(message, statusCode, body, errorCode)
        {
        }

        internal ThalovantRateLimitedException(string message, int statusCode, string body, JsonObject? problem)
            : base(message, statusCode, body, null, problem)
        {
        }
    }

    /// <summary>The account's plan does not allow the request.</summary>
    /// <remarks>
    /// HTTP 402, or 403 with the code <c>plan_limit</c>, whose
    /// <see cref="ThalovantApiException.Problem"/> carries the <c>resource</c>,
    /// <c>limit</c> and <c>used</c> the API reported.
    /// </remarks>
    public sealed class ThalovantPlanException : ThalovantApiException
    {
        public ThalovantPlanException(string message, int? statusCode = null, string? body = null, string? errorCode = null)
            : base(message, statusCode, body, errorCode)
        {
        }

        internal ThalovantPlanException(string message, int statusCode, string body, JsonObject? problem)
            : base(message, statusCode, body, null, problem)
        {
        }
    }

    /// <summary>
    /// The hub already has the one connection of this kind it allows: a hub
    /// takes one Home Assistant link.
    /// </summary>
    /// <remarks>HTTP 409 with the code <c>home_assistant_already_linked</c>.</remarks>
    public sealed class ThalovantAlreadyLinkedException : ThalovantApiException
    {
        /// <summary>The API's code for this refusal.</summary>
        public const string Code = "home_assistant_already_linked";

        /// <summary>The connection that holds the link, when the API said which.</summary>
        public string? ClientId { get; }

        public ThalovantAlreadyLinkedException(string message, int? statusCode = null, string? body = null, string? clientId = null)
            : base(message, statusCode, body, Code)
        {
            ClientId = clientId;
        }

        internal ThalovantAlreadyLinkedException(string message, int statusCode, string body, JsonObject? problem, string? clientId)
            : base(message, statusCode, body, null, problem)
        {
            ClientId = clientId;
        }
    }

    /// <summary>The API cannot make a connection of the kind asked for.</summary>
    /// <remarks>
    /// Either a 422 about <c>connection_type</c>, which keeps the API's fields,
    /// or a created connection whose kind did not come back as asked: an API
    /// that silently ignored the field would have handed out an ordinary
    /// connection. The SDK deletes such a connection before throwing, and
    /// <see cref="ThalovantApiException.StatusCode"/> is then null.
    /// </remarks>
    public class ThalovantUnsupportedConnectionTypeException : ThalovantApiException
    {
        public ThalovantUnsupportedConnectionTypeException(string message, int? statusCode = null, string? body = null, string? errorCode = null)
            : base(message, statusCode, body, errorCode)
        {
        }

        internal ThalovantUnsupportedConnectionTypeException(string message, ThalovantApiException refusal)
            : base(message, refusal.StatusCode, refusal.Body, null, refusal.Problem)
        {
        }

        private protected ThalovantUnsupportedConnectionTypeException(string message, int statusCode, string body, JsonObject? problem)
            : base(message, statusCode, body, null, problem)
        {
        }
    }

    /// <summary>
    /// The <c>code</c> of every refusal the connection routes gained with home
    /// links and home bridges. A code the SDK does not list is a plain
    /// <see cref="ThalovantApiException"/>, with <see cref="ThalovantApiException.ErrorCode"/>
    /// and <see cref="ThalovantApiException.Problem"/> either way.
    /// </summary>
    public static class ConnectionProblemCode
    {
        /// <summary>422: no link on this hub; <c>reason</c> is <c>hub_operated_by_another_account</c>. Devices are not affected.</summary>
        public const string ConnectionTypeUnavailable = "connection_type_unavailable";

        /// <summary>422: the kind is not one the API creates; <c>known</c> lists the ones it does.</summary>
        public const string ConnectionTypeUnknown = "connection_type_unknown";

        /// <summary>422: <c>connection_type</c> and <c>connectionType</c> were both sent and differ.</summary>
        public const string ConnectionTypeAmbiguous = "connection_type_ambiguous";

        /// <summary>422: the home bridge's connector list is empty, repeated or names an id it may not serve; <c>reason</c> says which.</summary>
        public const string ConnectorsInvalid = "connectors_invalid";

        /// <summary>403: only the account owner, from their own session, may add a device beside a home link.</summary>
        public const string DeviceOwnerOnly = "device_owner_only_beside_home_link";

        /// <summary>403: the same, for a device's setup session.</summary>
        public const string SetupSessionOwnerOnly = "setup_session_owner_only_beside_home_link";

        /// <summary>403: the same, for downloading a device's identity.</summary>
        public const string DeviceIdentityOwnerOnly = "device_identity_owner_only_beside_home_link";

        /// <summary>409: a hub with links does not scale out; <c>links</c> counts them.</summary>
        public const string HubScaleOutBreaksLinks = "hub_scale_out_breaks_links";

        /// <summary>409: the <c>Idempotency-Key</c> made something that was since removed; send a new key.</summary>
        public const string IdempotencyKeySpent = "idempotency_key_spent";

        /// <summary>422: the setting is not for a public hub (the music skill's direct route); <c>settings</c> names them.</summary>
        public const string SkillConfigPrivateHubOnly = "skill_config_private_hub_only";

        /// <summary>Not an error code: the <c>replay.code</c> of a connection answered from an earlier request with the same key.</summary>
        public const string IdempotentReplay = "idempotent_replay";
    }

    /// <summary>A link cannot be made on this hub (422 <c>connection_type_unavailable</c>).</summary>
    /// <remarks>
    /// A kind of <see cref="ThalovantUnsupportedConnectionTypeException"/>, so a
    /// handler for that keeps working. <see cref="Reason"/> is
    /// <c>hub_operated_by_another_account</c> when another account runs the hub: a
    /// link (<c>home_assistant</c> or <c>connector</c>) is made only on the
    /// caller's own hub or one Thalovant runs. Devices are not affected.
    /// </remarks>
    public sealed class ThalovantConnectionTypeUnavailableException : ThalovantUnsupportedConnectionTypeException
    {
        public ThalovantConnectionTypeUnavailableException(string message, int? statusCode = null, string? body = null)
            : base(message, statusCode, body, ConnectionProblemCode.ConnectionTypeUnavailable)
        {
        }

        internal ThalovantConnectionTypeUnavailableException(string message, int statusCode, string body, JsonObject? problem)
            : base(message, statusCode, body, problem)
        {
        }

        /// <summary>Why (an open value), or null when the body did not say.</summary>
        public string? Reason => ProblemString("reason");
    }

    /// <summary>A home bridge's <c>spec.connectors</c> is refused (422 <c>connectors_invalid</c>).</summary>
    public sealed class ThalovantConnectorsInvalidException : ThalovantApiException
    {
        public ThalovantConnectorsInvalidException(string message, int? statusCode = null, string? body = null)
            : base(message, statusCode, body, ConnectionProblemCode.ConnectorsInvalid)
        {
        }

        internal ThalovantConnectorsInvalidException(string message, int statusCode, string body, JsonObject? problem)
            : base(message, statusCode, body, null, problem)
        {
        }

        /// <summary><c>duplicate</c>, <c>own_kind</c> or <c>unknown_or_malformed</c> (an open value), or null.</summary>
        public string? Reason => ProblemString("reason");

        /// <summary>The connector ids a bridge may serve; empty when the body did not say.</summary>
        public IReadOnlyList<string> Known => ProblemStrings("known");
    }

    /// <summary>A device is added beside a home link by anybody but the account owner (403).</summary>
    /// <remarks>
    /// Codes <c>device_owner_only_beside_home_link</c>,
    /// <c>setup_session_owner_only_beside_home_link</c> and
    /// <c>device_identity_owner_only_beside_home_link</c>; read which on
    /// <see cref="ThalovantApiException.ErrorCode"/>.
    /// </remarks>
    public sealed class ThalovantOwnerOnlyBesideLinkException : ThalovantApiException
    {
        public ThalovantOwnerOnlyBesideLinkException(string message, int? statusCode = null, string? body = null, string? errorCode = null)
            : base(message, statusCode, body, errorCode)
        {
        }

        internal ThalovantOwnerOnlyBesideLinkException(string message, int statusCode, string body, JsonObject? problem)
            : base(message, statusCode, body, null, problem)
        {
        }

        /// <summary>The link that closes this, or null when the body did not say.</summary>
        public string? LinkClientId => ProblemString("link_client_id");
    }

    /// <summary>A hub's change would scale it out while it carries links (409 <c>hub_scale_out_breaks_links</c>).</summary>
    public sealed class ThalovantHubScaleOutBreaksLinksException : ThalovantApiException
    {
        public ThalovantHubScaleOutBreaksLinksException(string message, int? statusCode = null, string? body = null)
            : base(message, statusCode, body, ConnectionProblemCode.HubScaleOutBreaksLinks)
        {
        }

        internal ThalovantHubScaleOutBreaksLinksException(string message, int statusCode, string body, JsonObject? problem)
            : base(message, statusCode, body, null, problem)
        {
        }

        /// <summary>How many links the hub carries, or null when the body did not say.</summary>
        public int? Links =>
            ProblemMember("links") is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<int>(out var count)
                ? count
                : null;
    }

    /// <summary>An <c>Idempotency-Key</c> made something that has since been removed (409 <c>idempotency_key_spent</c>). Send the request again with a new key.</summary>
    public sealed class ThalovantIdempotencyKeySpentException : ThalovantApiException
    {
        public ThalovantIdempotencyKeySpentException(string message, int? statusCode = null, string? body = null)
            : base(message, statusCode, body, ConnectionProblemCode.IdempotencyKeySpent)
        {
        }

        internal ThalovantIdempotencyKeySpentException(string message, int statusCode, string body, JsonObject? problem)
            : base(message, statusCode, body, null, problem)
        {
        }
    }

    /// <summary>A setting is for a private hub only (422 <c>skill_config_private_hub_only</c>).</summary>
    public sealed class ThalovantPrivateHubOnlyException : ThalovantApiException
    {
        public ThalovantPrivateHubOnlyException(string message, int? statusCode = null, string? body = null)
            : base(message, statusCode, body, ConnectionProblemCode.SkillConfigPrivateHubOnly)
        {
        }

        internal ThalovantPrivateHubOnlyException(string message, int statusCode, string body, JsonObject? problem)
            : base(message, statusCode, body, null, problem)
        {
        }

        /// <summary>The refused settings by name; empty when the body did not say.</summary>
        public IReadOnlyList<string> Settings => ProblemStrings("settings");
    }

    /// <summary>A connection create was answered from an earlier request with the same key.</summary>
    /// <remarks>
    /// The connection exists, but its credentials were in the first answer only:
    /// the platform does not store them, so a replay carries none. The SDK does
    /// not hand back an identity it generated itself, because the platform
    /// issues the connection's real credentials. <see cref="Client"/> is the
    /// replayed resource (no credentials); download the identity from the
    /// owner's own session, or delete the connection and create it again with a
    /// new key.
    /// </remarks>
    public sealed class ThalovantCredentialsNotReplayedException : ThalovantException
    {
        /// <summary>The replayed connection resource, with no credentials.</summary>
        public JsonObject Client { get; }

        /// <summary>The connection's id, or null.</summary>
        public string? ClientId => JsonUtil.GetString(Client["id"]);

        public ThalovantCredentialsNotReplayedException(string message, JsonObject? client = null)
            : base(message)
        {
            Client = client ?? new JsonObject();
        }
    }

    /// <summary>
    /// One device sign-in poll found the person has not decided yet. Poll again
    /// after <see cref="Interval"/>.
    /// </summary>
    public sealed class ThalovantDeviceLoginPendingException : ThalovantApiException
    {
        /// <summary>
        /// How long to wait before the next poll, already five seconds longer for
        /// every <c>slow_down</c> the API has sent for this code (RFC 8628 §3.5).
        /// </summary>
        public TimeSpan Interval { get; }

        public ThalovantDeviceLoginPendingException(string message, TimeSpan interval, int? statusCode = null, string? body = null)
            : base(message, statusCode, body)
        {
            Interval = interval;
        }

        internal ThalovantDeviceLoginPendingException(string message, TimeSpan interval, int statusCode, string body, JsonObject? problem)
            : base(message, statusCode, body, null, problem)
        {
            Interval = interval;
        }
    }

    /// <summary>The browser device sign-in request was denied by the user.</summary>
    /// <remarks>
    /// A <see cref="ThalovantApiException"/> since 0.9.0, carrying the API's
    /// HTTP 400 answer: the refusal is the API's, like every other one.
    /// </remarks>
    public sealed class ThalovantDeviceAccessDeniedException : ThalovantApiException
    {
        public ThalovantDeviceAccessDeniedException(string message) : base(message)
        {
        }

        internal ThalovantDeviceAccessDeniedException(string message, int statusCode, string body, JsonObject? problem)
            : base(message, statusCode, body, null, problem)
        {
        }
    }

    /// <summary>The device sign-in code expired before it was approved.</summary>
    /// <remarks>
    /// A <see cref="ThalovantApiException"/> since 0.9.0, carrying the API's
    /// HTTP 400 answer.
    /// </remarks>
    public sealed class ThalovantDeviceCodeExpiredException : ThalovantApiException
    {
        public ThalovantDeviceCodeExpiredException(string message) : base(message)
        {
        }

        internal ThalovantDeviceCodeExpiredException(string message, int statusCode, string body, JsonObject? problem)
            : base(message, statusCode, body, null, problem)
        {
        }
    }

    /// <summary>The provided identity document is missing fields or unreadable.</summary>
    public sealed class ThalovantIdentityException : ThalovantException
    {
        public ThalovantIdentityException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// Implemented by every exception that means a wait ran out, whatever else it
    /// is: <see cref="ThalovantTimeoutException"/>, and
    /// <see cref="ThalovantAdmissionTimeoutException"/>, which is also a
    /// connection error. Catch with <c>when (error is IThalovantTimeout)</c>.
    /// </summary>
    public interface IThalovantTimeout
    {
    }

    /// <summary>The hub data-plane connection could not be established or was lost.</summary>
    public class ThalovantConnectionException : ThalovantException
    {
        public ThalovantConnectionException(string message) : base(message)
        {
        }

        public ThalovantConnectionException(string message, Exception innerException) : base(message, innerException)
        {
        }
    }

    /// <summary>The hub turned this connection's credentials away.</summary>
    /// <remarks>
    /// A hub closes the socket without a status for an access key it does not
    /// know, with 1008 for a malformed authorization, and aborts the Noise
    /// handshake for a wrong password; one that does not know the client's
    /// static key says so only by closing right after the handshake. None of
    /// those clears up on its own the way a dropped network does -- except that
    /// a connection just created is refused until its hub admits it, which is
    /// why <see cref="HubSession.RunAsync"/> retries refusals for a grace period
    /// before it throws this.
    /// </remarks>
    public class ThalovantHubRefusedException : ThalovantConnectionException
    {
        public ThalovantHubRefusedException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// The hub refused this client's own Noise key: it pinned a different one
    /// for this connection. A refusal, so code that catches
    /// <see cref="ThalovantHubRefusedException"/> still catches it.
    /// </summary>
    /// <remarks>
    /// A hub pins the first static key a connection presents and refuses any
    /// other for good, closing the link the moment the handshake that showed it
    /// ends. Two programs that read the same identity but keep their keys in
    /// different folders each present their own key, and whichever came second
    /// is locked out. No handshake can recover from this (XX shows the same key
    /// again), so <see cref="HubSession.RunAsync"/> stops on it at once. The fix
    /// is to pair again (a new connection pins afresh), or to share the key
    /// folder: give every program that reads this identity the same
    /// <see cref="HiveMindFileNoiseStore"/> directory, the one holding the key
    /// the hub trusts.
    /// </remarks>
    public sealed class ThalovantClientKeyRejectedException : ThalovantHubRefusedException
    {
        public ThalovantClientKeyRejectedException(string message, string? keyFolder = null, string? otherKeyFolder = null)
            : base(message)
        {
            KeyFolder = keyFolder;
            OtherKeyFolder = otherKeyFolder;
        }

        /// <summary>The folder this client's Noise key is in; null when its store is not a folder.</summary>
        public string? KeyFolder { get; }

        /// <summary>Where another program reading the same identity is likely to keep its key, when there is such a place.</summary>
        public string? OtherKeyFolder { get; }
    }

    /// <summary>
    /// The hub's Noise static key is not the one pinned for it: the hub was
    /// replaced, or something is standing in for it.
    /// </summary>
    /// <remarks>
    /// A connection error, not a refusal: retrying cannot change it, so
    /// <see cref="HubSession.RunAsync"/> stops at once. The SDK never replaces a
    /// pin itself; verify the hub's rotation before removing the saved pin.
    /// </remarks>
    public sealed class ThalovantHubKeyChangedException : ThalovantConnectionException
    {
        public ThalovantHubKeyChangedException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// A plain <c>ws://</c> hub address on another machine was not dialled: the
    /// access key travels in the address, and without TLS anyone on the path
    /// reads it. Nothing was sent.
    /// </summary>
    /// <remarks>
    /// A connection error, so code that catches
    /// <see cref="ThalovantConnectionException"/> still catches it, but one
    /// about the address, not the network: retrying cannot change it, so
    /// <see cref="HubSession.RunAsync"/> stops at once. Use a <c>wss://</c>
    /// address. On a network you trust, <see cref="ThalovantClient.AllowCleartext"/>
    /// (or <see cref="HiveMindWssTransport.AllowCleartext"/>) lets the link
    /// through. <c>ws://</c> to <c>localhost</c>, 127.0.0.0/8 or <c>::1</c>
    /// is never refused.
    /// </remarks>
    public sealed class ThalovantCleartextRefusedException : ThalovantConnectionException
    {
        /// <summary>The host that was not dialled. Never the key, the path or the query.</summary>
        public string Host { get; }

        /// <summary>Builds the refusal for <paramref name="host"/>; the message names the host and nothing else of the address.</summary>
        /// <param name="host">The host of the refused address, without userinfo, port, path or query.</param>
        public ThalovantCleartextRefusedException(string host)
            : base($"Refusing ws:// to {host}: the access key would travel unencrypted. "
                + "Use wss://, or set AllowCleartext = true if you trust this network.")
        {
            Host = host;
        }
    }

    /// <summary>
    /// A hub has not admitted a new connection within the wait. Both a connection
    /// error and a timeout (<see cref="IThalovantTimeout"/>): the connection
    /// exists and may still be admitted, so waiting longer, or connecting later,
    /// can succeed.
    /// </summary>
    public sealed class ThalovantAdmissionTimeoutException : ThalovantConnectionException, IThalovantTimeout
    {
        /// <summary>How long the wait lasted.</summary>
        public TimeSpan Timeout { get; }

        public ThalovantAdmissionTimeoutException(string message, TimeSpan timeout) : base(message)
        {
            Timeout = timeout;
        }
    }

    /// <summary>
    /// The operation that admits a new connection failed or timed out on the
    /// platform, or the API refused the wait itself.
    /// </summary>
    public sealed class ThalovantAdmissionFailedException : ThalovantConnectionException
    {
        /// <summary>The operation's own <c>error_code</c>, when the platform failed it; null when the API refused the wait.</summary>
        public string? ErrorCode { get; }

        /// <summary>
        /// The API's refusal of the wait itself, with its status, code, detail and
        /// problem; null when it was the platform that failed the operation.
        /// </summary>
        public ThalovantApiException? ApiError => InnerException as ThalovantApiException;

        /// <summary>The HTTP status of the API's refusal; null when the platform failed the operation.</summary>
        public int? StatusCode => ApiError?.StatusCode;

        public ThalovantAdmissionFailedException(string message, string? errorCode = null) : base(message)
        {
            ErrorCode = errorCode;
        }

        public ThalovantAdmissionFailedException(string message, string? errorCode, Exception innerException)
            : base(message, innerException)
        {
            ErrorCode = errorCode;
        }
    }

    /// <summary>The hub reported a runtime failure while handling a request.</summary>
    public class ThalovantRuntimeException : ThalovantException
    {
        public ThalovantRuntimeException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// The numbers behind a refusal that is a spent allowance, not a policy.
    /// <para>
    /// The intent-quota policy denies with <c>intent_quota_exceeded</c> and
    /// sends which counter ran out (<c>daily</c>, <c>monthly</c>), what it
    /// allows, how much was used, and how many seconds until it resets.
    /// Without them a caller can only say "refused", which is what an app
    /// showed somebody who had simply used up the day.
    /// </para>
    /// </summary>
    public sealed class ThalovantQuota
    {
        public ThalovantQuota(string period, long limit, long used, long resetAfter)
        {
            Period = period;
            Limit = limit;
            Used = used;
            ResetAfter = resetAfter;
        }

        /// <summary>The counter that ran out, as the hub names it.</summary>
        public string Period { get; }

        /// <summary>What that counter allows in its period.</summary>
        public long Limit { get; }

        /// <summary>How much of it was used.</summary>
        public long Used { get; }

        /// <summary>Seconds until the counter resets, or 0 when the hub did not say.</summary>
        public long ResetAfter { get; }
    }

    /// <summary>
    /// The hub refused a message, the instant it did.
    /// <para>
    /// Three different things arrive as <c>hive.policy.denied</c>, and each
    /// needs something different said about it: an allow-list refusal
    /// (<c>acl_disallowed_type</c>, with <see cref="Allowed"/>), a spent
    /// allowance (<c>intent_quota_exceeded</c>, with <see cref="Quota"/>), and
    /// a hub whose agent bus is down (<c>backend_unavailable</c>), which
    /// nothing the caller does will fix.
    /// </para>
    /// </summary>
    public sealed class ThalovantPolicyDeniedException : ThalovantRuntimeException
    {
        /// <summary>The hub's code for a refusal that is a spent quota, not a policy.</summary>
        public const string QuotaExceededCode = "intent_quota_exceeded";

        /// <summary>The hub's code for a refusal because its own agent bus is down.</summary>
        public const string BackendUnavailableCode = "backend_unavailable";

        /// <summary>The message type the hub refused, for example <c>recognizer_loop:utterance</c>.</summary>
        public string DeniedType { get; }

        /// <summary>The hub's machine-readable code; empty when absent.</summary>
        public string Code { get; }

        /// <summary>The hub's human-readable reason; empty when absent.</summary>
        public string Reason { get; }

        /// <summary>
        /// The message types the connection is allowed to publish, as the hub
        /// listed them: non-empty string entries, trimmed. Anything else the
        /// hub put in the list is not a message type and is dropped.
        /// </summary>
        public IReadOnlyList<string> Allowed { get; }

        /// <summary>The numbers behind a spent allowance; null for any other refusal.</summary>
        public ThalovantQuota? Quota { get; }

        public ThalovantPolicyDeniedException(
            string deniedType,
            string? code = null,
            string? reason = null,
            IReadOnlyList<string>? allowed = null,
            ThalovantQuota? quota = null)
            : base(Describe(deniedType, code, reason, quota))
        {
            DeniedType = deniedType;
            Code = code ?? "";
            Reason = reason ?? "";
            Allowed = allowed ?? Array.Empty<string>();
            Quota = quota;
        }

        private static string Describe(string deniedType, string? code, string? reason, ThalovantQuota? quota)
        {
            // Advice follows the kind of refusal. Telling somebody who used up
            // their day to "allow this connection to publish
            // recognizer_loop:utterance" sent them to a page that could not help.
            if (quota != null)
            {
                if (quota.Limit == 0 && quota.Used == 0 && quota.ResetAfter == 0 && quota.Period.Length == 0)
                {
                    // Refused on a quota, with none of the numbers. "All
                    // questions used" would be inventing one.
                    return $"The hub refused '{deniedType}': a quota has run out.";
                }
                var used = quota.Limit > 0 ? $"{quota.Used} of {quota.Limit}" : "all";
                var period = quota.Period.Length > 0 ? $" {quota.Period}" : "";
                var resets = quota.ResetAfter > 0 ? $"; it resets in {quota.ResetAfter}s" : "";
                return $"The hub refused '{deniedType}': {used}{period} questions used{resets}.";
            }
            if (code == BackendUnavailableCode)
            {
                var detail = !string.IsNullOrEmpty(reason) ? $": {reason}" : "";
                return $"The hub could not reach its assistant{detail}. Try again shortly.";
            }
            var fallback = !string.IsNullOrEmpty(reason) ? reason
                : !string.IsNullOrEmpty(code) ? code
                : "refused by the hub's policy";
            return $"The hub refused '{deniedType}': {fallback}. Allow this connection to publish "
                + $"'{deniedType}' in the dashboard's connection settings.";
        }

        /// <summary>
        /// Builds the exception from a <c>hive.policy.denied</c> event. The
        /// policy's own detail rides nested under <c>data.data</c>
        /// (hivemind-core <c>_send_policy_denied</c>).
        /// </summary>
        public static ThalovantPolicyDeniedException FromEvent(ThalovantEvent busEvent)
        {
            var data = busEvent.Data;
            var allowed = new List<string>();
            var inner = JsonUtil.AsObject(data["data"]) as JsonObject;
            if (inner?["allowed"] is JsonArray listed)
            {
                foreach (var item in listed)
                {
                    // Non-empty string entries, trimmed -- the platform
                    // contract's wording. A number or a null in the list is not
                    // a message type, and stringifying one would put "3" or
                    // "null" in front of an operator reading which types to
                    // allow; a blank one names nothing at all.
                    if (JsonUtil.GetString(item)?.Trim() is string type && type.Length > 0)
                    {
                        allowed.Add(type);
                    }
                }
            }
            var code = JsonUtil.OptionalString(data["code"]);
            ThalovantQuota? quota = null;
            if (code == QuotaExceededCode)
            {
                quota = new ThalovantQuota(
                    JsonUtil.OptionalString(inner?["period"]) ?? "",
                    WholeCount(inner?["limit"]),
                    WholeCount(inner?["used"]),
                    WholeCount(inner?["reset_after"]));
            }
            return new ThalovantPolicyDeniedException(
                JsonUtil.OptionalString(data["denied_type"]) ?? "",
                code,
                JsonUtil.OptionalString(data["reason"]),
                allowed,
                quota);
        }

        /// <summary>
        /// A whole, non-negative count from the wire, or 0: never a bool, never
        /// a guess. A negative limit, usage or reset time is not something a
        /// policy can mean, and passing one through would have an app say
        /// "-1 of -5 questions used".
        /// </summary>
        private static long WholeCount(JsonNode? value)
        {
            var whole = ReadWhole(value);
            return whole >= 0 && whole <= MaxCount ? whole : 0;
        }

        /// <summary>
        /// The largest count the wire can carry, being the largest whole number
        /// every JSON decoder holds exactly. Above it a decoder backed by a
        /// double can no longer tell one whole number from the next, so two
        /// SDKs would report different allowances for the same denial -- and a
        /// count nobody can agree on is worse than none.
        /// </summary>
        internal const long MaxCount = (1L << 53) - 1;

        /// <summary>Reads the number out of whatever shape holds it; the range is WholeCount's.</summary>
        private static long ReadWhole(JsonNode? value)
        {
            if (value is not JsonValue node) return 0;
            // Every numeric shape a JsonValue can hold: TryGetValue<T> does not
            // coerce, so one built in code from an int, a uint, a decimal or a
            // float answers only its own T -- and reading only long made a
            // quota assembled in memory come back as zeros. Whole,
            // and inside a signed 64-bit integer, which is as far as this can
            // read; WholeCount then applies the count rule's own ceiling.
            if (node.TryGetValue<long>(out var number)) return Math.Max(number, 0);
            if (node.TryGetValue<int>(out var small)) return Math.Max((long)small, 0);
            if (node.TryGetValue<uint>(out var unsignedSmall)) return unsignedSmall;
            if (node.TryGetValue<ulong>(out var unsigned)) return unsigned <= long.MaxValue ? (long)unsigned : 0;
            if (node.TryGetValue<byte>(out var byteValue)) return byteValue;
            if (node.TryGetValue<short>(out var shortValue)) return Math.Max((long)shortValue, 0);
            if (node.TryGetValue<decimal>(out var exact))
            {
                return exact == Math.Truncate(exact) && exact >= 0 && exact <= long.MaxValue ? (long)exact : 0;
            }
            if (node.TryGetValue<double>(out var real)) return WholeInRange(real);
            if (node.TryGetValue<float>(out var single)) return WholeInRange(single);
            if (node.TryGetValue<string>(out var text) && long.TryParse(text.Trim(), out var parsed))
            {
                return Math.Max(parsed, 0);
            }
            return 0;
        }

        /// <summary>
        /// 2^63, the first whole double past a long. <c>long.MaxValue</c> is not a
        /// double, and comparing against it rounds it up to exactly this value,
        /// so <c>value &lt;= long.MaxValue</c> let 2^63 itself reach the cast,
        /// whose result C# leaves unspecified (long.MinValue on x64 before
        /// .NET 9, long.MaxValue where the conversion saturates).
        /// </summary>
        private const double PastLong = 9223372036854775808d;

        /// <summary>A whole, non-negative double that fits in a long, or 0.</summary>
        internal static long WholeInRange(double value) =>
            !double.IsNaN(value) && !double.IsInfinity(value) && value == Math.Truncate(value)
                && value >= 0 && value < PastLong
                ? (long)value
                : 0;

    }

    /// <summary>
    /// The hub understood a question and has nothing for it.
    /// <para>
    /// <c>ovos.intent.unmatched</c> (<c>complete_intent_failure</c> from older
    /// hubs) is neither a refusal nor a fault: nothing went wrong, the question
    /// is outside what this hub can do. As a bare runtime error a caller could
    /// only report that something failed.
    /// </para>
    /// </summary>
    public sealed class ThalovantUnansweredException : ThalovantRuntimeException
    {
        /// <summary>The hub's own words, when it sent any.</summary>
        public string Said { get; }

        public ThalovantUnansweredException(string? said = null)
            : base(string.IsNullOrEmpty(said) ? "The hub has no skill that answers this." : said!)
        {
            Said = said ?? "";
        }
    }

    /// <summary>
    /// The hub did not respond within the allotted time.
    /// <see cref="ThalovantNoReplyException"/> derives from it, for an ask the
    /// hub finished without speaking.
    /// </summary>
    public class ThalovantTimeoutException : ThalovantException, IThalovantTimeout
    {
        public ThalovantTimeoutException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// The hub finished an ask and spoke nothing: it said the request was handled
    /// (<c>ovos.utterance.handled</c> for <see cref="ThalovantClient.AskAsync"/>,
    /// <c>hive.query.complete</c> for <see cref="ThalovantClient.QueryAsync"/>)
    /// with no speech and no failure. A "stop", or a command that only acts, ends
    /// this way.
    /// <para>
    /// It stays a <see cref="ThalovantTimeoutException"/>, so code written before
    /// it keeps working, and <see cref="HubSession"/> keeps its link on it. A hub
    /// that never says it finished is never this: with no speech and no failure
    /// event, the deadline is a plain <see cref="ThalovantTimeoutException"/>.
    /// </para>
    /// </summary>
    public sealed class ThalovantNoReplyException : ThalovantTimeoutException
    {
        public ThalovantNoReplyException(string message) : base(message)
        {
        }
    }

    /// <summary>The requested data-plane protocol is not usable with this identity or SDK.</summary>
    public sealed class ThalovantUnsupportedProtocolException : ThalovantException
    {
        public ThalovantUnsupportedProtocolException(string message) : base(message)
        {
        }
    }
}
