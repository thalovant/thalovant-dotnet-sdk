using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace Thalovant.Sdk.Tests;

/// <summary>
/// A way to a hub on this machine that can fall silent: the connections it has
/// stay open and carry nothing more, and new ones work. That is what a change of
/// network leaves of a link.
/// </summary>
internal sealed class SilencingProxy : IDisposable
{
    private sealed class Pair
    {
        internal volatile bool Silent;
        internal volatile bool Stalled;
        internal TcpClient Near = null!;
        internal TcpClient Far = null!;
    }

    private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
    private readonly List<Pair> _pairs = new List<Pair>();
    private readonly int _hub;

    internal SilencingProxy(int hub)
    {
        _hub = hub;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptAsync);
    }

    internal int Port { get; }

    /// <summary>Carries nothing more on the connections there are now, and closes none.</summary>
    internal void Silence()
    {
        lock (_pairs)
        {
            foreach (var pair in _pairs) pair.Silent = true;
        }
    }

    /// <summary>Takes nothing more on the connections there are now, so what is written to them piles up.</summary>
    internal void Stall()
    {
        lock (_pairs)
        {
            foreach (var pair in _pairs) pair.Stalled = true;
        }
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var pair = new Pair { Near = await _listener.AcceptTcpClientAsync(), Far = new TcpClient() };
                lock (_pairs) _pairs.Add(pair);
                await pair.Far.ConnectAsync(IPAddress.Loopback, _hub);
                _ = CarryAsync(pair, pair.Near, pair.Far);
                _ = CarryAsync(pair, pair.Far, pair.Near);
            }
        }
        catch (Exception)
        {
            // The test is over.
        }
    }

    private static async Task CarryAsync(Pair pair, TcpClient from, TcpClient to)
    {
        try
        {
            var buffer = new byte[65536];
            int read;
            while ((read = await from.GetStream().ReadAsync(buffer)) > 0)
            {
                if (pair.Stalled) return;
                if (!pair.Silent) await to.GetStream().WriteAsync(buffer.AsMemory(0, read));
            }
            if (!pair.Silent) to.Close();
        }
        catch (Exception)
        {
            // One end is gone.
        }
    }

    public void Dispose()
    {
        _listener.Stop();
        lock (_pairs)
        {
            foreach (var pair in _pairs)
            {
                pair.Near.Close();
                pair.Far.Close();
            }
        }
    }
}
