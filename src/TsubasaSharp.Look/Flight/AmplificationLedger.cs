using System.Net;

namespace TsubasaSharp.Look;

/// <summary>Byte-based anti-amplification account for one unverified source.</summary>
public interface IAmplificationLedger
{
    void AccountReceived(int datagramBytes);
    bool TryAccountSend(int datagramBytes);
}

/// <summary>
/// Per-address QUIC anti-amplification ledger: total sent UDP payload bytes may
/// never exceed three times total received UDP payload bytes. Accounting is in
/// whole datagrams; a denied send changes nothing, so callers send only a prefix.
/// </summary>
public sealed class AmplificationLedger : IAmplificationLedger
{
    public const int AmplificationFactor = 3;
    private long _received;
    private long _sent;

    public long ReceivedBytes => Interlocked.Read(ref _received);
    public long SentBytes => Interlocked.Read(ref _sent);

    /// <summary>Bytes that could still be sent right now (snapshot; concurrent sends may reduce it).</summary>
    public long RemainingBudget
    {
        get
        {
            long received = Interlocked.Read(ref _received);
            long sent = Interlocked.Read(ref _sent);
            long remaining = received * AmplificationFactor - sent;
            return remaining > 0 ? remaining : 0;
        }
    }

    public void AccountReceived(int datagramBytes)
    {
        if (datagramBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(datagramBytes), datagramBytes, "A received datagram must have a positive byte length.");
        Interlocked.Add(ref _received, datagramBytes);
    }

    public bool TryAccountSend(int datagramBytes)
    {
        if (datagramBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(datagramBytes), datagramBytes, "A sent datagram must have a positive byte length.");

        while (true)
        {
            long received = Interlocked.Read(ref _received);
            long sent = Interlocked.Read(ref _sent);
            long budget = checked(received * AmplificationFactor);
            if (datagramBytes > budget - sent)
                return false;
            if (Interlocked.CompareExchange(ref _sent, sent + datagramBytes, sent) == sent)
                return true;
        }
    }
}

/// <summary>Keeps ledgers separated by unverified source IP address (ports share one bucket).</summary>
public sealed class AmplificationLedgerBook
{
    private readonly object _gate = new();
    private readonly Dictionary<IPAddress, AmplificationLedger> _ledgers = new();

    public AmplificationLedger ForSource(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        lock (_gate)
        {
            if (!_ledgers.TryGetValue(address, out AmplificationLedger? ledger))
            {
                ledger = new AmplificationLedger();
                _ledgers.Add(address, ledger);
            }
            return ledger;
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
                return _ledgers.Count;
        }
    }
}
