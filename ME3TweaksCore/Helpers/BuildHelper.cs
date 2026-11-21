using AuthenticodeExaminer;
using ME3TweaksCore.Diagnostics;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace ME3TweaksCore.Helpers
{
    /// <summary>
    /// Has utility methods for getting build date and signer
    /// </summary>
    public static class BuildHelper
    {
        /// <summary>
        /// Defines an allowed build signer
        /// </summary>
        public class BuildSigner
        {
            /// <summary>
            /// The name on the signature. No longer used for certificate verification
            /// </summary>
            public string SigningName { get; set; }

            /// <summary>
            /// The name to use when referencing the signer
            /// </summary>
            public string DisplayName { get; set; }
        }

        public static DateTime BuildDate { get; internal set; }
        public static string BuildDateString { get; internal set; }
        /// <summary>
        /// If the hosting application is signed
        /// </summary>
        public static bool IsSigned { get; internal set; }

        private static bool HasReadBuildInfo { get; set; }

        /// <summary>
        /// Returns developer-timezone formatted date
        /// </summary>
        /// <returns></returns>
        private static string GetDateString(DateTime time)
        {
            var MountainTz = TimeZoneInfo.FindSystemTimeZoneById(@"America/Denver");

            // Normalize to UTC for ConvertTimeFromUtc
            var utcTime = time.Kind switch
            {
                DateTimeKind.Utc => time,
                DateTimeKind.Local => time.ToUniversalTime(),
                _ => DateTime.SpecifyKind(time, DateTimeKind.Utc) // metadata without kind
            };

            var constantTime = TimeZoneInfo.ConvertTimeFromUtc(utcTime, MountainTz);
            var abbr = MountainTz.IsDaylightSavingTime(constantTime) ? @"MDT" : @"MST";
            return $"{constantTime:MMMM dd, yyyy @ hh:mmtt} {abbr}";
        }


        public static void ReadRuildInfo(BuildSigner[] allowedSigners = null)
        {
            if (HasReadBuildInfo)
                return;

            var exePath = MLibraryConsumer.GetExecutablePath();
            var info = new FileInspector(exePath);
            var signTime = info.GetSignatures().FirstOrDefault()?.TimestampSignatures.FirstOrDefault()?.TimestampDateTime?.UtcDateTime;

            if (signTime != null && signTime.HasValue)
            {
                // This executable is signed
                BuildDate = signTime.Value;
                BuildDateString = GetDateString(signTime.Value);

                // 11/21/2026 Security Hardening
                var signatureCheck = ME3TweaksSignatureVerifier.CheckFile(exePath, out var signatureFailureReason);
                if (signatureCheck == ME3TweaksSignatureCheckResult.Trusted)
                {
                    IsSigned = true;
                    var displayName = allowedSigners?.FirstOrDefault()?.DisplayName ?? @"ME3Tweaks";
                    MLog.Information($@"Build signed by {displayName}. Build date: " + BuildDate);
                }
                else
                {
                    MLog.Error($@"Build signed, but not by an authorized signer ({signatureCheck}): {signatureFailureReason}");
                }
            }
            else
            {
                BuildDateString = @"WARNING: This build is not signed by ME3Tweaks";
                var assembly = Assembly.GetEntryAssembly();
                var metadataAttribute = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == @"BuildDateTime");

                if (metadataAttribute != null && DateTimeOffset.TryParse(metadataAttribute.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var buildDateOffset))
                {
                    var buildDateStr = GetDateString(buildDateOffset.UtcDateTime);
                    MLog.Information($@"Build date: {buildDateStr}");
                    BuildDateString += $@" | {buildDateStr}";
                }
#if !DEBUG
                MLog.Warning(@"This build is not signed by ME3Tweaks. This may not be an official build.");
#endif
            }
        }
    }
}
