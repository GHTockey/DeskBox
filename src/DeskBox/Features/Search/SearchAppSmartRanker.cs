using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Features.Search;

/// <summary>
/// Launchpad-style ordering for the empty-input application grid:
///   1. Recently/frequently used apps (frecency: launch count with a 14-day half-life).
///   2. Newly installed apps that have not been launched yet (newest first).
///   3. Everything else in its existing catalog order (stable).
/// While smart ordering is enabled the layout service ignores saved top-level app order
/// (hiding and folders still apply), so incidental layout materialization — for example
/// hiding a single app — can never freeze the grid into its old catalog order.
/// </summary>
internal static class SearchAppSmartRanker
{
    public static string KeyOf(SearchRecommendationItem item) =>
        item.ResolvedIdentityKeys?.CanonicalKey
        ?? AppRecommendationIdentity.ResolveKeys(item.DetailPath, item.Title, item.AppUserModelId).CanonicalKey;

    public static List<T> Order<T>(
        IReadOnlyList<T> items,
        Func<T, string?> keyOf,
        SearchAppUsageSnapshot usage,
        DateTimeOffset now)
    {
        if (items.Count <= 1)
        {
            return [.. items];
        }

        var ranked = new List<(T Item, int Index, int Tier, double Score, long LastUsedTicks, long FirstSeenTicks, bool IsNew)>(items.Count);
        for (int index = 0; index < items.Count; index++)
        {
            T item = items[index];
            string? key = keyOf(item);
            double score = usage.GetScore(key, now);
            bool recentlyUsed = score >= SearchAppUsageService.MinPriorityScore;
            bool isNew = !recentlyUsed && usage.IsNew(key, now);
            int tier = recentlyUsed ? 0 : isNew ? 1 : 2;
            ranked.Add((
                item,
                index,
                tier,
                tier == 0 ? score : 0,
                tier == 0 ? usage.GetLastUsedUtcTicks(key) : 0,
                tier == 1 ? usage.GetFirstSeenUtcTicks(key) : 0,
                isNew));
        }

        ranked.Sort(static (left, right) =>
        {
            int compare = left.Tier.CompareTo(right.Tier);
            if (compare != 0)
            {
                return compare;
            }

            compare = right.Score.CompareTo(left.Score);
            if (compare != 0)
            {
                return compare;
            }

            compare = right.LastUsedTicks.CompareTo(left.LastUsedTicks);
            if (compare != 0)
            {
                return compare;
            }

            compare = right.FirstSeenTicks.CompareTo(left.FirstSeenTicks);
            if (compare != 0)
            {
                return compare;
            }

            return left.Index.CompareTo(right.Index);
        });

        var result = new List<T>(items.Count);
        foreach (var entry in ranked)
        {
            result.Add(entry.Item);
        }

        return result;
    }
}
