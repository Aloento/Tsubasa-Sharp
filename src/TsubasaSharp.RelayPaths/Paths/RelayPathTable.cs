namespace TsubasaSharp.RelayPaths;

/// <summary>
/// Tracks the endpoint and newest authenticated counter of one path. A relay may learn a
/// new path's source only by calling ObserveAuthenticated; path zero may start with the
/// handshake pair. Overtaken packets cannot move an endpoint. The caller supplies only
/// packets that passed authentication and replay admission.
/// </summary>
public sealed class RelayPathState
{
    public RelayPathState(int index, RelayEndpoint? handshakeEndpoint = null)
    {
        if ((uint)index >= RelayWireConstants.MaxPaths) throw new ArgumentOutOfRangeException(nameof(index));
        Index = index;
        Endpoint = handshakeEndpoint;
    }

    public int Index { get; }
    public RelayEndpoint? Endpoint { get; private set; }
    public RelayCounter? High { get; private set; }
    public bool HasHigh => High is not null;
    public bool IsOpen => Endpoint is not null;

    public RelayPathUpdate ObserveAuthenticated(RelayEndpoint source, RelayCounter counter)
    {
        if (counter.Path != Index) throw new ArgumentException("The counter belongs to another path.", nameof(counter));
        if (High is RelayCounter current && counter.Raw <= current.Raw)
        {
            return new RelayPathUpdate(false, RelayPathMovement.None);
        }

        High = counter;
        if (Endpoint is null)
        {
            Endpoint = source;
            return new RelayPathUpdate(true, RelayPathMovement.New);
        }

        RelayEndpoint previous = Endpoint.Value;
        if (!previous.SameAddress(source))
        {
            Endpoint = source;
            return new RelayPathUpdate(true, RelayPathMovement.Far);
        }

        if (previous.Port != source.Port)
        {
            Endpoint = source;
            return new RelayPathUpdate(true, RelayPathMovement.Near);
        }

        return new RelayPathUpdate(true, RelayPathMovement.None);
    }
}

public sealed class RelayPathTable
{
    private readonly RelayPathState[] _paths = new RelayPathState[RelayWireConstants.MaxPaths];

    public RelayPathTable(RelayEndpoint? handshakeEndpoint = null)
    {
        for (int i = 0; i < _paths.Length; i++)
        {
            _paths[i] = new RelayPathState(i, i == 0 ? handshakeEndpoint : null);
        }
    }

    public RelayPathState this[int path]
    {
        get
        {
            if ((uint)path >= RelayWireConstants.MaxPaths) throw new ArgumentOutOfRangeException(nameof(path));
            return _paths[path];
        }
    }

    public RelayPathUpdate ObserveAuthenticated(int path, RelayEndpoint source, RelayCounter counter)
        => this[path].ObserveAuthenticated(source, counter);

    public int OpenPathCount => _paths.Count(path => path.IsOpen);
}