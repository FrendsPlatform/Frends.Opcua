using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Opc.Ua.Client;

namespace Frends.Opcua.Read.Helpers;

/// <summary>
/// A disposable wrapper around an OPC UA <see cref="ISession"/> that closes
/// and disposes the session when it goes out of scope.
/// </summary>
internal sealed class OpcUaSession : IAsyncDisposable
{
    private readonly List<IDisposable> resources;

    internal OpcUaSession(ISession session, List<IDisposable> resources)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        this.resources = resources;
    }

    internal ISession Session { get; }

    /// <summary>
    /// Disposes the session object.
    /// </summary>
    /// <returns>A completed once the session has been closed and disposed.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Session.Connected)
            await Session.CloseAsync(default).ConfigureAwait(false);

        Session.Dispose();
        resources.ForEach(r => r.Dispose());
    }
}
