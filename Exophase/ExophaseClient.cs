using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Playnite.SDK;
using Playnite.SDK.Data;

namespace GPlayExophaseImporter.Exophase
{
    /// <summary>
    /// One Google Play game as projected from Exophase, ready to be matched
    /// against / imported into the Playnite database.
    /// </summary>
    public class GPlayGameEntry
    {
        public long ExophaseId { get; set; }
        public string Title { get; set; }
        public ulong PlaytimeSeconds { get; set; }
        public DateTime? LastPlayed { get; set; }
        public string Url { get; set; }

        /// <summary>Stable key stored in Game.GameId so re-syncs update instead of duplicating.</summary>
        public string Key => "exophase:" + (ExophaseId > 0 ? ExophaseId.ToString() : (Title ?? string.Empty).ToLowerInvariant());
    }

    public class ExophaseClient
    {
        private const string ProfileUrlFormat = "https://www.exophase.com/user/{0}/";
        private const string GamesApiFormat =
            "https://api.exophase.com/public/player/{0}/games?page={1}&environment={2}&sort=1&showHidden=0";

        /// <summary>Environment slug that limits the feed to Google Play / Android entries.</summary>
        private const string AndroidEnvironment = "android";

        private const int MaxPages = 200;

        // api.exophase.com has no public API, so its limits are only known empirically (the
        // community clients SELFexophase and PlayniteAchievements use the same feed):
        //  - a burst of page reads trips the site's Cloudflare rate limit (a 1500 game profile
        //    needs 30 pages and was blocked at #25);
        //  - the answer is HTTP 429 with a plain text body ("error code: 1015", sometimes just
        //    "429"), which used to reach the JSON parser and surface as "unexpected format";
        //  - Retry-After is ~5 minutes, and retrying during the block only extends it.
        private const int DefaultPageDelayMs = 2000;
        private const int MaxPageDelayMs = 5000;
        private const int MaxAttemptsPerPage = 4;

        // Longer than this and the block outlives a sensible library update, so we stop and tell
        // the user instead of freezing Playnite for minutes.
        private const int MaxRetryAfterWaitMs = 60000;

        private static readonly int[] RetryDelaysMs = { 4000, 6000, 10000, 18000 };

        // www.exophase.com is behind Cloudflare bot protection, so a plain HttpClient
        // gets a 403/challenge. We load those pages through Playnite's embedded Chromium
        // (CefSharp) instead, which solves the challenge like a real browser.
        private static readonly HttpClient http;

        private readonly IPlayniteAPI api;
        private readonly ILogger logger;

        // Grows (never shrinks) when Cloudflare pushes back, so a throttled run stays slow.
        private int pageDelayMs = DefaultPageDelayMs;

        static ExophaseClient()
        {
            // net462 does not negotiate TLS 1.2 by default; api.exophase.com requires it.
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

            http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
            http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
            http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.exophase.com/");
        }

        public ExophaseClient(IPlayniteAPI api, ILogger logger)
        {
            this.api = api;
            this.logger = logger;
        }

        /// <summary>
        /// Resolves the playerProfileId from a profile URL or username by reading the
        /// "window.playerProfileId = ..." value embedded in the page HTML (loaded via the
        /// embedded browser to get past Cloudflare).
        /// </summary>
        public string ResolvePlayerId(string profileUrlOrUsername)
        {
            var url = BuildProfileUrl(profileUrlOrUsername);
            logger.Info($"Resolving Exophase playerProfileId from {url}");

            string html = FetchViaBrowser(url, isJson: false);
            if (string.IsNullOrEmpty(html))
            {
                throw new ExophaseException(
                    $"Could not load the Exophase profile page ({url}). " +
                    "Check the username and make sure the profile is public.");
            }

            var match = Regex.Match(html, @"playerProfileId\s*[=:]\s*['""]?([A-Za-z0-9_]+)");
            if (!match.Success)
            {
                throw new ExophaseException(
                    "Could not find 'playerProfileId' on the profile page. " +
                    "Make sure the username is correct and the profile is public.");
            }

            var id = match.Groups[1].Value;
            logger.Info($"Resolved Exophase playerProfileId = {id}");
            return id;
        }

        /// <summary>
        /// Downloads the Google Play / Android games on the profile.
        /// </summary>
        public List<GPlayGameEntry> GetGPlayGames(string playerId, Action<string> reportProgress, CancellationToken token)
        {
            // The feed takes a server-side environment filter: environment=android returns only
            // Google Play / Android entries (verified against the live API, Nov 2026). A 1500 game
            // profile then needs 2 pages instead of 30, which keeps it clear of the Cloudflare rate
            // limit that broke issue #1.
            var result = CollectPages(playerId, AndroidEnvironment, reportProgress, token);

            if (result.Count == 0)
            {
                // An empty Android environment can also mean the profile tracks those games under
                // another environment (Xbox entries that also carry an Android platform), so scan
                // everything once before reporting nothing.
                logger.Info("No games listed under the Android environment; scanning all environments instead.");
                result = CollectPages(playerId, string.Empty, reportProgress, token);
            }

            logger.Info($"Found {result.Count} Google Play / Android game(s) on Exophase profile.");
            return result;
        }

        private List<GPlayGameEntry> CollectPages(string playerId, string environment, Action<string> reportProgress, CancellationToken token)
        {
            var result = new List<GPlayGameEntry>();
            bool useBrowserFallback = false;

            for (int page = 1; page <= MaxPages; page++)
            {
                token.ThrowIfCancellationRequested();
                reportProgress?.Invoke($"Reading Exophase games (page {page})...");
                logger.Info($"Reading Exophase games (page {page}, {(string.IsNullOrEmpty(environment) ? "all environments" : environment + " only")})...");

                var url = string.Format(
                    GamesApiFormat,
                    Uri.EscapeDataString(playerId),
                    page,
                    Uri.EscapeDataString(environment ?? string.Empty));

                var json = FetchGamesPage(url, page, ref useBrowserFallback, reportProgress, token);

                var games = ParseGames(json, page);
                if (games.Count == 0)
                {
                    break;
                }

                foreach (var game in games)
                {
                    if (!IsGPlayGame(game))
                    {
                        continue;
                    }

                    // Without a master_id the key falls back to the title and the game would be
                    // duplicated once Exophase fills the id in, so skip it instead.
                    if (game.Id <= 0)
                    {
                        logger.Warn($"Skipping Exophase game '{Snippet(game.Meta?.Title, 80)}': entry has no master_id.");
                        continue;
                    }

                    result.Add(new GPlayGameEntry
                    {
                        ExophaseId = game.Id,
                        Title = game.Meta?.Title?.Trim(),
                        PlaytimeSeconds = ComputePlaytimeSeconds(game),
                        LastPlayed = game.LastPlayedUtc > 0
                            ? DateTimeOffset.FromUnixTimeSeconds(game.LastPlayedUtc).UtcDateTime
                            : (DateTime?)null,
                        Url = BuildGameUrl(game.Meta)
                    });
                }

                SleepInterruptible(pageDelayMs, token);
            }

            return result;
        }

        /// <summary>
        /// Returns the JSON of one games page, pacing/retrying when Exophase throttles this
        /// computer or answers with something that isn't JSON. Falls back to the embedded
        /// browser, which also solves Cloudflare challenges.
        /// </summary>
        private string FetchGamesPage(
            string url,
            int page,
            ref bool useBrowserFallback,
            Action<string> reportProgress,
            CancellationToken token)
        {
            string lastProblem = null;
            bool throttled = false;

            for (int attempt = 1; attempt <= MaxAttemptsPerPage; attempt++)
            {
                token.ThrowIfCancellationRequested();

                if (!useBrowserFallback)
                {
                    var response = HttpGet(url);

                    if (IsRateLimited(response.StatusCode, response.Body))
                    {
                        throttled = true;
                        lastProblem = $"HTTP {response.StatusCode} {Snippet(response.Body, 60)}";

                        // A long Retry-After means the block is minutes long. Waiting it out would
                        // freeze the library update, and retrying early extends the block.
                        var retryAfter = response.RetryAfter;
                        if (retryAfter.HasValue && retryAfter.Value.TotalMilliseconds > MaxRetryAfterWaitMs)
                        {
                            logger.Warn($"Exophase rate limited page {page}; Retry-After is {retryAfter.Value.TotalSeconds:0}s.");
                            throw new ExophaseException(RateLimitedMessage(page, retryAfter));
                        }

                        SlowDown(page);

                        // Honour a short Retry-After over the retry schedule: coming back early
                        // only extends the block. (Long ones already threw above.)
                        var waitMs = WaitForAttempt(attempt, page, reportProgress);
                        if (retryAfter.HasValue)
                        {
                            waitMs = Math.Max(waitMs, (int)retryAfter.Value.TotalMilliseconds);
                        }

                        SleepInterruptible(waitMs, token);
                        continue;
                    }

                    if (response.IsSuccess && LooksLikeJson(response.Body))
                    {
                        return response.Body;
                    }

                    lastProblem = $"HTTP {response.StatusCode} {Snippet(response.Body, 80)}";
                    if (LooksLikeChallenge(response.Body))
                    {
                        // Cloudflare challenges the plain HttpClient on every run; the embedded
                        // browser is the sanctioned path, so this is expected, not a problem.
                        logger.Info($"Exophase challenged the API request (HTTP {response.StatusCode}); reading the page in the embedded browser.");
                    }
                    else
                    {
                        logger.Warn($"Non-JSON answer for {url} ({lastProblem}); using the embedded browser.");
                    }

                    useBrowserFallback = true;
                }

                var source = FetchViaBrowserSafe(url, page);
                if (source == null)
                {
                    lastProblem = "the embedded browser could not load the page";
                    SleepInterruptible(WaitForAttempt(attempt, page, reportProgress), token);
                    continue;
                }

                if (IsRateLimited(0, source))
                {
                    throttled = true;
                    lastProblem = "the embedded browser was throttled too";
                    SlowDown(page);
                    SleepInterruptible(WaitForAttempt(attempt, page, reportProgress), token);
                    continue;
                }

                if (LooksLikeChallenge(source))
                {
                    lastProblem = "the Cloudflare challenge did not resolve";
                    logger.Warn($"Exophase page {page}: {lastProblem} (attempt {attempt}/{MaxAttemptsPerPage}).");
                    SleepInterruptible(WaitForAttempt(attempt, page, reportProgress), token);
                    continue;
                }

                var json = ExtractJson(source);
                if (LooksLikeJson(json))
                {
                    return json;
                }

                lastProblem = $"non-JSON content {Snippet(source, 80)}";
                logger.Warn($"Exophase page {page} was not JSON (attempt {attempt}/{MaxAttemptsPerPage}): {lastProblem}");
                SleepInterruptible(WaitForAttempt(attempt, page, reportProgress), token);
            }

            if (throttled)
            {
                throw new ExophaseException(RateLimitedMessage(page, null));
            }

            throw new ExophaseException(
                $"Could not read the Exophase response (unexpected format) for page {page} after " +
                $"{MaxAttemptsPerPage} attempts: {lastProblem ?? "no response"}");
        }

        private static string RateLimitedMessage(int page, TimeSpan? retryAfter)
        {
            var wait = retryAfter.HasValue
                ? $"Exophase asked for about {Math.Max(1, (int)Math.Ceiling(retryAfter.Value.TotalMinutes))} minute(s) of quiet. "
                : "The block usually clears within about 5 minutes. ";

            return "Exophase is rate limiting this computer (HTTP 429 / Cloudflare \"error code: 1015\"), " +
                   $"so the games list stopped at page {page}, because the same request pattern keeps tripping it. " +
                   wait +
                   "Run Update Library again after that. Games already imported were left untouched, so nothing was lost.";
        }

        /// <summary>
        /// Maps one page of JSON to game DTOs. A page that no longer fits the schema is re-parsed
        /// entry by entry, so a single odd game can't abort the whole library update (issue #1).
        /// </summary>
        private List<ExophaseGame> ParseGames(string json, int page)
        {
            // "games": false/null and a bare {"success":false} both mean "no more games"
            // (verified against the live feed past the last page), not a broken response.
            if (IsEmptyGamesPage(json))
            {
                return new List<ExophaseGame>();
            }

            ExophaseGamesResponse response = null;

            try
            {
                response = Serialization.FromJson<ExophaseGamesResponse>(json);
            }
            catch (Exception ex)
            {
                logger.Warn($"Exophase page {page} did not match the expected schema ({ex.Message}); parsing its entries one by one.");
            }

            if (response != null)
            {
                if (!response.Success)
                {
                    throw new ExophaseException(
                        $"Exophase refused the request for page {page}: {Snippet(response.Error, 200) ?? "no error message given"}.");
                }

                return response.Games ?? new List<ExophaseGame>();
            }

            var games = new List<ExophaseGame>();
            foreach (var element in SplitGamesElements(json))
            {
                try
                {
                    var game = Serialization.FromJson<ExophaseGame>(element);
                    if (game != null)
                    {
                        games.Add(game);
                    }
                }
                catch (Exception ex)
                {
                    logger.Warn($"Skipped an unreadable Exophase entry on page {page} ({ex.Message}): {Snippet(element, 200)}");
                }
            }

            return games;
        }

        /// <summary>Paces subsequent pages after Exophase pushes back.</summary>
        /// <summary>
        /// FetchViaBrowser, but a browser hiccup (Playnite's view not ready, navigation timeout)
        /// becomes a retry instead of aborting the whole library update.
        /// </summary>
        private string FetchViaBrowserSafe(string url, int page)
        {
            try
            {
                return FetchViaBrowser(url, isJson: true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.Warn($"Embedded browser could not load Exophase page {page}: {ex.Message}");
                return null;
            }
        }

        private void SlowDown(int page)
        {
            var previous = pageDelayMs;
            pageDelayMs = Math.Min(pageDelayMs + 1000, MaxPageDelayMs);

            if (pageDelayMs != previous)
            {
                logger.Warn($"Exophase throttled page {page}; pacing pages at {pageDelayMs}ms from now on.");
            }
        }

        private static int WaitForAttempt(int attempt, int page, Action<string> reportProgress)
        {
            var ms = RetryDelaysMs[Math.Min(attempt - 1, RetryDelaysMs.Length - 1)];
            var seconds = Math.Max(1, ms / 1000);
            reportProgress?.Invoke($"Exophase asked to slow down; retrying page {page} in {seconds}s...");
            return ms;
        }

        private static void SleepInterruptible(int milliseconds, CancellationToken token)
        {
            if (milliseconds <= 0)
            {
                return;
            }

            if (token.CanBeCanceled)
            {
                if (token.WaitHandle.WaitOne(milliseconds))
                {
                    token.ThrowIfCancellationRequested();
                }
            }
            else
            {
                Thread.Sleep(milliseconds);
            }
        }

        internal sealed class ExophaseHttpResult
        {
            public int StatusCode { get; set; }
            public string Body { get; set; }
            public TimeSpan? RetryAfter { get; set; }
            public bool IsSuccess { get { return StatusCode >= 200 && StatusCode < 300; } }
        }

        /// <summary>GETs a URL and never throws; failures come back as a non-2xx result.</summary>
        internal ExophaseHttpResult HttpGet(string url)
        {
            var result = new ExophaseHttpResult();

            try
            {
                using (var resp = http.GetAsync(url).GetAwaiter().GetResult())
                {
                    result.StatusCode = (int)resp.StatusCode;
                    result.Body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();

                    var retryAfter = resp.Headers.RetryAfter;
                    if (retryAfter != null)
                    {
                        if (retryAfter.Delta.HasValue)
                        {
                            result.RetryAfter = retryAfter.Delta;
                        }
                        else if (retryAfter.Date.HasValue)
                        {
                            var delta = retryAfter.Date.Value - DateTimeOffset.UtcNow;
                            result.RetryAfter = delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warn($"HttpClient request to {url} failed: {ex.Message}");
            }

            return result;
        }

        /// <summary>
        /// Loads a URL in Playnite's offscreen Chromium view and returns the page source,
        /// waiting for any Cloudflare challenge to resolve. Must be called off the UI thread.
        /// </summary>
        private string FetchViaBrowser(string url, bool isJson)
        {
            try
            {
                using (var view = api.WebViews.CreateOffscreenView())
                {
                    view.NavigateAndWait(url);

                    string source = view.GetPageSource();
                    // Give Cloudflare's JS challenge time to complete and redirect to the real page.
                    for (int i = 0; i < 20 && LooksLikeChallenge(source); i++)
                    {
                        Thread.Sleep(1000);
                        source = view.GetPageSource();
                    }

                    if (LooksLikeChallenge(source))
                    {
                        logger.Warn($"Cloudflare challenge did not resolve for {url}.");
                    }

                    return source;
                }
            }
            catch (Exception ex)
            {
                logger.Error(ex, $"Embedded browser failed to load {url}");
                throw new ExophaseException($"The embedded browser could not load {url}: {ex.Message}", ex);
            }
        }

        internal static bool LooksLikeChallenge(string source)
        {
            if (string.IsNullOrEmpty(source))
            {
                return true;
            }
            return source.IndexOf("Just a moment", StringComparison.OrdinalIgnoreCase) >= 0
                || source.IndexOf("cf-browser-verification", StringComparison.OrdinalIgnoreCase) >= 0
                || source.IndexOf("Checking your browser", StringComparison.OrdinalIgnoreCase) >= 0
                || source.IndexOf("__cf_chl", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Extracts the JSON payload from a browser-rendered JSON page. The embedded browser wraps
        /// the body in HTML, and error/challenge pages carry braces of their own, so markup is
        /// rejected instead of being fed to the JSON parser.
        /// </summary>
        internal static string ExtractJson(string pageSource)
        {
            if (string.IsNullOrEmpty(pageSource))
            {
                return null;
            }

            var preformatted = ExtractPreformatted(pageSource);
            if (!string.IsNullOrEmpty(preformatted))
            {
                var decoded = WebUtility.HtmlDecode(preformatted).Trim();
                if (LooksLikeJson(decoded))
                {
                    return decoded;
                }
            }

            if (IsHtmlPayload(pageSource))
            {
                return null;
            }

            int start = pageSource.IndexOf('{');
            int end = pageSource.LastIndexOf('}');
            if (start < 0 || end <= start)
            {
                return null;
            }

            var json = pageSource.Substring(start, end - start + 1);
            return WebUtility.HtmlDecode(json);
        }

        private static string ExtractPreformatted(string pageSource)
        {
            int open = pageSource.IndexOf("<pre", StringComparison.OrdinalIgnoreCase);
            if (open < 0)
            {
                return null;
            }

            int contentStart = pageSource.IndexOf('>', open);
            if (contentStart < 0)
            {
                return null;
            }

            int close = pageSource.IndexOf("</pre>", contentStart, StringComparison.OrdinalIgnoreCase);
            if (close < 0)
            {
                return null;
            }

            return pageSource.Substring(contentStart + 1, close - contentStart - 1);
        }

        /// <summary>True when the text is a JSON object rather than an HTML/text error page.</summary>
        internal static bool LooksLikeJson(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            var trimmed = text.Trim();
            return trimmed.Length > 1
                && trimmed[0] == '{'
                && trimmed[trimmed.Length - 1] == '}'
                && !IsHtmlPayload(trimmed);
        }

        internal static bool IsHtmlPayload(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            return text.IndexOf("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("<style", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("<script", StringComparison.OrdinalIgnoreCase) >= 0
                || LooksLikeChallenge(text);
        }

        /// <summary>
        /// True when the payload means "no more games": "games": false/null, or "success": false
        /// with no error text (that is how the feed answers past the last page).
        /// </summary>
        internal static bool IsEmptyGamesPage(string json)
        {
            if (string.IsNullOrEmpty(json))
            {
                return false;
            }

            if (Regex.IsMatch(json, "\"games\"\\s*:\\s*(false|null)\\b", RegexOptions.IgnoreCase))
            {
                return true;
            }

            return Regex.IsMatch(json, "\"success\"\\s*:\\s*false\\b", RegexOptions.IgnoreCase)
                && !Regex.IsMatch(json, "\"error\"\\s*:\\s*\"[^\"]+\"", RegexOptions.IgnoreCase);
        }

        /// <summary>
        /// True when the answer is Cloudflare's rate limit: HTTP 429, the "error code: 1015"
        /// plain-text body, a body that is only the status ("429"), or a challenge page.
        /// </summary>
        internal static bool IsRateLimited(int statusCode, string body)
        {
            if (statusCode == 429)
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                return false;
            }

            var text = body.Trim();
            if (Regex.IsMatch(text, "^\\W*429\\W*$", RegexOptions.CultureInvariant))
            {
                return true;
            }

            return text.IndexOf("error code: 1015", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("error code 1015", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("too many requests", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Returns the raw JSON of every entry in the top-level "games" array. Used when the page
        /// as a whole can't be deserialized, so one broken entry only costs that entry.
        /// </summary>
        internal static List<string> SplitGamesElements(string json)
        {
            var elements = new List<string>();
            if (string.IsNullOrEmpty(json))
            {
                return elements;
            }

            int key = json.IndexOf("\"games\"", StringComparison.Ordinal);
            if (key < 0)
            {
                return elements;
            }

            int arrayStart = json.IndexOf('[', key);
            if (arrayStart < 0)
            {
                return elements;
            }

            int depth = 0;
            int elementStart = -1;
            bool inString = false;
            bool escaped = false;

            for (int i = arrayStart; i < json.Length; i++)
            {
                char c = json[i];

                if (inString)
                {
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (c == '\\')
                    {
                        escaped = true;
                    }
                    else if (c == '"')
                    {
                        inString = false;
                    }
                    continue;
                }

                if (c == '"')
                {
                    inString = true;
                    continue;
                }

                if (c == '{' || c == '[')
                {
                    depth++;
                    if (depth == 2 && c == '{' && elementStart < 0)
                    {
                        elementStart = i;
                    }
                    continue;
                }

                if (c == '}' || c == ']')
                {
                    if (depth == 2 && c == '}' && elementStart >= 0)
                    {
                        elements.Add(json.Substring(elementStart, i - elementStart + 1));
                        elementStart = -1;
                    }

                    depth--;
                    if (depth == 0)
                    {
                        break;
                    }
                }
            }

            return elements;
        }

        /// <summary>Shortens server output for log and exception messages.</summary>
        internal static string Snippet(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            var flat = Regex.Replace(text, "\\s+", " ").Trim();
            return flat.Length <= maxLength ? flat : flat.Substring(0, maxLength) + "...";
        }

        internal static bool IsGPlayGame(ExophaseGame game)
        {
            var platforms = game?.Meta?.Platforms;
            if (platforms == null)
            {
                return false;
            }

            foreach (var p in platforms)
            {
                if (p == null)
                {
                    continue;
                }

                // Prefer the slug ("android", "google-play", ...); fall back to the display name.
                var slug = NormalizeToken(p.Slug);
                if (slug == "android" || slug == "googleplay" || slug == "googleplaygames")
                {
                    return true;
                }

                var name = NormalizeToken(p.Name);
                if (name != null && (name.IndexOf("android", StringComparison.Ordinal) >= 0 ||
                                     name.IndexOf("googleplay", StringComparison.Ordinal) >= 0))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Lowercases and strips non-alphanumerics so platform variants such as "google_play",
        /// "Google Play" and "googleplay" all compare equal.
        /// </summary>
        internal static string NormalizeToken(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            var sb = new StringBuilder(value.Length);
            foreach (var c in value)
            {
                if (char.IsLetterOrDigit(c))
                {
                    sb.Append(char.ToLowerInvariant(c));
                }
            }

            return sb.ToString();
        }

        /// <summary>
        /// Builds the Exophase game page URL. meta.canonical_url is gone from the live payload
        /// (checked Nov 2026), so meta.endpoint_awards is used to rebuild it when needed.
        /// </summary>
        internal static string BuildGameUrl(ExophaseMeta meta)
        {
            if (meta == null)
            {
                return null;
            }

            var canonical = meta.CanonicalUrl;
            if (!string.IsNullOrWhiteSpace(canonical))
            {
                canonical = canonical.Trim();
                return canonical.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? canonical
                    : "https://www.exophase.com" + (canonical.StartsWith("/") ? canonical : "/" + canonical);
            }

            var endpoint = meta.EndpointAwards;
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                return null;
            }

            int awardPath = endpoint.IndexOf("/achievements", StringComparison.OrdinalIgnoreCase);
            return awardPath > 0 ? endpoint.Substring(0, awardPath + 1) : endpoint;
        }

        internal static ulong ComputePlaytimeSeconds(ExophaseGame game)
        {
            var units = game.PlaytimeUnits;
            if (units != null && (units.Hours.HasValue || units.Minutes.HasValue))
            {
                long seconds = (long)(units.Hours ?? 0) * 3600L + (long)(units.Minutes ?? 0) * 60L;
                return seconds > 0 ? (ulong)seconds : 0UL;
            }

            // Fallback: parse the human-readable string such as "117h 55m" / "7m" / "24h".
            return ParsePlaytimeString(game.Playtime);
        }

        internal static ulong ParsePlaytimeString(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return 0UL;
            }

            long seconds = 0;
            var h = Regex.Match(text, @"(\d+)\s*h");
            if (h.Success)
            {
                seconds += long.Parse(h.Groups[1].Value) * 3600L;
            }
            var m = Regex.Match(text, @"(\d+)\s*m");
            if (m.Success)
            {
                seconds += long.Parse(m.Groups[1].Value) * 60L;
            }
            return seconds > 0 ? (ulong)seconds : 0UL;
        }

        internal static string BuildProfileUrl(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                throw new ExophaseException("No Exophase username provided.");
            }

            input = input.Trim();

            if (input.IndexOf("exophase.com", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (!input.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    input = "https://" + input;
                }
                return input;
            }

            // Treat as a bare username.
            return string.Format(ProfileUrlFormat, Uri.EscapeDataString(input));
        }
    }

    public class ExophaseException : Exception
    {
        public ExophaseException(string message) : base(message) { }
        public ExophaseException(string message, Exception inner) : base(message, inner) { }
    }
}