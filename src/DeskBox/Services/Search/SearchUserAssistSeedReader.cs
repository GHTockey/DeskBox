using Microsoft.Win32;

namespace DeskBox.Services;

/// <summary>Launch statistics imported from Windows' own UserAssist history.</summary>
internal readonly record struct SearchAppUsageSeed(int LaunchCount, long LastUsedUtcTicks);

/// <summary>
/// Reads HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist\{GUID}\Count.
/// Value names are ROT13-obfuscated executable paths; the binary payload carries the run
/// count (DWORD at offset 4) and the last-executed FILETIME (offset 60) for classic Win32
/// programs. Packaged/UWP entries use activation identifiers rather than file paths and are
/// intentionally skipped — those apps are learned from launches through DeskBox instead.
/// Read-only and best-effort: any missing key or unexpected payload simply yields nothing.
/// </summary>
internal static class SearchUserAssistSeedReader
{
    private const string UserAssistRoot = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist";
    private const int MinPayloadLength = 68;
    private const int MaxRunCount = 100_000;

    public static Dictionary<string, SearchAppUsageSeed> ReadByCanonicalKey()
    {
        var seeds = new Dictionary<string, SearchAppUsageSeed>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using RegistryKey? root = Registry.CurrentUser.OpenSubKey(UserAssistRoot);
            if (root is null)
            {
                return seeds;
            }

            long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
            long minTicks = new DateTimeOffset(2010, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;
            foreach (string guidName in root.GetSubKeyNames())
            {
                using RegistryKey? count = root.OpenSubKey(guidName + "\\Count");
                if (count is null)
                {
                    continue;
                }

                foreach (string valueName in count.GetValueNames())
                {
                    if (count.GetValue(valueName) is not byte[] payload || payload.Length < MinPayloadLength)
                    {
                        continue;
                    }

                    int runCount = BitConverter.ToInt32(payload, 4);
                    long lastUsedFileTime = BitConverter.ToInt64(payload, 60);
                    if (runCount <= 0 || lastUsedFileTime <= 0)
                    {
                        continue;
                    }

                    long lastUsedUtcTicks;
                    try
                    {
                        lastUsedUtcTicks = DateTime.FromFileTimeUtc(lastUsedFileTime).Ticks;
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                        continue;
                    }

                    if (lastUsedUtcTicks < minTicks || lastUsedUtcTicks > nowTicks + TimeSpan.TicksPerDay)
                    {
                        continue;
                    }

                    string? decoded = DecodeRot13(valueName);
                    if (decoded is null || decoded.Length == 0 || decoded[0] == '{' ||
                        !decoded.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string normalized;
                    try
                    {
                        normalized = Path.GetFullPath(decoded.Trim().Trim('"'))
                            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    }
                    catch
                    {
                        continue;
                    }

                    string key = "target:" + normalized.ToLowerInvariant();
                    int clampedCount = Math.Min(MaxRunCount, runCount);
                    if (!seeds.TryGetValue(key, out SearchAppUsageSeed existing) ||
                        clampedCount > existing.LaunchCount ||
                        lastUsedUtcTicks > existing.LastUsedUtcTicks)
                    {
                        seeds[key] = new SearchAppUsageSeed(
                            Math.Max(clampedCount, existing.LaunchCount),
                            Math.Max(lastUsedUtcTicks, existing.LastUsedUtcTicks));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            App.Log($"[SearchAppUsage] UserAssist seed unavailable: {ex.GetType().Name}");
        }

        return seeds;
    }

    internal static string? DecodeRot13(string valueName)
    {
        if (string.IsNullOrWhiteSpace(valueName) || valueName.Length > 1024)
        {
            return null;
        }

        char[] chars = valueName.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (c is >= 'a' and <= 'z')
            {
                chars[i] = (char)('a' + ((c - 'a' + 13) % 26));
            }
            else if (c is >= 'A' and <= 'Z')
            {
                chars[i] = (char)('A' + ((c - 'A' + 13) % 26));
            }
        }

        return new string(chars);
    }
}
