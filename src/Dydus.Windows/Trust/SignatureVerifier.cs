using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security.Cryptography;
using Windows.Win32.Security.Cryptography.Catalog;
using Windows.Win32.Security.WinTrust;

namespace Dydus.Windows.Trust;

/// <summary>Who vouches for the root certificate a chain ends in.</summary>
public enum RootTrust
{
    /// <summary>
    /// Only this PC. WHY never enough: a program without administrator rights can add a certificate of its own for its user, and
    /// Windows then trusts what is signed with it, also in a program that runs as administrator.
    /// </summary>
    ThisPcOnly,

    /// <summary>Microsoft's list of certificate authorities, which every Windows keeps up to date by itself.</summary>
    MicrosoftsList,

    /// <summary>It is one of Microsoft's own.</summary>
    Microsoft,
}

/// <summary>Outcome of one WinVerifyTrust call.</summary>
/// <param name="Status">0 when trusted, otherwise the HRESULT WinVerifyTrust returned (e.g. TRUST_E_NOSIGNATURE).</param>
/// <param name="Chain">The primary signer's certificate chain as WinVerifyTrust built it, leaf first. Empty when not trusted.</param>
/// <param name="RevocationChecked">
/// False when the check passed only without revocation checking, because the revocation servers could not be reached
/// (see <see cref="SignatureVerifier.VerifyCatalogMember"/>).
/// </param>
public sealed record SignatureCheck(int Status, IReadOnlyList<X509Certificate2> Chain, bool RevocationChecked = true)
{
    /// <summary>
    /// CERT_E_REVOCATION_FAILURE: the revocation check could not finish. Not seen offline on default Windows: its
    /// WinTrust policy lets a signature pass when the revocation servers can't be reached (and ignores revocation for
    /// timestamped signatures), so WinVerifyTrust returned 0 with the network off. A hardened WinTrust policy
    /// (Software Publishing State without those bits) gives this and the two codes below instead.
    /// </summary>
    public const int RevocationFailure = unchecked((int)0x800B010E);

    /// <summary>CRYPT_E_REVOCATION_OFFLINE: the revocation server could not be reached.</summary>
    public const int RevocationOffline = unchecked((int)0x80092013);

    /// <summary>CRYPT_E_NO_REVOCATION_CHECK: the revocation function could not check the certificate.</summary>
    public const int NoRevocationCheck = unchecked((int)0x80092012);

    public RootTrust Root { get; init; }

    /// <summary>The same for the time stamp of the signature; null when it has none. Of several, the least trusted one counts.</summary>
    public RootTrust? TimestampRoot { get; init; }

    public bool IsTrusted => Status == 0 && Chain.Count > 0;

    /// <summary>
    /// True when <paramref name="status"/> says the revocation state could not be found out, not that a certificate is
    /// revoked (CRYPT_E_REVOKED is a separate status and is never one of these).
    /// </summary>
    public static bool IsRevocationUnavailable(int status) =>
        status is RevocationFailure or RevocationOffline or NoRevocationCheck;

    public string Describe() => !IsTrusted
        ? $"not trusted (0x{Status:X8})"
        : RevocationChecked
            ? $"signed by {Chain[0].Subject}"
            : $"signed by {Chain[0].Subject} (revocation not checked: the revocation servers could not be reached)";
}

/// <summary>
/// Authenticode checks through WinVerifyTrust: a signed file (CAB, catalog), and a file that a catalog vouches for
/// by its hash. No UI, revocation checked on the whole chain except the root. Whether the signer is the one we
/// expect is a separate step (<see cref="ExpectedSigner"/>), done on the chain returned here.
/// </summary>
public static unsafe class SignatureVerifier
{
    private static readonly ConcurrentDictionary<string, byte> _onMicrosoftsList = new(StringComparer.Ordinal);

    /// <summary>
    /// Verifies the embedded signature of <paramref name="path"/> (CAB, .cat, PE). <paramref name="acceptRevocationOffline"/>
    /// works as for <see cref="VerifyCatalogMember"/>: only a failure to find out the revocation state is retried
    /// without revocation checking, and only when the caller asks (a package installed on a PC without internet that
    /// was checked with revocation on the PC that downloaded it).
    /// </summary>
    public static SignatureCheck VerifyFile(string path, bool acceptRevocationOffline = false)
    {
        // WHY our own handle with FileShare.Read: nobody can change the file while it is being checked.
        using var file = OpenRead(path);
        fixed (char* pPath = Path.GetFullPath(path))
        {
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)sizeof(WINTRUST_FILE_INFO),
                pcwszFilePath = pPath,
                hFile = (HANDLE)file.DangerousGetHandle(),
            };
            var data = NewData(WINTRUST_DATA_UNION_CHOICE.WTD_CHOICE_FILE);
            data.pFile = &fileInfo;
            var check = Run(ref data);
            if (!acceptRevocationOffline || !SignatureCheck.IsRevocationUnavailable(check.Status))
            {
                return check;
            }

            var offline = NewData(WINTRUST_DATA_UNION_CHOICE.WTD_CHOICE_FILE, checkRevocation: false);
            offline.pFile = &fileInfo;
            var retried = Run(ref offline);
            return retried.IsTrusted ? retried with { RevocationChecked = false } : retried;
        }
    }

    /// <summary>
    /// Verifies that <paramref name="catalogPath"/> is validly signed and lists the hash of <paramref name="memberPath"/>.
    /// With <paramref name="acceptRevocationOffline"/>, a check that fails only because the revocation state could not
    /// be found out (<see cref="SignatureCheck.IsRevocationUnavailable"/>) is repeated without revocation checking, and
    /// a pass then has <see cref="SignatureCheck.RevocationChecked"/> false. Default Windows already passes such a
    /// check offline (see <see cref="SignatureCheck.RevocationFailure"/>), so the retry only acts under a hardened
    /// WinTrust policy. WHY only on request: it is for files that are already on this PC in an admin-only folder (a
    /// rollback's backup) and needed when the network is down, often because of the driver being rolled back. A
    /// certificate that is known to be revoked still fails.
    /// WHY two hash algorithms: a catalog stores either SHA-256 or SHA-1 member hashes, and the lookup tag must use the
    /// same one. The hash comes from CryptCATAdminCalcHashFromFileHandle2, the function Windows provides for exactly
    /// this lookup.
    /// </summary>
    public static SignatureCheck VerifyCatalogMember(string catalogPath, string memberPath, bool acceptRevocationOffline = false)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10))
        {
            throw new PlatformNotSupportedException("Catalog checks need Windows 10 or later.");
        }

        string catalog = Path.GetFullPath(catalogPath);
        int status = unchecked((int)0x800B0100); // TRUST_E_NOSIGNATURE until a member is found.
        foreach (string algorithm in (string[])["SHA256", "SHA1"])
        {
            using var member = OpenRead(memberPath);
            if (!TryCatalogHash(algorithm, member, out nint catAdmin, out byte[] hash))
            {
                continue;
            }

            try
            {
                string tag = Convert.ToHexString(hash);
                if (!CatalogHasMember(catalog, tag))
                {
                    continue;
                }

                fixed (char* pCatalog = catalog)
                fixed (char* pTag = tag)
                fixed (char* pMember = Path.GetFullPath(memberPath))
                fixed (byte* pHash = hash)
                {
                    var info = new WINTRUST_CATALOG_INFO
                    {
                        cbStruct = (uint)sizeof(WINTRUST_CATALOG_INFO),
                        pcwszCatalogFilePath = pCatalog,
                        pcwszMemberTag = pTag,
                        pcwszMemberFilePath = pMember,
                        hMemberFile = (HANDLE)member.DangerousGetHandle(),
                        pbCalculatedFileHash = pHash,
                        cbCalculatedFileHash = (uint)hash.Length,
                        hCatAdmin = catAdmin,
                    };
                    var data = NewData(WINTRUST_DATA_UNION_CHOICE.WTD_CHOICE_CATALOG);
                    data.pCatalog = &info;
                    var check = Run(ref data);
                    if (!acceptRevocationOffline || !SignatureCheck.IsRevocationUnavailable(check.Status))
                    {
                        return check;
                    }

                    // WHY the second result also when it fails: it gives the real reason (e.g. a bad hash), which the
                    // revocation failure of the first one hid.
                    var offline = NewData(WINTRUST_DATA_UNION_CHOICE.WTD_CHOICE_CATALOG, checkRevocation: false);
                    offline.pCatalog = &info;
                    var retried = Run(ref offline);
                    return retried.IsTrusted ? retried with { RevocationChecked = false } : retried;
                }
            }
            finally
            {
                PInvoke.CryptCATAdminReleaseContext(catAdmin, 0);
            }
        }

        return new SignatureCheck(status, []);
    }

    /// <summary>
    /// Verifies a file that ships with Windows (an inbox driver's INF) against the system catalog that lists its hash.
    /// WHY not the catalog the INF names: "System-supplied INF files never have CatalogFile= entries because the
    /// operating system validates the signature for such an INF against all system-supplied xxx.cat files" (Microsoft
    /// Learn, INF Version section). The few that do name one (usbnet.inf, hidcfu.inf) often come without that file.
    /// WHY the lookup by hash and not SetupVerifyInfFile: that one fails for exactly those few (Windows 11, 2026-12-12).
    /// Windows only names the catalog here; its signature and the file's hash are then checked as for any catalog.
    /// </summary>
    /// <returns>Not trusted (TRUST_E_NOSIGNATURE) when no system catalog lists the file, e.g. because it was changed.</returns>
    public static SignatureCheck VerifySystemFile(string path, bool acceptRevocationOffline = false)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10))
        {
            throw new PlatformNotSupportedException("Catalog checks need Windows 10 or later.");
        }

        foreach (string algorithm in (string[])["SHA256", "SHA1"])
        {
            if (SystemCatalogOf(path, algorithm) is { } catalog)
            {
                return VerifyCatalogMember(catalog, path, acceptRevocationOffline);
            }
        }

        return new SignatureCheck(unchecked((int)0x800B0100), []); // TRUST_E_NOSIGNATURE
    }

    /// <summary>The first catalog Windows has installed that lists the file's hash, or null.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    private static string? SystemCatalogOf(string path, string algorithm)
    {
        using var file = OpenRead(path);
        if (!TryCatalogHash(algorithm, file, out nint catAdmin, out byte[] hash))
        {
            return null;
        }

        try
        {
            nint found;
            fixed (byte* pHash = hash)
            {
                found = PInvoke.CryptCATAdminEnumCatalogFromHash(catAdmin, pHash, (uint)hash.Length, 0, null);
            }

            if (found == 0)
            {
                return null;
            }

            try
            {
                var info = new CATALOG_INFO { cbStruct = (uint)sizeof(CATALOG_INFO) };
                return PInvoke.CryptCATCatalogInfoFromContext(found, &info, 0) ? info.wszCatalogFile.ToString() : null;
            }
            finally
            {
                PInvoke.CryptCATAdminReleaseCatalogContext(catAdmin, found, 0);
            }
        }
        finally
        {
            PInvoke.CryptCATAdminReleaseContext(catAdmin, 0);
        }
    }

    private static WINTRUST_DATA NewData(WINTRUST_DATA_UNION_CHOICE choice, bool checkRevocation = true) => new()
    {
        cbStruct = (uint)sizeof(WINTRUST_DATA),
        dwUIChoice = WINTRUST_DATA_UICHOICE.WTD_UI_NONE,
        fdwRevocationChecks = checkRevocation ? WINTRUST_DATA_REVOCATION_CHECKS.WTD_REVOKE_WHOLECHAIN : WINTRUST_DATA_REVOCATION_CHECKS.WTD_REVOKE_NONE,
        dwUnionChoice = choice,
        dwStateAction = WINTRUST_DATA_STATE_ACTION.WTD_STATEACTION_VERIFY,
        dwProvFlags = (checkRevocation ? WINTRUST_DATA_PROVIDER_FLAGS.WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT : WINTRUST_DATA_PROVIDER_FLAGS.WTD_REVOCATION_CHECK_NONE)
            | WINTRUST_DATA_PROVIDER_FLAGS.WTD_DISABLE_MD2_MD4,
        dwUIContext = WINTRUST_DATA_UICONTEXT.WTD_UICONTEXT_INSTALL,
    };

    /// <summary>Runs the verify action, reads the signer chain while the state is open, then always closes it.</summary>
    private static SignatureCheck Run(ref WINTRUST_DATA data)
    {
        Guid action = PInvoke.WINTRUST_ACTION_GENERIC_VERIFY_V2;
        try
        {
            fixed (WINTRUST_DATA* pData = &data)
            {
                // WHY "== 0": the docs say no value other than zero means success.
                int status = PInvoke.WinVerifyTrust(HWND.Null, &action, pData);
                return status == 0 ? ReadSigner(data.hWVTStateData) : new SignatureCheck(status, []);
            }
        }
        finally
        {
            data.dwStateAction = WINTRUST_DATA_STATE_ACTION.WTD_STATEACTION_CLOSE;
            fixed (WINTRUST_DATA* pData = &data)
            {
                _ = PInvoke.WinVerifyTrust(HWND.Null, &action, pData);
            }
        }
    }

    /// <summary>
    /// The primary signer's chain from the verify state. The certificates are copied (X509Certificate2 duplicates the
    /// context), because the state and everything it points to is freed by the close action.
    /// </summary>
    private static SignatureCheck ReadSigner(HANDLE state)
    {
        var provData = WTHelperProvDataFromStateData(state);
        if (provData is null)
        {
            return new SignatureCheck(0, []);
        }

        var signer = WTHelperGetProvSignerFromChain(provData, 0, false, 0);
        if (signer is null || signer->pasCertChain is null)
        {
            return new SignatureCheck(0, []);
        }

        var chain = new List<X509Certificate2>((int)signer->csCertChain);
        for (uint i = 0; i < signer->csCertChain; i++)
        {
            var cert = signer->pasCertChain[i].pCert;
            if (cert != null)
            {
                chain.Add(new X509Certificate2((nint)cert));
            }
        }

        RootTrust? timestamp = null;
        for (uint i = 0; i < signer->csCounterSigners; i++)
        {
            var stamp = WTHelperGetProvSignerFromChain(provData, 0, true, i);
            var trust = stamp is null ? RootTrust.ThisPcOnly : TrustOf(stamp);
            timestamp = timestamp is { } known && known < trust ? known : trust;
        }

        return new SignatureCheck(0, chain) { Root = TrustOf(signer), TimestampRoot = timestamp };
    }

    private static RootTrust TrustOf(CRYPT_PROVIDER_SGNR* signer)
    {
        if (IsMicrosoftRoot(signer->pChainContext))
        {
            return RootTrust.Microsoft;
        }

        if (signer->pasCertChain is null || signer->csCertChain == 0 || signer->pasCertChain[signer->csCertChain - 1].pCert is null)
        {
            return RootTrust.ThisPcOnly;
        }

        using var root = new X509Certificate2((nint)signer->pasCertChain[signer->csCertChain - 1].pCert);
        return IsOnMicrosoftsList(root) ? RootTrust.MicrosoftsList : RootTrust.ThisPcOnly;
    }

    /// <summary>
    /// Windows' own answer, so a new root of Microsoft's is known as soon as Windows knows it. WHY asked twice: with the flag it looks
    /// for the root of Microsoft's programs (2011) instead of the one of Windows and its drivers (2010). Not the root of test builds of
    /// Windows ("flight"): nothing DYDUŚ installs is signed with it.
    /// </summary>
    private static bool IsMicrosoftRoot(CERT_CHAIN_CONTEXT* chain)
    {
        if (chain is null)
        {
            return false;
        }

        foreach (var root in (CERT_CHAIN_POLICY_FLAGS[])[0, CERT_CHAIN_POLICY_FLAGS.MICROSOFT_ROOT_CERT_CHAIN_POLICY_CHECK_APPLICATION_ROOT_FLAG])
        {
            var wanted = new CERT_CHAIN_POLICY_PARA { cbSize = (uint)sizeof(CERT_CHAIN_POLICY_PARA), dwFlags = root | CERT_CHAIN_POLICY_FLAGS.MICROSOFT_ROOT_CERT_CHAIN_POLICY_DISABLE_FLIGHT_ROOT_FLAG };
            var status = new CERT_CHAIN_POLICY_STATUS { cbSize = (uint)sizeof(CERT_CHAIN_POLICY_STATUS) };
            if (PInvoke.CertVerifyCertificateChainPolicy(PInvoke.CERT_CHAIN_POLICY_MICROSOFT_ROOT, chain, &wanted, &status) && status.dwError == 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether Windows has the root from Microsoft's Trusted Root Program ("Third-Party Root Certification Authorities"). WHY the PC's
    /// store and not the user's: only the system and administrators can write there. A root an administrator added by hand is in
    /// another store.
    /// </summary>
    private static bool IsOnMicrosoftsList(X509Certificate2 root)
    {
        string key = root.GetCertHashString(HashAlgorithmName.SHA256);
        if (_onMicrosoftsList.ContainsKey(key))
        {
            return true;
        }

        using var store = new X509Store(StoreName.AuthRoot, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var listed = store.Certificates;
        try
        {
            if (!listed.Any(c => c.RawDataMemory.Span.SequenceEqual(root.RawDataMemory.Span)))
            {
                return false;
            }

            _onMicrosoftsList.TryAdd(key, 0);
            return true;
        }
        finally
        {
            foreach (var certificate in listed)
            {
                certificate.Dispose();
            }
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    private static bool TryCatalogHash(string algorithm, SafeFileHandle file, out nint catAdmin, out byte[] hash)
    {
        hash = [];
        Guid subsystem = PInvoke.DRIVER_ACTION_VERIFY;
        nint admin = 0;
        bool acquired;
        fixed (char* pAlgorithm = algorithm)
        {
            acquired = PInvoke.CryptCATAdminAcquireContext2(&admin, &subsystem, pAlgorithm, null, 0);
        }

        catAdmin = admin;
        if (!acquired)
        {
            return false;
        }

        uint size = 0;
        _ = PInvoke.CryptCATAdminCalcHashFromFileHandle2(catAdmin, file, ref size, default);
        if (size is 0 or > 64)
        {
            PInvoke.CryptCATAdminReleaseContext(catAdmin, 0);
            return false;
        }

        hash = new byte[size];
        if (!PInvoke.CryptCATAdminCalcHashFromFileHandle2(catAdmin, file, ref size, hash) || size != hash.Length)
        {
            PInvoke.CryptCATAdminReleaseContext(catAdmin, 0);
            return false;
        }

        return true;
    }

    private static bool CatalogHasMember(string catalog, string tag)
    {
        fixed (char* pCatalog = catalog)
        fixed (char* pTag = tag)
        {
            var handle = PInvoke.CryptCATOpen(pCatalog, 0, 0, CRYPTCAT_VERSION.CRYPTCAT_VERSION_1, 0);
            if (handle.IsNull || (nint)handle.Value == -1)
            {
                return false;
            }

            try
            {
                // The returned pointer belongs to the catalog handle and must not be freed.
                return PInvoke.CryptCATGetMemberInfo(handle, pTag) is not null;
            }
            finally
            {
                PInvoke.CryptCATClose(handle);
            }
        }
    }

    private static SafeFileHandle OpenRead(string path) =>
        File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    // WHY hand-written: the generated overloads marshal CRYPT_PROVIDER_DATA as a managed struct, but the pointer
    // from the state handle must be passed through unchanged. Signatures per wintrust.h.
    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void* WTHelperProvDataFromStateData(HANDLE hStateData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern CRYPT_PROVIDER_SGNR* WTHelperGetProvSignerFromChain(void* pProvData, uint idxSigner, BOOL fCounterSigner, uint idxCounterSigner);
}
