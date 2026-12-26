using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

public sealed class FakeTcpSynTokenTests
{
    private static readonly DateTimeOffset Epoch = DateTimeOffset.FromUnixTimeSeconds(1_780_000_020);

    private static byte[] FixedPsk(byte offset = 0)
    {
        byte[] psk = new byte[32];
        for (int i = 0; i < psk.Length; i++) psk[i] = (byte)(i + offset);
        return psk;
    }

    private static byte[] ReferenceKey(byte[] psk)
    {
        byte[] input = [.."tsubasa fake-TCP SYN"u8, 1];
        return HMACSHA256.HashData(psk, input);
    }

    private static uint ReferenceToken(byte[] key, long minute, ushort nonce)
    {
        byte[] input = new byte[10];
        BinaryPrimitives.WriteInt64BigEndian(input, minute);
        BinaryPrimitives.WriteUInt16BigEndian(input.AsSpan(8), nonce);
        byte[] mac = HMACSHA256.HashData(key, input);
        return ((uint)nonce << 16) | BinaryPrimitives.ReadUInt16BigEndian(mac);
    }

    private static IPEndPoint Peer(string address, int port) => new(IPAddress.Parse(address), port);

    [Fact]
    public void DeriveKey_MatchesSingleBlockHkdfExpand()
    {
        byte[] psk = FixedPsk(11);
        byte[] key = FakeTcpSynToken.DeriveKey(psk);
        Assert.Equal(32, FakeTcpSynToken.KeySize);
        Assert.Equal(ReferenceKey(psk), key);
        Assert.NotEqual(psk, key);
        Assert.Equal(FakeTcpSynToken.KeySize, key.Length);
        Assert.Throws<ArgumentException>(() => FakeTcpSynToken.DeriveKey(new byte[16]));
        Assert.Throws<ArgumentException>(() => FakeTcpSynToken.Compute(new byte[16], 1, 2));
    }

    [Fact]
    public void Compute_PutsNonceInHighHalf_AndHmacPrefixInLowHalf()
    {
        byte[] psk = FixedPsk(5);
        byte[] key = FakeTcpSynToken.DeriveKey(psk);
        long minute = Epoch.ToUnixTimeSeconds() / 60;
        ushort nonce = 0xBEEF;
        uint token = FakeTcpSynToken.Compute(key, minute, nonce);
        Assert.Equal(ReferenceToken(key, minute, nonce), token);
        Assert.Equal(nonce, (ushort)(token >> 16));
        Assert.Equal(ReferenceToken(key, minute, 0x0102), FakeTcpSynToken.Compute(key, minute, 0x0102));
        Assert.NotEqual(token, FakeTcpSynToken.Compute(key, minute + 1, nonce));
    }

    [Fact]
    public void CreateInitialSequenceNumber_UsesTimeMinuteAndExplicitNonce()
    {
        byte[] psk = FixedPsk(15);
        byte[] key = FakeTcpSynToken.DeriveKey(psk);
        long minute = Epoch.ToUnixTimeSeconds() / 60;
        uint token = FakeTcpSynToken.CreateInitialSequenceNumber(psk, Epoch, 0xCAFE);
        Assert.Equal(ReferenceToken(key, minute, 0xCAFE), token);
        Assert.True(FakeTcpSynToken.Validate(key, token, Epoch));
        Assert.True(FakeTcpSynToken.Validate(key, token, Epoch.AddSeconds(119)));
        Assert.False(FakeTcpSynToken.Validate(key, token, Epoch.AddSeconds(180)));
        Assert.False(FakeTcpSynToken.Validate(key, token, Epoch.AddSeconds(-180)));
        Assert.Equal(token, FakeTcpSynToken.CreateInitialSequenceNumber(psk, Epoch.AddSeconds(59), 0xCAFE));
        Assert.NotEqual(token, FakeTcpSynToken.CreateInitialSequenceNumber(psk, Epoch.AddSeconds(60), 0xCAFE));
    }

    [Fact]
    public void Validate_AcceptsMinusTwoToPlusTwoMinutes_AndZeroSkewOnlyCurrentMinute()
    {
        byte[] psk = FixedPsk(21);
        byte[] key = FakeTcpSynToken.DeriveKey(psk);
        DateTimeOffset exactMinute = DateTimeOffset.FromUnixTimeSeconds((Epoch.ToUnixTimeSeconds() / 60) * 60);
        uint token = FakeTcpSynToken.CreateInitialSequenceNumber(psk, exactMinute, 0x1234);
        Assert.Equal(token, FakeTcpSynToken.CreateInitialSequenceNumber(psk, exactMinute.AddSeconds(59), 0x1234));
        Assert.True(FakeTcpSynToken.Validate(key, token, exactMinute.AddSeconds(-120)));
        Assert.False(FakeTcpSynToken.Validate(key, token, exactMinute.AddSeconds(-121)));
        Assert.True(FakeTcpSynToken.Validate(key, token, exactMinute.AddSeconds(120)));
        Assert.True(FakeTcpSynToken.Validate(key, token, exactMinute.AddSeconds(179)));
        Assert.False(FakeTcpSynToken.Validate(key, token, exactMinute.AddSeconds(180)));
        Assert.True(FakeTcpSynToken.Validate(key, token, exactMinute.AddSeconds(59), 0));
        Assert.False(FakeTcpSynToken.Validate(key, token, exactMinute.AddSeconds(60), 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => FakeTcpSynToken.Validate(key, token, exactMinute, -1));
        uint changed = token ^ 1;
        Assert.False(FakeTcpSynToken.Validate(key, changed, exactMinute));
    }

    [Fact]
    public void CreateInitialSequenceNumber_RandomNonce_IsValidAndVaries()
    {
        byte[] psk = FixedPsk(25);
        byte[] key = FakeTcpSynToken.DeriveKey(psk);
        uint first = FakeTcpSynToken.CreateInitialSequenceNumber(psk, Epoch);
        Assert.True(FakeTcpSynToken.Validate(key, first, Epoch));
        HashSet<uint> tokens = [first];
        for (int i = 0; i < 8; i++)
        {
            uint next = FakeTcpSynToken.CreateInitialSequenceNumber(psk, Epoch);
            Assert.True(FakeTcpSynToken.Validate(key, next, Epoch));
            tokens.Add(next);
        }
        Assert.True(tokens.Count > 1);
    }

    [Fact]
    public void Gate_AdmitsValidTokenForOneEndpoint_RejectsOtherEndpointAndPort()
    {
        byte[] psk = FixedPsk(31);
        ManualTimeProvider time = new();
        DateTimeOffset now = time.GetUtcNow();
        uint token = FakeTcpSynToken.CreateInitialSequenceNumber(psk, now, 0x4040);
        FakeTcpSynGate gate = new(psk, time);
        IPEndPoint ipv4 = Peer("192.0.2.10", 40000);
        Assert.True(gate.Admit(token, ipv4));
        Assert.True(gate.Admit(token, ipv4));
        Assert.Equal(1, gate.UsedTokenCount);
        Assert.False(gate.Admit(token, Peer("192.0.2.10", 40001)));
        Assert.False(gate.Admit(token, Peer("192.0.2.11", 40000)));
        Assert.False(gate.Admit(token, Peer("2001:db8::10", 40000)));
        Assert.False(gate.Admit(token ^ 1, ipv4));
        Assert.Equal(1, gate.UsedTokenCount);
    }

    [Fact]
    public void Gate_AcceptsIndependentValidTokensFromBothFamilies()
    {
        byte[] psk = FixedPsk(35);
        ManualTimeProvider time = new();
        DateTimeOffset now = time.GetUtcNow();
        FakeTcpSynGate gate = new(psk, time);
        uint ipv4Token = FakeTcpSynToken.CreateInitialSequenceNumber(psk, now, 0x1111);
        uint ipv6Token = FakeTcpSynToken.CreateInitialSequenceNumber(psk, now, 0x2222);
        Assert.True(gate.Admit(ipv4Token, Peer("192.0.2.20", 41000)));
        Assert.True(gate.Admit(ipv6Token, Peer("2001:db8::20", 42000)));
        Assert.Equal(2, gate.UsedTokenCount);
        Assert.False(gate.Admit(ipv6Token, Peer("2001:db8::21", 42000)));
        Assert.True(gate.Admit(ipv6Token, Peer("2001:db8::20", 42000)));
    }

    [Fact]
    public void Gate_SupportsMultipleKeys_UpdateAndEmptyDeny()
    {
        byte[] first = FixedPsk(40);
        byte[] second = FixedPsk(55);
        ManualTimeProvider time = new();
        DateTimeOffset now = time.GetUtcNow();
        uint firstToken = FakeTcpSynToken.CreateInitialSequenceNumber(first, now, 0x0101);
        uint secondToken = FakeTcpSynToken.CreateInitialSequenceNumber(second, now, 0x0202);
        FakeTcpSynGate gate = new([first, second], time);
        Assert.False(gate.Admit(firstToken, Peer("192.0.2.30", 1), now.AddSeconds(300)));
        Assert.True(gate.Admit(firstToken, Peer("192.0.2.30", 1)));
        Assert.True(gate.Admit(secondToken, Peer("192.0.2.31", 2)));
        gate.UpdateKeys([second]);
        uint newFirst = FakeTcpSynToken.CreateInitialSequenceNumber(first, now, 0x0303);
        Assert.False(gate.Admit(newFirst, Peer("192.0.2.32", 3)));
        gate.UpdateKeys([]);
        uint newSecond = FakeTcpSynToken.CreateInitialSequenceNumber(second, now, 0x0404);
        Assert.False(gate.Admit(newSecond, Peer("192.0.2.33", 4)));
        gate.UpdateKeys([first]);
        Assert.True(gate.Admit(newFirst, Peer("192.0.2.34", 5)));
        Assert.Throws<ArgumentException>(() => gate.UpdateKeys([new byte[31]]));
        Assert.Throws<ArgumentException>(() => new FakeTcpSynGate(new byte[31]));
        Assert.Throws<ArgumentNullException>(() => new FakeTcpSynGate([null!]));
    }

    [Fact]
    public void Gate_PrunesReplayRecordsOnceTheirWindowHasPassed()
    {
        byte[] psk = FixedPsk(70);
        ManualTimeProvider time = new();
        FakeTcpSynGate gate = new(psk, time);
        DateTimeOffset start = time.GetUtcNow();
        uint firstToken = FakeTcpSynToken.CreateInitialSequenceNumber(psk, start, 0x7777);
        Assert.True(gate.Admit(firstToken, Peer("192.0.2.40", 10)));
        Assert.Equal(1, gate.UsedTokenCount);
        time.Advance(TimeSpan.FromSeconds(301));
        DateTimeOffset later = time.GetUtcNow();
        uint secondToken = FakeTcpSynToken.CreateInitialSequenceNumber(psk, later, 0x8888);
        Assert.True(gate.Admit(secondToken, Peer("192.0.2.40", 10)));
        Assert.Equal(1, gate.UsedTokenCount);
    }

    [Fact]
    public void Gate_HonorsExplicitNow_OverConfiguredClock()
    {
        byte[] psk = FixedPsk(80);
        ManualTimeProvider time = new();
        FakeTcpSynGate gate = new(psk, time);
        DateTimeOffset supplied = time.GetUtcNow().AddHours(2);
        uint token = FakeTcpSynToken.CreateInitialSequenceNumber(psk, supplied, 0x9999);
        Assert.False(gate.Admit(token, Peer("192.0.2.50", 10)));
        Assert.True(gate.Admit(token, Peer("192.0.2.50", 10), supplied));
    }
}
