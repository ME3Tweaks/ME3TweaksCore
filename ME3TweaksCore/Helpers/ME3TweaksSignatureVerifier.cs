using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AuthenticodeExaminer;

namespace ME3TweaksCore.Helpers
{
    public enum ME3TweaksSignatureCheckResult
    {
        /// <summary>
        /// Validly signed, publicly trusted, and signed by ME3Tweaks
        /// </summary>
        Trusted,
        /// <summary>
        /// Unsigned, tampered with, or the certificate isn't trusted by Windows
        /// </summary>
        InvalidSignature,
        /// <summary>
        /// Validly signed, but not by ME3Tweaks
        /// </summary>
        WrongSigner,
    }

    /// <summary>
    /// A certificate subject field that must match exactly. Matched by OID since tools don't agree on the short names.
    /// </summary>
    public record SignerSubjectField(string Oid, string Name, string Value);

    /// <summary>
    /// Checks a file is signed by ME3Tweaks
    /// </summary>
    [Localizable(false)]
    public static partial class ME3TweaksSignatureVerifier
    {
        private const string CodeSigningEku = @"1.3.6.1.5.5.7.3.3";

        // OIDs for certificate matching
        private const string OidCommonName = @"2.5.4.3";
        private const string OidOrganization = @"2.5.4.10";

        /// <summary>
        /// Subject fields the signing cert must match
        /// </summary>
        public static IReadOnlyList<SignerSubjectField> RequiredSubjectFields { get; } = BuildRequiredSubjectFields();

        private static List<SignerSubjectField> BuildRequiredSubjectFields()
        {
            var fields = new List<SignerSubjectField>
            {
                new(OidCommonName, @"CN", @"Michael Perez"),
                new(OidOrganization, @"O", @"Michael Perez"),
            };
            AddAdditionalSubjectFields(fields);
            return fields;
        }

        /// <summary>
        /// Not implemented yet
        /// </summary>
        static partial void AddAdditionalSubjectFields(List<SignerSubjectField> fields);

        /// <summary>
        /// Verifies the file's Authenticode signature is valid and trusted by Windows, and that it was signed by ME3Tweaks
        /// </summary>
        /// <param name="filePath">File to check</param>
        /// <param name="reason">Why the check failed, for logging, or null if trusted</param>
        public static ME3TweaksSignatureCheckResult CheckFile(string filePath, out string reason)
        {
            var inspector = new FileInspector(filePath);
            var validation = inspector.Validate();
            if (validation != SignatureCheckResult.Valid)
            {
                reason = $@"Signature is not valid: {validation}";
                return ME3TweaksSignatureCheckResult.InvalidSignature;
            }

            // First cert is the one that FileInspector checks
            var cert = inspector.GetSignatures().FirstOrDefault()?.SigningCertificate;
            if (cert == null)
            {
                reason = @"Signature is valid but the signing certificate could not be read";
                return ME3TweaksSignatureCheckResult.WrongSigner;
            }

            return IsME3TweaksCertificate(cert, out reason) ? ME3TweaksSignatureCheckResult.Trusted : ME3TweaksSignatureCheckResult.WrongSigner;
        }

        /// <summary>
        /// Checks the certificate identity. Does NOT check trust
        /// </summary>
        public static bool IsME3TweaksCertificate(X509Certificate2 cert, out string reason)
        {
            var hasCodeSigning = cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(x => x.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == CodeSigningEku));
            if (!hasCodeSigning)
            {
                reason = $@"Certificate is not a code signing certificate: {cert.Subject}";
                return false;
            }

            var subjectValues = GetSubjectValues(cert.SubjectName);
            foreach (var field in RequiredSubjectFields)
            {
                // Only allow one value
                if (!subjectValues.TryGetValue(field.Oid, out var values) || values.Count != 1 || values[0] != field.Value)
                {
                    reason = $@"Certificate subject {field.Name} does not match. Subject: {cert.Subject}";
                    return false;
                }
            }

            reason = null;
            return true;
        }

        private static Dictionary<string, List<string>> GetSubjectValues(X500DistinguishedName name)
        {
            var result = new Dictionary<string, List<string>>();
            foreach (var rdn in name.EnumerateRelativeDistinguishedNames())
            {
                if (rdn.HasMultipleElements)
                {
                    continue;
                }

                var oid = rdn.GetSingleElementType().Value;
                if (oid == null)
                {
                    continue;
                }

                if (!result.TryGetValue(oid, out var values))
                {
                    values = new List<string>();
                    result[oid] = values;
                }
                values.Add(rdn.GetSingleElementValue());
            }

            return result;
        }
    }
}
