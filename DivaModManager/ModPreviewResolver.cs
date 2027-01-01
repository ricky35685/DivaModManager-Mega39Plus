using DivaModManager.SongPacks;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager
{
    // Fills a missing local preview from the linked public page first. When a
    // mod has no mod.json or homepage, a unique title match from either public
    // catalog is safe enough to display without changing local files.
    internal sealed class ModPreviewResolver
    {
        private readonly ModTransferCatalog catalog;
        private readonly GameBananaFeed banana;
        private readonly DivaArchiveFeed diva;
        private readonly Dictionary<ModTransferPage, Uri> pageCache = new();
        private readonly Dictionary<string, Uri> nameCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTimeOffset> misses = new(StringComparer.OrdinalIgnoreCase);

        internal ModPreviewResolver(HttpClient client = null)
        {
            client ??= SongPackClient.Shared;
            catalog = new ModTransferCatalog(client);
            banana = new GameBananaFeed(client);
            diva = new DivaArchiveFeed(client);
        }

        internal async Task<Uri> ResolveAsync(string name, Metadata metadata, CancellationToken token)
        {
            var page = ModTransferPage.From(metadata);
            if (page != null)
            {
                if (pageCache.TryGetValue(page, out var cached))
                    return cached;
                try
                {
                    var rows = await catalog.LookupAsync(new[] { page }, token).ConfigureAwait(false);
                    if (rows.TryGetValue(page, out var result) && Preview(result) is Uri image)
                    {
                        pageCache[page] = image;
                        return image;
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                catch (Exception) { }
            }

            var key = Key(name);
            if (key.Length < 3)
                return null;
            if (nameCache.TryGetValue(key, out var known))
                return known;
            if (misses.TryGetValue(key, out var time) && DateTimeOffset.UtcNow - time < TimeSpan.FromMinutes(5))
                return null;

            var candidates = await SearchAsync(name, token).ConfigureAwait(false);
            var grouped = candidates.Where(item => item.Preview != null)
                .GroupBy(item => item.Page).Select(group => group.MaxBy(item => item.Score)).ToArray();
            var best = grouped.Length == 0 ? 0 : grouped.Max(item => item.Score);
            var winners = grouped.Where(item => item.Score == best).ToArray();
            if (winners.Length == 1)
            {
                nameCache[key] = winners[0].Preview;
                return winners[0].Preview;
            }
            misses[key] = DateTimeOffset.UtcNow;
            return null;
        }

        private async Task<IReadOnlyList<Candidate>> SearchAsync(string name, CancellationToken token)
        {
            var candidates = new List<Candidate>();
            foreach (var term in SearchTerms(name))
            {
                token.ThrowIfCancellationRequested();
                var bananaTask = SearchBananaAsync(term, name, token);
                var divaTask = SearchDivaAsync(term, name, token);
                await Task.WhenAll(bananaTask, divaTask).ConfigureAwait(false);
                candidates.AddRange(await bananaTask.ConfigureAwait(false));
                candidates.AddRange(await divaTask.ConfigureAwait(false));
                if (candidates.Any(item => item.Score >= 3))
                    break;
            }
            return candidates;
        }

        private async Task<IReadOnlyList<Candidate>> SearchBananaAsync(string term, string target, CancellationToken token)
        {
            try
            {
                var page = await banana.GetAsync(1, GameFilter.MMP, TypeFilter.Mods, FeedFilter.None,
                    null, null, 20, false, term, token).ConfigureAwait(false);
                return page.Records.Select(record => Match(target, record.Title, record.Text + "\n" + record.Description,
                        ModTransferPage.From(new Metadata { homepage = record.Link }),
                        record.DisplayImages.FirstOrDefault()?.ImageUri)).Where(item => item != null).ToArray();
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Array.Empty<Candidate>(); }
            catch (Exception) { return Array.Empty<Candidate>(); }
        }

        private async Task<IReadOnlyList<Candidate>> SearchDivaAsync(string term, string target, CancellationToken token)
        {
            try
            {
                var page = await diva.GetAsync(1, DMAFeedSort.Latest, DMAFeedFilter.None, term, 20, token)
                    .ConfigureAwait(false);
                return page.Posts.Select(post => Match(target, post.Name, post.Name + "\n" + post.Text,
                    post.ID > 0 ? new ModTransferPage("DMA", post.ID) : null,
                    post.Images?.FirstOrDefault(PackSource.IsWebUrl))).Where(item => item != null).ToArray();
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Array.Empty<Candidate>(); }
            catch (Exception) { return Array.Empty<Candidate>(); }
        }

        private static Candidate Match(string target, string title, string body, ModTransferPage page, Uri preview)
        {
            if (page == null || preview == null)
                return null;
            var targetKey = Key(target);
            var titleKey = Key(title);
            var bodyKey = Key(body);
            var score = titleKey == targetKey ? 3 : bodyKey.Contains(targetKey, StringComparison.Ordinal) ? 2 :
                titleKey.Contains(targetKey, StringComparison.Ordinal) && targetKey.Length >= 8 ? 1 : 0;
            return score > 0 ? new Candidate(page, preview, score) : null;
        }

        private static Uri Preview(ModTransferResult result) =>
            result?.Banana?.Media?.FirstOrDefault(item => item?.ImageUri != null)?.ImageUri ??
            result?.Diva?.Images?.FirstOrDefault(PackSource.IsWebUrl);

        private static IEnumerable<string> SearchTerms(string name)
        {
            if (String.IsNullOrWhiteSpace(name))
                yield break;
            var full = name.Trim();
            yield return full;
            var cut = full.IndexOfAny(new[] { '(', '[', '{' });
            if (cut >= 3)
            {
                var baseName = full[..cut].Trim();
                if (!String.Equals(baseName, full, StringComparison.OrdinalIgnoreCase))
                    yield return baseName;
            }
        }

        private static string Key(string value) => String.IsNullOrWhiteSpace(value) ? "" :
            new string(value.Normalize(System.Text.NormalizationForm.FormKC).Where(Char.IsLetterOrDigit)
                .Select(Char.ToUpperInvariant).ToArray());

        private sealed record Candidate(ModTransferPage Page, Uri Preview, int Score);
    }
}
