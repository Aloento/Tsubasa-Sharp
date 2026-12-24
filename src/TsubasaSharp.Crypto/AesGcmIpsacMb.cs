using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace TsubasaSharp.Crypto;

/// <summary>
/// Optional Intel IPsec MB AES-256-GCM batch backend (x64). The native library is
/// loaded dynamically; if it is absent, built for another architecture, or fails
/// its manager self-test / capability check, the managed built-in AesGcm path is
/// used instead. One instance owns one IMB_MGR and expanded GCM key and is not
/// thread-safe. Open/decrypt stays on the BCL AesGcm path in M0.
/// </summary>
internal sealed unsafe class AesGcmIpsacMb : IDisposable
{
    private const int KeyContextSize = 1264;
    private const int MaxBurst = 64;
    private const int GcmMode = 5;
    private const int EncryptDirection = 1;
    private const int GmacAuth = 9;
    private const int CipherThenHash = 1;
    private const int StatusCompleted = 3;
    private const ulong FeatureAesNi = 1UL << 1;
    private const ulong FeaturePclmul = 1UL << 2;
    private const ulong FeatureVpclmul = 1UL << 13;
    private const ulong FeatureVaes = 1UL << 12;
    private const ulong FeatureGfni = 1UL << 16;
    private const ulong FeatureAvx512F = 1UL << 7;
    private const ulong FeatureAvx2 = 1UL << 6;
    private const ulong FeatureSelfTest = 1UL << 19;
    private const ulong FeatureSelfTestPass = 1UL << 20;

    private sealed class Api
    {
        public delegate* unmanaged[Cdecl]<nuint, nint> Alloc;
        public delegate* unmanaged[Cdecl]<nint, void> Free;
        public delegate* unmanaged[Cdecl]<nint, void*, void> Init;
        public delegate* unmanaged[Cdecl]<nint, ulong*, int> GetFeatures;
        public delegate* unmanaged[Cdecl]<void*, void*, nint, void> Pre;
        public delegate* unmanaged[Cdecl]<nint, uint, nint*, uint> GetNextBurst;
        public delegate* unmanaged[Cdecl]<nint, uint, nint*, uint> SubmitBurstNoCheck;
        public delegate* unmanaged[Cdecl]<nint, uint, nint*, uint> FlushBurst;
        public delegate* unmanaged[Cdecl]<nint, void*, uint> SetSession;
        public delegate* unmanaged[Cdecl]<nint, int> GetErrno;
        public delegate* unmanaged[Cdecl]<int, nint> StrError;
        public delegate* unmanaged[Cdecl]<nint> VersionStr;
        public string Version = string.Empty;
        public string FeatureSummary = string.Empty;
        public string LibraryPath = string.Empty;
    }

    [StructLayout(LayoutKind.Explicit, Size = 184, Pack = 8)]
    private struct ImbJob
    {
        [FieldOffset(0)] public void* EncKeys;
        [FieldOffset(8)] public void* DecKeys;
        [FieldOffset(16)] public nuint KeyLen;
        [FieldOffset(24)] public byte* Src;
        [FieldOffset(32)] public byte* Dst;
        [FieldOffset(40)] public nuint CipherStart;
        [FieldOffset(48)] public nuint CipherLen;
        [FieldOffset(56)] public nuint HashStart;
        [FieldOffset(64)] public nuint HashLen;
        [FieldOffset(72)] public byte* Iv;
        [FieldOffset(80)] public nuint IvLen;
        [FieldOffset(88)] public byte* AuthTagOutput;
        [FieldOffset(96)] public nuint AuthTagOutputLen;
        [FieldOffset(104)] public byte* Aad;
        [FieldOffset(112)] public nuint AadLen;
        [FieldOffset(120)] public void* GcmCtx;
        [FieldOffset(128)] public int Status;
        [FieldOffset(132)] public int CipherMode;
        [FieldOffset(136)] public int CipherDirection;
        [FieldOffset(140)] public int HashAlg;
        [FieldOffset(144)] public int ChainOrder;
        [FieldOffset(152)] public void* UserData;
        [FieldOffset(160)] public void* UserData2;
        [FieldOffset(168)] public int SglState;
        [FieldOffset(172)] public uint SuiteId0;
        [FieldOffset(176)] public uint SuiteId1;
        [FieldOffset(180)] public uint SessionId;
    }

    private static readonly Api? s_api;
    private static readonly string s_diagnostic;
    private readonly Api _api;
    private readonly nint _mgr;
    private readonly uint _suiteId0;
    private readonly uint _suiteId1;
    private void* _keyData;

    public static bool Available => s_api != null;
    public static string Version => s_api?.Version ?? string.Empty;
    public static string FeatureSummary => s_api?.FeatureSummary ?? string.Empty;
    public static string LibraryPath => s_api?.LibraryPath ?? string.Empty;
    public static string Diagnostic => s_diagnostic;

    static AesGcmIpsacMb()
    {
        s_api = Load(out string diagnostic);
        s_diagnostic = diagnostic;
    }

    private AesGcmIpsacMb(Api api, nint manager, void* keyData, uint suiteId0, uint suiteId1)
    {
        _api = api;
        _mgr = manager;
        _keyData = keyData;
        _suiteId0 = suiteId0;
        _suiteId1 = suiteId1;
    }

    public static AesGcmIpsacMb? TryCreate(ReadOnlySpan<byte> key, out string failure)
    {
        failure = string.Empty;
        var api = s_api;
        if (api == null)
        {
            failure = s_diagnostic;
            return null;
        }

        nint manager = 0;
        void* keyData = null;
        try
        {
            manager = api.Alloc(0);
            if (manager == 0)
            {
                failure = "alloc_mb_mgr returned NULL";
                return null;
            }
            api.Init(manager, null);
            int err = api.GetErrno(manager);
            ulong features = 0;
            int featureErr = api.GetFeatures(manager, &features);
            if (err != 0 || featureErr != 0)
            {
                failure = $"IPsec MB manager init failed (errno={err}, featureErr={featureErr})";
                return null;
            }
            if ((features & (FeatureAesNi | FeaturePclmul)) != (FeatureAesNi | FeaturePclmul))
            {
                failure = $"IPsec MB manager lacks AES-NI/PCLMULQDQ support (features=0x{features:X})";
                return null;
            }
            if ((features & FeatureSelfTest) != 0 && (features & FeatureSelfTestPass) == 0)
            {
                failure = "IPsec MB self-test did not pass";
                return null;
            }

            keyData = NativeMemory.AlignedAlloc(KeyContextSize, 64);
            new Span<byte>(keyData, KeyContextSize).Clear();
            byte* keyCopy = stackalloc byte[32];
            key.CopyTo(new Span<byte>(keyCopy, 32));
            api.Pre(keyCopy, keyData, manager);
            CryptographicOperations.ZeroMemory(new Span<byte>(keyCopy, 32));
            err = api.GetErrno(manager);
            if (err != 0)
            {
                failure = $"imb_aes256_gcm_pre failed (errno={err})";
                return null;
            }
            var template = default(ImbJob);
            byte dummy = 0;
            var probe = new AesGcmBatchItem(&dummy, &dummy, &dummy, &dummy, &dummy, 0, 0);
            FillEncryptJob(&template, in probe, keyData, &dummy, 0, 0);
            api.SetSession(manager, &template);
            err = api.GetErrno(manager);
            if (err != 0)
            {
                failure = $"imb_set_session failed (errno={err})";
                return null;
            }
            var created = new AesGcmIpsacMb(api, manager, keyData, template.SuiteId0, template.SuiteId1);
            manager = 0;
            keyData = null;
            return created;
        }
        catch (Exception ex)
        {
            failure = $"IPsec MB key setup failed: {ex.GetType().Name}: {ex.Message}";
            return null;
        }
        finally
        {
            if (keyData != null)
            {
                CryptographicOperations.ZeroMemory(new Span<byte>(keyData, KeyContextSize));
                NativeMemory.AlignedFree(keyData);
            }
            if (manager != 0) api.Free(manager);
        }
    }

    public void SealBatch(ReadOnlySpan<AesGcmBatchItem> items)
    {
        if (items.IsEmpty) return;
        var api = _api;
        nint manager = _mgr;
        nint* jobs = stackalloc nint[MaxBurst];
        byte dummy = 0;
        byte* dummyPtr = &dummy;
        int next = 0;
        int submitted = 0;
        int completed = 0;
        fixed (AesGcmBatchItem* first = items)
        {
            while (next < items.Length)
            {
                uint request = (uint)Math.Min(MaxBurst, items.Length - next);
                uint got = api.GetNextBurst(manager, request, jobs);
                if (got == 0)
                {
                    uint flushed = api.FlushBurst(manager, MaxBurst, jobs);
                    CheckCompleted(api, manager, flushed, jobs);
                    completed += (int)flushed;
                    if (flushed == 0) throw Error(api, manager, "IPsec MB burst queue made no progress");
                    continue;
                }
                if (got > request || got > MaxBurst) throw Error(api, manager, $"IPsec MB returned an invalid burst count {got}");
                for (uint i = 0; i < got; i++)
                {
                    var job = (ImbJob*)jobs[i];
                    FillEncryptJob(job, first[next + (int)i], _keyData, dummyPtr, _suiteId0, _suiteId1);
                }
                next += (int)got;
                submitted += (int)got;
                uint doneNow = api.SubmitBurstNoCheck(manager, got, jobs);
                CheckCompleted(api, manager, doneNow, jobs);
                completed += (int)doneNow;
            }
            while (completed < submitted)
            {
                uint flushed = api.FlushBurst(manager, MaxBurst, jobs);
                CheckCompleted(api, manager, flushed, jobs);
                completed += (int)flushed;
                if (flushed == 0) throw Error(api, manager, $"IPsec MB flush stalled with {submitted - completed} jobs pending");
            }
        }
        if (completed != items.Length) throw Error(api, manager, $"IPsec MB completed {completed} of {items.Length} jobs");
        int err = api.GetErrno(manager);
        if (err != 0) throw Error(api, manager, "IPsec MB reported an error after the burst completed");
    }

    private static void FillEncryptJob(ImbJob* job, in AesGcmBatchItem item, void* keyData, byte* dummy, uint suiteId0, uint suiteId1)
    {
        *job = default;
        job->EncKeys = keyData;
        job->DecKeys = keyData;
        job->KeyLen = 32;
        job->Src = item.Plaintext != null ? item.Plaintext : dummy;
        job->Dst = item.Ciphertext != null ? item.Ciphertext : dummy;
        job->CipherStart = 0;
        job->CipherLen = (nuint)item.PlaintextLength;
        job->HashStart = 0;
        job->HashLen = (nuint)item.PlaintextLength;
        job->Iv = item.Nonce;
        job->IvLen = 12;
        job->AuthTagOutput = item.Tag;
        job->AuthTagOutputLen = 16;
        job->Aad = item.AssociatedData != null ? item.AssociatedData : dummy;
        job->AadLen = (nuint)item.AssociatedDataLength;
        job->GcmCtx = null;
        job->Status = 0;
        job->CipherMode = GcmMode;
        job->CipherDirection = EncryptDirection;
        job->HashAlg = GmacAuth;
        job->ChainOrder = CipherThenHash;
        job->SuiteId0 = suiteId0;
        job->SuiteId1 = suiteId1;
        job->SessionId = 0;
    }

    private static void CheckCompleted(Api api, nint manager, uint count, nint* jobs)
    {
        for (uint i = 0; i < count; i++)
        {
            int status = ((ImbJob*)jobs[i])->Status;
            if (status != StatusCompleted)
            {
                throw Error(api, manager, $"IPsec MB job finished with status {status}");
            }
        }
    }

    private static CryptographicException Error(Api api, nint manager, string message)
    {
        int err = api.GetErrno(manager);
        string detail = string.Empty;
        if (err != 0)
        {
            nint text = api.StrError(err);
            if (text != 0) detail = Marshal.PtrToStringUTF8(text) ?? string.Empty;
        }
        return new CryptographicException($"{message} (IMB errno {err}: {detail})");
    }

    public void Dispose()
    {
        if (_mgr == 0) return;
        if (_keyData != null)
        {
            CryptographicOperations.ZeroMemory(new Span<byte>(_keyData, KeyContextSize));
            NativeMemory.AlignedFree(_keyData);
            _keyData = null;
        }
        _api.Free(_mgr);
    }

    private static Api? Load(out string diagnostic)
    {
        diagnostic = "Intel IPsec MB not loaded; using .NET built-in AesGcm.";
        try
        {
            string? forced = Environment.GetEnvironmentVariable("TSUBASA_AEAD_BACKEND");
            if (string.Equals(forced, "bcl", StringComparison.OrdinalIgnoreCase) || string.Equals(forced, "builtin", StringComparison.OrdinalIgnoreCase))
            {
                diagnostic = "Intel IPsec MB disabled by TSUBASA_AEAD_BACKEND; using .NET built-in AesGcm.";
                return null;
            }
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            {
                diagnostic = $"Intel IPsec MB requires x64; process architecture is {RuntimeInformation.ProcessArchitecture}; using .NET built-in AesGcm.";
                return null;
            }
            string fileName;
            if (OperatingSystem.IsWindows()) fileName = "libIPSec_MB.dll";
            else if (OperatingSystem.IsLinux()) fileName = "libIPSec_MB.so";
            else if (OperatingSystem.IsMacOS()) fileName = "libIPSec_MB.dylib";
            else
            {
                diagnostic = $"Intel IPsec MB is not supported on {RuntimeInformation.OSDescription}; using .NET built-in AesGcm.";
                return null;
            }
            string rid = RuntimeInformation.RuntimeIdentifier;
            var candidates = new List<string>();
            string? explicitPath = Environment.GetEnvironmentVariable("TSUBASA_IPSEC_MB_PATH");
            if (!string.IsNullOrWhiteSpace(explicitPath))
            {
                if (File.Exists(explicitPath)) candidates.Add(explicitPath);
                else
                {
                    diagnostic = $"TSUBASA_IPSEC_MB_PATH points to missing file '{explicitPath}'; using .NET built-in AesGcm.";
                    return null;
                }
            }
            else
            {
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
            }
            foreach (string candidate in candidates)
            {
                if (!File.Exists(candidate)) continue;
                if (!NativeLibrary.TryLoad(candidate, out nint handle))
                {
                    diagnostic = $"Intel IPsec MB library at '{candidate}' could not be loaded; using .NET built-in AesGcm.";
                    continue;
                }
                try
                {
                    return CreateApi(handle, candidate, out diagnostic);
                }
                catch (Exception ex)
                {
                    diagnostic = $"Intel IPsec MB library at '{candidate}' is incompatible: {ex.GetType().Name}: {ex.Message}; using .NET built-in AesGcm.";
                }
            }
            if (candidates.Count == 0) diagnostic = "Intel IPsec MB library was not found; using .NET built-in AesGcm.";
            return null;
        }
        catch (Exception ex)
        {
            diagnostic = $"Intel IPsec MB load failed: {ex.GetType().Name}: {ex.Message}; using .NET built-in AesGcm.";
            return null;
        }
    }

    private static Api? CreateApi(nint handle, string path, out string diagnostic)
    {
        diagnostic = string.Empty;
        var api = new Api
        {
            Alloc = (delegate* unmanaged[Cdecl]<nuint, nint>)NativeLibrary.GetExport(handle, "alloc_mb_mgr"),
            Free = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(handle, "free_mb_mgr"),
            Init = (delegate* unmanaged[Cdecl]<nint, void*, void>)NativeLibrary.GetExport(handle, "init_mb_mgr_auto"),
            GetFeatures = (delegate* unmanaged[Cdecl]<nint, ulong*, int>)NativeLibrary.GetExport(handle, "imb_get_features"),
            Pre = (delegate* unmanaged[Cdecl]<void*, void*, nint, void>)NativeLibrary.GetExport(handle, "imb_aes256_gcm_pre"),
            GetNextBurst = (delegate* unmanaged[Cdecl]<nint, uint, nint*, uint>)NativeLibrary.GetExport(handle, "imb_get_next_burst"),
            SubmitBurstNoCheck = (delegate* unmanaged[Cdecl]<nint, uint, nint*, uint>)NativeLibrary.GetExport(handle, "imb_submit_burst_nocheck"),
            FlushBurst = (delegate* unmanaged[Cdecl]<nint, uint, nint*, uint>)NativeLibrary.GetExport(handle, "imb_flush_burst"),
            SetSession = (delegate* unmanaged[Cdecl]<nint, void*, uint>)NativeLibrary.GetExport(handle, "imb_set_session"),
            GetErrno = (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(handle, "imb_get_errno"),
            StrError = (delegate* unmanaged[Cdecl]<int, nint>)NativeLibrary.GetExport(handle, "imb_get_strerror"),
            VersionStr = (delegate* unmanaged[Cdecl]<nint>)NativeLibrary.GetExport(handle, "imb_get_version_str"),
        };
        api.Version = Marshal.PtrToStringUTF8(api.VersionStr()) ?? "unknown";
        api.LibraryPath = path;
        nint manager = api.Alloc(0);
        if (manager == 0) { diagnostic = "Intel IPsec MB alloc_mb_mgr returned NULL; using .NET built-in AesGcm."; return null; }
        ulong features = 0;
        try
        {
            api.Init(manager, null);
            int featureErr = api.GetFeatures(manager, &features);
            int err = api.GetErrno(manager);
            if (featureErr != 0 || err != 0)
            {
                diagnostic = $"Intel IPsec MB manager probe failed (errno={err}, featureErr={featureErr}); using .NET built-in AesGcm.";
                return null;
            }
        }
        finally
        {
            api.Free(manager);
        }
        if ((features & (FeatureAesNi | FeaturePclmul)) != (FeatureAesNi | FeaturePclmul))
        {
            diagnostic = $"Intel IPsec MB manager lacks AES-NI/PCLMULQDQ support (features=0x{features:X}); using .NET built-in AesGcm.";
            return null;
        }
        if ((features & FeatureSelfTest) != 0 && (features & FeatureSelfTestPass) == 0)
        {
            diagnostic = "Intel IPsec MB self-test did not pass; using .NET built-in AesGcm.";
            return null;
        }
        api.FeatureSummary = DescribeFeatures(features);
        diagnostic = $"Intel IPsec MB {api.Version} loaded from {path} ({api.FeatureSummary})";
        return api;
    }

    private static string DescribeFeatures(ulong features)
    {
        var names = new List<string>();
        if ((features & FeatureVaes) != 0) names.Add("VAES");
        if ((features & FeatureVpclmul) != 0) names.Add("VPCLMULQDQ");
        if ((features & FeatureGfni) != 0) names.Add("GFNI");
        if ((features & FeatureAvx512F) != 0) names.Add("AVX-512F");
        if ((features & FeatureAvx2) != 0) names.Add("AVX2");
        if ((features & FeatureAesNi) != 0) names.Add("AES-NI");
        if ((features & FeaturePclmul) != 0) names.Add("PCLMULQDQ");
        return names.Count == 0 ? "no SIMD flags" : string.Join("/", names);
    }
}