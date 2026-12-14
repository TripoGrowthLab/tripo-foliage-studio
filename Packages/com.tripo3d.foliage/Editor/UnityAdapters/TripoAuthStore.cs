using System;
using System.IO;
using System.Linq;
using TripoFoliage.Core.Domain;
using UnityEditor;
using UnityEngine;

namespace TripoFoliage.Editor.UnityAdapters
{
    /// <summary>
    /// Stores TRIPO_API_KEY strictly outside Assets/ (EditorPrefs or TRIPO_API_KEY env var).
    /// Also resolves user-level persistent ledger directory outside Unity Library/.
    /// </summary>
    public static class TripoAuthStore
    {
        private const string ApiKeyPref = "TripoFoliage.Secret.ApiKey";
        private const string RegionPref = "TripoFoliage.Settings.Region";
        private const string ProjectCapPref = "TripoFoliage.Settings.ProjectCapCredits";

        public static string GetApiKey()
        {
            string envKey = Environment.GetEnvironmentVariable("TRIPO_API_KEY") ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(envKey)) return envKey.Trim();
            return EditorPrefs.GetString(ApiKeyPref, string.Empty).Trim();
        }

        public static void SetApiKey(string key)
        {
            EditorPrefs.SetString(ApiKeyPref, (key ?? string.Empty).Trim());
        }

        public static bool IsKeyFromEnvironment =>
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TRIPO_API_KEY"));

        public static TripoRegion GetRegion()
        {
            var raw = EditorPrefs.GetString(RegionPref, TripoRegion.Global.ToString());
            return Enum.TryParse<TripoRegion>(raw, out var r) ? r : TripoRegion.Global;
        }

        public static void SetRegion(TripoRegion region)
        {
            EditorPrefs.SetString(RegionPref, region.ToString());
        }

        public static decimal? GetProjectSpendingCapCredits()
        {
            float val = EditorPrefs.GetFloat(ProjectCapPref, -1f);
            return val > 0f ? (decimal)val : (decimal?)null;
        }

        public static void SetProjectSpendingCapCredits(decimal? cap)
        {
            EditorPrefs.SetFloat(ProjectCapPref, cap.HasValue ? (float)cap.Value : -1f);
        }

        /// <summary>
        /// User-level persistent ledger path (survives clearing Unity Library/ and never enters Git Assets/).
        /// </summary>
        public static string GetPersistentLedgerDirectory()
        {
            string projectHash = DigestUtility.Sha256String(Path.GetFullPath(Application.dataPath)).Substring(0, 12);
            string baseDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TripoFoliage",
                "ledger",
                projectHash);
            Directory.CreateDirectory(baseDir);
            return baseDir;
        }

        public static string GetLibraryStagingDirectory()
        {
            string dir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Library", "TripoFoliage", "staging"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static string? ScanAssetsForLeakedKeyFile()
        {
            string root = Path.Combine(Application.dataPath, "TripoFoliage");
            if (!Directory.Exists(root)) return null;
            var suspects = Directory.GetFiles(root, "*.key", SearchOption.AllDirectories)
                .Concat(Directory.GetFiles(root, ".env*", SearchOption.AllDirectories))
                .FirstOrDefault();
            return suspects;
        }
    }
}
