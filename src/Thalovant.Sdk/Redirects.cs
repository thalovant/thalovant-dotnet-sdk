using System;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Thalovant
{
    /// <summary>
    /// Whether the transport at the end of a chain of HTTP handlers follows a
    /// redirect by itself. A request that carries a token or a password is only
    /// sent when it is known not to: a 307 or 308 repeats the request, body
    /// included, at whatever address the answer names.
    /// </summary>
    internal static class HandlerRedirects
    {
        /// <summary>
        /// Switches automatic redirects off on the transport <paramref name="handler"/>
        /// ends in, and returns null once they are known to be off. Otherwise
        /// the reason, as a sentence that names the handler's type and nothing
        /// of a request.
        /// </summary>
        /// <remarks>
        /// A <see cref="DelegatingHandler"/> is followed to its inner handler.
        /// One with no inner handler is the end of the chain: it answers by
        /// itself or fails, so it is asked like any other transport.
        /// The transport says what it does through a public <c>bool</c>
        /// property: <c>AllowAutoRedirect</c> (<see cref="HttpClientHandler"/>,
        /// <c>SocketsHttpHandler</c>, the Android and Apple handlers, or a
        /// handler of the caller's that declares it) or <c>AutomaticRedirection</c>
        /// (<c>WinHttpHandler</c>). A handler with neither cannot be asked, so
        /// it is not trusted. What a handler written by the caller does by hand
        /// with a 3xx it received is beyond this check.
        /// </remarks>
        internal static string? TurnOff(HttpMessageHandler? handler)
        {
            for (var depth = 0; handler is DelegatingHandler delegating && delegating.InnerHandler != null; depth++)
            {
                if (depth == 64) return "its chain of handlers does not end";
                handler = delegating.InnerHandler;
            }
            if (handler is null) return "there is no handler";
            if (handler is HttpClientHandler client)
            {
                if (!client.AllowAutoRedirect) return null;
                try
                {
                    client.AllowAutoRedirect = false;
                }
                catch (InvalidOperationException)
                {
                    // It has sent a request already and takes no more settings.
                }
                return client.AllowAutoRedirect ? StillOn(client, "AllowAutoRedirect") : null;
            }
#if NET8_0_OR_GREATER
            if (handler is SocketsHttpHandler sockets)
            {
                if (!sockets.AllowAutoRedirect) return null;
                try
                {
                    sockets.AllowAutoRedirect = false;
                }
                catch (InvalidOperationException)
                {
                }
                return sockets.AllowAutoRedirect ? StillOn(sockets, "AllowAutoRedirect") : null;
            }
#endif
            foreach (var name in new[] { "AllowAutoRedirect", "AutomaticRedirection" })
            {
                var property = handler.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (property is null || property.PropertyType != typeof(bool) || !property.CanRead
                    || property.GetIndexParameters().Length != 0)
                {
                    continue;
                }
                if (!Reads(property, handler)) return null;
                if (property.CanWrite && property.SetMethod is { IsPublic: true })
                {
                    try
                    {
                        property.SetValue(handler, false);
                    }
                    catch (Exception exception) when (exception is TargetInvocationException || exception is InvalidOperationException)
                    {
                    }
                }
                return Reads(property, handler) ? StillOn(handler, name) : null;
            }
            return handler is DelegatingHandler
                ? $"{Name(handler)} has no InnerHandler, and no AllowAutoRedirect property that says it follows none by itself"
                : $"{Name(handler)} has no AllowAutoRedirect property that says it follows none";
        }

        /// <summary>The property's value; a getter that throws counts as "on".</summary>
        private static bool Reads(PropertyInfo property, HttpMessageHandler handler)
        {
            try
            {
                return property.GetValue(handler) is bool on ? on : true;
            }
            catch (TargetInvocationException)
            {
                return true;
            }
        }

        private static string StillOn(HttpMessageHandler handler, string property) =>
            $"{Name(handler)} has {property} on and it could not be switched off; set it to false before the handler's first request";

        private static string Name(HttpMessageHandler handler) => handler.GetType().Name;
    }

    /// <summary>
    /// Opens a <see cref="ClientWebSocket"/> without following a redirect of
    /// its request. The request's address holds the hub access key, and the
    /// client that follows a redirect goes on to shake hands with whatever
    /// address the answer names.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="ClientWebSocket"/> has no redirect option. On .NET (Core 3.0
    /// and every later version) it sends its request through a
    /// <c>SocketsHttpHandler</c> it makes itself, with automatic redirects on.
    /// Since .NET 7 it can be given the handler to use instead
    /// (<c>ConnectAsync(Uri, HttpMessageInvoker, CancellationToken)</c>), and
    /// that is what is done here, with automatic redirects off. The 3xx is then
    /// the answer to the request, and the connect fails.
    /// </para>
    /// <para>
    /// The <c>netstandard2.1</c> build cannot name that method, so it looks for
    /// it. Unity's class library (Mono, <see cref="Environment.Version"/> 4.x)
    /// has no such method and needs none: its <see cref="ClientWebSocket"/>
    /// opens its own socket and fails on any answer that is not
    /// <c>HTTP/1.1 101</c>. .NET Core 3.x, .NET 5 and .NET 6 follow a redirect
    /// and have no such method: there the connect is refused before anything
    /// is sent.
    /// </para>
    /// </remarks>
    internal static class WebSocketDial
    {
        /// <summary><c>ClientWebSocket.ConnectAsync(Uri, HttpMessageInvoker, CancellationToken)</c>, where the runtime has it (.NET 7 and later).</summary>
        private static readonly Lazy<MethodInfo?> InvokerConnect = new Lazy<MethodInfo?>(() => typeof(ClientWebSocket).GetMethod(
            "ConnectAsync", new[] { typeof(Uri), typeof(HttpMessageInvoker), typeof(CancellationToken) }));

        /// <summary>What <c>Options.Proxy</c> holds on a socket nobody touched: it stands for the system's proxy.</summary>
        private static readonly Lazy<IWebProxy?> UntouchedProxy = new Lazy<IWebProxy?>(() =>
        {
            using var untouched = new ClientWebSocket();
            return untouched.Options.Proxy;
        });

        /// <summary>What a refused redirect says. Without the address it names, which can repeat the access key.</summary>
        internal static string RedirectRefused(int status) =>
            $"The hub's address answered the WebSocket request with a redirect (HTTP {status.ToString(System.Globalization.CultureInfo.InvariantCulture)}), "
            + "which is not followed. Use the hub's own address.";

        /// <summary>Whether this runtime can be given the handler a WebSocket request goes through.</summary>
        internal static bool HasInvokerConnect => InvokerConnect.Value != null;

        /// <summary>
        /// Whether a runtime's <see cref="ClientWebSocket"/> sends its request
        /// through an HTTP handler that follows redirects. Every .NET does
        /// (<see cref="Environment.Version"/> 3.x, then 5 and later); the Mono
        /// class library Unity ships reports 4.x and opens its own socket.
        /// </summary>
        internal static bool RuntimeFollowsRedirects(Version runtime) => runtime.Major != 4;

        /// <summary>Connects <paramref name="socket"/> to <paramref name="url"/>; a redirect is the answer, never a new address to dial.</summary>
        internal static Task ConnectAsync(ClientWebSocket socket, Uri url, CancellationToken cancellationToken)
        {
#if NET8_0_OR_GREATER
            // In a browser the socket is the browser's own, which fails on a
            // redirect by itself, and there is no handler to make.
            if (OperatingSystem.IsBrowser()) return socket.ConnectAsync(url, cancellationToken);
            return ConnectDirectAsync(socket, url, cancellationToken);
#else
            if (HasInvokerConnect) return ConnectByReflectionAsync(socket, url, cancellationToken);
            if (RuntimeFollowsRedirects(Environment.Version))
            {
                throw new ThalovantConnectionException(
                    $"This .NET runtime ({Environment.Version}) follows a redirect of the WebSocket request, which holds the access key, "
                    + "and has no way to stop it. Run the app on .NET 8 or later.");
            }
            return socket.ConnectAsync(url, cancellationToken);
#endif
        }

#if NET8_0_OR_GREATER
        private static async Task ConnectDirectAsync(ClientWebSocket socket, Uri url, CancellationToken cancellationToken)
        {
            // As the handler the runtime makes for a WebSocket, but for the redirects:
            // the connection becomes the socket and is never pooled, and no cookie is kept.
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.Zero,
                UseCookies = false,
            };
            var (useProxy, proxy) = TakeProxy(socket.Options);
            handler.UseProxy = useProxy;
            if (proxy != null) handler.Proxy = proxy;
            // Disposing the handler leaves the connection the socket now owns alone.
            using var invoker = new HttpMessageInvoker(handler);
            await socket.ConnectAsync(url, invoker, cancellationToken).ConfigureAwait(false);
        }
#endif

        /// <summary>
        /// The same connect for a build that cannot name the method
        /// (<c>netstandard2.1</c> on .NET 7 or later). Compiled for every
        /// target so that the tests, which run on .NET 8 and 9, can run it.
        /// </summary>
        internal static async Task ConnectByReflectionAsync(ClientWebSocket socket, Uri url, CancellationToken cancellationToken)
        {
            var connect = InvokerConnect.Value
                ?? throw new ThalovantConnectionException("This .NET runtime cannot be given the handler of a WebSocket request.");
            var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            var (useProxy, proxy) = TakeProxy(socket.Options);
            handler.UseProxy = useProxy;
            if (proxy != null) handler.Proxy = proxy;
            using var invoker = new HttpMessageInvoker(handler);
            Task connecting;
            try
            {
                connecting = (Task)connect.Invoke(socket, new object[] { url, invoker, cancellationToken })!;
            }
            catch (TargetInvocationException wrapped) when (wrapped.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(wrapped.InnerException).Throw();
                throw;
            }
            await connecting.ConfigureAwait(false);
        }

        /// <summary>
        /// The socket's proxy choice, for the handler that now sends its
        /// request: none (null), the system's (what an untouched socket holds)
        /// or one of the caller's. The last is taken off the socket, which
        /// refuses a handler together with a proxy of its own.
        /// </summary>
        private static (bool UseProxy, IWebProxy? Proxy) TakeProxy(ClientWebSocketOptions options)
        {
            var proxy = options.Proxy;
            if (proxy is null) return (false, null);
            if (ReferenceEquals(proxy, UntouchedProxy.Value)) return (true, null);
            options.Proxy = null;
            return (true, proxy);
        }
    }
}
