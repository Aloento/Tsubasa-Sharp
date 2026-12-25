using TsubasaSharp.Client.Net;
using TsubasaSharp.Dns;

namespace TsubasaSharp.Routing;

/// <summary>
/// Production <see cref="IDnsInterceptor"/> over a <see cref="DnsResolver"/>.
///
/// Each intercepted payload is parsed with <see cref="DnsCodec.TryParse"/>; a malformed
/// payload returns null so the caller drops it. A valid query is passed unchanged to
/// <see cref="DnsResolver.ResolveAsync(DnsMessage, CancellationToken)"/>, which owns all DNS
/// policy, transport, cache and fake-IP behavior. The response is serialized with
/// <see cref="DnsCodec.Serialize"/> after restoring the request ID, setting QR and copying
/// the original question list, so callers always receive a reply for their query.
///
/// Caller cancellation propagates as <see cref="OperationCanceledException"/>. Any other
/// resolver or serialization failure becomes a SERVFAIL response with the same ID/question
/// when that response can be encoded; otherwise null is returned. Failures are never
/// converted into a direct upstream query and never escape this adapter.
///
/// The resolver is immutable for the lifetime of this adapter and is exposed so that
/// <see cref="FakeIpDomainLookup"/> can share the same fake-IP allocator. This class has
/// no mutable state of its own and is safe for concurrent interception calls.
/// </summary>
public sealed class ResolverDnsInterceptor : IDnsInterceptor
{
    public ResolverDnsInterceptor(DnsResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        Resolver = resolver;
    }

    /// <summary>The shared resolver, including its <see cref="DnsResolver.Allocator"/>.</summary>
    public DnsResolver Resolver { get; }

    /// <summary>Parse, resolve and encode one DNS payload. Malformed payloads return null.</summary>
    public async ValueTask<ReadOnlyMemory<byte>?> InterceptAsync(
        DnsInterceptRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!DnsCodec.TryParse(request.Payload.Span, out DnsMessage? query, out _))
            return null;

        DnsMessage response;
        try
        {
            DnsResolution resolution = await Resolver.ResolveAsync(query, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            response = resolution.Response;
            if (response is null)
                return EncodeOrDrop(query, DnsMessage.CreateResponse(query, DnsRCode.ServerFailure));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Do not expose exception text or payloads. SERVFAIL keeps the request's ID and question.
            return EncodeOrDrop(query, DnsMessage.CreateResponse(query, DnsRCode.ServerFailure));
        }

        try
        {
            DnsMessage correlated = response with
            {
                Id = query.Id,
                IsResponse = true,
                OpCode = query.OpCode,
                Questions = query.Questions.ToArray(),
            };
            return DnsCodec.Serialize(correlated);
        }
        catch (Exception)
        {
            return EncodeOrDrop(query, DnsMessage.CreateResponse(query, DnsRCode.ServerFailure));
        }
    }

    private static ReadOnlyMemory<byte>? EncodeOrDrop(DnsMessage query, DnsMessage response)
    {
        try
        {
            return DnsCodec.Serialize(response);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
