using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace NetSparkle
{
    /// <summary>
    /// Verifies the Windows Authenticode signature of a downloaded installer before it is run.
    /// <para>
    /// This is an operating-system-level check that is independent of the app-cast DSA signature. It matters
    /// when the app-cast signature is not used (<see cref="Enums.SecurityMode.Unsafe"/>) or when an attacker
    /// controls the download transport: the file is accepted only when Windows reports a valid, trusted
    /// Authenticode signature, and, when signers are given, only when that signature was made by one of them.
    /// </para>
    /// <para>
    /// Only the primary signature of the file is considered: it is the one Windows is asked to verify and
    /// the one whose certificate is compared with the trusted signers. A file whose primary signature is
    /// invalid is rejected even if it carries another, valid signature.
    /// </para>
    /// </summary>
    public static class AuthenticodeVerifier
    {
        // WINTRUST_ACTION_GENERIC_VERIFY_V2 - verify a file with the Authenticode policy provider.
        private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 =
            new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

        private const uint WTD_UI_NONE = 2;
        private const uint WTD_REVOKE_NONE = 0;
        private const uint WTD_REVOKE_WHOLECHAIN = 1;
        private const uint WTD_CHOICE_FILE = 1;
        private const uint WTD_STATEACTION_VERIFY = 1;
        private const uint WTD_STATEACTION_CLOSE = 2;
        private const uint WTD_REVOCATION_CHECK_NONE = 0x10;
        private const uint WTD_REVOCATION_CHECK_CHAIN = 0x40;
        private const uint WTD_SAFER_FLAG = 0x100;
        private const uint WTD_UICONTEXT_EXECUTE = 0;
        private const uint WSS_VERIFY_SPECIFIC = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct WINTRUST_FILE_INFO
        {
            public uint cbStruct;
            public IntPtr pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINTRUST_SIGNATURE_SETTINGS
        {
            public uint cbStruct;
            public uint dwIndex;
            public uint dwFlags;
            public uint cSecondarySigs;
            public uint dwVerifiedSigIndex;
            public IntPtr pCryptoPolicy;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINTRUST_DATA
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile; // union member: WINTRUST_FILE_INFO*
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        // Leading members of CRYPT_PROVIDER_SGNR; the rest is not needed.
        [StructLayout(LayoutKind.Sequential)]
        private struct CRYPT_PROVIDER_SGNR
        {
            public uint cbStruct;
            public uint sftVerifyAsOfLow;
            public uint sftVerifyAsOfHigh;
            public uint csCertChain;
            public IntPtr pasCertChain; // CRYPT_PROVIDER_CERT*
        }

        // Leading members of CRYPT_PROVIDER_CERT; the rest is not needed.
        [StructLayout(LayoutKind.Sequential)]
        private struct CRYPT_PROVIDER_CERT
        {
            public uint cbStruct;
            public IntPtr pCert; // PCCERT_CONTEXT
        }

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
        private static extern int WinVerifyTrust(IntPtr hwnd, [In] ref Guid pgActionID, [In, Out] ref WINTRUST_DATA pWVTData);

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
        private static extern IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
        private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr pProvData, uint idxSigner,
            [MarshalAs(UnmanagedType.Bool)] bool fCounterSigner, uint idxCounterSigner);

        /// <summary>
        /// Returns <c>true</c> only when the primary signature of <paramref name="filePath"/> is a valid
        /// Authenticode signature that Windows trusts and, when <paramref name="trustedSigners"/> is
        /// non-empty, was made with one of those certificates.
        /// </summary>
        /// <param name="filePath">Full path to the file to verify.</param>
        /// <param name="trustedSigners">
        /// Signers to accept. An entry of 40 or 64 hexadecimal characters (spaces ignored) is the SHA-1
        /// thumbprint or the SHA-256 hash of the signing certificate. Any other entry is the certificate's
        /// common name, written bare (<c>"Contoso Ltd"</c>) or as <c>"CN=Contoso Ltd"</c> and compared
        /// exactly, ignoring case. A certificate hash identifies one certificate. A common name is weaker:
        /// it accepts any certificate with that name that chains to a root this computer trusts, and every
        /// file that publisher has ever signed. When <c>null</c> or empty, any file with a valid, trusted
        /// signature is accepted.
        /// </param>
        /// <param name="checkRevocation">
        /// When <c>true</c>, Windows is asked to check the certificate chain for revocation, which may need
        /// network access. What happens when a revocation server cannot be reached is decided by the Windows
        /// Authenticode policy of the user; by default such a certificate is still accepted.
        /// </param>
        /// <param name="failureReason">
        /// On failure, a short reason that can be logged: it never contains the file path or signer name.
        /// </param>
        public static bool Verify(string filePath, IReadOnlyList<string> trustedSigners, bool checkRevocation, out string failureReason)
        {
            if (string.IsNullOrEmpty(filePath))
            {
                failureReason = "no file path was given";
                return false;
            }

            if (!File.Exists(filePath))
            {
                failureReason = "the file does not exist";
                return false;
            }

            IntPtr pPath = IntPtr.Zero;
            IntPtr pFile = IntPtr.Zero;
            IntPtr pSettings = IntPtr.Zero;
            try
            {
                // Keep the file open, without write sharing, so that it cannot be replaced while it is checked.
                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);

                pPath = Marshal.StringToHGlobalUni(filePath);
                pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
                Marshal.StructureToPtr(new WINTRUST_FILE_INFO
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                    pcwszFilePath = pPath,
                    hFile = stream.SafeFileHandle.DangerousGetHandle(),
                    pgKnownSubject = IntPtr.Zero,
                }, pFile, false);

                // Verify the primary signature only. Without this Windows accepts the file when any of its
                // signatures is valid, which need not be the one whose certificate is compared below.
                pSettings = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_SIGNATURE_SETTINGS>());
                Marshal.StructureToPtr(new WINTRUST_SIGNATURE_SETTINGS
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_SIGNATURE_SETTINGS>(),
                    dwIndex = 0,
                    dwFlags = WSS_VERIFY_SPECIFIC,
                    cSecondarySigs = 0,
                    dwVerifiedSigIndex = 0,
                    pCryptoPolicy = IntPtr.Zero,
                }, pSettings, false);

                var data = new WINTRUST_DATA
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                    pPolicyCallbackData = IntPtr.Zero,
                    pSIPClientData = IntPtr.Zero,
                    dwUIChoice = WTD_UI_NONE,
                    fdwRevocationChecks = checkRevocation ? WTD_REVOKE_WHOLECHAIN : WTD_REVOKE_NONE,
                    dwUnionChoice = WTD_CHOICE_FILE,
                    pFile = pFile,
                    dwStateAction = WTD_STATEACTION_VERIFY,
                    hWVTStateData = IntPtr.Zero,
                    pwszURLReference = IntPtr.Zero,
                    dwProvFlags = WTD_SAFER_FLAG | (checkRevocation ? WTD_REVOCATION_CHECK_CHAIN : WTD_REVOCATION_CHECK_NONE),
                    dwUIContext = WTD_UICONTEXT_EXECUTE,
                    pSignatureSettings = pSettings,
                };

                var action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
                int result = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
                try
                {
                    if (result != 0)
                    {
                        // Keep the native status code (for example TRUST_E_NOSIGNATURE) but not the path.
                        failureReason = $"Windows did not trust the file's signature (0x{result:X8})";
                        return false;
                    }

                    if (trustedSigners == null || trustedSigners.Count == 0)
                    {
                        failureReason = string.Empty;
                        return true;
                    }

                    // Take the certificate from the verification that has just succeeded, not from a second
                    // read of the file.
                    using var signer = GetVerifiedSigner(data.hWVTStateData);
                    if (signer == null)
                    {
                        failureReason = "the signer certificate could not be read";
                        return false;
                    }

                    if (!IsTrustedSigner(signer, trustedSigners))
                    {
                        failureReason = "the file is signed, but not by a trusted signer";
                        return false;
                    }

                    failureReason = string.Empty;
                    return true;
                }
                finally
                {
                    // Free the state that WTD_STATEACTION_VERIFY allocated.
                    data.dwStateAction = WTD_STATEACTION_CLOSE;
                    WinVerifyTrust(IntPtr.Zero, ref action, ref data);
                }
            }
            catch (Exception ex)
            {
                failureReason = "the file could not be checked (" + ex.GetType().Name + ")";
                return false;
            }
            finally
            {
                if (pSettings != IntPtr.Zero) Marshal.FreeHGlobal(pSettings);
                if (pFile != IntPtr.Zero) Marshal.FreeHGlobal(pFile);
                if (pPath != IntPtr.Zero) Marshal.FreeHGlobal(pPath);
            }
        }

        /// <summary>
        /// The end certificate of the signature that WinVerifyTrust verified, or <c>null</c>.
        /// </summary>
        private static X509Certificate2 GetVerifiedSigner(IntPtr stateData)
        {
            if (stateData == IntPtr.Zero)
            {
                return null;
            }

            IntPtr provData = WTHelperProvDataFromStateData(stateData);
            if (provData == IntPtr.Zero)
            {
                return null;
            }

            IntPtr pSigner = WTHelperGetProvSignerFromChain(provData, 0, false, 0);
            if (pSigner == IntPtr.Zero)
            {
                return null;
            }

            var signer = Marshal.PtrToStructure<CRYPT_PROVIDER_SGNR>(pSigner);
            if (signer.csCertChain == 0 || signer.pasCertChain == IntPtr.Zero)
            {
                return null;
            }

            // The first certificate of the chain is the signer's own.
            var cert = Marshal.PtrToStructure<CRYPT_PROVIDER_CERT>(signer.pasCertChain);
            // The constructor duplicates the context, so the copy outlives the WinVerifyTrust state.
            return cert.pCert == IntPtr.Zero ? null : new X509Certificate2(cert.pCert);
        }

        private static bool IsTrustedSigner(X509Certificate2 signer, IReadOnlyList<string> trustedSigners)
        {
            string sha1 = signer.GetCertHashString(HashAlgorithmName.SHA1);
            string sha256 = signer.GetCertHashString(HashAlgorithmName.SHA256);
            List<string> commonNames = null;

            foreach (var raw in trustedSigners)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var entry = raw.Trim();
                var compact = entry.Replace(" ", string.Empty);

                // An entry that has the form of a certificate hash is only ever compared as one.
                if ((compact.Length == 40 || compact.Length == 64) && compact.All(Uri.IsHexDigit))
                {
                    if (string.Equals(compact, compact.Length == 40 ? sha1 : sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    continue;
                }

                var expectedName = entry.StartsWith("CN=", StringComparison.OrdinalIgnoreCase)
                    ? entry.Substring(3).Trim()
                    : entry;
                // A subject with no common name, or with more than one, is never matched by name.
                commonNames ??= GetCommonNames(signer);
                if (commonNames.Count == 1 &&
                    string.Equals(commonNames[0], expectedName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private const string CommonNameOid = "2.5.4.3";

        /// <summary>
        /// The common-name values of the certificate subject, read from its DER encoding by object
        /// identifier, so that no other attribute and no part of another value can be taken for it.
        /// <para>
        /// <c>RDNSequence ::= SEQUENCE OF SET OF SEQUENCE { type OBJECT IDENTIFIER, value ANY }</c>
        /// </para>
        /// </summary>
        private static List<string> GetCommonNames(X509Certificate2 cert)
        {
            var names = new List<string>();
            try
            {
                var rdnSequence = new AsnReader(cert.SubjectName.RawData, AsnEncodingRules.DER).ReadSequence();
                while (rdnSequence.HasData)
                {
                    AsnReader rdn = rdnSequence.ReadSetOf();
                    while (rdn.HasData)
                    {
                        AsnReader attribute = rdn.ReadSequence();
                        if (attribute.ReadObjectIdentifier() != CommonNameOid || !attribute.HasData)
                        {
                            continue;
                        }

                        // The value is a DirectoryString: one of several string types.
                        var tag = attribute.PeekTag();
                        if (tag.TagClass == TagClass.Universal)
                        {
                            names.Add(attribute.ReadCharacterString((UniversalTagNumber)tag.TagValue));
                        }
                    }
                }
            }
            catch (Exception)
            {
                // A subject that cannot be decoded has no usable common name, so no name can match it.
                names.Clear();
            }

            return names;
        }
    }
}
