using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace TsubasaSharp.Crypto;

/// <summary>
/// Dynamically loaded AWS-LC EVP AEAD backend for AES-256-GCM (12-byte nonce,
/// 16-byte tag, optional AAD). One EVP_AEAD_CTX is created per key and reused
/// for every message with the one-shot seal_scatter/open_gather calls, so there
/// is no per-packet context allocation or key schedule rebuild. AWS-LC documents
/// EVP_aead_aes_256_gcm contexts as safe for concurrent use. If the library is
/// absent, disabled with TSUBASA_AEAD_BACKEND=bcl|builtin, reports no AES
/// hardware, is not an AWS-LC build, or fails the self-test, the caller falls
/// back to the .NET built-in AesGcm.
/// </summary>
internal sealed unsafe class AesGcmAwsLc : IDisposable
{
    public const string BackendName = "AWS-LC EVP AEAD";
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const string LibraryStem = "libtsubasa_awslc";
    private const string BackendEnvironmentVariable = "TSUBASA_AEAD_BACKEND";
    private const string LibraryEnvironmentVariable = "TSUBASA_AEAD_LIBRARY_PATH";

    private sealed class Api
    {
        public delegate* unmanaged[Cdecl]<nint> Aes256Gcm;
        public delegate* unmanaged[Cdecl]<nint, nuint> KeyLength;
        public delegate* unmanaged[Cdecl]<nint, nuint> NonceLength;
        public delegate* unmanaged[Cdecl]<nint, byte*, nuint, nuint, nint> CreateContext;
        public delegate* unmanaged[Cdecl]<nint, void> FreeContext;
        public delegate* unmanaged[Cdecl]<nint, byte*, byte*, nuint*, nuint, byte*, nuint, byte*, nuint, byte*, nuint, byte*, nuint, int> SealScatter;
        public delegate* unmanaged[Cdecl]<nint, byte*, byte*, nuint, byte*, nuint, byte*, nuint, byte*, nuint, int> OpenGather;
        public delegate* unmanaged[Cdecl]<int, nint> GetVersion;
        public delegate* unmanaged[Cdecl]<int> HasAesHardware;
        public nint Aead;
        public string Version = string.Empty;
        public string FeatureSummary = string.Empty;
        public string LibraryPath = string.Empty;
    }

    private static readonly Api? s_api;
    private static readonly string s_diagnostic;

    // NIST SP 800-38D AES-256-GCM test vector (64-byte plaintext, no AAD) used
    // only to prove the dynamically loaded ABI and implementation before use.
    private static readonly byte[] SelfTestKey = Convert.FromHexString(
        "feffe9928665731c6d6a8f9467308308feffe9928665731c6d6a8f9467308308");
    private static readonly byte[] SelfTestNonce = Convert.FromHexString("cafebabefacedbaddecaf888");
    private static readonly byte[] SelfTestPlaintext = Convert.FromHexString(
        "d9313225f88406e5a55909c5aff5269a" +
        "86a7a9531534f7da2e4c303d8a318a72" +
        "1c3c0c95956809532fcf0e2449a6b525" +
        "b16aedf5aa0de657ba637b391aafd255");
    private static readonly byte[] SelfTestCiphertext = Convert.FromHexString(
        "522dc1f099567d07f47f37a32a84427d" +
        "643a8cdcbfe5c0c97598a2bd2555d1aa" +
        "8cb08e48590dbb3da7b08b1056828838" +
        "c5f61e6393ba7a0abcc9f662898015ad");
    private static readonly byte[] SelfTestTag = Convert.FromHexString("b094dac5d93471bdec1a502270e3cc6c");
    private static readonly byte[] SelfTestAad = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13];

    private readonly Api _api;
    private nint _ctx;

    public static bool Available => s_api != null;
    public static string Version => s_api?.Version ?? string.Empty;
    public static string FeatureSummary => s_api?.FeatureSummary ?? string.Empty;
    public static string LibraryPath => s_api?.LibraryPath ?? string.Empty;
    public static string Diagnostic => s_diagnostic;

    static AesGcmAwsLc()
    {
        s_api = Load(out string diagnostic);
        s_diagnostic = diagnostic;
    }

    private AesGcmAwsLc(Api api, nint ctx)
    {
        _api = api;
        _ctx = ctx;
    }

    /// <summary>Returns true when TSUBASA_AEAD_BACKEND asks for the built-in backend.</summary>
    internal static bool IsNativeDisabled(string? backend)
    {
        if (string.IsNullOrWhiteSpace(backend)) return false;
        string value = backend.Trim();
        return value.Equals("bcl", StringComparison.OrdinalIgnoreCase)
            || value.Equals("builtin", StringComparison.OrdinalIgnoreCase);
    }

    public static AesGcmAwsLc? TryCreate(ReadOnlySpan<byte> key, out string failure)
    {
        failure = string.Empty;
        Api? api = s_api;
        if (api == null)
        {
            failure = s_diagnostic;
            return null;
        }
        nint ctx;
        fixed (byte* keyPtr = key)
        {
            ctx = api.CreateContext(api.Aead, keyPtr, (nuint)KeySize, (nuint)TagSize);
        }
        if (ctx == 0)
        {
            failure = "AWS-LC EVP_AEAD_CTX_new returned NULL; using .NET built-in AesGcm for this key.";
            return null;
        }
        return new AesGcmAwsLc(api, ctx);
    }

    /// <summary>Seals one message; buffers are raw pointers because SealBatch reuses them.</summary>
    public void Seal(byte* nonce, byte* plaintext, byte* ciphertext, byte* tag, byte* aad, int plaintextLength, int aadLength)
    {
        byte dummy = 0;
        byte* input = plaintext != null ? plaintext : &dummy;
        byte* output = ciphertext != null ? ciphertext : &dummy;
        byte* ad = aad != null ? aad : &dummy;
        nuint tagLength = 0;
        int ok = _api.SealScatter(_ctx, output, tag, &tagLength, (nuint)TagSize, nonce, (nuint)NonceSize,
            input, (nuint)plaintextLength, null, 0, ad, (nuint)aadLength);
        if (ok != 1 || tagLength != (nuint)TagSize)
        {
            throw new CryptographicException("AWS-LC AES-256-GCM seal failed");
        }
    }

    /// <summary>Verifies and opens one message. On failure AWS-LC zeroes the plaintext buffer.</summary>
    public void Open(byte* nonce, byte* ciphertext, byte* tag, byte* plaintext, byte* aad, int ciphertextLength, int aadLength)
    {
        byte dummy = 0;
        byte* input = ciphertext != null ? ciphertext : &dummy;
        byte* output = plaintext != null ? plaintext : &dummy;
        byte* ad = aad != null ? aad : &dummy;
        int ok = _api.OpenGather(_ctx, output, nonce, (nuint)NonceSize, input, (nuint)ciphertextLength,
            tag, (nuint)TagSize, ad, (nuint)aadLength);
        if (ok != 1) throw new AuthenticationTagMismatchException();
    }

    /// <summary>Seals a validated batch in order over the same per-key context.</summary>
    public void SealBatch(ReadOnlySpan<AesGcmBatchItem> items)
    {
        for (int i = 0; i < items.Length; i++)
        {
            ref readonly AesGcmBatchItem item = ref items[i];
            Seal(item.Nonce, item.Plaintext, item.Ciphertext, item.Tag, item.AssociatedData,
                item.PlaintextLength, item.AssociatedDataLength);
        }
    }

    public void Dispose()
    {
        if (_ctx != 0)
        {
            _api.FreeContext(_ctx);
            _ctx = 0;
        }
    }

    private static Api? Load(out string diagnostic)
    {
        diagnostic = "AWS-LC EVP AEAD not loaded; using .NET built-in AesGcm.";
        try
        {
            if (IsNativeDisabled(Environment.GetEnvironmentVariable(BackendEnvironmentVariable)))
            {
                diagnostic = "native AEAD disabled by TSUBASA_AEAD_BACKEND; using .NET built-in AesGcm.";
                return null;
            }
            string fileName;
            if (OperatingSystem.IsWindows()) fileName = LibraryStem + ".dll";
            else if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS()) fileName = LibraryStem + ".dylib";
            else fileName = LibraryStem + ".so";

            var candidates = new List<string>();
            string? explicitPath = Environment.GetEnvironmentVariable(LibraryEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(explicitPath))
            {
                if (!File.Exists(explicitPath))
                {
                    diagnostic = $"TSUBASA_AEAD_LIBRARY_PATH points to missing file '{explicitPath}'; using .NET built-in AesGcm.";
                    return null;
                }
                candidates.Add(explicitPath);
                return TryLoadFirst(candidates, fileName, out diagnostic);
            }

            // On Android/iOS the library may be packaged as an app native library and
            // found by its soname; elsewhere only explicit paths are used.
            if (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS())
            {
                if (NativeLibrary.TryLoad(fileName, out nint packagedHandle))
                {
                    Api? packaged = ProbeHandle(packagedHandle, fileName, out diagnostic);
                    if (packaged != null) return packaged;
                    NativeLibrary.Free(packagedHandle);
                }
            }

            string rid = RuntimeInformation.RuntimeIdentifier;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string candidate)
            {
                string full = Path.GetFullPath(candidate);
                if (seen.Add(full)) candidates.Add(full);
            }
            Add(Path.Combine(AppContext.BaseDirectory, fileName));
            Add(Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", fileName));
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var depth = 0; depth < 8 && dir != null; depth++, dir = dir.Parent)
            {
                Add(Path.Combine(dir.FullName, "native", rid, fileName));
            }
            return TryLoadFirst(candidates, fileName, out diagnostic);
        }
        catch (Exception ex)
        {
            diagnostic = $"AWS-LC load failed: {ex.GetType().Name}: {ex.Message}; using .NET built-in AesGcm.";
            return null;
        }
    }

    private static Api? TryLoadFirst(List<string> candidates, string fileName, out string diagnostic)
    {
        diagnostic = "AWS-LC native library was not found; using .NET built-in AesGcm.";
        bool found = false;
        foreach (string candidate in candidates)
        {
            if (!File.Exists(candidate)) continue;
            found = true;
            if (!NativeLibrary.TryLoad(candidate, out nint handle))
            {
                diagnostic = $"AWS-LC library at '{candidate}' could not be loaded; using .NET built-in AesGcm.";
                continue;
            }
            Api? api = ProbeHandle(handle, candidate, out diagnostic);
            if (api != null) return api;
            NativeLibrary.Free(handle);
        }
        if (!found)
        {
            diagnostic = $"AWS-LC native library '{fileName}' was not found next to the assembly or under native/<rid>/; using .NET built-in AesGcm.";
        }
        return null;
    }

    private static Api? ProbeHandle(nint handle, string path, out string diagnostic)
    {
        try
        {
            return CreateApi(handle, path, out diagnostic);
        }
        catch (Exception ex)
        {
            diagnostic = $"AWS-LC library at '{path}' is incompatible: {ex.GetType().Name}: {ex.Message}; using .NET built-in AesGcm.";
            return null;
        }
    }

    private static nint Export(nint handle, string name)
    {
        if (!NativeLibrary.TryGetExport(handle, name, out nint address))
        {
            throw new EntryPointNotFoundException($"missing export {name}");
        }
        return address;
    }

    private static Api? CreateApi(nint handle, string path, out string diagnostic)
    {
        diagnostic = string.Empty;
        var api = new Api
        {
            Aes256Gcm = (delegate* unmanaged[Cdecl]<nint>)Export(handle, "EVP_aead_aes_256_gcm"),
            KeyLength = (delegate* unmanaged[Cdecl]<nint, nuint>)Export(handle, "EVP_AEAD_key_length"),
            NonceLength = (delegate* unmanaged[Cdecl]<nint, nuint>)Export(handle, "EVP_AEAD_nonce_length"),
            CreateContext = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, nuint, nint>)Export(handle, "EVP_AEAD_CTX_new"),
            FreeContext = (delegate* unmanaged[Cdecl]<nint, void>)Export(handle, "EVP_AEAD_CTX_free"),
            SealScatter = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, nuint*, nuint, byte*, nuint, byte*, nuint, byte*, nuint, byte*, nuint, int>)Export(handle, "EVP_AEAD_CTX_seal_scatter"),
            OpenGather = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, nuint, byte*, nuint, byte*, nuint, byte*, nuint, int>)Export(handle, "EVP_AEAD_CTX_open_gather"),
            GetVersion = (delegate* unmanaged[Cdecl]<int, nint>)Export(handle, "OpenSSL_version"),
            HasAesHardware = (delegate* unmanaged[Cdecl]<int>)Export(handle, "EVP_has_aes_hardware"),
        };

        nint versionPtr = api.GetVersion(0);
        string versionText = versionPtr != 0 ? Marshal.PtrToStringUTF8(versionPtr) ?? string.Empty : string.Empty;
        if (!versionText.StartsWith("AWS-LC", StringComparison.Ordinal))
        {
            diagnostic = $"library at '{path}' is not AWS-LC (version string '{versionText}'); using .NET built-in AesGcm.";
            return null;
        }
        if (api.HasAesHardware() != 1)
        {
            diagnostic = $"AWS-LC {versionText} reports no AES hardware acceleration on this CPU; using .NET built-in AesGcm.";
            return null;
        }
        nint aead = api.Aes256Gcm();
        if (aead == 0)
        {
            diagnostic = "AWS-LC EVP_aead_aes_256_gcm returned NULL; using .NET built-in AesGcm.";
            return null;
        }
        if (api.KeyLength(aead) != (nuint)KeySize || api.NonceLength(aead) != (nuint)NonceSize)
        {
            diagnostic = "AWS-LC EVP_aead_aes_256_gcm reported an unexpected key or nonce length; using .NET built-in AesGcm.";
            return null;
        }
        api.Aead = aead;
        api.Version = ExtractVersion(versionText);
        api.FeatureSummary = CpuFeatureSummary();
        api.LibraryPath = path;
        if (!SelfTest(api, out string selfTestError))
        {
            diagnostic = $"AWS-LC at '{path}' failed the AES-256-GCM self-test: {selfTestError}; using .NET built-in AesGcm.";
            return null;
        }
        diagnostic = $"AWS-LC {api.Version} loaded from {path} ({api.FeatureSummary})";
        return api;
    }

    private static string ExtractVersion(string versionText)
    {
        int space = versionText.IndexOf(' ');
        return space > 0 && space + 1 < versionText.Length ? versionText[(space + 1)..].Trim() : versionText;
    }

    private static string CpuFeatureSummary()
    {
        try
        {
            var names = new List<string>();
            Architecture architecture = RuntimeInformation.ProcessArchitecture;
            if (architecture is Architecture.X64 or Architecture.X86)
            {
                if (System.Runtime.Intrinsics.X86.Aes.IsSupported) names.Add("AES-NI");
                if (System.Runtime.Intrinsics.X86.Pclmulqdq.IsSupported) names.Add("PCLMULQDQ");
                if (System.Runtime.Intrinsics.X86.Avx2.IsSupported) names.Add("AVX2");
                if (System.Runtime.Intrinsics.X86.Avx512F.IsSupported) names.Add("AVX-512F");
            }
            else if (architecture == Architecture.Arm64)
            {
                if (System.Runtime.Intrinsics.Arm.Aes.IsSupported) names.Add("AES/PMULL");
                if (System.Runtime.Intrinsics.Arm.AdvSimd.IsSupported) names.Add("NEON");
            }
            return names.Count > 0 ? string.Join("/", names) : "AES hardware (AWS-LC probe)";
        }
        catch
        {
            return "AES hardware (AWS-LC probe)";
        }
    }

    private static bool SelfTest(Api api, out string error)
    {
        error = string.Empty;
        nint ctx = 0;
        try
        {
            fixed (byte* keyPtr = SelfTestKey)
            {
                ctx = api.CreateContext(api.Aead, keyPtr, (nuint)KeySize, (nuint)TagSize);
            }
            if (ctx == 0)
            {
                error = "EVP_AEAD_CTX_new returned NULL for the NIST key";
                return false;
            }
            Span<byte> ciphertext = stackalloc byte[SelfTestPlaintext.Length];
            Span<byte> tag = stackalloc byte[TagSize];
            fixed (byte* noncePtr = SelfTestNonce)
            fixed (byte* ptPtr = SelfTestPlaintext)
            fixed (byte* expectedCt = SelfTestCiphertext)
            fixed (byte* expectedTag = SelfTestTag)
            fixed (byte* ctPtr = ciphertext)
            fixed (byte* tagPtr = tag)
            {
                byte dummy = 0;
                nuint tagLength = 0;
                int ok = api.SealScatter(ctx, ctPtr, tagPtr, &tagLength, (nuint)TagSize, noncePtr,
                    (nuint)NonceSize, ptPtr, (nuint)SelfTestPlaintext.Length, null, 0, &dummy, 0);
                if (ok != 1 || tagLength != (nuint)TagSize) { error = "seal returned failure"; return false; }
                if (!ciphertext.SequenceEqual(SelfTestCiphertext) || !tag.SequenceEqual(SelfTestTag))
                {
                    error = "sealed NIST vector did not match";
                    return false;
                }
                Span<byte> opened = stackalloc byte[SelfTestPlaintext.Length];
                fixed (byte* openedPtr = opened)
                {
                    ok = api.OpenGather(ctx, openedPtr, noncePtr, (nuint)NonceSize, ctPtr, (nuint)ciphertext.Length,
                        tagPtr, (nuint)TagSize, &dummy, 0);
                    if (ok != 1 || !opened.SequenceEqual(SelfTestPlaintext)) { error = "open did not round-trip the NIST vector"; return false; }
                }
                Span<byte> aadCiphertext = stackalloc byte[SelfTestPlaintext.Length];
                Span<byte> aadTag = stackalloc byte[TagSize];
                Span<byte> aadOpened = stackalloc byte[SelfTestPlaintext.Length];
                fixed (byte* aadPtr = SelfTestAad)
                fixed (byte* aadCtPtr = aadCiphertext)
                fixed (byte* aadTagPtr = aadTag)
                fixed (byte* aadOpenedPtr = aadOpened)
                {
                    tagLength = 0;
                    ok = api.SealScatter(ctx, aadCtPtr, aadTagPtr, &tagLength, (nuint)TagSize, noncePtr,
                        (nuint)NonceSize, ptPtr, (nuint)SelfTestPlaintext.Length, null, 0, aadPtr, (nuint)SelfTestAad.Length);
                    if (ok != 1 || tagLength != (nuint)TagSize) { error = "AAD seal returned failure"; return false; }
                    ok = api.OpenGather(ctx, aadOpenedPtr, noncePtr, (nuint)NonceSize, aadCtPtr, (nuint)aadCiphertext.Length,
                        aadTagPtr, (nuint)TagSize, aadPtr, (nuint)SelfTestAad.Length);
                    if (ok != 1 || !aadOpened.SequenceEqual(SelfTestPlaintext)) { error = "AAD open did not round-trip"; return false; }
                    aadTag[0] ^= 0x80;
                    opened.Clear();
                    opened.Fill(0xA5);
                    fixed (byte* tamperedOut = opened)
                    {
                        ok = api.OpenGather(ctx, tamperedOut, noncePtr, (nuint)NonceSize, aadCtPtr, (nuint)aadCiphertext.Length,
                            aadTagPtr, (nuint)TagSize, aadPtr, (nuint)SelfTestAad.Length);
                        if (ok != 0) { error = "open accepted a tampered tag"; return false; }
                        foreach (byte b in opened) if (b != 0) { error = "open left plaintext after a failed tag check"; return false; }
                    }
                    aadTag[0] ^= 0x80;
                    aadOpened.Clear();
                    aadOpened.Fill(0x5A);
                    aadPtr[0] ^= 0x01;
                    ok = api.OpenGather(ctx, aadOpenedPtr, noncePtr, (nuint)NonceSize, aadCtPtr, (nuint)aadCiphertext.Length,
                        aadTagPtr, (nuint)TagSize, aadPtr, (nuint)SelfTestAad.Length);
                    if (ok != 0) { error = "open accepted a tampered AAD"; return false; }
                    foreach (byte b in aadOpened) if (b != 0) { error = "open left plaintext after a failed AAD check"; return false; }
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
        finally
        {
            if (ctx != 0) api.FreeContext(ctx);
        }
    }
}
